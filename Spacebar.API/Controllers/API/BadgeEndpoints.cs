// SPDX-License-Identifier: AGPL-3.0-or-later
// Badge System - Levelled badges (Account Age, Streaming, Game Time), custom admin badges, rarity system
// Ported from discord-oss (github.com/wypiek/discord-oss)

using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class BadgeEndpoints
{
    public static void MapBadges(this WebApplication app)
    {
        var auth = app.MapGroup("/api/users").AddEndpointFilter(InstanceEndpoints.RequireSession);
        auth.MapGet("/{userId}/badges", GetUserBadges);
        auth.MapPatch("/@me/badges/settings", UpdateBadgeSettings);
        
        // Admin badge routes
        var admin = app.MapGroup("/api/admin/badges").AddEndpointFilter(InstanceEndpoints.RequireSession).AddEndpointFilter(RequireManageUsers);
        admin.MapGet("", ListBadges);
        admin.MapPost("", CreateBadge);
        admin.MapGet("/{badgeId}", GetBadge);
        admin.MapPatch("/{badgeId}", UpdateBadge);
        admin.MapDelete("/{badgeId}", DeleteBadge);
        admin.MapPost("/{badgeId}/grant/{userId:long}", GrantBadge);
        admin.MapDelete("/{badgeId}/revoke/{userId:long}", RevokeBadge);
    }

    // Rights flag for MANAGE_USERS: AdminAccess bit 7 (discord-oss src/util/util/Rights.ts).
    // The former local constant `1L << 23` is upstream's SELF_EDIT_MESSAGES, not MANAGE_USERS.
    private const long ManageUsersRight = AdminAccess.ManageUsers;

    private static async ValueTask<object?> RequireManageUsers(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        // Effective rights: raw users.rights OR the rights of the caller's assigned staff roles.
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        var access = await AdminAccess.Of(db, ClientCompatibility.UserId(http), http.RequestAborted);

        if (!access.IsOperator && (access.Effective & ManageUsersRight) == 0)
            return Results.Json(new { code = 50013, message = "Missing Permissions" }, statusCode: 403);
        
        return await next(context);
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
    /// GET /api/admin/badges - List all custom badges
    /// </summary>
    private static async Task<IResult> ListBadges(SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id, description, icon, link FROM dbo.badges ORDER BY id;";
        
        var badges = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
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

        return Results.Json(new { badges });
    }

    /// <summary>
    /// POST /api/admin/badges - Create a custom badge
    /// </summary>
    private static async Task<IResult> CreateBadge(JsonElement body, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return Results.BadRequest(new { code = 50035, message = "Invalid Form Body" });

        var id = body.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
            ? idProp.GetString()!
            : snowflakes.Next().ToString();
        
        if (!body.TryGetProperty("description", out var descProp) || descProp.ValueKind != JsonValueKind.String)
            return Results.BadRequest(new { code = 50035, message = "description is required" });
        var description = descProp.GetString()!;

        if (!body.TryGetProperty("icon", out var iconProp) || iconProp.ValueKind != JsonValueKind.String)
            return Results.BadRequest(new { code = 50035, message = "icon is required" });
        var icon = iconProp.GetString()!;

        var link = body.TryGetProperty("link", out var linkProp) && linkProp.ValueKind == JsonValueKind.String
            ? linkProp.GetString()
            : null;

        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db,
            "INSERT INTO dbo.badges (id, description, icon, link) VALUES (@id, @desc, @icon, @link);",
            null, ("id", id), ("desc", description), ("icon", icon), ("link", (object?)link ?? DBNull.Value));
        await cmd.ExecuteNonQueryAsync(ct);

        return Results.Json(new { id, description, icon, link }, statusCode: 201);
    }

    /// <summary>
    /// GET /api/admin/badges/{badgeId} - Get a badge
    /// </summary>
    private static async Task<IResult> GetBadge(string badgeId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, 
            "SELECT id, description, icon, link FROM dbo.badges WHERE id = @id;", 
            null, ("id", badgeId));
        
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return Results.NotFound(new { code = 10040, message = "Unknown Badge" });

        return Results.Json(new
        {
            id = reader.GetString(0),
            description = reader.GetString(1),
            icon = reader.GetString(2),
            link = reader.IsDBNull(3) ? null : reader.GetString(3)
        });
    }

    /// <summary>
    /// PATCH /api/admin/badges/{badgeId} - Update a badge
    /// </summary>
    private static async Task<IResult> UpdateBadge(string badgeId, JsonElement body, SpacebarDatabase database, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return Results.BadRequest(new { code = 50035, message = "Invalid Form Body" });

        var updates = new List<string>();
        var parameters = new List<(string, object?)> { ("id", badgeId) };

        if (body.TryGetProperty("description", out var desc) && desc.ValueKind == JsonValueKind.String)
        {
            updates.Add("description = @desc");
            parameters.Add(("desc", desc.GetString()!));
        }
        if (body.TryGetProperty("icon", out var icon) && icon.ValueKind == JsonValueKind.String)
        {
            updates.Add("icon = @icon");
            parameters.Add(("icon", icon.GetString()!));
        }
        if (body.TryGetProperty("link", out var link))
        {
            updates.Add("link = @link");
            parameters.Add(("link", link.ValueKind == JsonValueKind.String ? link.GetString() : null));
        }

        if (updates.Count == 0)
            return Results.BadRequest(new { code = 50035, message = "No fields to update" });

        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db,
            $"UPDATE dbo.badges SET {string.Join(", ", updates)} WHERE id = @id;",
            null, parameters.ToArray());
        
        var affected = await cmd.ExecuteNonQueryAsync(ct);
        if (affected == 0)
            return Results.NotFound(new { code = 10040, message = "Unknown Badge" });

        return await GetBadge(badgeId, database, ct);
    }

    /// <summary>
    /// DELETE /api/admin/badges/{badgeId} - Delete a badge
    /// </summary>
    private static async Task<IResult> DeleteBadge(string badgeId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, "DELETE FROM dbo.badges WHERE id = @id;", null, ("id", badgeId));
        
        var affected = await cmd.ExecuteNonQueryAsync(ct);
        if (affected == 0)
            return Results.NotFound(new { code = 10040, message = "Unknown Badge" });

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

        events.PublishToUser(userId, "USER_UPDATE", new { id = AccountSql.Id(userId) });
        return Results.NoContent();
    }
}
