// SPDX-License-Identifier: AGPL-3.0-or-later
// Wire projections: spacebar/server, src/api/routes/users/@me/connections and ConnectedAccountDTO.
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static partial class UserConnectionEndpoints
{
    internal static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/users/@me/connections").AddEndpointFilter(InstanceEndpoints.RequireSession);
        group.MapGet("", List);
        group.MapPost("/{connection_name}/{connection_id}", Create);
        group.MapPatch("/{connection_name}/{connection_id}", Update);
        group.MapDelete("/{connection_name}/{connection_id}", Delete);
        group.MapGet("/{connection_name}/{connection_id}/access-token", AccessToken);
        group.MapGet("/{connection_name}/{connection_id}/now-playing", NowPlaying);
        // Documented connected-account routes consolidated from Docs/ConnectedAccountsDocGaps.cs.
        ConnectedAccountsDocs.Map(app);
    }

    // The list returns the external ID and, when present, the owner's access token. Neither
    // the provider registry nor the current enable flag controls access to an existing link.
    private static async Task<IResult> List(HttpContext http, SpacebarDatabase database, TimeProvider clock, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        await using var db = await database.OpenAsync(ct);
        await using var command = AccountSql.Command(db, """
            SELECT ca.external_id AS id,ca.user_id,ca.type,ca.name,ca.verified,ca.visibility,ca.show_activity,ca.revoked,
                   ca.friend_sync,ca.integrations,ca.metadata AS metadata_,ca.metadata_visibility,ca.two_way_link,ca.token_data
            FROM dbo.connected_accounts AS ca
            WHERE ca.user_id=@owner ORDER BY ca.id;
            """, null, ("owner", ClientCompatibility.UserId(http)));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var accounts = new List<Dictionary<string,object?>>();
        while (await reader.ReadAsync(ct))
        {
            var row = AccountSql.Row(reader, "integrations", "metadata_");
            // ConnectedAccountDTO: with_token is true for a session request, but an expired token
            // is never returned (isTokenExpired, 60s margin).
            var tokenData = row.TryGetValue("token_data", out var raw) ? raw as string : null;
            row.Remove("token_data");
            if (AccessTokenOf(tokenData, clock) is { } accessToken) row["access_token"] = accessToken;
            accounts.Add(row);
        }
        return Results.Ok(accounts);
    }

    // isTokenExpired: no data is expired; expires_at or fetched_at + expires_in within 60s of now is expired.
    internal static string? AccessTokenOf(string? tokenData, TimeProvider clock)
    {
        if (tokenData is null) return null;
        JsonElement token;
        try { token = JsonSerializer.Deserialize<JsonElement>(tokenData); }
        catch (JsonException) { return null; }
        if (token.ValueKind != JsonValueKind.Object || Expired(token, clock.GetUtcNow().ToUnixTimeMilliseconds())) return null;
        return token.TryGetProperty("access_token", out var access) && access.ValueKind == JsonValueKind.String ? access.GetString() : null;
    }

    // POST is domain verification only (users/@me/connections/#connection_name/#connection_id/index.ts).
    // Availability is checked before the name is parsed, matching ConnectionStore: third-party requests
    // off, or domain explicitly disabled, is DOMAIN_CONNECTIONS_DISABLED. A domain this user already
    // linked is returned as-is. Otherwise the dh= proof is published in DNS TXT or the well-known file.
    private static async Task<IResult> Create(string connection_name, string connection_id, HttpContext http, SpacebarDatabase database,
        IntegrationSettings settings, IConfiguration configuration, SpacebarSnowflake snowflakes, SpacebarEvents events, CancellationToken ct)
    {
        if (connection_name != "domain") return Unknown(http.Request);
        if (!await settings.DomainAvailableAsync(ct))
            return IntegrationEndpoints.FieldError(http.Request, "domain", "Domain verification is turned off on this server.", "DOMAIN_CONNECTIONS_DISABLED");
        var normalized = DomainVerification.Normalize(connection_id);
        if (normalized.Rejection is { } rejection)
            return IntegrationEndpoints.FieldError(http.Request, "domain", DomainVerification.RejectionMessage(rejection), rejection == "reserved" ? "DOMAIN_RESERVED" : "DOMAIN_INVALID");
        var domain = normalized.Domain!;
        var owner = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        if (await ReadDomainAsync(db, null, owner, domain, ct) is { } existing) return Results.Ok(existing);
        var proof = await DomainVerification.ProofAsync(database, owner, domain, ct);
        var (origin, _) = await settings.ConnectionOriginAsync(ct);
        var allowHttp = origin is not null && origin.StartsWith("http:", StringComparison.OrdinalIgnoreCase);
        var allowPrivate = configuration.GetValue("Spacebar:Security:allowPrivateNetworkRequests", false);
        var result = await DomainVerification.VerifyAsync(domain, proof, allowHttp, allowPrivate, ct);
        if (result != "verified")
        {
            var code = result == "unavailable" ? "DOMAIN_LOOKUP_FAILED" : "DOMAIN_VERIFICATION_FAILED";
            return Results.Json(new
            {
                message = "Invalid Form Body", code = 50035,
                errors = new { domain = new { _errors = new[] { new { code, message = DomainVerification.FailureMessage(result, domain, proof, allowHttp) } } } },
                proof,
            }, statusCode: 400);
        }
        var id = snowflakes.Next();
        await using var tx = db.BeginTransaction();
        await using var insert = AccountSql.Command(db, """
            IF EXISTS (SELECT 1 FROM dbo.users WITH (UPDLOCK, ROWLOCK) WHERE id=@user AND deleted=0 AND disabled=0)
                INSERT INTO dbo.connected_accounts (id,user_id,external_id,type,name,friend_sync,revoked,show_activity,verified,
                                                    visibility,integrations,metadata_visibility,two_way_link)
                OUTPUT inserted.id
                SELECT @id,@user,@external,N'domain',@external,0,0,0,1,1,N'[]',1,0
                WHERE NOT EXISTS (SELECT 1 FROM dbo.connected_accounts WHERE user_id=@user AND type=N'domain' AND external_id=@external);
            """, tx, ("id", id), ("user", owner), ("external", domain));
        var inserted = await insert.ExecuteScalarAsync(ct) is long;
        await tx.CommitAsync(ct);
        if (!inserted)
            return await ReadDomainAsync(db, null, owner, domain, ct) is { } winner ? Results.Ok(winner) : Unknown(http.Request);
        var created = DomainBody(id, owner, domain, includePrivate: true);
        events.PublishToUser(owner, "USER_CONNECTIONS_UPDATE", created);
        return Results.Ok(created);
    }

    private static Dictionary<string, object?> DomainBody(long id, long owner, string domain, bool includePrivate)
    {
        var body = new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(id), ["external_id"] = domain, ["user_id"] = AccountSql.Id(owner),
            ["name"] = domain, ["type"] = "domain", ["verified"] = true, ["integrations"] = Array.Empty<string>(),
            ["metadata_visibility"] = 1, ["two_way_link"] = false,
        };
        if (!includePrivate) return body;
        body["friend_sync"] = false;
        body["revoked"] = false;
        body["show_activity"] = 0;
        body["visibility"] = 1;
        return body;
    }

    private static async Task<Dictionary<string, object?>?> ReadDomainAsync(Microsoft.Data.SqlClient.SqlConnection db, Microsoft.Data.SqlClient.SqlTransaction? tx, long owner, string domain, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT TOP (1) id, external_id, user_id, name, type, verified, integrations, metadata AS metadata_,
                   metadata_visibility, two_way_link, friend_sync, revoked, show_activity, visibility
            FROM dbo.connected_accounts WHERE user_id=@owner AND type=N'domain' AND external_id=@external;
            """, tx, ("owner", owner), ("external", domain));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? AccountSql.Row(reader, "integrations", "metadata_") : null;
    }

    // now-playing.ts: last.fm only, and only after the provider is enabled and this account owns the link.
    private static async Task<IResult> NowPlaying(string connection_name, string connection_id, HttpContext http, SpacebarDatabase database,
        IntegrationSettings settings, IHttpClientFactory clients, IConfiguration configuration, CancellationToken ct)
    {
        if (connection_name != "lastfm")
            return IntegrationEndpoints.FieldError(http.Request, "provider_id", "This field must be one of (lastfm)", "BASE_TYPE_CHOICES");
        var (available, apiKey, _) = await settings.LastFmAsync(ct);
        if (!available || apiKey is null) return IntegrationEndpoints.DisabledProvider(http.Request);
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, """
            SELECT TOP (1) revoked, external_id FROM dbo.connected_accounts WHERE user_id=@owner AND type=@type AND external_id=@external;
            """, null, ("owner", ClientCompatibility.UserId(http)), ("type", connection_name), ("external", connection_id));
        string username;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return Unknown(http.Request);
            if (reader.GetBoolean(0)) return Revoked(http.Request);
            username = reader.GetString(1);
        }
        http.Response.Headers.CacheControl = "private, no-store";
        Dictionary<string, object?>? track = null;
        if (LastFmNowPlaying.SafeUser(username))
        {
            using var client = clients.CreateClient(ProviderHttp.ClientName);
            track = await LastFmNowPlaying.TrackAsync(client, username, apiKey, configuration["Spacebar:Connections:lastfm:apiBase"] ?? "https://ws.audioscrobbler.com/2.0/", ct);
        }
        return Results.Json(new Dictionary<string, object?> { ["track"] = track });
    }

    private static async Task<IResult> Update(string connection_name, string connection_id, HttpContext http, JsonElement body, SpacebarDatabase database, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object) return IntegrationEndpoints.FieldError(http.Request, "", "must be object", "type");
        var flags = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var p in body.EnumerateObject())
        {
            if (p.Name is not ("visibility" or "show_activity" or "metadata_visibility"))
                return IntegrationEndpoints.FieldError(http.Request, "", "must NOT have additional properties", "additionalProperties");
            // The pinned AJV schema coerces 0/1, null and literal boolean strings before the route normalizes them to integers.
            int? flag = p.Value.ValueKind switch
            {
                JsonValueKind.True => 1, JsonValueKind.False or JsonValueKind.Null => 0,
                JsonValueKind.String when p.Value.GetString() == "true" => 1,
                JsonValueKind.String when p.Value.GetString() == "false" => 0,
                JsonValueKind.Number when p.Value.TryGetDouble(out var n) && n is 0 or 1 => (int)n,
                _ => null
            };
            if (flag is null) return IntegrationEndpoints.FieldError(http.Request, p.Name, "must be boolean", "type");
            flags[p.Name] = flag.Value;
        }
        int? Flag(string key) => flags.TryGetValue(key, out var flag) ? flag : null;
        await using var db = await database.OpenAsync(ct);
        await using var command = AccountSql.Command(db, """
            UPDATE dbo.connected_accounts SET visibility=COALESCE(@visibility,visibility),show_activity=COALESCE(@activity,show_activity),
                metadata_visibility=COALESCE(@metadata,metadata_visibility)
            OUTPUT inserted.id,inserted.external_id,inserted.type,inserted.name,inserted.verified,inserted.visibility,
                inserted.show_activity,inserted.revoked,inserted.friend_sync,inserted.integrations
            WHERE user_id=@owner AND type=@type AND external_id=@external;
            """, null, ("owner", ClientCompatibility.UserId(http)), ("type", connection_name), ("external", connection_id),
            ("visibility", Flag("visibility")), ("activity", Flag("show_activity")), ("metadata", Flag("metadata_visibility")));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Results.Ok(AccountSql.Row(reader, "integrations")) : Unknown(http.Request);
    }

    private static async Task<IResult> Delete(string connection_name, string connection_id, HttpContext http, SpacebarDatabase database, SpacebarEvents events, CancellationToken ct)
    {
        var owner = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = db.BeginTransaction();
        await using var command = AccountSql.Command(db, """
            ;WITH target AS (SELECT TOP (1) * FROM dbo.connected_accounts WHERE user_id=@owner AND type=@type AND external_id=@external ORDER BY id)
            DELETE FROM target OUTPUT deleted.id,deleted.external_id,deleted.user_id,deleted.type,deleted.name,deleted.verified,
                deleted.integrations,deleted.metadata AS metadata_,deleted.metadata_visibility,deleted.two_way_link,
                CAST(0 AS bit) AS friend_sync,CAST(0 AS bit) AS revoked,0 AS show_activity,0 AS visibility;
            """, tx, ("owner", owner), ("type", connection_name), ("external", connection_id));
        Dictionary<string,object?> removed;
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return IntegrationEndpoints.Error(http.Request, 404, 404, "ConnectedAccount could not be found");
            removed = AccountSql.Row(reader, "integrations", "metadata_");
        }
        await tx.CommitAsync(ct);
        events.PublishToUser(owner, "USER_CONNECTIONS_UPDATE", removed);
        return Results.Text("OK");
    }

    private static IResult Unknown(HttpRequest request) => IntegrationEndpoints.Error(request, 400, 10017, "Unknown connection");
    private static IResult Revoked(HttpRequest request) => IntegrationEndpoints.Error(request, 400, 40012, "The connection has been revoked");

    private static async Task<IResult> AccessToken(string connection_name, string connection_id, HttpContext http, SpacebarDatabase database,
        IntegrationSettings settings, IHttpClientFactory clients, TimeProvider clock, IHostApplicationLifetime lifetime, IConfiguration configuration, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (connection_name is not ("spotify" or "twitch" or "youtube"))
            return IntegrationEndpoints.FieldError(http.Request, "provider_id", "This field must be one of (spotify, twitch, youtube)", "BASE_TYPE_CHOICES");
        var options = (await settings.ConnectionsAsync(ct))[connection_name];
        if (!options.Available) return IntegrationEndpoints.DisabledProvider(http.Request);
        var owner = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        await using var lookup = AccountSql.Command(db, """
            SELECT TOP (1) id FROM dbo.connected_accounts WHERE user_id=@owner AND type=@type AND external_id=@external ORDER BY id;
            """, null, ("owner", owner), ("type", connection_name), ("external", connection_id));
        if (await lookup.ExecuteScalarAsync(ct) is not long id) return Unknown(http.Request);

        // Serialize rotating refresh tokens on the primary key, including across server processes. Recheck ownership
        // under the lock: an unlink/relink between lookup and refresh must not write a token to the new link.
        await using var tx = db.BeginTransaction();
        await using var select = AccountSql.Command(db, """
            SELECT revoked,token_data FROM dbo.connected_accounts WITH (UPDLOCK,ROWLOCK)
            WHERE id=@id AND user_id=@owner AND type=@type AND external_id=@external;
            """, tx, ("id", id), ("owner", owner), ("type", connection_name), ("external", connection_id));
        JsonElement token;
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return Unknown(http.Request);
            if (reader.GetBoolean(0)) return Revoked(http.Request);
            token = reader.IsDBNull(1) ? default : JsonSerializer.Deserialize<JsonElement>(reader.GetString(1));
        }
        if (token.ValueKind != JsonValueKind.Object || !token.TryGetProperty("access_token", out var access) || access.ValueKind != JsonValueKind.String)
            return IntegrationEndpoints.Error(http.Request, 400, 0, "No token data");
        if (!Expired(token, clock.GetUtcNow().ToUnixTimeMilliseconds())) return Results.Ok(new { access_token = access.GetString() });
        // access-token.ts: a non-refreshable provider (youtube) or a missing refresh token is "Access token expired".
        var refreshable = connection_name is "spotify" or "twitch";
        if (!refreshable || !token.TryGetProperty("refresh_token", out var refresh) || refresh.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(refresh.GetString()))
            return IntegrationEndpoints.Error(http.Request, 400, 0, "Access token expired");

        // Once a refresh starts, finish storing any rotated token even if the HTTP client disconnects.
        var save = lifetime.ApplicationStopping;
        using var client = clients.CreateClient(ProviderHttp.ClientName);
        var provider = ConnectionProviders.All[connection_name].WithOverrides(configuration);
        using var request = new HttpRequestMessage(HttpMethod.Post, provider.TokenUrl);
        if (connection_name == "spotify")
        {
            // Spotify.refreshToken: Basic client credentials, refresh_token in the body.
            request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(options.ClientId + ":" + options.ClientSecret)));
            request.Content = new FormUrlEncodedContent(new Dictionary<string,string> { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh.GetString()! });
        }
        else
        {
            // Twitch.refreshToken: client credentials in the body.
            request.Content = new FormUrlEncodedContent(new Dictionary<string,string>
            {
                ["grant_type"] = "refresh_token", ["client_id"] = options.ClientId!, ["client_secret"] = options.ClientSecret!, ["refresh_token"] = refresh.GetString()!
            });
        }
        try
        {
            var fresh = await ProviderHttp.ReadAsync(client, request, save);
            var accessToken = fresh.Text("access_token");
            if (accessToken.Any(c => c is < '!' or > '~')) throw new ProviderResponseException();
            var stored = new Dictionary<string,object?> { ["access_token"] = accessToken, ["fetched_at"] = clock.GetUtcNow().ToUnixTimeMilliseconds(), ["refresh_token"] = refresh.GetString() };
            foreach (var key in new[] { "refresh_token", "expires_in", "expires_at", "scope", "token_type" })
                if (fresh.TryGetProperty(key, out var value)) stored[key] = value;
            await using var update = AccountSql.Command(db, "UPDATE dbo.connected_accounts SET token_data=@token WHERE id=@id AND user_id=@owner;",
                tx, ("token", JsonSerializer.Serialize(stored)), ("id", id), ("owner", owner));
            await update.ExecuteNonQueryAsync(save);
            await tx.CommitAsync(save);
            return Results.Ok(new { access_token = accessToken });
        }
        catch (ProviderResponseException e)
        {
            if (e.StatusCode == HttpStatusCode.Unauthorized)
            {
                await using var revoke = AccountSql.Command(db, "UPDATE dbo.connected_accounts SET revoked=1,token_data=NULL WHERE id=@id AND user_id=@owner;",
                    tx, ("id", id), ("owner", owner));
                await revoke.ExecuteNonQueryAsync(save);
                await tx.CommitAsync(save);
            }
            // The upstream refresh wrapper reports a general error on the failed request, even when it just revoked the link.
            return IntegrationEndpoints.Error(http.Request, 400, 0, "General error (such as a malformed request body, amongst other things)");
        }
    }

    private static bool Expired(JsonElement token, long now)
    {
        double? Number(string key)
        {
            if (!token.TryGetProperty(key, out var value)) return null;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var n)) return n;
            return value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var result) ? result : null;
        }
        // RefreshableConnection.TOKEN_EXPIRY_MARGIN_MS: a token within 60s of expiry counts as expired.
        const long margin = 60_000;
        return Number("expires_at") is { } absolute && absolute != 0 && absolute - margin < now ||
               Number("expires_in") is { } seconds && seconds != 0 && Number("fetched_at") is { } issued && issued + seconds * 1000 - margin < now;
    }
}
