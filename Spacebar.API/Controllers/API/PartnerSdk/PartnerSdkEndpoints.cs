// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord Partner SDK (specs/openapi.json: /partner-sdk/**).
// Native storage lives in dbo.partner_provisional_accounts, dbo.partner_tokens and
// dbo.partner_moderation_metadata (Sql/0076_partner_sdk.sql).
//
// External identity-provider tokens are verified against the provider's JWKS/introspection
// endpoint (OIDC discovery, Apple, Epic, Unity, PSN) or the Steam Web API; a provider without a
// reachable endpoint or configured key is refused instead of trusted blindly.
using System.Data;
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class DiscordSpecRegistration
{
    static partial void MapPartnerSdk(WebApplication app) => PartnerSdkEndpoints.Map(app);
}

internal static class PartnerSdkEndpoints
{
    private const int TokenLifetimeSeconds = 604800;
    private const int MaxMetadataProperties = 5;
    private const int MaxMetadataLength = 2000;

    // ApplicationIdentityProviderAuthType (components/schemas).
    private static readonly HashSet<string> ExternalAuthTypes = new(StringComparer.Ordinal)
    {
        "OIDC", "EPIC_ONLINE_SERVICES_ACCESS_TOKEN", "EPIC_ONLINE_SERVICES_ID_TOKEN", "STEAM_SESSION_TICKET",
        "UNITY_SERVICES_ID_TOKEN", "DISCORD_BOT_ISSUED_ACCESS_TOKEN", "APPLE_ID_TOKEN", "PLAYSTATION_NETWORK_ID_TOKEN"
    };

    public static void Map(WebApplication app)
    {
        app.MapPost("/api/partner-sdk/token", (Func<HttpContext, JsonElement, SpacebarDatabase, SpacebarSessions, SpacebarSnowflake, CancellationToken, Task<IResult>>)Token);
        app.MapPost("/api/partner-sdk/token/bot", (Func<HttpContext, JsonElement, SpacebarDatabase, SpacebarSessions, SpacebarSnowflake, CancellationToken, Task<IResult>>)TokenBot);
        app.MapPost("/api/partner-sdk/provisional-accounts/unmerge", (Func<HttpContext, JsonElement, SpacebarDatabase, SpacebarSessions, CancellationToken, Task<IResult>>)Unmerge);
        app.MapPost("/api/partner-sdk/provisional-accounts/unmerge/bot", (Func<HttpContext, JsonElement, SpacebarDatabase, SpacebarSessions, CancellationToken, Task<IResult>>)UnmergeBot);
        app.MapPut("/api/partner-sdk/dms/{user_id_1:long}/{user_id_2:long}/messages/{message_id:long}/moderation-metadata",
            (Func<HttpContext, long, long, long, SpacebarDatabase, SpacebarSessions, CancellationToken, Task<IResult>>)ModerationMetadata);
    }

    // ---- shared responses -----------------------------------------------------------------

    private static IResult Error(HttpRequest request, int status, int code, string message) =>
        Results.Json(new { code, message, request = SpacebarHttp.RequestLine(request) }, statusCode: status);

    private static IResult Invalid(HttpRequest request, string field, string message) =>
        Results.Json(new
        {
            code = 50035, message = "Invalid Form Body",
            errors = new Dictionary<string, object> { [field] = new { _errors = new[] { new { code = "BASE_TYPE_INVALID", message } } } },
            request = SpacebarHttp.RequestLine(request)
        }, statusCode: 400);

    // ---- identity -------------------------------------------------------------------------

    private sealed record BotCaller(long UserId, long ApplicationId);

