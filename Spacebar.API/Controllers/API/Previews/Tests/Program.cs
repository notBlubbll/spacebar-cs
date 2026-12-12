// SPDX-License-Identifier: AGPL-3.0-or-later
// Exercises the previews SSRF/signature boundary with synthetic HTTP handlers (no real network),
// then the real worker loop against a disposable SQL Server LocalDB database whose rows are created
// by the actual built host over HTTP, so schema and permission plumbing are never hand-faked.
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Spacebar.Server;

int failures = 0;
void Check(bool condition, string what)
{
    if (condition) return;
    failures++;
    Console.Error.WriteLine("FAIL: " + what);
}
Func<string, Task>? pendingImageProxyCheck = null;

IConfiguration Config(params (string Key, string? Value)[] extra)
{
    // Build via indexer assignment (last-value-wins), not Concat: MemoryConfigurationProvider's
    // constructor uses Dictionary.Add internally and throws on a repeated key instead of overriding it.
    var data = new Dictionary<string, string?> {
        ["Spacebar:Previews:Enabled"] = "true",
        ["Spacebar:Previews:AllowedOrigins:0"] = "https://example.test",
        ["Spacebar:Previews:AllowedOrigins:1"] = "https://cdn.example.test",
        ["Spacebar:Previews:SigningKey"] = "unit-test-signing-key-not-for-production-use!!",
        ["Spacebar:Previews:ProxyBaseUrl"] = "https://cdn.example.test/imageproxy",
    };
    foreach (var (key, value) in extra) data[key] = value;
    return new ConfigurationBuilder().AddInMemoryCollection(data).Build();
}

