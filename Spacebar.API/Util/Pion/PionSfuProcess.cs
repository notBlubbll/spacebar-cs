// SPDX-License-Identifier: AGPL-3.0-or-later
// Optional host-launched SFU process, matching @spacebarchat/pion-webrtc's startSfu()
// (pion-signaling/src/PionSignalingDelegate.ts). The executable path and its two
// arguments (-ip, -port) come only from operator configuration, set once at startup.
// This class never accepts a path, argument, or environment value derived from an
// inbound request, and it is not a general process launcher: it runs exactly one
// fixed command line with no shell, no argument interpolation from untrusted input.
using System.Diagnostics;

namespace Spacebar.Server.Pion;

public sealed record PionSfuProcessOptions(string ExecutablePath, string PublicIp, int Port);

/// <summary>Supervises the optional operator-configured Pion Go SFU binary. Disabled unless
/// <c>Spacebar:Voice:Sfu:BinaryPath</c> is set; otherwise the operator is expected to run and
/// supervise the SFU process themselves and only configure the IPC endpoint.</summary>
public sealed class PionSfuProcess(PionSfuProcessOptions options, ILogger logger) : IHostedService, IAsyncDisposable
{
    // A crash loop must not spin the host process at full speed; cap restarts per window.
    private const int MaxRestartsPerWindow = 5;
    private static readonly TimeSpan RestartWindow = TimeSpan.FromMinutes(1);

    private readonly CancellationTokenSource lifetime = new();
    private readonly List<DateTime> restarts = [];
    private Process? process;
    private Task? supervisor;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (supervisor is not null) throw new InvalidOperationException("Already started.");
        supervisor = Task.Run(() => SuperviseAsync(lifetime.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await lifetime.CancelAsync();
        if (supervisor is not null) try { await supervisor; } catch { }
        if (process is { } p) TryStop(p);
    }

    private async Task SuperviseAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var now = DateTime.UtcNow;
            restarts.RemoveAll(t => now - t > RestartWindow);
            if (restarts.Count >= MaxRestartsPerWindow)
            {
                logger.LogError("Pion SFU process restarted {Count} times in {Window}; giving up. Fix the binary/configuration and restart the host.", restarts.Count, RestartWindow);
                return;
            }
            restarts.Add(now);
            var info = new ProcessStartInfo
            {
                FileName = options.ExecutablePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            info.ArgumentList.Add("-ip"); info.ArgumentList.Add(options.PublicIp);
            info.ArgumentList.Add("-port"); info.ArgumentList.Add(options.Port.ToString());
            Process started;
            try { started = Process.Start(info) ?? throw new InvalidOperationException("Process.Start returned null."); }
            catch (Exception e)
            {
                logger.LogError(e, "Failed to start the configured Pion SFU binary at {Path}", options.ExecutablePath);
                try { await Task.Delay(TimeSpan.FromSeconds(2), ct); } catch (OperationCanceledException) { return; }
                continue;
            }
            process = started;
            started.OutputDataReceived += (_, e) => { if (e.Data is { Length: > 0 }) logger.LogInformation("[Pion SFU] {Line}", e.Data); };
            started.ErrorDataReceived += (_, e) => { if (e.Data is { Length: > 0 }) logger.LogWarning("[Pion SFU] {Line}", e.Data); };
            started.BeginOutputReadLine();
            started.BeginErrorReadLine();
            try { await started.WaitForExitAsync(ct); }
            catch (OperationCanceledException)
            {
                TryStop(started);
                return;
            }
            logger.LogWarning("Pion SFU process exited with code {Code}; restarting", started.ExitCode);
            process = null;
        }
    }

    private static void TryStop(Process started)
    {
        try { if (!started.HasExited) { started.Kill(entireProcessTree: true); started.WaitForExit(5000); } }
        catch { /* best effort on shutdown */ }
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        if (supervisor is not null) try { await supervisor; } catch { }
        if (process is { } p) TryStop(p);
        lifetime.Dispose();
    }
}
