// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 src/api/middlewares/{ExternalProxy,KlipyProxy}.ts and
// src/util/util/MediaProxy.ts (verifyExternalPath). Mounted in src/api/Server.ts as
//   app.get("/external/:hash/{*path}", ExternalProxy); app.get("/klipy/{*path}", KlipyProxy);
//
// Both proxies fetch URLs chosen by the client, so they reuse the address vetting the preview proxy already
// applies (PublicPreviewHttp.PublicAddress / Vetted): every address a host resolves to must be globally routed
// unicast before a socket is opened; loopback, private, link-local, CGNAT and transition ranges are refused.
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Spacebar.Server;

public static class ExternalMediaRoutes
{
    /// <summary>Maps GET /external/{hash}/{*path} (signed, any public media URL) and GET /klipy/{*path} (two fixed Klipy hosts).</summary>
    public static void MapExternalMedia(this WebApplication app)
    {
        var policy = new ExternalMediaPolicy(app.Configuration);
        // One client per proxy for the lifetime of the host; both are disposed with the application.
        var external = new ExternalMediaProxy(policy, true);
        var klipy = new ExternalMediaProxy(policy, false);
        app.Lifetime.ApplicationStopped.Register(external.Dispose);
        app.Lifetime.ApplicationStopped.Register(klipy.Dispose);
        // Express answers HEAD for an app.get route; MapGet in ASP.NET does not, so both
        // proxies are mapped explicitly for GET and HEAD. /media/external is rigel-server's alias
        // (src/routes/media.rs) for the same signed proxy; the signature prefix travels with the route.
        foreach (var prefix in new[] { "/external/", "/media/external/" })
            app.MapMethods(prefix + "{hash}/{*path}", ["GET", "HEAD"], (Func<HttpContext, Task<IResult>>)(http => external.Handle(http, prefix)));
        app.MapMethods("/klipy/{*path}", ["GET", "HEAD"], (Func<HttpContext, Task<IResult>>)(http => klipy.Handle(http, "/klipy/")));
    }
}

internal sealed class ExternalMediaPolicy(IConfiguration configuration)
{
    internal bool ThirdParty => configuration.GetValue("Spacebar:externalRequests:thirdParty", false);
    // Upstream security.allowPrivateNetworkRequests: an explicit operator opt-out from the public-address rule.
    internal bool AllowPrivateNetwork => configuration.GetValue("Spacebar:Security:allowPrivateNetworkRequests", false);
    internal int CacheSeconds => configuration.GetValue("Spacebar:Cdn:proxyCacheHeaderSeconds", 86400);

    // Upstream signs the path with HMAC-SHA1 keyed by security.requestSignature (MediaProxy.ts signExternalPath).
    // Resolved in the same order as the CDN's CdnPolicy: native configuration first, then the dbo.config row.
    internal static async Task<string> Secret(HttpContext http)
    {
        var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
        if (configuration["Spacebar:Security:requestSignature"] is { Length: > 0 } configured) return configured;
        try
        {
            await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT [value] FROM dbo.config WHERE [key]=N'security_requestSignature' AND [value] IS NOT NULL";
            if (await cmd.ExecuteScalarAsync(http.RequestAborted) is not string json) return "";
            using var document = System.Text.Json.JsonDocument.Parse(json);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.String ? document.RootElement.GetString() ?? "" : document.RootElement.ToString();
        }
        catch (Microsoft.Data.SqlClient.SqlException) { return ""; }
    }

    // Node's base64url digest drops the trailing '=' padding (MediaProxy.ts signExternalPath). Keep both so a
    // padded signature still matches, and compare equal-length inputs only.
    internal static string Sign(string secret, string path) => Convert.ToBase64String(HMACSHA1.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(path)))
        .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    internal static bool Verify(string hash, string path, string secret)
    {
        if (secret.Length == 0) return false;
        var given = hash.TrimEnd('=');
        string expected = Sign(secret, path);
        return given.Length == expected.Length && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(given), Encoding.ASCII.GetBytes(expected));
    }
}