// ---- Section A: pure logic -------------------------------------------------------------------
{
    bool Public(string ip) => PublicPreviewHttp.PublicAddress(IPAddress.Parse(ip));
    Check(Public("8.8.8.8"), "public IPv4 accepted");
    Check(Public("93.184.216.34"), "public IPv4 (example.com range) accepted");
    Check(!Public("10.0.0.1"), "RFC1918 10/8 rejected");
    Check(!Public("192.168.1.1"), "RFC1918 192.168/16 rejected");
    Check(!Public("172.16.0.5"), "RFC1918 172.16/12 rejected");
    Check(!Public("127.0.0.1"), "loopback rejected");
    Check(!Public("169.254.1.1"), "link-local rejected");
    Check(!Public("100.64.0.1"), "CGNAT 100.64/10 rejected");
    Check(!Public("224.0.0.1"), "multicast rejected");
    Check(!Public("192.0.2.1"), "TEST-NET-1 rejected");
    Check(!Public("198.51.100.1"), "TEST-NET-2 rejected");
    Check(!Public("203.0.113.1"), "TEST-NET-3 rejected");
    Check(!Public("::1"), "IPv6 loopback rejected");
    Check(!Public("fe80::1"), "IPv6 link-local rejected");
    Check(!Public("fc00::1"), "IPv6 unique-local rejected");
    Check(!Public("2001:db8::1"), "IPv6 documentation prefix rejected");
    Check(!Public("2002::1"), "6to4 prefix rejected");
    Check(Public("2001:4860:4860::8888"), "public IPv6 (Google DNS range) accepted");
    Check(Public("2607:f8b0:4005:809::200e"), "public IPv6 (2600::/12-style) accepted");

    try { PublicPreviewHttp.Vetted([]); Check(false, "empty DNS result should throw"); } catch (PreviewFailure) { }
    try { PublicPreviewHttp.Vetted([IPAddress.Parse("8.8.8.8"), IPAddress.Parse("10.0.0.1")]); Check(false, "mixed public/private DNS result should throw"); } catch (PreviewFailure e) { Check(e.Status == 403, "mixed DNS result throws 403"); }
    Check(PublicPreviewHttp.Vetted([IPAddress.Parse("8.8.8.8"), IPAddress.Parse("1.1.1.1")]).Length == 2, "all-public DNS result is returned unchanged");
    try { PublicPreviewHttp.Vetted(Enumerable.Range(0, 65).Select(_ => IPAddress.Parse("8.8.8.8")).ToArray()); Check(false, "oversized DNS result should throw"); } catch (PreviewFailure) { }

    foreach (var (origins, reason) in new[] {
        (new[] { "http://example.test" }, "http (not https) origin"),
        (new[] { "https://example.test/path" }, "origin with a path"),
        (new[] { "https://example.test:8443" }, "origin on a non-443 port"),
        (new[] { "https://1.2.3.4" }, "origin that is a literal IP"),
    })
    {
        try
        {
            _ = new PreviewPolicy(Config(("Spacebar:Previews:AllowedOrigins:0", origins[0]), ("Spacebar:Previews:AllowedOrigins:1", null)));
            Check(false, "rejects " + reason);
        }
        catch (InvalidOperationException) { }
    }
    try { _ = new PreviewPolicy(Config(("Spacebar:Previews:SigningKey", "short"))); Check(false, "rejects a signing key under 32 bytes"); } catch (InvalidOperationException) { }
    try { _ = new PreviewPolicy(Config(("Spacebar:Previews:AllowedOrigins:0", null), ("Spacebar:Previews:AllowedOrigins:1", null))); Check(false, "rejects no allowed origins"); } catch (InvalidOperationException) { }
    Check(!new PreviewPolicy(Config(("Spacebar:Previews:Enabled", "false"))).Enabled, "a disabled policy never requires configuration");

    var policy = new PreviewPolicy(Config());
    Check(policy.Target("https://example.test/a?x=1#frag") is { Fragment.Length: 0 } u1 && u1.AbsoluteUri == "https://example.test/a?x=1", "fragment stripped from a target URL");
    Check(policy.Target("https://evil.test/a") is null, "disallowed host rejected as a target");
    Check(policy.Target("/rel", new Uri("https://example.test/dir/")) is { Host: "example.test" } u2 && u2.AbsolutePath == "/rel", "relative target resolves against its basis host");
    Check(policy.Target("/rel", new Uri("https://evil.test/dir/")) is null, "relative target against a disallowed basis is rejected");
    Check(policy.Target(new string('a', 3000)) is null, "an overlong target URL is rejected");
    Check(policy.Target("https://example.test/a\\b") is null, "a target URL containing a backslash is rejected");

    var imageUrl = policy.ImageUrl(new Uri("https://example.test/pic.png"), 4000, 4000);
    Check(imageUrl.StartsWith("https://cdn.example.test/imageproxy/", StringComparison.Ordinal), "the proxy URL uses the configured base");
    Check(imageUrl.Contains("/1000x1000/example.test/pic.png", StringComparison.Ordinal), "oversized dimensions are clamped to the configured maximum");
    var parts = imageUrl["https://cdn.example.test/imageproxy/".Length..].Split('/', 2);
    Check(policy.ValidSignature(parts[1], parts[0]), "a freshly generated proxy signature validates");
    Check(!policy.ValidSignature(parts[1] + "x", parts[0]), "a tampered path invalidates the signature");
    Check(!policy.ValidSignature(parts[1], "AAAAAAAAAAAAAAAAAAAAAAAAAAAA"), "a wrong signature is rejected");

    using var dummyHttp = new PublicPreviewHttp(policy, new FixtureHttpMessageHandler([], new())); // never actually invoked by Extract()
    var generator = new PreviewGenerator(policy, dummyHttp);
    var extracted = generator.Extract("See `https://evil.test/ignored-codespan` and <https://evil.test/ignored-bracket> then " +
        "https://example.test/a, https://example.test/a (duplicate), https://evil.test/blocked, and https://example.test/b.").ToArray();
    Check(extracted.Length == 2, "link extraction ignores code spans, bracketed links, duplicates and disallowed hosts");
    Check(extracted.All(u => u.Host == "example.test"), "every extracted link is on an allowed host");
    Check(generator.Extract(new string('x', 2_000_000) + " https://example.test/a").Count() == 0, "oversized message content yields no extracted links");

    var cache = new PreviewCache(policy, new SpacebarSnowflake(Config()));
    var source = new Uri("https://example.test/a");
    var rich = new JsonObject {
        ["url"] = source.AbsoluteUri, ["type"] = "rich", ["title"] = "T", ["description"] = "D", ["color"] = 16711680,
        ["thumbnail"] = new JsonObject { ["url"] = "https://example.test/thumb.png", ["width"] = 100, ["height"] = 50 },
        ["video"] = new JsonObject { ["url"] = "https://evil.test/video.mp4", ["width"] = 10, ["height"] = 10 },
        ["provider"] = new JsonObject { ["name"] = "Example", ["url"] = "https://evil.test/redirect-me" },
        ["fields"] = new JsonArray(new JsonObject { ["name"] = "N", ["value"] = "V", ["inline"] = true }),
    };
    var rehydrated = cache.Rehydrate(source, rich);
    Check(rehydrated != null, "a well-formed cached card rehydrates");
    Check(rehydrated!["thumbnail"]!["proxy_url"]!.ToString().StartsWith("https://cdn.example.test/imageproxy/", StringComparison.Ordinal), "rehydration recomputes the proxy URL rather than trusting a stored one");
    Check(rehydrated["video"] == null, "a video pointed at a disallowed/non-YouTube host is dropped");
    Check(rehydrated["provider"]!["url"] == null, "a provider URL on a disallowed host is dropped");
    var videoTyped = new JsonObject { ["url"] = source.AbsoluteUri, ["type"] = "video", ["title"] = "A video", ["video"] = new JsonObject { ["url"] = "https://evil.test/video.mp4", ["width"] = 10, ["height"] = 10 } };
    Check(cache.Rehydrate(source, videoTyped) is { } demoted && demoted["video"] == null && demoted["type"]!.ToString() == "link", "a card typed 'video' whose video is dropped is demoted to a link card rather than kept with a missing video");
    Check(cache.Rehydrate(source, new JsonObject { ["url"] = "https://evil.test/a", ["type"] = "link" }) is null, "a cached card whose own URL no longer matches an allowed host is dropped");
    Check(cache.Rehydrate(source, new JsonObject { ["url"] = source.AbsoluteUri, ["type"] = "not-a-real-type" }) is null, "a cached card with an unrecognised type is dropped");
    Console.WriteLine("PASS host/IP allowlisting, policy construction, signed proxy URLs and cache rehydration sanitization");
}

