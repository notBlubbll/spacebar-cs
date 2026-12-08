// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 DM collection helpers not yet covered
// by Chat/DirectMessages.cs: src/api/routes/users/@me/dms/#user_id.ts (open-or-fetch), channels.ts:102-128
// (bulk-leave), channels/recipients/@me/batch-reject.ts, and channels/#channel_id/blocked-user-warning-dismissal.ts.
// Same partial class as DirectMessages.cs, so this reuses its Dms()/WithoutRecipient() projections and the
// shared Request/Channel/ChatError plumbing from ChatEndpoints.cs instead of duplicating them. Not wired
// from Program.cs by this agent -- see .opencode-findings/chat-accounts-extra-implementation.md for the
// exact app.MapDmHelpers() line.
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    public static void MapDmHelpers(this WebApplication app)
    {
        void Map(string method, string path, Func<Request, Task<IResult>> handler) =>
            app.MapMethods(path, [method], (Func<HttpContext, Task<IResult>>)(http => Run(http, handler)));
        Map("GET", "/api/users/@me/dms/{userId}", OpenDmWith);
        Map("POST", "/api/users/@me/channels/bulk-leave", BulkLeaveDms);
        Map("PUT", "/api/channels/recipients/@me/batch-reject", BatchRejectDms);
        Map("POST", "/api/channels/{channelId}/blocked-user-warning-dismissal", BlockedUserWarningDismissal);
    }

    // GET /users/@me/dms/{userId}: fetch (never create) the caller's existing 1:1 DM with that user.
    // DmChannelDTO.from excludes the caller even when the channel is closed in their sidebar.
    private static async Task<IResult> OpenDmWith(Request r)
    {
        if (!long.TryParse(r.Route("userId"), System.Globalization.NumberStyles.None, null, out long target) || target == r.User)
            throw new ChatError(404, 10003, "Unknown Channel");
        // Plain TOP(1) 1:1 DM lookup on the request's own connection. No recipient-count filter: the
        // raw query returns the lowest channel id shared by the two users.
        long? id;
        await using (var ef = EfChatReads.Bound(r.Db))
            id = await ef.Channels.Where(c => c.GuildId == null && c.Type == 1
                    && ef.Recipients.Any(rc => rc.ChannelId == c.Id && rc.UserId == r.User)
                    && ef.Recipients.Any(rc => rc.ChannelId == c.Id && rc.UserId == target))
                .OrderBy(c => c.Id).Select(c => (long?)c.Id).FirstOrDefaultAsync(r.Ct);
        if (id == null) throw new ChatError(404, 10003, "Unknown Channel");
        var dto = WithoutRecipient((await Dms(r, id, null)).Single(), r.User);
        // Plain channel read on the request's own connection. The timestamp is an ISO string, like Utc().
        (int Flags, DateTime? Enabled)? channelFields;
        await using (var flags = EfChatReads.Bound(r.Db))
            channelFields = await EfChatReads.ChannelFlags(flags, r.Ct, id.Value);
        if (channelFields is null) throw new ChatError(404, 10003, "Unknown Channel");
        string? enabled = channelFields.Value.Enabled is DateTime at ? DateTime.SpecifyKind(at, DateTimeKind.Utc).ToString("O") : null;
        dto["flags"] = channelFields.Value.Flags;
        dto["e2ee_enabled_at"] = enabled;
        return Results.Json(dto);
    }

    // Shared leave-one-group-dm step for bulk-leave: same effect as ChangeRecipient's DELETE branch
    // restricted to the caller removing themselves (no permission gate -- you may always leave).
    private static async Task LeaveGroupDm(Request r, long channelId, long? owner)
    {
        await using var ef = EfChatReads.Bound(r.Db);
        var recipients = (await ef.Recipients.Where(rc => rc.ChannelId == channelId)
            .Select(rc => rc.UserId).ToListAsync(r.Ct)).ToHashSet();
        if (!recipients.Remove(r.User)) return;
        var ch = new Channel(channelId, null, 3, owner, false, 0);
        var before = (await Dms(r, channelId, null)).Single();
        await ef.Recipients.Where(rc => rc.ChannelId == channelId && rc.UserId == r.User).ExecuteDeleteAsync(r.Ct);
        r.NotifyUser(r.User, "CHANNEL_DELETE", WithoutRecipient(before, r.User));
        if (recipients.Count == 0)
        {
            await ef.Channels.Where(c => c.Id == channelId).ExecuteDeleteAsync(r.Ct);
            return;
        }
        if (owner == r.User)
        {
            await ef.Channels.Where(c => c.Id == channelId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.OwnerId, recipients.Min()), r.Ct);
            var after = (await Dms(r, channelId, null)).Single();
            foreach (var u in recipients) r.NotifyUser(u, "CHANNEL_UPDATE", WithoutRecipient(after, u), ch);
        }
        var who = (await ef.Users.Where(u => u.Id == r.User)
            .Select(u => new { u.Id, u.Username, u.Discriminator, u.Avatar, u.Bot, u.PublicFlags })
            .ToListAsync(r.Ct)).Select(u => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = Id(u.Id), ["username"] = u.Username, ["discriminator"] = u.Discriminator,
                ["avatar"] = u.Avatar, ["bot"] = u.Bot, ["public_flags"] = u.PublicFlags
            }).SingleOrDefault();
        r.Notify(ch, "CHANNEL_RECIPIENT_REMOVE", new { channel_id = Id(channelId), user = who });
    }

    // POST /users/@me/channels/bulk-leave: leave every listed group DM the caller belongs to; unlisted
    // or non-group-DM/non-member ids are silently ignored, matching upstream's filtered query.
    private static async Task<IResult> BulkLeaveDms(Request r)
    {
        var body = await r.Body();
        var requested = ArrayField(body, "channel_ids");
        if (requested.Count is < 1 or > 1000) throw Invalid("Expected 1 to 1000 channel_ids");
        var ids = requested.Select(x => Snowflake(x?.ToString(), "channel_ids", true)).Distinct().ToList();
        if (ids.Count == 0) return Results.NoContent();
        var channels = await r.Rows("""
            SELECT c.id,c.owner_id FROM dbo.channels c WHERE c.type=3 AND c.id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@ids))
              AND EXISTS(SELECT 1 FROM dbo.recipients x WHERE x.channel_id=c.id AND x.user_id=@u)
            """, row => (Id: row.GetInt64(0), Owner: Long(row, 1)), ("@ids", Ids(ids)), ("@u", r.User));
        foreach (var (channelId, owner) in channels) await LeaveGroupDm(r, channelId, owner);
        return Results.NoContent();
    }

    // PUT /channels/recipients/@me/batch-reject: decline a batch of pending 1:1 DMs (hide them from
    // the caller's own sidebar) without affecting the other party, same as ChangeRecipient's self-close.
    private static async Task<IResult> BatchRejectDms(Request r)
    {
        var body = await r.Body();
        var ids = ArrayField(body, "channel_ids").Select(x => x?.ToString()).Where(x => x != null)
            .Take(100).Select(x => Snowflake(x!, "channel_ids", true)).Distinct().ToList();
        if (ids.Count == 0) return Results.NoContent();
        var channels = await r.Rows("""
            SELECT c.id FROM dbo.channels c WHERE c.type=1 AND c.id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@ids))
              AND EXISTS(SELECT 1 FROM dbo.recipients x WHERE x.channel_id=c.id AND x.user_id=@u)
            """, row => row.GetInt64(0), ("@ids", Ids(ids)), ("@u", r.User));
        foreach (long channelId in channels)
        {
            var before = (await Dms(r, channelId, null)).Single();
            // Single-statement close on the request's own connection.
            await using (var ef = EfChatReads.Bound(r.Db))
                await EfChatReads.CloseRecipient(ef, r.Ct, channelId, r.User);
            r.NotifyUser(r.User, "CHANNEL_DELETE", WithoutRecipient(before, r.User));
        }
        return Results.NoContent();
    }

    // POST /channels/{channelId}/blocked-user-warning-dismissal: per-recipient flag on a group DM
    // (dbo.recipients.blocked_user_warning_dismissed, added in Database/0019_chat_accounts_extra.sql).
    private static async Task<IResult> BlockedUserWarningDismissal(Request r)
    {
        int affected = await r.Execute("""
            UPDATE rc SET blocked_user_warning_dismissed=1 FROM dbo.recipients rc JOIN dbo.channels c ON c.id=rc.channel_id
            WHERE c.type=3 AND rc.channel_id=@c AND rc.user_id=@u
            """, ("@c", r.ChannelId), ("@u", r.User));
        if (affected == 0) throw new ChatError(404, 10003, "Unknown Channel");
        return Results.NoContent();
    }
}
