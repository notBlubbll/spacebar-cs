// SPDX-License-Identifier: AGPL-3.0-or-later
// Interoperable with fb69198a IPC UnixSocketListener/UnixSocketWriter: one *.sock per listener, uint32 BE length + JSON.
using System.Buffers.Binary;
using System.Net.Sockets;

namespace Spacebar.Server;

internal sealed class UnixEventLink(string directory, Func<ReadOnlyMemory<byte>,CancellationToken,Task> receive,
    Action gap, string source, ILogger log) : IGatewayEventLink
{
    private readonly Socket server = new(AddressFamily.Unix,SocketType.Stream,ProtocolType.Unspecified);
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim slots = new(64);
    private readonly HashSet<Task> clients = [];
    private readonly Dictionary<string,NetworkStream> writers = new(StringComparer.Ordinal);
    private readonly HashSet<string> missed = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? bound;
    private Task? accepting;
    public Task Lost => lost.Task;

    public Task Open(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = Path.Combine(directory,$"{Environment.ProcessId}.sock");
        // Never unlink another process's socket when containers share a PID or after a crash.
        if (Directory.EnumerateFileSystemEntries(directory,Path.GetFileName(path)).Any()) path = Path.Combine(directory,$"{Environment.ProcessId}-{source[..8]}.sock");
        server.Bind(new UnixDomainSocketEndPoint(path));
        bound = path;
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.GroupRead|UnixFileMode.GroupWrite);
        server.Listen(64);
        accepting = AcceptClients();
        return Task.CompletedTask;
    }

    private async Task AcceptClients()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                await slots.WaitAsync(lifetime.Token);
                var client = await server.AcceptAsync(lifetime.Token);
                var task = ReadClient(client);
                lock (clients) clients.Add(task);
                _ = task.ContinueWith(t => { lock (clients) clients.Remove(t); },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (Exception) when (lifetime.IsCancellationRequested) { }
        catch { lost.TrySetResult(); }
    }

    private async Task ReadClient(Socket socket)
    {
        try { await Listen(socket); }
        finally { slots.Release(); }
    }

    private async Task Listen(Socket client)
    {
        using var stream = new NetworkStream(client,ownsSocket:true);
        var header = new byte[4];
        try
        {
            while (await stream.ReadAsync(header.AsMemory(0,1),lifetime.Token) != 0)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                await stream.ReadExactlyAsync(header.AsMemory(1),timeout.Token);
                int length = BinaryPrimitives.ReadInt32BigEndian(header);
                if (length is < 1 or > ReplicationEnvelope.MaxBytes) return;
                var body = new byte[length];
                await stream.ReadExactlyAsync(body,timeout.Token);
                await receive(body,lifetime.Token);
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        catch (Exception e) { log.LogWarning("Unix gateway event delivery failed ({Type}); resetting local subscribers.",e.GetType().Name); gap(); }
    }

    public async Task Publish(byte[] bytes, CancellationToken ct)
    {
        // Re-scan at publication time; no filesystem watcher race on startup, newly started peers or rename/rebind.
        var peers = Directory.EnumerateFileSystemEntries(directory,"*.sock").Where(p => p != bound).ToHashSet(StringComparer.Ordinal);
        foreach (var stale in writers.Keys.Where(p => !peers.Contains(p)).ToArray()) { writers[stale].Dispose(); writers.Remove(stale); }
        missed.IntersectWith(peers);
        var frame = Frame(bytes);
        foreach (var peer in peers)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                if (!writers.TryGetValue(peer,out var stream))
                {
                    var socket = new Socket(AddressFamily.Unix,SocketType.Stream,ProtocolType.Unspecified);
                    try { await socket.ConnectAsync(new UnixDomainSocketEndPoint(peer),timeout.Token); }
                    catch { socket.Dispose(); throw; }
                    writers[peer] = stream = new NetworkStream(socket,ownsSocket:true);
                }
                if (missed.Contains(peer)) { await stream.WriteAsync(Frame(ReplicationEnvelope.Gap(source)),timeout.Token); missed.Remove(peer); }
                await stream.WriteAsync(frame,timeout.Token);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or SocketException or OperationCanceledException)
            {
                if (writers.Remove(peer,out var stream)) stream.Dispose();
                if (missed.Add(peer)) log.LogWarning("Unix gateway peer unavailable; it will be reset when delivery resumes.");
            }
        }
    }

    private static byte[] Frame(byte[] bytes)
    {
        var frame = new byte[4+bytes.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame,bytes.Length);
        bytes.CopyTo(frame,4);
        return frame;
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        server.Dispose();
        if (accepting != null) await accepting;
        Task[] remaining;
        lock (clients) remaining = clients.ToArray();
        await Task.WhenAll(remaining);
        foreach (var writer in writers.Values) writer.Dispose();
        if (bound != null && File.Exists(bound)) File.Delete(bound);
        lifetime.Dispose(); slots.Dispose();
    }
}
