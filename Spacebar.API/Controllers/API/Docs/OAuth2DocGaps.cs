// SPDX-License-Identifier: AGPL-3.0-or-later
// Documented-shape completion for pages/topics/oauth2.mdx
// (https://docs.discord.food/topics/oauth2, discord-userdoccers master).
//
// RouteHeader inventory on that page, and where each route is served:
//   GET    /oauth2/@me                                   Applications/OAuth2Routes.cs
//   GET    /oauth2/keys                                  Applications/ApplicationStoreAndRoleConnections.cs
//   GET    /oauth2/userinfo                              Applications/OAuth2Routes.cs
//   POST   /oauth2/device/authorize                      here (device code grant issuance)
//   POST   /oauth2/device/verify                         here, Order -1 over Missing/MiscMissing.cs
//   POST   /oauth2/device/finish                         here, Order -1 over Missing/MiscMissing.cs
//   POST   /oauth2/token                                Applications/OAuth2Routes.cs; the device_code
//                                                       grant is added here (middleware, see below)
//   POST   /oauth2/token/revoke                          Applications/OAuth2Routes.cs
//   POST   /partner-sdk/token                           PartnerSdk/PartnerSdkEndpoints.cs
//   POST   /partner-sdk/child-token                      here
//   POST   /partner-sdk/token/bot                        PartnerSdk/PartnerSdkEndpoints.cs
//   POST   /partner-sdk/provisional-accounts/unmerge     PartnerSdk/PartnerSdkEndpoints.cs
//   POST   /partner-sdk/provisional-accounts/unmerge/bot PartnerSdk/PartnerSdkEndpoints.cs
//   GET    /oauth2/tokens                                Applications/OAuth2Routes.cs
//   GET    /oauth2/applications/{application.id}/tokens  here
//   GET    /oauth2/authorize                             Applications/BotsAndAuthorization.cs
//   POST   /oauth2/authorize                             Applications/BotsAndAuthorization.cs
//   GET    /oauth2/tokens/{token.id}                     Applications/OAuth2Routes.cs
//   DELETE /oauth2/tokens/{token.id}                     Applications/OAuth2Routes.cs
//
// The device code grant has no table in the native schema and this file may not add one, so
// pending device codes live in memory for their documented 300 second lifetime; the tokens the
// flow eventually issues go through OAuth2Routes.IssueTokenFor like every other grant.
using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class OAuth2DocGapsEndpoints
{
    private const int DeviceCodeLifetimeSeconds = 300;
    private const int DevicePollIntervalSeconds = 5;
    private const int PartnerTokenLifetimeSeconds = 604800;
    private const string DeviceGrantType = "urn:ietf:params:oauth:grant-type:device_code";
    private const string UserCodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public static void Map(WebApplication app)
    {
        app.MapPost("/api/oauth2/device/authorize",
            (Func<HttpContext, SpacebarDatabase, InstanceSettings, CancellationToken, Task<IResult>>)DeviceAuthorize);
        // Missing/MiscMissing.cs answers these two with generic placeholders; the documented shape
        // wins through a lower endpoint Order (duplicate templates otherwise throw).
        Override(app, "POST", "/api/oauth2/device/verify", DeviceVerify);
        Override(app, "POST", "/api/oauth2/device/finish", DeviceFinish);
        app.MapPost("/api/partner-sdk/child-token",
            (Func<HttpContext, JsonElement, SpacebarDatabase, SpacebarSnowflake, CancellationToken, Task<IResult>>)ChildToken);
        app.MapGet("/api/oauth2/applications/{applicationId:long}/tokens",
            (Func<HttpContext, long, SpacebarDatabase, SpacebarSessions, CancellationToken, Task<IResult>>)ApplicationAuthorizations);
        // /oauth2/token is owned by OAuth2Routes.cs, which this file may not edit; the device_code
        // grant is intercepted before that endpoint runs. ReadFormAsync caches the parsed form, so
        // the other grants still read it again in ExchangeToken unchanged.
        app.Use(async (HttpContext context, Func<Task> next) => await DeviceCodeGrant(context, next));
    }

    private static void Override(WebApplication app, string method, string pattern, Func<HttpContext, Task<IResult>> handler) =>
        app.MapMethods(pattern, [method], handler).Add(builder =>
        {
            if (builder is RouteEndpointBuilder endpoint) endpoint.Order = -1;
        });

    // ------------------------------------------------------------------ device code grant

    private sealed class DeviceGrant(string userCode, long clientId, string[] scopes)
    {
        public string UserCode { get; } = userCode;
        public long ClientId { get; } = clientId;
        public string[] Scopes { get; } = scopes;
        public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset LastPolledAt { get; set; } = DateTimeOffset.UtcNow;
        // pending -> granting -> granted|denied. The token endpoint treats anything that is not
        // granted/denied as still pending, which keeps the exchange from racing the finish call.
        public string Status { get; set; } = "pending";
        public long? UserId { get; set; }
        public long? AuthorizationId { get; set; }
        public bool Expired => DateTimeOffset.UtcNow - CreatedAt > TimeSpan.FromSeconds(DeviceCodeLifetimeSeconds);
    }

    private static readonly ConcurrentDictionary<string, DeviceGrant> DeviceCodes = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> DeviceCodesByUserCode = new(StringComparer.OrdinalIgnoreCase);

    private static void PurgeExpiredGrants()
    {
        foreach (var pair in DeviceCodes)
            if (pair.Value.Expired && DeviceCodes.TryRemove(pair.Key, out var removed))
                DeviceCodesByUserCode.TryRemove(removed.UserCode, out _);
    }

    private static void RemoveGrant(string deviceCode)
    {
        if (DeviceCodes.TryRemove(deviceCode, out var grant))
            DeviceCodesByUserCode.TryRemove(grant.UserCode, out _);
    }

    private static DeviceGrant? FindGrantByUserCode(string raw)
    {
        string normalized = NormalizeUserCode(raw);
        if (!DeviceCodesByUserCode.TryGetValue(normalized, out var deviceCode) ||
            !DeviceCodes.TryGetValue(deviceCode, out var grant))
            return null;
        if (!grant.Expired) return grant;
        RemoveGrant(deviceCode);
        return null;
    }

    private static string NormalizeUserCode(string code) =>
        new(code.Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private static string NewUserCode()
    {
        Span<char> chars = stackalloc char[8];
        for (int i = 0; i < chars.Length; i++)
            chars[i] = UserCodeAlphabet[RandomNumberGenerator.GetInt32(UserCodeAlphabet.Length)];
        return new string(chars);
    }

    // POST /oauth2/device/authorize: form params client_id/client_secret (basic auth also
    // accepted) and scope; answers the device_code/user_code pair the docs describe.
    private static async Task<IResult> DeviceAuthorize(HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        if (!http.Request.HasFormContentType)
            return OAuthError("invalid_request", "Expected application/x-www-form-urlencoded request body");
        IFormCollection form;
        try { form = await http.Request.ReadFormAsync(ct); }
        catch { return OAuthError("invalid_request", "Expected application/x-www-form-urlencoded request body"); }
        foreach (var (name, max) in new[] { ("client_id", 20), ("client_secret", 256), ("scope", 1024) })
            if (form[name].ToString().Length > max) return OAuthError("invalid_request", $"{name} is too long");
        await using var db = await database.OpenAsync(ct);
        var (client, clientError) = await AuthenticateClient(db, form, http.Request, ct);
        if (clientError is not null) return clientError;
        string[] scopes = form["scope"].ToString().Split([' ', '+'], StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (scopes.Length == 0) scopes = ["identify"];
        if (scopes.Any(s => !OAuth2Routes.AllScopes.Contains(s, StringComparer.Ordinal)))
            return OAuthError("invalid_scope", "Requested scope is invalid");

        PurgeExpiredGrants();
        string deviceCode = OAuth2Routes.RandomToken(32);
        string userCode;
        do { userCode = NewUserCode(); } while (DeviceCodesByUserCode.ContainsKey(userCode));
        DeviceCodes[deviceCode] = new DeviceGrant(userCode, client!.Id, scopes);
        DeviceCodesByUserCode[userCode] = deviceCode;

        http.Response.Headers.CacheControl = "no-store";
        string origin = settings.PublicOrigin.TrimEnd('/');
        return Results.Json(new
        {
            device_code = deviceCode,
            user_code = userCode,
            verification_uri = origin + "/activate",
            verification_uri_complete = origin + "/activate?user_code=" + Uri.EscapeDataString(userCode),
            expires_in = DeviceCodeLifetimeSeconds,
            interval = DevicePollIntervalSeconds
        });
    }

    // POST /oauth2/device/verify: {user_code} -> scopes/client_id/two_way_link_code/type. There is
    // no two-way-link store in the native schema, so that field is always null.
    private static async Task<IResult> DeviceVerify(HttpContext http)
    {
        var ct = http.RequestAborted;
        var sessions = http.RequestServices.GetRequiredService<SpacebarSessions>();
        var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
        long? user = await sessions.FindUserAsync(http.Request.Headers.Authorization.ToString(), ct);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await JsonBody(http);
        string? rawCode = Text(body, "user_code", 64);
        if (rawCode is null) return FieldError("user_code", "This field is required.");
        var grant = FindGrantByUserCode(rawCode);
        if (grant is null) return UnknownUserCode();
        await using var db = await database.OpenAsync(ct);
        if (await AccountSql.Command(db, "SELECT 1 FROM dbo.applications WHERE id=@id", null, ("id", grant.ClientId))
                .ExecuteScalarAsync(ct) is null)
            return UnknownUserCode();
        string status;
        lock (grant) status = grant.Status is "granted" or "denied" ? grant.Status : "pending";
        return Results.Json(new
        {
            scopes = grant.Scopes,
            client_id = grant.ClientId.ToString(CultureInfo.InvariantCulture),
            two_way_link_code = (string?)null,
            type = status
        });
    }

    // POST /oauth2/device/finish: {user_code, result: granted|denied} -> 204. Granting records the
    // same application_authorizations row the consent flow writes, so refresh/[email protected] keep working.
    private static async Task<IResult> DeviceFinish(HttpContext http)
    {
        var ct = http.RequestAborted;
        var sessions = http.RequestServices.GetRequiredService<SpacebarSessions>();
        var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
        var ids = http.RequestServices.GetRequiredService<SpacebarSnowflake>();
        long? user = await sessions.FindUserAsync(http.Request.Headers.Authorization.ToString(), ct);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await JsonBody(http);
        string? rawCode = Text(body, "user_code", 64);
        string? result = Text(body, "result", 16);
        if (rawCode is null) return FieldError("user_code", "This field is required.");
        if (result is not ("granted" or "denied")) return FieldError("result", "Must be one of granted, denied.");
        var grant = FindGrantByUserCode(rawCode);
        if (grant is null) return UnknownUserCode();
        lock (grant)
        {
            if (grant.Status is "granted" or "denied") return Results.NoContent();
            if (grant.Status == "granting") return Results.Json(new { message = "Device flow is being completed" }, statusCode: 409);
            grant.Status = "granting";
        }
        if (result == "denied")
        {
            lock (grant) { grant.Status = "denied"; grant.UserId = user; }
            return Results.NoContent();
        }
        try
        {
            await using var db = await database.OpenAsync(ct);
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            if (await AccountSql.Command(db, "SELECT 1 FROM dbo.applications WHERE id=@id", tx, ("id", grant.ClientId))
                    .ExecuteScalarAsync(ct) is null)
                return UnknownUserCode();
            string[] scopes = grant.Scopes.Where(s => s != "bot").Distinct(StringComparer.Ordinal).ToArray();
            long authorizationId;
            await using (var read = AccountSql.Command(db,
                "SELECT id,scopes FROM dbo.application_authorizations WITH (UPDLOCK,HOLDLOCK) WHERE user_id=@u AND application_id=@a",
                tx, ("u", user), ("a", grant.ClientId)))
            {
                long? existingId = null;
                string? existingScopes = null;
                await using (var reader = await read.ExecuteReaderAsync(ct))
                    if (await reader.ReadAsync(ct)) { existingId = reader.GetInt64(0); existingScopes = reader.GetString(1); }
                if (existingId is long id)
                {
                    authorizationId = id;
                    var merged = (JsonSerializer.Deserialize<string[]>(existingScopes!) ?? []).Concat(scopes)
                        .Distinct(StringComparer.Ordinal).ToArray();
                    await AccountSql.Command(db, "UPDATE dbo.application_authorizations SET scopes=@scopes WHERE id=@id",
                        tx, ("scopes", JsonSerializer.Serialize(merged)), ("id", id)).ExecuteNonQueryAsync(ct);
                }
                else
                {
                    authorizationId = ids.Next();
                    await AccountSql.Command(db,
                        "INSERT dbo.application_authorizations(id,user_id,application_id,scopes,integration_type) VALUES(@id,@u,@a,@scopes,0)",
                        tx, ("id", authorizationId), ("u", user), ("a", grant.ClientId), ("scopes", JsonSerializer.Serialize(scopes)))
                        .ExecuteNonQueryAsync(ct);
                }
            }
            await tx.CommitAsync(ct);
            lock (grant) { grant.Status = "granted"; grant.UserId = user; grant.AuthorizationId = authorizationId; }
            return Results.NoContent();
        }
        catch
        {
            lock (grant) grant.Status = "pending";
            throw;
        }
    }

    // Device code grant on POST /oauth2/token (RFC 8628 section 3.4/3.5): pending and slow_down
    // while the user has not finished, access_denied when they refused, expired_token past the
    // documented 300 seconds, and the usual access token response once granted.
    private static async Task DeviceCodeGrant(HttpContext http, Func<Task> next)
    {
        if (!HttpMethods.IsPost(http.Request.Method) ||
            !string.Equals(http.Request.Path.Value, "/api/oauth2/token", StringComparison.OrdinalIgnoreCase) ||
            !http.Request.HasFormContentType)
        {
            await next();
            return;
        }
        IFormCollection form;
        try { form = await http.Request.ReadFormAsync(http.RequestAborted); }
        catch { await next(); return; }
        if (!string.Equals(form["grant_type"].ToString(), DeviceGrantType, StringComparison.Ordinal))
        {
            await next();
            return;
        }
        var ct = http.RequestAborted;
        var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
        var ids = http.RequestServices.GetRequiredService<SpacebarSnowflake>();
        await using var db = await database.OpenAsync(ct);
        var (client, clientError) = await AuthenticateClient(db, form, http.Request, ct);
        if (clientError is not null) { await clientError.ExecuteAsync(http); return; }
        string raw = form["device_code"].ToString();
        if (raw.Length is 0 or > 256) { await OAuthError("invalid_request", "Missing or invalid device_code").ExecuteAsync(http); return; }
        if (!DeviceCodes.TryGetValue(raw, out var grant) || grant.Expired)
        {
            RemoveGrant(raw);
            await OAuthError("expired_token", "The device code has expired").ExecuteAsync(http);
            return;
        }
        if (grant.ClientId != client!.Id)
        {
            await OAuthError("invalid_grant", "Invalid device code").ExecuteAsync(http);
            return;
        }
        bool slowDown = false;
        string status;
        lock (grant)
        {
            status = grant.Status;
            if (status is not ("granted" or "denied"))
            {
                var now = DateTimeOffset.UtcNow;
                slowDown = now - grant.LastPolledAt < TimeSpan.FromSeconds(DevicePollIntervalSeconds);
                grant.LastPolledAt = now;
            }
        }
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
        if (status is not ("granted" or "denied"))
        {
            await (slowDown
                    ? OAuthError("slow_down", "Polling too quickly")
                    : OAuthError("authorization_pending", "The authorization request is still pending"))
                .ExecuteAsync(http);
            return;
        }
        if (status == "denied")
        {
            RemoveGrant(raw);
            await OAuthError("access_denied", "The user denied the authorization request").ExecuteAsync(http);
            return;
        }
        long userId, authorizationId;
        string[] scopes;
        lock (grant)
        {
            userId = grant.UserId!.Value;
            authorizationId = grant.AuthorizationId!.Value;
            scopes = grant.Scopes;
        }
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await using (var live = AccountSql.Command(db,
            "SELECT 1 FROM dbo.application_authorizations WHERE id=@id AND user_id=@u AND application_id=@a",
            tx, ("id", authorizationId), ("u", userId), ("a", client.Id)))
        {
            if (await live.ExecuteScalarAsync(ct) is null)
            {
                await tx.RollbackAsync(ct);
                RemoveGrant(raw);
                await OAuthError("invalid_grant", "Authorization was revoked").ExecuteAsync(http);
                return;
            }
        }
        object response = await OAuth2Routes.IssueTokenFor(db, tx, ids.Next(), userId, client.Id, authorizationId,
            scopes, refresh: true, codeHash: null, ct);
        await tx.CommitAsync(ct);
        RemoveGrant(raw);
        await Results.Json(response).ExecuteAsync(http);
    }

    // ------------------------------------------------------------------ oauth2 client auth

    private sealed record OAuthClient(long Id, int Flags, string? SecretHash);

    // Same rules as OAuth2Routes.AuthenticateClient for the public-client flag: client_id and
    // client_secret come from the form or basic auth, and only PUBLIC_OAUTH2_CLIENT may omit the
    // secret.
    private static async Task<(OAuthClient? Client, IResult? Error)> AuthenticateClient(SqlConnection db,
        IFormCollection form, HttpRequest request, CancellationToken ct)
    {
        string? id = form["client_id"].FirstOrDefault();
        string? secret = form["client_secret"].FirstOrDefault();
        string? header = request.Headers.Authorization.FirstOrDefault();
        if (header?.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase) == true)
        {
            try
            {
                string raw = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..].Trim()));
                int colon = raw.IndexOf(':');
                if (colon < 0) throw new FormatException();
                id = Uri.UnescapeDataString(raw[..colon]);
                secret = Uri.UnescapeDataString(raw[(colon + 1)..]);
            }
            catch (FormatException) { return (null, OAuthError("invalid_client", "Invalid client authentication", 401)); }
        }
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out long clientId) || clientId <= 0)
            return (null, OAuthError("invalid_client", "Unknown client", 401));
        int flags;
        string? secretHash;
        await using (var cmd = AccountSql.Command(db, "SELECT flags,client_secret_hash FROM dbo.applications WHERE id=@id", null, ("id", clientId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return (null, OAuthError("invalid_client", "Unknown client", 401));
            flags = reader.GetInt32(0);
            secretHash = reader.IsDBNull(1) ? null : reader.GetString(1);
        }
        bool isPublic = (flags & OAuth2Routes.PublicClientFlag) == OAuth2Routes.PublicClientFlag;
        if (secret is null)
        {
            if (!isPublic) return (null, OAuthError("invalid_client", "Missing client_secret", 401));
        }
        else
        {
            byte[] expected = Encoding.ASCII.GetBytes(secretHash ?? "");
            byte[] actual = Encoding.ASCII.GetBytes(OAuth2Routes.Hash(secret));
            if (expected.Length != actual.Length || !CryptographicOperations.FixedTimeEquals(expected, actual))
                return (null, OAuthError("invalid_client", "Invalid client_secret", 401));
        }
        return (new OAuthClient(clientId, flags, secretHash), null);
    }

    // ------------------------------------------------------------------ authorizations

    // GET /oauth2/applications/{application.id}/tokens: every authorization the caller holds for
    // that application (the /oauth2/tokens list keeps only the most recent per application).
    private static async Task<IResult> ApplicationAuthorizations(HttpContext http, long applicationId,
        SpacebarDatabase database, SpacebarSessions sessions, CancellationToken ct)
    {
        long? user = await sessions.FindUserAsync(http.Request.Headers.Authorization.ToString(), ct);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await database.OpenAsync(ct);
        if (await AccountSql.Command(db, "SELECT 1 FROM dbo.applications WHERE id=@id", null, ("id", applicationId))
                .ExecuteScalarAsync(ct) is null)
            return Results.Json(new { code = 10002, message = "Unknown Application" }, statusCode: 404);
        await using var cmd = AccountSql.Command(db, """
            SELECT x.id,x.application_id,x.scopes,a.name,a.icon,a.description,a.summary,a.hook,a.bot_public,a.bot_require_code_grant,a.verify_key,a.flags,a.owner_id,a.bot_user_id
            FROM dbo.application_authorizations x JOIN dbo.applications a ON a.id=x.application_id
            WHERE x.user_id=@u AND x.application_id=@a
            ORDER BY x.created_at DESC
            """, null, ("u", user), ("a", applicationId));
        var result = new List<object>();
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
        {
            var application = new
            {
                id = ApplicationEndpoints.Snow(rows.GetInt64(1)),
                name = rows.GetString(3),
                icon = rows.IsDBNull(4) ? null : rows.GetValue(4),
                description = rows.IsDBNull(5) ? "" : rows.GetValue(5),
                summary = rows.IsDBNull(6) ? "" : rows.GetValue(6),
                hook = rows.GetBoolean(7),
                bot_public = rows.GetBoolean(8),
                bot_require_code_grant = rows.GetBoolean(9),
                verify_key = rows.GetString(10),
                flags = rows.GetInt32(11),
                owner_id = ApplicationEndpoints.Snow(rows.GetInt64(12)),
                bot_user_id = rows.IsDBNull(13) ? null : ApplicationEndpoints.Snow(rows.GetInt64(13))
            };
            result.Add(new
            {
                id = ApplicationEndpoints.Snow(rows.GetInt64(0)),
                scopes = JsonSerializer.Deserialize<string[]>(rows.GetString(2)) ?? [],
                application
            });
        }
        return Results.Json(result);
    }

    // ------------------------------------------------------------------ partner sdk

    // POST /partner-sdk/child-token: exchanges a parent application token for one bound to a child
    // application. A child is only reachable when it shares the parent's owner or team, since the
    // native schema has no explicit parent/child application link.
    private static async Task<IResult> ChildToken(HttpContext http, JsonElement body, SpacebarDatabase database,
        SpacebarSnowflake ids, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object) return Invalid(http.Request, "body", "Expected a JSON object");
        if (!body.TryGetProperty("child_application_id", out var childValue) || !TrySnowflake(childValue, out long childId) || childId <= 0)
            return Invalid(http.Request, "child_application_id", "Value is not a snowflake");
        if (!body.TryGetProperty("parent_access_token", out var tokenValue) || tokenValue.ValueKind != JsonValueKind.String ||
            tokenValue.GetString() is not { Length: >= 1 and <= 10240 } parentToken)
            return Invalid(http.Request, "parent_access_token", "Must be between 1 and 10240 in length");

        await using var db = await database.OpenAsync(ct);
        long parentApp;
        long? provisionalAccountId, userId;
        string scope;
        await using (var read = AccountSql.Command(db, """
            SELECT TOP (1) application_id,provisional_account_id,user_id,scope
            FROM dbo.partner_tokens
            WHERE access_token_hash=@hash AND revoked_at IS NULL AND expires_at>SYSUTCDATETIME()
            """, null, ("hash", OAuth2Routes.Hash(parentToken))))
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
                return Results.Json(new { code = 40001, message = "Invalid parent access token" }, statusCode: 401);
            parentApp = reader.GetInt64(0);
            provisionalAccountId = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            userId = reader.IsDBNull(2) ? null : reader.GetInt64(2);
            scope = reader.GetString(3);
        }

        var child = await ReadApplicationOwner(db, childId, ct);
        if (child is null) return Results.Json(new { code = 10002, message = "Unknown Application" }, statusCode: 404);
        var parent = await ReadApplicationOwner(db, parentApp, ct);
        if (parent is null) return Results.Json(new { code = 10002, message = "Unknown Application" }, statusCode: 404);
        if (parent.Value.Owner != child.Value.Owner && !(parent.Value.Team is long team && child.Value.Team == team))
            return Results.Json(new { code = 50001, message = "Missing Access" }, statusCode: 403);

        string access = OAuth2Routes.RandomToken();
        await using (var insert = AccountSql.Command(db, """
            INSERT dbo.partner_tokens (id,application_id,provisional_account_id,user_id,token_type,scope,access_token_hash,expires_at)
            VALUES (@id,@a,@p,@u,N'Bearer',@scope,@hash,DATEADD(second,@ttl,SYSUTCDATETIME()));
            """, null, ("id", ids.Next()), ("a", childId),
            ("p", (object?)provisionalAccountId ?? DBNull.Value), ("u", (object?)userId ?? DBNull.Value),
            ("scope", scope), ("hash", OAuth2Routes.Hash(access)), ("ttl", PartnerTokenLifetimeSeconds)))
            await insert.ExecuteNonQueryAsync(ct);
        http.Response.Headers.CacheControl = "no-store";
        return Results.Json(new
        {
            token_type = "Bearer",
            access_token = access,
            expires_in = PartnerTokenLifetimeSeconds,
            scope,
            refresh_token = (string?)null
        });
    }

    private static async Task<(long Owner, long? Team)?> ReadApplicationOwner(SqlConnection db, long applicationId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT owner_id,team_id FROM dbo.applications WHERE id=@id", null, ("id", applicationId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return (reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1));
    }

    // ------------------------------------------------------------------ helpers

    private static IResult OAuthError(string error, string description, int status = 400) =>
        Results.Json(new { error, error_description = description }, statusCode: status);

    private static IResult FieldError(string field, string message) =>
        Results.Json(new
        {
            code = 50035,
            message = "Invalid Form Body",
            errors = new Dictionary<string, object>
            {
                [field] = new { _errors = new[] { new { code = "BASE_TYPE_INVALID", message } } }
            }
        }, statusCode: 400);

    private static IResult UnknownUserCode() => FieldError("user_code", "Invalid user code");

    private static IResult Invalid(HttpRequest request, string field, string message) =>
        Results.Json(new
        {
            code = 50035,
            message = "Invalid Form Body",
            errors = new Dictionary<string, object>
            {
                [field] = new { _errors = new[] { new { code = "BASE_TYPE_INVALID", message } } }
            },
            request = SpacebarHttp.RequestLine(request)
        }, statusCode: 400);

    private static async Task<JsonElement?> JsonBody(HttpContext http)
    {
        if (http.Request.ContentLength is null or 0) return null;
        try
        {
            using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            return document.RootElement.Clone();
        }
        catch (JsonException) { return null; }
    }

    private static string? Text(JsonElement? body, string name, int max)
    {
        if (body is not { ValueKind: JsonValueKind.Object } obj || !obj.TryGetProperty(name, out var value) ||
            value.ValueKind != JsonValueKind.String)
            return null;
        string? text = value.GetString();
        return text is { Length: > 0 } && text.Length <= max ? text : null;
    }

    private static bool TrySnowflake(JsonElement value, out long id)
    {
        id = 0;
        if (value.ValueKind == JsonValueKind.String)
            return long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out id) && id >= 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out id) && id >= 0;
    }
}
