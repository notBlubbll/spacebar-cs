// SPDX-License-Identifier: AGPL-3.0-or-later
// Legacy per-id RabbitMQ event transmission, after discord-oss-full 5ca66ac39edc4083cf2c20243ae1d5972e2a2577
//   src/util/util/ipc/Event.ts transmit - assertExchange(id,"fanout",{durable:false}) with
//     properties.type = event name, the exchange named by the envelope id
//     (= guild_id || channel_id || user_id || session_id)
//   src/util/util/ipc/RabbitMQ.ts rabbitListen - one anonymous exclusive autoDelete queue per id with
//     messageTtl 5000; the gateway subscribes to the id set of events.ConnectedUsers()
using System.Globalization;
using System.Text.Json;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Spacebar.Server;

internal sealed class LegacyRabbitEventLink(Uri broker, SpacebarDatabase database, SpacebarEvents events,
    Func<ReadOnlyMemory<byte>,CancellationToken,Task> receive, ILogger log) : IGatewayEventLink
{
    private const int MessageTtlMillis = 5000;
    // shortcut: the subscription id set is re-read on open, whenever the connected-user set changes,
    // and on a 12s cadence, so a connection that appears between refreshes can miss events addressed
    // to its id until the next one; a tighter window is a full re-bind per refresh. Upstream's legacy
    // listener rebuilds its subscriptions on the same lazy triggers.
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(12);
    private readonly TaskCompletionSource lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<string, string> consumers = new(StringComparer.Ordinal); // id -> consumer tag
    private readonly HashSet<string> declared = new(StringComparer.Ordinal);
    private long[] lastUsers = [];
    private DateTimeOffset lastRefresh = DateTimeOffset.MinValue;
    private IConnection? connection;
    private IChannel? writer;
    private IChannel? reader;
    public Task Lost => lost.Task;

    public async Task Open(CancellationToken ct)
    {
        var factory = new ConnectionFactory { Uri = broker, AutomaticRecoveryEnabled = false, ConsumerDispatchConcurrency = 1,
            RequestedConnectionTimeout = TimeSpan.FromSeconds(10), RequestedHeartbeat = TimeSpan.FromSeconds(15), MaxInboundMessageBodySize = ReplicationEnvelope.MaxBytes };
        connection = await factory.CreateConnectionAsync(ct);
        connection.ConnectionShutdownAsync += OnShutdown;
        writer = await connection.CreateChannelAsync(new CreateChannelOptions(true,true),ct);
        reader = await connection.CreateChannelAsync(cancellationToken:ct);
        writer.ChannelShutdownAsync += OnShutdown;
        reader.ChannelShutdownAsync += OnShutdown;
        await RefreshSubscriptions(ct, null);
    }

    // Called by GatewayReplication.ExecuteAsync on its loop tick: refreshes on open, on a connected
    // user-set change, and on the RefreshInterval cadence; a no-op otherwise.
    internal async Task Maintain(CancellationToken ct)
    {
        long[] users = events.ConnectedUsers();
        bool same = users.Length == lastUsers.Length && users.OrderBy(u => u).SequenceEqual(lastUsers.OrderBy(u => u));
        if (same && DateTimeOffset.UtcNow - lastRefresh < RefreshInterval) return;
        await RefreshSubscriptions(ct, users);
    }

    private async Task RefreshSubscriptions(CancellationToken ct, long[]? connectedUsers)
    {
        long[] users = connectedUsers ?? events.ConnectedUsers();
        lastUsers = users;
        lastRefresh = DateTimeOffset.UtcNow;
        List<string> ids;
        await using (var db = await database.OpenAsync(ct))
        {
            var store = new GuildStore(db, null, ct);
            var set = new HashSet<string>(StringComparer.Ordinal) { ReplicationEnvelope.SyncKey };
            foreach (long user in users) set.Add(user.ToString(CultureInfo.InvariantCulture));
            // Device session ids (upstream: dbo.sessions WHERE is_admin_session=0). Not scoped to
            // the connected users so a session row deleted between the DELETE and its
            // SB_SESSION_REMOVE keeps its binding until the next refresh.
            foreach (var row in await store.Rows("SELECT session_id FROM dbo.sessions WHERE is_admin_session=0"))
                if (row["session_id"] is string session) set.Add(session);
            if (users.Length > 0)
            {
                string userList = JsonSerializer.Serialize(users);
                foreach (var row in await store.Rows("SELECT DISTINCT guild_id FROM dbo.members WHERE id IN (SELECT id FROM OPENJSON(@ids) WITH(id bigint '$'))", ("ids", userList)))
                    set.Add(Convert.ToInt64(row["guild_id"], CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
                // Open DM/group channels of connected users (recipients.closed=0).
                foreach (var row in await store.Rows("""
                    SELECT DISTINCT c.id FROM dbo.channels c JOIN dbo.recipients r ON r.channel_id=c.id
                    WHERE c.guild_id IS NULL AND c.type IN (1,3) AND r.closed=0
                      AND r.user_id IN (SELECT id FROM OPENJSON(@ids) WITH(id bigint '$'))
                    """, ("ids", userList)))
                    set.Add(Convert.ToInt64(row["id"], CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
            }
            ids = [.. set];
        }
        foreach (string id in ids.Where(id => !consumers.ContainsKey(id)))
            try { await Subscribe(id, ct); }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { log.LogWarning("Legacy Rabbit subscription for one id failed ({Type}).", e.GetType().Name); }
        foreach (string id in consumers.Keys.Where(id => !ids.Contains(id, StringComparer.Ordinal)).ToArray())
            await Unsubscribe(id, ct);
    }

    private async Task Subscribe(string id, CancellationToken ct)
    {
        await writer!.ExchangeDeclareAsync(id, ExchangeType.Fanout, durable:false, autoDelete:false, cancellationToken:ct);
        // Anonymous exclusive autoDelete queue per id, with the upstream 5000ms message TTL.
        var queue = await reader!.QueueDeclareAsync("",durable:false,exclusive:true,autoDelete:true,
            arguments:new Dictionary<string,object?> { ["x-message-ttl"] = MessageTtlMillis },cancellationToken:ct);
        await reader.QueueBindAsync(queue.QueueName, id, "", cancellationToken:ct);
        var consumer = new AsyncEventingBasicConsumer(reader);
        consumer.ReceivedAsync += OnReceived;
        consumers[id] = await reader.BasicConsumeAsync(queue.QueueName,autoAck:false,consumer:consumer,cancellationToken:ct);
    }

    private async Task Unsubscribe(string id, CancellationToken ct)
    {
        if (!consumers.Remove(id, out var tag)) return;
        try { await reader!.BasicCancelAsync(tag,cancellationToken:ct); }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private async Task OnReceived(object? sender, BasicDeliverEventArgs args)
    {
        try
        {
            await receive(args.Body,lifetime.Token);
            await reader!.BasicAckAsync(args.DeliveryTag,false,lifetime.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch { lost.TrySetResult(); }
    }

    public async Task Publish(byte[] bytes, CancellationToken ct)
    {
        string exchange, type;
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (GatewayInput.Property(root,"id") is not { ValueKind: JsonValueKind.String } idValue || idValue.GetString() is not { Length: > 0 and <= 128 } target) return;
            if (GatewayInput.Property(root,"@event") is not { ValueKind: JsonValueKind.Object } payload ||
                GatewayInput.Property(payload,"event") is not { ValueKind: JsonValueKind.String } nameValue || nameValue.GetString() is not { Length: > 0 and <= 80 } name) return;
            exchange = target; type = name;
        }
        catch (JsonException) { return; }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        // assertExchange per id (upstream), memoised: a fanout exchange declaration is idempotent.
        if (declared.Add(exchange))
            await writer!.ExchangeDeclareAsync(exchange, ExchangeType.Fanout, durable:false, autoDelete:false, cancellationToken:timeout.Token);
        await writer!.BasicPublishAsync(exchange,"",false,new BasicProperties { ContentType = "application/json", Type = type },bytes,timeout.Token);
    }

    private Task OnShutdown(object sender, ShutdownEventArgs args) { lost.TrySetResult(); return Task.CompletedTask; }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        try { if (reader != null) await reader.DisposeAsync(); }
        finally
        {
            try { if (writer != null) await writer.DisposeAsync(); }
            finally { if (connection != null) await connection.DisposeAsync(); lifetime.Dispose(); }
        }
    }
}