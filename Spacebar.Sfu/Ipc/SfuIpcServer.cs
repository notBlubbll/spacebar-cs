// SPDX-License-Identifier: AGPL-3.0-or-later
using System.IO.Pipes;
using System.Net.Sockets;

namespace Spacebar.Server;

/// <summary>
/// Owns the listening endpoint: an AF_UNIX socket (all platforms .NET supports it on) or a
/// Windows named pipe. Accepts one active connection at a time and tears every peer down when
/// that connection ends, matching the Go listener's lifecycle.
/// </summary>
public sealed class SfuIpcServer : IAsyncDisposable
{
    private readonly SfuOptions options;
    private readonly SfuEngine engine;
    private Socket? socket;

    public SfuIpcServer(SfuOptions options, SfuEngine engine)
    {
        this.options = options;
        this.engine = engine;
    }

    public string Endpoint => options.IpcPath;

    public async Task RunAsync(CancellationToken ct)
    {
        if (options.IpcTransport == SfuIpcTransport.UnixSocket)
        {
            if (File.Exists(options.IpcPath)) File.Delete(options.IpcPath);
            socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Bind(new UnixDomainSocketEndPoint(options.IpcPath));
            socket.Listen(4);
            options.WriteLog($"SFU IPC listening on unix socket {options.IpcPath}");
            while (!ct.IsCancellationRequested)
            {
                Socket accepted;
                try { accepted = await socket.AcceptAsync(ct); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                await using var stream = new NetworkStream(accepted, ownsSocket: true);
                await HandleConnectionAsync(stream, ct);
            }
        }
        else
        {
            var pipeName = NormalizePipeName(options.IpcPath);
            options.WriteLog($"SFU IPC listening on named pipe \\\\.\\pipe\\{pipeName}");
            while (!ct.IsCancellationRequested)
            {
                var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                try
                {
                    await pipe.WaitForConnectionAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    await pipe.DisposeAsync();
                    break;
                }
                await using (pipe)
                {
                    await HandleConnectionAsync(pipe, ct);
                }
            }
        }
    }

    private async Task HandleConnectionAsync(Stream stream, CancellationToken ct)
    {
        options.WriteLog("SFU IPC client connected.");
        using var connection = new SfuIpcConnection(stream, options, engine);
        engine.SendUnsolicited = payload => connection.SendUnsolicitedAsync(payload, CancellationToken.None);
        try
        {
            await connection.RunAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            options.WriteLog("SFU IPC connection ended: " + e.Message);
        }
        finally
        {
            engine.SendUnsolicited = null;
            await engine.RemoveAllPeersAsync();
            options.WriteLog("SFU IPC client disconnected; all peers removed.");
        }
    }

    private static string NormalizePipeName(string value) =>
        value.StartsWith(@"\\.\pipe\", StringComparison.OrdinalIgnoreCase)
            ? value[@"\\.\pipe\".Length..]
            : value;

    public ValueTask DisposeAsync()
    {
        socket?.Dispose();
        socket = null;
        if (options.IpcTransport == SfuIpcTransport.UnixSocket)
        {
            try { if (File.Exists(options.IpcPath)) File.Delete(options.IpcPath); }
            catch { /* best effort */ }
        }
        return ValueTask.CompletedTask;
    }
}
