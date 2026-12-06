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

    private static async Task<IResult> AuditLog(Request r)
    {
        await r.GuildPermission(r.Guild,ViewAudit);
        long? Filter(string name) => r.Query(name) is string v ? ParseId(v,name) : null;
        long? before = Filter("before"), after = before.HasValue ? null : Filter("after");
        int limit = Math.Min(100,r.QueryInt("limit",50,1,int.MaxValue));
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
        var empty = Array.Empty<object>();
        return Results.Json(new { audit_log_entries=entries,users,integrations=empty,webhooks=empty,guild_scheduled_events=empty,threads=empty,application_commands=empty,auto_moderation_rules=empty });
    }

    private static async Task<IResult> ReadBans(Request r,bool single,bool search)
    {
        await r.GuildPermission(r.Guild,Ban);
        string? query = search ? r.Query("query") : null;
        if (search && (string.IsNullOrWhiteSpace(query) || query.Length > 32)) throw Invalid("query must contain 1–32 characters");
        int limit = search ? r.QueryInt("limit",10,1,10) : r.QueryInt("limit",int.MaxValue,1,int.MaxValue);
        var rows = await r.Rows("""
            SELECT TOP (@limit) b.reason,(SELECT CONVERT(varchar(20),u.id) id,u.username,u.discriminator,u.avatar,u.public_flags FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) [user]
            FROM dbo.bans b JOIN dbo.users u ON u.id=b.user_id WHERE b.guild_id=@g AND (b.executor_id IS NULL OR b.executor_id<>b.user_id)
            AND (@id IS NULL OR b.user_id=@id) AND (@q IS NULL OR CHARINDEX(@q,u.username)>0) ORDER BY b.user_id
            """,("g",r.Guild),("id",single ? r.Key("user_id") : (long?)null),("q",query),("limit",limit));
        if (single) return Results.Json(rows.FirstOrDefault() ?? throw Missing(10026,"Ban"));
        return Results.Json(rows);
    }

    private sealed record BannedUser(long Id, Dictionary<string,object?> User, bool Removed);

    private static async Task<IResult> BanUsers(Request r,bool bulk)
    {
        var body = await r.Body(!bulk);
        string? reason = Text(body,"reason",512);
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
        foreach (string value in ids)
        {
            long target = ParseId(value,"user_id");
            var targetRole = await ChannelAccess.GuildAsync(store,target,r.Guild);
            if (targetRole?.Owner == true || (target != r.User && !me.Owner && targetRole != null && targetRole.Highest >= me.Highest))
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
            if (target != r.User) await r.Audit(r.Guild,target,22,reason);
            banned.Add(new(target,user,removed));
        }
        if (bulk && banned.Count == 0) throw new Failure(400,500000,"Failed to ban users");
        await r.Commit();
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
        if (await ctx.Bans.Where(b => b.GuildId == r.Guild && b.UserId == target && (b.ExecutorId == null || b.ExecutorId != b.UserId))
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
        if (apply)
        {
            var body = await r.Body(true);
            days = Number(body,"days",days,1,30);
            if (body.TryGetProperty("include_roles",out _)) roles = IdArray(body,"include_roles",250);
            await r.Begin();
            await r.Right(33);
        }
        await r.GuildPermission(r.Guild,Kick);
        var auth = (await ChannelAccess.GuildAsync(new GuildStore(r.Db,r.Tx,r.Ct),r.User,r.Guild))!;
        long cutoff = (DateTimeOffset.UtcNow.AddDays(-days).ToUnixTimeMilliseconds()-1420070400000L) << 22;
        var targets = await r.Rows($"""
            SELECT {PublicUserFields} FROM dbo.members m JOIN dbo.users u ON u.id=m.id JOIN dbo.guilds g ON g.id=m.guild_id
            WHERE g.id=@g AND m.id<>g.owner_id AND m.id<>@u AND (m.last_message_id IS NULL OR m.last_message_id<@cutoff)
              AND (@all=1 OR EXISTS(SELECT 1 FROM dbo.member_roles mr JOIN OPENJSON(@roles) j ON TRY_CONVERT(bigint,j.value)=mr.role_id WHERE mr.[index]=m.[index]))
              AND (@owner=1 OR COALESCE((SELECT MAX(ro.position) FROM dbo.member_roles mr JOIN dbo.roles ro ON ro.id=mr.role_id WHERE mr.[index]=m.[index]),0)<@highest)
            """,("g",r.Guild),("u",r.User),("roles",JsonSerializer.Serialize(roles)),("all",roles.Length==0),("owner",auth.Owner),("highest",auth.Highest),("cutoff",cutoff));
        if (!apply) return Results.Json(new { pruned=targets.Count });
        foreach (var user in targets) await RemoveCommunityMember(r,ParseId(user["id"] as string,"id"));
        await r.Audit(r.Guild,null,21,options:new { delete_member_days=days.ToString(),members_removed=targets.Count.ToString() });
        await r.Commit();
        foreach (var user in targets) await MemberRemovalEvent(r,ParseId(user["id"] as string,"id"),user);
        return Results.Json(new { purged=targets.Count });
    }
}
