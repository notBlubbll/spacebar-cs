// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 archived-thread paging and the
// individual thread-member GET/PUT this slice adds on top of Community/Threads*.cs's existing
// create/search/collection-member routes (src/api/routes/channels/#channel_id/threads.ts:276-330,
// channels/#channel_id/users/@me/threads/archived/private.ts, channels/#channel_id/thread-members.ts:28,67,
// guilds/#guild_id/threads/active.ts). Same partial class as
// Community/Threads*.cs (namespace+type match merges them at compile time), so this file reuses
// their private helpers (ThreadParent, ExistingThread, ThreadMemberSelect/ReadThreadMember,
// GuildEndpoints.ThreadChannel/ThreadMemberRows, ChangeThreadMember) instead of duplicating them.
// Not wired from Program.cs by this agent (file-ownership boundary) -- see
// .opencode-findings/chat-accounts-extra-implementation.md for the exact app.MapThreadsExtra() line.
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    private const string PublicThreadTypes = "10,11";
    private const string PrivateThreadTypes = "12";

    public static void MapThreadsExtra(this WebApplication app)
    {
        void Map(string method, string path, Func<Request, Task<IResult>> handler) =>
            app.MapMethods(path, [method], (Func<HttpContext, Task<IResult>>)(async http =>
            {
                try
                {
                    var result = await Run(http, handler);
                    return result is IStatusCodeHttpResult { StatusCode: 401 } ? SpacebarHttp.Unauthenticated(http.Request) : result;
                }
                catch (GuildError error) { return error.Result; }
            }));
        Map("GET", ThreadRoute + "/threads/archived/public", r => ArchivedThreads(r, PublicThreadTypes, "public"));
        Map("GET", ThreadRoute + "/threads/archived/private", r => ArchivedThreads(r, PrivateThreadTypes, "private"));
        Map("GET", ThreadRoute + "/users/@me/threads/archived/private", r => ArchivedThreads(r, PrivateThreadTypes, "joined"));
        Map("GET", ThreadRoute + "/threads/active", ChannelActiveThreads);
        Map("GET", ThreadRoute + "/thread-members/{userId}", GetThreadMember);
        // Official spec literals: join/leave as the caller. The {userId} templates already
        // accept "@me", but the spec path is registered explicitly.
        Map("PUT", ThreadRoute + "/thread-members/@me", r => ChangeThreadMember(r, join: true));
        Map("DELETE", ThreadRoute + "/thread-members/@me", r => ChangeThreadMember(r, join: false));
        Map("PUT", ThreadRoute + "/thread-members/{userId}", r => ChangeThreadMember(r, join: true));
        Map("GET", "/api/guilds/{guildId:long}/threads/active", GuildActiveThreads);
        Map("DELETE", ThreadRoute + "/threads/ack", AckThreads);
        // threads.mdx lifecycle guards (Docs/ThreadsDocGaps.cs consolidated into ThreadsExtra.Docs.cs).
        app.Use(ThreadDocLifecycle);
    }

    // DELETE .../threads/ack: the AcknowledgeDeleteSchema route (openapi.json). It has the same
    // body and 204 as DELETE .../messages/ack (AcknowledgeDeleteSchema; read_state_type CHANNEL=0),
    // but clears the caller's read state for every thread under this parent channel.
    private static async Task<IResult> AckThreads(Request r)
    {
        var body = await r.Body();
        // messages/index.ts DELETE /ack: a version other than 2 or a non-CHANNEL read state is a
        // silent 204 no-op upstream, not an error.
        if (Integer(body, "version", -1) != 2 || Integer(body, "read_state_type", -1) != 0)
            return Results.NoContent();
        var parent = await r.GetChannel();
        // Single-statement EF DELETE over the request's own connection (same ambient scope): only
        // the caller's own read-state rows for this parent's threads are removed.
        await using var ef = EfChatReads.Bound(r.Db);
        await ef.ReadStates.Where(rs => rs.UserId == r.User && ef.Channels.Any(c =>
                c.Id == rs.ChannelId && c.ParentId == parent.Id && (c.Type == 10 || c.Type == 11 || c.Type == 12)))
            .ExecuteDeleteAsync(r.Ct);
        return Results.NoContent();
    }

    private static ChatError MissingAccess() => new(403, 50001, "Missing Access");

    // GET .../thread-members/{userId}: single-row twin of ListThreadMembers (Community/ThreadsMembers.cs),
    // same ?with_member projection via GuildEndpoints.ThreadMemberRows.
    private static async Task<IResult> GetThreadMember(Request r)
    {
        var thread = await ExistingThread(r);
        long target = r.Route("userId") == "@me" ? r.User : r.RouteId("userId");
        var row = (await r.Rows(ThreadMemberSelect + " WHERE t.id=@c AND m.id=@u", ReadThreadMember, ("@c", thread.Id), ("@u", target)))
            .SingleOrDefault() ?? throw new ChatError(404, 10007, "Unknown thread member");
        if (r.Query("with_member") == "true")
        {
            var members = await GuildEndpoints.ThreadMemberRows(r.ThreadGuild, thread.Guild!.Value, [target]);
            row["member"] = JsonSerializer.SerializeToNode(members.GetValueOrDefault(target));
        }
        return Results.Json(row);
    }

    // Shared predicate for one parent's archived threads: fixed type subset (public vs private),
    // archived=true, and the same private-thread membership-or-manager test as VisibleChildThread
    // (Community/ThreadsSearch.cs). @manager=1 for the "private" (manager) kind bypasses the
    // membership EXISTS entirely; @manager=0 for "joined" forces it to self-membership only.
    private static string ArchivedPredicate(string types) => $"""
        c.parent_id=@c AND c.guild_id=@g AND c.type IN ({types}) AND JSON_VALUE(c.thread_metadata,'$.archived')='true'
          AND (c.type<>12 OR @manager=1 OR EXISTS
            (SELECT 1 FROM dbo.thread_members t JOIN dbo.members m ON m.[index]=t.member_idx WHERE t.id=c.id AND m.id=@u AND m.guild_id=c.guild_id))
        """;

    // GET .../threads/archived/{public,private} and .../users/@me/threads/archived/private (kind
    // "joined"). Matches upstream listArchivedThreads: "private" (manager-facing, non-joined) also
    // requires MANAGE_THREADS; "joined" paginates by thread id (before=snowflake), the other two by
    // archive_timestamp (before=ISO-8601 instant).
    private static async Task<IResult> ArchivedThreads(Request r, string types, string kind)
    {
        var parent = await ThreadParent(r);
        await r.Require(parent, History);
        if (kind == "private") await r.Require(parent, GuildPerm.Threads);
        int take = int.TryParse(r.Query("limit"), out int requested) && requested != 0 ? Math.Clamp(requested, 2, 100) : 50;
        bool byId = kind == "joined";
        long? beforeId = byId && r.Query("before") is string cursor ? Snowflake(cursor, "before", true) : null;
        DateTime? beforeTime = null;
        if (!byId && r.Query("before") is string instant)
        {
            if (!DateTime.TryParse(instant, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
                return Results.Json(new { threads = Array.Empty<object>(), members = Array.Empty<object>(), has_more = false });
            beforeTime = parsed;
        }
        string order = byId ? "ORDER BY c.id DESC" : "ORDER BY TRY_CONVERT(datetime2(6),JSON_VALUE(c.thread_metadata,'$.archive_timestamp')) DESC,c.id DESC";
        string cursorPredicate = byId
            ? "AND (@beforeId IS NULL OR c.id<@beforeId)"
            : "AND (@beforeTime IS NULL OR TRY_CONVERT(datetime2(6),JSON_VALUE(c.thread_metadata,'$.archive_timestamp'))<@beforeTime)";
        var ids = await r.Rows($"SELECT TOP (@take) c.id FROM dbo.channels c WHERE {ArchivedPredicate(types)} {cursorPredicate} {order}",
            row => row.GetInt64(0), ("@c", parent.Id), ("@g", parent.Guild), ("@u", r.User),
            ("@manager", kind == "private"), ("@beforeId", beforeId), ("@beforeTime", beforeTime), ("@take", take + 1));
        bool hasMore = ids.Count > take;
        if (hasMore) ids = ids.Take(take).ToList();
        var threads = new List<GuildRow>();
        foreach (long id in ids) threads.Add(await GuildEndpoints.ThreadChannel(r.ThreadGuild, id));
        var members = await r.Rows(ThreadMemberSelect + " WHERE m.guild_id=@g AND m.id=@u AND t.id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@ids))",
            ReadThreadMember, ("@g", parent.Guild), ("@u", r.User), ("@ids", Ids(ids)));
        return Results.Json(new { threads, members, has_more = hasMore });
    }

    // GET .../threads/active: every non-archived thread of one parent visible to the caller
    // (VisibleChildThread already folds in the private-thread membership-or-manager test).
    private static async Task<IResult> ChannelActiveThreads(Request r)
    {
        var parent = await ThreadParent(r);
        bool manager = await r.Has(parent, GuildPerm.Threads);
        var ids = await r.Rows($"SELECT c.id FROM dbo.channels c WHERE {VisibleChildThread} AND JSON_VALUE(c.thread_metadata,'$.archived')<>'true'",
            row => row.GetInt64(0), ("@c", parent.Id), ("@g", parent.Guild), ("@u", r.User), ("@manager", manager));
        var threads = new List<GuildRow>();
        foreach (long id in ids) threads.Add(await GuildEndpoints.ThreadChannel(r.ThreadGuild, id));
        var members = await r.Rows(ThreadMemberSelect + " WHERE m.guild_id=@g AND m.id=@u AND t.id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@ids))",
            ReadThreadMember, ("@g", parent.Guild), ("@u", r.User), ("@ids", Ids(ids)));
        return Results.Json(new { threads, members, has_more = false });
    }

    // GET /guilds/{guildId}/threads/active: every non-archived thread in the guild whose parent is
    // visible to the caller; ChannelAccess.BitsAsync already resolves parent-channel inheritance and
    // private-thread membership for type 10/11/12 rows (Guilds/ChannelAccess.cs:130-139).
    private static async Task<IResult> GuildActiveThreads(Request r)
    {
        long guild = r.RouteId("guildId");
        // Plain membership probe on the request's own connection.
        bool member;
        await using (var membership = EfChatReads.Bound(r.Db))
            member = await EfChatReads.IsMember(membership, r.Ct, guild, r.User);
        if (!member)
            throw MissingAccess();
        var candidates = await r.Rows("""
            SELECT c.id FROM dbo.channels c WHERE c.guild_id=@g AND c.type IN (10,11,12)
              AND c.parent_id IS NOT NULL AND JSON_VALUE(c.thread_metadata,'$.archived')<>'true'
            """, row => row.GetInt64(0), ("@g", guild));
        var memo = new ChannelAccess.LoopCache();
        var store = new GuildStore(r.Db, null, r.Ct);
        var visible = new List<long>();
        foreach (long id in candidates)
            if ((await ChannelAccess.BitsAsync(store, r.User, id, memo) & View) == View) visible.Add(id);
        var threads = new List<GuildRow>();
        foreach (long id in visible) threads.Add(await GuildEndpoints.ThreadChannel(r.ThreadGuild, id));
        var members = await r.Rows(ThreadMemberSelect + " WHERE m.guild_id=@g AND m.id=@u AND t.id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@ids))",
            ReadThreadMember, ("@g", guild), ("@u", r.User), ("@ids", Ids(visible)));
        return Results.Json(new { threads, members });
    }

}
