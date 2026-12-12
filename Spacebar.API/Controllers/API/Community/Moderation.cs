// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class CommunityEndpoints
{
    private static void MapModeration(RouteGroupBuilder api)
    {
        const string guild = "/guilds/{guild_id:long}", bans = guild + "/bans", rules = guild + "/auto-moderation/rules";
        Route(api,"GET",guild + "/audit-logs",AuditLog);
        Route(api,"GET",bans,r => ReadBans(r,false,false));
        Route(api,"GET",bans + "/search",r => ReadBans(r,false,true));
        Route(api,"GET",bans + "/{user_id:long}",r => ReadBans(r,true,false));
        Route(api,"PUT",bans + "/{user_id:long}",r => BanUsers(r,false));
        Route(api,"DELETE",bans + "/{user_id:long}",Unban);
        Route(api,"POST",guild + "/bulk-ban",r => BanUsers(r,true));
        Route(api,"GET",guild + "/prune",r => Prune(r,false));
        Route(api,"POST",guild + "/prune",r => Prune(r,true));
        Route(api,"GET",rules,r => ReadRules(r,false));
        Route(api,"GET",rules + "/{rule_id:long}",r => ReadRules(r,true));
        Route(api,"POST",rules,r => ChangeRule(r,"create"));
        Route(api,"PATCH",rules + "/{rule_id:long}",r => ChangeRule(r,"update"));
        Route(api,"DELETE",rules + "/{rule_id:long}",r => ChangeRule(r,"delete"));
    }

    // audit-log.mdx (docs.discord.food resources/audit-log; folded in from the former
    // Docs/AuditLogDocGaps.cs, which mapped no routes). The page's only route,
    // GET /guilds/{guild.id}/audit-logs, is this handler: it requires VIEW_AUDIT_LOG, supports
    // before/after/limit (clamped 1-100, default 50), user_id, target_id and action_type, and
    // returns every documented collection (audit_log_entries, users, integrations, webhooks,
    // guild_scheduled_events, threads, application_commands, auto_moderation_rules) with the
    // documented entry/change/partial-role/partial-integration shapes. Snowflakes are strings,
    // changes/options are JSON, and written action_type values match the documented event table.
    // The previously recorded gaps (GUILD-D07 limit clamp and related-target resolution,
    // GUILD-D14 automod rule target shape) are closed and covered by guild_depth_contract.py.
    private static async Task<IResult> AuditLog(Request r)
    {
        await r.GuildPermission(r.Guild,ViewAudit);
        long? Filter(string name) => r.Query(name) is string v ? ParseId(v,name) : null;
        long? before = Filter("before"), after = before.HasValue ? null : Filter("after");
        // discord-oss audit-logs.ts: Number(limit ?? 50), kept only when it is an integer, clamped
        // 1..100; anything else (NaN, a fraction, Infinity) falls back to 50 instead of a 400.
        int limit = 50;
        if (r.Query("limit") is string rawLimit)
        {
            // JS Number("") / Number(" ") are 0 (then clamped to 1); .NET TryParse rejects them.
            string trimmed = rawLimit.Trim();
            double requested = trimmed.Length == 0 ? 0 : double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : double.NaN;
            if (double.IsFinite(requested) && requested == Math.Floor(requested)) limit = (int)Math.Min(Math.Max(requested, 1), 100);
        }
        var entries = await r.Rows("""
            SELECT TOP (@limit) id,user_id,action_type,reason,changes,COALESCE(target_id,TRY_CONVERT(bigint,JSON_VALUE(options,'$._target'))) target_id,
              CASE WHEN JSON_VALUE(options,'$._target') IS NULL THEN options ELSE NULLIF(JSON_MODIFY(options,'$._target',NULL),'{}') END options
            FROM dbo.audit_logs WHERE guild_id=@g AND (@before IS NULL OR id<@before) AND (@after IS NULL OR id>@after)
              AND (@u IS NULL OR user_id=@u) AND (@a IS NULL OR action_type=@a)
              AND (@t IS NULL OR COALESCE(target_id,TRY_CONVERT(bigint,JSON_VALUE(options,'$._target')))=@t)
            ORDER BY id
            """ + (after.HasValue ? " ASC" : " DESC"),("g",Id(r.Guild)),("limit",limit),("before",before),("after",after),("u",Filter("user_id")),("t",Filter("target_id")),
            ("a",r.Query("action_type") is null ? (int?)null : r.QueryInt("action_type",0,0,int.MaxValue)));
        var ids = entries.SelectMany(e => new[]{e["user_id"],e["target_id"]}).OfType<string>().Distinct();
        // EF twin of the users probe (ids INTO OPENJSON TRY_CONVERT bigint): unparsable strings skip
        // exactly like TRY_CONVERT NULLs would; the JSON-heavy audit projection itself stays raw.
        var targets = ids.Select(v => long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .Where(n => n > 0).Distinct().ToArray();
        await using var ctx = EfCommunityReads.Bound(r.Db, r.Tx);
        var users = await EfCommunityReads.PublicUsers(ctx, targets, r.Ct);
        // audit-logs.ts resolves each family of target ids to its entity.
        var integrationIds = TargetIds(entries, 80, 81, 82);
        var integrations = new List<object>();
        if (integrationIds.Count > 0)
            foreach (var app in await ctx.Applications.AsNoTracking().Where(a => integrationIds.Contains(a.Id))
                .Select(a => new { a.Id, a.Name }).ToListAsync(r.Ct))
            {
                string id = app.Id.ToString(CultureInfo.InvariantCulture);
                integrations.Add(new { id, type = "discord", name = app.Name, account = new { id, name = app.Name }, application_id = id });
            }
        var webhookIds = TargetIds(entries, 50, 51, 52);
        var webhooks = webhookIds.Count == 0 ? new List<Dictionary<string, object?>>() : await r.Rows("""
            SELECT CONVERT(varchar(20),id) id,type,CONVERT(varchar(20),guild_id) guild_id,CONVERT(varchar(20),channel_id) channel_id,
              name,avatar,CONVERT(varchar(20),application_id) application_id
            FROM dbo.webhooks WHERE guild_id=@g AND id IN (SELECT TRY_CONVERT(bigint,value) FROM OPENJSON(@ids)) ORDER BY id
            """, ("g", r.Guild), ("ids", JsonSerializer.Serialize(webhookIds.Select(x => x.ToString(CultureInfo.InvariantCulture)))));
        var threadIds = TargetIds(entries, 110, 111, 112);
        var threads = await ThreadRows(r, r.Guild, threadIds);
        var eventIds = TargetIds(entries, 100, 101, 102);
        var guildScheduledEvents = new List<Dictionary<string, object?>>();
        if (eventIds.Count > 0)
            foreach (var item in await ctx.GuildScheduledEvents.AsNoTracking().Where(e => e.GuildId == r.Guild && eventIds.Contains(e.Id)).ToListAsync(r.Ct))
                guildScheduledEvents.Add(await ScheduledEventsEndpoints.Serialize(ctx, item, r.Ct));
        var ruleIds = TargetIds(entries, 140, 141, 142);
        // audit-logs.ts maps AUTO_MODERATION_* targets through AutomodRule.toJSON(), which is a
        // different shape from the rules GET projection (key order, and null metadata/lists
        // default to {} / []). Build that document explicitly.
        var autoModerationRules = ruleIds.Count == 0 ? new List<Dictionary<string, object?>>() : (await r.Rows(RuleFields + " AND id IN (SELECT TRY_CONVERT(bigint,value) FROM OPENJSON(@ids)) ORDER BY position,id",
            ("g", r.Guild), ("ids", JsonSerializer.Serialize(ruleIds.Select(x => x.ToString(CultureInfo.InvariantCulture)))))).Select(AutomodRuleJson).ToList();
        var empty = Array.Empty<object>();
        return Results.Json(new { audit_log_entries=entries,users,integrations,webhooks,guild_scheduled_events=guildScheduledEvents,threads,application_commands=empty,auto_moderation_rules=autoModerationRules });
    }

    private static List<long> TargetIds(List<Dictionary<string, object?>> entries, params int[] actions)
    {
        var result = new List<long>();
        foreach (var entry in entries)
        {
            if (!int.TryParse(Convert.ToString(entry["action_type"], CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var action) || !actions.Contains(action)) continue;
            if (long.TryParse(Convert.ToString(entry["target_id"], CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var target) && target > 0 && !result.Contains(target))
                result.Add(target);
        }
        return result;
    }

    // discord-oss AutomodRule.toJSON(): the audit-log target document, in that exact key order.
    // Nullable columns are normalized the way the entity defaults them (metadata {}, lists []).
    private static Dictionary<string, object?> AutomodRuleJson(Dictionary<string, object?> row) => new()
    {
        ["id"] = row["id"],
        ["guild_id"] = row["guild_id"],
        ["name"] = row["name"],
        ["creator_id"] = row.GetValueOrDefault("creator_id"),
        ["event_type"] = row["event_type"],
        ["trigger_type"] = row["trigger_type"],
        ["trigger_metadata"] = row.GetValueOrDefault("trigger_metadata") ?? JsonSerializer.SerializeToElement(new { }),
        ["actions"] = row["actions"],
        ["enabled"] = row["enabled"],
        ["exempt_roles"] = row.GetValueOrDefault("exempt_roles") ?? JsonSerializer.SerializeToElement(Array.Empty<string>()),
        ["exempt_channels"] = row.GetValueOrDefault("exempt_channels") ?? JsonSerializer.SerializeToElement(Array.Empty<string>()),
        ["position"] = row["position"],
    };

    private static async Task<IResult> ReadBans(Request r,bool single,bool search)
    {
        await r.GuildPermission(r.Guild,Ban);
        string? query = search ? r.Query("query") : null;
        if (search && (string.IsNullOrWhiteSpace(query) || query.Length > 32)) throw Invalid("query must contain 1–32 characters");
        // discord-oss bans.ts: list default/max 1000; search default/max 10.
        int limit = search ? r.QueryInt("limit",10,1,10) : r.QueryInt("limit",1000,1,1000);
        static bool Snowflake(string? value) => value is { Length: > 0 and <= 20 } && value.All(char.IsAsciiDigit);
        string? after = null, before = null;
        if (!single && !search)
        {
            // Cursors are silently ignored unless they are plain snowflakes; before is only used without after.
            after = Snowflake(r.Query("after")) ? r.Query("after") : null;
            before = after == null && Snowflake(r.Query("before")) ? r.Query("before") : null;
        }
        var rows = await r.Rows("""
            SELECT TOP (@limit) b.reason,(SELECT CONVERT(varchar(20),u.id) id,u.username,u.discriminator,JSON_VALUE(u.data,'$.global_name') global_name,u.avatar,u.public_flags FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) [user]
            FROM dbo.bans b JOIN dbo.users u ON u.id=b.user_id WHERE b.guild_id=@g AND (b.executor_id IS NULL OR b.executor_id<>b.user_id)
            AND (@id IS NULL OR b.user_id=@id) AND (@q IS NULL OR CHARINDEX(@q,u.username)>0)
            AND (@after IS NULL OR b.user_id>@after) AND (@before IS NULL OR b.user_id<@before)
            ORDER BY CASE WHEN @before IS NULL THEN b.user_id END ASC,CASE WHEN @before IS NOT NULL THEN b.user_id END DESC
            """,
            ("g",r.Guild),("id",single ? r.Key("user_id") : (long?)null),("q",query),("limit",limit),
            ("after",after == null ? (long?)null : long.Parse(after, CultureInfo.InvariantCulture)),
            ("before",before == null ? (long?)null : long.Parse(before, CultureInfo.InvariantCulture)));
        if (single) return Results.Json(rows.FirstOrDefault() ?? throw Missing(10026,"Ban"));
        if (before != null) rows.Reverse();  // before-only pages are read DESC then flipped back to ASC
        return Results.Json(rows);
    }

    private sealed record BannedUser(long Id, Dictionary<string,object?> User, bool Removed);

    private static async Task<IResult> BanUsers(Request r,bool bulk)
    {
        var body = await r.Body(!bulk);
        string? reason = Text(body,"reason",512);
        // discord-oss auditLogReason: the header wins over the body reason (and is URL-decoded).
        if (r.Http.Request.Headers.TryGetValue("X-Audit-Log-Reason", out var headerReason))
            reason = Uri.UnescapeDataString(headerReason.ToString());
        int days = Number(body,"delete_message_days",0,0,7);
        int seconds = days == 0 ? Number(body,"delete_message_seconds",0,0,604800) : days*86400;
        await r.Begin();
        await r.GuildPermission(r.Guild,bulk ? Ban | ManageGuild : Ban);
        string[] ids = bulk ? IdArray(body,"user_ids",await r.Setting("limits_guild_maxBulkBanUsers",200)) : [Id(r.Key("user_id"))];
        if (ids.Length==0) throw Invalid("user_ids is required");
        var store = new GuildStore(r.Db,r.Tx,r.Ct);
        var me = (await ChannelAccess.GuildAsync(store,r.User,r.Guild))!;
        await using var ctx = EfCommunityReads.Bound(r.Db, r.Tx);
        var failed = new List<string>();
        var banned = new List<BannedUser>();
        var deleted = new List<(long Channel,string[] Ids)>();
        foreach (string value in ids)
        {
            long target = ParseId(value,"user_id");
            var targetRole = await ChannelAccess.GuildAsync(store,target,r.Guild);
            // discord-oss bans.ts: banning yourself as owner is 403, banning the owner is 400.
            if (targetRole?.Owner == true)
            {
                if (target == r.User) throw Forbidden();
                if (!bulk) throw new Failure(400,0,"You can't ban the owner");
                failed.Add(value); continue;
            }
            if (target != r.User && !me.Owner && targetRole != null && targetRole.Highest >= me.Highest)
            {
                if (!bulk) throw Forbidden();
                failed.Add(value); continue;
            }
            if (await r.Scalar("SELECT 1 FROM dbo.bans WITH (UPDLOCK,HOLDLOCK) WHERE guild_id=@g AND user_id=@u",("g",r.Guild),("u",target)) != null)
            { if (bulk) failed.Add(value); continue; }
            var user = await EfCommunityReads.PublicUser(ctx, target, r.Ct);
            if (user == null) { if (!bulk) throw Missing(10013,"User"); failed.Add(value); continue; }
            // Single-statement INSERT on the shared connection inside the serializable transaction.
            ctx.Bans.Add(new Data.Entities.Ban { Id = r.Next(), GuildId = r.Guild, UserId = target, ExecutorId = r.User, Reason = reason });
            await ctx.SaveChangesAsync(r.Ct);
            bool removed = await RemoveCommunityMember(r,target);
            if (removed) await r.Execute("""
                DELETE dbo.voice_states WHERE guild_id=@guild AND user_id=@u;
                UPDATE dbo.users SET primary_guild=NULL WHERE id=@u AND JSON_VALUE(primary_guild,'$.identity_guild_id')=@g
                """,("u",target),("g",Id(r.Guild)),("guild",r.Guild));
            // deleteRecentMessages: purge the target's messages in the window, then announce one bulk delete per channel.
            if (seconds != 0)
            {
                var rows = await r.Rows("""
                    SELECT m.id,m.channel_id FROM dbo.messages m WHERE m.guild_id=@g AND m.[timestamp]>DATEADD(second,-@secs,SYSUTCDATETIME())
                    AND m.author_id=@u AND m.channel_id IS NOT NULL
                    """,("g",r.Guild),("secs",seconds),("u",target));
                foreach(var group in rows.GroupBy(x=>ParseId((string)x["channel_id"]!,"channel_id")))
                {
                    var messageIds=group.Select(x=>(string)x["id"]!).ToArray();
                    await r.Execute("""
                        DELETE dbo.messages WHERE guild_id=@g AND channel_id=@c AND id IN (SELECT TRY_CONVERT(bigint,value) FROM OPENJSON(@ids));
                        UPDATE dbo.channels SET last_message_id=(SELECT MAX(id) FROM dbo.messages WHERE channel_id=@c AND (flags & 64)=0),
                           message_count=CASE WHEN type NOT IN(10,11,12) THEN message_count WHEN message_count>@n THEN message_count-@n ELSE 0 END WHERE id=@c
                        """,("g",r.Guild),("c",group.Key),("ids",JsonSerializer.Serialize(messageIds)),("n",messageIds.Length));
                    deleted.Add((group.Key,messageIds));
                }
            }
            if (target != r.User) await r.Audit(r.Guild,target,22,reason,
                options: seconds == 0 ? null : new { delete_member_days = Math.Round(seconds/86400d, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture) });
            banned.Add(new(target,user,removed));
        }
        if (bulk && banned.Count == 0) throw new Failure(400,500000,"Failed to ban users");
        await r.Commit();
        foreach (var (channel,messages) in deleted)
            await r.Publish(r.Guild,"MESSAGE_DELETE_BULK",new { guild_id=Id(r.Guild), channel_id=Id(channel), ids=messages },(long)GuildPerm.View,channel);
        foreach (var ban in banned)
        {
            if (ban.Removed) await MemberRemovalEvent(r,ban.Id,ban.User);
            await r.Publish(r.Guild,"GUILD_BAN_ADD",new { guild_id=Id(r.Guild),user=ban.User,delete_message_secs=seconds },Ban);
        }
        return bulk ? Results.Json(new { banned_users=banned.Select(b => Id(b.Id)),failed_users=failed }) : Results.NoContent();
    }
    private static async Task<bool> RemoveCommunityMember(Request r,long target)
    {
        // Two single statements over the shared connection (uncommitted serializable state stays
        // observable); the conditional decrement matches the raw CASE WHEN member_count>0 form.
        await using var ctx = EfCommunityReads.Bound(r.Db, r.Tx);
        int n = await ctx.Members.Where(m => m.Id == target && m.GuildId == r.Guild).ExecuteDeleteAsync(r.Ct);
        if (n<=0) return false;
        await ctx.Guilds.Where(g => g.Id == r.Guild)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.MemberCount, x => x.MemberCount > 0 ? x.MemberCount - 1 : 0), r.Ct);
        return true;
    }
    private static async Task MemberRemovalEvent(Request r,long target,Dictionary<string,object?> user)
    {
        r.Events.PublishToUser(target,"GUILD_DELETE",new { id=Id(r.Guild) });
        await r.Publish(r.Guild,"GUILD_MEMBER_REMOVE",new { guild_id=Id(r.Guild),user });
    }
    private static async Task<IResult> Unban(Request r)
    {
        long target = r.Key("user_id");
        await r.Begin();
        await r.GuildPermission(r.Guild,Ban);
        await using var ctx = EfCommunityReads.Bound(r.Db, r.Tx);
        // Single-statement DELETE over the shared connection; rowcount gates the Unknown Ban error.
        // discord-oss bans.ts DELETE finds the row by (guild_id,user_id) and deletes it; there is
        // no self-ban/executor filter on the unban path.
        if (await ctx.Bans.Where(b => b.GuildId == r.Guild && b.UserId == target)
            .ExecuteDeleteAsync(r.Ct)==0) throw Missing(10026,"Ban");
        var user = (await EfCommunityReads.PublicUsers(ctx, [target], r.Ct)).Single();
        await r.Audit(r.Guild,target,23);
        await r.Commit();
        await r.Publish(r.Guild,"GUILD_BAN_REMOVE",new { guild_id=Id(r.Guild),user },Ban);
        return Results.NoContent();
    }

    private static async Task<IResult> Prune(Request r,bool apply)
    {
        int days = r.QueryInt("days",7,1,30);
        var roles = (r.Query("include_roles") ?? "").Split(',',StringSplitOptions.RemoveEmptyEntries).Select(v=>Id(ParseId(v,"include_roles"))).ToArray();
        bool computePruneCount = true;
        if (apply)
        {
            var body = await r.Body(true);
            days = Number(body,"days",days,1,30);
            if (body.TryGetProperty("include_roles",out _)) roles = IdArray(body,"include_roles",250);
            computePruneCount = !(body.TryGetProperty("compute_prune_count",out var compute) && compute.ValueKind==JsonValueKind.False);
            await r.Begin();
            await r.Right(33);
        }
        await r.GuildPermission(r.Guild,Kick);
        var auth = (await ChannelAccess.GuildAsync(new GuildStore(r.Db,r.Tx,r.Ct),r.User,r.Guild))!;
        long cutoff = (DateTimeOffset.UtcNow.AddDays(-days).ToUnixTimeMilliseconds()-1420070400000L) << 22;
        // discord-oss prune.ts inactiveMembers(): only members that joined before the cutoff, whose
        // every non-@everyone role is in include_roles, and below the caller's highest role. The
        // caller is excluded implicitly (their own highest role is never < highest); keep the
        // explicit m.id<>@u guard since @u's role max can tie @highest.
        var cutoffDate = DateTime.UtcNow.AddDays(-days);
        var targets = await r.Rows($"""
            SELECT {PublicUserFields} FROM dbo.members m JOIN dbo.users u ON u.id=m.id JOIN dbo.guilds g ON g.id=m.guild_id
            WHERE g.id=@g AND m.id<>g.owner_id AND m.id<>@u AND m.joined_at<@date
              AND (m.last_message_id IS NULL OR m.last_message_id<@cutoff)
              AND (@all=1 OR NOT EXISTS(SELECT 1 FROM dbo.member_roles mr JOIN dbo.roles ro ON ro.id=mr.role_id
                    WHERE mr.[index]=m.[index] AND ro.id<>g.id
                      AND NOT EXISTS(SELECT 1 FROM OPENJSON(@roles) j WHERE TRY_CONVERT(bigint,j.value)=mr.role_id)))
              AND (@owner=1 OR COALESCE((SELECT MAX(ro.position) FROM dbo.member_roles mr JOIN dbo.roles ro ON ro.id=mr.role_id WHERE mr.[index]=m.[index]),0)<@highest)
            """,("g",r.Guild),("u",r.User),("roles",JsonSerializer.Serialize(roles)),("all",roles.Length==0),("owner",auth.Owner),("highest",auth.Highest),("cutoff",cutoff),("date",cutoffDate));
        if (!apply) return Results.Json(new { pruned=targets.Count });
        foreach (var user in targets) await RemoveCommunityMember(r,ParseId(user["id"] as string,"id"));
        await r.Audit(r.Guild,null,21,options:new { delete_member_days=days.ToString(),members_removed=targets.Count.ToString() });
        await r.Commit();
        foreach (var user in targets) await MemberRemovalEvent(r,ParseId(user["id"] as string,"id"),user);
        // discord-oss prune.ts POST: { pruned } or { pruned: null } when compute_prune_count=false.
        return Results.Json(new { pruned=computePruneCount ? (int?)targets.Count : null });
    }
}
