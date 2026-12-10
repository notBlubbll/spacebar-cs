// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Spacebar.Server;

public enum SfuIpcTransport { UnixSocket, WindowsNamedPipe }

public enum SfuRoomType { GuildVoice, DmVoice, Stream }

public enum SfuTrackKind { Audio, Video, Rtx }

/// <summary>
/// Operator configuration for the native SIPSorcery SFU. Mirrors the Pion registration keys
/// (public IP, port range, IPC endpoint) plus the native-only feature switches.
/// </summary>
public sealed record SfuOptions
{
    public string PublicIp { get; init; } = "";
    public int PortMin { get; init; } = 50000;
    public int PortMax { get; init; } = 50100;

    public SfuIpcTransport IpcTransport { get; init; } = OperatingSystem.IsWindows()
        ? SfuIpcTransport.WindowsNamedPipe
        : SfuIpcTransport.UnixSocket;

    public string IpcPath { get; init; } = OperatingSystem.IsWindows() ? "sfu-ipc" : "/tmp/sfu-ipc.sock";

    /// <summary>Same ceiling as the Go listener and <c>PionIpcClient.MaxFrameBytes</c>.</summary>
    public int MaxFrameBytes { get; init; } = 10 * 1024 * 1024;

    public string? CertificatePath { get; init; }
    public string? CertificatePassword { get; init; }

    public IReadOnlySet<SfuRoomType> AllowedRoomTypes { get; init; } =
        new HashSet<SfuRoomType>(Enum.GetValues<SfuRoomType>());

    public TimeSpan SubscribeTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan IceGatheringTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Continue sequence numbers across a simulcast layer switch. Off by default because each
    /// layer keeps its own SSRC and receivers demultiplex by SSRC.
    /// </summary>
    public bool TranslateSequenceNumbers { get; init; }

    /// <summary>Enables the diagnostic IPC ops used by the Python harness (drop, stats).</summary>
    public bool TestHooks { get; init; }

    public Action<string>? Log { get; init; }

    public void WriteLog(string message) => Log?.Invoke(message);
}
