// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord API docs PR 581 "document user badges" (discord-userdoccers pages/resources/user.mdx):
//   GET /users/{user.id}/badges  Get User Badges
// Consolidated from Docs/Pr581DocGaps.cs next to BadgeEndpoints and registered from MapBadges.
//
// Documented structures implemented here:
//   User Badge Structure, User Badge Rarity, User Badge Tier Structure,
//   User Badge Tier Requirement Structure, User Badge Progress Structure.
//
// The legacy badge directory (BadgeEndpoints.cs, discord-oss port) already owns
// /api/users/{userId}/badges and answers { badges: [...] } with the discord-oss shape. A
// constrained route parameter outranks an unconstrained one in ASP.NET endpoint routing, so
// this file maps /api/users/{userId:long}/badges and wins for numeric (snowflake) user ids
// while @me and non-numeric ids keep the legacy handler. Nothing else is touched.
//
// Data mapping (the local schema has no Discord badge catalog):
//   badge_id             the dbo.badges id as a number; non-numeric legacy keys get a stable
//                        FNV-1a derived id because the documented field is an integer
//   name                 dbo.badges.description (the display name in this port)
//   description          dbo.badges.details when set, otherwise the name
//   rarity               dbo.badges.rarity, overridden by users.badge_overrides
//                        ({ "levels": {id: rarity}, "rarity": {id: rarity} }), clamped to 1-5
//   simple_icon_url      <cdn>/badge-icons/<icon>.png (same URL as GifsAndBadges.cs)
//   is_earnable          false: every dbo.badges row is admin-granted in this port
//   owned                whether the id is in users.badge_ids
//   tiers / progress     empty arrays: no tier or progress rows exist locally
//   obtained_at, info_label, complex_icon_*, current_tier, tier_obtained_at
//                        not persisted anywhere in this schema, so omitted (all optional)
//
// A user's own request returns the whole dbo.badges catalog with owned flags, as documented
// ("when fetching your own badges, this returns all badges, including ones you don't own").
// Another user's request returns only the badges they own; hidden badges
// (account_preferences.badge_settings.hidden_badges) are omitted from other viewers.
using System.Globalization;
using System.Text.Json;

namespace Spacebar.Server;

public static partial class BadgeEndpoints
{
    internal static void MapBadgeDocGaps(WebApplication app)
    {
        app.MapGet("/api/users/{userId:long}/badges", GetUserBadgesDoc)
            .AddEndpointFilter(InstanceEndpoints.RequireSession);
        app.MapGet("/api/users/@me/badges", (HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct) =>
                GetUserBadgesDoc(ClientCompatibility.UserId(http), http, database, settings, ct))
            .AddEndpointFilter(InstanceEndpoints.RequireSession);
        // Single badge: the legacy handler answers an empty placeholder, these serve the documented
        // User Badge structure (account-age badge id 18 is the tenure badge).
        app.MapGet("/api/users/@me/badges/{badgeId}", SelfBadgeDoc)
            .AddEndpointFilter(InstanceEndpoints.RequireSession)
            .Add(builder => ((RouteEndpointBuilder)builder).Order = -1);
        app.MapPost("/api/users/@me/profile-badges/preview", ProfileBadgePreview).AddEndpointFilter(InstanceEndpoints.RequireSession);
        app.MapGet("/api/users/{userId:long}/badges/{badgeId}", UserBadgeDoc)
            .AddEndpointFilter(InstanceEndpoints.RequireSession)
            .Add(builder => ((RouteEndpointBuilder)builder).Order = -1);
    }

    private static async Task<IResult> GetUserBadgesDoc(long userId, HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        long viewer = ClientCompatibility.UserId(http);
        bool self = viewer == userId;
        await using var db = await database.OpenAsync(ct);

        string? badgeIdsJson = null, overridesJson = null, preferencesJson = null;
        await using (var userCmd = AccountSql.Command(db,
            "SELECT badge_ids, badge_overrides, account_preferences FROM dbo.users WHERE id=@id;", null, ("id", userId)))
        await using (var reader = await userCmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return UnknownUser();
            badgeIdsJson = reader.IsDBNull(0) ? null : reader.GetString(0);
            overridesJson = reader.IsDBNull(1) ? null : reader.GetString(1);
            preferencesJson = reader.IsDBNull(2) ? null : reader.GetString(2);
        }

        var ownedIds = StringArray(badgeIdsJson);
        var hidden = HiddenBadges(preferencesJson);
        var rarityOverrides = RarityOverrides(overridesJson);
        var catalog = await Catalog(db, ct);
        var byId = catalog.ToDictionary(row => (string)row["id"]!, StringComparer.Ordinal);

        // Owned badges keep the user's badge_ids order; a self directory then appends every
        // other catalog row as not owned.
        var ordered = new List<Dictionary<string, object?>>();
        foreach (string id in ownedIds)
            if (byId.TryGetValue(id, out var row)) ordered.Add(row);
        if (self)
            foreach (var row in catalog)
                if (!ownedIds.Contains((string)row["id"]!)) ordered.Add(row);

        var badges = new List<Dictionary<string, object?>>();
        foreach (var row in ordered)
        {
            string id = (string)row["id"]!;
            bool owned = ownedIds.Contains(id);
            if (!self && (!owned || hidden.Contains(id))) continue;
            // Same full Badge shape as the single-badge route: the client decodes every entry.
            var projected = new Dictionary<string, object?>(row);
            if (rarityOverrides.TryGetValue(id, out int overridden)) projected["rarity"] = overridden;
            badges.Add(BadgeRowJson(projected, id, owned, hidden.Contains(id), settings));
        }
        return Results.Json(new { badges });
    }

