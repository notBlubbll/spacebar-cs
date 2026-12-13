// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss e9d908f3 oEmbed and one profile badge.
//   GET /api/oembed                         authentication: "never"
//   GET /api/users/{user_id}/badges/{badge_id}
//   GET /api/content-inventory/users/@me/similar-games/{game_id}
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Spacebar.Server;

public static partial class CommunityEndpoints
{
    private static void MapGifsAndBadges(RouteGroupBuilder api)
    {
        Route(api, "GET", "/oembed", OEmbed, anonymous: true);
        Route(api, "GET", "/users/{user_id}/badges/{badge_id}", UserBadge);
        Route(api, "GET", "/content-inventory/users/@me/similar-games/{game_id}", SimilarGames);
    }

    // oembed.ts: authentication never. The target host must be this instance. An invite path uses the
    // invite preview; anything else (and an expired invite) uses the instance page. Unknown hosts are
    // `{ message: "Unknown URL" }` with no code, matching the upstream body.
    private static async Task<IResult> OEmbed(Request r)
    {
        var settings = r.Http.RequestServices.GetRequiredService<InstanceSettings>();
        var origin = settings.PublicOrigin.TrimEnd('/');
        var url = r.Query("url");
        if (url == null || !Uri.TryCreate(url, UriKind.Absolute, out var target) || target.Scheme is not ("http" or "https"))
            return Results.Json(new { message = "Unknown URL" }, statusCode: 404);
        var originHost = new Uri(origin).Authority;
        var requestHost = r.Http.Request.Host.Value ?? "";
        if (!string.Equals(target.Authority, originHost, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(target.Authority, requestHost, StringComparison.OrdinalIgnoreCase))
            return Results.Json(new { message = "Unknown URL" }, statusCode: 404);
        var code = InviteCode.Match(target.AbsolutePath).Groups[1].Value;
        var page = code.Length > 0 ? await InvitePreview(r, settings, code) : null;
        page ??= (settings.Name, settings.Description, (string?)null, 0);
        var thumb = page.Value.Image ?? origin + "/assets/pwa/icon-512.png";
        var size = page.Value.Image == null ? 512 : page.Value.Size;
        r.Http.Response.Headers.CacheControl = "public, max-age=300";
        var body = new Dictionary<string, object?>
        {
            ["version"] = "1.0", ["type"] = "link", ["title"] = page.Value.Title,
            ["provider_name"] = settings.Name, ["provider_url"] = origin + "/", ["thumbnail_url"] = thumb,
        };
        if (size > 0) { body["thumbnail_width"] = size; body["thumbnail_height"] = size; }
        return Results.Json(body);
    }

    private static readonly Regex InviteCode = new(@"^/invite/([\w-]{1,64})/?$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static async Task<(string Title, string Description, string? Image, int Size)?> InvitePreview(Request r, InstanceSettings settings, string code)
    {
        var invite = (await r.Rows("SELECT code,uses,max_uses,max_age,created_at,expires_at,guild_id FROM dbo.invites WHERE code=@code", ("code", code))).SingleOrDefault();
        if (invite == null || InviteExpired(invite)) return null;
        if (invite["guild_id"] == null)
            return ($"Join a group DM on {settings.Name}", $"You've been invited to a group DM on {settings.Name}.", null, 0);
        var guildId = long.Parse((string)invite["guild_id"]!, CultureInfo.InvariantCulture);
        var guild = (await r.Rows("""
            SELECT g.name,g.description,g.icon,(SELECT COUNT(*) FROM dbo.members m WHERE m.guild_id=g.id) member_count
            FROM dbo.guilds g WHERE g.id=@id
            """, ("id", guildId))).SingleOrDefault();
        if (guild == null) return null;
        var others = Math.Max(0, Convert.ToInt32(guild["member_count"], CultureInfo.InvariantCulture) - 1);
        var description = guild["description"] as string;
        if (string.IsNullOrWhiteSpace(description))
            description = $"Check out the {guild["name"]} community on {settings.Name}, hang out with {others.ToString("N0", CultureInfo.GetCultureInfo("en-US"))} other {(others == 1 ? "member" : "members")} and enjoy free voice and text chat.";
        string? image = guild["icon"] is string icon && icon.Length > 0
            ? settings.Cdn.TrimEnd('/') + "/icons/" + invite["guild_id"] + "/" + icon + ".png?size=256" : null;
        return ($"Join the {guild["name"]} server on {settings.Name}", description, image, image == null ? 0 : 256);
    }

    private static bool InviteExpired(Dictionary<string, object?> invite)
    {
        if (invite["expires_at"] is DateTimeOffset expires && expires <= DateTimeOffset.UtcNow) return true;
        var uses = Convert.ToInt32(invite["uses"], CultureInfo.InvariantCulture);
        var maxUses = Convert.ToInt32(invite["max_uses"], CultureInfo.InvariantCulture);
        if (maxUses > 0 && uses >= maxUses) return true;
        var maxAge = Convert.ToInt32(invite["max_age"], CultureInfo.InvariantCulture);
        return invite["expires_at"] == null && maxAge > 0 && invite["created_at"] is DateTimeOffset created && created.AddSeconds(maxAge) <= DateTimeOffset.UtcNow;
    }

    // users/#user_id/badges/#badge_id.ts. The native badge list (Protocol/BadgeEndpoints.cs) is the directory:
    // custom rows from dbo.badges plus the account-age tier. Hidden badges are omitted from other viewers.
    // unverified: upstream profile-visibility (friends / small guilds) is not stored, so a visible profile is assumed.
    private static async Task<IResult> UserBadge(Request r)
    {
        var route = r.Param("user_id");
        var target = route == "@me" ? r.User : long.TryParse(route, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0 && Id(parsed) == route ? parsed : throw new Failure(404, 10013, "Unknown user");
        var user = (await r.Rows("SELECT id,badge_ids,account_preferences,created_at FROM dbo.users WHERE id=@id", ("id", target))).SingleOrDefault()
            ?? throw new Failure(404, 10013, "Unknown user");
        var self = target == r.User;
        ParseJson(user, "badge_ids", "account_preferences");
        var hidden = HiddenBadges(user["account_preferences"]);
        var wanted = r.Param("badge_id");
        Dictionary<string, object?>? badge = null;
        if (user["badge_ids"] is JsonElement ids && ids.ValueKind == JsonValueKind.Array)
        {
            var keys = ids.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Where(x => x == wanted).ToArray();
            if (keys.Length > 0)
            {
                var row = (await r.Rows("SELECT id,description,icon,link FROM dbo.badges WHERE id=@id", ("id", wanted))).SingleOrDefault();
                if (row != null) badge = CustomBadge(row, hidden.Contains(wanted), r.Http.RequestServices.GetRequiredService<InstanceSettings>().PublicOrigin);
            }
        }
        var instance = r.Http.RequestServices.GetRequiredService<InstanceSettings>().Name;
        badge ??= AccountAgeBadge(user["created_at"], wanted, hidden.Contains("18") || hidden.Contains("account_age"), instance, self);
        // lambert HTTPError carries no separate Discord code. The native admin port of the same
        // "Unknown …" 404 uses code 0, so this route does too.
        // A badge the viewer does not own, or one they hid, is the same 404 as a missing id.
        // Self still receives a hidden or not-yet-earned directory entry (owned: false).
        if (badge == null || (!self && (badge["owned"] is not true || badge["hidden"] is true))) throw new Failure(404, 0, "Unknown badge");
        if (!self) badge["hidden"] = false;
        return Results.Json(badge, DirectoryJson);
    }

    private static HashSet<string> HiddenBadges(object? preferences)
    {
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        if (preferences is not JsonElement root || root.ValueKind != JsonValueKind.Object) return hidden;
        if (!root.TryGetProperty("badge_settings", out var settings) || settings.ValueKind != JsonValueKind.Object) return hidden;
        if (!settings.TryGetProperty("hidden_badges", out var list) || list.ValueKind != JsonValueKind.Array) return hidden;
        foreach (var item in list.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String) hidden.Add(item.GetString()!);
        return hidden;
    }

    // customEntry() in profileBadges.ts, using the columns dbo.badges actually has.
    private static Dictionary<string, object?> CustomBadge(Dictionary<string, object?> row, bool hidden, string cdn)
    {
        // customEntry uses badgeIconUrl when the row has no separate simple asset.
        var icon = cdn.TrimEnd('/') + "/badge-icons/" + row["icon"] + ".png";
        return new()
        {
            ["badge_id"] = row["id"], ["name"] = row["description"], ["description"] = row["description"],
            ["rarity"] = 1, ["owned"] = true, ["hidden"] = hidden, ["is_earnable"] = false,
            ["simple_icon_url"] = icon, ["simple_icon_raster_url"] = icon, ["link"] = row["link"],
            ["tiers"] = Array.Empty<object>(), ["current_tier"] = null, ["next_tier"] = null,
            ["requirements"] = Array.Empty<object>(), ["progress"] = Array.Empty<object>(),
            ["obtained_at"] = null, ["tier_obtained_at"] = null,
        };
    }

    // profileBadges.ts tieredDirectoryBadge for ACCOUNT_AGE_BADGE (18). The list route's key is
    // "account_age"; the directory badge_id is the number 18, and hidden_badges may store either.
    // Streaming / game-time / variety (19-21) need the upstream activity-stats shape, which dbo.user_activity_stats
    // does not have, so those ids stay unknown. unverified: asset hashes below are the catalog filenames.
    private static readonly (string Key, string Name, int Rarity, int Years, string Milestone)[] AgeTiers =
    [
        ("one_year", "Seed", 1, 1, "1 year"), ("two_years", "Sprout", 1, 2, "2 years"), ("three_years", "Sapling", 1, 3, "3 years"),
        ("four_years", "Bud", 1, 4, "4 years"), ("five_years", "Blossom", 1, 5, "5 years"), ("six_years", "Redwood", 2, 6, "6 years"),
        ("seven_years", "Sequoia", 2, 7, "7 years"), ("eight_years", "Bristlecone", 2, 8, "8 years"),
        ("nine_years", "Stromatolite", 3, 9, "9 years"), ("ten_years", "Primordial", 5, 10, "10+ years"),
    ];

    private static Dictionary<string, object?>? AccountAgeBadge(object? created, string wanted, bool hidden, string instance, bool self)
    {
        if (wanted is not ("18" or "account_age") || created is not DateTimeOffset at) return null;
        var years = WholeYears(at, DateTimeOffset.UtcNow);
        var current = AgeTiers.LastOrDefault(tier => years >= tier.Years);
        var next = AgeTiers.FirstOrDefault(tier => years < tier.Years);
        var shown = current.Key == null ? AgeTiers[0] : current;
        var unlocked = AgeTiers.Where(tier => years >= tier.Years).ToArray();
        return new Dictionary<string, object?>
        {
            ["badge_id"] = 18,
            ["name"] = "Account Age",
            ["description"] = "Keep an active " + instance + " account to level up this badge. Time will do the rest.",
            ["leveling_instructions"] = "Unlock more levels by keeping your account active.",
            ["info_label"] = years == 0 ? "Less than a month" : years + (years == 1 ? " year" : " years"),
            ["rarity"] = shown.Rarity,
            ["simple_icon_url"] = null,
            ["simple_icon_raster_url"] = null,
            ["complex_icon_static_url"] = null,
            ["is_earnable"] = true,
            ["owned"] = current.Key != null,
            ["hidden"] = hidden,
            ["obtained_at"] = unlocked.Length == 0 ? null : at.AddYears(unlocked[0].Years).UtcDateTime.ToString("o", CultureInfo.InvariantCulture),
            ["current_tier"] = current.Key,
            ["next_tier"] = next.Key,
            ["tier_obtained_at"] = unlocked.ToDictionary(tier => tier.Key, tier => (object?)at.AddYears(tier.Years).UtcDateTime.ToString("o", CultureInfo.InvariantCulture)),
            ["tiers"] = AgeTiers.Select(tier => new Dictionary<string, object?>
            {
                ["key"] = tier.Key, ["name"] = tier.Name, ["rarity"] = tier.Rarity,
                ["simple_icon_url"] = null, ["simple_icon_raster_url"] = null, ["complex_icon_static_url"] = null,
                ["requirements"] = new object[] { new { progress_type = 1, threshold = tier.Years, unit = "years" } },
                ["owned"] = years >= tier.Years, ["milestone_text"] = tier.Milestone,
            }).ToArray(),
            ["progress"] = self ? new object[] { new { progress_type = 1, current = (int)(DateTimeOffset.UtcNow - at).TotalDays, floor = 0, threshold = (int?)null, unit = "days", progress_helper_text = (string?)null, window = (string?)null } } : null,
        };
    }

    private static int WholeYears(DateTimeOffset from, DateTimeOffset to)
    {
        var years = to.Year - from.Year;
        if (from.AddYears(years) > to) years--;
        return Math.Max(0, years);
    }

    // content-inventory/users/@me/similar-games/#game_id.ts over DetectableGames.similar
    // (discord-oss src/api/util/utility/games.ts): ids of detectable games sharing at least two
    // themes, Jaccard-scored, top 6. The data source is external and live-only: upstream loads
    // https://discord.com/api/v10/games/detectable (games.ts SOURCE) behind
    // externalRequests.discordGames, cached 6h in assets/detectable.json, merged custom-first with
    // dbo.custom_games (themes []). The CDN minimal catalogs (cdn.discordapp.com/detectables/
    // {games,non-games}-v1.json) carry no themes, so they cannot feed this projection. Native
    // GameCatalog.LoadAsync mirrors that merge (live list only while the same switch is on,
    // otherwise the committed two-game fixture with empty themes), so this stays [] for fixture
    // and custom games and scores real themed games whenever the live catalog is loaded.
    private static async Task<IResult> SimilarGames(Request r)
    {
        var id = r.Param("game_id");
        var index = await GameCatalog.LoadAsync(r);
        if (!index.ById.TryGetValue(id, out var game) || game.Themes.Length < 2)
            return Results.Json(new { similar_games = Array.Empty<string>() });
        var themes = game.Themes.ToHashSet(StringComparer.Ordinal);
        var scored = new List<(string Id, double Score)>();
        foreach (var other in index.Games)
        {
            if (other.Id == id || string.IsNullOrEmpty(other.IconHash) || other.Themes.Length == 0) continue;
            var shared = other.Themes.Count(themes.Contains);
            if (shared >= 2) scored.Add((other.Id, shared / (double)(themes.Count + other.Themes.Length - shared)));
        }
        return Results.Json(new { similar_games = scored.OrderByDescending(x => x.Score).Take(6).Select(x => x.Id).ToArray() });
    }

}
