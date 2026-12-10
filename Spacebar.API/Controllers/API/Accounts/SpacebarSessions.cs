// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar protocol: Copyright (C) Spacebar and Spacebar Contributors.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public sealed partial class SpacebarSessions : IDisposable
{
    internal sealed record Identity(long UserId, string DeviceId, DateTimeOffset IssuedAt, long Flags, long Rights);

    private readonly SpacebarDatabase database;
    private readonly IConfiguration configuration;
    private readonly string? privateKeyPath;
    private readonly string contentRoot;
    private SigningKey? signingKey;
    private readonly bool allowLegacyTokens;
    private readonly Lazy<ECDsa>? legacyPublicKey;
    private readonly Lazy<string?>? legacyFileSecret;
    private readonly Lock keyLock = new();
    private static readonly AsyncLocal<(string? Ip, string? Fingerprint, bool WebSocket)?> RequestOrigin = new();

    // Token.ts rejectAndLog statuses: 401 for a sign-in block, 418 for an instance ban. REST filters
    // only see a null identity, so the status travels as an exception that CaptureOrigin turns into
    // the same {code,message,request} body upstream's ErrorHandler writes.
    private sealed class AuthFailure(int status, string message) : Exception(message)
    {
        internal int Status { get; } = status;
    }

    // The shared lookup is also called without an HttpContext (gateway jobs, tests). HTTP callers
    // must still enforce the same IP/fingerprint bans, including routes outside the Accounts group.
    internal static async Task CaptureOrigin(HttpContext context, RequestDelegate next)
    {
        var previous = RequestOrigin.Value;
        RequestOrigin.Value = (context.Connection.RemoteIpAddress?.ToString(), RequestFingerprint(context), context.WebSockets.IsWebSocketRequest);
        try { await next(context); }
        catch (AuthFailure failure) when (!context.Response.HasStarted)
        {
            await Results.Json(new { code = failure.Status, message = failure.Message, request = SpacebarHttp.RequestLine(context.Request) },
                statusCode: failure.Status).ExecuteAsync(context);
        }
        finally { RequestOrigin.Value = previous; }
    }

    internal static string? RequestFingerprint(HttpContext context)
    {
        static string? Bounded(string? value) => value is { Length: > 0 and <= 256 } ? value : null;
        return Bounded(context.Request.Cookies["__sb_sessid"]) ?? Bounded(context.Request.Headers["X-Fingerprint"].ToString());
    }

    public SpacebarSessions(SpacebarDatabase database, IConfiguration configuration, IHostEnvironment environment)
    {
        this.database = database;
        this.configuration = configuration;
        privateKeyPath = configuration["Spacebar:Auth:PrivateKeyPath"];
        contentRoot = environment.ContentRootPath;
        allowLegacyTokens = configuration.GetValue<bool>("Spacebar:Auth:AllowLegacyTokens");
        if (allowLegacyTokens && configuration["Spacebar:Auth:LegacyPublicKeyPath"] is { Length: > 0 } publicKeyPath)
            legacyPublicKey = new(() => ReadP521Key(Path.GetFullPath(publicKeyPath, environment.ContentRootPath)));
        var configFile = configuration["Spacebar:ConfigFile"] ?? configuration["CONFIG_PATH"];
        if (allowLegacyTokens && !string.IsNullOrWhiteSpace(configFile))
            legacyFileSecret = new(() => ReadLegacyFileSecret(Path.GetFullPath(configFile, environment.ContentRootPath)));
    }

    internal byte[] DeriveBackupProtectionKey()
    {
        byte[] scalar;
        var keyPair = GetSigningKey(forSigning: true)!;
        lock (keyLock) scalar = keyPair.Key.ExportParameters(true).D!;
        try
        {
            var key = new byte[32];
            HKDF.DeriveKey(HashAlgorithmName.SHA256, scalar, key, salt: default, info: "Spacebar/Accounts/backup-code-display/v1"u8);
            return key;
        }
        finally { CryptographicOperations.ZeroMemory(scalar); }
    }

    public async Task<long?> FindUserAsync(string? authorization, CancellationToken cancellationToken)
    {
        // Optional-auth routes treat an unusable token as anonymous (upstream swallows checkToken
        // errors in Authentication), unlike the required-auth AuthenticateAsync callers.
        var origin = RequestOrigin.Value;
        return (await LookupAsync(authorization, origin?.Ip, origin?.Fingerprint, readOnly: false, strict: false, cancellationToken))?.Identity.UserId;
    }

    // Token.ts isSignInBlocked, for session JWTs and compact remote credentials (both reach this predicate).
    // disabled/deleted stay here; age, standing, suspension and join status come from AgeVerification.SignInOpen.
    private const string EligibleUser = $$"""
        u.id=@id AND u.disabled=0 AND u.deleted=0
        AND {{AgeVerification.SignInOpen}}
        AND (TRY_CONVERT(datetimeoffset,JSON_VALUE(u.data,'$.valid_tokens_since')) IS NULL
             OR DATEDIFF_BIG(second,'19700101',TRY_CONVERT(datetimeoffset,JSON_VALUE(u.data,'$.valid_tokens_since'))) <= @iat)
        AND NOT EXISTS (SELECT 1 FROM dbo.instance_bans WHERE is_allowlisted=0 AND (user_id=@id OR ip_address=@ip OR ip_address=@ipHash OR fingerprint=@fp OR fingerprint=@requestFp))
        """;

    // Legacy credentials have no upstream device. Claim each signed input exactly once under the
    // account lock. The claim stays in private user data when logout deletes the session row.
    private const string ClaimLegacySession = $$"""
        UPDATE u SET data=JSON_MODIFY(u.data,@claim,CAST(1 AS bit)) FROM dbo.users u WITH (UPDLOCK,HOLDLOCK)
        WHERE {{EligibleUser}} AND JSON_PATH_EXISTS(u.data,'$.legacy_disabled')=0 AND JSON_PATH_EXISTS(u.data,@claim)=0
          AND NOT EXISTS (SELECT 1 FROM dbo.sessions WHERE session_id=@device);
        IF @@ROWCOUNT=1
            INSERT dbo.sessions (session_id,user_id,activities,client_info,client_status,status,is_admin_session,last_seen,last_seen_ip,last_seen_ip_group)
            VALUES (@device,@id,N'[]',N'{}',N'{}',N'offline',0,SYSUTCDATETIME(),@ipHash,@ipGroup);
        """;

    // Required-auth callers surface Token.ts's rejectAndLog statuses; optional-auth callers
    // (FindUserAsync) and the rate limiter keep treating a bad token as anonymous, exactly like
    // upstream's Authentication middleware, which swallows checkToken errors.
    internal async Task<Identity?> AuthenticateAsync(string? authorization, string? ip, string? fingerprint, CancellationToken ct) =>
        (await LookupAsync(authorization, ip, fingerprint, readOnly: false, strict: true, ct))?.Identity;

    internal async Task<(long UserId, long Rights, bool Bot)?> InspectForRateLimitAsync(string? authorization, string? ip, string? fingerprint, CancellationToken ct)
    {
        var result = await LookupAsync(authorization, ip, fingerprint, readOnly: true, strict: false, ct);
        return result is { } user ? (user.Identity.UserId, user.Identity.Rights, user.Bot) : null;
    }

    // 401/418 only over REST; a gateway socket keeps its 4004 close and non-HTTP callers stay quiet.
    private static void Fail(int status, string message)
    {
        if (RequestOrigin.Value is { WebSocket: false }) throw new AuthFailure(status, message);
    }

    private async Task<(Identity Identity, bool Bot)?> LookupAsync(string? authorization, string? ip, string? fingerprint, bool readOnly, bool strict, CancellationToken ct)
    {
        bool supplied = !string.IsNullOrWhiteSpace(authorization);
        var compact = ParseVerifiedRemoteCredential(authorization);
        var token = compact ?? ParseCredential(authorization);
        if (token is null)
        {
            // 40001 stays only for no credential at all; a present-but-unusable token is upstream's 401.
            if (strict && supplied) Fail(401, "Invalid Token");
            return null;
        }
        if (compact is null && token.Version != 1)
        {
            var key = token.Version == 2 && legacyPublicKey is not null ? legacyPublicKey.Value : GetSigningKey(forSigning: false)?.Key;
            if (key is null) { if (strict) Fail(401, "Invalid Token"); return null; }
            bool valid;
            lock (keyLock) valid = key.VerifyData(token.Input, token.Signature, HashAlgorithmName.SHA512, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            if (!valid) { if (strict) Fail(401, "Invalid Token"); return null; }
        }
        await using var connection = await database.OpenAsync(ct);
        if (token.Version == 1 && !await VerifyLegacyHmacAsync(connection, token, ct)) { if (strict) Fail(401, "Invalid Token"); return null; }

        bool legacy = token.Version < 3;
        bool claim = legacy && !readOnly;
        await using var transaction = claim ? (SqlTransaction)await connection.BeginTransactionAsync(ct) : null;
        var sql = (claim ? ClaimLegacySession + "\n" : "") + $"""
            SELECT u.flags,u.rights,u.bot FROM dbo.sessions s JOIN dbo.users u ON u.id=s.user_id
            WHERE {EligibleUser} AND s.session_id=@device
            """;
        if (legacy) sql += " AND JSON_PATH_EXISTS(u.data,'$.legacy_disabled')=0 AND JSON_VALUE(u.data,@claim)=N'true'";
        var ipHash = IpIdentity.Hash(configuration, ip);
        var ipGroup = IpIdentity.HashGroup(configuration, ip);
        await using var command = AccountSql.Command(connection, sql, transaction, ("device", token.Device), ("id", token.Id), ("iat", token.Issued),
            ("ip", ip), ("ipHash", ipHash), ("ipGroup", ipGroup), ("fp", fingerprint), ("requestFp", RequestOrigin.Value?.Fingerprint), ("claim", "$." + token.Device));
        (Identity Identity, bool Bot) result;
        bool found;
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            found = await reader.ReadAsync(ct);
            result = found
                ? (new(token.Id, token.Device, DateTimeOffset.FromUnixTimeSeconds(token.Issued), reader.GetInt64(0), reader.GetInt64(1)), reader.GetBoolean(2))
                : default;
        }
        if (!found)
        {
            if (strict) await ThrowAuthFailureAsync(connection, token, ip, fingerprint, ipHash, transaction, ct);
            return null;
        }
        if (readOnly) return result;
        await using var touch = AccountSql.Command(connection, """
            UPDATE dbo.sessions SET last_seen=SYSUTCDATETIME(),
                last_seen_ip=COALESCE(@ipHash,last_seen_ip), last_seen_ip_group=COALESCE(@ipGroup,last_seen_ip_group)
            WHERE session_id=@device AND user_id=@id AND (last_seen IS NULL OR last_seen<DATEADD(second,-15,SYSUTCDATETIME()));
            """, transaction, ("device", token.Device), ("id", token.Id), ("ipHash", ipHash), ("ipGroup", ipGroup));
        await touch.ExecuteNonQueryAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return result;
    }

    // Token.ts validateUser order: user not found, revoked session (`did` only), valid_tokens_since,
    // disabled/isSignInBlocked, deleted, then the instance ban (the only 418).
    private static async Task ThrowAuthFailureAsync(SqlConnection connection, Credential token, string? ip, string? fingerprint, string? ipHash, SqlTransaction? transaction, CancellationToken ct)
    {
        // Same gate as Fail: the gateway keeps its 4004 close, non-HTTP callers keep the old null.
        if (RequestOrigin.Value is not { WebSocket: false }) return;
        await using var command = AccountSql.Command(connection, $$"""
            SELECT
              CASE WHEN u.id IS NULL THEN 0 ELSE 1 END,
              CASE WHEN EXISTS (SELECT 1 FROM dbo.sessions s WHERE s.session_id=@device AND s.user_id=@id) THEN 1 ELSE 0 END,
              CASE WHEN u.id IS NOT NULL AND TRY_CONVERT(datetimeoffset,JSON_VALUE(u.data,'$.valid_tokens_since')) IS NOT NULL
                    AND DATEDIFF_BIG(second,'19700101',TRY_CONVERT(datetimeoffset,JSON_VALUE(u.data,'$.valid_tokens_since'))) > @iat THEN 1 ELSE 0 END,
              CASE WHEN u.id IS NOT NULL AND (u.disabled=1 OR NOT ({{AgeVerification.SignInOpen}})) THEN 1 ELSE 0 END,
              CASE WHEN u.id IS NOT NULL AND u.deleted=1 THEN 1 ELSE 0 END,
              CASE WHEN u.id IS NOT NULL AND EXISTS (SELECT 1 FROM dbo.instance_bans WHERE is_allowlisted=0
                    AND (user_id=u.id OR ip_address=@ip OR ip_address=@ipHash OR fingerprint=@fp OR fingerprint=@requestFp)) THEN 1 ELSE 0 END
            FROM (SELECT 1 AS seed) z LEFT JOIN dbo.users u ON u.id=@id;
            """, transaction, ("id", token.Id), ("device", token.Device), ("iat", token.Issued), ("ip", ip), ("ipHash", ipHash), ("fp", fingerprint), ("requestFp", RequestOrigin.Value?.Fingerprint));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return;
        if (!reader.GetBoolean(0)) throw new AuthFailure(401, "User not found");
        if (token.Version >= 3 && !reader.GetBoolean(1)) throw new AuthFailure(401, "Invalid Token");
        if (reader.GetBoolean(2)) throw new AuthFailure(401, "Invalid Token");
        if (reader.GetBoolean(3)) throw new AuthFailure(401, "User disabled");
        if (reader.GetBoolean(4)) throw new AuthFailure(401, "User not found");
        if (reader.GetBoolean(5)) throw new AuthFailure(418, "Invalid Token");
    }

    private async Task<(string Device, DateTimeOffset Created)> CreateDeviceAsync(SqlConnection connection, SqlTransaction transaction, long userId, string? ip, CancellationToken ct)
    {
        string device = RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZ", 10);
        await using var command = AccountSql.Command(connection, """
            INSERT INTO dbo.sessions (session_id,user_id,activities,client_info,client_status,status,is_admin_session,created_at,last_seen,last_seen_ip,last_seen_ip_group)
            OUTPUT inserted.created_at VALUES (@device,@id,N'[]',N'{}',N'{}',N'offline',0,SYSUTCDATETIME(),SYSUTCDATETIME(),@ip,@group);
            """, transaction, ("id", userId), ("device", device), ("ip", IpIdentity.Hash(configuration, ip)), ("group", IpIdentity.HashGroup(configuration, ip)));
        return (device, AccountSql.Utc(await command.ExecuteScalarAsync(ct)));
    }

    internal async Task<string> IssueAsync(SqlConnection connection, SqlTransaction transaction, long userId, string? ip, CancellationToken ct)
    {
        var key = GetSigningKey(forSigning: true)!;
        var (device, now) = await CreateDeviceAsync(connection, transaction, userId, ip, ct);
        var header = WebEncoders.Base64UrlEncode("{\"alg\":\"ES512\",\"typ\":\"JWT\"}"u8.ToArray());
        var payload = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new {
            id = userId.ToString(CultureInfo.InvariantCulture), iat = now.ToUnixTimeSeconds(), kid = key.Fingerprint, ver = 3, did = device
        }));
        var input = header + "." + payload;
        byte[] signature;
        lock (keyLock) signature = key.Key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA512, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return input + "." + WebEncoders.Base64UrlEncode(signature);
    }

    private sealed record Credential(int Version, long Id, long Issued, string Device, byte[] Input, byte[] Signature);

    private Credential? ParseCredential(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 4096) return null;
        if (token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) token = token[7..];
        else if (token.StartsWith("Bot ", StringComparison.OrdinalIgnoreCase)) token = token[4..];
        var parts = token.Split('.');
        if (parts.Length != 3 || parts.Any(p => p.Length == 0 || p.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))) return null;
        try
        {
            var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
            using var headers = JsonDocument.Parse(WebEncoders.Base64UrlDecode(parts[0]), options);
            var header = headers.RootElement;
            if (header.EnumerateObject().Any(p => p.Name is not ("alg" or "typ" or "kid")) || !header.TryGetProperty("alg", out var alg)) return null;
            if (header.TryGetProperty("typ", out var type) && type.GetString() != "JWT") return null;
            var algorithm = alg.GetString();
            if (algorithm is not ("HS256" or "ES512") || parts[2].Length != (algorithm == "HS256" ? 43 : 176)) return null;

            using var json = JsonDocument.Parse(WebEncoders.Base64UrlDecode(parts[1]), options);
            var payload = json.RootElement;
            // Only the full-session payload is understood. exp/nbf are enforced exactly like
            // jwt.verify; scopes is emitted by generateToken but is not authoritative for a session
            // (OAuth access tokens use checkOAuth2Token). Ticket purposes, audience and any other
            // extra claim are still rejected rather than silently dropped.
            if (payload.EnumerateObject().Any(p => p.Name is not ("id" or "iat" or "kid" or "ver" or "did" or "scopes" or "exp" or "nbf"))) return null;
            if (!payload.TryGetProperty("id", out var uid) || !long.TryParse(uid.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0) return null;
            long nowSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (!payload.TryGetProperty("iat", out var iat) || !iat.TryGetInt64(out long issued) || issued < 0 || issued > nowSeconds + 60) return null;
            if (payload.TryGetProperty("exp", out var exp) && (!exp.TryGetInt64(out long expires) || expires <= nowSeconds)) return null;
            if (payload.TryGetProperty("nbf", out var nbf) && (!nbf.TryGetInt64(out long notBefore) || notBefore > nowSeconds)) return null;
            if (payload.TryGetProperty("scopes", out var scopes) && scopes.ValueKind != JsonValueKind.Array) return null;
            int version = algorithm == "HS256" ? 1 : 2; // Neither of the original legacy formats emitted ver or did.
            if (payload.TryGetProperty("ver", out var ver) && !ver.TryGetInt32(out version)) return null;
            if (version is < 1 or > 3 || (version == 1) != (algorithm == "HS256")) return null;
            var input = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
            bool hasDevice = payload.TryGetProperty("did", out var did);
            string device;
            if (version == 3)
            {
                if (!hasDevice || did.GetString() is not { Length: 10 } session || session.Any(c => c is < 'A' or > 'Z')) return null;
                device = session;
            }
            else
            {
                if (!allowLegacyTokens || hasDevice) return null;
                // Hash the signed input, not the signature: two valid ECDSA signatures over the
                // same credential must use the same revocation record. This ID is not a bearer token.
                device = "legacy_" + Convert.ToHexStringLower(SHA256.HashData(input));
            }
            return new(version, id, issued, device, input, WebEncoders.Base64UrlDecode(parts[2]));
        }
        catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException or ArgumentException) { return null; }
    }

    private static string? ReadLegacyFileSecret(string path)
    {
        // Read the typed JSON rather than a flattened configuration value (which would turn a
        // number or boolean into a usable secret). In file mode a stale DB key must never apply.
        using var file = File.OpenRead(path);
        using var json = JsonDocument.Parse(file);
        return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("security", out var security) &&
            security.ValueKind == JsonValueKind.Object && security.TryGetProperty("jwtSecret", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
    }

    private async Task<bool> VerifyLegacyHmacAsync(SqlConnection connection, Credential token, CancellationToken ct)
    {
        string? secret;
        if (legacyFileSecret is not null) secret = legacyFileSecret.Value;
        else
        {
            await using var command = AccountSql.Command(connection, "SELECT [value] FROM dbo.config WHERE [key]=N'security_jwtSecret';");
            if (await command.ExecuteScalarAsync(ct) is not string stored) return false;
            using var json = JsonDocument.Parse(stored);
            secret = json.RootElement.ValueKind == JsonValueKind.String ? json.RootElement.GetString() : null;
        }
        if (string.IsNullOrWhiteSpace(secret) || secret.Contains("-----BEGIN ", StringComparison.Ordinal)) return false;
        // Upstream jsonwebtoken uses the UTF-8 bytes of the configured string, even when it
        // looks like base64. No trimming, decoding, generated default, or asymmetric-key fallback.
        var key = Encoding.UTF8.GetBytes(secret);
        try { return CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(key, token.Input), token.Signature); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private sealed record SigningKey(ECDsa Key, string Fingerprint);

    private SigningKey? GetSigningKey(bool forSigning)
    {
        lock (keyLock) return signingKey ??= LoadKey(privateKeyPath, contentRoot, forSigning);
    }

    private static SigningKey? LoadKey(string? configuredPath, string contentRoot, bool forSigning)
    {
        string path;
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            path = Path.GetFullPath(configuredPath, contentRoot);
            if (!forSigning && !File.Exists(path)) return null;
        }
        else
        {
            var instance = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(contentRoot)))[..16];
            var home = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(home)) throw new InvalidOperationException("Configure Spacebar:Auth:PrivateKeyPath for this service account.");
            var dir = Path.Combine(home, "Spacebar", "auth", instance);
            path = Path.Combine(dir, "jwt.key");
            if (!File.Exists(path))
            {
                // A read-only identity probe must never provision the instance's signing key.
                if (!forSigning) return null;
                if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
                else Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                var temporary = Path.Combine(dir, Path.GetRandomFileName());
                using var generated = ECDsa.Create(ECCurve.NamedCurves.nistP521);
                try
                {
                    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                    if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    using (var writer = new StreamWriter(new FileStream(temporary, options))) writer.Write(generated.ExportECPrivateKeyPem());
                    try { File.Move(temporary, path); }
                    catch (IOException) when (File.Exists(path)) { /* Another instance installed its complete key first. */ }
                }
                finally { File.Delete(temporary); }
            }
        }
        var key = ReadP521Key(path);
        var publicPem = key.ExportSubjectPublicKeyInfoPem().ReplaceLineEndings("\n").TrimEnd() + "\n";
        return new(key, Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(publicPem))));
    }

    private static ECDsa ReadP521Key(string path)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(File.ReadAllText(path));
            if (key.ExportParameters(false).Curve.Oid.Value != "1.3.132.0.35") throw new CryptographicException("The Spacebar ES512 key must use P-521.");
            return key;
        }
        catch { key.Dispose(); throw; }
    }

    // generateCompactToken's assertNotSuspended: age_restricted_until or standing 500 refuses the credential.
    internal async Task EnsureCompactIssuable(SqlConnection connection, SqlTransaction transaction, long userId, CancellationToken ct)
    {
        await using var command = AccountSql.Command(connection, """
            SELECT CASE WHEN
                (age_restricted_until IS NOT NULL AND age_restricted_until>SYSUTCDATETIME())
                OR account_standing=500 THEN 1 ELSE 0 END
            FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id;
            """, transaction, ("id", userId));
        if (await command.ExecuteScalarAsync(ct) is not int blocked || blocked != 0)
            throw new CompactSessionDeniedException();
    }

    internal sealed class CompactSessionDeniedException : Exception
    {
        public CompactSessionDeniedException() : base("Account suspended") { }
    }

    // Public half of the instance signing key, for the OAuth2 JWKS endpoint. Read-only: it
    // never provisions a key. The key is ECDSA P-521, so the JWK is an EC key (ES512).
    internal (string Kid, string X, string Y)? SigningPublicJwk()
    {
        var key = GetSigningKey(forSigning: false);
        if (key is null) return null;
        lock (keyLock)
        {
            var parameters = key.Key.ExportParameters(false);
            return (key.Fingerprint,
                WebEncoders.Base64UrlEncode(parameters.Q.X!),
                WebEncoders.Base64UrlEncode(parameters.Q.Y!));
        }
    }

    public void Dispose()
    {
        signingKey?.Key.Dispose();
        if (legacyPublicKey?.IsValueCreated == true) legacyPublicKey.Value.Dispose();
    }
}
