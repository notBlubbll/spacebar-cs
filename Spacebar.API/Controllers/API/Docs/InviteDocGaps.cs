// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/resources/invite.mdx
// (https://docs.discord.food/resources/invite, discord-userdoccers master).
//
// Every RouteHeader on the page already has a counterpart in this port:
//   GET    /invites/{invite.code}                          Community/Invites.cs GetInvite
//   GET    /invites/{invite.code}/friend-members           Extras/MissingClientRoutes.cs (hub)
//   GET    /invites/{invite.code}/target-users             Community/InviteTargetUsers.cs
//   PUT    /invites/{invite.code}/target-users             Community/InviteTargetUsers.cs
//   GET    /invites/{invite.code}/target-users/job-status  Community/InviteTargetUsers.cs
//   POST   /invites/{invite.code}                          Community/Invites.cs JoinInvite
//   DELETE /invites/{invite.code}                          Community/Invites.cs DeleteInvite
//   GET    /guilds/{guild.id}/invites                      Community/Invites.cs ListInvites
//   GET    /channels/{channel.id}/invites                  Community/Invites.cs ListInvites
//   POST   /channels/{channel.id}/invites                  Community/Invites.cs CreateInvite
//   GET    /users/@me/invites                              NetworkInvites.cs ListOrRevoke
//   POST   /users/@me/invites                              NetworkInvites.cs Create
//   DELETE /users/@me/invites                              NetworkInvites.cs ListOrRevoke
//
// The remaining documented differences are filled here without touching the
// existing controllers:
//   GET    /invites/{code}               with_counts / with_permissions gating, invite
//                                        types 1 (group DM) and 2 (friend), guild
//                                        scheduled event and activity, and the
//                                        documented field set.
//   GET    /invites/{code}/friend-members { friend_member_ids: snowflake[] } (the hub's
//                                        canary handler answers full user objects).
//   DELETE /invites/{code}              returns the invite metadata object (the existing
//                                        handler answers { invite }), and covers group DM
//                                        and friend invites.
//   DELETE /users/@me/invites            returns the revoked friend invite objects.
//
// The first three are registered with a {code:regex(\D)} constraint: a code that
// contains a non-digit is an invite code, while digit-only values stay with the
// legacy routes (the same override pattern as EntitlementDocGaps.cs). The user
// invite alias has no parameter to constrain, so its documented DELETE response
// is answered by a small middleware that only intercepts that one method/path.
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static class InviteDocGapsEndpoints
{
    public static void Map(WebApplication app) => CommunityEndpoints.MapInviteDocGaps(app);
}

public static partial class CommunityEndpoints
{
    private const int FriendInviteMaxAgeSeconds = 7 * 24 * 60 * 60;
    private const string DocInviteCode = @"/invites/{code:regex(\D)}";

    internal static void MapInviteDocGaps(WebApplication app)
    {
        var api = app.MapGroup("/api");
        Route(api, "GET", DocInviteCode + "/friend-members", FriendMembers);
        Route(api, "GET", DocInviteCode, GetInviteDocumented, anonymous: true);
        Route(api, "DELETE", DocInviteCode, DeleteInviteDocumented);
        app.Use(async (http, next) => await RevokeUserInvites(http, next));
    }

    // ---------------------------------------------------------------------------
    // GET /invites/{code}/friend-members
    // ---------------------------------------------------------------------------

    private static async Task<IResult> FriendMembers(Request r)
    {
        var raw = (await r.Rows("SELECT guild_id FROM dbo.invites i WHERE i.code=@code AND " + ActiveInvite, ("code", r.Param("code"))))
            .SingleOrDefault();
        if (raw == null)
        {
            // Friend invites live in their own table; the documented answer is empty.
            if (await r.Scalar("SELECT 1 FROM dbo.friend_invites WHERE code=@code", ("code", r.Param("code"))) != null)
                return Results.Json(new { friend_member_ids = Array.Empty<string>() });
            throw Missing(10006, "Invite");
        }
        // Group DM invites have no guild; the documented answer is always empty.
        if (raw["guild_id"] is not string guildText)
            return Results.Json(new { friend_member_ids = Array.Empty<string>() });
        long guild = ParseId(guildText, "guild_id");
        var ids = await r.Rows("""
            SELECT DISTINCT rel.to_id
            FROM dbo.relationships rel
            JOIN dbo.members m ON m.id=rel.to_id AND m.guild_id=@g
            WHERE rel.from_id=@u AND rel.type=1
            ORDER BY rel.to_id
            """, ("g", guild), ("u", r.User));
        return Results.Json(new { friend_member_ids = ids.Select(row => Id(Convert.ToInt64(row["to_id"], CultureInfo.InvariantCulture))).ToArray() });
    }

