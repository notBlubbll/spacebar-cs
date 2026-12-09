// SPDX-License-Identifier: AGPL-3.0-or-later
// Optional host-launched native SIPSorcery SFU process (Spacebar.Sfu), selected with
// Spacebar:Voice:Sfu:Provider=sipsorcery. Mirrors PionSfuProcess: it runs exactly one fixed
// command line assembled only from operator configuration, with no shell and no argument
// derived from an inbound request. Disabled unless Spacebar:Voice:Sfu:Sipsorcery:BinaryPath
// is set; otherwise the operator is expected to run and supervise the SFU themselves and
// only configure the IPC endpoint.
using System.Diagnostics;

namespace Spacebar.Server.Pion;

public sealed record SipsorcerySfuProcessOptions(
    string ExecutablePath,
    PionIpcTransport Transport,
    string IpcPath,
    string PublicIp,
    int PortMin,
    int PortMax,
    string? CertificatePath = null,
    string? CertificatePassword = null);

/// <summary>Supervises the optional operator-configured native <c>Spacebar.Sfu</c> binary.
/// The IPC endpoint it listens on is the same one <see cref="PionIpcClient"/> dials, so the
/// signaling adapter is unchanged whichever SFU process serves it.</summary>
public sealed class SipsorcerySfuProcess(SipsorcerySfuProcessOptions options, ILogger logger) : IHostedService, IAsyncDisposable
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
                logger.LogError("Sipsorcery SFU process restarted {Count} times in {Window}; giving up. Fix the binary/configuration and restart the host.", restarts.Count, RestartWindow);
                return;
            }
            restarts.Add(now);

            var info = CreateStartInfo();
            Process started;
            try { started = Process.Start(info) ?? throw new InvalidOperationException("Process.Start returned null."); }
            catch (Exception e)
            {
                logger.LogError(e, "Failed to start the configured Spacebar.Sfu binary at {Path}", options.ExecutablePath);
                try { await Task.Delay(TimeSpan.FromSeconds(2), ct); } catch (OperationCanceledException) { return; }
                continue;
            }
            process = started;
            started.OutputDataReceived += (_, e) => { if (e.Data is { Length: > 0 }) logger.LogInformation("[Sipsorcery SFU] {Line}", e.Data); };
            started.ErrorDataReceived += (_, e) => { if (e.Data is { Length: > 0 }) logger.LogWarning("[Sipsorcery SFU] {Line}", e.Data); };
            started.BeginOutputReadLine();
            started.BeginErrorReadLine();
            try { await started.WaitForExitAsync(ct); }
            catch (OperationCanceledException)
            {
                TryStop(started);
                return;
            }
            logger.LogWarning("Sipsorcery SFU process exited with code {Code}; restarting", started.ExitCode);
            process = null;
        }
    }

    private ProcessStartInfo CreateStartInfo()
    {
        var info = new ProcessStartInfo
        {
            FileName = options.ExecutablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (options.Transport == PionIpcTransport.UnixSocket)
        {
            info.ArgumentList.Add("--ipc");
            info.ArgumentList.Add(options.IpcPath);
        }
        else
        {
            info.ArgumentList.Add("--pipe");
            info.ArgumentList.Add(options.IpcPath);
        }
        info.ArgumentList.Add("--public-ip"); info.ArgumentList.Add(options.PublicIp);
        info.ArgumentList.Add("--port-min"); info.ArgumentList.Add(options.PortMin.ToString());
        info.ArgumentList.Add("--port-max"); info.ArgumentList.Add(options.PortMax.ToString());
        if (!string.IsNullOrWhiteSpace(options.CertificatePath))
        {
            info.ArgumentList.Add("--cert"); info.ArgumentList.Add(options.CertificatePath);
        }
        if (!string.IsNullOrEmpty(options.CertificatePassword))
        {
            info.ArgumentList.Add("--cert-password"); info.ArgumentList.Add(options.CertificatePassword);
        }
        return info;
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
