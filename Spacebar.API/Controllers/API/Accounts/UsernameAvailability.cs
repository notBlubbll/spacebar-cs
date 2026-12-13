// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar protocol: Copyright (C) Spacebar and Spacebar Contributors.
// discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 src/api/routes/unique-username/* +
// src/api/routes/users/@me/{pomelo,pomelo-attempt}.ts + src/database/entities/User.ts's
// isValidPomeloUsername/isUsernameTaken/suggestUsername/assertUsernameAllowed. "Pomelo" is
// Discord's discriminator-less username migration: claiming one sets discriminator to "0" and the
// username becomes globally unique (case-insensitively, among non-bot accounts) instead of only
// unique per discriminator. These routes let a client check availability before/without a full
// profile PATCH, both logged in (pomelo/pomelo-attempt) and signed out (unique-username/*-unauthed,
// used on the registration screen).
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    public static void MapUsernameAvailability(this WebApplication app)
    {
        var api = app.MapGroup("/api");
        api.AddEndpointFilter(async (context, next) => {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(context); }
            catch (AccountError e) { return e.Result; }
        });
        api.MapGet("/unique-username/username-suggestions-unauthed", SuggestUsernameUnauthed);
        // rigel src/routes/api/auth.rs username availability + display-name suggestions.
        api.MapGet("/auth/username-availability", UsernameAvailability);
        api.MapPost("/auth/username-suggestions", UsernameSuggestions);
        api.MapPost("/unique-username/username-attempt-unauthed", AttemptUsernameUnauthed);

        var auth = api.MapGroup("");
        auth.AddEndpointFilter(async (context, next) => {
            var http = context.HttpContext;
            var sessions = http.RequestServices.GetRequiredService<SpacebarSessions>();
            var identity = await sessions.AuthenticateAsync(http.Request.Headers.Authorization.ToString(), Ip(http), Fingerprint(http), http.RequestAborted);
            if (identity is null) return SpacebarHttp.Unauthenticated(http.Request);
            http.Items[typeof(SpacebarSessions.Identity)] = identity;
            return await next(context);
        });
        auth.MapPost("/users/@me/pomelo", ClaimPomeloUsername);
        auth.MapPost("/users/@me/pomelo-attempt", AttemptPomeloUsername);
        auth.MapGet("/users/@me/pomelo-suggestions", SuggestPomeloUsername);
        // rigel src/routes/api/users/mod.rs:21 / src/services/user/profile.rs check_tag.
        auth.MapGet("/users/check-tag", CheckTag);
    }

    [GeneratedRegex("^[A-Za-z0-9_.]{2,32}$")]
    private static partial Regex PomeloUsernameShape();
    [GeneratedRegex(@"\.{2,}")]
    private static partial Regex CollapseDots();

    private static bool IsValidPomeloUsername(string username) =>
        PomeloUsernameShape().IsMatch(username) && !username.Contains("..", StringComparison.Ordinal);

    private static AccountError UsernameBlacklisted(string username) =>
        Field("username", "USERNAME_BLACKLISTED", $"Cannot use '{username.Trim()}'. This username is blacklisted from registering.");

    // Mirrors User.assertUsernameAllowed: a configured allow/deny list of glob patterns
    // ('*' wildcard, case-insensitive, matched against the trimmed username).
    private static void AssertUsernameAllowed(string username, Policy policy)
    {
        var trimmed = username.Trim().ToLowerInvariant();
        foreach (var raw in policy.Get("register_blacklistedUsernames", Array.Empty<string>()))
        {
            var pattern = raw.Trim().ToLowerInvariant();
            if (pattern.Length == 0) continue;
            if (!pattern.Contains('*')) { if (pattern == trimmed) throw UsernameBlacklisted(username); continue; }
            var regex = "^" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + "$";
            if (Regex.IsMatch(trimmed, regex)) throw UsernameBlacklisted(username);
        }
    }

    private static async Task<bool> IsUsernameTaken(SqlConnection db, string username, long? exceptUserId, CancellationToken ct)
    {
        // Plain autocommit count on the caller's connection. LOWER() folds case the same way the
        // SQL Server CI comparison does, and a null except counts every non-bot row.
        await using var ef = EfAccountReads.Bound(db);
        return await EfAccountReads.UsernameCount(ef, username, exceptUserId, ct) > 0;
    }

    private static string Base36(long value)
    {
        const string digits = "0123456789abcdefghijklmnopqrstuvwxyz";
        if (value <= 0) return "0";
        var text = new StringBuilder();
        while (value > 0) { text.Insert(0, digits[(int)(value % 36)]); value /= 36; }
        return text.ToString();
    }

    private static async Task<IResult> UsernameAvailability(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        string username = http.Request.Query["username"].ToString().Trim();
        if (!IsValidPomeloUsername(username)) return Results.Json(new { available = false });
        await using var db = await database.OpenAsync(ct);
        return Results.Json(new { available = !await IsUsernameTaken(db, username, null, ct) });
    }

    private static async Task<IResult> UsernameSuggestions(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        JsonElement body;
        try { using var doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct); body = doc.RootElement.Clone(); }
        catch (JsonException) { return Results.Json(new { suggestions = Array.Empty<string>() }); }
        string source = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("global_name", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";
        if (source.Length == 0) return Results.Json(new { suggestions = Array.Empty<string>() });
        await using var db = await database.OpenAsync(ct);
        return Results.Json(new { suggestions = new[] { await SuggestUsername(db, source, null, ct) } });
    }

    // Mirrors User.suggestUsername: fold to a pomelo-legal slug, then disambiguate with a random
    // 4-digit suffix (up to 20 tries), finally a base36 timestamp so this can never fail to return.
    private static async Task<string> SuggestUsername(SqlConnection db, string source, long? exceptUserId, CancellationToken ct)
    {
        var normalized = source.ToLowerInvariant().Normalize(NormalizationForm.FormKD);
        var filtered = new string(normalized.Where(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.').ToArray());
        filtered = CollapseDots().Replace(filtered, ".");
        if (filtered.Length > 26) filtered = filtered[..26];
        var baseName = filtered.Length == 0 ? "user" : filtered;
        var padded = baseName.Length < 2 ? baseName + "_" : baseName;
        if (!await IsUsernameTaken(db, padded, exceptUserId, ct)) return padded;
        for (int tries = 0; tries < 20; tries++)
        {
            var candidate = padded + RandomNumberGenerator.GetInt32(0, 10000).ToString("D4", CultureInfo.InvariantCulture);
            if (!await IsUsernameTaken(db, candidate, exceptUserId, ct)) return candidate;
        }
        return padded + Base36(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    private static async Task<IResult> SuggestUsernameUnauthed(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var source = http.Request.Query["global_name"].ToString();
        if (source.Length > 32) throw Field("global_name", "BASE_TYPE_BAD_LENGTH", "Expected at most 32 characters.");
        await using var db = await database.OpenAsync(ct);
        return Results.Json(new { username = await SuggestUsername(db, source, null, ct) });
    }

    private static async Task<IResult> AttemptUsernameUnauthed(JsonElement body, HttpContext http, SpacebarDatabase database, IConfiguration config, CancellationToken ct)
    {
        var username = Text(body, "username", 32) ?? "";
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db, config, ct);
        AssertUsernameAllowed(username, policy);
        bool taken = !IsValidPomeloUsername(username) || await IsUsernameTaken(db, username, null, ct);
        return Results.Json(new { taken });
    }

    private static async Task<IResult> ClaimPomeloUsername(JsonElement body, HttpContext http, SpacebarDatabase database, IConfiguration config, CancellationToken ct)
    {
        var username = Text(body, "username", 32, true)!;
        if (!IsValidPomeloUsername(username))
            throw Field("username", "USERNAME_INVALID_CHARACTERS", "Usernames can only contain letters, numbers, underscores and periods.");
        var me = Me(http);
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db, config, ct);
        AssertUsernameAllowed(username, policy);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await using (var check = AccountSql.Command(db,
            "SELECT COUNT_BIG(*) FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE LOWER(username)=LOWER(@name) AND bot=0 AND id<>@id;",
            tx, ("name", username), ("id", me.UserId)))
        {
            if ((long)(await check.ExecuteScalarAsync(ct))! > 0)
                throw Field("username", "USERNAME_ALREADY_TAKEN", "Username is unavailable. Try adding numbers, letters, underscores _ , or periods.");
        }
        // Unlike discord-oss's User entity, this port's projected user shape has no separate
        // global_name field to preserve the pre-pomelo username into - a deliberate, documented
        // simplification (see Server/Spacebar.Server/.opencode-findings/auth-remainder-implementation.md).
        // Single-statement rename on the caller's connection and transaction (the row is locked above).
        await using (var ef = EfAccountReads.Bound(db, tx))
            await EfAccountReads.SetUsername(ef, me.UserId, username, ct);
        var result = await ReadUser(db, me.UserId, true, tx, ct);
        await tx.CommitAsync(ct);
        http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(me.UserId, "USER_UPDATE", new Dictionary<string, object?>(result));
        return Results.Json(result);
    }

    // GET /users/check-tag?username=&discriminator=: whether that username#tag pair already
    // exists. Reuses the pomelo username shape, the register blacklist policy and the EF reader;
    // the caller's own row and deleted accounts do not count. An omitted discriminator checks
    // the caller's own tag (rigel's random tag style).
    private static async Task<IResult> CheckTag(HttpContext http, SpacebarDatabase database, IConfiguration config, CancellationToken ct)
    {
        var me = Me(http);
        string username = http.Request.Query["username"].ToString().Trim();
        if (!IsValidPomeloUsername(username))
            throw Field("username", "USERNAME_INVALID_CHARACTERS", "Usernames can only contain letters, numbers, underscores and periods.");
        await using var db = await database.OpenAsync(ct);
        AssertUsernameAllowed(username, await Policy.Read(db, config, ct));
        string raw = http.Request.Query["discriminator"].ToString().Trim();
        // This schema stores pomelo humans as "0" but older/bot rows use four digits, so a
        // supplied tag matches every equivalent spelling (raw, zero-padded, zero-trimmed).
        var tags = new HashSet<string>(StringComparer.Ordinal);
        if (raw.Length > 0)
        {
            if (raw.Length > 4 || raw.Any(c => !char.IsAsciiDigit(c)))
                throw Field("discriminator", "BASE_TYPE_BAD_LENGTH", "Expected a 1-4 digit discriminator.");
            tags.Add(raw);
            tags.Add(raw.PadLeft(4, '0'));
            string trimmed = raw.TrimStart('0');
            tags.Add(trimmed.Length == 0 ? "0" : trimmed);
        }
        else
        {
            await using var own = EfAccountReads.Bound(db);
            tags.Add(await own.Users.Where(u => u.Id == me.UserId).Select(u => u.Discriminator).FirstOrDefaultAsync(ct) ?? "0");
        }
        await using var ef = EfAccountReads.Bound(db);
        bool taken = await ef.Users.AnyAsync(u => u.Username == username && tags.Contains(u.Discriminator) && u.Id != me.UserId && !u.Deleted, ct);
        return Results.Json(new { taken });
    }

    private static async Task<IResult> SuggestPomeloUsername(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var id = Me(http).UserId;
        await using var db = await database.OpenAsync(ct);
        // Plain autocommit read on the caller's connection.
        string? name;
        await using (var ef = EfAccountReads.Bound(db))
            name = await EfAccountReads.UsernameOf(ef, id, ct);
        if (name is null) return Error(404, 10013, "Unknown User");
        return Results.Json(new { username = await SuggestUsername(db, name, id, ct) });
    }

    private static async Task<IResult> AttemptPomeloUsername(JsonElement body, HttpContext http, SpacebarDatabase database, IConfiguration config, CancellationToken ct)
    {
        var username = Text(body, "username", 32) ?? "";
        var me = Me(http);
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db, config, ct);
        AssertUsernameAllowed(username, policy);
        bool taken = !IsValidPomeloUsername(username) || await IsUsernameTaken(db, username, me.UserId, ct);
        return Results.Json(new { taken });
    }
}
