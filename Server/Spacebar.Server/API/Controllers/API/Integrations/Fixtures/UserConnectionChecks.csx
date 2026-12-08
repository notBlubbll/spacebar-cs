// Run only the adjacent account routes: Verify.ps1 -Suite UserConnections.
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Spacebar.Server;
using static ExternalFixtures;

internal static class UserConnectionChecks
{
    internal static async Task RunAsync(WebApplication app, SqlConnection db, HttpClient http, string session, ExternalFixtures fake,
        SpacebarEvents.Subscription ownerEvents, SpacebarEvents.Subscription otherEvents)
    {
        const string root = "/api/v9/users/@me/connections";
        async Task Sql(string sql, params (string, object?)[] args)
        {
            await using var command = AccountSql.Command(db, sql, null, args);
            await command.ExecuteNonQueryAsync();
        }
        await Sql("""
            INSERT dbo.users (id,username,discriminator,desktop,mobile,premium,premium_type,bot,bio,system,nsfw_allowed,mfa_enabled,
                created_at,verified,disabled,deleted,flags,public_flags,purchased_flags,premium_usage_flags,rights,data,fingerprints)
            SELECT 43,'second','0001',desktop,mobile,premium,premium_type,bot,bio,system,nsfw_allowed,mfa_enabled,created_at,verified,disabled,deleted,
                flags,public_flags,purchased_flags,premium_usage_flags,rights,data,fingerprints FROM dbo.users WHERE id=42;
            """);
        string otherSession;
        await using (var tx = db.BeginTransaction())
        {
            otherSession = await app.Services.GetRequiredService<SpacebarSessions>().IssueAsync(db, tx, 43, null, CancellationToken.None);
            await tx.CommitAsync();
        }
        long next = 1000;
        Task Seed(string type, string external, object? token = null, long owner = 42, bool revoked = false) => Sql("""
            INSERT dbo.connected_accounts (id,user_id,external_id,type,name,friend_sync,revoked,show_activity,verified,visibility,integrations,
                metadata,metadata_visibility,two_way_link,token_data) VALUES (@id,@owner,@external,@type,'Linked',1,@revoked,1,1,1,'["one"]','{"score":42}',1,1,@token);
            """, ("id", next++), ("owner", owner), ("external", external), ("type", type), ("revoked", revoked),
            ("token", token is null ? null : JsonSerializer.Serialize(token)));
        async Task<JsonElement> Call(HttpMethod method, string suffix, int status, object? body = null, string? authorization = "owner")
        {
            using var request = new HttpRequestMessage(method, root + suffix);
            if (authorization is not null) request.Headers.TryAddWithoutValidation("Authorization", authorization == "owner" ? session : otherSession);
            if (body is not null) request.Content = JsonContent.Create(body);
            using var response = await http.SendAsync(request);
            var raw = await response.Content.ReadAsStringAsync();
            Check((int)response.StatusCode == status, $"{method} {suffix} expected {status}, got {(int)response.StatusCode}: {raw}");
            if (status == 200 && method == HttpMethod.Get) Check(response.Headers.CacheControl?.NoStore == true, "token-bearing response not cacheable");
            return response.Content.Headers.ContentType?.MediaType == "application/json" ? JsonSerializer.Deserialize<JsonElement>(raw) : JsonSerializer.SerializeToElement(raw);
        }
        async Task Code(HttpMethod method, string suffix, int status, int code, object? body = null, string? authorization = "owner") =>
            Check((await Call(method, suffix, status, body, authorization)).GetProperty("code").GetInt32() == code, $"{method} {suffix} code {code}");
        var get = HttpMethod.Get; var patch = HttpMethod.Patch; var delete = HttpMethod.Delete;
        await Code(get, "", 400, 40001, authorization:null);
        await Code(patch, "/twitch/same", 400, 40001, new { }, null);
        await Code(delete, "/twitch/same", 400, 40001, authorization:null);
        await Code(get, "/twitch/same/access-token", 400, 40001, authorization:null);
        Check((await Call(get,"",200)).GetArrayLength() == 0, "empty owner list");

        var longToken = new string('T', 4500);
        await Seed("twitch", "same", new { access_token = longToken, refresh_token = "private-refresh" });
        await Seed("twitch", "same", new { access_token = "other-access" }, owner:43);
        await Seed("twitch", "foreign-only", owner:43);
        await Seed("legacy-provider", "old");
        var listed = await Call(get,"",200);
        Check(listed.GetArrayLength() == 2 && listed[0].GetProperty("id").GetString() == "same" && listed[0].GetProperty("access_token").GetString() == longToken &&
            listed[0].GetProperty("metadata_visibility").GetInt32() == 0 && !listed[0].GetProperty("two_way_link").GetBoolean() &&
            !listed[1].TryGetProperty("access_token", out _) && !listed.GetRawText().Contains("private-refresh") && !listed.GetRawText().Contains("other-access"),
            "owner list uses pinned DTO, returns even disabled links, and never returns refresh credentials");
        var disabled = await Call(get,"/twitch/same/access-token",400);
        Check(disabled.GetProperty("errors").GetProperty("provider_id").GetProperty("_errors")[0].GetProperty("message").GetString() == "This connection has been disabled server-side.", "disabled provider");
        await Code(get,"/legacy-provider/old/access-token",400,50035);
        await Code(get,"/spotify/old/access-token",400,50035);
        var changed = await Call(patch,"/legacy-provider/old",200,new { visibility = false, show_activity = "true", metadata_visibility = 1 });
        Check(changed.GetProperty("visibility").GetInt32() == 0 && changed.GetProperty("show_activity").GetInt32() == 1 && changed.GetProperty("metadata_visibility").GetInt32() == 1 &&
            changed.GetProperty("external_id").GetString() == "old" && !changed.TryGetProperty("token_data", out _), "editable unavailable provider");
        changed = await Call(patch,"/twitch/same",200,new { show_activity = false });
        Check(changed.GetProperty("id").GetString() == "1000" && !changed.TryGetProperty("access_token",out _) && changed.GetProperty("show_activity").GetInt32() == 0, "stable internal ID and token-free PATCH");
        await Code(patch,"/twitch/same",400,50035,new { friend_sync = false });
        await Code(patch,"/twitch/same",400,50035,new { visibility = 2 });
        await Code(patch,"/twitch/foreign-only",400,10017,new { visibility = true });
        Check(!ownerEvents.Queue.Reader.TryRead(out _), "PATCH emits no gateway event");
        Check((await Call(delete,"/legacy-provider/old",200)).GetString() == "OK", "unlink returns upstream text");
        Check(ownerEvents.Queue.Reader.TryRead(out var ev) && ev.Name == "USER_CONNECTIONS_UPDATE" && ev.Data.GetProperty("external_id").GetString() == "old" &&
            !ev.Data.TryGetProperty("token_data",out _) && !otherEvents.Queue.Reader.TryRead(out _), "committed unlink emits only to owner");
        await Code(delete,"/legacy-provider/old",404,404);
        await Code(delete,"/twitch/foreign-only",404,404);
        Check((await Call(get,"",200,authorization:"other"))[0].GetProperty("show_activity").GetInt32() == 1, "other user's preferences untouched");
        Check(fake.Requests.IsEmpty, "disabled and local operations made no external calls");

        await Sql("""
            UPDATE dbo.connection_config SET [value]='true' WHERE [key] IN ('twitch_enabled','youtube_enabled');
            UPDATE dbo.connection_config SET [value]='"fixture-client"' WHERE [key] IN ('twitch_clientId','youtube_clientId');
            """);
        await Code(get,"/twitch/same/access-token",400,50035); // Enabled but not usable without credentials.
        await Sql("UPDATE dbo.connection_config SET [value]='\"fixture-secret\"' WHERE [key] IN ('twitch_clientSecret','youtube_clientSecret')");
        Check((await Call(get,"/twitch/same/access-token",200)).GetProperty("access_token").GetString() == longToken, "stored token without expiration");
        Check((await Call(get,"/twitch/same/access-token",200,authorization:"other")).GetProperty("access_token").GetString() == "other-access", "same remote ID, independent owners");
        await Code(get,"/twitch/foreign-only/access-token",400,10017);
        await Seed("youtube", "valid", new { access_token = "yt", expires_at = 32503680000000L });
        await Seed("youtube", "expired", new { access_token = "old", expires_at = 1, refresh_token = "must-not-use" });
        await Seed("twitch", "revoked", revoked:true);
        await Seed("twitch", "missing");
        await Seed("twitch", "no-refresh", new { access_token = "old", fetched_at = 0, expires_in = 1 });
        Check((await Call(get,"/youtube/valid/access-token",200)).GetProperty("access_token").GetString() == "yt", "available YouTube token");
        Check((await Call(get,"/youtube/expired/access-token",400)).GetProperty("message").GetString() == "Access token expired", "YouTube never refreshes");
        await Code(get,"/twitch/revoked/access-token",400,40012);
        Check((await Call(get,"/twitch/missing/access-token",400)).GetProperty("message").GetString() == "No token data", "no stored token");
        await Code(get,"/twitch/no-refresh/access-token",500,500);
        Check(fake.Requests.IsEmpty, "no calls for valid, missing, revoked or non-refreshable tokens");

        await Seed("twitch", "rotate", new { access_token = "old", refresh_token = "fixture-rotate", expires_in = 1, fetched_at = 1 });
        var concurrent = await Task.WhenAll(Enumerable.Range(0,4).Select(_ => Call(get,"/twitch/rotate/access-token",200)));
        Check(concurrent.All(r => r.GetProperty("access_token").GetString() == "fixture-new" && r.EnumerateObject().Count() == 1) && fake.Requests.Values.Sum() == 1,
            "concurrent token reads perform exactly one provider refresh");
        await using (var command = AccountSql.Command(db,"SELECT token_data FROM dbo.connected_accounts WHERE user_id=42 AND external_id='rotate'"))
        {
            var stored = JsonSerializer.Deserialize<JsonElement>((string)(await command.ExecuteScalarAsync())!);
            Check(stored.GetProperty("refresh_token").GetString() == "fixture-rotated" && stored.GetProperty("fetched_at").GetInt64() > 1, "rotation saved to the original account");
        }
        await Seed("twitch", "denied", new { access_token="old", refresh_token="fixture-revoked", expires_at=1 });
        await Code(get,"/twitch/denied/access-token",400,0);
        await Code(get,"/twitch/denied/access-token",400,40012);
        var revoked = (await Call(get,"",200)).EnumerateArray().Single(x => x.GetProperty("id").GetString() == "denied");
        Check(revoked.GetProperty("revoked").GetBoolean() && !revoked.TryGetProperty("access_token",out _), "401 clears credentials and revokes the original link");
        await Seed("twitch", "busy", new { access_token="old", refresh_token="fixture-busy", expires_at=1 });
        await Code(get,"/twitch/busy/access-token",400,0);
        await using (var command = AccountSql.Command(db,"SELECT COUNT(*) FROM dbo.connected_accounts WHERE user_id=42 AND external_id='busy' AND revoked=0 AND JSON_VALUE(token_data,'$.refresh_token')='fixture-busy'"))
            Check((int)(await command.ExecuteScalarAsync())! == 1, "transient refresh failure preserved credentials");
        Check(fake.Requests.Values.Sum() == 3, "only the three expected test provider requests were sent");
        Console.WriteLine("PASS: four owner connection routes, two signed sessions, disabled/unavailable links, DTO and patch/delete contracts, fresh/expired/revoked tokens, concurrent refresh and rollback. Three offline Twitch requests.");
    }
}