// ---- Section B: synthetic HTTP handler (no sockets, no DNS) ----------------------------------
{
    // Encoded with this exact SkiaSharp build (rather than a hardcoded 1x1 blob some SkiaSharp
    // versions decode but fail to re-scale/re-encode as a degenerate single-pixel image).
    using var seed = new SkiaSharp.SKBitmap(new SkiaSharp.SKImageInfo(4, 4, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Premul));
    seed.Erase(new SkiaSharp.SKColor(10, 20, 30, 255));
    using var seedImage = SkiaSharp.SKImage.FromBitmap(seed);
    using var seedPng = seedImage.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
    var png = seedPng.ToArray();
    const string html = """
        <html><head>
        <meta property="og:title" content="A title"/>
        <meta property="og:description" content="A description"/>
        <meta property="og:image" content="/thumb.png"/>
        <meta property="og:site_name" content="Example"/>
        </head><body>ignored</body></html>
        """;
    var requested = new List<string>();
    var fixtureHandler = new FixtureHttpMessageHandler(requested, new() {
        ["https://example.test/article"] = () => Html(html),
        ["https://example.test/thumb.png"] = () => Binary(png, "image/png"),
        ["https://example.test/redirect"] = () => Redirect("https://example.test/article"),
        ["https://example.test/redirect-away"] = () => Redirect("https://evil.test/payload"),
        ["https://example.test/huge"] = () => Oversized(),
        ["https://example.test/script"] = () => Binary("alert(1)"u8.ToArray(), "application/javascript"),
        ["https://example.test/missing"] = () => new HttpResponseMessage(HttpStatusCode.NotFound),
    });
    var policy = new PreviewPolicy(Config());
    using var http = new PublicPreviewHttp(policy, fixtureHandler);
    var generator = new PreviewGenerator(policy, http);

    var article = await generator.Generate(new Uri("https://example.test/article"), default);
    Check(article?["title"]?.ToString() == "A title" && article["description"]?.ToString() == "A description", "a real HTML document yields the expected link card");
    Check(article!["thumbnail"]!["url"]!.ToString() == "https://example.test/thumb.png" && (int)article["thumbnail"]!["width"]! == 4 && (int)article["thumbnail"]!["height"]! == 4,
        "a relative og:image is resolved and its real decoded dimensions are used, not a claimed value");
    Check(article["thumbnail"]!["proxy_url"]!.ToString().StartsWith("https://cdn.example.test/imageproxy/", StringComparison.Ordinal), "the thumbnail is served through the signed proxy, never the origin URL directly");

    var direct = await generator.Generate(new Uri("https://example.test/thumb.png"), default);
    Check(direct?["type"]?.ToString() == "image" && (int)direct["thumbnail"]!["width"]! == 4, "a direct image URL yields an image embed with decoded dimensions");

    try
    {
        var scaled = PreviewImage.Scale(new PreviewDocument(new Uri("https://example.test/thumb.png"), "image/png", png), 50, 50, default);
        Check(scaled.Mime == "image/png" && scaled.Bytes.Length > 0, "PreviewImage.Scale decodes and re-encodes a small PNG to a larger canvas");
    }
    catch (PreviewFailure ex) { Check(false, $"PreviewImage.Scale threw PreviewFailure(status={ex.Status})"); }
    catch (Exception ex) { Check(false, "PreviewImage.Scale threw " + ex); }

    var redirected = await generator.Generate(new Uri("https://example.test/redirect"), default);
    Check(redirected?["title"]?.ToString() == "A title", "a same-allowlist redirect is followed");

    try { await http.Get(new Uri("https://example.test/redirect-away"), false, default); Check(false, "a redirect off the allowlist should be rejected"); }
    catch (PreviewFailure e) { Check(e.Status == 403, "a redirect off the allowlist fails closed with 403"); }
    Check(!requested.Contains("https://evil.test/payload"), "a disallowed redirect target is never actually requested");

    try { await http.Get(new Uri("https://example.test/huge"), false, default); Check(false, "an oversized response should be rejected"); }
    catch (PreviewFailure e) { Check(e.Status == 413, "an oversized response is rejected for its size, not silently truncated"); }

    try { await http.Get(new Uri("https://example.test/script"), false, default); Check(false, "a non-image/html content type should be rejected"); }
    catch (PreviewFailure e) { Check(e.Status == 415, "script/unsupported content types are rejected"); }

    try { await http.Get(new Uri("https://example.test/missing"), false, default); Check(false, "a 404 origin should surface as a failure"); }
    catch (PreviewFailure e) { Check(e.Status == 404, "origin status codes are preserved for 404"); }

    // Generate() is a fetch-and-build-one-card primitive: it propagates PreviewFailure rather than
    // swallowing it. MessagePreviewService.Process is the layer that catches this per URL and moves on
    // to the next link instead of failing the whole message (exercised for real in RunDatabaseWorkerTest).
    try { await generator.Generate(new Uri("https://example.test/missing"), default); Check(false, "Generate should propagate a failed fetch rather than silently returning no embed"); }
    catch (PreviewFailure e) { Check(e.Status == 404, "Generate preserves the origin failure status for its caller to handle"); }
    Console.WriteLine("PASS HTML/image fetch, relative resolution, redirect allowlisting, and size/type bounds (all via a synthetic handler, no real network)");
    pendingImageProxyCheck = connectionString => RunImageProxyCheck(fixtureHandler, policy, connectionString);
}