    // ---------------------------------------------------------------------------
    // GET /invites/{code}
    // ---------------------------------------------------------------------------

    private static async Task<IResult> GetInviteDocumented(Request r)
    {
        string code = r.Param("code");
        var raw = await InviteRow(r, code);
        if (raw != null)
        {
            // InviteRow resolves an uppercase vanity code to its lowercase row.
            code = raw["code"] as string ?? code;
            if (raw["guild_id"] is string guildText)
            {
                long guild = ParseId(guildText, "guild_id");
                var invite = await PublicInvite(r, code);
                bool withCounts = r.Query("with_counts") == "true", withPermissions = r.Query("with_permissions") == "true";
                // ^1: counts only with with_counts; ^3: is_nickname_changeable only with with_permissions;
                // ^2 new_member/show_verification_form only on Accept Invite.
                if (!withCounts) { invite.Remove("approximate_member_count"); invite.Remove("approximate_presence_count"); }
                invite.Remove("new_member");
                invite.Remove("show_verification_form");
                if (withPermissions) invite["is_nickname_changeable"] = await NicknameChangeable(r, guild);
                else invite.Remove("is_nickname_changeable");
                if (raw["target_user_type"] is int targetType) invite["target_type"] = targetType;
                if (raw["target_user_id"] is string targetUser) invite["target_user"] = await InvitePartialUser(r, ParseId(targetUser, "target_user_id"));
                if (r.Query("guild_scheduled_event_id") is string eventText
                    && long.TryParse(eventText, NumberStyles.None, CultureInfo.InvariantCulture, out long eventId) && eventId > 0)
                    await AttachScheduledEvent(r, invite, guild, eventId);
                // Same activity contract as GetInvite: only for "true" on a guild invite.
                if (r.Query("with_activity") == "true") invite["activity"] = await InviteActivity(r, guild, code);
                // with_games: the guild profile carries the resolved games only when asked for.
                if (r.Query("with_games") == "true") await AttachGames(r, invite);
                return Results.Json(invite);
            }
            var group = await GroupInviteDocument(r, code, raw, withRecipients: r.Query("with_counts") == "true");
            if (r.Query("with_counts") == "true"
                && group["channel"] is Dictionary<string, object?> groupChannel
                && groupChannel["recipients"] is List<Dictionary<string, object?>> groupRecipients)
                group["approximate_member_count"] = groupRecipients.Count;
            return Results.Json(group);
        }
        var friend = await ActiveFriendInvite(r, code);
        if (friend != null)
        {
            return Results.Json(new Dictionary<string, object?>
            {
                ["code"] = code, ["type"] = 2, ["channel"] = null,
                ["inviter"] = await InvitePartialUser(r, ParseId(friend["user_id"] as string, "user_id")),
                ["flags"] = 0, ["expires_at"] = friend["expires_at"]
            });
        }
        throw Missing(10006, "Invite");
    }

    // Discord's Invite.resolveCode: an exact code wins, otherwise a lowercase vanity code.
    private static async Task<Dictionary<string, object?>?> InviteRow(Request r, string code)
    {
        var row = (await r.Rows("""
            SELECT code,guild_id,channel_id,inviter_id,created_at,expires_at,temporary,uses,max_age,max_uses,
                   target_user_id,target_user_type,vanity_url,flags,role_ids
            FROM dbo.invites i WHERE i.code=@code AND
            """ + ActiveInvite, ("code", code))).SingleOrDefault();
        if (row != null || code == code.ToLowerInvariant()) return row;
        string lower = code.ToLowerInvariant();
        if (await r.Scalar("SELECT 1 FROM dbo.invites WHERE code=@code AND vanity_url=1", ("code", lower)) == null) return null;
        return (await r.Rows("""
            SELECT code,guild_id,channel_id,inviter_id,created_at,expires_at,temporary,uses,max_age,max_uses,
                   target_user_id,target_user_type,vanity_url,flags,role_ids
            FROM dbo.invites i WHERE i.code=@code AND
            """ + ActiveInvite, ("code", lower))).SingleOrDefault();
    }

    private static async Task<Dictionary<string, object?>?> ActiveFriendInvite(Request r, string code) =>
        (await r.Rows("SELECT code,uses,max_uses,expires_at,created_at,user_id FROM dbo.friend_invites WHERE code=@code AND uses<max_uses AND expires_at>SYSUTCDATETIME()",
            ("code", code))).SingleOrDefault();

