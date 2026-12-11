// SPDX-License-Identifier: AGPL-3.0-or-later
// Oldcord (2015-2018 Discord) route compatibility, ported from oldcord/Oldcord
// at revision bc70d77a1453e003966d9fae0c19c239c40473fa (git.dere.net).
// Each handler names its oldcord source file. Where the modern native handler
// already carries the same semantics (widget columns, application rows,
// entitlement grants, admin delete pipeline, gif providers) the handler is a
// thin adapter over those tables/services; where oldcord is a fixed fixture
// (feed, tutorial indicators, game-news) the fixture shape is reproduced and
// marked unverified where the snapshot has no equivalent store.
// Auth: session via InstanceEndpoints.RequireSession except the routes
// oldcord mounts publicly (voice/ice, game-news, auth single-click, the
// connections callback and webhook execution by token). Admin routes use
// AdminAccess.Gate with the modern rights bitfield mapped from oldcord's
// staff privilege levels 1-4 (see docs/parity/oldcord-routes.md).
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class OldcordCompat
{
    public static void MapOldcordCompat(this WebApplication app)
    {
        var session = app.MapGroup("/api").AddEndpointFilter(InstanceEndpoints.RequireSession);

        // ---- guild embed/widget (server/api/guilds.ts embed routes) --------------------------
        session.MapGet("/guilds/{guildId:long}/embed", GuildEmbedGet);
        session.MapPatch("/guilds/{guildId:long}/embed", GuildEmbedPatch);
        session.MapPost("/guilds/{guildId:long}/ack", GuildAck);
        session.MapPut("/guilds/{guildId:long}/premium/subscriptions", GuildBoostCreate);
        session.MapPatch("/guilds/{guildId:long}/members/@me/nick", LegacyNick);

        // ---- hypesquad (server/api/hypesquad.ts) ----------------------------------------------
        session.MapPost("/hypesquad/online", (Func<HttpContext, Task<IResult>>)(http => HypesquadOnline(http, join: true)));
        session.MapDelete("/hypesquad/online", (Func<HttpContext, Task<IResult>>)(http => HypesquadOnline(http, join: false)));
        session.MapPost("/hypesquad/the-true-one", (Func<HttpContext, Task<IResult>>)(http => HypesquadTrueOne(http, join: true)));
        session.MapDelete("/hypesquad/the-true-one", (Func<HttpContext, Task<IResult>>)(http => HypesquadTrueOne(http, join: false)));

        // ---- tutorial (server/api/tutorial.ts) --------------------------------------------------
        session.MapGet("/tutorial", TutorialGet);

        // ---- users/@me legacy surface (server/api/users/me/index.ts) ----------------------------
        session.MapGet("/users/@me/feed", (Func<IResult>)(() => Results.Json(Array.Empty<object>())));
        session.MapGet("/users/@me/feed/settings", (Func<IResult>)(() => Results.Json(Array.Empty<object>())));
        session.MapGet("/users/@me/activities", (Func<IResult>)(() => Results.Json(Array.Empty<object>())));
        session.MapPost("/users/@me/entitlements/redeem-code", RedeemCode);
        session.MapPost("/users/{userId:long}/channels", UserChannelsAlias);

        // ---- instance invites (server/api/index.ts GET /instance_invites) -----------------------
        session.MapGet("/instance_invites", InstanceInvites);

        // ---- integrations/tenor (server/api/integrations.ts) ------------------------------------
        session.MapGet("/integrations/tenor/search", TenorSearch);

        // ---- oauth2 applications (server/api/oauth2/applications.ts) ----------------------------
        var apps = app.MapGroup("/api/oauth2/applications").AddEndpointFilter(InstanceEndpoints.RequireSession);
        apps.MapGet("", AppList);
        apps.MapPost("", AppCreate);
        apps.MapGet("/{applicationId:long}", AppGet);
        apps.MapPatch("/{applicationId:long}", AppPatch);
        apps.MapDelete("/{applicationId:long}", AppDelete);
        apps.MapPost("/{applicationId:long}/bot", AppCreateBot);
        apps.MapPost("/{applicationId:long}/delete", AppDelete);

        // ---- legacy admin (server/api/admin.ts) -------------------------------------------------
        var admin = app.MapGroup("/api/admin").AddEndpointFilter(InstanceEndpoints.RequireSession);
        admin.MapGet("/@me", AdminMe).AddEndpointFilter(AdminAccess.Gate(AdminAccess.AdminPanel));
        admin.MapGet("/bots/{userId:long}", AdminBot).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ViewUsers));
        admin.MapGet("/messages", AdminMessages).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageMessages));
        admin.MapDelete("/messages/{messageId:long}", AdminDeleteMessage).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageMessages));
        admin.MapGet("/staff", AdminStaffList).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageStaff));
        admin.MapPost("/staff", AdminStaffCreate).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageStaff));
        admin.MapPost("/staff/{userId:long}", AdminStaffUpdate).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageStaff));
        admin.MapDelete("/staff/{userId:long}", AdminStaffDelete).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageStaff));
        admin.MapDelete("/staff/{userId:long}/audit-logs", AdminStaffClearAudit).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageStaff));
        admin.MapGet("/staff/audit-logs", AdminStaffAuditLogs).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ViewAuditLog));
        admin.MapPost("/settings", AdminSettingsPost).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        admin.MapPost("/users/{userId:long}/moderate/disable", AdminModerateDisable)
            .AddEndpointFilter(AdminAccess.Gate(AdminAccess.ModerateUsers));
        admin.MapPost("/users/{userId:long}/moderate/delete", AdminModerateDelete)
            .AddEndpointFilter(AdminAccess.Gate(AdminAccess.ModerateUsers));

        // ---- public / token routes ------------------------------------------------------------
        app.MapGet("/api/voice/ice", VoiceIce);
        app.MapGet("/api/game-news", GameNews);
        app.MapPost("/api/auth/register/single-click", SingleClickRegister);
        app.MapPost("/api/auth/login/single-click", SingleClickLogin);
        app.MapGet("/api/connections/{platform}/callback", ConnectionCallback);
        app.MapPost("/api/webhooks/{webhookId:long}/{token}/gitea", GiteaWebhook);
    }

    // ------------------------------------------------------------------ helpers

    private static string Caller(HttpContext http) => ClientCompatibility.UserId(http).ToString(CultureInfo.InvariantCulture);
    private static long CallerId(HttpContext http) => ClientCompatibility.UserId(http);

    private static async Task<JsonElement> Body(HttpContext http)
    {
        if (http.Request.ContentLength is null or 0) return JsonSerializer.SerializeToElement(new { });
        try
        {
            using var doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            return doc.RootElement.Clone();
        }
        catch (JsonException) { return JsonSerializer.SerializeToElement(new { }); }
    }

    private static string? Text(JsonElement body, string name, int max = 4096)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString();
        return text is not null && text.Length <= max ? text : null;
    }

    private static async Task<int> Exec(SqlConnection db, string sql, CancellationToken ct, params (string Name, object? Value)[] parameters)
    {
        await using var cmd = AccountSql.Command(db, sql, null, parameters);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<object?> Scalar(SqlConnection db, string sql, CancellationToken ct, params (string Name, object? Value)[] parameters)
    {
        await using var cmd = AccountSql.Command(db, sql, null, parameters);
        return await cmd.ExecuteScalarAsync(ct);
    }

    private static async Task<Dictionary<string, object?>?> UserRow(SqlConnection db, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db,
            "SELECT id,username,discriminator,avatar,email,bot,verified,flags,public_flags,rights,disabled,deleted FROM dbo.users WHERE id=@id;", null, ("id", id));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? AccountSql.Row(reader) : null;
    }

    private static object? MiniUser(Dictionary<string, object?>? row) => row is null ? null : new
    {
        id = row["id"], username = row["username"], discriminator = row["discriminator"], avatar = row["avatar"],
    };

    private static IResult Error(int status, int code, string message) =>
        Results.Json(new { code, message }, statusCode: status);

    private static bool TryId(HttpContext http, string name, out long id) =>
        long.TryParse(http.Request.RouteValues[name]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out id);

    // ------------------------------------------------------------------ guild embed / ack / boost / nick

    private static async Task<IResult> GuildEmbedGet(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!TryId(http, "guildId", out var gid)) return Error(404, 10004, "Unknown Guild");
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db,
            "SELECT widget_enabled,widget_channel_id,COALESCE(member_count,0) FROM dbo.guilds WHERE id=@g;", null, ("g", gid));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return Error(404, 10004, "Unknown Guild");
        return Results.Json(new
        {
            enabled = !reader.IsDBNull(0) && reader.GetBoolean(0),
            channel_id = reader.IsDBNull(1) ? null : AccountSql.Id(reader.GetInt64(1)),
            member_count = reader.GetInt32(2),
        });
    }

    private static async Task<IResult> GuildEmbedPatch(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!TryId(http, "guildId", out var gid)) return Error(404, 10004, "Unknown Guild");
        var ct2 = ct;
        await using var db = await database.OpenAsync(ct);
        var authority = await ChannelAccess.GuildAsync(new GuildStore(db, null, ct2), CallerId(http), gid);
        if (authority is null)
        {
            // Unknown guild and non-member read the same UNKNOWN_MEMBER shape as the modern guild routes.
            var exists = await Scalar(db, "SELECT 1 FROM dbo.guilds WHERE id=@g;", ct, ("g", gid)) is not null;
            return exists ? Error(404, 10007, "Unknown Member") : Error(404, 10004, "Unknown Guild");
        }
        if ((authority.Bits & GuildPerm.Guild) == 0) return Error(403, 50013, "Missing Permissions");
        var body = await Body(http);
        bool? enabled = null;
        long? channelId = null;
        bool hasChannel = false;
        if (body.ValueKind == JsonValueKind.Object)
        {
            if (body.TryGetProperty("enabled", out var e))
            {
                if (e.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return Error(400, 50035, "Invalid Form Body");
                enabled = e.GetBoolean();
            }
            if (body.TryGetProperty("channel_id", out var c))
            {
                hasChannel = true;
                if (c.ValueKind == JsonValueKind.Null) channelId = null;
                else if (c.ValueKind == JsonValueKind.String && long.TryParse(c.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) channelId = parsed;
                else return Error(400, 50035, "Invalid Form Body");
            }
        }
        if (hasChannel && channelId is long wanted &&
            await Scalar(db, "SELECT 1 FROM dbo.channels WHERE id=@c AND guild_id=@g AND type NOT IN (10,11,12);", ct, ("c", wanted), ("g", gid)) is null)
            return Error(404, 10003, "Unknown Channel");
        if (enabled.HasValue)
            await Exec(db, "UPDATE dbo.guilds SET widget_enabled=@v WHERE id=@g;", ct, ("v", enabled.Value), ("g", gid));
        if (hasChannel)
            await Exec(db, "UPDATE dbo.guilds SET widget_channel_id=@v WHERE id=@g;", ct, ("v", (object?)channelId ?? DBNull.Value), ("g", gid));
        await using var cmd = AccountSql.Command(db,
            "SELECT widget_enabled,widget_channel_id,COALESCE(member_count,0) FROM dbo.guilds WHERE id=@g;", null, ("g", gid));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return Error(404, 10004, "Unknown Guild");
        return Results.Json(new
        {
            enabled = !reader.IsDBNull(0) && reader.GetBoolean(0),
            channel_id = reader.IsDBNull(1) ? null : AccountSql.Id(reader.GetInt64(1)),
            member_count = reader.GetInt32(2),
        });
    }

    private static async Task<IResult> GuildAck(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!TryId(http, "guildId", out var gid)) return Error(404, 10004, "Unknown Guild");
        await using var db = await database.OpenAsync(ct);
        var authority = await ChannelAccess.GuildAsync(new GuildStore(db, null, ct), CallerId(http), gid);
        if (authority is null)
        {
            var exists = await Scalar(db, "SELECT 1 FROM dbo.guilds WHERE id=@g;", ct, ("g", gid)) is not null;
            return exists ? Error(404, 10007, "Unknown Member") : Error(404, 10004, "Unknown Guild");
        }
        // guilds/#guild_id/ack.ts (modern): membership check, then 204; oldcord POST /:guildid/ack is the same 204 stub.
        await Body(http);
        return Results.NoContent();
    }

    private static async Task<IResult> GuildBoostCreate(HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        if (!TryId(http, "guildId", out var gid)) return Error(404, 10004, "Unknown Guild");
        await Body(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        int count;
        int tier;
        string featuresJson;
        await using (var cmd = AccountSql.Command(db,
            "SELECT premium_subscription_count,premium_tier,features FROM dbo.guilds WITH (UPDLOCK,HOLDLOCK) WHERE id=@g;", tx, ("g", gid)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return Error(404, 10004, "Unknown Guild");
            count = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
            tier = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
            featuresJson = reader.IsDBNull(2) ? "[]" : reader.GetString(2);
        }
        count++;
        // Oldcord GuildService.createGuildSubscription thresholds and feature grants.
        var computed = count >= 20 ? 3 : count >= 10 ? 2 : count >= 2 ? 1 : 0;
        tier = Math.Max(tier, computed);
        var features = new HashSet<string>();
        try { foreach (var f in JsonSerializer.Deserialize<string[]>(featuresJson) ?? []) features.Add(f); } catch (JsonException) { }
        string[] grants = count >= 20 ? ["ANIMATED_ICON", "INVITE_SPLASH", "BANNER", "NEWS", "VANITY_URL"]
            : count >= 10 ? ["ANIMATED_ICON", "INVITE_SPLASH", "BANNER", "NEWS"]
            : count >= 2 ? ["ANIMATED_ICON", "INVITE_SPLASH"] : [];
        foreach (var f in grants) features.Add(f);
        await using (var cmd = AccountSql.Command(db,
            "UPDATE dbo.guilds SET premium_subscription_count=@c,premium_tier=@t,features=@f WHERE id=@g;", tx,
            ("c", count), ("t", tier), ("f", JsonSerializer.Serialize(features)), ("g", gid)))
            await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        var subscriptionId = snowflakes.Next();
        // Limitation: this snapshot has no dbo.guild_subscriptions table, so the subscription id is
        // issued for this response only and is not stored (see docs/parity/oldcord-routes.md).
        return Results.Json(new { id = AccountSql.Id(subscriptionId), guild_id = AccountSql.Id(gid), user_id = Caller(http), ended = false });
    }

    private static async Task<IResult> LegacyNick(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!TryId(http, "guildId", out var gid)) return Error(404, 10004, "Unknown Guild");
        var caller = CallerId(http);
        var body = await Body(http);
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("nick", out var nickProp))
            return Error(400, 50035, "Invalid Form Body");
        string? nick = null;
        if (nickProp.ValueKind == JsonValueKind.Null) nick = null;
        else if (nickProp.ValueKind == JsonValueKind.String)
        {
            nick = nickProp.GetString();
            if (nick is not null && nick.Length > 32) return Error(400, 50500, "Invalid nickname length");
            nick = nick?.Replace("\n", "").Replace("\t", "");
            if (string.IsNullOrEmpty(nick)) nick = null;
        }
        else return Error(400, 50035, "Invalid Form Body");
        await using var db = await database.OpenAsync(ct);
        var authority = await ChannelAccess.GuildAsync(new GuildStore(db, null, ct), caller, gid);
        if (authority is null)
        {
            var exists = await Scalar(db, "SELECT 1 FROM dbo.guilds WHERE id=@g;", ct, ("g", gid)) is not null;
            return exists ? Error(404, 10007, "Unknown Member") : Error(404, 10004, "Unknown Guild");
        }
        if ((authority.Bits & GuildPerm.Nick) == 0) return Error(403, 50013, "Missing Permissions");
        var username = await Scalar(db, "SELECT username FROM dbo.users WHERE id=@u;", ct, ("u", caller)) as string;
        if (nick is not null && string.Equals(nick, username, StringComparison.Ordinal)) nick = null;
        var changed = await Exec(db, "UPDATE dbo.members SET nick=@n WHERE guild_id=@g AND id=@u;", ct,
            ("n", (object?)nick ?? DBNull.Value), ("g", gid), ("u", caller));
        if (changed == 0) return Error(404, 10007, "Unknown Member");
        var events = http.RequestServices.GetService<SpacebarEvents>();
        if (events is not null)
        {
            await using var cmd = AccountSql.Command(db, "SELECT id FROM dbo.members WHERE guild_id=@g;", null, ("g", gid));
            var members = new List<long>();
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) members.Add(reader.GetInt64(0));
            var payload = new { guild_id = AccountSql.Id(gid), nick, user = new { id = Caller(http) } };
            foreach (var member in members) events.PublishToUser(member, "GUILD_MEMBER_UPDATE", payload);
        }
        return Results.Json(new { nick });
    }

    // ------------------------------------------------------------------ hypesquad

    private static readonly Dictionary<int, (long Flag, string Name)> Houses = new()
    {
        [1] = (64, "bravery"),
        [2] = (128, "brilliance"),
        [3] = (256, "balance"),
    };

    private static async Task<IResult> HypesquadOnline(HttpContext http, bool join)
    {
        var caller = CallerId(http);
        var ct = http.RequestAborted;
        var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
        await using var db = await database.OpenAsync(ct);
        long flags;
        await using (var cmd = AccountSql.Command(db, "SELECT flags FROM dbo.users WITH (UPDLOCK) WHERE id=@u;", null, ("u", caller)))
        {
            var value = await cmd.ExecuteScalarAsync(ct);
            if (value is null) return Error(404, 10013, "Unknown User");
            flags = Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }
        const long mask = 64 | 128 | 256;
        string? house = null;
        if (join)
        {
            var body = await Body(http);
            int? houseId = null;
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("house_id", out var h))
            {
                if (h.ValueKind == JsonValueKind.Number && h.TryGetInt32(out var n)) houseId = n;
                else if (h.ValueKind == JsonValueKind.String && int.TryParse(h.GetString(), out var s)) houseId = s;
            }
            if (houseId is null || !Houses.TryGetValue(houseId.Value, out var entry))
                return Results.Json(new { code = 400, message = "Invalid house ID (Expected: 1, 2, 3)" }, statusCode: 400);
            flags = (flags & ~mask) | entry.Flag;
            house = entry.Name;
        }
        else
        {
            flags &= ~mask;
        }
        await Exec(db, house is null
            ? "UPDATE dbo.users SET flags=@f,data=JSON_MODIFY(data,'$.hypesquad_house',NULL) WHERE id=@u;"
            : "UPDATE dbo.users SET flags=@f,data=JSON_MODIFY(data,'$.hypesquad_house',@h) WHERE id=@u;",
            ct, house is null ? [("f", flags), ("u", caller)] : [("f", flags), ("h", house), ("u", caller)]);
        http.RequestServices.GetService<SpacebarEvents>()?.PublishToUser(caller, "USER_UPDATE", new { id = Caller(http), flags });
        return Results.NoContent();
    }

    private static async Task<IResult> HypesquadTrueOne(HttpContext http, bool join)
    {
        var caller = CallerId(http);
        var ct = http.RequestAborted;
        var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
        await using var db = await database.OpenAsync(ct);
        // Oldcord POST /the-true-one leaves user flags unchanged (no flag bit is defined for
        // it); the house choice is persisted in the data blob so it survives and can be echoed
        // on the user projection. DELETE clears the marker.
        await Exec(db, join
            ? "UPDATE dbo.users SET data=JSON_MODIFY(data,'$.hypesquad_house',N'the-true-one') WHERE id=@u;"
            : "UPDATE dbo.users SET data=JSON_MODIFY(data,'$.hypesquad_house',NULL) WHERE id=@u;",
            ct, ("u", caller));
        await Body(http);
        return Results.NoContent();
    }

    // ------------------------------------------------------------------ tutorial / game-news / voice ice

    private static Task<IResult> TutorialGet(HttpContext http, CancellationToken ct)
    {
        _ = http; _ = ct;
        // server/api/tutorial.ts GET / returns this fixed indicator document.
        return Task.FromResult(Results.Json(new
        {
            indicators_suppressed = true,
            indicators_confirmed = new[]
            {
                "direct-messages", "voice-conversations", "organize-by-topic", "writing-messages",
                "instant-invite", "server-settings", "create-more-servers", "friends-list",
                "whos-online", "create-first-server",
            },
        }));
    }

    private static IResult GameNews(HttpContext http)
    {
        _ = http;
        var stamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.000000+00:00", CultureInfo.InvariantCulture);
        // Shape-only list in the oldcord GET /game-news shape (server/api/index.ts);
        // unverified: this instance publishes no game news, items are static fixtures.
        return Results.Json(new object[]
        {
            new
            {
                id = "1001", game_id = "0", title = "Welcome", description = "Instance news and release notes.",
                url = (string?)null, thumbnail = new { proxy_url = (string?)null },
                author = new { name = "Instance Team" }, type = "article", timestamp = stamp, flags = 2,
            },
            new
            {
                id = "1002", game_id = "0", title = "Getting started", description = "Create a server, invite friends, and join voice.",
                url = (string?)null, thumbnail = new { proxy_url = (string?)null },
                author = new { name = "Instance Team" }, type = "article", timestamp = stamp, flags = 2,
            },
        });
    }

    private static IResult VoiceIce(HttpContext http)
    {
        var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
        var configured = configuration.GetSection("Spacebar:Voice:Ice:Servers").Get<string[]>();
        var servers = configured is { Length: > 0 }
            ? configured.Select(url => new { url, username = "", credential = "" }).ToArray()
            : new[] { new { url = "stun:stun.l.google.com:19302", username = "", credential = "" } };
        // server/api/voice.ts GET /ice; unverified: no TURN server is configured in this snapshot.
        return Results.Json(new { servers });
    }

    // ------------------------------------------------------------------ feed companions are fixtures above; instance invites

    private static string RelativeTime(DateTime at)
    {
        var seconds = (long)(DateTime.UtcNow - at).TotalSeconds;
        if (seconds < 60) return "just now";
        var minutes = seconds / 60;
        if (minutes < 60) return $"{minutes} minute{(minutes == 1 ? "" : "s")} ago";
        var hours = minutes / 60;
        if (hours < 24) return $"{hours} hour{(hours == 1 ? "" : "s")} ago";
        var days = hours / 24;
        if (days < 30) return $"{days} day{(days == 1 ? "" : "s")} ago";
        var months = days / 30;
        if (months < 12) return $"{months} month{(months == 1 ? "" : "s")} ago";
        return $"{months / 12} year{(months / 12 == 1 ? "" : "s")} ago";
    }

    private static async Task<IResult> InstanceInvites(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var caller = CallerId(http);
        await using var db = await database.OpenAsync(ct);
        DateTime created = DateTime.UtcNow;
        int bonus = 0;
        await using (var cmd = AccountSql.Command(db,
            "SELECT created_at FROM dbo.users WHERE id=@u;", null, ("u", caller)))
            if (await cmd.ExecuteScalarAsync(ct) is object value) created = AccountSql.Utc(value).UtcDateTime;
        await using (var cmd = AccountSql.Command(db,
            "SELECT ISNULL(bonus_invites,0) FROM dbo.instance_invite_users WHERE user_id=@u;", null, ("u", caller)))
            if (await cmd.ExecuteScalarAsync(ct) is int b) bonus = b;
        // StandingAndAppeals inviteSettings defaults: perUser 3 after a 7-day-old account, plus bonus.
        var maxInvites = (created.AddDays(7) <= DateTime.UtcNow ? 3 : 0) + bonus;
        var invites = new List<object>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT code,uses,max_uses,created_at FROM dbo.instance_invites
            WHERE creator_id=@u AND staff=0 AND revoked_at IS NULL ORDER BY created_at ASC, code;
            """, null, ("u", caller)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            var index = 0;
            while (await reader.ReadAsync(ct))
            {
                index++;
                var at = AccountSql.Utc(reader.GetValue(3)).UtcDateTime;
                invites.Add(new
                {
                    code = reader.GetString(0),
                    index,
                    date = at.ToString("M/d/yyyy", CultureInfo.GetCultureInfo("en-US")),
                    timestamp = RelativeTime(at),
                    used = reader.GetInt32(1) > 0,
                });
            }
        }
        return Results.Json(new { max_invites = maxInvites, invites });
    }

    // ------------------------------------------------------------------ tenor search alias

    private static async Task<IResult> TenorSearch(HttpContext http, CancellationToken ct)
    {
        var query = http.Request.Query["q"].ToString();
        if (string.IsNullOrWhiteSpace(query)) return Results.Json(Array.Empty<object>());
        var manager = http.RequestServices.GetService<GifProviderManager>();
        if (manager is null) return Results.Json(Array.Empty<object>());
        var provider = http.Request.Query["provider"].ToString();
        if (string.IsNullOrWhiteSpace(provider)) provider = "tenor";
        var selection = await manager.FindProviderAsync(provider, ct);
        if (selection is null) return Results.Json(Array.Empty<object>());
        int? limit = int.TryParse(http.Request.Query["limit"].ToString(), out var parsed) ? parsed : null;
        try
        {
            var results = await selection.Provider.SearchAsync(selection.Request, query, limit, null, null, ct);
            // Oldcord formatted shape (server/api/integrations.ts): type/src/url/width/height.
            return Results.Json(results.Select(g => new { type = "gif", src = g.Src, url = g.Url, width = g.Width, height = g.Height }).ToArray());
        }
        catch (GifProviderException)
        {
            return Results.Json(Array.Empty<object>());
        }
    }

    // ------------------------------------------------------------------ redeem code (users/me/entitlements.ts)

    private static async Task<IResult> RedeemCode(HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        var body = await Body(http);
        var code = Text(body, "code", 64)?.Trim();
        if (string.IsNullOrEmpty(code) || code.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-')))
            return Results.Json(new
            {
                code = 50035, message = "Invalid Form Body",
                errors = new Dictionary<string, object> { ["code"] = new { _errors = new[] { new { code = "BASE_TYPE_INVALID", message = "Invalid code." } } } },
            }, statusCode: 400);
        var caller = CallerId(http);
        await using var db = await database.OpenAsync(ct);
        string skuId = "";
        long applicationId = 0;
        string skuName = "";
        // Existing gift-code path: a seeded Billing gift card records its SKU as gift-card:<CODE>
        // in dbo.store_skus (Community/BillingMissing grant), and the hard-coded instance cards
        // ZIRCORD-GIFT-10/25 share that scheme. Anything else is an unknown gift code.
        var wanted = new[] { "gift-card:" + code.ToUpperInvariant(), code };
        object? found = null;
        await using (var cmd = AccountSql.Command(db, """
            SELECT TOP (1) id,COALESCE(application_id,0),name FROM dbo.store_skus
            WHERE id IN (SELECT value FROM OPENJSON(@ids)) ORDER BY CASE WHEN id=@primary THEN 0 ELSE 1 END;
            """, null, ("ids", JsonSerializer.Serialize(wanted)), ("primary", wanted[0])))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct)) { skuId = reader.GetString(0); applicationId = reader.GetInt64(1); skuName = reader.GetString(2); found = true; }
        if (found is null)
        {
            if (code is "ZIRCORD-GIFT-10" or "ZIRCORD-GIFT-25")
            {
                skuId = "gift-card:" + code;
                applicationId = 0;
                skuName = "Gift Card " + code;
            }
            else return Error(404, 10038, "Unknown Gift Code");
        }
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var product = new Dictionary<string, object?> { ["name"] = skuName, ["type"] = 0 };
        var entitlement = await AccountEndpoints.GrantEntitlement(db, tx, snowflakes, caller, skuId!, product, applicationId, 6, ct);
        await tx.CommitAsync(ct);
        entitlement["gift_code"] = code;
        entitlement["application"] = applicationId == 0 ? new Dictionary<string, object?> { ["id"] = "0", ["name"] = skuName, ["icon"] = null, ["description"] = "" }
            : new Dictionary<string, object?> { ["id"] = AccountSql.Id(applicationId), ["name"] = skuName, ["icon"] = null, ["description"] = "" };
        entitlement["sku"] = new Dictionary<string, object?> { ["id"] = skuId, ["name"] = skuName, ["type"] = 0 };
        return Results.Json(new[] { entitlement });
    }

    // ------------------------------------------------------------------ DM open alias (users/index.ts POST /:userid/channels)

    private static async Task<IResult> UserChannelsAlias(HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        var caller = CallerId(http);
        var body = await Body(http);
        var others = new HashSet<long>();
        if (body.ValueKind == JsonValueKind.Object)
        {
            if (body.TryGetProperty("recipients", out var recipientsProp) && recipientsProp.ValueKind == JsonValueKind.Array)
                foreach (var item in recipientsProp.EnumerateArray())
                    if (long.TryParse(item.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id)) others.Add(id);
            if (body.TryGetProperty("recipient_id", out var single) && long.TryParse(single.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var one)) others.Add(one);
            if (body.TryGetProperty("recipient", out var named) && long.TryParse(named.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var alt)) others.Add(alt);
        }
        if (TryId(http, "userId", out var pathUser) && pathUser != caller) others.Add(pathUser);
        others.Remove(caller);
        if (others.Count == 0)
            return Results.Json(new { code = 400, recipients = "Invalid recipients." }, statusCode: 400);
        if (others.Count > 9)
            return Results.Json(new { code = 400, message = "Maximum number of members for group reached (10)." }, statusCode: 400);
        await using var db = await database.OpenAsync(ct);
        var recipients = others.Append(caller).Order().ToArray();
        var idsJson = JsonSerializer.Serialize(recipients.Select(AccountSql.Id).ToArray());
        var known = await Scalar(db, "SELECT COUNT_BIG(*) FROM dbo.users WHERE id IN (SELECT id FROM OPENJSON(@ids) WITH (id bigint '$'));", ct, ("ids", idsJson));
        if (Convert.ToInt64(known, CultureInfo.InvariantCulture) != recipients.Length)
            return Results.Json(new { code = 400, recipients = "Invalid recipients." }, statusCode: 400);
        var group = others.Count > 1;
        var existingId = await Scalar(db, """
            SELECT TOP (1) c.id FROM dbo.channels c JOIN dbo.recipients own ON own.channel_id=c.id AND own.user_id=@u
            WHERE c.guild_id IS NULL AND c.type=@type
              AND (SELECT COUNT_BIG(*) FROM dbo.recipients p WHERE p.channel_id=c.id)=@count
              AND NOT EXISTS(SELECT 1 FROM dbo.recipients x WHERE x.channel_id=c.id AND x.user_id NOT IN
                (SELECT id FROM OPENJSON(@ids) WITH (id bigint '$'))) ORDER BY c.id;
            """, ct, ("u", caller), ("type", group ? 3 : 1), ("count", recipients.Length), ("ids", idsJson));
        long channelId;
        if (existingId is long found)
        {
            channelId = found;
            await Exec(db, "UPDATE dbo.recipients SET closed=0 WHERE channel_id=@c AND user_id=@u;", ct, ("c", channelId), ("u", caller));
        }
        else
        {
            channelId = snowflakes.Next();
            await Exec(db, "INSERT dbo.channels (id,created_at,type,name,owner_id,flags,nsfw) VALUES(@c,SYSUTCDATETIME(),@type,@name,@owner,0,0);",
                ct, ("c", channelId), ("type", group ? 3 : 1), ("name", (object?)DBNull.Value), ("owner", group ? (object)caller : DBNull.Value));
            foreach (var user in recipients)
                await Exec(db, "INSERT dbo.recipients (id,channel_id,user_id,closed) VALUES(@id,@c,@u,@closed);",
                    ct, ("id", snowflakes.Next()), ("c", channelId), ("u", user), ("closed", !group && user != caller));
        }
        var dto = await DtoAsync(db, channelId, caller, ct);
        var events = http.RequestServices.GetService<SpacebarEvents>();
        if (events is not null)
        {
            if (group) foreach (var user in recipients) events.PublishToUser(user, "CHANNEL_CREATE", await DtoAsync(db, channelId, user, ct));
            else events.PublishToUser(caller, "CHANNEL_CREATE", dto);
        }
        return Results.Json(dto);
    }

    private static async Task<object> DtoAsync(SqlConnection db, long channelId, long viewer, CancellationToken ct)
    {
        long? lastMessage = null;
        int type = 1;
        await using (var cmd = AccountSql.Command(db,
            "SELECT type,last_message_id FROM dbo.channels WHERE id=@c;", null, ("c", channelId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct)) { type = reader.GetInt32(0); lastMessage = reader.IsDBNull(1) ? null : reader.GetInt64(1); }
        var recipients = new List<object>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT CONVERT(varchar(20),u.id),u.username,u.discriminator,u.avatar,u.bot,u.public_flags
            FROM dbo.recipients rc JOIN dbo.users u ON u.id=rc.user_id WHERE rc.channel_id=@c AND rc.user_id<>@viewer ORDER BY rc.id;
            """, null, ("c", channelId), ("viewer", viewer)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                recipients.Add(new { id = reader.GetString(0), username = reader.GetString(1), discriminator = reader.GetString(2), avatar = reader.IsDBNull(3) ? null : reader.GetString(3), bot = reader.GetBoolean(4), public_flags = reader.IsDBNull(5) ? 0 : reader.GetInt64(5) });
        return new
        {
            id = AccountSql.Id(channelId),
            type,
            last_message_id = lastMessage is long last ? AccountSql.Id(last) : null,
            recipients,
        };
    }

    // ------------------------------------------------------------------ oauth2 applications

    private static async Task<Dictionary<string, object?>?> AppRow(SqlConnection db, long appId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT id,name,icon,description,summary,hook,bot_public,bot_require_code_grant,verify_key,flags,
              redirect_uris,rpc_application_state,store_application_state,verification_state,owner_id,bot_user_id,team_id,guild_id
            FROM dbo.applications WHERE id=@id;
            """, null, ("id", appId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? AccountSql.Row(reader, "redirect_uris") : null;
    }

    private static async Task<Dictionary<string, object?>> ProjectApp(SqlConnection db, Dictionary<string, object?> app, CancellationToken ct)
    {
        var result = new Dictionary<string, object?>(app);
        if (result.TryGetValue("redirect_uris", out var uris) && uris is string text)
            result["redirect_uris"] = JsonSerializer.Deserialize<JsonElement>(string.IsNullOrWhiteSpace(text) ? "[]" : text);
        result["redirect_uris"] ??= JsonSerializer.Deserialize<JsonElement>("[]");
        var ownerId = app.TryGetValue("owner_id", out var o) && o is string ownerText && long.TryParse(ownerText, out var owner) ? owner : 0;
        result["owner"] = ownerId == 0 ? null : MiniUser(await UserRow(db, ownerId, ct));
        var botId = app.TryGetValue("bot_user_id", out var b) && b is string botText && long.TryParse(botText, out var bot) ? bot : 0;
        result["bot"] = botId == 0 ? null : MiniUser(await UserRow(db, botId, ct));
        return result;
    }

    private static async Task<(bool Owned, Dictionary<string, object?>? App)> AppOwned(SqlConnection db, long appId, long caller, CancellationToken ct)
    {
        var app = await AppRow(db, appId, ct);
        var owned = app is not null && app.TryGetValue("owner_id", out var owner) && owner is string text && long.TryParse(text, out var ownerId) && ownerId == caller;
        return (owned, app);
    }

    private static async Task<IResult> AppList(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var caller = CallerId(http);
        await using var db = await database.OpenAsync(ct);
        var rows = new List<Dictionary<string, object?>>();
        await using (var cmd = AccountSql.Command(db, "SELECT id FROM dbo.applications WHERE owner_id=@u ORDER BY id;", null, ("u", caller)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) rows.Add(new Dictionary<string, object?> { ["_id"] = reader.GetInt64(0) });
        var apps = new List<object>();
        foreach (var row in rows)
        {
            var app = await AppRow(db, (long)row["_id"]!, ct);
            if (app is not null) apps.Add(await ProjectApp(db, app, ct));
        }
        return Results.Json(apps);
    }

    private static async Task<IResult> AppCreate(HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        var body = await Body(http);
        var name = Text(body, "name", 30)?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length < 2 || name.Length > 30)
            return Results.Json(new { code = 400, name = "Must be between 2 and 30 characters." }, statusCode: 400);
        var caller = CallerId(http);
        var id = snowflakes.Next();
        await using var db = await database.OpenAsync(ct);
        await Exec(db, """
            INSERT INTO dbo.applications (id,name,description,summary,hook,bot_public,bot_require_code_grant,verify_key,flags,redirect_uris,
              rpc_application_state,store_application_state,verification_state,integration_public,integration_require_code_grant,
              discoverability_state,discovery_eligibility_flags,owner_id)
            VALUES (@id,@name,N'',N'',1,1,0,N'IMPLEMENTME',0,N'[]',0,1,1,1,0,1,2240,@owner);
            """, ct, ("id", id), ("name", name), ("owner", caller));
        var app = await AppRow(db, id, ct);
        return Results.Json(app is null ? null : await ProjectApp(db, app, ct));
    }

    private static async Task<IResult> AppGet(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!TryId(http, "applicationId", out var appId)) return Error(404, 10002, "Unknown Application");
        await using var db = await database.OpenAsync(ct);
        var (owned, app) = await AppOwned(db, appId, CallerId(http), ct);
        if (!owned) return Error(404, 10002, "Unknown Application");
        return Results.Json(await ProjectApp(db, app!, ct));
    }

    private static async Task<IResult> AppPatch(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!TryId(http, "applicationId", out var appId)) return Error(404, 10002, "Unknown Application");
        var caller = CallerId(http);
        await using var db = await database.OpenAsync(ct);
        var (owned, _) = await AppOwned(db, appId, caller, ct);
        if (!owned) return Error(404, 10002, "Unknown Application");
        var body = await Body(http);
        if (body.ValueKind != JsonValueKind.Object) return Error(400, 50035, "Invalid Form Body");
        if (body.TryGetProperty("name", out var nameProp))
        {
            var name = nameProp.ValueKind == JsonValueKind.String ? nameProp.GetString()?.Trim() : null;
            if (string.IsNullOrEmpty(name) || name.Length < 2 || name.Length > 30)
                return Results.Json(new { code = 400, name = "Must be between 2 and 30 characters." }, statusCode: 400);
            await Exec(db, "UPDATE dbo.applications SET name=@v WHERE id=@id;", ct, ("v", name), ("id", appId));
        }
        if (body.TryGetProperty("description", out var descProp))
        {
            if (descProp.ValueKind != JsonValueKind.String || descProp.GetString()!.Length > 400)
                return Results.Json(new { code = 400, description = "Must be under 400 characters." }, statusCode: 400);
            await Exec(db, "UPDATE dbo.applications SET description=@v WHERE id=@id;", ct, ("v", descProp.GetString()), ("id", appId));
        }
        if (body.TryGetProperty("bot_public", out var pub) && pub.ValueKind is JsonValueKind.True or JsonValueKind.False)
            await Exec(db, "UPDATE dbo.applications SET bot_public=@v WHERE id=@id;", ct, ("v", pub.GetBoolean()), ("id", appId));
        if (body.TryGetProperty("bot_require_code_grant", out var grant) && grant.ValueKind is JsonValueKind.True or JsonValueKind.False)
            await Exec(db, "UPDATE dbo.applications SET bot_require_code_grant=@v WHERE id=@id;", ct, ("v", grant.GetBoolean()), ("id", appId));
        if (body.TryGetProperty("icon", out var icon))
        {
            string? stored = null;
            if (icon.ValueKind == JsonValueKind.Null || (icon.ValueKind == JsonValueKind.String && icon.GetString() == "")) stored = null;
            else if (icon.ValueKind == JsonValueKind.String && icon.GetString()!.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            {
                try { stored = await AccountEndpoints.SaveGuildImage(http, "app-icons", appId, icon, ct); }
                catch (Exception) { return Error(400, 50035, "Invalid Form Body"); }
            }
            else if (icon.ValueKind == JsonValueKind.String) stored = icon.GetString();
            else return Error(400, 50035, "Invalid Form Body");
            await Exec(db, "UPDATE dbo.applications SET icon=@v WHERE id=@id;", ct, ("v", (object?)stored ?? DBNull.Value), ("id", appId));
        }
        var app = await AppRow(db, appId, ct);
        return Results.Json(app is null ? null : await ProjectApp(db, app, ct));
    }

    private static async Task<IResult> AppDelete(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!TryId(http, "applicationId", out var appId)) return Error(404, 10002, "Unknown Application");
        await Body(http);
        await using var db = await database.OpenAsync(ct);
        var (owned, app) = await AppOwned(db, appId, CallerId(http), ct);
        if (!owned) return Error(404, 10002, "Unknown Application");
        long? bot = app!.TryGetValue("bot_user_id", out var b) && b is string text && long.TryParse(text, out var parsed) ? parsed : null;
        if (bot is long botId)
        {
            await Exec(db, "DELETE FROM dbo.members WHERE id=@bot; UPDATE dbo.guilds SET member_count=CASE WHEN member_count>0 THEN member_count-1 ELSE 0 END WHERE id IN (SELECT guild_id FROM dbo.members WHERE id=@bot);", ct, ("bot", botId));
            await Exec(db, "DELETE FROM dbo.sessions WHERE user_id=@bot; UPDATE dbo.users SET deleted=1,username=N'Deleted User',discriminator=N'0000',avatar=NULL,banner=NULL,bio=N'' WHERE id=@bot;", ct, ("bot", botId));
        }
        await Exec(db, """
            DELETE dbo.oauth2_tokens WHERE application_id=@id;
            DELETE dbo.oauth2_authorization_codes WHERE application_id=@id;
            DELETE FROM dbo.application_authorizations WHERE application_id=@id;
            DELETE FROM dbo.application_commands WHERE application_id=@id;
            DELETE FROM dbo.applications WHERE id=@id;
            """, ct, ("id", appId));
        return Results.NoContent();
    }

    private static async Task<IResult> AppCreateBot(HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        if (!TryId(http, "applicationId", out var appId)) return Error(404, 10002, "Unknown Application");
        await Body(http);
        var caller = CallerId(http);
        await using var db = await database.OpenAsync(ct);
        var (owned, app) = await AppOwned(db, appId, caller, ct);
        if (!owned) return Error(404, 10002, "Unknown Application");
        if (app!.TryGetValue("bot_user_id", out var existing) && existing is not null)
            return Results.Json(new { code = 400, message = "This application has already been turned into a bot" }, statusCode: 400);
        var name = app["name"] as string ?? "Bot";
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var settingsIndex = await ScalarTx(db, tx, "INSERT INTO dbo.user_settings (locale,theme,status) OUTPUT inserted.[index] VALUES (N'en-US',N'dark',N'online');", ct);
        var tag = await BotDiscriminator(db, tx, name, appId, ct);
        var rights = await DefaultRights(db, tx, ct);
        await using (var cmd = AccountSql.Command(db, """
            DECLARE @now datetime2=SYSUTCDATETIME();
            INSERT INTO dbo.users (id,username,discriminator,data,fingerprints,settings_index,created_at,premium_since,rights,premium,premium_type,verified,
              desktop,mobile,bot,bio,system,nsfw_allowed,mfa_enabled,webauthn_enabled,disabled,deleted,flags,public_flags,purchased_flags,premium_usage_flags)
            VALUES (@id,@name,@tag,(SELECT CONVERT(varchar(33),@now,126)+'Z' AS valid_tokens_since FOR JSON PATH,WITHOUT_ARRAY_WRAPPER),
              N'[]',@settings,@now,@now,@rights,1,2,1,0,0,1,N'',0,1,0,0,0,0,0,0,0,0);
            UPDATE dbo.applications SET bot_user_id=@id WHERE id=@id AND bot_user_id IS NULL;
            """, tx, ("id", appId), ("name", name), ("tag", tag), ("settings", settingsIndex), ("rights", rights)))
            await cmd.ExecuteNonQueryAsync(ct);
        var sessions = http.RequestServices.GetRequiredService<SpacebarSessions>();
        var token = await sessions.IssueAsync(db, tx, appId, http.Connection.RemoteIpAddress?.ToString(), ct);
        await tx.CommitAsync(ct);
        try { await GuildEndpoints.AutoJoinRegisteredAsync(http, appId, true, http.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping); }
        catch (Exception) { /* bot creation already committed; auto-join is best-effort */ }
        return Results.Json(new { token });
    }

    private static async Task<object?> ScalarTx(SqlConnection db, SqlTransaction tx, string sql, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, sql, tx);
        return await cmd.ExecuteScalarAsync(ct);
    }

    private static async Task<string> BotDiscriminator(SqlConnection db, SqlTransaction? tx, string name, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT discriminator FROM dbo.users WITH (UPDLOCK) WHERE username=@name AND id<>@id;", tx, ("name", name), ("id", id));
        var used = new HashSet<string>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) used.Add(reader.GetString(0));
        var start = RandomNumberGenerator.GetInt32(9999);
        for (var i = 0; i < 9999; i++)
        {
            var tag = (1 + (i + start) % 9999).ToString("D4", CultureInfo.InvariantCulture);
            if (!used.Contains(tag)) return tag;
        }
        return "0001";
    }

    private static async Task<long> DefaultRights(SqlConnection db, SqlTransaction? tx, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT [value] FROM dbo.config WHERE [key]=N'register_defaultRights';", tx);
        if (await cmd.ExecuteScalarAsync(ct) is string json)
        {
            try
            {
                var value = JsonSerializer.Deserialize<JsonElement>(json);
                if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out var parsed)) return parsed;
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
            }
            catch (JsonException) { }
        }
        return 875069521787904L;
    }

    // ------------------------------------------------------------------ single-click auth

    private static string RandomLogin(int length)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        return RandomNumberGenerator.GetString(alphabet, length);
    }

    private static string Sha256Hex(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static async Task<IResult> SingleClickRegister(HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, SpacebarSessions sessions, CancellationToken ct)
    {
        await Body(http);
        string[] first = ["pumpkin", "warrior", "alligator", "shadow", "iron", "swift", "brave", "frost", "neon", "cosmic"];
        string[] second = ["slayer", "hunter", "knight", "diver", "spirit", "beast", "pilot", "ghost", "rebel", "seeker"];
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        string username = "";
        for (var tries = 0; tries < 20; tries++)
        {
            username = $"{first[RandomNumberGenerator.GetInt32(first.Length)]}_{second[RandomNumberGenerator.GetInt32(second.Length)]}_{RandomNumberGenerator.GetInt32(10, 9999)}";
            await using var probe = AccountSql.Command(db, "SELECT 1 FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE bot=0 AND LOWER(username)=LOWER(@name);", tx, ("name", username));
            if (await probe.ExecuteScalarAsync(ct) is null) break;
            if (tries == 19) return Error(400, 50035, "Invalid Form Body");
        }
        var login = RandomLogin(50);
        var loginHash = Sha256Hex(login);
        var id = snowflakes.Next();
        var settingsIndex = await ScalarTx(db, tx, "INSERT INTO dbo.user_settings (locale,theme,status) OUTPUT inserted.[index] VALUES (N'en-US',N'dark',N'online');", ct);
        var rights = await DefaultRights(db, tx, ct);
        var unknownPasswordHash = BCrypt.Net.BCrypt.HashPassword(RandomLogin(40), 12);
        var email = $"{username}@email.oldcord";
        var data = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["hash"] = unknownPasswordHash,
            ["single_click_login_hash"] = loginHash,
            ["valid_tokens_since"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        });
        await using (var cmd = AccountSql.Command(db, """
            DECLARE @now datetime2=SYSUTCDATETIME();
            INSERT INTO dbo.users (id,username,discriminator,email,data,fingerprints,settings_index,created_at,premium_since,rights,premium,premium_type,verified,
              desktop,mobile,bot,bio,system,nsfw_allowed,mfa_enabled,webauthn_enabled,disabled,deleted,flags,public_flags,purchased_flags,premium_usage_flags)
            VALUES (@id,@name,N'0',@email,@data,N'[]',@settings,@now,@now,@rights,0,0,1,0,0,0,N'',0,1,0,0,0,0,0,0,0,0);
            """, tx, ("id", id), ("name", username), ("email", email), ("data", data), ("settings", settingsIndex), ("rights", rights)))
            await cmd.ExecuteNonQueryAsync(ct);
        var token = await sessions.IssueAsync(db, tx, id, http.Connection.RemoteIpAddress?.ToString(), ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { token, login });
    }

    private static async Task<IResult> SingleClickLogin(HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, CancellationToken ct)
    {
        var body = await Body(http);
        var login = Text(body, "login", 2048);
        if (string.IsNullOrWhiteSpace(login))
            return Results.Json(new { code = 400, login = "This field is required" }, statusCode: 400);
        await using var db = await database.OpenAsync(ct);
        long id;
        await using (var cmd = AccountSql.Command(db,
            "SELECT TOP (1) id FROM dbo.users WHERE JSON_VALUE(data,'$.single_click_login_hash')=@hash AND disabled=0 AND deleted=0;", null, ("hash", Sha256Hex(login))))
        {
            var value = await cmd.ExecuteScalarAsync(ct);
            if (value is null) return Results.Json(new { code = 400, login = "Login is invalid." }, statusCode: 400);
            id = Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        var token = await sessions.IssueAsync(db, tx, id, http.Connection.RemoteIpAddress?.ToString(), ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { token });
    }

    // ------------------------------------------------------------------ connections callback

    private static async Task<IResult> ConnectionCallback(HttpContext http, CancellationToken ct)
    {
        // server/api/connections.ts GET /:platform/callback: a pending authorize capture is
        // required (401 without one). This port keeps no pending capture store; the caller is
        // resolved from ?token= (the captured authorize token) or the session header, and the
        // Twitch code exchange is not configured here, so a resolved caller still gets the
        // oldcord 400 fallbacks. unverified: no live Twitch OAuth exchange is exercised.
        var platform = http.Request.RouteValues["platform"]?.ToString() ?? "";
        var token = http.Request.Query["token"].ToString();
        if (string.IsNullOrEmpty(token)) token = http.Request.Headers.Authorization.ToString();
        var user = await http.RequestServices.GetRequiredService<SpacebarSessions>().FindUserAsync(token, ct);
        if (user is null) return Error(401, 40001, "Unauthorized");
        if (!string.Equals(platform, "twitch", StringComparison.OrdinalIgnoreCase))
            return Results.Json(new { code = 400, message = "Unsupported platform" }, statusCode: 400);
        return Results.Json(new { code = 400, message = "Something went wrong while connecting your account. Try again later." }, statusCode: 400);
    }

    // ------------------------------------------------------------------ gitea webhook

    private static async Task<IResult> GiteaWebhook(HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(http.Request.Headers["X-Gitea-Event"].ToString()))
            return Results.NoContent();
        if (!TryId(http, "webhookId", out var webhookId)) return Error(404, 10015, "Unknown Webhook");
        var token = http.Request.RouteValues["token"]?.ToString() ?? "";
        var body = await Body(http);
        await using var db = await database.OpenAsync(ct);
        long channelId;
        long? guildId;
        string? storedToken;
        int webhookType;
        await using (var cmd = AccountSql.Command(db,
            "SELECT type,token,channel_id,guild_id FROM dbo.webhooks WHERE id=@id;", null, ("id", webhookId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return Error(404, 10015, "Unknown Webhook");
            webhookType = reader.GetInt32(0);
            storedToken = reader.IsDBNull(1) ? null : reader.GetString(1);
            channelId = reader.GetInt64(2);
            guildId = reader.IsDBNull(3) ? null : reader.GetInt64(3);
        }
        if (storedToken is null || token.Length > 256 || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(storedToken), Encoding.UTF8.GetBytes(token)))
            return Error(401, 40001, "Unauthorized");
        if (webhookType != 1) return Error(403, 50001, "Missing Access");
        var content = "";
        var embeds = new List<JsonElement>();
        var tts = false;
        string? nonce = null;
        if (body.ValueKind == JsonValueKind.Object)
        {
            if (body.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String) content = c.GetString() ?? "";
            if (content.Length > 2000) content = content[..2000];
            if (body.TryGetProperty("tts", out var t) && t.ValueKind == JsonValueKind.True) tts = true;
            if (body.TryGetProperty("nonce", out var n) && n.ValueKind is JsonValueKind.String or JsonValueKind.Number) nonce = n.ToString();
            if (body.TryGetProperty("embeds", out var e) && e.ValueKind == JsonValueKind.Array)
                foreach (var embed in e.EnumerateArray().Take(10))
                {
                    if (embed.ValueKind != JsonValueKind.Object) return Error(400, 50035, "Invalid Form Body");
                    embeds.Add(embed.Clone());
                }
        }
        if (string.IsNullOrWhiteSpace(content) && embeds.Count == 0)
            return Error(400, 50006, "Cannot send an empty message");
        var messageId = snowflakes.Next();
        var embedsJson = JsonSerializer.Serialize(embeds.Select(e =>
        {
            var obj = new Dictionary<string, object?>();
            foreach (var prop in e.EnumerateObject()) obj[prop.Name] = prop.Value.Clone();
            obj.TryAdd("type", JsonSerializer.SerializeToElement("rich"));
            return obj;
        }).ToList());
        await Exec(db, """
            IF NOT EXISTS(SELECT 1 FROM dbo.users WITH (UPDLOCK) WHERE id=@h)
                INSERT INTO dbo.users (id,username,discriminator,avatar,data,fingerprints,created_at,rights,premium,premium_type,verified,desktop,mobile,bot,bio,system,nsfw_allowed,mfa_enabled,webauthn_enabled,disabled,deleted,flags,public_flags,purchased_flags,premium_usage_flags)
                VALUES (@h,N'Gitea',N'0000',NULL,(SELECT CONVERT(varchar(33),SYSUTCDATETIME(),126)+'Z' AS valid_tokens_since FOR JSON PATH,WITHOUT_ARRAY_WRAPPER),N'[]',SYSUTCDATETIME(),0,0,0,1,0,0,1,N'',0,0,0,0,0,0,0,0,0,0);
            INSERT INTO dbo.messages (id,channel_id,guild_id,webhook_id,author_id,username,avatar,type,content,[timestamp],tts,mention_everyone,flags,embeds,components,nonce,reactions)
            VALUES (@id,@c,@g,@h,@h,N'Gitea',NULL,0,@text,SYSUTCDATETIME(),@tts,0,0,@embeds,N'[]',@nonce,N'[]');
            UPDATE dbo.channels SET last_message_id=CASE WHEN last_message_id>@id THEN last_message_id ELSE @id END WHERE id=@c;
            """, ct, ("id", messageId), ("h", webhookId), ("c", channelId), ("g", (object?)guildId ?? DBNull.Value),
                ("text", content), ("tts", tts), ("embeds", embedsJson), ("nonce", (object?)nonce ?? DBNull.Value));
        var events = http.RequestServices.GetService<SpacebarEvents>();
        if (events is not null)
        {
            var payload = new
            {
                id = AccountSql.Id(messageId), channel_id = AccountSql.Id(channelId),
                guild_id = guildId is long g ? AccountSql.Id(g) : null, webhook_id = AccountSql.Id(webhookId),
                content, tts, mention_everyone = false, pinned = false, type = 0,
                embeds = JsonSerializer.Deserialize<JsonElement>(embedsJson),
                author = new { id = AccountSql.Id(webhookId), username = "Gitea", avatar = (string?)null, discriminator = "0000", bot = true },
                mentions = Array.Empty<object>(), mention_roles = Array.Empty<object>(), attachments = Array.Empty<object>(),
                timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            };
            var audience = new List<long>();
            if (guildId is long gid)
            {
                await using var cmd = AccountSql.Command(db, "SELECT id FROM dbo.members WHERE guild_id=@g;", null, ("g", gid));
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) audience.Add(reader.GetInt64(0));
            }
            else
            {
                await using var cmd = AccountSql.Command(db, "SELECT user_id FROM dbo.recipients WHERE channel_id=@c;", null, ("c", channelId));
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) audience.Add(reader.GetInt64(0));
            }
            foreach (var user in audience.Distinct()) events.PublishToUser(user, "MESSAGE_CREATE", payload);
        }
        return Results.NoContent();
    }

    // ------------------------------------------------------------------ legacy admin

    private static long PrivilegeOf(long rights, bool hasRole)
    {
        if ((rights & AdminAccess.Operator) != 0 || (rights & AdminAccess.ManageStaff) != 0) return 4;
        if ((rights & AdminAccess.ManageUsers) != 0 || (rights & AdminAccess.ModerateUsers) != 0) return 3;
        if ((rights & AdminAccess.ManageMessages) != 0) return 2;
        if ((rights & AdminAccess.StaffRights) != 0 || hasRole) return 1;
        return 0;
    }

    private static long RightsForPrivilege(int privilege) => privilege switch
    {
        1 => AdminAccess.ViewUsers,
        2 => AdminAccess.ManageMessages | AdminAccess.ViewUsers | AdminAccess.ViewModeration,
        3 => AdminAccess.ManageUsers | AdminAccess.ManageMessages | AdminAccess.ViewUsers | AdminAccess.ModerateUsers | AdminAccess.ViewModeration | AdminAccess.SupportUsers,
        _ => 0,
    };

    private static async Task<bool> IsStaffUser(SqlConnection db, long id, CancellationToken ct)
    {
        var value = await Scalar(db, """
            SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.users WHERE id=@id AND (rights & @mask)<>0)
                        OR EXISTS(SELECT 1 FROM dbo.staff_role_members WHERE user_id=@id) THEN 1 ELSE 0 END;
            """, ct, ("id", id), ("mask", AdminAccess.StaffRights));
        return Convert.ToInt32(value, CultureInfo.InvariantCulture) == 1;
    }

    private static async Task<List<object>> AuditEntriesFor(SqlConnection db, long actorId, CancellationToken ct)
    {
        var entries = new List<object>();
        await using var cmd = AccountSql.Command(db,
            "SELECT id,action,target_id,options,created_at FROM dbo.staff_audit_log WHERE actor_id=@u ORDER BY id;", null, ("u", actorId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            entries.Add(AuditEntry(reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), AccountSql.Utc(reader.GetValue(4)).UtcDateTime));
        }
        return entries;
    }

    private static Dictionary<string, object?> AuditEntry(long id, string action, string? targetId, string? optionsJson, DateTime at)
    {
        string reasoning = "";
        var moderated = new Dictionary<string, object?> { ["id"] = targetId };
        if (!string.IsNullOrWhiteSpace(optionsJson))
        {
            try
            {
                var options = JsonSerializer.Deserialize<JsonElement>(optionsJson);
                if (options.ValueKind == JsonValueKind.Object)
                {
                    if (options.TryGetProperty("reasoning", out var r) && r.ValueKind == JsonValueKind.String) reasoning = r.GetString() ?? "";
                    if (options.TryGetProperty("moderated", out var m) && m.ValueKind == JsonValueKind.Object)
                    {
                        var dict = new Dictionary<string, object?>();
                        foreach (var prop in m.EnumerateObject()) dict[prop.Name] = prop.Value.Clone();
                        moderated = dict;
                    }
                }
            }
            catch (JsonException) { }
        }
        return new Dictionary<string, object?>
        {
            ["moderation_id"] = AccountSql.Id(id),
            ["timestamp"] = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            ["action"] = action,
            ["moderated"] = moderated,
            ["reasoning"] = reasoning,
        };
    }

    private static async Task<Dictionary<string, object?>> InsertAudit(SqlConnection db, long actor, long auditId, string action, string? targetId,
        string reasoning, Dictionary<string, object?> moderated, CancellationToken ct)
    {
        var options = JsonSerializer.Serialize(new Dictionary<string, object?> { ["reasoning"] = reasoning, ["moderated"] = moderated });
        await Exec(db, "INSERT INTO dbo.staff_audit_log (id,actor_id,action,area,action_type,target_id,options,changes) VALUES (@id,@actor,@action,N'oldcord_admin',0,@target,@options,N'[]');",
            ct, ("id", auditId), ("actor", actor), ("action", action),
            ("target", (object?)targetId ?? DBNull.Value), ("options", options));
        return AuditEntry(auditId, action, targetId, options, DateTime.UtcNow);
    }

    private static async Task<object> StaffObject(SqlConnection db, long userId, CancellationToken ct)
    {
        var row = await UserRow(db, userId, ct);
        var rights = row is not null && row.TryGetValue("rights", out var r) && r is long raw ? raw : 0;
        var hasRole = await Scalar(db, "SELECT 1 FROM dbo.staff_role_members WHERE user_id=@u;", ct, ("u", userId)) is not null;
        var privilege = PrivilegeOf(rights, hasRole);
        return new
        {
            id = row?["id"] ?? AccountSql.Id(userId),
            username = row?["username"],
            discriminator = row?["discriminator"],
            avatar = row?["avatar"],
            staff_details = new
            {
                privilege,
                audit_log = await AuditEntriesFor(db, userId, ct),
            },
        };
    }

    private static async Task<IResult> AdminMe(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var caller = CallerId(http);
        await using var db = await database.OpenAsync(ct);
        var row = await UserRow(db, caller, ct);
        var rights = row is not null && row.TryGetValue("rights", out var r) && r is long raw ? raw : 0;
        var hasRole = await Scalar(db, "SELECT 1 FROM dbo.staff_role_members WHERE user_id=@u;", ct, ("u", caller)) is not null;
        return Results.Json(new
        {
            id = row?["id"] ?? Caller(http),
            username = row?["username"],
            email = row?["email"],
            staff_details = new
            {
                privilege = PrivilegeOf(rights, hasRole),
                audit_log = await AuditEntriesFor(db, caller, ct),
            },
            needs_mfa = false,
        });
    }

    private static async Task<IResult> AdminBot(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!TryId(http, "userId", out var id)) return Error(404, 10002, "Unknown Application");
        await using var db = await database.OpenAsync(ct);
        var app = await AppRow(db, id, ct);
        if (app is null) return Error(404, 10002, "Unknown Application");
        var guilds = new List<object>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT g.id,g.name,g.icon FROM dbo.guilds g JOIN dbo.members m ON m.guild_id=g.id WHERE m.id=@u ORDER BY g.id;
            """, null, ("u", id)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                guilds.Add(new { id = AccountSql.Id(reader.GetInt64(0)), name = reader.GetString(1), icon = reader.IsDBNull(2) ? null : reader.GetString(2) });
        var projected = await ProjectApp(db, app, ct);
        projected["guilds"] = guilds;
        return Results.Json(projected);
    }

    private static Dictionary<string, object?> MessageRow(SqlDataReader reader)
    {
        var row = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var i = 0; i < reader.FieldCount; i++)
        {
            var name = reader.GetName(i);
            object? value = reader.IsDBNull(i) ? null : reader.GetValue(i);
            if (value is DateTime or DateTimeOffset) value = AccountSql.Utc(value);
            if (value is string json && name is "embeds" or "reactions" or "components" or "poll") value = JsonSerializer.Deserialize<JsonElement>(json);
            if (value is long raw && (name == "id" || name.EndsWith("_id", StringComparison.Ordinal))) value = AccountSql.Id(raw);
            row[name] = value;
        }
        return row;
    }

    private const string AdminMessageColumns = "id,channel_id,guild_id,author_id,webhook_id,type,content,[timestamp],edited_timestamp,tts,mention_everyone,flags,embeds,reactions,components,nonce";

    private static string? NormParam(string? value) =>
        string.IsNullOrEmpty(value) || value is "null" or "undefined" ? null : value;

    private static async Task<IResult> AdminMessages(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var q = http.Request.Query;
        var channelIdText = NormParam(q["channelId"].ToString());
        var messageIdText = NormParam(q["messageId"].ToString());
        var cdnLink = NormParam(q["cdnLink"].ToString());
        if (channelIdText is null && messageIdText is null && cdnLink is null)
            return Results.Json(new { code = 9000004, message = "Parameters are missing.", missing_params = new[] { "channelId", "messageId", "cdnLink" } }, statusCode: 400);
        await using var db = await database.OpenAsync(ct);
        long? messageId = long.TryParse(messageIdText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedMessage) ? parsedMessage : null;
        if (cdnLink is not null)
        {
            // unverified: attachments carry no url column in this snapshot; match by filename tail.
            var file = cdnLink.Split('/').LastOrDefault() ?? cdnLink;
            var found = await Scalar(db, "SELECT TOP (1) message_id FROM dbo.attachments WHERE filename=@f;", ct, ("f", file));
            if (found is not long foundId) return Error(404, 10008, "Unknown Message");
            messageId = foundId;
        }
        long? channelId = long.TryParse(channelIdText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedChannel) ? parsedChannel : null;
        Dictionary<string, object?>? target = null;
        if (messageId is long wanted)
        {
            await using var cmd = AccountSql.Command(db, $"SELECT {AdminMessageColumns} FROM dbo.messages WHERE id=@id;", null, ("id", wanted));
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return Error(404, 10008, "Unknown Message");
            target = MessageRow(reader);
            if (channelId is null && target.TryGetValue("channel_id", out var ch) && ch is string chText && long.TryParse(chText, out var chId)) channelId = chId;
        }
        if (channelId is null)
            return Results.Json(new { code = 9000004, message = "Parameters are missing.", missing_param = "channelId" }, statusCode: 400);
        if (await Scalar(db, "SELECT 1 FROM dbo.channels WHERE id=@c;", ct, ("c", channelId.Value)) is null)
            return Error(404, 10003, "Unknown Channel");
        var messages = new List<Dictionary<string, object?>>();
        async Task Load(string sql, params (string, object?)[] parameters)
        {
            await using var cmd = AccountSql.Command(db, sql, null, parameters);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) messages.Add(MessageRow(reader));
        }
        if (messageId is long around)
        {
            await Load($"SELECT {AdminMessageColumns} FROM dbo.messages WHERE channel_id=@c AND id<@id ORDER BY id DESC OFFSET 0 ROWS FETCH NEXT 25 ROWS ONLY;", ("c", channelId.Value), ("id", around));
            await Load($"SELECT {AdminMessageColumns} FROM dbo.messages WHERE channel_id=@c AND id>@id ORDER BY id ASC OFFSET 0 ROWS FETCH NEXT 25 ROWS ONLY;", ("c", channelId.Value), ("id", around));
        }
        else
        {
            await Load($"SELECT {AdminMessageColumns} FROM (SELECT TOP (25) * FROM dbo.messages WHERE channel_id=@c ORDER BY id DESC) recent ORDER BY id ASC;", ("c", channelId.Value));
        }
        if (target is not null && !messages.Any(m => m.TryGetValue("id", out var i) && target.TryGetValue("id", out var ti) && Equals(i, ti))) messages.Add(target);
        messages.Sort((a, b) => long.Parse((string)a["id"]!, CultureInfo.InvariantCulture).CompareTo(long.Parse((string)b["id"]!, CultureInfo.InvariantCulture)));
        return Results.Json(messages);
    }

    private static async Task<IResult> AdminDeleteMessage(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!TryId(http, "messageId", out var messageId)) return Error(404, 10008, "Unknown Message");
        await using var db = await database.OpenAsync(ct);
        long? guildId = null;
        long? channelId = null;
        await using (var cmd = AccountSql.Command(db, "SELECT guild_id,channel_id FROM dbo.messages WHERE id=@id;", null, ("id", messageId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return Error(404, 10008, "Unknown Message");
            guildId = reader.IsDBNull(0) ? null : reader.GetInt64(0);
            channelId = reader.IsDBNull(1) ? null : reader.GetInt64(1);
        }
        await Exec(db, "DELETE FROM dbo.attachments WHERE message_id=@id; DELETE FROM dbo.messages WHERE id=@id;", ct, ("id", messageId));
        if (channelId is long channel)
            await Exec(db, "UPDATE dbo.channels SET last_message_id=(SELECT MAX(id) FROM dbo.messages WHERE channel_id=@c) WHERE id=@c;", ct, ("c", channel));
        var events = http.RequestServices.GetService<SpacebarEvents>();
        if (events is not null && guildId is long gid)
        {
            await using var cmd = AccountSql.Command(db, "SELECT id FROM dbo.members WHERE guild_id=@g;", null, ("g", gid));
            var members = new List<long>();
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) members.Add(reader.GetInt64(0));
            var payload = new { id = AccountSql.Id(messageId), channel_id = channelId is long c ? AccountSql.Id(c) : null, guild_id = AccountSql.Id(gid) };
            foreach (var member in members) events.PublishToUser(member, "MESSAGE_DELETE", payload);
        }
        return Results.NoContent();
    }

    private static async Task<IResult> AdminStaffList(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var ids = new List<long>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT id FROM dbo.users WHERE (rights & @mask)<>0
            UNION SELECT user_id FROM dbo.staff_role_members ORDER BY 1;
            """, null, ("mask", AdminAccess.StaffRights)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) ids.Add(reader.GetInt64(0));
        var staff = new List<object>();
        foreach (var id in ids.Distinct()) staff.Add(await StaffObject(db, id, ct));
        return Results.Json(staff);
    }

    private static async Task<IResult> AdminStaffCreate(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var body = await Body(http);
        var userText = Text(body, "user_id", 24);
        if (!long.TryParse(userText, NumberStyles.None, CultureInfo.InvariantCulture, out var userId))
            return Results.Json(new { code = 400, user_id = "Invalid user ID." }, statusCode: 400);
        int? privilege = null;
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("privilege", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var pv)) privilege = pv;
        if (privilege is null or < 1 or > 3)
            return Results.Json(new { code = 9000003, message = "Invalid Privilege" }, statusCode: 400);
        await using var db = await database.OpenAsync(ct);
        if (await UserRow(db, userId, ct) is null) return Error(404, 10013, "Unknown User");
        if (await IsStaffUser(db, userId, ct))
            return Results.Json(new { code = 400, message = "This user is already staff." }, statusCode: 400);
        await Exec(db, "UPDATE dbo.users SET rights=rights|@rights WHERE id=@u;", ct, ("rights", RightsForPrivilege(privilege.Value)), ("u", userId));
        return Results.Json(await StaffObject(db, userId, ct));
    }

    private static async Task<IResult> AdminStaffUpdate(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!TryId(http, "userId", out var userId)) return Error(404, 10013, "Unknown User");
        var body = await Body(http);
        int? privilege = null;
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("privilege", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var pv)) privilege = pv;
        if (privilege is null or < 1 or > 3)
            return Results.Json(new { code = 9000003, message = "Invalid Privilege" }, statusCode: 400);
        await using var db = await database.OpenAsync(ct);
        if (userId == CallerId(http) || !await IsStaffUser(db, userId, ct)) return Error(404, 10013, "Unknown User");
        await Exec(db, "UPDATE dbo.users SET rights=(rights & ~@mask)|@rights WHERE id=@u;", ct,
            ("mask", AdminAccess.StaffRights), ("rights", RightsForPrivilege(privilege.Value)), ("u", userId));
        return Results.Json(await StaffObject(db, userId, ct));
    }

    private static async Task<IResult> AdminStaffDelete(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!TryId(http, "userId", out var userId)) return Error(404, 10013, "Unknown User");
        await using var db = await database.OpenAsync(ct);
        if (userId == CallerId(http) || !await IsStaffUser(db, userId, ct)) return Error(404, 10013, "Unknown User");
        await Exec(db, "UPDATE dbo.users SET rights=rights & ~@mask WHERE id=@u; DELETE FROM dbo.staff_role_members WHERE user_id=@u;", ct,
            ("mask", AdminAccess.StaffRights), ("u", userId));
        return Results.NoContent();
    }

    private static async Task<IResult> AdminStaffClearAudit(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!TryId(http, "userId", out var userId)) return Error(404, 10013, "Unknown User");
        await using var db = await database.OpenAsync(ct);
        if (userId == CallerId(http) || !await IsStaffUser(db, userId, ct)) return Error(404, 10013, "Unknown User");
        await Exec(db, "DELETE FROM dbo.staff_audit_log WHERE actor_id=@u;", ct, ("u", userId));
        return Results.NoContent();
    }

    private static async Task<IResult> AdminStaffAuditLogs(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var entries = new List<object>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT a.id,a.action,a.target_id,a.options,a.created_at,a.actor_id,u.username,u.discriminator
            FROM dbo.staff_audit_log a LEFT JOIN dbo.users u ON u.id=a.actor_id ORDER BY a.id DESC;
            """, null))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var entry = AuditEntry(reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), AccountSql.Utc(reader.GetValue(4)).UtcDateTime);
                entry["actioned_by"] = new { id = AccountSql.Id(reader.GetInt64(5)), username = reader.IsDBNull(6) ? null : reader.GetString(6), discriminator = reader.IsDBNull(7) ? null : reader.GetString(7) };
                entries.Add(entry);
            }
        }
        return Results.Json(entries);
    }

    private static async Task<IResult> AdminSettingsPost(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var body = await Body(http);
        if (body.ValueKind != JsonValueKind.Object) return Error(400, 50035, "Invalid Form Body");
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        async Task Write(string key, string json)
        {
            await using var cmd = AccountSql.Command(db, """
                MERGE dbo.config AS t USING (SELECT @key AS [key]) AS s ON t.[key]=s.[key]
                WHEN MATCHED THEN UPDATE SET [value]=@value
                WHEN NOT MATCHED THEN INSERT ([key],[value]) VALUES (@key,@value);
                """, tx, ("key", key), ("value", json));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        string[] sections = ["general", "register", "login", "defaults", "passwordReset", "security"];
        // Modern nested shape (AdminUsersAndConfig PatchSettings): map the known fields onto
        // dbo.config keys.
        async Task Str(string section, string field, string key)
        {
            if (!body.TryGetProperty(section, out var s) || s.ValueKind != JsonValueKind.Object || !s.TryGetProperty(field, out var v)) return;
            if (v.ValueKind == JsonValueKind.String) await Write(key, JsonSerializer.Serialize(v.GetString()!.Trim().Length == 0 ? null : v.GetString()!.Trim()));
            else if (v.ValueKind == JsonValueKind.Null) await Write(key, "null");
        }
        async Task Bool(string section, string field, string key)
        {
            if (body.TryGetProperty(section, out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty(field, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False)
                await Write(key, v.GetBoolean() ? "true" : "false");
        }
        async Task NestedBool(string section, string nested, string field, string key)
        {
            if (body.TryGetProperty(section, out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty(nested, out var n) && n.ValueKind == JsonValueKind.Object &&
                n.TryGetProperty(field, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False)
                await Write(key, v.GetBoolean() ? "true" : "false");
        }
        var hasSections = sections.Any(s => body.TryGetProperty(s, out var v) && v.ValueKind == JsonValueKind.Object);
        if (hasSections)
        {
            await Str("general", "instanceName", "general_instanceName");
            await Str("general", "instanceDescription", "general_instanceDescription");
            await Str("general", "frontPage", "general_frontPage");
            await Str("general", "tosPage", "general_tosPage");
            await Str("general", "privacyPage", "general_privacyPage");
            await Str("general", "guidelinesPage", "general_guidelinesPage");
            await Str("general", "correspondenceEmail", "general_correspondenceEmail");
            await Bool("register", "disabled", "register_disabled");
            await Bool("register", "allowNewRegistration", "register_allowNewRegistration");
            await Bool("register", "requireInvite", "register_requireInvite");
            await Bool("register", "guestsRequireInvite", "register_guestsRequireInvite");
            await Bool("register", "allowMultipleAccounts", "register_allowMultipleAccounts");
            await NestedBool("register", "email", "required", "register_email_required");
            await NestedBool("register", "dateOfBirth", "required", "register_dateOfBirth_required");
            await NestedBool("register", "password", "required", "register_password_required");
            await Bool("login", "requireCaptcha", "login_requireCaptcha");
            await Bool("login", "requireVerification", "login_requireVerification");
            await NestedBool("defaults", "user", "verified", "defaults_user_verified");
            await Bool("passwordReset", "requireCaptcha", "passwordReset_requireCaptcha");
            await Bool("security", "statsWorldReadable", "security_statsWorldReadable");
        }
        // Oldcord flat shape: merge each remaining top-level key as its own dbo.config row
        // (unverified: oldcord writes config.json instance keys, which have no 1:1 key here).
        foreach (var prop in body.EnumerateObject())
        {
            if (hasSections && sections.Contains(prop.Name)) continue;
            if (prop.Name.Length is < 1 or > 128 || prop.Name.Contains(' ')) continue;
            await Write(prop.Name, prop.Value.GetRawText());
        }
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> AdminModerateDisable(HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        if (!TryId(http, "userId", out var userId)) return Error(404, 10013, "Unknown User");
        var body = await Body(http);
        var untilRaw = Text(body, "disabled_until", 128)?.Trim();
        var internalReason = Text(body, "internal_reason", 500)?.Trim();
        var disabledReason = Text(body, "disabled_reason", 500)?.Trim() ?? internalReason;
        var caller = CallerId(http);
        await using var db = await database.OpenAsync(ct);
        var target = await UserRow(db, userId, ct);
        if (target is null) return Error(404, 10013, "Unknown User");
        var isBot = target.TryGetValue("bot", out var b) && b is true;
        if (userId == caller || await IsStaffUser(db, userId, ct))
            return isBot ? Error(404, 10500, "Unknown Bot") : Error(404, 10013, "Unknown User");
        if (string.IsNullOrEmpty(untilRaw))
            return Results.Json(new { code = 50035, message = "Invalid Form Body", missing_field = "disabled_until" }, statusCode: 400);
        if (string.IsNullOrEmpty(internalReason))
            return Results.Json(new { code = 50035, message = "Invalid Form Body", missing_field = "internal_reason" }, statusCode: 400);
        var untilForever = string.Equals(untilRaw, "FOREVER", StringComparison.OrdinalIgnoreCase);
        if (!untilForever && (!DateTimeOffset.TryParse(untilRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var untilDate) || untilDate <= DateTimeOffset.UtcNow))
            return Error(400, 50035, "Invalid Form Body");
        if (target.TryGetValue("disabled", out var d) && d is true)
            return isBot ? Error(403, 20500, "This bot is disabled") : Error(403, 20013, "This account is disabled");
        const long disabledFlag = 1L << 18;
        await Exec(db, """
            UPDATE dbo.users SET disabled=1,flags=flags|@flag,
              data=JSON_MODIFY(JSON_MODIFY(data,'$.disabled_until',@until),'$.disabled_reason',@reason)
            WHERE id=@id;
            DELETE FROM dbo.sessions WHERE user_id=@id;
            """, ct, ("flag", disabledFlag), ("until", untilForever ? "FOREVER" : untilRaw), ("reason", (object?)disabledReason ?? DBNull.Value), ("id", userId));
        var moderated = new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(userId),
            ["until_forever"] = untilForever,
            ["until_when"] = untilForever ? "FOREVER" : untilRaw,
        };
        var entry = await InsertAudit(db, caller, snowflakes.Next(), "disable_user", AccountSql.Id(userId), internalReason, moderated, ct);
        http.RequestServices.GetService<SpacebarEvents>()?.PublishToUser(userId, "USER_UPDATE", new { id = AccountSql.Id(userId) });
        return Results.Json(entry);
    }

    private static async Task<IResult> AdminModerateDelete(HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        if (!TryId(http, "userId", out var userId)) return Error(404, 10013, "Unknown User");
        var body = await Body(http);
        var internalReason = Text(body, "internal_reason", 500)?.Trim();
        if (string.IsNullOrEmpty(internalReason))
            return Results.Json(new { code = 50035, message = "Invalid Form Body", missing_field = "internal_reason" }, statusCode: 400);
        var caller = CallerId(http);
        await using var db = await database.OpenAsync(ct);
        var target = await UserRow(db, userId, ct);
        if (target is null) return Error(404, 10013, "Unknown User");
        var isBot = target.TryGetValue("bot", out var b) && b is true;
        if (userId == caller || await IsStaffUser(db, userId, ct))
            return isBot ? Error(404, 10500, "Unknown Bot") : Error(404, 10013, "Unknown User");
        var deletionBody = JsonSerializer.SerializeToElement(new { reason = internalReason });
        var result = await AccountEndpoints.AdminDeleteAccount(userId, deletionBody, http, database, snowflakes, ct);
        if (result is not IStatusCodeHttpResult { StatusCode: 204 }) return result;
        if (isBot) return Results.NoContent();
        var moderated = new Dictionary<string, object?> { ["id"] = AccountSql.Id(userId) };
        var entry = await InsertAudit(db, caller, snowflakes.Next(), "delete_user", AccountSql.Id(userId), internalReason, moderated, ct);
        return Results.Json(entry);
    }
}