    private static IResult UnknownUser() => Results.Json(new { code = 10013, message = "Unknown user" }, statusCode: 404);
    // rigel me.rs: profile-badge preview (hidden/masked premium toggles). The local catalog has no
    // per-user profile-badge rows, so both lists are empty.
    private static IResult ProfileBadgePreview() =>
        Results.Json(new { profile_badges = Array.Empty<object>(), own_badges = Array.Empty<object>() });

    private static IResult UnknownBadge() => Results.Json(new { code = 0, message = "Unknown badge" }, statusCode: 404);

    private static readonly int[] TenureDays = [0, 365, 730, 1095, 1460, 1825, 2190, 2555, 2920, 3650];
    private static readonly string[] TenureNames = ["none", "one_year", "two_years", "three_years", "four_years", "five_years", "six_years", "seven_years", "eight_years", "ten_years"];

    private static async Task<IResult> SelfBadgeDoc(string badgeId, HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        long viewer = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        string? idsJson = null, preferences = null;
        DateTime createdAt = DateTime.UtcNow;
        await using (var cmd = AccountSql.Command(db, "SELECT badge_ids, account_preferences, created_at FROM dbo.users WHERE id=@id;", null, ("id", viewer)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return UnknownUser();
            idsJson = reader.IsDBNull(0) ? null : reader.GetString(0);
            preferences = reader.IsDBNull(1) ? null : reader.GetString(1);
            createdAt = reader.GetDateTime(2);
        }
        var owned = StringArray(idsJson);
        bool hidden = HiddenBadges(preferences).Contains(badgeId);
        if (badgeId is "18" or "account_age") return Results.Json(TenureBadge(createdAt, owned.Contains("18") || owned.Contains("account_age"), hidden, self: true));
        var catalog = await Catalog(db, ct);
        if (catalog.FirstOrDefault(row => (string)row["id"]! == badgeId) is not { } row) return UnknownBadge();
        return Results.Json(BadgeRowJson(row, badgeId, owned.Contains(badgeId), hidden, settings));
    }

    private static async Task<IResult> UserBadgeDoc(long userId, string badgeId, HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        long viewer = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        string? idsJson = null, preferences = null;
        DateTime createdAt = DateTime.UtcNow;
        await using (var cmd = AccountSql.Command(db, "SELECT badge_ids, account_preferences, created_at FROM dbo.users WHERE id=@id;", null, ("id", userId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return UnknownUser();
            idsJson = reader.IsDBNull(0) ? null : reader.GetString(0);
            preferences = reader.IsDBNull(1) ? null : reader.GetString(1);
            createdAt = reader.GetDateTime(2);
        }
        var owned = StringArray(idsJson);
        bool hidden = HiddenBadges(preferences).Contains(badgeId);
        bool tenure = badgeId is "18" or "account_age";
        // Tenure badges become visible to others once the account is a month old.
        if (viewer != userId && hidden) return UnknownBadge();
        if (viewer != userId && !tenure && !owned.Contains(badgeId)) return UnknownBadge();
        if (tenure)
        {
            if (viewer != userId && (DateTime.UtcNow - createdAt).TotalDays < 30) return UnknownBadge();
            return Results.Json(TenureBadge(createdAt, owned.Contains("18") || owned.Contains("account_age"), hidden, viewer == userId));
        }
        var catalog = await Catalog(db, ct);
        if (catalog.FirstOrDefault(row => (string)row["id"]! == badgeId) is not { } row) return UnknownBadge();
        return Results.Json(BadgeRowJson(row, badgeId, owned.Contains(badgeId), hidden, settings));
    }

    private static Dictionary<string, object?> BadgeRowJson(Dictionary<string, object?> row, string badgeId, bool owned, bool hidden, InstanceSettings settings)
    {
        string iconUrl = settings.PublicOrigin.TrimEnd('/') + "/badge-icons/" + row["icon"] + ".png";
        // The client model decodes badge_id as a 32-bit number; every directory id is numeric.
        object badgeKey = int.TryParse(badgeId, NumberStyles.None, CultureInfo.InvariantCulture, out int numeric) ? numeric : badgeId;
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["badge_id"] = badgeKey,
            ["name"] = row["description"],
            ["description"] = row["details"] ?? row["description"],
            ["rarity"] = Math.Clamp(row["rarity"] is int stored ? stored : 1, 1, 5),
            ["simple_icon_url"] = iconUrl,
            ["simple_icon_raster_url"] = iconUrl,
            ["complex_icon_static_url"] = null,
            ["complex_icon_animated_url"] = null,
            ["requirements"] = Array.Empty<object>(),
            ["owned"] = owned,
            ["hidden"] = hidden,
            ["milestone_text"] = null,
            ["current"] = 0,
            ["floor"] = 0,
            ["progress_helper_text"] = null,
            ["is_earnable"] = false,
            ["obtained_at"] = null,
            ["tier_obtained_at"] = null,
            ["current_tier"] = null,
            ["next_tier"] = null,
            ["tiers"] = Array.Empty<object>(),
            ["progress"] = Array.Empty<object>(),
            ["info_label"] = null,
            ["stats"] = null,
            ["leveling_instructions"] = null,
            ["has_updates"] = false,
            ["previous_acked_tier"] = null,
            ["auto_unhidden"] = false,
        };
    }

    private static Dictionary<string, object?> TenureBadge(DateTime createdAt, bool owned, bool hidden, bool self)
    {
        int days = Math.Max(0, (int)(DateTime.UtcNow - createdAt).TotalDays);
        owned |= days >= 30;
        int tier = 0;
        for (int i = 0; i < TenureDays.Length; i++) if (days >= TenureDays[i]) tier = i;
        string? next = tier + 1 < TenureDays.Length ? TenureNames[tier + 1] : null;
        var tiers = TenureDays.Select((value, index) => (object)new Dictionary<string, object?>
        {
            ["tier"] = TenureNames[index],
            ["requirement"] = new { unit = "days", value },
        }).ToArray();
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["badge_id"] = 18,
            ["name"] = "Account Age",
            ["description"] = "Member for a while",
            ["rarity"] = 1,
            ["simple_icon_url"] = null,
            ["is_earnable"] = true,
            ["owned"] = owned,
            ["hidden"] = hidden,
            ["current_tier"] = tier > 0 ? TenureNames[tier] : null,
            ["next_tier"] = next,
            ["info_label"] = days < 30 ? "Less than a month" : days < 365 ? "Less than a year" : "Tenured",
            ["tiers"] = tiers,
            ["progress"] = self ? new object[] { new { unit = "days", value = days } } : null,
        };
    }

    private static async Task<List<Dictionary<string, object?>>> Catalog(Microsoft.Data.SqlClient.SqlConnection db, CancellationToken ct)
    {
        var rows = new List<Dictionary<string, object?>>();
        await using var cmd = AccountSql.Command(db,
            "SELECT id, description, icon, rarity, details FROM dbo.badges ORDER BY description, id;");
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            rows.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = reader.GetString(0),
                ["description"] = reader.GetString(1),
                ["icon"] = reader.GetString(2),
                ["rarity"] = reader.IsDBNull(3) ? null : reader.GetInt32(3),
                ["details"] = reader.IsDBNull(4) ? null : reader.GetString(4),
            });
        return rows;
    }

    // The documented badge_id is an integer. dbo.badges.id is nvarchar: snowflakes and legacy
    // numeric ids parse directly, while non-numeric keys get a deterministic positive id.
    private static long BadgeId(string id)
    {
        if (long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out long numeric)) return numeric;
        uint hash = 2166136261;
        foreach (char c in id) { hash ^= c; hash *= 16777619; }
        return hash & 0x7FFFFFFF;
    }

    private static List<string> StringArray(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static HashSet<string> HiddenBadges(string? json)
    {
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(json)) return hidden;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return hidden;
            if (!doc.RootElement.TryGetProperty("badge_settings", out var settings) || settings.ValueKind != JsonValueKind.Object) return hidden;
            if (!settings.TryGetProperty("hidden_badges", out var list) || list.ValueKind != JsonValueKind.Array) return hidden;
            foreach (var item in list.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String) hidden.Add(item.GetString()!);
        }
        catch (JsonException) { }
        return hidden;
    }

    // AdminUsersAndConfig.cs writes { "levels": { id: rarity }, "rarity": { id: rarity } }.
    private static Dictionary<string, int> RarityOverrides(string? json)
    {
        var overrides = new Dictionary<string, int>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(json)) return overrides;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return overrides;
            foreach (string section in new[] { "levels", "rarity" })
            {
                if (!doc.RootElement.TryGetProperty(section, out var map) || map.ValueKind != JsonValueKind.Object) continue;
                foreach (var entry in map.EnumerateObject())
                    if (entry.Value.ValueKind == JsonValueKind.Number && entry.Value.TryGetInt32(out int rarity))
                        overrides[entry.Name] = rarity;
            }
        }
        catch (JsonException) { }
        return overrides;
    }
}
