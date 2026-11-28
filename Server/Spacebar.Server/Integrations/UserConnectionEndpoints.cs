// SPDX-License-Identifier: AGPL-3.0-or-later
// Wire projections: spacebar/server, src/api/routes/users/@me/connections and ConnectedAccountDTO.
using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static class UserConnectionEndpoints
{
    internal static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/users/@me/connections").AddEndpointFilter(InstanceEndpoints.RequireSession);
        group.MapGet("", List);
        group.MapPatch("/{connection_name}/{connection_id}", Update);
        group.MapDelete("/{connection_name}/{connection_id}", Delete);
        group.MapGet("/{connection_name}/{connection_id}/access-token", AccessToken);
    }

    // The list returns the external ID and, when present, the owner's access token. Neither
    // the provider registry nor the current enable flag controls access to an existing link.
    private static async Task<IResult> List(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        await using var db = await database.OpenAsync(ct);
        await using var command = AccountSql.Command(db, """
            SELECT ca.external_id AS id,ca.type,ca.name,ca.verified,ca.visibility,ca.show_activity,ca.revoked,
                   ca.friend_sync,ca.integrations,0 AS metadata_visibility,CAST(0 AS bit) AS two_way_link,token.access_token
            FROM dbo.connected_accounts AS ca
            OUTER APPLY OPENJSON(CASE WHEN ISJSON(ca.token_data, OBJECT)=1 THEN ca.token_data END)
                WITH (access_token nvarchar(max) '$.access_token') AS token
            WHERE ca.user_id=@owner ORDER BY ca.id;
            """, null, ("owner", ClientCompatibility.UserId(http)));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var accounts = new List<Dictionary<string,object?>>();
        while (await reader.ReadAsync(ct))
        {
            var row = AccountSql.Row(reader, "integrations");
            if (row["access_token"] is null) row.Remove("access_token");
            accounts.Add(row);
        }
        return Results.Ok(accounts);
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
                inserted.show_activity,inserted.revoked,inserted.friend_sync,inserted.integrations,
                CONVERT(int,COALESCE(@metadata,0)) AS metadata_visibility,CAST(0 AS bit) AS two_way_link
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
        IntegrationSettings settings, IHttpClientFactory clients, TimeProvider clock, IHostApplicationLifetime lifetime, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (connection_name is not ("twitch" or "youtube"))
            return IntegrationEndpoints.FieldError(http.Request, "provider_id", "This field must be one of (twitch, youtube)", "BASE_TYPE_CHOICES");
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
        if (connection_name != "twitch") return IntegrationEndpoints.Error(http.Request, 400, 0, "Access token expired");
        if (!token.TryGetProperty("refresh_token", out var refresh) || refresh.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(refresh.GetString()))
            return IntegrationEndpoints.Error(http.Request, 500, 500, "Error: No refresh token available.");

        // Once a refresh starts, finish storing any rotated token even if the HTTP client disconnects.
        var save = lifetime.ApplicationStopping;
        using var client = clients.CreateClient(ProviderHttp.ClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, ConnectionProviders.All["twitch"].TokenUrl)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string,string>
            {
                ["grant_type"] = "refresh_token", ["client_id"] = options.ClientId!, ["client_secret"] = options.ClientSecret!, ["refresh_token"] = refresh.GetString()!
            })
        };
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
        return Number("expires_at") is { } absolute && absolute != 0 && absolute < now ||
               Number("expires_in") is { } seconds && seconds != 0 && Number("fetched_at") is { } issued && issued + seconds * 1000 < now;
    }
}
