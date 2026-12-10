// SPDX-License-Identifier: AGPL-3.0-or-later
// Forwarding helpers for the admin surface. The account lifecycle, profile media and
// collectible resolution live in Controllers/API/Accounts; this partial declaration only
// exposes them to Controllers/Admin without changing any Accounts file.
using System.Data;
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

    internal static Task<Forwarded<string>> AdminDecorationData(SqlConnection db, SqlTransaction tx, long user, long sku, CancellationToken ct) =>
        Capture(() => DecorationData(db, tx, user, sku, ct));

    internal static Task<Forwarded<string>> AdminNameplate(SqlConnection db, SqlTransaction tx, long userId, string? sku, CancellationToken ct) =>
        Capture(() => Nameplate(db, tx, userId, sku, ct));

    internal static Task<Forwarded<string>> AdminProfileCollectibles(SqlConnection db, SqlTransaction tx, long userId, bool replace, JsonElement skuIds,
        bool effectChanged, string? effectId, CancellationToken ct) =>
        Capture(() => ProfileCollectibles(db, tx, userId, replace, skuIds, effectChanged, effectId, ct));
}
