// SPDX-License-Identifier: AGPL-3.0-or-later
// The single hook a host wires in: see Pion/README.md "Exact registration hook for primary".
using System.Net;

namespace Spacebar.Server.Pion;

public static class PionRegistration
{
    /// <summary>
    /// Registers the native Pion signaling adapter only when explicitly enabled by the
    /// operator (<c>Spacebar:Voice:Sfu:Enabled=true</c>). When disabled (the default), this
    /// adds nothing: no socket is opened, no process is started, and
    /// <see cref="IServiceProvider.GetService"/> for <see cref="PionSignalingAdapter"/> returns
    /// null, so the existing two-party <c>RtcAudioPeer</c> path in
    /// <c>Media/VoiceEndpoint.cs</c> is unaffected.
    /// <para>
    /// <c>Spacebar:Voice:Sfu:Provider</c> selects which process serves the IPC endpoint:
    /// <c>pion</c> (default, the existing Go pion-sfu path) or <c>sipsorcery</c> (the native
    /// <c>Spacebar.Sfu</c> host). Both speak the same wire protocol, so the adapter and
    /// <see cref="PionIpcClient"/> are identical either way; only the optional process
    /// supervisor differs.
    /// </para>
    /// </summary>
    public static void AddSpacebarPionSfu(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection("Spacebar:Voice:Sfu");
        if (!section.GetValue<bool>("Enabled")) return;

        if (!IPAddress.TryParse(section["PublicIp"], out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw new InvalidOperationException("Set Spacebar:Voice:Sfu:PublicIp to the SFU's advertised IPv4 address.");

        var provider = section["Provider"];
        var useSipsorcery = string.Equals(provider, "sipsorcery", StringComparison.OrdinalIgnoreCase);
        if (!useSipsorcery && !string.IsNullOrWhiteSpace(provider) && !string.Equals(provider, "pion", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Spacebar:Voice:Sfu:Provider must be 'pion' (default) or 'sipsorcery'.");

        var endpoint = ParseEndpoint(section);
        var requestTimeout = TimeSpan.FromMilliseconds(section.GetValue<int?>("RequestTimeoutMs") ?? 5000);

        if (useSipsorcery)
        {
            var native = section.GetSection("Sipsorcery");
            var portMin = native.GetValue<int?>("PortMin") ?? section.GetValue<int?>("PortMin") ?? 50000;
            var portMax = native.GetValue<int?>("PortMax") ?? section.GetValue<int?>("PortMax") ?? 50100;
            if (portMin is <= 0 or > 65535 || portMax is <= 0 or > 65535 || portMin > portMax)
                throw new InvalidOperationException("Spacebar:Voice:Sfu:Sipsorcery:PortMin/PortMax must be a valid UDP range (1..65535, min <= max).");
            // The adapter's compact answer template still uses a single port; when Port is unset
            // for the native provider, hint with the first port of the range. The real per-peer
            // port is carried in the SFU answer's a=candidate line (see Pion/README.md).
            var adapterPort = section.GetValue<int?>("Port") ?? portMin;
            if (adapterPort is < 1 or > 65535)
                throw new InvalidOperationException("Spacebar:Voice:Sfu:Port must be a valid UDP port when set.");

            services.AddSingleton(sp => new PionIpcClient(endpoint, Bridge(sp.GetRequiredService<ILogger<PionIpcClient>>())));
            services.AddSingleton(sp => new PionSignalingAdapter(sp.GetRequiredService<PionIpcClient>(), ip.ToString(), adapterPort, Bridge(sp.GetRequiredService<ILogger<PionSignalingAdapter>>()), requestTimeout));
            services.AddHostedService<PionAdapterLifetime>();

            var binaryPath = native["BinaryPath"];
            if (string.IsNullOrWhiteSpace(binaryPath)) return; // operator runs Spacebar.Sfu separately
            var certificatePath = native["CertificatePath"] ?? section["CertificatePath"];
            var certificatePassword = native["CertificatePassword"] ?? section["CertificatePassword"];
            services.AddSingleton(sp => new SipsorcerySfuProcess(
                new(binaryPath!, endpoint.Transport, endpoint.Path, ip.ToString(), portMin, portMax, certificatePath, certificatePassword),
                sp.GetRequiredService<ILogger<SipsorcerySfuProcess>>()));
            services.AddHostedService(sp => sp.GetRequiredService<SipsorcerySfuProcess>());
            return;
        }

        var port = section.GetValue<int?>("Port") ?? 0;
        if (port is < 1 or > 65535) throw new InvalidOperationException("Set Spacebar:Voice:Sfu:Port to the Pion SFU's UDP port (a separate port/process from the two-party Spacebar:Voice:BindIp transport).");

        services.AddSingleton(sp => new PionIpcClient(endpoint, Bridge(sp.GetRequiredService<ILogger<PionIpcClient>>())));
        services.AddSingleton(sp => new PionSignalingAdapter(sp.GetRequiredService<PionIpcClient>(), ip.ToString(), port, Bridge(sp.GetRequiredService<ILogger<PionSignalingAdapter>>()), requestTimeout));
        services.AddHostedService<PionAdapterLifetime>();

        var pionBinaryPath = section["BinaryPath"];
        if (string.IsNullOrWhiteSpace(pionBinaryPath)) return;
        // The pinned upstream listener (pion-sfu/ipc.go:getListener) explicitly returns an
        // error for GOOS=="windows": there is no shipped Windows IPC transport. Starting a
        // binary here on Windows only makes sense with a build the operator has verified
        // themselves (e.g. one adding a real named-pipe or Unix-socket listener); this is
        // not something this adapter can detect at registration time, so it only warns below,
        // never blocks.
        services.AddSingleton(sp =>
        {
            if (OperatingSystem.IsWindows())
                sp.GetRequiredService<ILogger<PionSfuProcess>>().LogWarning(
                    "Spacebar:Voice:Sfu:BinaryPath is set on Windows. The pinned upstream Pion SFU " +
                    "(pion-sfu/ipc.go) has no Windows IPC listener and will fail to start; only run a " +
                    "binary here that you have verified supports this platform.");
            return new PionSfuProcess(new(pionBinaryPath!, ip.ToString(), port), sp.GetRequiredService<ILogger<PionSfuProcess>>());
        });
        services.AddHostedService(sp => sp.GetRequiredService<PionSfuProcess>());
    }

    /// <summary>Bridges the host's real <see cref="ILogger"/> into the dependency-free
    /// <see cref="PionLogger"/> seam the core adapter files use (see PionIpcClient.cs).</summary>
    private static PionLogger Bridge(ILogger logger) => (level, message, exception) => logger.Log(level switch
    {
        PionLogLevel.Warning => LogLevel.Warning,
        PionLogLevel.Error => LogLevel.Error,
        _ => LogLevel.Information,
    }, exception, "{Message}", message);

    private static PionIpcEndpoint ParseEndpoint(IConfigurationSection section)
    {
        var kind = section["IpcTransport"];
        var path = section["IpcPath"];
        if (string.IsNullOrWhiteSpace(kind)) return path is { Length: > 0 } ? PionIpcEndpoint.Default with { Path = path } : PionIpcEndpoint.Default;
        var transport = kind switch
        {
            "UnixSocket" => PionIpcTransport.UnixSocket,
            "WindowsNamedPipe" => PionIpcTransport.WindowsNamedPipe,
            _ => throw new InvalidOperationException("Spacebar:Voice:Sfu:IpcTransport must be UnixSocket or WindowsNamedPipe."),
        };
        return new(transport, path is { Length: > 0 } ? path : PionIpcEndpoint.Default.Path);
    }
}

/// <summary>Forces the singleton <see cref="PionSignalingAdapter"/> (and its
/// <see cref="PionIpcClient"/>) to be constructed at startup rather than on first voice join,
/// so the bounded reconnect loop to the operator's SFU begins immediately, and disposes both
/// in the correct order on shutdown.</summary>
internal sealed class PionAdapterLifetime(PionSignalingAdapter adapter, PionIpcClient ipc) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await adapter.DisposeAsync();
        await ipc.DisposeAsync();
    }
}