    // @everyone's CHANGE_NICKNAME bit (26) in the invite's guild.
    private static async Task<bool> NicknameChangeable(Request r, long guild)
    {
        var permissions = await r.Scalar("SELECT permissions FROM dbo.roles WHERE guild_id=@g AND id=@g", ("g", guild));
        return ulong.TryParse(permissions?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var bits) && (bits & (1UL << 26)) != 0;
    }

    private static async Task AttachScheduledEvent(Request r, Dictionary<string, object?> invite, long guild, long eventId)
    {
        await using var ctx = EfCommunityReads.Bound(r.Db, r.Tx);
        var item = await ctx.GuildScheduledEvents.AsNoTracking().SingleOrDefaultAsync(e => e.Id == eventId && e.GuildId == guild, r.Ct);
        if (item == null) return;
        var store = new GuildStore(r.Db, r.Tx, r.Ct);
        if (await ScheduledEventsEndpoints.CanSee(ctx, store, r.User, item, r.Ct))
            invite["guild_scheduled_event"] = await ScheduledEventsEndpoints.Serialize(ctx, item, r.Ct);
    }

    private static async Task<object?> InvitePartialUser(Request r, long? id)
    {
        if (id is not long user) return null;
        return (await r.Rows(PartialUserJson + " FROM dbo.users u WHERE u.id=@u", ("u", user))).FirstOrDefault();
    }

