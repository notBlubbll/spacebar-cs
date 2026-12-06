// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577:
//   src/api/routes/guilds/#guild_id/requests/{@me,#request_id,index,id/#request_id,users/#user_id}.ts
//   src/api/routes/join-requests/#request_id/index.ts
//   src/api/util/utility/joinRequests.ts
// "Apply to join" / Membership Screening with manual approval: guilds whose features
// include MEMBER_VERIFICATION_GATE_ENABLED + MEMBER_VERIFICATION_MANUAL_APPROVAL route
// invite-joins through a verification form + moderator approval instead of admitting the
// member outright (gated from Community/Invites.cs JoinInvite; see IsApplyGuild/StartJoinRequest).
//
// Simplifications vs. upstream, documented in .opencode-findings/join-requests-implementation.md:
// we have no GuildMemberVerificationFormField schema (member-verification is a 404 stub on our
// side), so form_fields/form_responses are stored and echoed back as opaque JSON with no per-field
// validation; the self/moderator GUILD_JOIN_REQUEST_* events reuse one event name per transition
// instead of upstream's four-way self/moderator x create/update split; the approved-user GUILD_CREATE
// uses the same flat guild projection as GuildEndpoints.LoadGuild without the related
// roles/emojis/channels/members (those follow on the user's next normal guild fetch/gateway resync).
using System.Globalization;
using System.Text.Json;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    // discord-oss src/api/util/utility/joinRequests.ts: APPLICATION_BYPASS_INVITE_FLAG lets a
    // specific invite skip the apply gate even on a MEMBER_VERIFICATION guild.
    internal const long ApplicationBypassInviteFlag = 1L << 3;

    internal static bool IsApplyGuild(IEnumerable<string?> features) =>
        features.Contains("MEMBER_VERIFICATION_GATE_ENABLED") && features.Contains("MEMBER_VERIFICATION_MANUAL_APPROVAL");

    private static bool IsApplyGuild(string? featuresJson)
    {
        if (string.IsNullOrEmpty(featuresJson)) return false;
        var features = JsonSerializer.Deserialize<string[]>(featuresJson) ?? [];
        return IsApplyGuild(features);
    }

    public static void MapJoinRequests(this WebApplication app)
    {
        const string me = GuildPath + "/requests/@me";
        const string requests = GuildPath + "/requests";
        Map(app, "GET", me, GetOwnRequest);
        Map(app, "GET", me + "/cooldown", _ => Task.FromResult(Results.Json(new { cooldown = 0 })));
        Map(app, "PUT", me, SubmitOwnRequest);
        Map(app, "POST", me, ResetOrWithdrawOwnRequest);
        Map(app, "POST", me + "/ack", r => AckByGuildUser(r, r.Guild, r.User));
        Map(app, "DELETE", me, WithdrawOwnRequest);
        Map(app, "GET", requests, ListRequests);
        Map(app, "PATCH", requests, BulkActionRequests);
        Map(app, "PATCH", requests + "/{requestId:long}", ActionRequestByIdOrUser);
        Map(app, "POST", requests + "/{requestId:long}/ack", AckRequestRoute);
        Map(app, "PATCH", requests + "/id/{requestId:long}", ActionRequestById);
        Map(app, "GET", requests + "/users/{userId}", RequestsForUser);
        Map(app, "GET", "/api/join-requests/{requestId:long}", GetGlobalRequest);
        Map(app, "POST", "/api/join-requests/{requestId:long}/interview", OpenInterview);
    }

    private static GuildError UnknownJoinRequest() => new(404, 10075, "Unknown Guild Join Request");

    private const string JoinRequestFields = """
        SELECT id,guild_id,user_id,application_status,form_responses,created_at,actioned_at,actioned_by_id,rejection_reason,last_seen,interview_channel_id
        FROM dbo.join_requests
        """;

    private static async Task<GuildRow?> FindRequestByGuildUser(GuildRequest r, long guild, long user) =>
        (await r.Db.Rows(JoinRequestFields + " WHERE guild_id=@g AND user_id=@u", ("g", guild), ("u", user))).FirstOrDefault();

    private static async Task<GuildRow?> FindRequestByGuildId(GuildRequest r, long guild, long id) =>
        (await r.Db.Rows(JoinRequestFields + " WHERE guild_id=@g AND id=@id", ("g", guild), ("id", id))).FirstOrDefault();

    private static async Task<GuildRow?> FindRequestById(GuildRequest r, long id) =>
        (await r.Db.Rows(JoinRequestFields + " WHERE id=@id", ("id", id))).FirstOrDefault();

    private static async Task<long> InsertStartedRequest(GuildRequest r, long guild, long user)
    {
        long id = r.Next();
        await r.Db.Write("""
            INSERT dbo.join_requests (id,guild_id,user_id,application_status,form_responses,created_at)
            VALUES (@id,@g,@u,'STARTED',N'[]',SYSUTCDATETIME())
            """, ("id", id), ("g", guild), ("u", user));
        return id;
    }

    private static Task ResetRequestToStarted(GuildRequest r, long id) => r.Db.Write("""
        UPDATE dbo.join_requests SET application_status='STARTED',form_responses=N'[]',created_at=SYSUTCDATETIME(),
            actioned_at=NULL,actioned_by_id=NULL,rejection_reason=NULL,last_seen=NULL WHERE id=@id
        """, ("id", id));

    private static Task SetRequestSubmitted(GuildRequest r, long id, string formResponsesJson) =>
        r.Db.Write("UPDATE dbo.join_requests SET application_status='SUBMITTED',form_responses=@f WHERE id=@id", ("id", id), ("f", formResponsesJson));

    private static Task SetRequestActioned(GuildRequest r, long id, string status, long moderator, string? reason) => r.Db.Write("""
        UPDATE dbo.join_requests SET application_status=@status,actioned_at=SYSUTCDATETIME(),actioned_by_id=@mod,
            rejection_reason=@reason,last_seen=NULL WHERE id=@id
        """, ("id", id), ("status", status), ("mod", moderator), ("reason", reason));

    private static Task SetRequestLastSeen(GuildRequest r, long id) =>
        r.Db.Write("UPDATE dbo.join_requests SET last_seen=SYSUTCDATETIME() WHERE id=@id", ("id", id));

    private static Task DeleteJoinRequestRow(GuildRequest r, long id) =>
        r.Db.Write("DELETE FROM dbo.join_requests WHERE id=@id", ("id", id));

    // Upstream's actioned_at in toJSON() is not the row's real id: it is a freshly-derived
    // snowflake-shaped number built from the actioned_at timestamp (no discriminator bits).
    private const long DiscordEpoch = 1420070400000L;

    private static async Task<Dictionary<string, object?>> JoinRequestJson(GuildRequest r, GuildRow request, bool moderatorScope)
    {
        long userId = request.Id("user_id");
        var user = await PublicUser(r, userId);
        JsonElement? actionedByUser = request["actioned_by_id"] is string actionedBy ? await PublicUser(r, long.Parse(actionedBy, CultureInfo.InvariantCulture)) : null;
        string? actionedSnowflake = request["actioned_at"] is DateTime actionedAt
            ? ((new DateTimeOffset(DateTime.SpecifyKind(actionedAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds() - DiscordEpoch) << 22).ToString(CultureInfo.InvariantCulture)
            : null;
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = Snow(request.Id()),
            ["join_request_id"] = Snow(request.Id()),
            ["created_at"] = request["created_at"],
            ["application_status"] = request["application_status"],
            ["guild_id"] = Snow(request.Id("guild_id")),
            ["user_id"] = Snow(userId),
            ["last_seen"] = request["last_seen"],
            ["rejection_reason"] = request["rejection_reason"],
            ["interview_channel_id"] = request["interview_channel_id"] is string ic ? ic : null,
            ["actioned_at"] = actionedSnowflake,
            ["form_responses"] = JsonSerializer.Deserialize<JsonElement>((string?)request["form_responses"] ?? "[]"),
            ["user"] = user,
        };
        if (moderatorScope)
        {
            payload["reviewed_at"] = request["actioned_at"];
            payload["actioned_by_user"] = actionedByUser;
        }
        return payload;
    }

    private static async Task<List<long>> ModeratorAudience(GuildRequest r, long gid)
    {
        var members = await r.Audience(gid);
        var moderators = new List<long>(members.Count);
        foreach (long id in members)
            if (((await ChannelAccess.GuildAsync(r.Db, id, gid))?.Bits & GuildPerm.Kick) != 0) moderators.Add(id);
        return moderators;
    }

    // Mirrors joinRequests.ts emitJoinRequest: always notify the applicant, and also notify
    // guild moderators once the request has left STARTED (a draft nobody else can see yet).
    private static async Task EmitJoinRequest(GuildRequest r, long gid, GuildRow request, string eventName)
    {
        long userId = request.Id("user_id");
        r.Emit([userId], eventName, await JoinRequestJson(r, request, moderatorScope: false));
        if (request["application_status"] as string != "STARTED")
            r.Emit(await ModeratorAudience(r, gid), eventName, await JoinRequestJson(r, request, moderatorScope: true));
    }

    private static string? Truncate(string? value, int max) => string.IsNullOrEmpty(value) ? null : value.Length > max ? value[..max] : value;

    private static async Task<IResult> GetOwnRequest(GuildRequest r)
    {
        var request = await FindRequestByGuildUser(r, r.Guild, r.User) ?? throw UnknownJoinRequest();
        return Results.Json(await JoinRequestJson(r, request, moderatorScope: false));
    }

    private static async Task<IResult> SubmitOwnRequest(GuildRequest r)
    {
        long gid = r.Guild;
        var body = await r.Body();
        Only(body, "form_fields");
        string formJson = body.TryGetProperty("form_fields", out var fields) && fields.ValueKind == JsonValueKind.Array ? fields.GetRawText() : "[]";
        string? features = (string?)(await r.Db.Scalar("SELECT features FROM dbo.guilds WHERE id=@g", ("g", gid))) ?? throw GuildError.Guild();
        if (await r.Db.Scalar("SELECT 1 FROM dbo.bans WHERE guild_id=@g AND user_id=@u", ("g", gid), ("u", r.User)) != null)
            throw new GuildError(403, 40007, "The user is banned from this guild");

        if (!IsApplyGuild(features))
        {
            // Not an apply-gated guild: PUT just clears the member-verification "pending" flag
            // (discord-oss's member-verification.ts fallback path), matching @me.ts's non-apply branch.
            await r.Db.Update("members", new Dictionary<string, object?> { ["pending"] = false }, "id=@u AND guild_id=@g", ("u", r.User), ("g", gid));
            var updated = await MemberRow(r, gid, r.User);
            r.Emit(await r.Audience(gid), "GUILD_MEMBER_UPDATE", updated);
            long syntheticId = r.Next();
            return Results.Json(new
            {
                id = Snow(syntheticId),
                join_request_id = Snow(syntheticId),
                created_at = DateTime.UtcNow,
                application_status = "APPROVED",
                guild_id = Snow(gid),
                user_id = Snow(r.User),
                form_responses = JsonSerializer.Deserialize<JsonElement>(formJson),
                last_seen = (DateTime?)null,
                actioned_at = Snow(syntheticId),
                actioned_by_user = (object?)null,
                rejection_reason = (string?)null,
                interview_channel_id = (string?)null,
                user = updated["user"],
            });
        }

        var existing = await FindRequestByGuildUser(r, gid, r.User);
        bool isMember = await r.Db.Scalar("SELECT 1 FROM dbo.members WHERE id=@u AND guild_id=@g", ("u", r.User), ("g", gid)) != null;
        if (existing == null && !isMember) throw UnknownJoinRequest();
        if (existing != null && (string?)existing["application_status"] == "APPROVED" && isMember)
            return Results.Json(await JoinRequestJson(r, existing, moderatorScope: false));
        if (existing != null && (string?)existing["application_status"] == "REJECTED")
            throw new GuildError(403, 150023, "Your application was rejected, reset it before applying again");

        long requestId = existing?.Id() ?? await InsertStartedRequest(r, gid, r.User);
        await SetRequestSubmitted(r, requestId, formJson);
        var saved = await FindRequestById(r, requestId) ?? throw UnknownJoinRequest();
        await EmitJoinRequest(r, gid, saved, existing == null ? "GUILD_JOIN_REQUEST_CREATE" : "GUILD_JOIN_REQUEST_UPDATE");
        return Results.Json(await JoinRequestJson(r, saved, moderatorScope: false));
    }

    private static async Task<IResult> ResetOrWithdrawOwnRequest(GuildRequest r)
    {
        long gid = r.Guild;
        var existing = await FindRequestByGuildUser(r, gid, r.User) ?? throw UnknownJoinRequest();
        string? features = (string?)(await r.Db.Scalar("SELECT features FROM dbo.guilds WHERE id=@g", ("g", gid))) ?? throw GuildError.Guild();
        if (!IsApplyGuild(features))
        {
            await DeleteJoinRequestRow(r, existing.Id());
            r.Emit([r.User], "GUILD_JOIN_REQUEST_DELETE", new { guild_id = Snow(gid), id = Snow(existing.Id()), user_id = Snow(r.User) });
            return Results.NoContent();
        }
        await ResetRequestToStarted(r, existing.Id());
        var saved = await FindRequestById(r, existing.Id()) ?? throw UnknownJoinRequest();
        await EmitJoinRequest(r, gid, saved, "GUILD_JOIN_REQUEST_CREATE");
        return Results.Json(await JoinRequestJson(r, saved, moderatorScope: false));
    }

    private static async Task<IResult> WithdrawOwnRequest(GuildRequest r)
    {
        long gid = r.Guild;
        var existing = await FindRequestByGuildUser(r, gid, r.User);
        if (existing != null)
        {
            await DeleteJoinRequestRow(r, existing.Id());
            var data = new { guild_id = Snow(gid), id = Snow(existing.Id()), user_id = Snow(r.User) };
            r.Emit([r.User], "GUILD_JOIN_REQUEST_DELETE", data);
            if ((string?)existing["application_status"] != "STARTED") r.Emit(await ModeratorAudience(r, gid), "GUILD_JOIN_REQUEST_DELETE", data);
        }
        return Results.NoContent();
    }

    private static async Task<IResult> AckByGuildUser(GuildRequest r, long gid, long user)
    {
        var existing = await FindRequestByGuildUser(r, gid, user) ?? throw UnknownJoinRequest();
        if ((string?)existing["application_status"] == "APPROVED" && existing["last_seen"] == null)
        {
            await SetRequestLastSeen(r, existing.Id());
            var saved = await FindRequestById(r, existing.Id()) ?? existing;
            r.Emit([user], "GUILD_JOIN_REQUEST_UPDATE", await JoinRequestJson(r, saved, moderatorScope: false));
        }
        return Results.NoContent();
    }

    private static async Task<IResult> AckRequestRoute(GuildRequest r)
    {
        long gid = r.Guild;
        string requestParam = r.Route("requestId");
        if (requestParam != r.User.ToString(CultureInfo.InvariantCulture))
        {
            var found = await FindRequestByGuildId(r, gid, Id(requestParam, "request_id")) ?? throw UnknownJoinRequest();
            if (found.Id("user_id") != r.User) throw GuildError.Denied();
        }
        return await AckByGuildUser(r, gid, r.User);
    }

    private static async Task<IResult> ListRequests(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Kick);
        var query = r.Http.Request.Query;
        string status = query.ContainsKey("status") ? query["status"].ToString() : "SUBMITTED";
        if (status is not ("SUBMITTED" or "REJECTED" or "APPROVED")) throw GuildError.Invalid("status");
        int limit = 100;
        if (query.ContainsKey("limit") && (!int.TryParse(query["limit"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 100))
            throw GuildError.Invalid("limit");
        var args = new List<(string, object?)> { ("g", gid), ("status", status), ("limit", limit) };
        string filter = "guild_id=@g AND application_status=@status", order = "ORDER BY id DESC";
        if (query.ContainsKey("before")) { args.Add(("before", Id(query["before"].ToString(), "before"))); filter += " AND id<@before"; }
        if (query.ContainsKey("after")) { args.Add(("after", Id(query["after"].ToString(), "after"))); filter += " AND id>@after"; order = "ORDER BY id ASC"; }
        var rows = await r.Db.Rows(JoinRequestFields + $" WHERE {filter} {order} OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY", args.ToArray());
        long total = Convert.ToInt64(await r.Db.Scalar("SELECT COUNT(*) FROM dbo.join_requests WHERE guild_id=@g AND application_status=@status", ("g", gid), ("status", status)));
        var items = new List<object>(rows.Count);
        foreach (var row in rows) items.Add(await JoinRequestJson(r, row, moderatorScope: true));
        return Results.Json(new { guild_join_requests = items, total, limit });
    }

    private static (string action, string? reason) ParseJoinRequestAction(JsonElement body)
    {
        Only(body, "action", "rejection_reason");
        if (!body.TryGetProperty("action", out var actionProp)) throw GuildError.Invalid("action");
        string action = String(actionProp, "action", 1, 20);
        if (action is not ("APPROVED" or "REJECTED")) throw GuildError.Invalid("action");
        string? reason = body.TryGetProperty("rejection_reason", out var reasonProp) && reasonProp.ValueKind == JsonValueKind.String ? reasonProp.GetString() : null;
        return (action, reason);
    }

    private static async Task<IResult> BulkActionRequests(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Kick);
        var (action, _) = ParseJoinRequestAction(await r.Body());
        var rows = await r.Db.Rows(JoinRequestFields + " WHERE guild_id=@g AND application_status='SUBMITTED'", ("g", gid));
        foreach (var row in rows)
        {
            try { await ApplyJoinRequestAction(r, gid, row, action, null); }
            catch (GuildError) { /* discord-oss bulkActionJoinRequests: best-effort, one bad row doesn't stop the batch */ }
        }
        return Results.NoContent();
    }

    // AddMember (GuildMembers.cs) always targets r.User; approval must seat an arbitrary target
    // user, so this duplicates that insert shape (joined_at/deaf/mute/pending/bio/flags/settings,
    // the @everyone member_roles row, and the member_count increment) for a caller-supplied user id.
    private static Task InsertApprovedMember(GuildRequest r, long gid, long userId) => r.Db.Write("""
        INSERT dbo.members(id,guild_id,joined_at,deaf,mute,pending,bio,flags,settings)
          SELECT @u,id,SYSUTCDATETIME(),0,0,0,N'',0,
            JSON_MODIFY(N'{"guild_id":null,"mute_config":null,"mute_scheduled_events":false,"flags":0,"hide_muted_channels":false,"notify_highlights":0,"channel_overrides":{},"message_notifications":1,"mobile_push":true,"muted":false,"suppress_everyone":false,"suppress_roles":false,"version":0}',
               '$.message_notifications',COALESCE(default_message_notifications,1)) FROM dbo.guilds WHERE id=@g;
        INSERT dbo.member_roles([index],role_id) SELECT [index],@g FROM dbo.members WHERE guild_id=@g AND id=@u;
        UPDATE dbo.guilds SET member_count=COALESCE(member_count,0)+1 WHERE id=@g
        """, ("g", gid), ("u", userId));

    // Scoped GUILD_CREATE twin of GuildEndpoints.LoadGuild for an arbitrary (just-approved)
    // target user instead of r.User; deliberately flat (no roles/emojis/stickers/channels) per
    // the file-header simplification note.
    private static async Task<GuildRow?> LoadGuildFor(GuildRequest r, long gid, long userId) =>
        (await r.Db.Rows($"SELECT {GuildFields},m.joined_at FROM dbo.guilds g JOIN dbo.members m ON m.guild_id=g.id AND m.id=@u WHERE g.id=@g", ("g", gid), ("u", userId))).FirstOrDefault();

    // Mirrors joinRequests.ts actionJoinRequest: STARTED cannot be actioned; APPROVED seats the
    // member (or just clears a pre-existing pending flag); REJECTED removes a pending member, if any.
    private static async Task ApplyJoinRequestAction(GuildRequest r, long gid, GuildRow request, string action, string? rejectionReason)
    {
        if ((string?)request["application_status"] == "STARTED") throw new GuildError(400, 150023, "This application has not been submitted yet");
        long requestId = request.Id(), userId = request.Id("user_id");
        var member = (await r.Db.Rows("SELECT id,pending FROM dbo.members WHERE id=@u AND guild_id=@g", ("u", userId), ("g", gid))).FirstOrDefault();
        if (action == "APPROVED")
        {
            if (member != null && member["pending"] is true)
            {
                await r.Db.Update("members", new Dictionary<string, object?> { ["pending"] = false }, "id=@u AND guild_id=@g", ("u", userId), ("g", gid));
                r.Emit(await r.Audience(gid), "GUILD_MEMBER_UPDATE", await MemberRow(r, gid, userId));
            }
            else if (member == null)
            {
                if (await r.Db.Scalar("SELECT 1 FROM dbo.bans WHERE guild_id=@g AND user_id=@u", ("g", gid), ("u", userId)) != null)
                    throw new GuildError(400, 150023, "This user is banned from the server");
                await InsertApprovedMember(r, gid, userId);
                r.Emit(await r.Audience(gid), "GUILD_MEMBER_ADD", await MemberRow(r, gid, userId));
                if (await LoadGuildFor(r, gid, userId) is { } guildRow) r.Emit([userId], "GUILD_CREATE", guildRow);
            }
        }
        else if (member != null && member["pending"] is true)
        {
            await r.Db.Write("DELETE FROM dbo.members WHERE guild_id=@g AND id=@u; UPDATE dbo.guilds SET member_count=CASE WHEN member_count>0 THEN member_count-1 ELSE 0 END WHERE id=@g", ("g", gid), ("u", userId));
            r.Emit([userId], "GUILD_DELETE", new { id = Snow(gid) });
            r.Emit(await r.Audience(gid), "GUILD_MEMBER_REMOVE", new { guild_id = Snow(gid), user = await PublicUser(r, userId) });
        }
        await SetRequestActioned(r, requestId, action, r.User, action == "REJECTED" ? Truncate(rejectionReason, 160) : null);
        var saved = await FindRequestById(r, requestId) ?? request;
        await EmitJoinRequest(r, gid, saved, "GUILD_JOIN_REQUEST_UPDATE");
    }

    private static async Task<IResult> ActionRequestByIdOrUser(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Kick);
        long requestId = r.Id("requestId");
        var (action, reason) = ParseJoinRequestAction(await r.Body());
        var request = await FindRequestByGuildId(r, gid, requestId) ?? await FindRequestByGuildUser(r, gid, requestId) ?? throw UnknownJoinRequest();
        await ApplyJoinRequestAction(r, gid, request, action, reason);
        var saved = await FindRequestById(r, request.Id()) ?? request;
        return Results.Json(await JoinRequestJson(r, saved, moderatorScope: true));
    }

    private static async Task<IResult> ActionRequestById(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Kick);
        long requestId = r.Id("requestId");
        var (action, reason) = ParseJoinRequestAction(await r.Body());
        var request = await FindRequestByGuildId(r, gid, requestId) ?? throw UnknownJoinRequest();
        await ApplyJoinRequestAction(r, gid, request, action, reason);
        var saved = await FindRequestById(r, request.Id()) ?? request;
        return Results.Json(await JoinRequestJson(r, saved, moderatorScope: true));
    }

    private static async Task<IResult> RequestsForUser(GuildRequest r)
    {
        long gid = r.Guild;
        string param = r.Route("userId");
        long target = param == "@me" ? r.User : Id(param, "userId");
        bool self = target == r.User;
        if (!self) await r.Authority(gid, GuildPerm.Kick);
        var rows = await r.Db.Rows(JoinRequestFields + " WHERE guild_id=@g AND user_id=@u AND application_status<>'STARTED' ORDER BY id DESC", ("g", gid), ("u", target));
        var items = new List<object>(rows.Count);
        foreach (var row in rows) items.Add(await JoinRequestJson(r, row, moderatorScope: !self));
        return Results.Json(items);
    }

    private static async Task<IResult> GetGlobalRequest(GuildRequest r)
    {
        long requestId = r.Id("requestId");
        var request = await FindRequestById(r, requestId) ?? throw UnknownJoinRequest();
        long userId = request.Id("user_id"), gid = request.Id("guild_id");
        if (userId == r.User) return Results.Json(await JoinRequestJson(r, request, moderatorScope: false));
        var authority = await ChannelAccess.GuildAsync(r.Db, r.User, gid);
        if (authority == null || (authority.Bits & GuildPerm.Kick) == 0) throw UnknownJoinRequest();
        return Results.Json(await JoinRequestJson(r, request, moderatorScope: true));
    }

    // discord-oss joinRequests.ts openInterview: the moderator<->applicant interview DM channel
    // reuses the join request's own id as its channel id, so there's exactly one per request.
    private static async Task<IResult> OpenInterview(GuildRequest r)
    {
        long requestId = r.Id("requestId");
        var request = await FindRequestById(r, requestId) ?? throw UnknownJoinRequest();
        long gid = request.Id("guild_id"), userId = request.Id("user_id");
        var authority = await ChannelAccess.GuildAsync(r.Db, r.User, gid);
        if (authority == null || (authority.Bits & GuildPerm.Kick) == 0) throw GuildError.Denied();

        long channelId = requestId;
        var recipients = await r.Db.Rows("SELECT user_id FROM dbo.recipients WHERE channel_id=@c", ("c", channelId));
        if (recipients.Count == 0)
        {
            string guildName = (string?)(await r.Db.Scalar("SELECT name FROM dbo.guilds WHERE id=@g", ("g", gid))) ?? "";
            await r.Db.Write("INSERT dbo.channels (id,created_at,type,name,owner_id,flags,nsfw) VALUES(@c,SYSUTCDATETIME(),3,@name,@owner,@flags,0)",
                ("c", channelId), ("name", guildName), ("owner", r.User), ("flags", 1 << 16));
            await r.Db.Write("INSERT dbo.recipients (id,channel_id,user_id,closed) VALUES (@r1,@c,@u1,0),(@r2,@c,@u2,0)",
                ("r1", r.Next()), ("c", channelId), ("u1", userId), ("r2", r.Next()), ("u2", r.User));
            recipients = await r.Db.Rows("SELECT user_id FROM dbo.recipients WHERE channel_id=@c", ("c", channelId));
        }
        else if (!recipients.Any(row => row.Id("user_id") == r.User))
        {
            await r.Db.Write("INSERT dbo.recipients (id,channel_id,user_id,closed) VALUES (@id,@c,@u,0)", ("id", r.Next()), ("c", channelId), ("u", r.User));
            recipients = await r.Db.Rows("SELECT user_id FROM dbo.recipients WHERE channel_id=@c", ("c", channelId));
        }

        var channelRow = (await r.Db.Rows("SELECT id,type,name,owner_id,flags FROM dbo.channels WHERE id=@c", ("c", channelId))).Single();
        var recipientUsers = new List<object>(recipients.Count);
        foreach (var row in recipients) recipientUsers.Add(await PublicUser(r, row.Id("user_id")));
        object channelJson = new
        {
            id = Snow(channelId), type = 3, name = channelRow["name"], owner_id = channelRow["owner_id"], flags = channelRow["flags"],
            recipients = recipientUsers,
        };

        if (request["interview_channel_id"] == null)
        {
            await r.Db.Write("UPDATE dbo.join_requests SET interview_channel_id=@c WHERE id=@id", ("c", channelId), ("id", requestId));
            var saved = await FindRequestById(r, requestId) ?? request;
            await EmitJoinRequest(r, gid, saved, "GUILD_JOIN_REQUEST_UPDATE");
        }
        r.Emit([userId, r.User], "CHANNEL_CREATE", channelJson);
        return Results.Json(channelJson);
    }

    // Called from Community/Invites.cs JoinInvite (a different module's Map wrapper), so this
    // stays on the ad-hoc GuildRequest's own raw GuildStore connection/transaction only -
    // GuildEfWrites.Bound would fault there (its HttpContext.Items hooks are only populated by
    // GuildEndpoints' own Map wrapper above).
    internal static async Task<object> StartJoinRequest(GuildRequest join, long guild, bool reset = false)
    {
        var existing = await FindRequestByGuildUser(join, guild, join.User);
        if (existing != null && (string?)existing["application_status"] != "APPROVED" && !reset)
            return await JoinRequestJson(join, existing, moderatorScope: false);
        if (existing != null && (string?)existing["application_status"] != "STARTED")
            join.Emit([join.User], "GUILD_JOIN_REQUEST_DELETE", new { guild_id = Snow(guild), id = Snow(existing.Id()), user_id = Snow(join.User) });
        long requestId = existing?.Id() ?? await InsertStartedRequest(join, guild, join.User);
        if (existing != null) await ResetRequestToStarted(join, requestId);
        var saved = await FindRequestById(join, requestId) ?? throw UnknownJoinRequest();
        var json = await JoinRequestJson(join, saved, moderatorScope: false);
        join.Emit([join.User], "GUILD_JOIN_REQUEST_CREATE", json);
        return json;
    }
}
