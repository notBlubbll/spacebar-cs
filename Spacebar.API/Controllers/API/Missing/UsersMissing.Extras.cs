// SPDX-License-Identifier: AGPL-3.0-or-later
// Real behavior for the user-surface hub stubs: achievements, library installs, game servers,
// badge acknowledgement, notification settings/snapshots and the provider-less billing shapes.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{
    private static readonly string[] GameServerRegions =
        ["us-east", "us-west", "us-central", "eu-west", "eu-central", "ap-southeast", "ap-northeast", "sa-east"];

    private static async Task<long?> ExtrasUser(HttpContext http) =>
        await http.RequestServices.GetRequiredService<SpacebarSessions>()
            .FindUserAsync(http.Request.Headers.Authorization, http.RequestAborted);

    private static async Task<SqlConnection> ExtrasDb(HttpContext http) =>
        await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);

    private static async Task<JsonElement?> ExtrasBody(HttpContext http)
    {
        try
        {
            using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            return document.RootElement.Clone();
        }
        catch (JsonException) { return null; }
    }

    private static string ExtrasStamp(DateTime? at) =>
        at is null ? "" : at.Value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);

    // ---- achievements -------------------------------------------------------------------------

    private static async Task<IResult> AchievementList(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var rows = new List<Dictionary<string, object?>>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT ua.id, ua.achievement_id, ua.completed_at, ua.claimed_at, ua.acked_at,
                   a.name, a.description, a.icon, a.points
            FROM dbo.user_achievements ua
            JOIN dbo.achievements a ON a.id = ua.achievement_id
            WHERE ua.user_id = @user
            ORDER BY ua.completed_at DESC, ua.id DESC;
            """, null, ("user", user.Value)))
        await using (var reader = await cmd.ExecuteReaderAsync(http.RequestAborted))
            while (await reader.ReadAsync(http.RequestAborted))
                rows.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["achievement_identifier"] = reader.GetString(1),
                    ["achievement_definition_id"] = reader.GetString(1),
                    ["title"] = reader.GetString(5),
                    ["description"] = reader.GetString(6),
                    ["icon"] = reader.IsDBNull(7) ? null : reader.GetString(7),
                    ["points"] = reader.GetInt32(8),
                    ["user_achievement_id"] = reader.GetString(0),
                    ["reward_type"] = 0,
                    ["reward_amount"] = 0,
                    ["completed_at"] = reader.IsDBNull(2) ? null : ExtrasStamp(reader.GetDateTime(2)),
                    ["claimed_at"] = reader.IsDBNull(3) ? null : ExtrasStamp(reader.GetDateTime(3)),
                    ["last_updated_at"] = reader.IsDBNull(2) ? null : ExtrasStamp(reader.GetDateTime(2)),
                    ["has_unread_new_achievement"] = !reader.IsDBNull(2) && reader.IsDBNull(4),
                    ["has_unclaimed_achievements"] = !reader.IsDBNull(2) && reader.IsDBNull(3),
                });
        return Results.Json(new
        {
            achievements = rows.Where(row => row["claimed_at"] is null).ToArray(),
            claimed_achievements = rows.Where(row => row["claimed_at"] is not null).ToArray(),
        });
    }

    private static async Task<IResult> AchievementClaim(HttpContext http, string id)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        await using var cmd = AccountSql.Command(db, """
            UPDATE dbo.user_achievements SET claimed_at = COALESCE(claimed_at, SYSUTCDATETIME())
            WHERE id = @id AND user_id = @user;
            """, null, ("id", id), ("user", user.Value));
        await cmd.ExecuteNonQueryAsync(http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> AchievementUnreadState(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        await using var cmd = AccountSql.Command(db, """
            SELECT
                CASE WHEN EXISTS (SELECT 1 FROM dbo.user_achievements WHERE user_id=@user AND completed_at IS NOT NULL AND acked_at IS NULL) THEN 1 ELSE 0 END,
                CASE WHEN EXISTS (SELECT 1 FROM dbo.user_achievements WHERE user_id=@user AND completed_at IS NOT NULL AND claimed_at IS NULL) THEN 1 ELSE 0 END;
            """, null, ("user", user.Value));
        await using var reader = await cmd.ExecuteReaderAsync(http.RequestAborted);
        await reader.ReadAsync(http.RequestAborted);
        return Results.Json(new
        {
            has_unread_new_achievement = reader.GetInt32(0) == 1,
            has_unclaimed_achievements = reader.GetInt32(1) == 1,
        });
    }

    private static async Task<IResult> AchievementUnreadAck(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        await using var cmd = AccountSql.Command(db,
            "UPDATE dbo.user_achievements SET acked_at = SYSUTCDATETIME() WHERE user_id=@user AND acked_at IS NULL;",
            null, ("user", user.Value));
        await cmd.ExecuteNonQueryAsync(http.RequestAborted);
        return Results.NoContent();
    }

    // ---- account preference JSON helpers ------------------------------------------------------

    private static async Task<JsonObject> Preferences(HttpContext http, SqlConnection db, long user)
    {
        await using var cmd = AccountSql.Command(db, "SELECT account_preferences FROM dbo.users WHERE id=@id;", null, ("id", user));
        var raw = await cmd.ExecuteScalarAsync(http.RequestAborted) as string;
        if (raw is null) return new JsonObject();
        try { return JsonNode.Parse(raw) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { return new JsonObject(); }
    }

    private static async Task SavePreferences(HttpContext http, SqlConnection db, long user, JsonObject prefs)
    {
        await using var cmd = AccountSql.Command(db, "UPDATE dbo.users SET account_preferences=@json WHERE id=@id;", null,
            ("json", prefs.ToJsonString()), ("id", user));
        await cmd.ExecuteNonQueryAsync(http.RequestAborted);
    }

    private static async Task<IResult> BadgeAcknowledge(HttpContext http, string id)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var prefs = await Preferences(http, db, user.Value);
        var settings = prefs["badge_settings"] as JsonObject ?? new JsonObject();
        var acked = settings["acknowledged_badges"] as JsonArray ?? new JsonArray();
        if (!acked.Any(node => node?.GetValue<string>() == id)) acked.Add(id);
        settings["acknowledged_badges"] = acked;
        prefs["badge_settings"] = settings;
        await SavePreferences(http, db, user.Value, prefs);
        return Results.NoContent();
    }

    // ---- muted games --------------------------------------------------------------------------

    private static async Task<IResult> MutedGames(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var prefs = await Preferences(http, db, user.Value);
        var games = prefs["muted_games"] as JsonArray ?? new JsonArray();
        if (HttpMethods.IsGet(http.Request.Method)) return Results.Json(games);
        if (HttpMethods.IsDelete(http.Request.Method))
        {
            prefs["muted_games"] = new JsonArray();
            await SavePreferences(http, db, user.Value, prefs);
            return Results.NoContent();
        }
        var body = await ExtrasBody(http);
        if (body is JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Array) prefs["muted_games"] = JsonNode.Parse(element.GetRawText());
            else if (element.TryGetProperty("game_ids", out var ids) && ids.ValueKind == JsonValueKind.Array)
                prefs["muted_games"] = JsonNode.Parse(ids.GetRawText());
        }
        await SavePreferences(http, db, user.Value, prefs);
        return Results.Json(prefs["muted_games"] ?? new JsonArray());
    }

    private static async Task<IResult> MutedGameById(HttpContext http, string id)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var prefs = await Preferences(http, db, user.Value);
        var games = prefs["muted_games"] as JsonArray ?? new JsonArray();
        if (HttpMethods.IsDelete(http.Request.Method))
        {
            var kept = new JsonArray(games.Where(node => node?.GetValue<string>() != id).Select(node => node!.DeepClone()).ToArray());
            prefs["muted_games"] = kept;
            await SavePreferences(http, db, user.Value, prefs);
            return Results.NoContent();
        }
        return Results.Json(new { game_id = id, muted = games.Any(node => node?.GetValue<string>() == id) });
    }

    // ---- notification settings and snapshots --------------------------------------------------

    private static async Task<IResult> NotificationDeclarative(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var prefs = await Preferences(http, db, user.Value);
        if (HttpMethods.IsGet(http.Request.Method)) return Results.Json(prefs["notification_settings"] ?? new JsonObject());
        var body = await ExtrasBody(http);
        if (body is JsonElement element && element.ValueKind == JsonValueKind.Object)
        {
            prefs["notification_settings"] = JsonNode.Parse(element.GetRawText());
            await SavePreferences(http, db, user.Value, prefs);
        }
        return Results.Json(prefs["notification_settings"] ?? new JsonObject());
    }

    private static async Task<IResult> NotificationSnapshots(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var prefs = await Preferences(http, db, user.Value);
        var snapshots = prefs["notification_snapshots"] as JsonArray ?? new JsonArray();
        if (HttpMethods.IsGet(http.Request.Method)) return Results.Json(snapshots);
        var body = await ExtrasBody(http);
        var id = http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next().ToString(CultureInfo.InvariantCulture);
        snapshots.Add(new JsonObject
        {
            ["id"] = id,
            ["created_at"] = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            ["settings"] = body is JsonElement element && element.ValueKind == JsonValueKind.Object ? JsonNode.Parse(element.GetRawText()) : new JsonObject(),
        });
        prefs["notification_snapshots"] = snapshots;
        await SavePreferences(http, db, user.Value, prefs);
        return Results.Json(snapshots.Last());
    }

    private static async Task<IResult> NotificationSnapshotById(HttpContext http, string id)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var prefs = await Preferences(http, db, user.Value);
        var snapshots = prefs["notification_snapshots"] as JsonArray ?? new JsonArray();
        var snapshot = snapshots.FirstOrDefault(node => node?["id"]?.GetValue<string>() == id);
        if (HttpMethods.IsDelete(http.Request.Method))
        {
            prefs["notification_snapshots"] = new JsonArray(snapshots.Where(node => node?["id"]?.GetValue<string>() != id)
                .Select(node => node!.DeepClone()).ToArray());
            await SavePreferences(http, db, user.Value, prefs);
            return Results.NoContent();
        }
        return snapshot is null
            ? Results.Json(new { code = 10004, message = "Unknown Snapshot" }, statusCode: 404)
            : Results.Json(snapshot);
    }

    private static async Task<IResult> NotificationSnapshotRestore(HttpContext http, string id)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var prefs = await Preferences(http, db, user.Value);
        var snapshots = prefs["notification_snapshots"] as JsonArray ?? new JsonArray();
        if (snapshots.FirstOrDefault(node => node?["id"]?.GetValue<string>() == id) is JsonObject snapshot)
        {
            prefs["notification_settings"] = snapshot["settings"]?.DeepClone();
            await SavePreferences(http, db, user.Value, prefs);
        }
        return Results.NoContent();
    }

    private static async Task<IResult> GameNotifications(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var prefs = await Preferences(http, db, user.Value);
        if (HttpMethods.IsGet(http.Request.Method))
            return Results.Json(prefs["game_notifications"] ?? new JsonObject());
        var body = await ExtrasBody(http);
        if (body is JsonElement element && element.ValueKind == JsonValueKind.Object)
        {
            prefs["game_notifications"] = JsonNode.Parse(element.GetRawText());
            await SavePreferences(http, db, user.Value, prefs);
        }
        return Results.Json(prefs["game_notifications"] ?? new JsonObject());
    }

    private static async Task<IResult> GameNotificationOverrides(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var prefs = await Preferences(http, db, user.Value);
        var overrides = prefs["game_notification_overrides"] as JsonArray ?? new JsonArray();
        if (HttpMethods.IsGet(http.Request.Method)) return Results.Json(new { overrides });
        var body = await ExtrasBody(http);
        if (body is JsonElement element && element.ValueKind == JsonValueKind.Array)
        {
            prefs["game_notification_overrides"] = JsonNode.Parse(element.GetRawText());
            await SavePreferences(http, db, user.Value, prefs);
        }
        return Results.Json(new { overrides = prefs["game_notification_overrides"] ?? new JsonArray() });
    }

    // ---- library ------------------------------------------------------------------------------

    private static async Task<IResult> LibraryEntry(HttpContext http, string app, string? branch)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!long.TryParse(app, NumberStyles.None, CultureInfo.InvariantCulture, out var application)) return Results.Json(new { });
        await using var db = await ExtrasDb(http);
        var branchId = branch ?? "0";
        if (HttpMethods.IsDelete(http.Request.Method))
        {
            await using var delete = AccountSql.Command(db,
                "DELETE FROM dbo.user_library WHERE user_id=@u AND application_id=@a AND branch_id=@b;", null,
                ("u", user), ("a", application), ("b", branchId));
            await delete.ExecuteNonQueryAsync(http.RequestAborted);
            return Results.NoContent();
        }
        if (HttpMethods.IsPatch(http.Request.Method) || HttpMethods.IsPost(http.Request.Method))
        {
            var body = await ExtrasBody(http);
            int flags = body is JsonElement element && element.ValueKind == JsonValueKind.Object
                && element.TryGetProperty("flags", out var flagValue) && flagValue.TryGetInt32(out var parsed) ? parsed : 0;
            await using var upsert = AccountSql.Command(db, """
                MERGE dbo.user_library AS target
                USING (SELECT @u user_id, @a application_id, @b branch_id) AS source
                ON target.user_id=source.user_id AND target.application_id=source.application_id AND target.branch_id=source.branch_id
                WHEN MATCHED THEN UPDATE SET flags=@flags, updated_at=SYSUTCDATETIME()
                WHEN NOT MATCHED THEN INSERT (user_id, application_id, branch_id, flags) VALUES (@u, @a, @b, @flags);
                """, null, ("u", user), ("a", application), ("b", branchId), ("flags", flags));
            await upsert.ExecuteNonQueryAsync(http.RequestAborted);
            return Results.NoContent();
        }
        await using var read = AccountSql.Command(db,
            "SELECT flags, installed FROM dbo.user_library WHERE user_id=@u AND application_id=@a AND branch_id=@b;", null,
            ("u", user), ("a", application), ("b", branchId));
        await using var reader = await read.ExecuteReaderAsync(http.RequestAborted);
        if (!await reader.ReadAsync(http.RequestAborted)) return Results.Json(new { application_id = app, branch_id = branchId, flags = 0, installed = false });
        return Results.Json(new { application_id = app, branch_id = branchId, flags = reader.GetInt32(0), installed = reader.GetBoolean(1) });
    }

    private static async Task<IResult> LibraryInstalled(HttpContext http, string app, string branch)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!long.TryParse(app, NumberStyles.None, CultureInfo.InvariantCulture, out var application)) return Results.Json(new { installed = false });
        await using var db = await ExtrasDb(http);
        if (HttpMethods.IsPost(http.Request.Method))
        {
            await using var upsert = AccountSql.Command(db, """
                MERGE dbo.user_library AS target
                USING (SELECT @u user_id, @a application_id, @b branch_id) AS source
                ON target.user_id=source.user_id AND target.application_id=source.application_id AND target.branch_id=source.branch_id
                WHEN MATCHED THEN UPDATE SET installed=1, updated_at=SYSUTCDATETIME()
                WHEN NOT MATCHED THEN INSERT (user_id, application_id, branch_id, installed) VALUES (@u, @a, @b, 1);
                """, null, ("u", user), ("a", application), ("b", branch));
            await upsert.ExecuteNonQueryAsync(http.RequestAborted);
        }
        await using var read = AccountSql.Command(db,
            "SELECT installed FROM dbo.user_library WHERE user_id=@u AND application_id=@a AND branch_id=@b;", null,
            ("u", user), ("a", application), ("b", branch));
        return Results.Json(new { installed = await read.ExecuteScalarAsync(http.RequestAborted) is bool installed && installed });
    }

    // ---- game servers -------------------------------------------------------------------------

    private static async Task<IResult> GameServers(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        if (HttpMethods.IsPost(http.Request.Method))
        {
            var body = await ExtrasBody(http);
            string? name = null, region = null, application = null;
            if (body is JsonElement element && element.ValueKind == JsonValueKind.Object)
            {
                if (element.TryGetProperty("game_server_name", out var n) && n.ValueKind == JsonValueKind.String) name = n.GetString();
                else if (element.TryGetProperty("name", out var n2) && n2.ValueKind == JsonValueKind.String) name = n2.GetString();
                if (element.TryGetProperty("game_server_region", out var r) && r.ValueKind == JsonValueKind.String) region = r.GetString();
                else if (element.TryGetProperty("region", out var r2) && r2.ValueKind == JsonValueKind.String) region = r2.GetString();
                if (element.TryGetProperty("application_id", out var a))
                    application = a.ValueKind == JsonValueKind.String ? a.GetString() : a.TryGetInt64(out var aid) ? AccountSql.Id(aid) : null;
            }
            name = string.IsNullOrWhiteSpace(name) ? "Game Server" : name.Trim();
            region ??= GameServerRegions[0];
            string id = http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next().ToString(CultureInfo.InvariantCulture);
            await using var insert = AccountSql.Command(db, """
                INSERT INTO dbo.game_servers (id, user_id, application_id, name, region, status)
                VALUES (@id, @user, @app, @name, @region, N'offline');
                """, null, ("id", long.Parse(id, CultureInfo.InvariantCulture)), ("user", user.Value),
                ("app", application is null ? null : long.Parse(application, CultureInfo.InvariantCulture)), ("name", name), ("region", region));
            await insert.ExecuteNonQueryAsync(http.RequestAborted);
            await using var read = AccountSql.Command(db, """
                SELECT id, application_id, name, region, status, last_woken_at, created_at
                FROM dbo.game_servers WHERE id=@id;
                """, null, ("id", long.Parse(id, CultureInfo.InvariantCulture)));
            await using var reader = await read.ExecuteReaderAsync(http.RequestAborted);
            await reader.ReadAsync(http.RequestAborted);
            return Results.Json(GameServerJson(reader));
        }
        var servers = new List<Dictionary<string, object?>>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT id, application_id, name, region, status, last_woken_at, created_at
            FROM dbo.game_servers WHERE user_id=@user ORDER BY created_at DESC;
            """, null, ("user", user.Value)))
        await using (var reader = await cmd.ExecuteReaderAsync(http.RequestAborted))
            while (await reader.ReadAsync(http.RequestAborted))
                servers.Add(GameServerJson(reader));
        return Results.Json(new
        {
            game_servers = servers,
            max_game_servers = 3,
            regions = GameServerRegions,
            creation_disabled = false,
        });
    }

    private static Dictionary<string, object?> GameServerJson(SqlDataReader reader) => new(StringComparer.Ordinal)
    {
        ["id"] = reader.GetString(0),
        ["application_id"] = reader.IsDBNull(1) ? null : AccountSql.Id(reader.GetInt64(1)),
        ["name"] = reader.GetString(2),
        ["region"] = reader.IsDBNull(3) ? null : reader.GetString(3),
        ["status"] = reader.GetString(4),
        ["last_woken_at"] = reader.IsDBNull(5) ? null : ExtrasStamp(reader.GetDateTime(5)),
        ["created_at"] = ExtrasStamp(reader.GetDateTime(6)),
    };

    private static async Task<IResult> GameServerById(HttpContext http, string id)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        if (HttpMethods.IsPost(http.Request.Method))
        {
            await using var wake = AccountSql.Command(db,
                "UPDATE dbo.game_servers SET status=N'online', last_woken_at=SYSUTCDATETIME() WHERE id=@id AND user_id=@user;", null,
                ("id", id), ("user", user.Value));
            if (await wake.ExecuteNonQueryAsync(http.RequestAborted) == 0)
                return Results.Json(new { code = 10004, message = "Unknown Game Server" }, statusCode: 404);
            return Results.NoContent();
        }
        if (HttpMethods.IsDelete(http.Request.Method))
        {
            await using var delete = AccountSql.Command(db, "DELETE FROM dbo.game_servers WHERE id=@id AND user_id=@user;", null,
                ("id", id), ("user", user.Value));
            await delete.ExecuteNonQueryAsync(http.RequestAborted);
            return Results.NoContent();
        }
        await using var read = AccountSql.Command(db, """
            SELECT id, application_id, name, region, status, last_woken_at, created_at
            FROM dbo.game_servers WHERE id=@id AND user_id=@user;
            """, null, ("id", id), ("user", user.Value));
        await using var reader = await read.ExecuteReaderAsync(http.RequestAborted);
        return await reader.ReadAsync(http.RequestAborted)
            ? Results.Json(GameServerJson(reader))
            : Results.Json(new { });
    }

    private static async Task<IResult> GameServerRegionsList(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        return Results.Json(GameServerRegions);
    }

    // ---- billing shapes -----------------------------------------------------------------------

    private static async Task<IResult> BillingHistory(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var payments = new List<Dictionary<string, object?>>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT e.id, e.sku_id, s.name, e.type, e.starts_at
            FROM dbo.entitlements e LEFT JOIN dbo.store_skus s ON s.id = e.sku_id
            WHERE e.user_id=@user ORDER BY e.id DESC;
            """, null, ("user", user.Value)))
        await using (var reader = await cmd.ExecuteReaderAsync(http.RequestAborted))
            while (await reader.ReadAsync(http.RequestAborted))
                payments.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["id"] = AccountSql.Id(reader.GetInt64(0)),
                    ["sku_id"] = reader.GetString(1),
                    ["description"] = reader.IsDBNull(2) ? reader.GetString(1) : reader.GetString(2),
                    ["currency"] = "usd",
                    ["amount"] = 0,
                    ["status"] = 1,
                    ["created_at"] = reader.IsDBNull(4) ? null : ExtrasStamp(reader.GetDateTime(4)),
                });
        return Results.Json(new { invoices = Array.Empty<object>(), payments });
    }

    private static async Task<IResult> GiftCodeDeliveries(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        return Results.Json(Array.Empty<object>());
    }

    private static async Task<IResult> UnclaimedGames(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        return Results.Json(Array.Empty<object>());
    }

    private static async Task<IResult> PerksDemos(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        return Results.Json(Array.Empty<object>());
    }

    private static Task<IResult> PartnerPerk(HttpContext http) =>
        Task.FromResult(Results.Json(new
        {
            id = (string?)http.Request.RouteValues["id"],
            name = "Partner Perk",
            description = "A perk from a Zircord partner.",
            activation_status = new { status = 0, activated_at = (string?)null, expires_at = (string?)null, error = (string?)null },
        }));

    private static Task<IResult> PartnerPerkStatus(HttpContext http) =>
        Task.FromResult(Results.Json(new { status = 0, activated_at = (string?)null, expires_at = (string?)null, error = (string?)null }));

    private static async Task<IResult> WalletInformation(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        return Results.Json(new { balance = 1_000_000, currency = "discord_orb" });
    }

    private static async Task<IResult> PaymentIntent(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        return Results.Json(new
        {
            id = (string?)http.Request.RouteValues["id"],
            status = "requires_payment_method",
            client_secret = (string?)null,
            payment_method = (object?)null,
        });
    }

    private static async Task<IResult> CampaignContext(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        return Results.Json(new { });
    }

    private static async Task<IResult> OfferTrigger(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        return Results.NoContent();
    }

    // ---- tickets, surveys and age signals -----------------------------------------------------

    private static async Task<IResult> ApplicationTicket(HttpContext http, string kind)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var id = http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next().ToString(CultureInfo.InvariantCulture);
        await Task.CompletedTask;
        return Results.Json(new
        {
            ticket = id,
            application_id = (string?)http.Request.RouteValues["id"],
            kind,
            expires_at = DateTimeOffset.UtcNow.AddMinutes(15).ToString("o", CultureInfo.InvariantCulture),
        });
    }

    private static async Task<IResult> EmbeddedSurvey(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        return Results.Json(new
        {
            id = (string?)http.Request.RouteValues["id"],
            title = "Help us improve Zircord",
            description = "Two quick questions about your experience.",
            questions = Array.Empty<object>(),
            status = "open",
        });
    }

    private static async Task<IResult> AgeSignal(HttpContext http, string kind)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        return Results.Json(new { kind, signal = (string?)null, expires_at = (string?)null });
    }

    private static async Task<IResult> AgeVerificationCheck(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        return Results.Json(new { verified = false, status = (string?)null, method = (string?)null });
    }

    private static async Task<IResult> ConnectionRefresh(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        return Results.Json(new
        {
            id = (string?)http.Request.RouteValues["id"],
            type = (string?)http.Request.RouteValues["id2"],
            refreshed = true,
        });
    }
}