    // Invite object for a group DM invite (type 1); recipients are only sent with with_counts.
    private static async Task<Dictionary<string, object?>> GroupInviteDocument(Request r, string code, Dictionary<string, object?> raw, bool withRecipients)
    {
        long channelId = ParseId(raw["channel_id"] as string, "channel_id");
        var channelRow = (await r.Rows("SELECT id,type,name,icon,owner_id,flags FROM dbo.channels WHERE id=@c", ("c", channelId)))
            .SingleOrDefault() ?? throw Missing(10006, "Invite");
        var recipients = await r.Rows("""
            SELECT u.id,u.username,u.discriminator,u.avatar,JSON_VALUE(u.data,'$.global_name') global_name
            FROM dbo.recipients rc JOIN dbo.users u ON u.id=rc.user_id
            WHERE rc.channel_id=@c AND rc.closed=0 ORDER BY rc.id
            """, ("c", channelId));
        var channel = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = channelRow["id"], ["type"] = channelRow["type"], ["name"] = channelRow["name"],
            ["icon"] = channelRow["icon"], ["owner_id"] = channelRow["owner_id"], ["flags"] = channelRow["flags"]
        };
        if (withRecipients) channel["recipients"] = recipients;
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["code"] = code, ["type"] = 1, ["channel"] = channel,
            ["inviter"] = await InvitePartialUser(r, raw["inviter_id"] is string inviter ? ParseId(inviter, "inviter_id") : null),
            ["flags"] = raw["flags"], ["expires_at"] = raw["expires_at"]
        };
    }

    // ---------------------------------------------------------------------------
    // DELETE /invites/{code}
    // ---------------------------------------------------------------------------

    private static async Task<IResult> DeleteInviteDocumented(Request r)
    {
        string code = r.Param("code");
        await r.Begin();
        var raw = (await r.Rows(RawInvite, ("code", code))).SingleOrDefault();
        if (raw == null) return await DeleteFriendInvite(r, code);
        if (raw["guild_id"] is not string guildText)
        {
            // Group DM invite: only a recipient may revoke it (discord-oss invites/index.ts).
            long group = ParseId(raw["channel_id"] as string, "channel_id");
            await using (var ctx = EfCommunityReads.Bound(r.Db, r.Tx))
                if (!await ctx.Recipients.AsNoTracking().AnyAsync(x => x.ChannelId == group && x.UserId == r.User, r.Ct))
                    throw Missing(10006, "Invite");
            var groupInvite = await GroupInviteDocument(r, code, raw, withRecipients: true);
            AddMetadata(groupInvite, raw);
            await r.Execute("DELETE FROM dbo.invites WHERE code=@code", ("code", code));
            await r.Commit();
            return Results.Json(groupInvite);
        }
        long guild = ParseId(guildText, "guild_id"), channel = ParseId(raw["channel_id"] as string, "channel_id");
        if (!await r.HasGuild(guild, r.User, ManageGuild)) await r.ChannelPermission(channel, ManageChannels);
        await RequireGuildMfa(r, guild, GuildPerm.Guild);
        var invite = await PublicInvite(r, code);
        invite.Remove("new_member");
        invite.Remove("show_verification_form");
        invite.Remove("is_nickname_changeable");
        AddMetadata(invite, raw);
        await using (var del = EfCommunityReads.Bound(r.Db, r.Tx))
            await del.Invites.Where(i => i.Code == code).ExecuteDeleteAsync(r.Ct);
        await r.Audit(guild, null, 42, changes: new[] { new { key = "code", old_value = code } });
        await r.Commit();
        await r.Publish(guild, "INVITE_DELETE", new { guild_id = Id(guild), channel_id = Id(channel), code }, ManageChannels, channel);
        return Results.Json(invite);
    }

    private static async Task<IResult> DeleteFriendInvite(Request r, string code)
    {
        var friend = (await r.Rows("SELECT code,uses,max_uses,expires_at,created_at,user_id FROM dbo.friend_invites WITH (UPDLOCK,HOLDLOCK) WHERE code=@code",
            ("code", code))).SingleOrDefault();
        long? owner = friend?["user_id"] is string text ? ParseId(text, "user_id") : null;
        if (friend == null || owner != r.User) throw Missing(10006, "Invite");
        await r.Execute("DELETE FROM dbo.friend_invites WHERE code=@code", ("code", code));
        await r.Commit();
        return Results.Json(new Dictionary<string, object?>
        {
            ["code"] = code, ["type"] = 2, ["channel"] = null,
            ["inviter"] = await InvitePartialUser(r, r.User), ["flags"] = 0,
            ["expires_at"] = friend["expires_at"], ["uses"] = friend["uses"], ["max_uses"] = friend["max_uses"],
            ["max_age"] = FriendInviteMaxAgeSeconds, ["temporary"] = false, ["created_at"] = friend["created_at"]
        });
    }

    // Invite metadata object: the public invite extended by the stored row's limits.
    private static void AddMetadata(Dictionary<string, object?> invite, Dictionary<string, object?> raw)
    {
        invite["uses"] = raw["uses"];
        invite["max_uses"] = raw["max_uses"];
        invite["max_age"] = raw["max_age"];
        invite["temporary"] = raw["temporary"];
        invite["created_at"] = raw["created_at"];
    }

    // ---------------------------------------------------------------------------
    // DELETE /users/@me/invites
    // ---------------------------------------------------------------------------

    // NetworkInvites answers an empty array; the docs return the revoked friend invite
    // objects. The alias is a literal route that cannot be re-registered with a more
    // specific constraint, so only this exact method/path is intercepted here.
    private const string UserInvitesAlias = "/api/users/@me/invites";

    private static async Task RevokeUserInvites(HttpContext http, RequestDelegate next)
    {
        if (!HttpMethods.IsDelete(http.Request.Method) || http.Request.Path != UserInvitesAlias)
        {
            await next(http);
            return;
        }
        long? user = await http.RequestServices.GetRequiredService<SpacebarSessions>()
            .FindUserAsync(http.Request.Headers.Authorization.ToString(), http.RequestAborted);
        if (user is null)
        {
            await SpacebarHttp.Unauthenticated(http.Request).ExecuteAsync(http);
            return;
        }
        var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
        await using var db = await database.OpenAsync(http.RequestAborted);
        var revoked = new List<Dictionary<string, object?>>();
        await using (var select = AccountSql.Command(db, """
            SELECT code,uses,max_uses,expires_at,created_at FROM dbo.friend_invites
            WHERE user_id=@user ORDER BY created_at DESC
            """, null, ("user", user.Value)))
        await using (var reader = await select.ExecuteReaderAsync(http.RequestAborted))
            while (await reader.ReadAsync(http.RequestAborted))
                revoked.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["code"] = reader.GetString(0), ["type"] = 2, ["channel"] = null,
                    ["uses"] = reader.GetInt32(1), ["max_uses"] = reader.GetInt32(2),
                    ["max_age"] = FriendInviteMaxAgeSeconds, ["temporary"] = false,
                    ["expires_at"] = AccountSql.Utc(reader.GetValue(3)).ToString("O"),
                    ["created_at"] = AccountSql.Utc(reader.GetValue(4)).ToString("O")
                });
        await using (var delete = AccountSql.Command(db, "DELETE FROM dbo.friend_invites WHERE user_id=@user", null, ("user", user.Value)))
            await delete.ExecuteNonQueryAsync(http.RequestAborted);
        await Results.Json(revoked).ExecuteAsync(http);
    }
}