    // required: true returns 40001/403 for a missing or non-bot credential; false treats any
    // unusable token as anonymous, matching the optional Authentication middleware.
    private static async Task<(BotCaller? Caller, IResult? Error)> Bot(HttpContext http, SpacebarDatabase database,
        SpacebarSessions sessions, bool required, CancellationToken ct)
    {
        long? userId = await sessions.FindUserAsync(http.Request.Headers.Authorization.ToString(), ct);
        if (userId is null) return required ? (null, SpacebarHttp.Unauthenticated(http.Request)) : (null, null);
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, """
            SELECT u.bot,
                (SELECT TOP (1) a.id FROM dbo.applications a
                 WHERE a.bot_user_id=u.id OR a.owner_id=u.id
                 ORDER BY CASE WHEN a.bot_user_id=u.id THEN 0 ELSE 1 END, a.id)
            FROM dbo.users u WHERE u.id=@id AND u.deleted=0 AND u.disabled=0;
            """, null, ("id", userId.Value));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return required ? (null, SpacebarHttp.Unauthenticated(http.Request)) : (null, null);
        bool isBot = reader.GetBoolean(0);
        long? application = reader.IsDBNull(1) ? null : reader.GetInt64(1);
        if (!isBot || application is not long appId)
            return required ? (null, Error(http.Request, 403, 50013, "Missing Access")) : (null, null);
        return (new BotCaller(userId.Value, appId), null);
    }

    private sealed record ClientAuth(long Id, long OwnerId, int Flags, string? SecretHash, long? BotUserId);

    private static async Task<ClientAuth?> FindClient(SqlConnection db, long clientId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db,
            "SELECT id,owner_id,flags,client_secret_hash,bot_user_id FROM dbo.applications WHERE id=@id", null, ("id", clientId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2),
            reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetInt64(4));
    }

    private static bool SecretMatches(string? storedHash, string supplied)
    {
        if (storedHash is null) return false;
        byte[] expected = Encoding.ASCII.GetBytes(storedHash);
        byte[] actual = Encoding.ASCII.GetBytes(OAuth2Routes.Hash(supplied));
        return expected.Length == actual.Length && CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    private static async Task<(ClientAuth? Client, IResult? Error)> AuthenticateClient(HttpContext http, SqlConnection db,
        JsonElement body, long? botApplication, CancellationToken ct)
    {
        if (!body.TryGetProperty("client_id", out var idValue) || !TrySnowflake(idValue, out long clientId) || clientId <= 0)
            return (null, Invalid(http.Request, "client_id", "Value is not a snowflake"));
        ClientAuth? client = await FindClient(db, clientId, ct);
        if (client is null) return (null, Error(http.Request, 401, 40001, "Invalid client credentials"));

        string? secret = null;
        if (body.TryGetProperty("client_secret", out var secretValue))
        {
            if (secretValue.ValueKind == JsonValueKind.String) secret = secretValue.GetString();
            else if (secretValue.ValueKind != JsonValueKind.Null)
                return (null, Invalid(http.Request, "client_secret", "Must be a string"));
        }
        if (secret is { Length: > 1024 })
            return (null, Invalid(http.Request, "client_secret", "Must be 1024 or fewer in length"));
        if (secret is not null)
            return SecretMatches(client.SecretHash, secret)
                ? (client, null)
                : (null, Error(http.Request, 401, 40001, "Invalid client credentials"));
        if (botApplication == client.Id || (client.Flags & OAuth2Routes.PublicClientFlag) != 0) return (client, null);
        return (null, Error(http.Request, 401, 40001, "Invalid client credentials"));
    }

    // ---- field parsing --------------------------------------------------------------------

    private static bool TrySnowflake(JsonElement value, out long id)
    {
        id = 0;
        if (value.ValueKind == JsonValueKind.String)
            return long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out id) && id >= 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out id) && id >= 0;
    }

    private static (string Type, string Token, IResult? Error) ReadExternalAuth(HttpRequest request, JsonElement body)
    {
        if (!body.TryGetProperty("external_auth_token", out var tokenValue) || tokenValue.ValueKind != JsonValueKind.String)
            return ("", "", Invalid(request, "external_auth_token", "This field is required"));
        string token = tokenValue.GetString()!;
        if (token.Length is < 1 or > 10240)
            return ("", "", Invalid(request, "external_auth_token", "Must be between 1 and 10240 in length"));
        if (!body.TryGetProperty("external_auth_type", out var typeValue) || typeValue.ValueKind != JsonValueKind.String)
            return ("", "", Invalid(request, "external_auth_type", "This field is required"));
        string type = typeValue.GetString()!;
        if (!ExternalAuthTypes.Contains(type))
            return ("", "", Invalid(request, "external_auth_type", "Value is not a valid auth type"));
        return (type, token, null);
    }

    // The spec allows JSON, x-www-form-urlencoded and multipart/form-data for this body. All three
    // collapse to the same flat string map before the 5-property / 2000-character limits apply.
    private static async Task<(Dictionary<string, string>? Values, IResult? Error)> ReadMetadata(HttpRequest request, CancellationToken ct)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (request.HasJsonContentType())
        {
            try
            {
                using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    return (null, Invalid(request, "moderation_metadata", "Must be an object"));
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (property.Value.ValueKind != JsonValueKind.String)
                        return (null, Invalid(request, "moderation_metadata", "Values must be strings"));
                    values[property.Name] = property.Value.GetString()!;
                }
            }
            catch (JsonException) { return (null, Invalid(request, "moderation_metadata", "Invalid JSON")); }
        }
        else if (request.HasFormContentType)
        {
            var form = await request.ReadFormAsync(ct);
            foreach (var field in form) values[field.Key] = field.Value.ToString();
        }
        else
            return (null, Results.Json(new { code = 0, message = "Unsupported content type" }, statusCode: 415));

        if (values.Count > MaxMetadataProperties || values.Values.Any(value => value.Length > MaxMetadataLength))
            return (null, Invalid(request, "moderation_metadata", "Must be an object of at most 5 strings of 2000 characters"));
        return (values, null);
    }

    // ---- external identity ----------------------------------------------------------------

    private sealed record ExternalIdentity(string ExternalUserId, long? UserId);

    private static readonly HttpClient ExternalHttp = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly Dictionary<string, (JsonElement Jwks, DateTimeOffset Until)> JwksCache = new(StringComparer.Ordinal);
    private static readonly object JwksGate = new();

    private sealed record JwtParts(string SigningInput, string Signature, JsonElement Header, JsonElement Payload);

    private static byte[] Base64Url(string value)
    {
        string padded = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '='));
    }

    private static JwtParts? ParseJwt(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3) return null;
        try
        {
            using var header = JsonDocument.Parse(Base64Url(parts[0]));
            using var payload = JsonDocument.Parse(Base64Url(parts[1]));
            return new JwtParts(parts[0] + "." + parts[1], parts[2], header.RootElement.Clone(), payload.RootElement.Clone());
        }
        catch (Exception error) when (error is FormatException or JsonException) { return null; }
    }

    private static async Task<JsonElement?> JwksAsync(string url, CancellationToken ct)
    {
        lock (JwksGate)
            if (JwksCache.TryGetValue(url, out var cached) && cached.Until > DateTimeOffset.UtcNow) return cached.Jwks;
        try
        {
            using var response = await ExternalHttp.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode) return null;
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var jwks = document.RootElement.Clone();
            lock (JwksGate) JwksCache[url] = (jwks, DateTimeOffset.UtcNow.AddHours(1));
            return jwks;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException) { return null; }
    }

    private static bool VerifySignature(JwtParts jwt, JsonElement jwks)
    {
        string? kid = jwt.Header.TryGetProperty("kid", out var kidValue) ? kidValue.GetString() : null;
        string alg = jwt.Header.TryGetProperty("alg", out var algValue) ? algValue.GetString() ?? "" : "";
        byte[] data = Encoding.ASCII.GetBytes(jwt.SigningInput);
        byte[] signature = Base64Url(jwt.Signature);
        if (!jwks.TryGetProperty("keys", out var keys) || keys.ValueKind != JsonValueKind.Array) return false;
        foreach (var key in keys.EnumerateArray())
        {
            if (kid is not null && key.TryGetProperty("kid", out var keyKid) && keyKid.GetString() != kid) continue;
            string type = key.TryGetProperty("kty", out var kty) ? kty.GetString() ?? "" : "";
            if (type == "RSA" && alg.StartsWith("RS", StringComparison.Ordinal))
            {
                using var rsa = RSA.Create();
                rsa.ImportParameters(new RSAParameters
                {
                    Modulus = Base64Url(key.GetProperty("n").GetString()!),
                    Exponent = Base64Url(key.GetProperty("e").GetString()!),
                });
                if (rsa.VerifyData(data, signature, alg == "RS256" ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA384, RSASignaturePadding.Pkcs1)) return true;
            }
            else if (type == "EC" && alg.StartsWith("ES", StringComparison.Ordinal))
            {
                using var ec = ECDsa.Create(new ECParameters
                {
                    Curve = key.GetProperty("crv").GetString() == "P-384" ? ECCurve.NamedCurves.nistP384 : ECCurve.NamedCurves.nistP256,
                    Q = new ECPoint { X = Base64Url(key.GetProperty("x").GetString()!), Y = Base64Url(key.GetProperty("y").GetString()!) },
                });
                if (ec.VerifyData(data, signature, alg == "ES256" ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA384, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) return true;
            }
        }
        return false;
    }

    private static string? Claim(JsonElement payload, string name) =>
        payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool AudienceMatches(JsonElement payload, string audience)
    {
        if (!payload.TryGetProperty("aud", out var value)) return false;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() == audience,
            JsonValueKind.Array => value.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String && item.GetString() == audience),
            _ => false,
        };
    }

    private static async Task<string?> VerifyJwtAsync(string token, string jwksUrl, string? expectedIssuer, string? audience, CancellationToken ct)
    {
        var jwt = ParseJwt(token);
        if (jwt is null) return null;
        if (!jwt.Payload.TryGetProperty("exp", out var exp) || exp.ValueKind != JsonValueKind.Number || exp.GetInt64() <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return null;
        string? issuer = Claim(jwt.Payload, "iss");
        if (expectedIssuer is not null && issuer != expectedIssuer) return null;
        if (audience is { Length: > 0 } && !AudienceMatches(jwt.Payload, audience)) return null;
        var jwks = await JwksAsync(jwksUrl, ct);
        if (jwks is null || !VerifySignature(jwt, jwks.Value)) return null;
        return Claim(jwt.Payload, "sub") is { Length: > 0 } subject ? subject : null;
    }

    private static async Task<(ExternalIdentity? Identity, IResult? Error)> ValidateExternalAuth(HttpContext http,
        SqlConnection db, SpacebarSessions sessions, string authType, string token, CancellationToken ct)
    {
        if (authType != "DISCORD_BOT_ISSUED_ACCESS_TOKEN")
        {
            var config = http.RequestServices.GetRequiredService<IConfiguration>();
            string? subject = authType switch
            {
                "OIDC" => await VerifyOidc(token, config, ct),
                "APPLE_ID_TOKEN" => await VerifyJwtAsync(token, "https://appleid.apple.com/auth/keys", "https://appleid.apple.com",
                    config["Spacebar:PartnerSdk:AppleClientId"], ct),
                "EPIC_ONLINE_SERVICES_ID_TOKEN" => await VerifyJwtAsync(token,
                    "https://api.epicgames.dev/epic/oauth/v2/.well-known/jwks.json", "https://api.epicgames.dev/epic/oauth/v2",
                    config["Spacebar:PartnerSdk:EpicClientId"], ct),
                "UNITY_SERVICES_ID_TOKEN" => await VerifyJwtAsync(token,
                    "https://player-auth.services.api.unity.com/.well-known/jwks.json", "https://player-auth.services.api.unity.com",
                    config["Spacebar:PartnerSdk:UnityProjectId"], ct),
                "PLAYSTATION_NETWORK_ID_TOKEN" => await VerifyJwtAsync(token,
                    "https://ca.account.sony.com/api/authz/v3/oauth/jwks.json", "https://ca.account.sony.com/api/authz/v3",
                    config["Spacebar:PartnerSdk:PsnClientId"], ct),
                "STEAM_SESSION_TICKET" => await VerifySteamTicket(token, config, ct),
                "EPIC_ONLINE_SERVICES_ACCESS_TOKEN" => await VerifyEpicAccessToken(token, config, ct),
                _ => null,
            };
            if (subject is null)
                return (null, Error(http.Request, 401, 40001, $"External auth type {authType} cannot be verified by this instance"));
            return (new ExternalIdentity(authType.ToLowerInvariant() + ":" + subject, null), null);
        }

        long? userId = await sessions.FindUserAsync(token, ct);
        if (userId is null)
        {
            await using var cmd = AccountSql.Command(db,
                "SELECT user_id FROM dbo.oauth2_tokens WHERE access_token_hash=@hash AND expires_at>SYSUTCDATETIME()",
                null, ("hash", OAuth2Routes.Hash(token)));
            if (await cmd.ExecuteScalarAsync(ct) is long oauthUser) userId = oauthUser;
        }
        if (userId is not long resolved) return (null, Error(http.Request, 401, 40001, "Invalid external auth token"));
        return (new ExternalIdentity("discord:" + resolved.ToString(CultureInfo.InvariantCulture), resolved), null);
    }

    // OIDC: the token's issuer supplies the discovery document/JWKS. Issuer and audience can be
    // pinned with Spacebar:PartnerSdk:OidcIssuer / OidcAudience.
    private static async Task<string?> VerifyOidc(string token, IConfiguration config, CancellationToken ct)
    {
        var jwt = ParseJwt(token);
        string? issuer = jwt is null ? null : Claim(jwt.Payload, "iss");
        if (issuer is null || !issuer.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return null;
        string pinned = config["Spacebar:PartnerSdk:OidcIssuer"] ?? issuer;
        if (!string.Equals(pinned.TrimEnd('/'), issuer.TrimEnd('/'), StringComparison.Ordinal)) return null;
        JsonElement? discovery;
        try
        {
            using var response = await ExternalHttp.GetAsync(issuer.TrimEnd('/') + "/.well-known/openid-configuration", ct);
            if (!response.IsSuccessStatusCode) return null;
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            discovery = document.RootElement.Clone();
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException) { return null; }
        string? jwks = discovery?.TryGetProperty("jwks_uri", out var uri) == true ? uri.GetString() : null;
        if (jwks is null) return null;
        return await VerifyJwtAsync(token, jwks, issuer, config["Spacebar:PartnerSdk:OidcAudience"], ct);
    }

    // Steam session tickets are validated through the Web API with the instance's publisher key.
    private static async Task<string?> VerifySteamTicket(string ticket, IConfiguration config, CancellationToken ct)
    {
        string? key = config["Spacebar:PartnerSdk:SteamWebApiKey"];
        if (string.IsNullOrEmpty(key)) return null;
        string appId = config["Spacebar:PartnerSdk:SteamAppId"] ?? "0";
        string url = "https://api.steampowered.com/ISteamUserAuth/AuthenticateUserTicket/v1/?key=" +
            Uri.EscapeDataString(key) + "&appid=" + Uri.EscapeDataString(appId) + "&ticket=" + Uri.EscapeDataString(ticket);
        try
        {
            using var response = await ExternalHttp.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode) return null;
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!document.RootElement.TryGetProperty("response", out var envelope) || !envelope.TryGetProperty("params", out var parameters)) return null;
            return parameters.TryGetProperty("steamid", out var steamId) ? steamId.GetString() : null;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException) { return null; }
    }

    // Epic access tokens are opaque; introspection needs the EOS client credentials.
    private static async Task<string?> VerifyEpicAccessToken(string token, IConfiguration config, CancellationToken ct)
    {
        string? clientId = config["Spacebar:PartnerSdk:EpicClientId"];
        string? clientSecret = config["Spacebar:PartnerSdk:EpicClientSecret"];
        if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret)) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.epicgames.dev/epic/oauth/v2/userInfo");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var response = await ExternalHttp.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return null;
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return document.RootElement.TryGetProperty("sub", out var sub) ? sub.GetString() : null;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException) { return null; }
    }

    // ---- storage --------------------------------------------------------------------------

    private static async Task<long> UpsertProvisional(SqlConnection db, SqlTransaction tx, long applicationId,
        string authType, string externalUserId, long? userId, string? globalName, SpacebarSnowflake ids, CancellationToken ct)
    {
        string hash = OAuth2Routes.Hash(externalUserId);
        long? existing;
        await using (var read = AccountSql.Command(db, """
            SELECT id FROM dbo.partner_provisional_accounts WITH (UPDLOCK,HOLDLOCK)
            WHERE application_id=@a AND external_user_id_hash=@h;
            """, tx, ("a", applicationId), ("h", hash)))
            existing = await read.ExecuteScalarAsync(ct) is long id ? id : null;
        if (existing is long accountId)
        {
            await using var update = AccountSql.Command(db, """
                UPDATE dbo.partner_provisional_accounts
                SET external_auth_type=@t, external_user_id=@ext,
                    user_id=COALESCE(@user, user_id),
                    preferred_global_name=COALESCE(@name, preferred_global_name),
                    unmerged_at=NULL, updated_at=SYSUTCDATETIME()
                WHERE id=@id;
                """, tx, ("t", authType), ("ext", externalUserId), ("user", (object?)userId ?? DBNull.Value),
                ("name", (object?)globalName ?? DBNull.Value), ("id", accountId));
            await update.ExecuteNonQueryAsync(ct);
            return accountId;
        }
        long created = ids.Next();
        await using var insert = AccountSql.Command(db, """
            INSERT dbo.partner_provisional_accounts
                (id,application_id,external_auth_type,external_user_id,external_user_id_hash,user_id,preferred_global_name)
            VALUES (@id,@a,@t,@ext,@h,@user,@name);
            """, tx, ("id", created), ("a", applicationId), ("t", authType), ("ext", externalUserId), ("h", hash),
            ("user", (object?)userId ?? DBNull.Value), ("name", (object?)globalName ?? DBNull.Value));
        await insert.ExecuteNonQueryAsync(ct);
        return created;
    }

    private static async Task<object> IssuePartnerToken(SqlConnection db, SqlTransaction tx, long applicationId,
        long provisionalAccountId, long? userId, string scope, SpacebarSnowflake ids, CancellationToken ct)
    {
        string access = OAuth2Routes.RandomToken();
        string idToken = OAuth2Routes.RandomToken();
        await using var cmd = AccountSql.Command(db, """
            INSERT dbo.partner_tokens
                (id,application_id,provisional_account_id,user_id,token_type,scope,access_token_hash,id_token_hash,expires_at)
            VALUES (@id,@a,@p,@u,N'Bearer',@scope,@access,@idtoken,DATEADD(second,@ttl,SYSUTCDATETIME()));
            """, tx, ("id", ids.Next()), ("a", applicationId), ("p", provisionalAccountId),
            ("u", (object?)userId ?? DBNull.Value), ("scope", scope), ("access", OAuth2Routes.Hash(access)),
            ("idtoken", OAuth2Routes.Hash(idToken)), ("ttl", TokenLifetimeSeconds));
        await cmd.ExecuteNonQueryAsync(ct);
        return new Dictionary<string, object?>
        {
            ["token_type"] = "Bearer",
            ["access_token"] = access,
            ["expires_in"] = TokenLifetimeSeconds,
            ["scope"] = scope,
            ["id_token"] = idToken,
            ["refresh_token"] = null,
            ["scopes"] = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries),
            ["expires_at_s"] = (int)DateTimeOffset.UtcNow.AddSeconds(TokenLifetimeSeconds).ToUnixTimeSeconds()
        };
    }

    private static async Task UnmergeAccount(SqlConnection db, SqlTransaction tx, long applicationId,
        string externalUserId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            UPDATE dbo.partner_provisional_accounts
            SET user_id=NULL, unmerged_at=SYSUTCDATETIME(), updated_at=SYSUTCDATETIME()
            WHERE application_id=@a AND external_user_id_hash=@h;
            UPDATE t SET t.revoked_at=SYSUTCDATETIME()
            FROM dbo.partner_tokens t
            JOIN dbo.partner_provisional_accounts p ON p.id=t.provisional_account_id
            WHERE p.application_id=@a AND p.external_user_id_hash=@h AND t.revoked_at IS NULL;
            """, tx, ("a", applicationId), ("h", OAuth2Routes.Hash(externalUserId)));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ---- routes ---------------------------------------------------------------------------

    // POST /partner-sdk/token (client credentials + external identity).
    private static async Task<IResult> Token(HttpContext http, JsonElement body, SpacebarDatabase database,
        SpacebarSessions sessions, SpacebarSnowflake ids, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object) return Invalid(http.Request, "body", "Expected a JSON object");
        var (bot, _) = await Bot(http, database, sessions, required: false, ct);
        await using var db = await database.OpenAsync(ct);
        var (client, clientError) = await AuthenticateClient(http, db, body, bot?.ApplicationId, ct);
        if (clientError is not null) return clientError;
        var (authType, token, authParseError) = ReadExternalAuth(http.Request, body);
        if (authParseError is not null) return authParseError;
        var (identity, identityError) = await ValidateExternalAuth(http, db, sessions, authType, token, ct);
        if (identityError is not null) return identityError;

        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        long provisional = await UpsertProvisional(db, tx, client!.Id, authType, identity!.ExternalUserId, identity.UserId, null, ids, ct);
        object response = await IssuePartnerToken(db, tx, client.Id, provisional, identity.UserId, "identify", ids, ct);
        await tx.CommitAsync(ct);
        http.Response.Headers.CacheControl = "no-store";
        return Results.Json(response);
    }

    // POST /partner-sdk/token/bot (bot token asserts the external user directly).
    private static async Task<IResult> TokenBot(HttpContext http, JsonElement body, SpacebarDatabase database,
        SpacebarSessions sessions, SpacebarSnowflake ids, CancellationToken ct)
    {
        var (caller, botError) = await Bot(http, database, sessions, required: true, ct);
        if (botError is not null) return botError;
        if (body.ValueKind != JsonValueKind.Object) return Invalid(http.Request, "body", "Expected a JSON object");
        if (!body.TryGetProperty("external_user_id", out var externalValue) || externalValue.ValueKind != JsonValueKind.String)
            return Invalid(http.Request, "external_user_id", "This field is required");
        string externalUserId = externalValue.GetString()!;
        if (externalUserId.Length is < 1 or > 1024)
            return Invalid(http.Request, "external_user_id", "Must be between 1 and 1024 in length");

        long? provisionalUserId = null;
        if (body.TryGetProperty("provisional_user_id", out var provisionalValue) && provisionalValue.ValueKind != JsonValueKind.Null)
        {
            if (!TrySnowflake(provisionalValue, out long parsed) || parsed <= 0)
                return Invalid(http.Request, "provisional_user_id", "Value is not a snowflake");
            provisionalUserId = parsed;
        }
        string? globalName = null;
        if (body.TryGetProperty("preferred_global_name", out var nameValue) && nameValue.ValueKind != JsonValueKind.Null)
        {
            if (nameValue.ValueKind != JsonValueKind.String || nameValue.GetString() is not { Length: >= 1 and <= 32 } name)
                return Invalid(http.Request, "preferred_global_name", "Must be between 1 and 32 in length");
            globalName = name;
        }

        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        if (provisionalUserId is long userId)
        {
            await using var check = AccountSql.Command(db, "SELECT 1 FROM dbo.users WHERE id=@id AND deleted=0", tx, ("id", userId));
            if (await check.ExecuteScalarAsync(ct) is null)
                return Invalid(http.Request, "provisional_user_id", "Unknown user");
        }
        long provisional = await UpsertProvisional(db, tx, caller!.ApplicationId, "BOT", externalUserId, provisionalUserId, globalName, ids, ct);
        object response = await IssuePartnerToken(db, tx, caller.ApplicationId, provisional, provisionalUserId, "identify", ids, ct);
        await tx.CommitAsync(ct);
        http.Response.Headers.CacheControl = "no-store";
        return Results.Json(response);
    }

    // POST /partner-sdk/provisional-accounts/unmerge
    private static async Task<IResult> Unmerge(HttpContext http, JsonElement body, SpacebarDatabase database,
        SpacebarSessions sessions, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object) return Invalid(http.Request, "body", "Expected a JSON object");
        var (bot, _) = await Bot(http, database, sessions, required: false, ct);
        await using var db = await database.OpenAsync(ct);
        var (client, clientError) = await AuthenticateClient(http, db, body, bot?.ApplicationId, ct);
        if (clientError is not null) return clientError;
        var (authType, token, authParseError) = ReadExternalAuth(http.Request, body);
        if (authParseError is not null) return authParseError;
        var (identity, identityError) = await ValidateExternalAuth(http, db, sessions, authType, token, ct);
        if (identityError is not null) return identityError;

        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await UnmergeAccount(db, tx, client!.Id, identity!.ExternalUserId, ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    // POST /partner-sdk/provisional-accounts/unmerge/bot
    private static async Task<IResult> UnmergeBot(HttpContext http, JsonElement body, SpacebarDatabase database,
        SpacebarSessions sessions, CancellationToken ct)
    {
        var (caller, botError) = await Bot(http, database, sessions, required: true, ct);
        if (botError is not null) return botError;
        if (body.ValueKind != JsonValueKind.Object ||
            !body.TryGetProperty("external_user_id", out var externalValue) || externalValue.ValueKind != JsonValueKind.String)
            return Invalid(http.Request, "external_user_id", "This field is required");
        string externalUserId = externalValue.GetString()!;
        if (externalUserId.Length is < 1 or > 1024)
            return Invalid(http.Request, "external_user_id", "Must be between 1 and 1024 in length");

        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await UnmergeAccount(db, tx, caller!.ApplicationId, externalUserId, ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    // PUT /partner-sdk/dms/{user_id_1}/{user_id_2}/messages/{message_id}/moderation-metadata
    private static async Task<IResult> ModerationMetadata(HttpContext http, long user_id_1, long user_id_2, long message_id,
        SpacebarDatabase database, SpacebarSessions sessions, CancellationToken ct)
    {
        var (caller, botError) = await Bot(http, database, sessions, required: true, ct);
        if (botError is not null) return botError;
        if (user_id_1 <= 0 || user_id_2 <= 0 || message_id <= 0)
            return Invalid(http.Request, "message_id", "Value is not a snowflake");
        if (user_id_1 == user_id_2) return Error(http.Request, 404, 10003, "Unknown Channel");
        var (metadata, metadataError) = await ReadMetadata(http.Request, ct);
        if (metadataError is not null) return metadataError;

        await using var db = await database.OpenAsync(ct);
        long? channelId;
        await using (var channel = AccountSql.Command(db, """
            SELECT TOP (1) c.id FROM dbo.channels c
            WHERE c.type=1 AND c.guild_id IS NULL
              AND (SELECT COUNT_BIG(*) FROM dbo.recipients r WHERE r.channel_id=c.id)=2
              AND EXISTS(SELECT 1 FROM dbo.recipients r WHERE r.channel_id=c.id AND r.user_id=@u1)
              AND EXISTS(SELECT 1 FROM dbo.recipients r WHERE r.channel_id=c.id AND r.user_id=@u2)
            ORDER BY c.id;
            """, null, ("u1", user_id_1), ("u2", user_id_2)))
            channelId = await channel.ExecuteScalarAsync(ct) is long id ? id : null;
        if (channelId is not long dm) return Error(http.Request, 404, 10003, "Unknown Channel");

        long? messageChannel;
        await using (var message = AccountSql.Command(db, "SELECT channel_id FROM dbo.messages WHERE id=@id", null, ("id", message_id)))
            messageChannel = await message.ExecuteScalarAsync(ct) is long id ? id : null;
        if (messageChannel != dm) return Error(http.Request, 404, 10008, "Unknown Message");

        bool authorized;
        await using (var access = AccountSql.Command(db, """
            SELECT CASE
                WHEN EXISTS(SELECT 1 FROM dbo.recipients r WHERE r.channel_id=@c AND r.user_id=@bot) THEN 1
                WHEN EXISTS(SELECT 1 FROM dbo.partner_provisional_accounts p
                            WHERE p.application_id=@app AND p.unmerged_at IS NULL AND p.user_id IN (@u1,@u2)) THEN 1
                ELSE 0 END;
            """, null, ("c", dm), ("bot", caller!.UserId), ("app", caller.ApplicationId), ("u1", user_id_1), ("u2", user_id_2)))
            authorized = await access.ExecuteScalarAsync(ct) is int allowed && allowed == 1;
        if (!authorized) return Error(http.Request, 403, 50001, "Missing Access");

        await using var save = AccountSql.Command(db, """
            UPDATE dbo.partner_moderation_metadata
            SET metadata=@metadata, updated_by=@bot, updated_at=SYSUTCDATETIME(), channel_id=@c, user_id_1=@u1, user_id_2=@u2
            WHERE message_id=@m;
            IF @@ROWCOUNT=0
                INSERT dbo.partner_moderation_metadata (message_id,channel_id,user_id_1,user_id_2,metadata,updated_by,updated_at)
                VALUES (@m,@c,@u1,@u2,@metadata,@bot,SYSUTCDATETIME());
            """, null, ("metadata", JsonSerializer.Serialize(metadata!)), ("bot", caller.UserId), ("c", dm), ("u1", user_id_1), ("u2", user_id_2), ("m", message_id));
        await save.ExecuteNonQueryAsync(ct);
        return Results.NoContent();
    }
}
