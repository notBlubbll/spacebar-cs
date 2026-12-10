// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text.Json;

namespace Spacebar.Server;

/// <summary>
/// Small end-to-end IPC test: starts the engine on a temp Unix socket, sends join + a synthetic
/// offer and asserts a well-formed answer with audio and video m-lines, then checks ping.
/// Run with <c>dotnet run -- --self-test</c>.
/// </summary>
public static class SfuIpcSelfTest
{
    public static async Task<int> RunAsync()
    {
        var socketPath = Path.Combine(Path.GetTempPath(), "sfu-" + Guid.NewGuid().ToString("N")[..10] + ".sock");
        var options = new SfuOptions
        {
            PublicIp = "127.0.0.1",
            PortMin = 52000,
            PortMax = 52100,
            IpcTransport = SfuIpcTransport.UnixSocket,
            IpcPath = socketPath,
            Log = message => Console.WriteLine("[sfu] " + message),
        };

        try
        {
            await using var engine = new SfuEngine(options);
            await using var server = new SfuIpcServer(options, engine);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var serverTask = server.RunAsync(cts.Token);

            for (var i = 0; i < 100 && !File.Exists(socketPath); i++) await Task.Delay(50, cts.Token);
            Assert(File.Exists(socketPath), "IPC socket was created");

            using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await client.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token);
            await using var stream = new NetworkStream(client, ownsSocket: false);

            await SendAsync(stream, new SfuIpcEnvelope
            {
                Id = "join-1",
                Type = "request",
                Payload = new SfuIpcPayload { Type = "join", ClientId = "peer-1" },
            }, cts.Token);
            var joined = await ReceiveAsync(stream, cts.Token);
            Assert(joined is not null, "join response received");
            Assert(joined!.Id == "join-1", "join response echoes the request id");
            Assert(joined.Payload.Type == "joined" && joined.Payload.ClientId == "peer-1", "join response is joined/peer-1");
            Assert(joined.Error is null, "join has no error");

            await SendAsync(stream, new SfuIpcEnvelope
            {
                Id = "offer-1",
                Type = "request",
                Payload = new SfuIpcPayload { Type = "offer", ClientId = "peer-1", Sdp = SyntheticOffer },
            }, cts.Token);
            var answer = await ReceiveAsync(stream, cts.Token);
            Assert(answer is not null, "offer response received");
            Assert(answer!.Id == "offer-1", "offer response echoes the request id");
            Assert(answer.Payload.Type == "answer", "offer response is an answer");
            Assert(!string.IsNullOrWhiteSpace(answer.Payload.Sdp), "answer carries SDP");
            var sdp = answer.Payload.Sdp!;
            Assert(sdp.Contains("m=audio ", StringComparison.Ordinal), "answer has an audio m-line");
            Assert(sdp.Contains("m=video ", StringComparison.Ordinal), "answer has a video m-line");
            Assert(sdp.Contains("a=ice-ufrag:", StringComparison.Ordinal), "answer has ICE ufrag");
            Assert(sdp.Contains("a=ice-pwd:", StringComparison.Ordinal), "answer has ICE pwd");
            Assert(sdp.Contains("a=fingerprint:", StringComparison.Ordinal), "answer has a DTLS fingerprint");
            Assert(sdp.Contains("a=candidate:", StringComparison.Ordinal), "answer has an ICE candidate");
            Assert(sdp.Contains("a=rtpmap:111 opus/48000/2", StringComparison.Ordinal), "answer negotiates Opus");
            Assert(sdp.Contains("a=rtpmap:103 H264/90000", StringComparison.Ordinal), "answer negotiates H264");

            await SendAsync(stream, new SfuIpcEnvelope
            {
                Id = "ping-1",
                Type = "request",
                Payload = new SfuIpcPayload { Type = "ping", ClientId = "peer-1" },
            }, cts.Token);
            var pong = await ReceiveAsync(stream, cts.Token);
            Assert(pong is not null && pong.Id == "ping-1" && pong.Payload.Type == "pong", "ping returns pong with the same id");

            cts.Cancel();
            try { await serverTask; } catch (OperationCanceledException) { }

            await SfuMediaSelfTest.RunAsync();
            await SfuSimulcastRtxSelfTest.RunAsync();
            Console.WriteLine("SELF-TEST PASSED");
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("SELF-TEST FAILED: " + e);
            return 1;
        }
        finally
        {
            try { if (File.Exists(socketPath)) File.Delete(socketPath); } catch { }
        }
    }

    private static void Assert(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException("assertion failed: " + what);
        Console.WriteLine("  ok: " + what);
    }

    private static async Task SendAsync(Stream stream, SfuIpcEnvelope message, CancellationToken ct)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message, SfuIpcJsonContext.Default.SfuIpcEnvelope);
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)body.Length);
        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }

    private static async Task<SfuIpcEnvelope?> ReceiveAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        if (!await ReadExactAsync(stream, header, ct)) return null;
        var length = BinaryPrimitives.ReadUInt32BigEndian(header);
        var body = new byte[length];
        if (!await ReadExactAsync(stream, body, ct)) return null;
        return JsonSerializer.Deserialize(body, SfuIpcJsonContext.Default.SfuIpcEnvelope);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[offset..], ct);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }

    private const string SyntheticOffer = "v=0\r\n" +
        "o=- 4611731400430051336 2 IN IP4 127.0.0.1\r\n" +
        "s=-\r\n" +
        "t=0 0\r\n" +
        "a=group:BUNDLE 0 1\r\n" +
        "a=ice-ufrag:remoteUfrag\r\n" +
        "a=ice-pwd:remotePwdRemotePwdRemotePwd12\r\n" +
        "a=fingerprint:sha-256 AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99:AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99\r\n" +
        "a=setup:active\r\n" +
        "m=audio 9 UDP/TLS/RTP/SAVPF 111\r\n" +
        "c=IN IP4 0.0.0.0\r\n" +
        "a=mid:0\r\n" +
        "a=sendrecv\r\n" +
        "a=rtcp-mux\r\n" +
        "a=rtpmap:111 opus/48000/2\r\n" +
        "a=fmtp:111 minptime=10;usedtx=1;useinbandfec=1\r\n" +
        "m=video 9 UDP/TLS/RTP/SAVPF 103 104\r\n" +
        "c=IN IP4 0.0.0.0\r\n" +
        "a=mid:1\r\n" +
        "a=sendrecv\r\n" +
        "a=rtcp-mux\r\n" +
        "a=rtpmap:103 H264/90000\r\n" +
        "a=fmtp:103 level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f\r\n" +
        "a=rtpmap:104 rtx/90000\r\n" +
        "a=fmtp:104 apt=103\r\n";
}