async Task RunImageProxyCheck(FixtureHttpMessageHandler fixtureHandler, PreviewPolicy policy, string connectionString)
{
    // The image proxy endpoint needs MessagePreviewService.StartAsync's real PreviewPolicy.LoadAsync,
    // which (when enabled) always opens a SQL connection — so this runs against the real disposable
    // database once it is migrated, rather than against a hand-assigned policy/transport.
    var config = Config(("ConnectionStrings:Spacebar", connectionString));
    using var service = new MessagePreviewService(config, new SpacebarDatabase(config), new SpacebarSnowflake(config), new SpacebarEvents(), NullLogger<MessagePreviewService>.Instance, p => new PublicPreviewHttp(p, fixtureHandler));
    await service.StartAsync(default);
    try
    {
        var endpoint = new ImageProxy(service);
        var proxyBuilder = WebApplication.CreateBuilder();
        proxyBuilder.Logging.ClearProviders();
        proxyBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        proxyBuilder.Services.AddSingleton(endpoint);
        await using var proxyApp = proxyBuilder.Build();
        proxyApp.MapGet("/imageproxy/{hash}/{size}/{**origin}", (HttpContext ctx, ImageProxy proxy) => proxy.Handle(ctx));
        await proxyApp.StartAsync();
        string loopback = proxyApp.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        using var loopbackClient = new HttpClient();

        async Task<(byte[] Body, int Status, Dictionary<string, string> Headers)> InvokeProxy(string signedUrl)
        {
            using var response = await loopbackClient.GetAsync(loopback + new Uri(signedUrl).PathAndQuery);
            var headers = response.Headers.Concat(response.Content.Headers)
                .ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            return (await response.Content.ReadAsByteArrayAsync(), (int)response.StatusCode, headers);
        }

        var signedUrl = policy.ImageUrl(new Uri("https://example.test/thumb.png"), 50, 50);
        var (ok, okStatus, okHeaders) = await InvokeProxy(signedUrl);
        if (okStatus != 200) Console.Error.WriteLine($"DIAGNOSTIC image proxy status={okStatus} body={Encoding.UTF8.GetString(ok)}");
        Check(okStatus == 200 && ok.Length > 0 && ok[0] == 0x89 && Encoding.ASCII.GetString(ok, 1, 3) == "PNG", "the image proxy serves a decoded, re-encoded PNG for a validly signed request");
        Check(okHeaders.GetValueOrDefault("content-type", "").StartsWith("image/png", StringComparison.Ordinal), "the image proxy reports the re-encoded content type");
        Check(okHeaders.GetValueOrDefault("cache-control", "").StartsWith("public, max-age=", StringComparison.Ordinal), "the image proxy sets a public cache control");
        Check(okHeaders.GetValueOrDefault("x-content-type-options") == "nosniff", "the image proxy sets nosniff");
        Check(okHeaders.GetValueOrDefault("content-security-policy", "").Contains("sandbox", StringComparison.Ordinal), "the image proxy sets the sandbox CSP");
        var tampered = signedUrl[..^1] + (signedUrl[^1] == 'a' ? 'b' : 'a');
        Check((await InvokeProxy(tampered)).Status == 403, "the image proxy rejects a request whose path does not match its signature");
        // Signed for a host never in AllowedOrigins: proves the endpoint independently re-checks the host at
        // request time rather than trusting that only policy.Target()-validated URLs are ever signed.
        var evilSigned = policy.ImageUrl(new Uri("https://evil.test/thumb.png"), 50, 50);
        Check((await InvokeProxy(evilSigned)).Status == 403, "a validly signed request for a disallowed host is still rejected");
        await proxyApp.StopAsync();
        Console.WriteLine("PASS image proxy signature and host enforcement (served by a real ASP.NET Core loopback host)");
    }
    finally { await service.StopAsync(default); }
}

