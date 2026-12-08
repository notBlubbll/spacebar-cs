// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers;
using System.Net;
using System.Net.Sockets;

namespace Spacebar.Server;

internal sealed record PreviewDocument(Uri Url, string Mime, byte[] Bytes);
internal sealed class PreviewFailure(int status) : Exception("Preview origin request failed") { internal int Status => status; }

internal sealed class PublicPreviewHttp : IDisposable
{
    private readonly PreviewPolicy policy;
    private readonly HttpClient client;

    internal PublicPreviewHttp(PreviewPolicy policy, HttpMessageHandler? testHandler = null)
    {
        this.policy = policy;
        client = new(testHandler ?? new SocketsHttpHandler {
            AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None, UseCookies = false, UseProxy = false,
            PreAuthenticate = false, Credentials = null, ActivityHeadersPropagator = null, MaxConnectionsPerServer = 4,
            MaxResponseHeadersLength = 32, MaxResponseDrainSize = 0, ConnectTimeout = TimeSpan.FromSeconds(3),
            PooledConnectionLifetime = TimeSpan.FromMinutes(1), ConnectCallback = Connect
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    // Accept globally routed unicast only. Reject transition/tunnelling ranges rather than attempting to classify embedded addresses.
    internal static bool PublicAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var b = ip.GetAddressBytes();
        if (b.Length == 16)
        {
            if (ip.ScopeId != 0 || (b[0] & 0xe0) != 0x20) return false;
            return !(b[0] == 0x20 && (b[1] == 2 || b[1] == 1 && (b[2] < 2 || b[2] == 0x0d && b[3] == 0xb8)) ||
                     b[0] == 0x3f && b[1] == 0xff && (b[2] & 0xf0) == 0 || b[0] == 0x26 && b[1] == 0x20 && b[2] == 0 && b[3] == 0x4f);
        }
        if (b[0] is 0 or 10 or 127 or >= 224 || b[0] == 100 && (b[1] & 0xc0) == 64 || b[0] == 169 && b[1] == 254 ||
            b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168) return false;
        if (b[0] == 192 && (b[1] == 0 && b[2] is 0 or 2 || b[1] == 31 && b[2] == 196 || b[1] == 52 && b[2] == 193 ||
                             b[1] == 88 && b[2] == 99 || b[1] == 175 && b[2] == 48)) return false;
        return !(b[0] == 198 && (b[1] is 18 or 19 || b[1] == 51 && b[2] == 100) || b[0] == 203 && b[1] == 0 && b[2] == 113 ||
                 b[0] == 168 && b[1] == 63 && b[2] == 129 && b[3] == 16);
    }

    internal static IPAddress[] Vetted(IPAddress[] records) => records.Length is > 0 and <= 64 && records.All(PublicAddress) ? records : throw new PreviewFailure(403);

    private async ValueTask<Stream> Connect(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var peer = context.DnsEndPoint;
        if (!policy.AllowsHost(peer.Host, peer.Port)) throw new PreviewFailure(403);
        var addresses = Vetted(await Dns.GetHostAddressesAsync(peer.Host, ct));
        foreach (var ip in addresses)
        {
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try { await socket.ConnectAsync(new IPEndPoint(ip, peer.Port), ct); return new NetworkStream(socket, ownsSocket: true); }
            catch (SocketException) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new PreviewFailure(502);
    }

    internal async Task<PreviewDocument> Get(Uri uri, bool imageOnly, CancellationToken ct, bool proxy = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        for (int redirects = 0; redirects <= 3; redirects++)
        {
            if (!policy.Allows(uri)) throw new PreviewFailure(403);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri) { Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
            request.Headers.UserAgent.ParseAdd(proxy ? "SpacebarImageProxy/1.0.0 (+https://spacebar.chat)" : "Spacebar/1.0 (+https://spacebar.chat)");
            request.Headers.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            int status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308)
            {
                uri = policy.Target(response.Headers.Location?.OriginalString, uri) ?? throw new PreviewFailure(403);
                continue;
            }
            if (status != 200) throw new PreviewFailure(status is 404 or 410 ? status : 502);
            var h = response.Content.Headers;
            if (h.ContentEncoding.Any(e => !e.Equals("identity", StringComparison.OrdinalIgnoreCase))) throw new PreviewFailure(415);
            string mime = h.ContentType?.MediaType?.ToLowerInvariant() ?? "";
            bool html = mime is "text/html" or "application/xhtml+xml";
            if (html ? imageOnly : !PreviewImage.Supports(mime)) throw new PreviewFailure(415);
            int max = proxy ? PreviewPolicy.ProxyLimit : html ? Math.Min(512 * 1024, policy.DownloadLimit) : policy.DownloadLimit;
            if (h.ContentLength > max) throw new PreviewFailure(413);
            if (proxy && h.ContentLength == null) throw new PreviewFailure(502);
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var data = new MemoryStream();
            var buf = ArrayPool<byte>.Shared.Rent(32768);
            try
            {
                while (await stream.ReadAsync(buf.AsMemory(0, 32768), deadline.Token) is int n && n > 0)
                {
                    if (data.Length + n > max) throw new PreviewFailure(413);
                    data.Write(buf, 0, n);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buf, clearArray: true); }
            if (h.ContentLength.HasValue && data.Length != h.ContentLength || data.Length == 0) throw new PreviewFailure(502);
            return new(uri, mime, data.ToArray());
        }
        throw new PreviewFailure(502);
    }
    public void Dispose() => client.Dispose();
}
