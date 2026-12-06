// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Spacebar.Server.Data;

namespace Spacebar.Server;

internal static class OAuth2Routes
{
    internal const int PublicClientFlag = 1 << 8;
    internal const int CodeLifetimeSeconds = 600;
    internal const int TokenLifetimeSeconds = 604800;
    internal static readonly string[] AllScopes = [
        "activities.read","activities.write","applications.builds.read","applications.builds.upload","applications.commands",
        "applications.commands.update","applications.commands.permissions.update","applications.entitlements","applications.store.update",
        "bot","connections","dm_channels.read","email","gdm.join","guilds","guilds.join","guilds.members.read","identify",
        "identify.premium","messages.read","openid","relationships.read","role_connections.write","rpc","rpc.activities.write",
        "rpc.notifications.read","rpc.voice.read","rpc.voice.write","voice","webhook.incoming"];
    private static readonly HashSet<string> ClientCredentialScopes = new(StringComparer.Ordinal) {
        "identify","email","connections","guilds","guilds.members.read","applications.commands.update",
        "applications.commands.permissions.update","applications.entitlements","role_connections.write" };

    private sealed class OAuthProtocolError(int status, string error, string description) : Exception(description)
    {
        internal IResult Result => Results.Json(new { error, error_description = description }, statusCode: status);
    }

    internal static void Map(WebApplication app)
    {
        app.MapPost("/api/oauth2/token", ExchangeToken);
        app.MapPost("/api/oauth2/token/revoke", RevokeToken);
        app.MapGet("/api/oauth2/@me", CurrentAuthorization);
        app.MapGet("/api/oauth2/tokens", ListAuthorizations);
        app.MapGet("/api/oauth2/tokens/{authorizationId:long}", GetAuthorization);
        app.MapDelete("/api/oauth2/tokens/{authorizationId:long}", DeleteAuthorization);
    }

    // Upstream oauth2/userinfo.ts: route({ oauth2: ["openid", "identify"] }) accepts either an
    // OAuth2 bearer token carrying one of those scopes, or an ordinary logged-in session (no
    // req.oauth2 at all, full access to the caller's own identity). "email" gates the email fields.
    internal static void MapUserInfo(WebApplication app) => app.MapGet("/api/oauth2/userinfo", UserInfo);

    private static async Task<IResult> UserInfo(HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, InstanceSettings settings, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        string? raw = Bearer(http.Request);
        if (raw is not null)
        {
            long oauthUser = 0; string[] scopes = []; bool matched = false;
            await using (var cmd = AccountSql.Command(db, "SELECT user_id,scopes FROM dbo.oauth2_tokens WHERE access_token_hash=@hash AND expires_at>SYSUTCDATETIME()", null, ("hash", Hash(raw))))
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
                if (await reader.ReadAsync(ct)) { matched = true; oauthUser = reader.GetInt64(0); scopes = JsonSerializer.Deserialize<string[]>(reader.GetString(1)) ?? []; }
            if (matched)
            {
                if (!scopes.Contains("identify", StringComparer.Ordinal) && !scopes.Contains("openid", StringComparer.Ordinal))
                    return SpacebarHttp.Unauthenticated(http.Request);
                return await BuildUserInfo(db, oauthUser, scopes.Contains("email", StringComparer.Ordinal), settings, http, ct);
            }
        }
        var identity = await sessions.AuthenticateAsync(http.Request.Headers.Authorization.ToString(), http.Connection.RemoteIpAddress?.ToString(), SpacebarSessions.RequestFingerprint(http), ct);
        if (identity is null) return SpacebarHttp.Unauthenticated(http.Request);
        return await BuildUserInfo(db, identity.UserId, emailAllowed: true, settings, http, ct);
    }