// ---- Section C: the real worker loop against a disposable database --------------------------
await RealDatabaseWorkerTest();
if (failures > 0) throw new Exception($"{failures} preview check(s) failed.");
Console.WriteLine("All preview checks passed.");
return;

static HttpResponseMessage Html(string body) => Binary(Encoding.UTF8.GetBytes(body), "text/html");
static HttpResponseMessage Binary(byte[] bytes, string mime)
{
    var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
    response.Content.Headers.ContentType = new MediaTypeHeaderValue(mime);
    response.Content.Headers.ContentLength = bytes.Length;
    return response;
}
static HttpResponseMessage Oversized()
{
    var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
    response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
    response.Content.Headers.ContentLength = 50 * 1024 * 1024;
    return response;
}
static HttpResponseMessage Redirect(string location)
{
    var response = new HttpResponseMessage(HttpStatusCode.Found);
    response.Headers.Location = new Uri(location);
    return response;
}

async Task RealDatabaseWorkerTest()
{
    string instance = @"(localdb)\MSSQLLocalDB";
    string database = "SpacebarCheck_" + Guid.NewGuid().ToString("N");
    void Sql(string db, string text)
    {
        string script = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sql");
        File.WriteAllText(script, "SET NOCOUNT ON; " + text + ";\nGO\n");
        try
        {
            var psi = new ProcessStartInfo("sqlcmd", $"-S \"{instance}\" -d \"{db}\" -E -C -b -l 90 -i \"{script}\"") { RedirectStandardError = true, RedirectStandardOutput = true };
            using var proc = Process.Start(psi)!;
            proc.WaitForExit(60000);
            if (proc.ExitCode != 0) throw new Exception("sqlcmd failed: " + proc.StandardError.ReadToEnd() + proc.StandardOutput.ReadToEnd());
        }
        finally { File.Delete(script); }
    }
    Process.Start(new ProcessStartInfo("sqllocaldb", "start MSSQLLocalDB") { RedirectStandardOutput = true, RedirectStandardError = true })!.WaitForExit(30000);
    Sql("master", "CREATE DATABASE [" + database + "]");
    string workdir = Path.Combine(Path.GetTempPath(), "previews-check-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(workdir);
    try
    {
        string connectionString = $"Server={instance};Database={database};Integrated Security=true;TrustServerCertificate=true";
        string keyPath = Path.Combine(workdir, "signing.pem");
        using (var ec = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP521))
            File.WriteAllText(keyPath, ec.ExportECPrivateKeyPem());
        // The built combined host; required to fabricate schema-correct fixtures via its own real endpoints.
        string hostDll = Environment.GetEnvironmentVariable("SPACEBAR_SERVER_DLL") ?? throw new InvalidOperationException("Set SPACEBAR_SERVER_DLL to the built combined Spacebar.Server.dll.");
        int port = GetFreePort();
        string origin = $"http://127.0.0.1:{port}";
        var psi = new ProcessStartInfo("dotnet", $"\"{hostDll}\"")
        {
            WorkingDirectory = workdir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            EnvironmentVariables = {
                ["ConnectionStrings__Spacebar"] = connectionString,
                ["ASPNETCORE_URLS"] = origin,
                ["Spacebar__Auth__PrivateKeyPath"] = keyPath,
                ["STORAGE_LOCATION"] = Path.Combine(workdir, "files"),
            }
        };
        using var host = Process.Start(psi)!;
        var log = new List<string>();
        host.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
        host.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
        host.BeginOutputReadLine();
        host.BeginErrorReadLine();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(origin) };
            var until = DateTime.UtcNow.AddSeconds(90);
            while (true)
            {
                try { using var probe = await client.GetAsync("/api/v9/gateway"); break; }
                catch (HttpRequestException) { if (DateTime.UtcNow > until || host.HasExited) throw new Exception("Host failed to start:\n" + string.Join('\n', log)); await Task.Delay(200); }
            }
            // The real host's own startup has just applied migrations, so dbo.config now exists
            // for MessagePreviewService.StartAsync's PreviewPolicy.LoadAsync to query.
            if (pendingImageProxyCheck != null) await pendingImageProxyCheck(connectionString);

            async Task<JsonElement> Call(HttpMethod method, string path, string? token, object? body)
            {
                using var request = new HttpRequestMessage(method, "/api/v9" + path);
                if (token != null) request.Headers.TryAddWithoutValidation("Authorization", token);
                if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
                using var response = await client.SendAsync(request);
                var text = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode) throw new Exception($"{method} {path} -> {(int)response.StatusCode}: {text}");
                return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement;
            }

            var owner = (await Call(HttpMethod.Post, "/auth/register", null, new { username = "previewsowner", email = "previewsowner@test.invalid", date_of_birth = "1995-01-01", consent = true })).GetProperty("token").GetString()!;
            var ownerId = (await Call(HttpMethod.Get, "/auth/whoami", owner, null)).GetProperty("id").GetString()!;
            var guild = await Call(HttpMethod.Post, "/guilds", owner, new { name = "Previews test", channels = new[] { new { id = "c", type = 0, name = "general" } }, system_channel_id = "c" });
            string guildId = guild.GetProperty("id").GetString()!;
            string channelId = guild.GetProperty("channels")[0].GetProperty("id").GetString()!;
            // Guarantee VIEW_CHANNEL | READ_MESSAGE_HISTORY | EMBED_LINKS on @everyone regardless of the upstream default bitmask, so this test does not depend on it.
            Sql(database, $"UPDATE dbo.roles SET permissions='{(1UL << 10 | 1UL << 14 | 1UL << 16)}' WHERE guild_id={guildId} AND id={guildId}");
            var message = await Call(HttpMethod.Post, "/channels/" + channelId + "/messages", owner, new { content = "See https://example.test/article for details." });
            string messageId = message.GetProperty("id").GetString()!;

            var fixtureHandler = new FixtureHttpMessageHandler([], new() {
                ["https://example.test/article"] = () => Html("""<html><head><meta property="og:title" content="Worker title"/><meta property="og:description" content="Worker description"/></head></html>"""),
            });

            var config = Config2(connectionString);
            var database_ = new SpacebarDatabase(config);
            var snowflake = new SpacebarSnowflake(config);
            var events = new SpacebarEvents();
            using var service = new MessagePreviewService(config, database_, snowflake, events, NullLogger<MessagePreviewService>.Instance, p => new PublicPreviewHttp(p, fixtureHandler));
            await service.StartAsync(default);
            try
            {
                long ownerLong = long.Parse(ownerId), channelLong = long.Parse(channelId), messageLong = long.Parse(messageId);
                var subscription = events.Subscribe(ownerLong, "session");
                try
                {
                    Check(service.TryQueue(channelLong, messageLong, ownerLong), "TryQueue accepts a committed message from a permitted channel");
                    var dispatch = await ReadWithTimeout(subscription, TimeSpan.FromSeconds(20));
                    Check(dispatch is { Name: "MESSAGE_UPDATE" }, "the worker dispatches MESSAGE_UPDATE after generating an embed");
                    var embeds = dispatch!.Data.GetProperty("embeds");
                    Check(embeds.GetArrayLength() == 1 && embeds[0].GetProperty("title").GetString() == "Worker title", "the dispatched embed reflects the synthetic page content");
                    Check(dispatch.Data.GetProperty("id").GetString() == messageId, "the dispatch carries the correct message id");

                    Check(service.TryQueue(channelLong, messageLong, ownerLong), "a second TryQueue for the same, now-cached message is accepted");
                    var second = await ReadWithTimeout(subscription, TimeSpan.FromSeconds(5));
                    Check(second is null, "no redundant dispatch occurs once the generated embeds already match the stored message");

                    Sql(database, $"UPDATE dbo.roles SET permissions=0 WHERE guild_id={guildId} AND id={guildId}");
                    Check(service.TryQueue(channelLong, messageLong, ownerLong), "TryQueue still accepts after permissions are revoked (the worker itself re-checks)");
                    var denied = await ReadWithTimeout(subscription, TimeSpan.FromSeconds(5));
                    Check(denied is null, "no dispatch occurs once EMBED_LINKS is revoked, even for a previously cached URL");

                    using var raw = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
                    await raw.OpenAsync();
                    using var cmd = raw.CreateCommand();
                    cmd.CommandText = "SELECT embeds FROM dbo.messages WHERE id=@id";
                    cmd.Parameters.AddWithValue("@id", messageLong);
                    var stored = (string)(await cmd.ExecuteScalarAsync())!;
                    Check(stored.Contains("Worker title", StringComparison.Ordinal), "the persisted message row contains the generated embed");
                }
                finally { events.Unsubscribe(subscription); }
            }
            finally { await service.StopAsync(default); }
            Console.WriteLine("PASS real worker loop: permission-gated generation, caching (no redundant writes), revocation, and persisted/dispatched embeds");
        }
        finally
        {
            if (!host.HasExited) { host.Kill(entireProcessTree: true); host.WaitForExit(15000); }
        }
    }
    finally
    {
        try { Directory.Delete(workdir, true); } catch (IOException) { }
        Sql("master", $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]");
    }
}