internal sealed class ExternalMediaProxy : IDisposable
{
    private const int ExternalMaxSize = 50 * 1024 * 1024, KlipyMaxSize = 32 * 1024 * 1024;
    // Only formats a browser renders without running script are ever served back from this origin.
    private static readonly Regex ProxiedMedia = new("^(image/(png|jpeg|gif|webp|avif|apng|bmp|x-icon|vnd\\.microsoft\\.icon)|video/[\\w.+-]+|audio/[\\w.+-]+)(;|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex KlipyMedia = new("^(image/(?:png|jpeg|gif|webp|avif)|video/(?:mp4|webm))(?:;|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex KlipyPath = new("^[\\w\\-./%]+$", RegexOptions.CultureInvariant);
    private static readonly Regex Range = new("^bytes=\\d*-\\d*$", RegexOptions.CultureInvariant);
    private static readonly string[] PassThrough = ["Content-Type", "Content-Length", "Content-Range", "Accept-Ranges", "Last-Modified", "ETag"];
    private static readonly string[] KlipyHosts = ["static.klipy.com", "static2.klipy.com"];

    private readonly ExternalMediaPolicy policy;
    private readonly bool external;
    private readonly HttpClient client;
    private static int externalActive, klipyActive;

    internal ExternalMediaProxy(ExternalMediaPolicy policy, bool external)
    {
        this.policy = policy;
        this.external = external;
        client = new(new SocketsHttpHandler {
            AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None, UseCookies = false, UseProxy = false,
            Credentials = null, PreAuthenticate = false, ActivityHeadersPropagator = null, MaxConnectionsPerServer = 8,
            MaxResponseHeadersLength = 32, MaxResponseDrainSize = 0, ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(1), ConnectCallback = Connect }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal async Task<IResult> Handle(HttpContext http, string routePrefix)
    {
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'; img-src 'self' data: blob:; media-src 'self' blob:; style-src 'unsafe-inline'; frame-ancestors 'none'";
        // The signature covers the raw escaped bytes, exactly as the preview proxy does, not decoded route values.
        string? raw = http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()?.RawTarget;
        string prefix = http.Request.PathBase.ToUriComponent() + routePrefix;
        if (raw == null || raw.Length > PreviewPolicy.MaxUrlLength + 160 || !raw.StartsWith(prefix, StringComparison.Ordinal)) return Results.Text("Invalid signature", statusCode: 403);
        int query = raw.IndexOf('?');
        string rest = raw[prefix.Length..(query >= 0 ? query : raw.Length)];

        Uri target;
        if (external)
        {
            int slash = rest.IndexOf('/');
            if (slash < 0) return Results.Text("Invalid signature", statusCode: 403);
            string hash = rest[..slash], path = rest[(slash + 1)..];
            if (!ExternalMediaPolicy.Verify(hash, path, await ExternalMediaPolicy.Secret(http))) return Results.Text("Invalid signature", statusCode: 403);
            // Upstream lays the URL out as [<encoded query>/]<protocol>/<host>/<path> (MediaProxy.ts externalProxyPath).
            var segments = path.Split('/');
            string search = segments[0].StartsWith("%3F", StringComparison.OrdinalIgnoreCase) ? Uri.UnescapeDataString(segments[0]) : "";
            if (search.Length > 0) segments = segments[1..];
            if (segments.Length < 2 || segments[0] is not ("https" or "http")) return Results.Text("Invalid protocol", statusCode: 400);
            if (!Uri.TryCreate($"{segments[0]}://{segments[1]}/{string.Join('/', segments.Skip(2))}{search}", UriKind.Absolute, out target) || target.UserInfo.Length > 0)
                return Results.Text("Invalid media URL", statusCode: 400);
        }
        else
        {
            string path = rest;
            if (path.Length > 2048 || !KlipyPath.IsMatch(path) || path.Contains("..", StringComparison.Ordinal)) return Results.Text("Invalid path", statusCode: 400);
            // Config wins when set; otherwise the operator toggle in dbo.config (externalRequests_thirdParty) applies.
            if (!policy.ThirdParty && !await ExternalRequestPolicy.ThirdPartyAsync(http)) return Results.Text("External media requests are disabled", statusCode: 503);
            // The path is appended to two fixed hosts; it can never select another host.
            if (!Uri.TryCreate("https://" + KlipyHosts[0] + "/" + path, UriKind.Absolute, out target)) return Results.Text("Invalid path", statusCode: 400);
        }

        // Range is a non-nullable StringValues whose ToString() is empty when the header is absent.
        string range = http.Request.Headers.Range.ToString();
        if (range.Length > 0 && (range.Length > 1024 || !external && !Range.IsMatch(range))) return Results.Text("Invalid range", statusCode: 400);
        // Upstream limits concurrency per proxy (32 external, 4 Klipy) and answers 503 beyond it.
        int active = external ? Interlocked.Increment(ref externalActive) : Interlocked.Increment(ref klipyActive);
        int limit = external ? 32 : 4;
        if (active > limit)
        {
            if (external) Interlocked.Decrement(ref externalActive); else Interlocked.Decrement(ref klipyActive);
            http.Response.Headers.RetryAfter = "1";
            // ExternalProxy.ts:10 says "Media proxy is busy"; KlipyProxy.ts:13 says "Media capacity is busy".
            return Results.Text(external ? "Media proxy is busy" : "Media capacity is busy", statusCode: 503);
        }
        bool head = HttpMethods.IsHead(http.Request.Method);
        try { return await Fetch(http, target, range, head); }
        finally { if (external) Interlocked.Decrement(ref externalActive); else Interlocked.Decrement(ref klipyActive); }
    }

    private async Task<IResult> Fetch(HttpContext http, Uri target, string range, bool head)
    {
        var ct = http.RequestAborted;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            // The Klipy proxy tries each fixed host in turn and treats 404 as "try the next one".
            foreach (var host in external ? new[] { target.IdnHost } : KlipyHosts)
            {
                var uri = external ? target : new Uri("https://" + host + target.PathAndQuery);
                using var request = new HttpRequestMessage(head ? HttpMethod.Head : HttpMethod.Get, uri) { Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
                request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Spacebar)");
                request.Headers.Accept.ParseAdd("image/*,video/*,audio/*");
                if (range.Length > 0) request.Headers.TryAddWithoutValidation("range", range);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                int status = (int)response.StatusCode;
                if (!external && status == 404) continue;
                if (!response.IsSuccessStatusCode) return Results.Text($"Media proxy responded with {status}", statusCode: status);
                string mime = response.Content.Headers.ContentType?.MediaType ?? "";
                if (!(external ? ProxiedMedia : KlipyMedia).IsMatch(mime)) return Results.Text("Unsupported media type", statusCode: 415);
                // discord-oss ExternalProxy.ts ?format: a video is turned into a JPEG frame; with no
                // decoder wired the extraction always fails, so match its failure path exactly.
                // Images keep flowing through the normal proxy.
                if (http.Request.Query.ContainsKey("format") && mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
                    return Results.Text("Unable to render a preview frame", statusCode: 415);
                int max = external ? ExternalMaxSize : KlipyMaxSize;
                if (response.Content.Headers.ContentLength > max) return Results.Text("Media response too large", statusCode: 413);
                if (head)
                {
                    // KlipyProxy.ts:61: HEAD forwards the headers and sends no body.
                    http.Response.StatusCode = status;
                    http.Response.ContentType = response.Content.Headers.ContentType?.ToString() ?? mime;
                    foreach (var header in PassThrough)
                    {
                        string? value = header switch {
                            "Content-Type" => response.Content.Headers.ContentType?.ToString(),
                            "Content-Length" => response.Content.Headers.ContentLength?.ToString(CultureInfo.InvariantCulture),
                            _ => response.Headers.TryGetValues(header, out var top) ? top.FirstOrDefault() : response.Content.Headers.TryGetValues(header, out var content) ? content.FirstOrDefault() : null };
                        if (value != null) http.Response.Headers[header] = value;
                    }
                    http.Response.Headers.CacheControl = $"public, max-age={policy.CacheSeconds}";
                    http.Response.Headers.AccessControlAllowOrigin = "*";
                    http.Response.Headers["Cross-Origin-Resource-Policy"] = "cross-origin";
                    return Results.Empty;
                }
                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                var body = await MediaStore.ReadBounded(stream, max, deadline.Token);
                http.Response.StatusCode = status;
                foreach (var header in PassThrough)
                {
                    string? value = header switch {
                        "Content-Type" => response.Content.Headers.ContentType?.ToString(),
                        "Content-Length" => body.Length.ToString(CultureInfo.InvariantCulture),
                        _ => response.Headers.TryGetValues(header, out var top) ? top.FirstOrDefault() : response.Content.Headers.TryGetValues(header, out var content) ? content.FirstOrDefault() : null };
                    if (value != null) http.Response.Headers[header] = value;
                }
                http.Response.Headers.CacheControl = $"public, max-age={policy.CacheSeconds}";
                http.Response.Headers.AccessControlAllowOrigin = "*";
                http.Response.Headers["Cross-Origin-Resource-Policy"] = "cross-origin";
                return Results.Bytes(body, mime);
            }
            return Results.Text("Not found", statusCode: 404);
        }
        catch (PreviewFailure e) { return Results.StatusCode(e.Status); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Results.Text("Unable to reach media proxy", statusCode: 502); }
        catch (Exception e) when (e is HttpRequestException or IOException or SocketException) { return Results.Text("Unable to reach media proxy", statusCode: 502); }
    }

    // The connection callback is the real gate: resolve, vet every address (the preview proxy's own rule) and
    // refuse before a socket exists when any of them is private, loopback or otherwise not globally routed.
    // An operator can explicitly waive this with security.allowPrivateNetworkRequests, as upstream allows.
    private async ValueTask<Stream> Connect(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var peer = context.DnsEndPoint;
        IPAddress[] addresses;
        if (IPAddress.TryParse(peer.Host, out var literal))
        {
            if (!policy.AllowPrivateNetwork && !PublicPreviewHttp.Vetted([literal]).Any()) throw new PreviewFailure(403);
            addresses = [literal];
        }
        else
        {
            addresses = await Dns.GetHostAddressesAsync(peer.Host, ct);
            if (!policy.AllowPrivateNetwork) addresses = PublicPreviewHttp.Vetted(addresses);
        }
        foreach (var ip in addresses)
        {
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try { await socket.ConnectAsync(new IPEndPoint(ip, peer.Port), ct); return new NetworkStream(socket, ownsSocket: true); }
            catch (SocketException) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new PreviewFailure(502);
    }

    public void Dispose() => client.Dispose();
}
