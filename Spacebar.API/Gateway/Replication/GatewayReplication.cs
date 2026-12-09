// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Threading.Channels;

namespace Spacebar.Server;

public static class GatewayReplicationRegistration
{
    public static IServiceCollection AddGatewayReplication(this IServiceCollection services) => services.AddHostedService<GatewayReplication>();
}

internal interface IGatewayEventLink : IAsyncDisposable
{
    Task Lost { get; }
    Task Open(CancellationToken ct);
    Task Publish(byte[] bytes, CancellationToken ct);
}

internal sealed class GatewayReplication(SpacebarEvents events, SpacebarDatabase database, IConfiguration config, ILogger<GatewayReplication> log) : BackgroundService
{
    private readonly string source = Guid.NewGuid().ToString("N");
    private readonly Channel<byte[]> outgoing = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(256) { SingleReader = true });
    private readonly TaskCompletionSource firstLink = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long queuedBytes;
    private int gap;
    private string? mode;
    private Uri? broker;
    private string? token;
    private string? directory;

    public override async Task StartAsync(CancellationToken ct)
    {
        var configured = config["EventTransmission:Mode"] ?? config["Spacebar:Events:Mode"] ?? config["EVENT_TRANSMISSION"];
        var brokerUrl = config["EventTransmission:BrokerUrl"] ?? config["Spacebar:Events:BrokerUrl"] ?? config["EVENT_BROKER_URL"];
        token = config["EventTransmission:Token"] ?? config["SPACEBAR_BROKER_TOKEN"];
        mode = configured?.Trim().ToLowerInvariant();
        if (mode is null or "") mode = string.IsNullOrWhiteSpace(brokerUrl) ? "local" : "native";
        if (mode is "inprocess") mode = "local";
        // The guild-audience fan-out (SpacebarEvents.DeliverToGuildMembers) resolves its members from
        // SQL in every mode, including local: it is assigned before any early return so PublishToGuild
        // always has its factory. Upstream's "process" transmission is the in-process emitter, which
        // has no transport at all - publications are consumed by the local delivery paths directly
        // (Replicate stays null), identical to "local" delivery semantics here.
        events.GuildStoreFactory = database.OpenAsync;
        if (mode is "local" or "process") return;
        if (mode == "unix")
        {
            directory = config["Spacebar:Events:SocketPath"] ?? config["EVENT_SOCKET_PATH"];
            if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
                throw new InvalidOperationException("Unix replication requires an existing absolute EVENT_SOCKET_PATH directory.");
            // No silent fallback: `unix` was selected explicitly, so a platform without AF_UNIX
            // fails startup here instead of quietly switching to local delivery or the native broker.
            if (!System.Net.Sockets.Socket.OSSupportsUnixDomainSockets) throw new PlatformNotSupportedException("Unix-domain sockets are unavailable");
            if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(directory) & UnixFileMode.OtherWrite) != 0)
                throw new InvalidOperationException("The IPC directory must not be writable by unrelated users.");
        }
        else if (mode is "native" or "native-legacy")
        {
            if (!Uri.TryCreate(brokerUrl, UriKind.Absolute, out broker) || broker.Scheme is not ("ws" or "wss"))
                throw new InvalidOperationException("Native broker replication requires an absolute ws:// or wss:// EventTransmission:BrokerUrl.");
        }
        else throw new InvalidOperationException("Unsupported event transmission mode: use inprocess, unix, native, or native-legacy.");

        await base.StartAsync(ct);
        await firstLink.Task.WaitAsync(ct); // Never accept HTTP traffic on a purportedly replicated host before its subscription exists.
        events.DeviceLocks = new GatewayDeviceLocks(config,events);
        events.Replicate = Queue;
    }

    private void Queue(NativePublication item)
    {
        var bytes = ReplicationEnvelope.Write(item,source);
        if (Interlocked.Add(ref queuedBytes,bytes.Length) <= 16 * 1024 * 1024 && bytes.Length <= ReplicationEnvelope.MaxBytes && outgoing.Writer.TryWrite(bytes)) return;
        Interlocked.Add(ref queuedBytes,-bytes.Length);
        if (Interlocked.Exchange(ref gap,1) == 0) log.LogWarning("Gateway replication capacity exceeded; peers will reidentify.");
        outgoing.Writer.TryWrite([]); // wake the writer even when an oversize publication is the only event
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var router = new ReplicationRouter(events,database,source);
        byte[]? pending = null;
        bool started = false;
        int delay = 250;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using IGatewayEventLink link = mode == "unix" ? new UnixEventLink(directory!, router.Receive, events.SignalGap, source, log)
                    : mode == "native-legacy" ? new NativeLegacyEventLink(broker!, token, database, events, router.Receive, log)
                    : new NativeBrokerEventLink(broker!, token, router.Receive, log);
                await link.Open(stoppingToken);
                started = true; delay = 250;
                firstLink.TrySetResult();
                using var reads = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                try
                {
                    while (true)
                    {
                        if (Interlocked.Exchange(ref gap,0) != 0) await link.Publish(ReplicationEnvelope.Gap(source),stoppingToken);
                        if (pending == null)
                        {
                            var ready = outgoing.Reader.WaitToReadAsync(reads.Token).AsTask();
                            if (link is NativeLegacyEventLink legacy)
                            {
                                // Legacy per-id subscriptions are not pushed by the broker:
                                // wake the loop on a short tick so the subscribed id set can be
                                // re-read (on open, on user-set change, on the ~12s cadence) even
                                // while no event is being published.
                                var tick = Task.Delay(TimeSpan.FromSeconds(2), reads.Token);
                                if (await Task.WhenAny(link.Lost, ready, tick) == link.Lost) throw new IOException("Replication disconnected");
                                if (!ready.IsCompletedSuccessfully) { await legacy.Maintain(stoppingToken); continue; }
                                if (!await ready) return;
                            }
                            else
                            {
                                if (await Task.WhenAny(link.Lost, ready) == link.Lost) throw new IOException("Replication disconnected");
                                if (!await ready) return;
                            }
                            if (!outgoing.Reader.TryRead(out pending)) continue;
                            Interlocked.Add(ref queuedBytes,-pending.Length);
                        }
                        if (pending.Length != 0) await link.Publish(pending,stoppingToken);
                        pending = null;
                    }
                }
                finally { await reads.CancelAsync(); }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                // Transport exceptions can embed a URI. Log no credentials or event bodies.
                log.LogWarning("Gateway replication {Mode} connection failed ({Type}).", mode,error.GetType().Name);
                if (!started) { firstLink.TrySetException(new InvalidOperationException("Could not establish the configured gateway event transport.")); return; }
                events.SignalGap(); Interlocked.Exchange(ref gap,1);
                await Task.Delay(delay,stoppingToken); delay = Math.Min(5000,delay*2);
            }
        }
    }

    public override async Task StopAsync(CancellationToken ct)
    {
        events.Replicate = null;
        outgoing.Writer.TryComplete();
        await base.StopAsync(ct);
    }

    public override void Dispose() { events.DeviceLocks?.Dispose(); base.Dispose(); }
}
