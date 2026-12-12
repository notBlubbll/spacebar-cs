// SPDX-License-Identifier: AGPL-3.0-or-later
// Badge System - Levelled badges (Account Age, Streaming, Game Time), custom admin badges, rarity system
// Ported from discord-oss (github.com/wypiek/discord-oss)

using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class BadgeEndpoints
{
    public static void MapBadges(this WebApplication app)
    {
        var auth = app.MapGroup("/api/users").AddEndpointFilter(InstanceEndpoints.RequireSession);
        auth.MapGet("/{userId}/badges", GetUserBadges);
        auth.MapGet("/@me/badges/{badgeId}", GetSelfBadge);
        auth.MapPatch("/@me/badges/settings", UpdateBadgeSettings);
        
        // Admin badge routes (upstream e9d908f3 src/api/routes/admin/badges): reads need
        // VIEW_USERS, writes need OPERATOR, and staff badge id "1" (staffBadge.ts
        // ensureStaffBadge, AdminUserDirectory) is an ordinary row in this list.
        // GET /{id}, grant and revoke are native extra surface with no upstream counterpart
        // (upstream only lists, creates, patches and deletes); they stay OPERATOR-gated
        // and do not change the upstream shapes above.
        var admin = app.MapGroup("/api/admin/badges").AddEndpointFilter(InstanceEndpoints.RequireSession);
        admin.MapGet("", ListBadges).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ViewUsers));
        admin.MapGet("/{badgeId}", GetBadge).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ViewUsers));
        admin.MapPost("", CreateBadge).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        admin.MapPatch("/{badgeId}", UpdateBadge).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        admin.MapDelete("/{badgeId}", DeleteBadge).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        admin.MapPost("/{badgeId}/grant/{userId:long}", GrantBadge).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        admin.MapDelete("/{badgeId}/revoke/{userId:long}", RevokeBadge).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));

        // discord-userdoccers PR #581 user badges (BadgeEndpoints.DocGaps.cs). Registered after
        // the legacy unconstrained /{userId}/badges route above.
        MapBadgeDocGaps(app);
    }

    /// <summary>
    /// Badge rarity levels (1=Common, 2=Uncommon, 3=Rare, 5=Legendary)
    /// </summary>
    private static readonly int[] ValidRarities = [1, 2, 3, 5];

    /// <summary>
    /// Legacy badge definitions from discord-oss for tiered badges
    /// </summary>
    private static readonly TieredBadge[] TieredBadges =
    [
        new(1, "account_age", "Account Age", [
            new(1, "Newcomer", 0),
            new(2, "Member", 1),
            new(3, "Established", 2),
            new(5, "Veteran", 5)
        ]),
        new(2, "streaming", "Streaming", [
            new(1, "Casual Streamer", 10),
            new(2, "Regular Streamer", 50),
            new(3, "Dedicated Streamer", 200),
            new(5, "Professional Streamer", 1000)
        ]),
        new(3, "game_time", "Game Time", [
            new(1, "Casual Gamer", 50),
            new(2, "Regular Gamer", 200),
            new(3, "Dedicated Gamer", 500),
            new(5, "Hardcore Gamer", 2000)
        ]),
        new(4, "game_variety", "Game Variety", [
            new(1, "Explorer", 5),
            new(2, "Adventurer", 20),
            new(3, "Collector", 50),
            new(5, "Connoisseur", 100)
        ])
    ];

    private record TieredBadge(int Id, string Key, string Name, TieredBadgeTier[] Tiers);
    private record TieredBadgeTier(int Rarity, string Name, int Threshold);

    /// <summary>
    /// GET /api/users/{userId}/badges - Get a user's badges in display order
    /// </summary>
    private static async Task<IResult> GetUserBadges(string userId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var viewerId = ClientCompatibility.UserId(http);
        long targetId;
        
        if (userId == "@me")
            targetId = viewerId;
        else if (!long.TryParse(userId, NumberStyles.None, CultureInfo.InvariantCulture, out targetId))
            return Results.NotFound(new { code = 10013, message = "Unknown User" });

        await using var db = await database.OpenAsync(ct);
        
        // Get user data
        await using var userCmd = AccountSql.Command(db, 
            "SELECT badge_ids, account_preferences, created_at, badge_overrides FROM dbo.users WHERE id = @id;", 
            null, ("id", targetId));
        
        string? badgeIdsJson = null;
        string? accountPrefsJson = null;
        DateTime? createdAt = null;
        string? badgeOverridesJson = null;
        
        await using (var reader = await userCmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
                return Results.NotFound(new { code = 10013, message = "Unknown User" });
            
            badgeIdsJson = reader.IsDBNull(0) ? null : reader.GetString(0);
            accountPrefsJson = reader.IsDBNull(1) ? null : reader.GetString(1);
            createdAt = reader.IsDBNull(2) ? null : reader.GetDateTime(2);
            badgeOverridesJson = reader.IsDBNull(3) ? null : reader.GetString(3);
        }

        var badgeIds = string.IsNullOrEmpty(badgeIdsJson) ? [] : JsonSerializer.Deserialize<string[]>(badgeIdsJson) ?? [];
        var badges = new List<object>();

        // Get custom badges from database
        if (badgeIds.Length > 0)
        {
            var idList = string.Join(",", badgeIds.Select((_, i) => $"@id{i}"));
            await using var badgeCmd = db.CreateCommand();
            badgeCmd.CommandText = $"SELECT id, description, icon, link FROM dbo.badges WHERE id IN ({idList});";
            for (int i = 0; i < badgeIds.Length; i++)
                badgeCmd.Parameters.Add($"@id{i}", SqlDbType.NVarChar).Value = badgeIds[i];
            
            await using var reader = await badgeCmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                badges.Add(new
                {
                    id = reader.GetString(0),
                    description = reader.GetString(1),
                    icon = reader.GetString(2),
                    link = reader.IsDBNull(3) ? null : reader.GetString(3)
                });
            }
        }

        // Add tiered badges based on account age
        if (createdAt.HasValue)
        {
            var years = (int)((DateTime.UtcNow - createdAt.Value).TotalDays / 365);
            var accountAgeBadge = TieredBadges[0]; // account_age
            var tier = accountAgeBadge.Tiers.LastOrDefault(t => years >= t.Threshold);
            if (tier != null)
            {
                badges.Add(new
                {
                    id = accountAgeBadge.Key,
                    description = accountAgeBadge.Name,
                    icon = $"badge_{accountAgeBadge.Key}_{tier.Rarity}",
                    rarity = tier.Rarity,
                    details = $"{tier.Name} - {years} years"
                });
            }
        }

        // Get activity stats for other tiered badges
        await using var statsCmd = AccountSql.Command(db,
            "SELECT streaming_seconds, game_time_seconds, unique_games FROM dbo.user_activity_stats WHERE user_id = @id;",
            null, ("id", targetId));
        
        await using (var reader = await statsCmd.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                var streamingHours = reader.GetInt64(0) / 3600;
                var gameTimeHours = reader.GetInt64(1) / 3600;
                var uniqueGames = reader.GetInt32(2);

                // Streaming badge
                var streamingBadge = TieredBadges[1];
                var streamingTier = streamingBadge.Tiers.LastOrDefault(t => streamingHours >= t.Threshold);
                if (streamingTier != null)
                {
                    badges.Add(new
                    {
                        id = streamingBadge.Key,
                        description = streamingBadge.Name,
                        icon = $"badge_{streamingBadge.Key}_{streamingTier.Rarity}",
                        rarity = streamingTier.Rarity,
                        details = $"{streamingTier.Name} - {streamingHours} hours streamed"
                    });
                }

                // Game time badge
                var gameTimeBadge = TieredBadges[2];
                var gameTimeTier = gameTimeBadge.Tiers.LastOrDefault(t => gameTimeHours >= t.Threshold);
                if (gameTimeTier != null)
                {
                    badges.Add(new
                    {
                        id = gameTimeBadge.Key,
                        description = gameTimeBadge.Name,
                        icon = $"badge_{gameTimeBadge.Key}_{gameTimeTier.Rarity}",
                        rarity = gameTimeTier.Rarity,
                        details = $"{gameTimeTier.Name} - {gameTimeHours} hours played"
                    });
                }

                // Game variety badge
                var gameVarietyBadge = TieredBadges[3];
                var gameVarietyTier = gameVarietyBadge.Tiers.LastOrDefault(t => uniqueGames >= t.Threshold);
                if (gameVarietyTier != null)
                {
                    badges.Add(new
                    {
                        id = gameVarietyBadge.Key,
                        description = gameVarietyBadge.Name,
                        icon = $"badge_{gameVarietyBadge.Key}_{gameVarietyTier.Rarity}",
                        rarity = gameVarietyTier.Rarity,
                        details = $"{gameVarietyTier.Name} - {uniqueGames} games played"
                    });
                }
            }
        }

        return Results.Json(new { badges });
    }

    /// <summary>
    /// GET /api/users/@me/badges/{badgeId} - One badge for the badge customisation view.
    /// Unknown ids (client-bundled badges such as the Nitro tenure ones) answer an empty
    /// placeholder instead of 404 so the view can still render the slot.
    /// </summary>
    private static async Task<IResult> GetSelfBadge(string badgeId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db,
            "SELECT id, description, icon, link, rarity, details FROM dbo.badges WHERE id = @id;",
            null, ("id", badgeId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct)) return Results.Json(BadgeJson(reader));
        return Results.Json(new Dictionary<string, object?>
        {
            ["id"] = badgeId, ["description"] = "", ["icon"] = "", ["link"] = null, ["rarity"] = null, ["details"] = null
        });
    }

    /// <summary>
    /// PATCH /api/users/@me/badges/settings - Update badge display order and hidden badges
    /// </summary>
    private static async Task<IResult> UpdateBadgeSettings(JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return Results.BadRequest(new { code = 50035, message = "Invalid Form Body" });

        var userId = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        
        // Get current preferences
        await using var getCmd = AccountSql.Command(db, "SELECT account_preferences FROM dbo.users WHERE id = @id;", null, ("id", userId));
        var prefsJson = await getCmd.ExecuteScalarAsync(ct) as string ?? "{}";
        var prefs = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(prefsJson) ?? [];
        
        var badgeSettings = prefs.TryGetValue("badge_settings", out var existing)
            ? JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(existing.GetRawText()) ?? []
            : [];

        if (body.TryGetProperty("display_order", out var displayOrder) && displayOrder.ValueKind == JsonValueKind.Array)
        {
            var order = new List<string>();
            foreach (var item in displayOrder.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                    order.Add(item.GetString()!);
            }
            badgeSettings["display_order"] = JsonSerializer.SerializeToElement(order);
        }

        if (body.TryGetProperty("hidden_badges", out var hiddenBadges) && hiddenBadges.ValueKind == JsonValueKind.Array)
        {
            var hidden = new List<string>();
            foreach (var item in hiddenBadges.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                    hidden.Add(item.GetString()!);
            }
            badgeSettings["hidden_badges"] = JsonSerializer.SerializeToElement(hidden);
        }

        prefs["badge_settings"] = JsonSerializer.SerializeToElement(badgeSettings);
        var newPrefsJson = JsonSerializer.Serialize(prefs);

        await using var updateCmd = AccountSql.Command(db, 
            "UPDATE dbo.users SET account_preferences = @prefs WHERE id = @id;", 
            null, ("prefs", newPrefsJson), ("id", userId));
        await updateCmd.ExecuteNonQueryAsync(ct);

        return Results.Json(badgeSettings);
    }

    /// <summary>
    /// GET /api/admin/badges - List all badges with how many users hold each (upstream badges/index.ts).
    /// </summary>
    private static async Task<IResult> ListBadges(SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT b.id, b.description, b.icon, b.link, b.rarity, b.details,
                   (SELECT COUNT(*) FROM dbo.users u
                    WHERE EXISTS (SELECT 1 FROM OPENJSON(u.badge_ids) j WHERE j.value = b.id)) AS holders
            FROM dbo.badges b ORDER BY b.description ASC;
            """;
        var badges = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) badges.Add(BadgeJson(reader, holders: true));
        return Results.Json(badges);
    }

    private static Dictionary<string, object?> BadgeJson(SqlDataReader reader, bool holders = false)
    {
        var badge = new Dictionary<string, object?>
        {
            ["id"] = reader.GetString(0), ["description"] = reader.GetString(1), ["icon"] = reader.GetString(2),
            ["link"] = reader.IsDBNull(3) ? null : reader.GetString(3),
            ["rarity"] = reader.IsDBNull(4) ? null : reader.GetInt32(4),
            ["details"] = reader.IsDBNull(5) ? null : reader.GetString(5),
        };
        if (holders) badge["holders"] = reader.GetInt32(6);
        return badge;
    }

    /// <summary>
    /// POST /api/admin/badges - Create a custom badge (upstream badges/index.ts).
    /// </summary>
    private static async Task<IResult> CreateBadge(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return Results.BadRequest(new { code = 50035, message = "Invalid Form Body" });

        // Upstream always generates the id (Snowflake.generate()); a client-sent id is ignored.
        var id = snowflakes.Next().ToString();
        if (!body.TryGetProperty("description", out var descProp) || descProp.ValueKind != JsonValueKind.String || descProp.GetString()!.Trim().Length is 0 or > 120)
            return Results.BadRequest(new { code = 50035, message = "description is required" });
        var description = descProp.GetString()!.Trim();

        var resolved = await ResolveBadgeIcon(http, body, ct);
        if (resolved.Error is not null) return resolved.Error;
        if (resolved.Icon is null) return Results.BadRequest(new { code = 50035, message = "A badge needs an icon (icon or icon_data)" });

        // AdminBadgeCreateSchema: link <= 2048 and details <= 300, both trimmed with empty
        // collapsing to null (upstream `link?.trim() || undefined`, `details?.trim() || null`);
        // rarity is AdminBadgeRarity 1|2|3|5 or null.
        string? link = null;
        if (body.TryGetProperty("link", out var linkProp) && linkProp.ValueKind != JsonValueKind.Null)
        {
            if (linkProp.ValueKind != JsonValueKind.String || linkProp.GetString()!.Trim().Length > 2048)
                return Results.BadRequest(new { code = 50035, message = "link is invalid" });
            link = linkProp.GetString()!.Trim() is { Length: > 0 } trimmed ? trimmed : null;
        }
        int? rarity = null;
        if (body.TryGetProperty("rarity", out var rarityProp) && rarityProp.ValueKind != JsonValueKind.Null)
        {
            if (rarityProp.ValueKind != JsonValueKind.Number || !rarityProp.TryGetInt32(out var r) || !ValidRarities.Contains(r))
                return Results.BadRequest(new { code = 50035, message = "rarity must be 1, 2, 3 or 5" });
            rarity = r;
        }
        string? details = null;
        if (body.TryGetProperty("details", out var detailsProp) && detailsProp.ValueKind != JsonValueKind.Null)
        {
            if (detailsProp.ValueKind != JsonValueKind.String || detailsProp.GetString()!.Trim().Length > 300)
                return Results.BadRequest(new { code = 50035, message = "details is invalid" });
            details = detailsProp.GetString()!.Trim() is { Length: > 0 } trimmed ? trimmed : null;
        }

        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db,
            "INSERT INTO dbo.badges (id, description, icon, link, rarity, details) VALUES (@id, @desc, @icon, @link, @rarity, @details);",
            null, ("id", id), ("desc", description), ("icon", resolved.Icon),
            ("link", (object?)link ?? DBNull.Value), ("rarity", (object?)rarity ?? DBNull.Value), ("details", (object?)details ?? DBNull.Value));
        await cmd.ExecuteNonQueryAsync(ct);

        return Results.Json(new { id, description, icon = resolved.Icon, link, rarity, details, holders = 0 }, statusCode: 201);
    }

    private readonly record struct BadgeIcon(string? Icon, IResult? Error);

    // badges/index.ts resolveBadgeIcon: a data: URI is stored under badge-icons, or an existing
    // icon hash is accepted; anything else is refused.
    private static async Task<BadgeIcon> ResolveBadgeIcon(HttpContext http, JsonElement body, CancellationToken ct)
    {
        if (body.TryGetProperty("icon_data", out var dataProp) && dataProp.ValueKind == JsonValueKind.String)
        {
            var data = dataProp.GetString()!;
            var comma = data.IndexOf(',');
            if (comma < 0 || !data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || !data[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                return new BadgeIcon(null, Results.BadRequest(new { code = 50035, message = "icon_data must be a data: URI image" }));
            byte[] bytes;
            try { bytes = Convert.FromBase64String(data[(comma + 1)..]); }
            catch (FormatException) { return new BadgeIcon(null, Results.BadRequest(new { code = 50035, message = "icon_data must be a data: URI image" })); }
            var info = MediaContent.Detect(bytes);
            if (info.Mime is not ("image/png" or "image/jpeg" or "image/webp" or "image/avif" or "image/gif"))
                return new BadgeIcon(null, Results.BadRequest(new { code = 50035, message = "icon_data must be a PNG, JPEG, WebP, AVIF or GIF image" }));
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(bytes));
            var store = new MediaStore(http.RequestServices.GetRequiredService<IConfiguration>(), http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath);
            await store.Write("badge-icons/" + hash + ".png", bytes, ct);
            return new BadgeIcon(hash, null);
        }
        if (body.TryGetProperty("icon", out var iconProp) && iconProp.ValueKind == JsonValueKind.String)
        {
            var icon = iconProp.GetString()!.Trim();
            if (icon.EndsWith(".png", StringComparison.Ordinal)) icon = icon[..^4];
            if (!System.Text.RegularExpressions.Regex.IsMatch(icon, "^[a-zA-Z0-9_-]{1,64}$"))
                return new BadgeIcon(null, Results.BadRequest(new { code = 50035, message = "icon must be an icon hash" }));
            return new BadgeIcon(icon, null);
        }
        return new BadgeIcon(null, null);
    }

    /// <summary>
    /// GET /api/admin/badges/{badgeId} - Get a badge (extra surface; upstream has no such route).
    /// </summary>
    private static async Task<IResult> GetBadge(string badgeId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db,
            "SELECT id, description, icon, link, rarity, details FROM dbo.badges WHERE id = @id;",
            null, ("id", badgeId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return Results.NotFound(new { code = 10040, message = "Unknown Badge" });
        return Results.Json(BadgeJson(reader));
    }

    /// <summary>
    /// PATCH /api/admin/badges/{badgeId} - Update a badge (upstream badges/#badge_id/index.ts).
    /// </summary>
    private static async Task<IResult> UpdateBadge(string badgeId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return Results.BadRequest(new { code = 50035, message = "Invalid Form Body" });

        var updates = new List<string>();
        var parameters = new List<(string, object?)> { ("id", badgeId) };

        var resolved = await ResolveBadgeIcon(http, body, ct);
        if (resolved.Error is not null) return resolved.Error;
        if (resolved.Icon is not null) { updates.Add("icon = @icon"); parameters.Add(("icon", resolved.Icon)); }
        if (body.TryGetProperty("description", out var desc) && desc.ValueKind == JsonValueKind.String)
        {
            var text = desc.GetString()!.Trim();
            if (text.Length is 0 or > 120) return Results.BadRequest(new { code = 50035, message = "description is required" });
            updates.Add("description = @desc"); parameters.Add(("desc", text));
        }
        if (body.TryGetProperty("link", out var link))
        {
            if (link.ValueKind != JsonValueKind.Null && (link.ValueKind != JsonValueKind.String || link.GetString()!.Trim().Length > 2048))
                return Results.BadRequest(new { code = 50035, message = "link is invalid" });
            updates.Add("link = @link");
            parameters.Add(("link", link.ValueKind == JsonValueKind.String && link.GetString()!.Trim() is { Length: > 0 } trimmed ? trimmed : null));
        }
        if (body.TryGetProperty("rarity", out var rarity))
        {
            if (rarity.ValueKind != JsonValueKind.Null && (rarity.ValueKind != JsonValueKind.Number || !rarity.TryGetInt32(out var r) || !ValidRarities.Contains(r)))
                return Results.BadRequest(new { code = 50035, message = "rarity must be 1, 2, 3 or 5" });
            updates.Add("rarity = @rarity");
            parameters.Add(("rarity", rarity.ValueKind == JsonValueKind.Null ? DBNull.Value : rarity.GetInt32()));
        }
        if (body.TryGetProperty("details", out var details))
        {
            if (details.ValueKind != JsonValueKind.Null && (details.ValueKind != JsonValueKind.String || details.GetString()!.Trim().Length > 300))
                return Results.BadRequest(new { code = 50035, message = "details is invalid" });
            updates.Add("details = @details");
            parameters.Add(("details", details.ValueKind == JsonValueKind.String && details.GetString()!.Trim() is { Length: > 0 } trimmed ? trimmed : null));
        }

        if (updates.Count == 0)
            return Results.BadRequest(new { code = 50035, message = "No fields to update" });

        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db,
            $"UPDATE dbo.badges SET {string.Join(", ", updates)} WHERE id = @id;",
            null, parameters.ToArray());
        if (await cmd.ExecuteNonQueryAsync(ct) == 0)
            return Results.NotFound(new { code = 10040, message = "Unknown Badge" });
        return await GetBadge(badgeId, database, ct);
    }

    /// <summary>
    /// DELETE /api/admin/badges/{badgeId} - Delete a badge
    /// </summary>
    private static async Task<IResult> DeleteBadge(string badgeId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);

        var holders = new List<long>();
        await using (var read = AccountSql.Command(db, "SELECT u.id FROM dbo.users u WHERE EXISTS (SELECT 1 FROM OPENJSON(u.badge_ids) j WHERE j.value=@id);", tx, ("id", badgeId)))
        await using (var reader = await read.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) holders.Add(reader.GetInt64(0));

        // Upstream takes the badge off everyone who has it, then deletes the row. One row at a
        // time keeps the JSON rewrite simple and avoids the set-based UPDATE ... FROM OPENJSON
        // plan SQL Server refused.
        foreach (var holder in holders)
        {
            await using var readBadges = AccountSql.Command(db, "SELECT badge_ids FROM dbo.users WHERE id=@id;", tx, ("id", holder));
            var text = await readBadges.ExecuteScalarAsync(ct) as string;
            var list = string.IsNullOrEmpty(text) ? new List<string>() : JsonSerializer.Deserialize<List<string>>(text) ?? [];
            list.RemoveAll(item => item == badgeId);
            await using var update = AccountSql.Command(db, "UPDATE dbo.users SET badge_ids=@badges WHERE id=@id;", tx,
                ("badges", JsonSerializer.Serialize(list)), ("id", holder));
            await update.ExecuteNonQueryAsync(ct);
        }

        await using var cmd = AccountSql.Command(db, "DELETE FROM dbo.badges WHERE id = @id;", tx, ("id", badgeId));
        if (await cmd.ExecuteNonQueryAsync(ct) == 0)
            return Results.NotFound(new { code = 10040, message = "Unknown Badge" });

        await StaffAlumniBadge.SyncAsync(db, tx, holders, ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    /// <summary>
    /// POST /api/admin/badges/{badgeId}/grant/{userId} - Grant a badge to a user
    /// </summary>
    private static async Task<IResult> GrantBadge(string badgeId, long userId, SpacebarDatabase database, SpacebarEvents events, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);

        // Verify badge exists
        await using var checkBadge = AccountSql.Command(db, "SELECT 1 FROM dbo.badges WHERE id = @id;", tx, ("id", badgeId));
        if (await checkBadge.ExecuteScalarAsync(ct) is null)
            return Results.NotFound(new { code = 10040, message = "Unknown Badge" });

        // Add badge to user's badge_ids array
        await using var grantCmd = AccountSql.Command(db, """
            UPDATE dbo.users SET badge_ids = 
                CASE WHEN badge_ids IS NULL THEN @badge
                     WHEN badge_ids = '[]' THEN @badge
                     ELSE JSON_MODIFY(badge_ids, 'append $', @badgeId)
                END
            WHERE id = @userId AND (badge_ids IS NULL OR badge_ids NOT LIKE '%' + @badgeId + '%');
            """, tx, ("badge", $"[\"{badgeId}\"]"), ("badgeId", badgeId), ("userId", userId));
        await grantCmd.ExecuteNonQueryAsync(ct);
        
        await tx.CommitAsync(ct);
        await StaffAlumniBadge.SyncAsync(db, null, [userId], ct);

        events.PublishToUser(userId, "USER_UPDATE", new { id = AccountSql.Id(userId) });
        return Results.Json(new { success = true, badge_id = badgeId, user_id = AccountSql.Id(userId) });
    }

    /// <summary>
    /// DELETE /api/admin/badges/{badgeId}/revoke/{userId} - Revoke a badge from a user
    /// </summary>
    private static async Task<IResult> RevokeBadge(string badgeId, long userId, SpacebarDatabase database, SpacebarEvents events, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        
        // Remove badge from user's badge_ids array
        await using var revokeCmd = AccountSql.Command(db, """
            UPDATE dbo.users SET badge_ids = (
                SELECT '[' + STRING_AGG(j.value, ',') WITHIN GROUP (ORDER BY CAST(j.[key] AS int)) + ']'
                FROM OPENJSON(badge_ids) j
                WHERE j.value <> @badgeId
            ) WHERE id = @userId;
            """, null, ("badgeId", $"\"{badgeId}\""), ("userId", userId));
        await revokeCmd.ExecuteNonQueryAsync(ct);
        await StaffAlumniBadge.SyncAsync(db, null, [userId], ct);

        events.PublishToUser(userId, "USER_UPDATE", new { id = AccountSql.Id(userId) });
        return Results.NoContent();
    }
}
