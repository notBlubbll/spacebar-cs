// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    private const string ThreadMemberSelect = """
        SELECT t.id,m.id,t.flags,t.join_timestamp,t.muted,t.mute_config
        FROM dbo.thread_members t JOIN dbo.members m ON m.[index]=t.member_idx JOIN dbo.channels c ON c.id=t.id AND c.guild_id=m.guild_id
        """;
    private static JsonObject ReadThreadMember(Microsoft.Data.SqlClient.SqlDataReader row) => new()
    {
        ["id"] = Str(row, 0), ["user_id"] = Str(row, 1), ["flags"] = row.GetInt32(2), ["join_timestamp"] = Utc(row, 3),
        ["muted"] = row.GetBoolean(4), ["mute_config"] = Node(row, 5)
    };

    private static async Task<IResult> ListThreadMembers(Request r)
    {
        var channel = await ExistingThread(r);
        bool include = r.Query("with_member") switch { "true" => true, "false" or null => false, _ => throw Invalid("Invalid with_member") };
        int limit = include ? Math.Min(100, r.Number("limit", 50, 1, int.MaxValue)) : 50;
        long after = include && r.Query("after") is string cursor ? Snowflake(cursor, "after", true) : 0;
        var rows = await r.Rows(ThreadMemberSelect + " WHERE t.id=@c AND m.id>@after ORDER BY m.id OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY",
            ReadThreadMember, ("@c", channel.Id), ("@after", after), ("@limit", limit));
        if (include)
        {
            var members = await GuildEndpoints.ThreadMemberRows(r.ThreadGuild, channel.Guild!.Value, rows.Select(row => Snowflake(row["user_id"]!.ToString(), "user_id")));
            foreach (var row in rows) row["member"] = System.Text.Json.JsonSerializer.SerializeToNode(members.GetValueOrDefault(Snowflake(row["user_id"]!.ToString(), "user_id")));
        }
        return Results.Json(rows);
    }
    private static async Task<IResult> ChangeThreadMember(Request r, bool join)
    {
        var thread = await ExistingThread(r);
        // The literal @me routes carry no userId route value; both they and the {userId}
        // template's explicit "@me" mean the caller.
        bool self = r.Route("userId") is null or "@me";
        long target = self ? r.User : r.RouteId("userId");
        if (join && target == r.User) self = true;
        if (join && !self) await r.Require(thread, ThreadSend);
        // Removing someone else needs MANAGE_THREADS unless the caller owns the private thread
        // (discord-oss thread-members.ts delete).
        else if (!join && !self && !(thread.Type == 12 && thread.Owner == r.User)) { await r.Require(thread, GuildPerm.Threads); await RequireThreadMfa(r, thread.Guild!.Value); }
        var channel = await GuildEndpoints.ThreadChannel(r.ThreadGuild, thread.Id);
        var parent = await r.GetChannel(channel.Id("parent_id"));
        if (join && !await r.Has(parent, View, target)) throw Denied();
        // EF twin of the member probe (SELECT [index] FROM dbo.members WHERE guild_id=@g AND id=@u);
        // thread_members has no DbSet: the UPDLOCK guard and its writes below stay raw.
        int? memberIndex = await EfCommunityReads.Bound(r.Db).Members
            .Where(m => m.GuildId == thread.Guild && m.Id == target)
            .Select(m => (int?)m.Index).FirstOrDefaultAsync(r.Ct)
            ?? throw new ChatError(404, 10007, "Unknown member");
        bool exists = await r.Scalar("SELECT 1 FROM dbo.thread_members WITH (UPDLOCK,HOLDLOCK) WHERE id=@c AND member_idx=@idx", ("@c", thread.Id), ("@idx", memberIndex)) != null;
        if (!join && !exists) throw new ChatError(404, 10007, "Unknown thread member");
        if (join)
        {
            if (channel["thread_metadata"] is System.Text.Json.JsonElement meta)
            {
                if (meta.TryGetProperty("archived", out var archived) && archived.ValueKind == System.Text.Json.JsonValueKind.True &&
                    meta.TryGetProperty("locked", out var locked) && locked.ValueKind == System.Text.Json.JsonValueKind.True)
                {
                    if (!await r.Has(thread, GuildPerm.Threads)) throw new ChatError(400, 160005, "Thread is locked");
                    await RequireThreadMfa(r, thread.Guild!.Value);
                }
                if (thread.Type == 12 && !self && thread.Owner != r.User && meta.TryGetProperty("invitable", out var invitable) && invitable.ValueKind == System.Text.Json.JsonValueKind.False)
                { await r.Require(thread, GuildPerm.Threads); await RequireThreadMfa(r, thread.Guild!.Value); }
            }
            if (exists) return Results.NoContent();
            if (self && thread.Type == 12) { await r.Require(thread, GuildPerm.Threads); await RequireThreadMfa(r, thread.Guild!.Value); }
            await r.Execute("INSERT dbo.thread_members (id,member_idx,join_timestamp,muted,flags) VALUES (@c,@idx,SYSUTCDATETIME(),0,@flags)", ("@c", thread.Id), ("@idx", memberIndex), ("@flags", self ? 1 : 0));
        }
        else await r.Execute("DELETE FROM dbo.thread_members WHERE id=@c AND member_idx=@idx", ("@c", thread.Id), ("@idx", memberIndex));
        int count = Convert.ToInt32(await r.Scalar("DECLARE @out TABLE (member_count int); UPDATE dbo.channels SET member_count=(SELECT COUNT(*) FROM dbo.thread_members WHERE id=@c) OUTPUT inserted.member_count INTO @out WHERE id=@c; SELECT member_count FROM @out", ("@c", thread.Id)));
        if (join)
        {
            var added = (await r.Rows(ThreadMemberSelect + " WHERE t.id=@c AND t.member_idx=@idx", ReadThreadMember, ("@c", thread.Id), ("@idx", memberIndex))).Single();
            var members = await GuildEndpoints.ThreadMemberRows(r.ThreadGuild, thread.Guild!.Value, [target]);
            added["member"] = System.Text.Json.JsonSerializer.SerializeToNode(members[target]);
            var addedUpdate = new { guild_id = Id(thread.Guild!.Value), id = Id(thread.Id), member_count = count, added_members = new[] { added } };
            // discord-oss ThreadMember.join emits THREAD_MEMBERS_UPDATE to the thread's channel
            // audience and to the joining user (who may not be subscribed yet).
            r.Notify(thread, "THREAD_MEMBERS_UPDATE", addedUpdate);
            r.NotifyUser(target, "THREAD_MEMBERS_UPDATE", addedUpdate);
            channel["member_count"] = count;
            channel["newly_created"] = false;
            r.NotifyUser(target, "THREAD_CREATE", channel, thread);
        }
        else
        {
            var removedUpdate = new { guild_id = Id(thread.Guild!.Value), id = Id(thread.Id), member_count = count, removed_member_ids = new[] { Id(target) } };
            // discord-oss ThreadMember.leave emits the same update to the channel audience and to
            // the leaving user (a private-thread leaver may no longer be able to view the thread).
            r.Notify(thread, "THREAD_MEMBERS_UPDATE", removedUpdate);
            r.NotifyUser(target, "THREAD_MEMBERS_UPDATE", removedUpdate);
            if (thread.Type == 12) r.NotifyUser(target, "THREAD_DELETE", new { id = Id(thread.Id), guild_id = Id(thread.Guild!.Value), parent_id = Id(parent.Id), type = thread.Type });
        }
        return Results.NoContent();
    }

    private static async Task<IResult> ThreadSettings(Request r)
    {
        var thread = await ExistingThread(r);
        var body = await r.Body();
        if (body.Count == 0 || body.Any(field => field.Key is not ("flags" or "muted" or "mute_config"))) throw Invalid("Invalid thread notification settings");
        var existing = (await r.Rows(ThreadMemberSelect + " WHERE t.id=@c AND m.id=@u", ReadThreadMember, ("@c", thread.Id), ("@u", r.User))).SingleOrDefault()
            ?? throw new ChatError(404, 10007, "Unknown thread member");
        int flags = Integer(body, "flags", Integer(existing, "flags"));
        if (flags is < 0 or > 15 || (flags & 14) is not (0 or 2 or 4 or 8)) throw Invalid("Invalid thread notification flags");
        bool muted = Bool(body, "muted", Bool(existing, "muted"));
        var config = body.ContainsKey("mute_config") ? body["mute_config"] : existing["mute_config"];
        if (config != null)
        {
            if (config is not JsonObject mute || mute.Any(p => p.Key is not ("end_time" or "selected_time_window")) || Integer(mute, "selected_time_window", -1) < -1) throw Invalid("Invalid mute_config");
            if (mute["end_time"] != null && (mute["end_time"] is not JsonValue end || !end.TryGetValue<long>(out _) && !(end.TryGetValue<string>(out var text) && DateTimeOffset.TryParse(text, out _)))) throw Invalid("Invalid mute_config.end_time");
        }
        await r.Execute("""
            UPDATE t SET flags=@flags,muted=@muted,mute_config=@config FROM dbo.thread_members t JOIN dbo.members m ON m.[index]=t.member_idx
            WHERE t.id=@c AND m.guild_id=@g AND m.id=@u
            """, ("@flags", flags), ("@muted", muted), ("@config", config?.ToJsonString()), ("@c", thread.Id), ("@g", thread.Guild), ("@u", r.User));
        existing["flags"] = flags;
        existing["muted"] = muted;
        existing["mute_config"] = config?.DeepClone();
        var update = existing.DeepClone().AsObject();
        update["guild_id"] = Id(thread.Guild!.Value);
        r.NotifyUser(r.User, "THREAD_MEMBER_UPDATE", update, thread);
        return Results.Json(existing);
    }
}
