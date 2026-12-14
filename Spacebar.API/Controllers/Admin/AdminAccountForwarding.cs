// SPDX-License-Identifier: AGPL-3.0-or-later
// Forwarding helpers for the admin surface. The account lifecycle, profile media and
// collectible resolution live in Controllers/API/Accounts; this partial declaration only
// exposes them to Controllers/Admin without changing any Accounts file.
using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    /// <summary>A forwarded value or the account pipeline's own error response.</summary>
    internal sealed record Forwarded<T>(T? Value, IResult? Error);

    private static async Task<Forwarded<T>> Capture<T>(Func<Task<T>> work)
    {
        try { return new Forwarded<T>(await work(), null); }
        // AccountError carries the 400 body the account routes would have returned.
        catch (AccountError error) { return new Forwarded<T>(default, error.Result); }
    }

    /// <summary>DeleteAccount for an admin-selected target, with the caller's session as the actor.</summary>
    /// <remarks>
    /// DeleteAccount reads the account pipeline's Identity item, which the admin pipeline does not
    /// set. Resolve the same identity from the bearer token (the admin gate already validated it)
    /// and place it where the account handlers expect it.
    /// </remarks>
    internal static async Task<IResult> AdminDeleteAccount(long target, JsonElement? body, HttpContext http,
        SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        var sessions = http.RequestServices.GetRequiredService<SpacebarSessions>();
        var identity = await sessions.AuthenticateAsync(http.Request.Headers.Authorization.ToString(),
            http.Connection.RemoteIpAddress?.ToString(), SpacebarSessions.RequestFingerprint(http), ct);
        if (identity is null) return Results.Json(new { code = 40001, message = "Invalid Token" }, statusCode: 400);
        // The admin gate admits effective rights (raw rights OR staff-role rights); the account
        // lifecycle checks Identity.Rights, which the session carries as raw rights. Hand it the
        // effective bitfield so a staff-role MANAGE_USERS holder is not refused, like upstream.
        var access = AdminAccess.Actor(http);
        http.Items[typeof(SpacebarSessions.Identity)] = identity with { Rights = access.IsOperator ? AdminAccess.AllRights : access.Effective };
        return await DeleteAccount(target, body, http, database, snowflakes, ct);
    }

    /// <summary>DecodeProfileImage: validates the data URI and returns the stripped bytes to store.</summary>
    internal static Task<Forwarded<(string Category, string Hash, byte[] Bytes)>> AdminDecodeProfileImage(HttpContext http, string field, JsonElement value) =>
        Capture(async () =>
        {
            var image = await DecodeProfileImage(http, field, value);
            return (image.Category, image.Hash, image.Bytes);
        });

    private const long MaxImageUploadBytes = 10L * 1024 * 1024;
    private static readonly HashSet<string> UploadImageMimeTypes = new(StringComparer.Ordinal) {
        "image/apng", "image/gif", "image/gifv", "image/png", "image/jpeg", "image/webp", "image/avif", "image/svg+xml", "image/svg" };

    /// <summary>cdn.ts dataUriPayloadBytes: the decoded payload size, or the raw payload for a non-base64 URI.</summary>
    private static long DataUriPayloadBytes(string value)
    {
        if (!value.StartsWith("data:", StringComparison.Ordinal)) return 0;
        int comma = value.IndexOf(',');
        if (comma < 0) return 0;
        long payload = value.Length - comma - 1;
        if (!value.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) return payload;
        int padding = value.EndsWith("==", StringComparison.Ordinal) ? 2 : value.EndsWith('=') ? 1 : 0;
        return Math.Max(0, payload * 3 / 4 - padding);
    }

    private static bool LooksSvg(ReadOnlySpan<byte> bytes)
    {
        var text = Encoding.UTF8.GetString(bytes[..Math.Min(bytes.Length, 512)]).TrimStart();
        return text.StartsWith("<svg", StringComparison.OrdinalIgnoreCase)
            || (text.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) && text.Contains("<svg", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// cdn.ts handleFile for the admin avatar/banner fields: the data URI is decoded, the payload
    /// is capped at MAX_IMAGE_UPLOAD_BYTES, the real content type must be one the CDN accepts, and
    /// the CDN hash is md5 of the raw bytes (a_ for animated) with no metadata stripping.
    /// </summary>
    internal static Task<Forwarded<(string Category, string Hash, byte[] Bytes)>> AdminHandleFile(HttpContext http, string field, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not string body || !body.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(new Forwarded<(string, string, byte[])>(default, AdminAccess.BadRequest("Expected a data URI image")));
        int comma = body.IndexOf(',');
        if (comma < 0) return Task.FromResult(new Forwarded<(string, string, byte[])>(default, AdminAccess.BadRequest("Expected a data URI image")));
        if (DataUriPayloadBytes(body) > MaxImageUploadBytes)
            return Task.FromResult(new Forwarded<(string, string, byte[])>(default,
                Results.Json(new { code = 50045, message = "File uploaded exceeds the maximum size" }, statusCode: 400)));
        byte[] bytes;
        try { bytes = Convert.FromBase64String(body[(comma + 1)..]); }
        catch (FormatException) { return Task.FromResult(new Forwarded<(string, string, byte[])>(default, AdminAccess.BadRequest("Invalid base64 image data"))); }
        var info = MediaContent.Detect(bytes);
        var mime = info.Mime == "application/octet-stream" && LooksSvg(bytes) ? "image/svg+xml" : info.Mime;
        if (!UploadImageMimeTypes.Contains(mime))
            return Task.FromResult(new Forwarded<(string, string, byte[])>(default,
                AdminAccess.BadRequest($"Internal CDN error: Invalid response from POST $CDN/{field}s: Invalid file type")));
        var hash = (info.Animated ? "a_" : "") + Convert.ToHexStringLower(MD5.HashData(bytes));
        return Task.FromResult(new Forwarded<(string, string, byte[])>((field == "avatar" ? "avatars" : "banners", hash, bytes), null));
    }

    internal static Task<Forwarded<string?>> AdminDecorationData(SqlConnection db, SqlTransaction tx, long user, long sku, CancellationToken ct) =>
        Capture(() => DecorationData(db, tx, null, user, sku, ct));

    internal static Task<Forwarded<string>> AdminNameplate(SqlConnection db, SqlTransaction tx, long userId, string? sku, CancellationToken ct) =>
        Capture(() => Nameplate(db, tx, null, userId, sku, ct));

    internal static async Task<bool> AdminCollectibleExists(SqlConnection db, SqlTransaction tx, IServiceProvider services, string sku, CancellationToken ct) =>
        await AccountEndpoints.AdminStoreItem(db, tx, services, sku, ct) is not null;

    internal static Task<Forwarded<string>> AdminProfileCollectibles(SqlConnection db, SqlTransaction tx, long userId, bool replace, JsonElement skuIds,
        bool effectChanged, string? effectId, CancellationToken ct) =>
        Capture(() => ProfileCollectibles(db, tx, null, userId, replace, skuIds, effectChanged, effectId, ct));
}
