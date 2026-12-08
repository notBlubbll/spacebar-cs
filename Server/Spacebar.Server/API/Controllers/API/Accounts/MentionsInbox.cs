// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 src/api/routes/users/@me/mentions.ts:184-205
// (DELETE .../mentions/:message_id dismissal, backed by the new dbo.mention_dismissals table from
// Database/0019_chat_accounts_extra.sql) and users/@me/message-requests/supplemental-data.ts. The GET
// mention inbox in Chat/MessageFeeds.cs excludes the caller's dismissed messages before paging.
// POST /channels/:id/blocked-user-warning-dismissal (the other route this gap list bullet names) is
// implemented in Chat/DmHelpers.cs instead, where the parent channel is a 3-party-checked chat Request
// (not duplicated here).
// Same partial class as RelationshipsIgnore.cs/AvatarGallery.cs, reusing Me()/Error()/RequireIdentity().
// Not wired from Program.cs by this agent -- see
// .opencode-findings/chat-accounts-extra-implementation.md for the exact app.MapMentionsInbox() line.
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    public static void MapMentionsInbox(this WebApplication app)
    {
        var group = app.MapGroup("/api/users/@me");
        group.AddEndpointFilter(async (context, next) =>
        {
            try { return await next(context); }
            catch (AccountError e) { return e.Result; }
        });
        group.AddEndpointFilter(RequireIdentity);
        group.MapDelete("/mentions/{messageId:long}", DismissMention);
        ChatEndpoints.MapMessageRequestPreviews(app);
    }

    // DELETE /users/@me/mentions/{messageId}: record (never un-record) a dismissal, idempotently.
    private static async Task<IResult> DismissMention(long messageId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        long me = Me(http).UserId;
        await using var db = await database.OpenAsync(ct);
        // Plain autocommit existence probe on the caller's connection.
        bool found;
        await using (var ef = EfAccountReads.Bound(db))
            found = await EfAccountReads.MessageExists(ef, messageId, ct);
        if (!found) return Error(404, 10008, "Unknown Message");
        await using (var cmd = AccountSql.Command(db, """
            INSERT INTO dbo.mention_dismissals (user_id,message_id) SELECT @u,@m
                WHERE NOT EXISTS (SELECT 1 FROM dbo.mention_dismissals WITH (UPDLOCK,HOLDLOCK) WHERE user_id=@u AND message_id=@m);
            """, null, ("u", me), ("m", messageId)))
            await cmd.ExecuteNonQueryAsync(ct);
        http.RequestServices.GetRequiredService<SpacebarEvents>()
            .PublishToUser(me, "RECENT_MENTION_DELETE", new { message_id = AccountSql.Id(messageId) });
        return Results.NoContent();
    }

}

public static partial class ChatEndpoints
{
    internal static void MapMessageRequestPreviews(WebApplication app) => app.MapGet("/api/users/@me/message-requests/supplemental-data",
        (Func<HttpContext,Task<IResult>>)(http => Run(http, MessageRequestsSupplementalData)));

    private static async Task<IResult> MessageRequestsSupplementalData(Request r)
    {
        var ids = r.Http.Request.Query["channel_ids"].Concat(r.Http.Request.Query["channel_ids[]"]).Take(25).ToArray();
        if (ids.Length == 0) return Results.Json(Array.Empty<object>());
        var rows = await r.Rows($"""
            SELECT rc.channel_id,(SELECT TOP(1) m.id FROM dbo.messages m WHERE m.channel_id=rc.channel_id AND {VisibleMessage} ORDER BY m.id DESC)
            FROM dbo.recipients rc WHERE rc.user_id=@u AND rc.channel_id IN (SELECT TRY_CONVERT(bigint,value) FROM OPENJSON(@ids))
            """, row => (Channel: row.GetInt64(0), Message: Long(row, 1)), ("@u", r.User), ("@ids", System.Text.Json.JsonSerializer.Serialize(ids)));
        var messages = await ForViewer(r, await LoadMessages(r, rows.Where(x => x.Message.HasValue).Select(x => x.Message!.Value).ToArray(), rows.Select(x => x.Channel).ToArray()));
        var byChannel = messages.ToDictionary(m => m["channel_id"]!.ToString());
        return Results.Json(rows.Select(x => new { channel_id = Id(x.Channel), message_preview = byChannel.GetValueOrDefault(Id(x.Channel)) }));
    }
}
