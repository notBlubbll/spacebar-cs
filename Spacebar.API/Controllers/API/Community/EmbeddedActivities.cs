// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac3 src/api/activities and src/database/voice/ActivityInstances.ts.
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    private const int EmbeddedFlag = 1 << 17, EmbeddedReleased = 1 << 1;
    private const ulong UseEmbeddedActivities = 1UL << 39;

    public static void MapEmbeddedActivities(this WebApplication app)
    {
        void Map(string method, string path, Func<Request, Task<IResult>> handler) =>
            app.MapMethods(path, [method], (Func<HttpContext, Task<IResult>>)(http => Run(http, handler)));

        Map("GET", "/api/activities/shelf", ActivityShelf);
        Map("GET", "/api/guilds/{guildId:long}/embedded-applications", GuildEmbeddedApplications);
        Map("POST", "/api/activities/{channelId:long}/{appId:long}", r => LaunchActivity(r, r.Id("channelId")));
        Map("POST", "/api/activities/applications/{appId:long}/activity-instances/{instanceId}/join", JoinActivityInstance);
        Map("POST", App + "/activities/{locationId}/instances/{instanceId}/leave", LeaveActivityInstance);
        Map("GET", "/api/activities/{appId:long}/test-mode", DocGapTestMode);
        Map("GET", "/api/activities/{appId:long}/instances/{channelId:long}", DocGapActivityInstances);
    }

    private static async Task<IResult> ActivityShelf(Request r)
    {
        // activities/index.ts activityShelf: shelved activities plus the caller's developing
        // ones (owned, or an accepted tester). Testers see an unshelved app exactly like its owner.
        var rows = await r.Db.Rows("""
            SELECT e.application_id,e.config,e.shelf_rank,a.assets application_assets,e.assets activity_assets
            FROM dbo.embedded_activities e
            JOIN dbo.applications a ON a.id=e.application_id
            WHERE (a.flags & @embedded)<>0 AND (e.on_shelf=1 OR a.owner_id=@u
                OR EXISTS (SELECT 1 FROM dbo.application_testers t WHERE t.application_id=a.id AND t.user_id=@u AND t.state=2))
            ORDER BY e.on_shelf DESC,e.shelf_rank,e.application_id
            """, ("embedded", EmbeddedFlag), ("u", r.User));
        var activities = new List<GuildRow>();
        var applications = new List<GuildRow>();
        var assets = new Dictionary<string, object[]>();
        foreach (var row in rows)
        {
            var id = row.Id("application_id");
            var app = await FindApp(r, id);
            var config = await ShelfActivityConfig(r, row, id);
            var projection = PublicProjection(app);
            projection["type"] = null;
            projection["description"] ??= "";
            projection["summary"] ??= "";
            projection["tags"] ??= Array.Empty<string>();
            projection["bot_require_code_grant"] = app["bot_require_code_grant"];
            projection["install_params"] ??= new { scopes = new[] { "bot", "applications.commands" }, permissions = "0" };
            projection["integration_types_config"] = new Dictionary<string, object> {
                ["0"] = new { oauth2_install_params = projection["install_params"] },
                ["1"] = new { oauth2_install_params = new { scopes = new[] { "applications.commands" }, permissions = "0" } }
            };
            foreach (string field in new[] { "guild_id", "custom_install_url", "cover_image", "terms_of_service_url", "privacy_policy_url" })
                if (app[field] != null) projection[field] = app[field]; else projection.Remove(field);
            projection["is_monetized"] = projection["is_verified"] = projection["storefront_available"] = false;
            projection["is_discoverable"] = app.Int("discoverability_state") is 3 or 4;
            if (await PublicUser(r, app["bot_user_id"]) is { } bot) projection["bot"] = bot;
            projection["embedded_activity_config"] = config;
            projection["embedded_surfaces"] = new[] { 0 };
            applications.Add(projection);
            activities.Add(config);
            // discord-oss withAssets(): application assets first, then the activity's own assets.
            assets[Snow(id)] = AssetList(row["application_assets"]).Concat(AssetList(row["activity_assets"])).ToArray();
        }
        return Results.Json(new { activities, applications, assets });
    }

    private static IEnumerable<object> AssetList(object? raw)
    {
        if (raw is not string json || json.Length == 0) return [];
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray().Select(asset => (object)asset.Clone()).ToArray()
                : [];
        }
        catch (JsonException) { return []; }
    }

    // discord-oss src/api/routes/guilds/#guild_id/embedded-applications.ts + src/api/activities/appChannels.ts:
    // the surface=1 (app channel) picker list behind MANAGE_CHANNELS. Only an application whose bot is
    // installed in this guild and which exposes a published embedded activity can own a GUILD_APP
    // channel (GuildEndpoints.AssertAppChannelActivity), so exactly those applications are listed; each
    // item carries the public application projection with both supported surfaces and a supported status.
    private static async Task<IResult> GuildEmbeddedApplications(Request r)
    {
        long gid = r.Id("guildId");
        await r.Guild.Authority(gid, GuildPerm.Channels);
        var query = r.Http.Request.Query;
        // discord-oss embedded-applications.ts: channel_id is validated BEFORE the surface
        // short-circuit -- a channel from another guild or a channel the caller cannot see fails
        // (UNKNOWN_CHANNEL / missing VIEW_CHANNEL) even when the surface itself would list nothing.
        // surface === "1" is an exact string compare upstream, so every other value -- including a
        // missing surface -- yields an empty list; a numeric parse would wrongly accept "01".
        if (query.ContainsKey("channel_id"))
        {
            long channelId = GuildInput.Id(query["channel_id"].ToString(), "channel_id");
            var channel = await ChannelAccess.ProbeAsync(r.Db, channelId, null) ?? throw GuildError.Channel();
            if (channel["guild_id"] == null || channel.Id("guild_id") != gid) throw GuildError.Channel();
            if ((await ChannelAccess.BitsAsync(r.Db, r.User, channelId) & GuildPerm.View) == 0) throw GuildError.Denied();
        }
        if (query["surface"].ToString() != "1")
            return Results.Json(new { items = Array.Empty<object>() });
        var rows = await r.Db.Rows("""
            SELECT a.id FROM dbo.applications a
            JOIN dbo.embedded_activities e ON e.application_id=a.id
            JOIN dbo.members m ON m.guild_id=@g AND m.id=a.bot_user_id
            WHERE (a.flags & @embedded)<>0 AND (e.on_shelf=1 OR (a.flags & @released)<>0)
            ORDER BY a.name,a.id
            """, ("g", gid), ("embedded", EmbeddedFlag), ("released", EmbeddedReleased));
        var items = new List<object>(rows.Count);
        foreach (var row in rows)
        {
            var projection = PublicProjection(await FindApp(r, row.Id()));
            projection["embedded_surfaces"] = new[] { 0, 1 };
            items.Add(new { application = projection, status = new { supported = true } });
        }
        return Results.Json(new { items });
    }

    private static async Task<GuildRow> ShelfActivityConfig(Request r, GuildRow activity, long id)
    {
        var platform = new { label_type = 0, label_from = (string?)null, label_until = (string?)null,
            release_phase = "global_launch", omit_badge_from_surfaces = Array.Empty<int>() };
        var config = new GuildRow {
            ["application_id"] = Snow(id), ["shelf_rank"] = activity.Int("shelf_rank"),
            ["legacy_responsive_aspect_ratio"] = false, ["premium_tier_requirement"] = null,
            ["free_period_starts_at"] = null, ["free_period_ends_at"] = null,
            ["client_platform_config"] = new { web = platform, android = platform, ios = platform },
            ["has_csp_exception"] = false, ["displays_advertisements"] = false,
            ["blocked_locales"] = Array.Empty<string>(), ["supported_locales"] = Array.Empty<string>()
        };
        void Overlay(JsonElement obj)
        {
            foreach (var p in obj.EnumerateObject()) config[p.Name] = p.Value;
        }
        Overlay(JsonSerializer.SerializeToElement(ActivityConfigShape(null)));
        Overlay(JsonSerializer.Deserialize<JsonElement>((string)activity["config"]!));
        // Explicit config edits made via ApplicationsExtra take precedence over 0021 defaults.
        if (await ActivityConfigRow(r, id) is { } edited) Overlay(JsonSerializer.SerializeToElement(ActivityConfigShape(edited)));
        return config;
    }

    private sealed record LiveActivity(long Id, long AppId, long ChannelId, long? GuildId)
    {
        internal static LiveActivity From(GuildRow row) => new(row.Id(), row.Id("application_id"), row.Id("channel_id"),
            row["guild_id"] == null ? null : row.Id("guild_id"));
        internal string LocationId => GuildId is long g ? $"gc-{Snow(g)}-{Snow(ChannelId)}" : $"pc-{Snow(ChannelId)}";
        internal string CompositeId => $"i-{Snow(Id)}-{LocationId}";
        internal object Location => GuildId is long g
            ? new { id = LocationId, kind = "gc", channel_id = Snow(ChannelId), guild_id = Snow(g) }
            : new { id = LocationId, kind = "pc", channel_id = Snow(ChannelId) };
    }

    private static async Task<LiveActivity?> FindLiveActivity(Request r)
    {
        var raw = r.Guild.Route("instanceId");
        if (raw.StartsWith("i-", StringComparison.Ordinal) && raw.IndexOf('-', 2) is int end && end > 2) raw = raw[2..end];
        if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out long id)) return null;
        var row = (await r.Db.Rows("SELECT id,application_id,channel_id,guild_id FROM dbo.activity_instances WITH (UPDLOCK) WHERE application_id=@app AND id=@id",
            ("app", r.Id("appId")), ("id", id))).SingleOrDefault();
        return row == null ? null : LiveActivity.From(row);
    }

    // Replacement handler for ApplicationsExtra's existing GET registration (no duplicate route).
    private static async Task<IResult> LookupLiveActivity(Request r)
    {
        var appId = r.Id("appId");
        // Native applications can have a distinct bot user id, unlike discord-oss.
        // EF twin of SELECT 1 FROM dbo.applications WHERE id=@id AND bot_user_id=@u (existence only).
        if (r.User != appId && !await EfCommunityReads.Bound(r.Connection, r.Transaction).Applications.AsNoTracking()
            .AnyAsync(a => a.Id == appId && a.BotUserId == r.User, r.Ct))
            throw GuildError.NotMember();
        var instance = await FindLiveActivity(r) ?? throw new GuildError(404, 10070, "Unknown activity instance");
        var rows = await ActivityParticipants(r, instance.Id);
        return Results.Json(new { application_id = Snow(appId), instance_id = instance.CompositeId,
            launch_id = Snow(instance.Id), location = instance.Location, users = rows.Select(p => p["user_id"]) });
    }

    private static async Task<IResult> JoinActivityInstance(Request r)
    {
        var instance = await FindLiveActivity(r) ?? throw UnknownApp();
        return await LaunchActivity(r, instance.ChannelId);
    }

    private static async Task<string?> RequestedActivitySession(Request r)
    {
        var body = await r.OptionalBody();
        return body.TryGetProperty("session_id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
    }

    private static async Task<string> SelectActivitySession(Request r, long channel, bool voiceless)
    {
        var requested = await RequestedActivitySession(r);
        string? session = null;
        if (requested is { Length: > 0 and <= 128 } &&
            ((voiceless && requested.Length >= 8 && requested.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) ||
             // EF twin of SELECT 1 FROM dbo.sessions WHERE user_id=@u AND session_id=@s AND is_admin_session=0.
             await EfCommunityReads.Bound(r.Connection, r.Transaction).Sessions.AsNoTracking()
                 .AnyAsync(s => s.UserId == r.User && s.SessionId == requested && !s.IsAdminSession, r.Ct)))
            session = requested;
        if (!voiceless)
        {
            // EF twin of SELECT session_id FROM dbo.voice_states WHERE user_id=@u AND channel_id=@c.
            var voice = await EfCommunityReads.Bound(r.Connection, r.Transaction).VoiceStates.AsNoTracking()
                .Where(v => v.UserId == r.User && v.ChannelId == channel).Select(v => v.SessionId).FirstOrDefaultAsync(r.Ct)
                ?? throw new GuildError(400, 40032, "Target user is not connected to voice.");
            session ??= voice;
        }
        return session is { Length: > 0 and <= 128 } ? session : throw new GuildError(404, 10020, "Unknown session");
    }

    private static async Task<IResult> LaunchActivity(Request r, long channelId)
    {
        var appId = r.Id("appId");
        var app = (await r.Db.Rows("""
            SELECT a.owner_id,a.flags,e.on_shelf,
              CASE WHEN EXISTS (SELECT 1 FROM dbo.application_testers t WHERE t.application_id=a.id AND t.user_id=@u AND t.state=2) THEN 1 ELSE 0 END tester
            FROM dbo.applications a JOIN dbo.embedded_activities e ON e.application_id=a.id
            WHERE a.id=@app AND (a.flags & @embedded)<>0
            """, ("app", appId), ("embedded", EmbeddedFlag), ("u", r.User))).SingleOrDefault() ?? throw UnknownApp();
        var channel = await ChannelAccess.ProbeAsync(r.Db, channelId, null) ?? throw GuildError.Channel();
        int type = channel.Int("type");
        // GUILD_APP (21) joins the launchable set: discord-oss Channel.ts treats it as a text channel
        // and activities/index.ts adds it to the voiceless launchable types.
        if (type is not (1 or 2 or 3 or 13 or 20 or 21)) throw new GuildError(400, 50024, "Cannot execute action on this channel type");
        long? guild = channel["guild_id"] == null ? null : channel.Id("guild_id");
        if (type == 21)
        {
            // An app channel launches only its own application (activities/index.ts validates
            // channel.application_id against the activity), and that application must still be
            // installed -- its bot present in the guild -- or it is unknown for activity purposes.
            object? owner = await r.Db.Scalar("SELECT application_id FROM dbo.channels WHERE id=@c", ("c", channelId));
            long? ownerApp = owner == null ? null : Convert.ToInt64(owner, CultureInfo.InvariantCulture);
            // activities/index.ts: a GUILD_APP channel launches only its own application, and a
            // mismatch is UNKNOWN_APPLICATION rather than CANNOT_EXECUTE_ON_THIS_CHANNEL_TYPE.
            if (ownerApp != appId) throw UnknownApp();
            if (guild == null || await r.Db.Scalar("""
                SELECT 1 FROM dbo.applications a JOIN dbo.members m ON m.guild_id=@g AND m.id=a.bot_user_id
                WHERE a.id=@app
                """, ("g", guild.Value), ("app", appId)) == null) throw UnknownApp();
        }
        if (!await ChannelAccess.HasAsync(r.Db, r.User, channelId, guild.HasValue ? UseEmbeddedActivities : GuildPerm.View)) throw GuildError.Denied();

        // Serializable Run transaction + update/range lock: at most one launch per (app, channel).
        var existing = (long?)await r.Db.Scalar("SELECT id FROM dbo.activity_instances WITH (UPDLOCK,HOLDLOCK) WHERE application_id=@app AND channel_id=@c",
            ("app", appId), ("c", channelId));
        // activities/index.ts: an unreleased activity is launchable only by its owner, an accepted
        // tester, or when an instance already exists for this (application, channel).
        if (existing == null && !(bool)app["on_shelf"]! && (app.Int("flags") & EmbeddedReleased) == 0 &&
            app.Id("owner_id") != r.User && app.Int("tester") == 0)
            throw UnknownApp();
        // Type 20 and GUILD_APP (21) launch voiceless: both are text-like, so there is no voice
        // connection to adopt a session from and the client supplies its own activity session.
        var session = await SelectActivitySession(r, channelId, type is 20 or 21);
        var instance = new LiveActivity(existing ?? r.Next(), appId, channelId, guild);
        if (existing == null)
        {
            // Single-statement INSERT over the shared connection inside the serializable transaction.
            await using var ins = EfCommunityReads.Bound(r.Connection, r.Transaction);
            ins.ActivityInstances.Add(new Data.Entities.ActivityInstance { Id = instance.Id, ApplicationId = appId, ChannelId = channelId, GuildId = guild });
            await ins.SaveChangesAsync(r.Ct);
        }
        var elsewhere = await r.Db.Rows("""
            SELECT i.id,i.application_id,i.channel_id,i.guild_id FROM dbo.activity_instance_participants p WITH (UPDLOCK,HOLDLOCK)
            JOIN dbo.activity_instances i ON i.id=p.instance_id WHERE p.user_id=@u AND p.instance_id<>@id
            """, ("u", r.User), ("id", instance.Id));
        foreach (var old in elsewhere) await RemoveParticipant(r, LiveActivity.From(old), null);
        await r.Db.Write("""
            UPDATE dbo.activity_instance_participants WITH (UPDLOCK,HOLDLOCK) SET session_id=@s,nonce=NULL,joined_at=SYSUTCDATETIME()
            WHERE instance_id=@i AND user_id=@u;
            IF @@ROWCOUNT=0 INSERT INTO dbo.activity_instance_participants(id,instance_id,user_id,session_id,joined_at)
                VALUES(@id,@i,@u,@s,SYSUTCDATETIME());
            """, ("id", r.Next()), ("i", instance.Id), ("u", r.User), ("s", session));
        return Results.Json(await PublishActivity(r, instance, await ActivityParticipants(r, instance.Id)));
    }

    // EF twin of SELECT user_id,session_id,nonce ... ORDER BY joined_at,id. GuildStore stringifies *_id columns.
    private static async Task<List<GuildRow>> ActivityParticipants(Request r, long instanceId)
    {
        var rows = await EfCommunityReads.Bound(r.Connection, r.Transaction).ActivityInstanceParticipants.AsNoTracking()
            .Where(p => p.InstanceId == instanceId).OrderBy(p => p.JoinedAt).ThenBy(p => p.Id)
            .Select(p => new { p.UserId, p.SessionId, p.Nonce }).ToListAsync(r.Ct);
        return rows.Select(p => EfGuildReads.Row(("user_id", (object?)p.UserId), ("session_id", (object?)p.SessionId), ("nonce", (object?)p.Nonce))).ToList();
    }

    private static async Task<GuildRow> PublishActivity(Request r, LiveActivity instance, List<GuildRow> participants)
    {
        var members = instance.GuildId is long gid ? await GuildEndpoints.ThreadMemberRows(r.Guild, gid, participants.Select(p => p.Id("user_id"))) : null;
        foreach (var p in participants)
        {
            if (p["nonce"] == null) p.Remove("nonce");
            if (members != null && members.TryGetValue(p.Id("user_id"), out var member)) p["member"] = member;
        }
        var data = new GuildRow { ["application_id"] = Snow(instance.AppId), ["launch_id"] = Snow(instance.Id),
            ["composite_instance_id"] = instance.CompositeId, ["location"] = instance.Location, ["participants"] = participants };
        var dispatch = new Dictionary<string, object?>(data);
        IEnumerable<long> audience;
        if (instance.GuildId is long guild)
        {
            dispatch["guild_id"] = Snow(guild);
            audience = await r.Guild.Audience(guild, instance.ChannelId);
        }
        // EF twin of SELECT user_id FROM dbo.recipients WHERE channel_id=@c (no ORDER BY, like the raw scan).
        else audience = await EfCommunityReads.Bound(r.Connection, r.Transaction).Recipients.AsNoTracking()
            .Where(x => x.ChannelId == instance.ChannelId).Select(x => x.UserId).ToListAsync(r.Ct);
        r.Guild.Emit(audience, "EMBEDDED_ACTIVITY_UPDATE_V2", dispatch);
        return data;
    }

    private static async Task RemoveParticipant(Request r, LiveActivity instance, string? session)
    {
        // Single-statement DELETE. A null session matches every row for the user, exactly like (@s IS NULL OR ...).
        string? sessionId = string.IsNullOrEmpty(session) ? null : session;
        int removed;
        await using (var del = EfCommunityReads.Bound(r.Connection, r.Transaction))
            removed = await del.ActivityInstanceParticipants
                .Where(p => p.InstanceId == instance.Id && p.UserId == r.User && (sessionId == null || p.SessionId == sessionId))
                .ExecuteDeleteAsync(r.Ct);
        if (removed == 0) return;
        var remaining = await ActivityParticipants(r, instance.Id);
        if (remaining.Count == 0)
            await using (var del = EfCommunityReads.Bound(r.Connection, r.Transaction))
                await del.ActivityInstances.Where(i => i.Id == instance.Id).ExecuteDeleteAsync(r.Ct);
        await PublishActivity(r, instance, remaining);
    }

    private static async Task<IResult> LeaveActivityInstance(Request r)
    {
        var instance = await FindLiveActivity(r);
        if (instance != null) await RemoveParticipant(r, instance, await RequestedActivitySession(r));
        return Results.NoContent();
    }
    // ---- GET /activities/{application.id}/test-mode -------------------------------------------

    private static async Task<IResult> DocGapTestMode(Request r)
    {
        await DocGapApp(r);
        return Results.NoContent();
    }

    // ---- GET /activities/{application.id}/instances/{channel.id} ------------------------------
    // Deprecated in the docs, replaced by Get Embedded Activity Instance.

    private static async Task DocGapRequireAppBot(Request r, long appId)
    {
        if (r.User == appId) return;
        await using var ef = EfApplicationReads.Bound(r.Connection, r.Transaction);
        if (!await ef.Applications.AsNoTracking().AnyAsync(a => a.Id == appId && a.BotUserId == r.User, r.Ct))
            throw GuildError.NotMember();
    }

    private static async Task<IResult> DocGapActivityInstances(Request r)
    {
        long appId = r.Id("appId"), channelId = r.Id("channelId");
        await DocGapRequireAppBot(r, appId);
        var rows = await r.Db.Rows("SELECT id,application_id,channel_id,guild_id FROM dbo.activity_instances WHERE application_id=@a AND channel_id=@c ORDER BY id",
            ("a", appId), ("c", channelId));
        var instances = new List<object>(rows.Count);
        foreach (var row in rows)
        {
            long instanceId = row.Id();
            long? guildId = row["guild_id"] == null ? null : row.Id("guild_id");
            string locationId = guildId is long guild ? $"gc-{Snow(guild)}-{Snow(channelId)}" : $"pc-{Snow(channelId)}";
            var users = (await r.Db.Rows("SELECT user_id FROM dbo.activity_instance_participants WHERE instance_id=@i ORDER BY joined_at,id",
                ("i", instanceId))).Select(p => p["user_id"]).ToArray();
            var instance = new Dictionary<string, object?> {
                ["application_id"] = Snow(appId),
                ["instance_id"] = $"i-{Snow(instanceId)}-{locationId}",
                ["channel_id"] = Snow(channelId),
                ["users"] = users,
            };
            if (guildId is long g) instance["guild_id"] = Snow(g);
            instances.Add(instance);
        }
        return Results.Json(new { instances });
    }


}