static IConfiguration Config2(string connectionString) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
    ["ConnectionStrings:Spacebar"] = connectionString,
    ["Spacebar:Previews:Enabled"] = "true",
    ["Spacebar:Previews:AllowedOrigins:0"] = "https://example.test",
    ["Spacebar:Previews:SigningKey"] = "unit-test-signing-key-not-for-production-use!!",
    ["Spacebar:Previews:ProxyBaseUrl"] = "https://cdn.example.test/imageproxy",
}).Build();

static int GetFreePort()
{
    using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}

static async Task<SpacebarEvents.Dispatch?> ReadWithTimeout(SpacebarEvents.Subscription subscription, TimeSpan timeout)
{
    using var cts = new CancellationTokenSource(timeout);
    try { return await subscription.Queue.Reader.ReadAsync(cts.Token); }
    catch (OperationCanceledException) { return null; }
}

/// <summary>Maps an exact request URI to a canned response. Any unmapped URI fails the test loudly rather than
/// silently falling through to a real network call, so this can never regress into an open proxy.</summary>
internal sealed class FixtureHttpMessageHandler(List<string> requested, Dictionary<string, Func<HttpResponseMessage>> routes) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string key = request.RequestUri!.GetLeftPart(UriPartial.Path);
        lock (requested) requested.Add(request.RequestUri!.AbsoluteUri);
        if (!routes.TryGetValue(key, out var make)) throw new InvalidOperationException("Unexpected synthetic HTTP request: " + key);
        return Task.FromResult(make());
    }
}
