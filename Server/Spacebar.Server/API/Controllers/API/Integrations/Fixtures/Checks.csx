// Run with Verify.ps1. All SQL objects and keys belong to the disposable fixture run.
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Spacebar.Server;
using static ExternalFixtures;

var instance = args[0];
Check(System.Text.RegularExpressions.Regex.IsMatch(instance, "^SpacebarInt[0-9a-f]{12}$"), "dedicated LocalDB fixture instance");
var master = $"Server=(localdb)\\{instance};Integrated Security=true;Encrypt=false;Initial Catalog=master;Pooling=false";
var name = "SpacebarInt_" + Guid.NewGuid().ToString("N");
async Task Admin(string sql)
{
    await using var cn = new SqlConnection(master);
    await cn.OpenAsync();
    await using var command = new SqlCommand(sql, cn);
    await command.ExecuteNonQueryAsync();
}
await Admin($"CREATE DATABASE [{name}]");
try
{
    var builder = WebApplication.CreateBuilder(Array.Empty<string>());
    builder.Configuration.Sources.Clear();
    builder.Logging.ClearProviders();
    var keyPath = Path.Combine(Environment.CurrentDirectory, "fixture-key.pem");
    using (var key = ECDsa.Create(ECCurve.NamedCurves.nistP521)) File.WriteAllText(keyPath, key.ExportECPrivateKeyPem());
    var values = new Dictionary<string, string?>
    {
        ["ConnectionStrings:Spacebar"] = new SqlConnectionStringBuilder(master) { InitialCatalog = name, Pooling = true }.ConnectionString,
        ["Spacebar:Auth:PrivateKeyPath"] = keyPath
    };
    builder.Configuration.AddInMemoryCollection(values);
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    var fake = new ExternalFixtures();
    var clock = new FixtureClock();
    builder.Services.AddSingleton<TimeProvider>(clock);
    builder.Services.AddSingleton<SpacebarDatabase>();
    builder.Services.AddSingleton<SpacebarSessions>();
    builder.Services.AddSingleton<SpacebarSnowflake>();
    builder.Services.AddSingleton<InstanceSettings>();
    builder.Services.AddSingleton<SpacebarEvents>();
    builder.Services.AddSpacebarIntegrations();
    builder.Services.AddHttpClient(ProviderHttp.ClientName).ConfigurePrimaryHttpMessageHandler(() => fake);
    await using var app = builder.Build();
    var db = app.Services.GetRequiredService<SpacebarDatabase>();
    var ct = CancellationToken.None;
    await DatabaseMigrations.ApplyAsync(db, ct);
    await using var cn = await db.OpenAsync(ct);
    async Task Sql(string sql, params (string, object?)[] args)
    {
        await using var command = AccountSql.Command(cn, sql, null, args);
        await command.ExecuteNonQueryAsync();
    }
    await Sql("""
        INSERT dbo.users (id,username,discriminator,desktop,mobile,premium,premium_type,bot,bio,system,nsfw_allowed,mfa_enabled,
          created_at,verified,disabled,deleted,flags,public_flags,purchased_flags,premium_usage_flags,rights,data,fingerprints)
        VALUES (42,'fixture','0001',0,0,0,0,0,'',0,0,0,SYSUTCDATETIME(),1,0,0,0,0,0,0,0,'{"valid_tokens_since":"2020-01-01T00:00:00Z"}','[]');
        """);
    string session;
    await using (var tx = cn.BeginTransaction())
    {
        session = await app.Services.GetRequiredService<SpacebarSessions>().IssueAsync(cn, tx, 42, null, ct);
        await tx.CommitAsync();
    }
    var events = app.Services.GetRequiredService<SpacebarEvents>();
    var subscriber = events.Subscribe(42, "fixture");
    var other = events.Subscribe(43, "other");
    app.Use(ApiVersionPath.Normalize);
    app.UseRouting();
    app.MapIntegrations();
    await app.StartAsync();
    var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    using var http = new HttpClient { BaseAddress = new Uri(address) };
    if (args.ElementAtOrDefault(1) == "UserConnections")
    {
        await UserConnectionChecks.RunAsync(app, cn, http, session, fake, subscriber, other);
        await app.StopAsync();
        return;
    }
    async Task<JsonElement> Request(string path, int status = 200, bool auth = true, object? body = null, bool post = false)
    {
        using var request = new HttpRequestMessage(post || body is not null ? HttpMethod.Post : HttpMethod.Get, path);
        if (auth) request.Headers.TryAddWithoutValidation("Authorization", session);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();
        Check((int)response.StatusCode == status, $"{request.Method} {path}: expected {status}, got {(int)response.StatusCode}: {raw}");
        return raw.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(raw);
    }
    async Task<string> State(string provider)
    {
        var response = await Request($"/api/v9/connections/{provider}/authorize");
        var url = new Uri(response.GetProperty("url").GetString()!);
        var query = QueryHelpers.ParseQuery(url.Query);
        Check(url.GetLeftPart(UriPartial.Path) == Authorize(provider), "fixed authorization endpoint");
        Check(query["client_id"] == "fixture-client" && !query.ContainsKey("client_secret") &&
            query["redirect_uri"] == $"https://client.fixture.invalid/connections/{provider}/callback", "authorization parameters");
        if (provider == "twitter")
        {
            Check(query["code_challenge_method"] == "S256", "S256 challenge");
            fake.Challenge = query["code_challenge"];
        }
        var state = query["state"].ToString();
        Check(state.Length >= 32, "opaque state");
        return state;
    }
    Task<JsonElement> Callback(string provider, string state, int status = 204) => Request($"/api/connections/{provider}/callback", status, false,
        new { state, code = "fixture-code", friend_sync = true, insecure = false });

    foreach (var path in new[] { "/api/connections", "/api/connections/github/authorize", "/api/gifs/search?q=test", "/api/gifs/trending", "/api/gifs/trending-gifs" })
        Check((await Request(path, 400, false)).GetProperty("code").GetInt32() == 40001, "shared session required");
    Check((await Request("/api/connections/a/b/refresh", 400, false, post: true)).GetProperty("code").GetInt32() == 40001, "refresh session required");
    await Request("/api/connections/a/b/refresh", 204, post: true);
    var defaultGifs = await Request("/_spacebar/api/v1/integrations/gif", auth: false);
    Check(!defaultGifs.GetProperty("providers").EnumerateObject().Any(), "GIF discovery disabled by default");
    var defaults = await Request("/api/v10/connections");
    Check(defaults.EnumerateObject().Count() == Ids.Count && defaults.EnumerateObject().All(x => !x.Value.GetProperty("enabled").GetBoolean()), "11 disabled connections");
    await Request("/api/connections/unknown/authorize", 400);
    await Request("/api/connections/github/authorize", 400);
    await Callback("github", "invalid", 400);
    await Request("/api/gifs/search?q=no-key", 500);
    Check(fake.Requests.IsEmpty, "no outbound traffic for disabled providers");

    foreach (var id in Ids)
        await Sql("""
            UPDATE dbo.connection_config SET [value]=CASE [key] WHEN @id+'_enabled' THEN 'true' WHEN @id+'_clientId' THEN '"fixture-client"' ELSE '"fixture-secret"' END
            WHERE [key] IN (@id+'_enabled',@id+'_clientId',@id+'_clientSecret');
            IF @@ROWCOUNT<>3 THROW 51001, 'Missing provider default', 1;
            """, ("id",id));
    await Sql("INSERT dbo.config ([key],[value]) VALUES ('general_frontPage','\"https://client.fixture.invalid\"'); UPDATE dbo.config SET [value]='true' WHERE [key]='integrations_gifs_klipy_enabled'");
    await new IntegrationDefaults(db).StartAsync(ct); // existing settings survive a restart.
    var onlyEnabled = await Request("/_spacebar/api/v1/integrations/gif", auth: false);
    Check(!onlyEnabled.GetProperty("providers").EnumerateObject().Any(), "no key still disabled");
    var configured = await Request("/api/connections");
    Check(configured.EnumerateObject().All(x => x.Value.EnumerateObject().Count() == 1 && x.Value.GetProperty("enabled").GetBoolean()), "discovery has only the public enabled flag");
    var wrongProviderState = await State("github");
    Check((await Callback("discord", wrongProviderState, 400)).GetProperty("code").GetInt32() == 50012, "provider binding");
    var expiredState = await State("reddit");
    clock.Now = clock.Now.AddMinutes(11);
    Check((await Callback("reddit", expiredState, 400)).GetProperty("code").GetInt32() == 50012, "expiration");
    Check(fake.Requests.IsEmpty, "invalid states did not reach the HTTP fixture");
    foreach (var id in Ids)
    {
        var state = await State(id);
        if (id == "github")
        {
            var second = await State(id);
            await Task.WhenAll(Callback(id, state), Callback(id, second));
        }
        else await Callback(id, state);
        Check((await Callback(id, state, 400)).GetProperty("code").GetInt32() == 50012, "replay rejected");
        Check(subscriber.Queue.Reader.TryRead(out var ev) && ev.Name == "USER_CONNECTIONS_UPDATE" && ev.Data.GetProperty("type").GetString() == id &&
            ev.Data.GetProperty("name").GetString() == Name(id) && ev.Data.GetProperty("external_id").GetString() == "99" &&
            !ev.Data.TryGetProperty("token_data", out _), "owned, token-free connection event");
        Check(!subscriber.Queue.Reader.TryRead(out _) && !other.Queue.Reader.TryRead(out _), "one owner-only event per insert");
    }
    await using (var command = AccountSql.Command(cn, "SELECT type,name,verified,friend_sync,token_data FROM dbo.connected_accounts WHERE user_id=42"))
    await using (var rows = await command.ExecuteReaderAsync())
    {
        var found = new HashSet<string>();
        while (await rows.ReadAsync())
        {
            var id = rows.GetString(0);
            Check(found.Add(id) && rows.GetString(1) == Name(id) && rows.GetBoolean(2) == (id != "reddit") && rows.GetBoolean(3), "persisted profile");
            var retained = id is "xbox" or "spotify" or "twitch" or "twitter" or "youtube";
            Check(rows.IsDBNull(4) != retained, "provider-specific token retention");
            if (retained) Check(JsonSerializer.Deserialize<JsonElement>(rows.GetString(4)).GetProperty("access_token").GetString() == "fixture-access-" + id, "stored token");
        }
        Check(found.SetEquals(Ids), "one linked identity for each provider");
    }

    var failed = await State("github");
    await Request("/api/connections/github/callback", 400, false, new { state = failed, code = "fixture-denied", friend_sync = false, insecure = false });
    Check((await Callback("github", failed, 400)).GetProperty("code").GetInt32() == 50012, "failed exchanges consume state");
    Check(!subscriber.Queue.Reader.TryRead(out _), "provider failures did not publish an event");

    var stateLimit = app.Services.GetRequiredService<ConnectionState>();
    var grant = new ConnectionGrant(100, "fixture-client", "https://client.fixture.invalid", null);
    var issued = Enumerable.Range(0, 32).Select(_ => stateLimit.Issue("github", grant)).ToArray();
    Check(issued.Distinct().Count() == 32 && !issued.Contains(null) && stateLimit.Issue("github", grant) is null, "per-user pending limit");
    Check(stateLimit.Issue("github", grant with { UserId = 101 }) is not null, "pending limits are independent by user");
    var consumed = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => stateLimit.Take("github", issued[0]!))));
    Check(consumed.Count(x => x is not null) == 1 && stateLimit.Issue("github", grant) is not null, "atomic consumption releases capacity immediately");

    var keyFile = Path.Combine(Environment.CurrentDirectory, "klipy.fixture");
    File.WriteAllText(keyFile, "fixture-key\n");
    await Sql("INSERT dbo.config ([key],[value]) VALUES ('integrations_gifs_klipy_apiKeyPath',@path)", ("path",JsonSerializer.Serialize(keyFile)));
    Check((await Request("/_spacebar/api/v1/integrations/gif", auth:false)).GetProperty("providers").GetProperty("klipy").GetProperty("available").GetBoolean(), "key-file discovery");
    var gif = (await Request("/api/v9/gifs/search?provider=tenor&q=a%20%26%20b%23c&media_format=mp4"))[0];
    Check(gif.GetProperty("id").GetString() == "21" && gif.GetProperty("url").GetString() == "https://klipy.com/gifs/cat" &&
        gif.GetProperty("width").GetInt32() == 120 && gif.GetProperty("height").GetInt32() == 80 && gif.GetProperty("src").GetString()!.EndsWith(".mp4") &&
        gif.GetProperty("gif_src").GetString() == gif.GetProperty("preview").GetString(), "Klipy mapping / tenor alias");
    const string trend = "api.klipy.com/api/v1/fixture-key/gifs/trending", cats = "api.klipy.com/api/v1/fixture-key/gifs/categories";
    var trending = await Request("/api/gifs/trending");
    Check(trending.GetProperty("categories")[0].GetProperty("name").GetString() == "happy" && trending.GetProperty("gifs").GetArrayLength() == 1, "trending shape");
    Check((await Request("/api/gifs/trending-gifs?limit=0")).GetArrayLength() == 0, "limit");
    await Request("/api/gifs/trending");
    Check(fake.Requests[trend] == 1 && fake.Requests[cats] == 1, "trending cache hits");
    await Request("/api/gifs/trending?locale=fr");
    Check(fake.Requests[trend] == 2 && fake.Requests[cats] == 2, "locale-specific caches");
    await Request("/api/gifs/search", 400);
    await Request("/api/gifs/trending-gifs?limit=-1", 400);
    await Request("/api/gifs/search?q=test&media_format=exe", 400);
    await Request("/api/gifs/search?q=test&provider=unknown", 500);
    await Request("/api/gifs/search?q=fixture-failure", 500);
    await app.StopAsync();
    Console.WriteLine($"PASS: all 8 integration routes; 11 offline OAuth providers; SQL persistence, idempotence and owner-only events; state expiration/replay/provider binding; GIF mapping/discovery/cache and failures. {fake.Requests.Values.Sum()} intercepted provider requests.");
}
finally
{
    SqlConnection.ClearAllPools();
    await Admin($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]");
}