    private static async Task<IResult> BuildUserInfo(SqlConnection db, long userId, bool emailAllowed, InstanceSettings settings, HttpContext http, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT u.username,u.avatar,u.email,u.verified,COALESCE(s.locale,N'en-US')
            FROM dbo.users u LEFT JOIN dbo.user_settings s ON s.[index]=u.settings_index
            WHERE u.id=@u AND u.disabled=0 AND u.deleted=0
            """, null, ("u", userId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return SpacebarHttp.Unauthenticated(http.Request);
        string username = reader.GetString(0);
        string? avatar = reader.IsDBNull(1) ? null : reader.GetString(1);
        string? email = emailAllowed && !reader.IsDBNull(2) ? reader.GetString(2) : null;
        bool verified = emailAllowed && !reader.IsDBNull(3) && reader.GetBoolean(3);
        string locale = reader.GetString(4);
        string picture = avatar is not null
            ? $"{settings.Cdn}/avatars/{userId}/{Uri.EscapeDataString(avatar)}.png"
            : $"{settings.Cdn}/embed/avatars/{userId % 6}.png";
        http.Response.Headers.CacheControl = "no-store";
        return Results.Json(new
        {
            sub = ApplicationEndpoints.Snow(userId), email, email_verified = verified,
            preferred_username = username, nickname = username, picture, locale
        });
    }

    internal static string Hash(string token) => WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    internal static string RandomToken(int bytes = 32) => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(bytes));

    internal static string ValidateRedirect(GuildRow app, string redirect)
    {
        if (redirect.Length is 0 or > 2048 || redirect.Any(c => c <= 0x20 || c == 0x7f) ||
            !Uri.TryCreate(redirect, UriKind.Absolute, out var uri) ||
            uri.Scheme is "javascript" or "data" or "vbscript" or "file" or "blob" or "about" or "filesystem")
            throw new GuildError(400, 50035, "Invalid OAuth2 redirect_uri");
        string[] configured;
        try { configured = app["redirect_uris"] is JsonElement { ValueKind: JsonValueKind.Array } json ? json.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : []; }
        catch (JsonException) { configured = []; }
        if (!configured.Contains(redirect, StringComparer.Ordinal)) throw new GuildError(400, 50035, "Invalid OAuth2 redirect_uri");
        return redirect;
    }

    internal static string? ValidateChallenge(string challenge, string method)
    {
        if (challenge.Length == 0 && method.Length == 0) return null;
        if (method != "S256" || challenge.Length is < 43 or > 128 || challenge.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new GuildError(400, 50035, "code_challenge_method must be S256 with a valid code_challenge");
        return challenge;
    }

    private sealed record Client(long Id, long OwnerId, int Flags, string? SecretHash);
    private static async Task<Client> AuthenticateClient(SqlConnection db, SqlTransaction? tx, IFormCollection form, HttpRequest request, bool optionalPublic, bool requireSecret, CancellationToken ct)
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
            catch (FormatException) { throw OAuthError("invalid_client", "Invalid client authentication", 401); }
        }
        if (!long.TryParse(id, out long clientId) || clientId <= 0) throw OAuthError("invalid_client", "Unknown client", 401);
        var rows = await AccountSql.Command(db, "SELECT id,owner_id,flags,client_secret_hash FROM dbo.applications WHERE id=@id", tx, ("id", clientId)).ExecuteReaderAsync(ct);
        Client? client = null;
        await using (rows) if (await rows.ReadAsync(ct)) client = new(rows.GetInt64(0), rows.GetInt64(1), rows.GetInt32(2), rows.IsDBNull(3) ? null : rows.GetString(3));
        if (client is null) throw OAuthError("invalid_client", "Unknown client", 401);
        bool isPublic = (client.Flags & PublicClientFlag) == PublicClientFlag;
        if (secret is null)
        {
            if (requireSecret || !optionalPublic || !isPublic) throw OAuthError("invalid_client", "Missing client_secret", 401);
        }
        else
        {
            string supplied = Hash(secret);
            byte[] expected = Encoding.ASCII.GetBytes(client.SecretHash ?? "");
            byte[] actual = Encoding.ASCII.GetBytes(supplied);
            if (expected.Length != actual.Length || !CryptographicOperations.FixedTimeEquals(expected, actual))
                throw OAuthError("invalid_client", "Invalid client_secret", 401);
        }
        return client;
    }

    private static OAuthProtocolError OAuthError(string error, string description, int status = 400) => new(status, error, description);

    private static async Task<IResult> ExchangeToken(HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        IFormCollection form;
        try { form = await http.Request.ReadFormAsync(ct); }
        catch { return OAuthError("invalid_request", "Expected application/x-www-form-urlencoded request body").Result; }
        foreach (var (name, max) in new[] { ("grant_type",64), ("code",4096), ("code_verifier",128), ("redirect_uri",2048), ("refresh_token",512), ("scope",1024), ("client_id",20), ("client_secret",256) })
            if (form[name].ToString().Length > max) return OAuthError("invalid_request", $"{name} is too long").Result;
        string grant = form["grant_type"].ToString();
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
        try
        {
            await using var db = await database.OpenAsync(ct);
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            IResult response;
            if (grant == "authorization_code") response = await ExchangeCode(http, db, tx, form, snowflakes, ct);
            else if (grant == "refresh_token") response = await Refresh(http, db, tx, form, snowflakes, ct);
            else if (grant == "client_credentials") response = await ClientCredentials(http, db, tx, form, snowflakes, ct);
            else return OAuthError("unsupported_grant_type", "Unsupported grant_type").Result;
            await tx.CommitAsync(ct);
            return response;
        }
        catch (OAuthProtocolError e) { return e.Result; }
    }

    private static async Task<IResult> ExchangeCode(HttpContext http, SqlConnection db, SqlTransaction tx, IFormCollection form, SpacebarSnowflake ids, CancellationToken ct)
    {
        string code = form["code"].ToString();
        string verifier = form["code_verifier"].ToString();
        var client = await AuthenticateClient(db, tx, form, http.Request, optionalPublic: verifier.Length > 0, requireSecret: false, ct);
        if (code.Length is 0 or > 4096) throw OAuthError("invalid_grant", "Invalid authorization code");
        string hash = Hash(code);
        await using var cmd = AccountSql.Command(db, "SELECT user_id,application_id,authorization_id,scopes,redirect_uri,code_challenge,guild_id FROM dbo.oauth2_authorization_codes WITH (UPDLOCK,HOLDLOCK) WHERE code_hash=@hash AND consumed_at IS NULL AND expires_at>SYSUTCDATETIME()", tx, ("hash", hash));
        long userId = 0, appId = 0, authorizationId = 0; string scopesJson = "", redirect = ""; string? challenge = null; long? guildId = null;
        bool found;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            found = await reader.ReadAsync(ct);
            if (found)
            {
                userId = reader.GetInt64(0); appId = reader.GetInt64(1); authorizationId = reader.GetInt64(2); scopesJson = reader.GetString(3); redirect = reader.GetString(4);
                challenge = reader.IsDBNull(5) ? null : reader.GetString(5); guildId = reader.IsDBNull(6) ? null : reader.GetInt64(6);
            }
        }
        if (!found)
        {
            // RFC 6749 §4.1.2: a replayed authorization code must revoke every token it already
            // produced. oauth2_tokens.code_hash records that lineage; a code that is unknown,
            // expired, or already consumed may still have a live grant hanging off it. The
            // reader above must be closed first: this connection is not MARS-enabled. This must
            // `return` the error (not `throw`): ExchangeToken only commits the transaction when
            // ExchangeCode returns normally, so throwing here would roll the delete back.
            await AccountSql.Command(db, "DELETE dbo.oauth2_tokens WHERE code_hash=@hash", tx, ("hash", hash)).ExecuteNonQueryAsync(ct);
            return OAuthError("invalid_grant", "Invalid or expired authorization code").Result;
        }
        if (client.Id != appId || form["redirect_uri"].ToString() != redirect) throw OAuthError("invalid_grant", "Client or redirect_uri does not match authorization code");
        if (challenge is not null)
        {
            string actual = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            if (verifier.Length is < 43 or > 128 || verifier.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '~' or '-')) ||
                !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(challenge), Encoding.ASCII.GetBytes(actual)))
                throw OAuthError("invalid_grant", "Invalid code_verifier");
        }
        else if (verifier.Length != 0) throw OAuthError("invalid_grant", "Unexpected code_verifier");
        await AccountSql.Command(db, "UPDATE dbo.oauth2_authorization_codes SET consumed_at=SYSUTCDATETIME() WHERE code_hash=@hash AND consumed_at IS NULL", tx, ("hash", hash)).ExecuteNonQueryAsync(ct);
        if (await AccountSql.Command(db, "SELECT 1 FROM dbo.application_authorizations WHERE id=@id AND user_id=@u AND application_id=@a", tx, ("id",authorizationId),("u",userId),("a",appId)).ExecuteScalarAsync(ct) is null)
            throw OAuthError("invalid_grant", "Authorization was revoked");
        var scopes = JsonSerializer.Deserialize<string[]>(scopesJson) ?? [];
        return Results.Json(await InsertToken(db, tx, ids, userId, appId, authorizationId, scopes, refresh: true, hash, ct));
    }

    private static async Task<IResult> Refresh(HttpContext http, SqlConnection db, SqlTransaction tx, IFormCollection form, SpacebarSnowflake ids, CancellationToken ct)
    {
        var client = await AuthenticateClient(db, tx, form, http.Request, optionalPublic: true, requireSecret: false, ct);
        string raw = form["refresh_token"].ToString();
        if (raw.Length is 0 or > 512) throw OAuthError("invalid_grant", "Invalid refresh_token");
        string hash = Hash(raw);
        await using var read = AccountSql.Command(db, "SELECT oauth2_token_id,consumed_at,revoked_at FROM dbo.oauth2_refresh_tokens WITH (UPDLOCK,HOLDLOCK) WHERE token_hash=@hash", tx, ("hash", hash));
        long tokenId; bool consumed, revoked;
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw OAuthError("invalid_grant", "Invalid refresh_token");
            tokenId=reader.GetInt64(0); consumed=!reader.IsDBNull(1); revoked=!reader.IsDBNull(2);
        }
        if (revoked) throw OAuthError("invalid_grant", "Invalid refresh_token");
        if (consumed)
        {
            await AccountSql.Command(db, "DELETE dbo.oauth2_tokens WHERE id=@id AND application_id=@app", tx, ("id",tokenId),("app",client.Id)).ExecuteNonQueryAsync(ct);
            return OAuthError("invalid_grant", "Refresh-token reuse detected; grant revoked").Result;
        }
        await using var tokenRead = AccountSql.Command(db, "SELECT user_id,application_id,authorization_id,scopes FROM dbo.oauth2_tokens WITH (UPDLOCK,HOLDLOCK) WHERE id=@id", tx, ("id",tokenId));
        long userId, appId; long? authorization; string scopesJson;
        await using (var reader=await tokenRead.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw OAuthError("invalid_grant", "Invalid refresh_token");
            userId=reader.GetInt64(0); appId=reader.GetInt64(1); authorization=reader.IsDBNull(2)?null:reader.GetInt64(2); scopesJson=reader.GetString(3);
        }
        // A refresh token outlives its own access token's expiry by design (that is the whole point
        // of refreshing); do not gate on oauth2_tokens.expires_at here. Instead re-validate the
        // things that can make a previously-issued grant no longer honorable: the client binding,
        // the user's standing, and (when this token came from a user consent) that the consent is
        // still in force and the token's scopes still fit within it.
        if (appId != client.Id) throw OAuthError("invalid_grant", "Invalid refresh_token");
        if (await AccountSql.Command(db, "SELECT 1 FROM dbo.users WHERE id=@u AND disabled=0 AND deleted=0 AND NOT EXISTS (SELECT 1 FROM dbo.instance_bans WHERE is_allowlisted=0 AND user_id=@u)", tx, ("u",userId)).ExecuteScalarAsync(ct) is null)
            throw OAuthError("invalid_grant", "The resource owner is no longer eligible for this grant");
        var scopes = JsonSerializer.Deserialize<string[]>(scopesJson) ?? [];
        if (authorization is long authorizationId)
        {
            object? grantedJson = await AccountSql.Command(db, "SELECT scopes FROM dbo.application_authorizations WHERE id=@id AND user_id=@u AND application_id=@a", tx, ("id",authorizationId),("u",userId),("a",appId)).ExecuteScalarAsync(ct);
            if (grantedJson is not string grantedText) throw OAuthError("invalid_grant", "Authorization was revoked");
            // "bot" never appears in application_authorizations.scopes (SaveAuthorization filters it
            // out even though a bot-install token can legitimately carry it); every other scope must
            // still be part of the live grant.
            var granted = JsonSerializer.Deserialize<string[]>(grantedText) ?? [];
            scopes = scopes.Where(s => s == "bot" || granted.Contains(s, StringComparer.Ordinal)).ToArray();
            if (scopes.Length == 0) throw OAuthError("invalid_grant", "Authorization was revoked");
        }
        await AccountSql.Command(db, "UPDATE dbo.oauth2_refresh_tokens SET consumed_at=SYSUTCDATETIME() WHERE token_hash=@hash AND consumed_at IS NULL", tx, ("hash",hash)).ExecuteNonQueryAsync(ct);
        await AccountSql.Command(db, "UPDATE dbo.oauth2_tokens SET scopes=@scopes WHERE id=@id", tx, ("scopes",JsonSerializer.Serialize(scopes)),("id",tokenId)).ExecuteNonQueryAsync(ct);
        string access = RandomToken(); string refresh = RandomToken();
        await AccountSql.Command(db, "UPDATE dbo.oauth2_tokens SET access_token_hash=@access,refresh_token_hash=@refresh,expires_at=DATEADD(second,604800,SYSUTCDATETIME()),created_at=SYSUTCDATETIME() WHERE id=@id", tx,
            ("access",Hash(access)),("refresh",Hash(refresh)),("id",tokenId)).ExecuteNonQueryAsync(ct);
        await AccountSql.Command(db, "INSERT dbo.oauth2_refresh_tokens(token_hash,oauth2_token_id) VALUES(@hash,@id)", tx, ("hash",Hash(refresh)),("id",tokenId)).ExecuteNonQueryAsync(ct);
        return Results.Json(TokenResponse(access, refresh, scopes));
    }

    private static async Task<IResult> ClientCredentials(HttpContext http, SqlConnection db, SqlTransaction tx, IFormCollection form, SpacebarSnowflake ids, CancellationToken ct)
    {
        var client = await AuthenticateClient(db, tx, form, http.Request, optionalPublic: false, requireSecret: true, ct);
        var scopes = form["scope"].ToString().Split([' ', '+'], StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();
        if (scopes.Length == 0 || scopes.Any(s => !ClientCredentialScopes.Contains(s))) throw OAuthError("invalid_scope", "Requested scope is invalid");
        return Results.Json(await InsertToken(db, tx, ids, client.OwnerId, client.Id, null, scopes, refresh: false, codeHash: null, ct));
    }

    private static async Task<object> InsertToken(SqlConnection db, SqlTransaction tx, SpacebarSnowflake ids, long userId, long appId, long? authorizationId, string[] scopes, bool refresh, string? codeHash, CancellationToken ct)
    {
        string access = RandomToken(); string? refreshRaw = refresh ? RandomToken() : null; long id = ids.Next();
        await AccountSql.Command(db, "INSERT dbo.oauth2_tokens(id,user_id,application_id,authorization_id,scopes,access_token_hash,refresh_token_hash,code_hash,expires_at) VALUES(@id,@u,@a,@auth,@scopes,@access,@refresh,@code,DATEADD(second,604800,SYSUTCDATETIME()))", tx,
            ("id",id),("u",userId),("a",appId),("auth",authorizationId),("scopes",JsonSerializer.Serialize(scopes)),("access",Hash(access)),("refresh",refreshRaw is null ? null : Hash(refreshRaw)),("code",codeHash)).ExecuteNonQueryAsync(ct);
        if (refreshRaw is not null) await AccountSql.Command(db,"INSERT dbo.oauth2_refresh_tokens(token_hash,oauth2_token_id) VALUES(@hash,@id)",tx,("hash",Hash(refreshRaw)),("id",id)).ExecuteNonQueryAsync(ct);
        return TokenResponse(access, refreshRaw, scopes);
    }

    private static object TokenResponse(string access, string? refresh, string[] scopes)
    {
        var response = new Dictionary<string, object?> { ["token_type"]="Bearer",["access_token"]=access,["expires_in"]=TokenLifetimeSeconds };
        if (refresh is not null) response["refresh_token"] = refresh;
        response["scope"] = string.Join(' ',scopes);
        return response;
    }

    private static async Task<IResult> RevokeToken(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        IFormCollection form;
        try { form=await http.Request.ReadFormAsync(ct); } catch { return OAuthError("invalid_request","Expected form body").Result; }
        string raw=form["token"].ToString(); if (raw.Length is 0 or > 512) return OAuthError("invalid_request","Missing or invalid token").Result;
        try
        {
            await using var db=await database.OpenAsync(ct); await using var tx=(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var client=await AuthenticateClient(db,tx,form,http.Request,optionalPublic:true,requireSecret:false,ct); string hash=Hash(raw);
            long tokenId=0,user=0,appId=0;
            await using(var read=AccountSql.Command(db,"SELECT TOP(1) t.id,t.user_id,t.application_id FROM dbo.oauth2_tokens t WITH (UPDLOCK,HOLDLOCK) LEFT JOIN dbo.oauth2_refresh_tokens r ON r.oauth2_token_id=t.id WHERE t.application_id=@app AND (t.access_token_hash=@hash OR t.refresh_token_hash=@hash OR r.token_hash=@hash)",tx,("app",client.Id),("hash",hash)))
            await using(var reader=await read.ExecuteReaderAsync(ct))
                if(await reader.ReadAsync(ct)){tokenId=reader.GetInt64(0);user=reader.GetInt64(1);appId=reader.GetInt64(2);}
            long? revokedAuthorization=null;
            if(tokenId!=0)
            {
                await AccountSql.Command(db,"DELETE dbo.oauth2_tokens WHERE user_id=@u AND application_id=@a",tx,("u",user),("a",appId)).ExecuteNonQueryAsync(ct);
                revokedAuthorization=await RevokeAuthorizationIfNotBotInstall(db,tx,user,appId,ct);
            }
            await tx.CommitAsync(ct);
            if(revokedAuthorization is long authId)
                http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(user,"OAUTH2_TOKEN_DELETE",new { id=ApplicationEndpoints.Snow(authId), application_id=ApplicationEndpoints.Snow(appId) });
            return Results.Json(new { });
        }
        catch(OAuthProtocolError e) { return e.Result; }
    }

    // Returns the deleted authorization's id, or null if the grant was a bot-install (integration
    // type 1, kept around) or there was no application_authorizations row to begin with.
    private static async Task<long?> RevokeAuthorizationIfNotBotInstall(SqlConnection db,SqlTransaction tx,long user,long app,CancellationToken ct)
    {
        await using var read=AccountSql.Command(db,"SELECT id,integration_type FROM dbo.application_authorizations WITH (UPDLOCK,HOLDLOCK) WHERE user_id=@u AND application_id=@a",tx,("u",user),("a",app));
        long id; int type; await using(var reader=await read.ExecuteReaderAsync(ct)){if(!await reader.ReadAsync(ct))return null;id=reader.GetInt64(0);type=reader.GetInt32(1);}
        if(type==1) return null;
        await AccountSql.Command(db,"DELETE dbo.oauth2_authorization_codes WHERE authorization_id=@id; DELETE dbo.application_authorizations WHERE id=@id",tx,("id",id)).ExecuteNonQueryAsync(ct);
        return id;
    }

    private static async Task<IResult> CurrentAuthorization(HttpContext http,SpacebarDatabase database,CancellationToken ct)
    {
        string? raw=Bearer(http.Request); if(raw is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db=await database.OpenAsync(ct);
        await using var cmd=AccountSql.Command(db,"SELECT t.user_id,t.application_id,t.scopes,t.expires_at,a.name,a.icon,a.description,a.summary,a.type,a.hook,a.bot_public,a.bot_require_code_grant,a.verify_key,a.flags FROM dbo.oauth2_tokens t JOIN dbo.applications a ON a.id=t.application_id WHERE t.access_token_hash=@hash AND t.expires_at>SYSUTCDATETIME()",null,("hash",Hash(raw)));
        await using var reader=await cmd.ExecuteReaderAsync(ct); if(!await reader.ReadAsync(ct)) return SpacebarHttp.Unauthenticated(http.Request);
        long user=reader.GetInt64(0),app=reader.GetInt64(1); var scopes=JsonSerializer.Deserialize<string[]>(reader.GetString(2))??[]; var expires=reader.GetDateTime(3);
        var application=new Dictionary<string,object?> { ["id"]=ApplicationEndpoints.Snow(app),["name"]=reader.GetString(4),["icon"]=reader.IsDBNull(5)?null:reader.GetValue(5),["description"]=reader.IsDBNull(6)?"":reader.GetValue(6),["summary"]=reader.IsDBNull(7)?"":reader.GetValue(7),["type"]=reader.IsDBNull(8)?null:reader.GetValue(8),["hook"]=reader.GetBoolean(9),["bot_public"]=reader.GetBoolean(10),["bot_require_code_grant"]=reader.GetBoolean(11),["verify_key"]=reader.GetString(12),["flags"]=reader.GetInt32(13) };
        await reader.DisposeAsync();
        object? userObject=null;
        if(scopes.Contains("identify",StringComparer.Ordinal))
        {
            var u=await AccountSql.Command(db,"SELECT id,username,discriminator,avatar,email,verified,public_flags,flags,premium_type,mfa_enabled FROM dbo.users WHERE id=@id AND disabled=0 AND deleted=0",null,("id",user)).ExecuteReaderAsync(ct);
            // users.flags/public_flags are bigint (not int); GetInt32 on a bigint column throws
            // InvalidCastException at runtime. Read them as the 64-bit values they are and let them
            // flow through as plain numbers, matching EfAccountReads/EfGuildReads: only id/*_id/
            // permissions columns are surfaced as decimal strings, not flags bitfields.
            await using(u) if(await u.ReadAsync(ct)) userObject=new { id=ApplicationEndpoints.Snow(user), username=u.GetString(1), discriminator=u.GetString(2), avatar=u.IsDBNull(3)?null:u.GetValue(3), email=scopes.Contains("email",StringComparer.Ordinal)?(u.IsDBNull(4)?null:u.GetValue(4)):null, verified=scopes.Contains("email",StringComparer.Ordinal)&&!u.IsDBNull(5)&&u.GetBoolean(5), public_flags=u.IsDBNull(6)?0L:u.GetInt64(6), flags=u.IsDBNull(7)?0L:u.GetInt64(7), premium_type=u.IsDBNull(8)?0:u.GetInt32(8), mfa_enabled=!u.IsDBNull(9)&&u.GetBoolean(9) };
        }
        http.Response.Headers.CacheControl="no-store";
        return Results.Json(new { application,scopes,expires=expires.ToUniversalTime().ToString("O"),user=userObject });
    }

    private static string? Bearer(HttpRequest request)
    {
        string value=request.Headers.Authorization.ToString(); return value.StartsWith("Bearer ",StringComparison.OrdinalIgnoreCase)&&value.Length>7?value[7..]:null;
    }

    private static async Task<IResult> ListAuthorizations(HttpContext http,SpacebarDatabase database,SpacebarSessions sessions,CancellationToken ct)
    {
        var identity=await sessions.AuthenticateAsync(http.Request.Headers.Authorization.ToString(),http.Connection.RemoteIpAddress?.ToString(),SpacebarSessions.RequestFingerprint(http),ct);
        if(identity is null)return SpacebarHttp.Unauthenticated(http.Request);
        // Upstream oauth2/tokens.ts: optional application_ids query filter (repeated params and/or
        // comma-separated), up to 50 valid snowflakes.
        var applicationIds = http.Request.Query["application_ids"]
            .SelectMany(v => (v ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
            .Where(s => s.Length is >= 1 and <= 20 && s.All(char.IsAsciiDigit))
            .Select(s => long.Parse(s, CultureInfo.InvariantCulture))
            .Distinct()
            .Take(50)
            .ToArray();
        await using var db=await database.OpenAsync(ct);
        var rows=await AccountSql.Command(db,"""
            SELECT x.id,x.application_id,x.scopes,a.name,a.icon,a.description,a.summary,a.hook,a.bot_public,a.bot_require_code_grant,a.verify_key,a.flags,a.owner_id,a.bot_user_id
            FROM dbo.application_authorizations x JOIN dbo.applications a ON a.id=x.application_id
            WHERE x.user_id=@u AND (@n=0 OR x.application_id IN (SELECT id FROM OPENJSON(@ids) WITH (id bigint '$')))
            ORDER BY x.created_at DESC
            """,null,("u",identity.UserId),("n",applicationIds.Length),("ids",JsonSerializer.Serialize(applicationIds))).ExecuteReaderAsync(ct);
        var result=new List<object>(); await using(rows) while(await rows.ReadAsync(ct))
        {
            var app=new { id=ApplicationEndpoints.Snow(rows.GetInt64(1)),name=rows.GetString(3),icon=rows.IsDBNull(4)?null:rows.GetValue(4),description=rows.IsDBNull(5)?"":rows.GetValue(5),summary=rows.IsDBNull(6)?"":rows.GetValue(6),hook=rows.GetBoolean(7),bot_public=rows.GetBoolean(8),bot_require_code_grant=rows.GetBoolean(9),verify_key=rows.GetString(10),flags=rows.GetInt32(11),owner_id=ApplicationEndpoints.Snow(rows.GetInt64(12)),bot_user_id=rows.IsDBNull(13)?null:ApplicationEndpoints.Snow(rows.GetInt64(13)) };
            result.Add(new { id=ApplicationEndpoints.Snow(rows.GetInt64(0)),scopes=JsonSerializer.Deserialize<string[]>(rows.GetString(2))??[],application=app });
        }
        return Results.Json(result);
    }

    private static async Task<IResult> GetAuthorization(HttpContext http,long authorizationId,SpacebarDatabase database,SpacebarSessions sessions,CancellationToken ct)
    {
        var identity=await sessions.AuthenticateAsync(http.Request.Headers.Authorization.ToString(),http.Connection.RemoteIpAddress?.ToString(),SpacebarSessions.RequestFingerprint(http),ct);
        if(identity is null)return SpacebarHttp.Unauthenticated(http.Request);
        await using var db=await database.OpenAsync(ct);
        var rows=await AccountSql.Command(db,"SELECT x.id,x.application_id,x.scopes,a.name,a.icon,a.description,a.summary,a.hook,a.bot_public,a.bot_require_code_grant,a.verify_key,a.flags,a.owner_id,a.bot_user_id FROM dbo.application_authorizations x JOIN dbo.applications a ON a.id=x.application_id WHERE x.id=@id AND x.user_id=@u",null,("id",authorizationId),("u",identity.UserId)).ExecuteReaderAsync(ct);
        await using(rows) { if(!await rows.ReadAsync(ct)) return Results.Json(new {code=10012,message="Unknown token"},statusCode:404);
            return Results.Json(new {id=ApplicationEndpoints.Snow(rows.GetInt64(0)),scopes=JsonSerializer.Deserialize<string[]>(rows.GetString(2))??[],application=new {id=ApplicationEndpoints.Snow(rows.GetInt64(1)),name=rows.GetString(3),icon=rows.IsDBNull(4)?null:rows.GetValue(4),description=rows.IsDBNull(5)?"":rows.GetValue(5),summary=rows.IsDBNull(6)?"":rows.GetValue(6),hook=rows.GetBoolean(7),bot_public=rows.GetBoolean(8),bot_require_code_grant=rows.GetBoolean(9),verify_key=rows.GetString(10),flags=rows.GetInt32(11),owner_id=ApplicationEndpoints.Snow(rows.GetInt64(12)),bot_user_id=rows.IsDBNull(13)?null:ApplicationEndpoints.Snow(rows.GetInt64(13))}});
        }
    }

    private static async Task<IResult> DeleteAuthorization(HttpContext http,long authorizationId,SpacebarDatabase database,SpacebarSessions sessions,CancellationToken ct)
    {
        var identity=await sessions.AuthenticateAsync(http.Request.Headers.Authorization.ToString(),http.Connection.RemoteIpAddress?.ToString(),SpacebarSessions.RequestFingerprint(http),ct);
        if(identity is null)return SpacebarHttp.Unauthenticated(http.Request);
        await using var db=await database.OpenAsync(ct); await using var tx=(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        long appId; int integrationType;
        await using(var read=AccountSql.Command(db,"SELECT application_id,integration_type FROM dbo.application_authorizations WITH (UPDLOCK,HOLDLOCK) WHERE id=@id AND user_id=@u",tx,("id",authorizationId),("u",identity.UserId)))
        await using(var reader=await read.ExecuteReaderAsync(ct))
        {
            if(!await reader.ReadAsync(ct)) return Results.Json(new {code=10012,message="Unknown token"},statusCode:404);
            appId=reader.GetInt64(0); integrationType=reader.GetInt32(1);
        }
        // Drop any still-exchangeable authorization codes too: revoking consent must not leave a
        // code around that could mint a fresh token for the authorization we are about to delete.
        await AccountSql.Command(db,"DELETE dbo.oauth2_authorization_codes WHERE authorization_id=@id; DELETE dbo.oauth2_tokens WHERE user_id=@u AND application_id=@a; DELETE dbo.application_authorizations WHERE id=@id",tx,("u",identity.UserId),("a",appId),("id",authorizationId)).ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        var events=http.RequestServices.GetRequiredService<SpacebarEvents>();
        events.PublishToUser(identity.UserId,"OAUTH2_TOKEN_DELETE",new { id=ApplicationEndpoints.Snow(authorizationId), application_id=ApplicationEndpoints.Snow(appId) });
        if(integrationType==1) events.PublishToUser(identity.UserId,"USER_APPLICATION_REMOVE",new { application_id=ApplicationEndpoints.Snow(appId) });
        return Results.NoContent();
    }

}
