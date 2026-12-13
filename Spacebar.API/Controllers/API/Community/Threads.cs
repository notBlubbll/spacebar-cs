// SPDX-License-Identifier: AGPL-3.0-or-later
// Pinned Spacebar src/api/routes/channels/#channel_id/{threads,thread-members,post-data,tags}.ts.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    private const ulong CreatePublicThread = 1UL << 35, CreatePrivateThread = 1UL << 36;
    private const string ThreadRoute = "/api/channels/{channelId:long}";

    internal static void MapThreadRoutes(WebApplication app)
    {
        // Use the normal chat transaction, upload cleanup and post-commit gateway audience checks.
        void Map(string method, string suffix, Func<Request, Task<IResult>> handler) =>
            app.MapMethods(ThreadRoute + suffix, [method], (Func<HttpContext, Task<IResult>>)(async http =>
            {
                try
                {
                    var result = await Run(http, handler);
                    return result is IStatusCodeHttpResult { StatusCode: 401 } ? SpacebarHttp.Unauthenticated(http.Request) : result;
                }
                catch (GuildError error) { return error.Result; }
            }));
        Map("POST", "/threads", r => CreateThread(r, fromMessage: false));
        Map("POST", "/messages/{messageId:long}/threads", r => CreateThread(r, fromMessage: true));
        Map("GET", "/threads", SearchThreads);
        Map("GET", "/threads/search", SearchThreads);
        Map("POST", "/post-data", ThreadPostData);
        Map("GET", "/thread-members", ListThreadMembers);
        Map("POST", "/thread-members/{userId}", r => ChangeThreadMember(r, join: true));
        Map("DELETE", "/thread-members/{userId}", r => ChangeThreadMember(r, join: false));
        Map("PATCH", "/thread-members/@me/settings", ThreadSettings);
        Map("GET", "/tags", ReadForumTags);
        Map("POST", "/tags", r => ChangeForumTag(r, "create"));
        Map("PUT", "/tags/{tagId:long}", r => ChangeForumTag(r, "update"));
        Map("DELETE", "/tags/{tagId:long}", r => ChangeForumTag(r, "delete"));
    }

    // discord-oss Permissions.assertMfa through the central guild helper (MANAGE_THREADS).
    private static Task RequireThreadMfa(Request r, long guild) =>
        GuildMfa.RequireAsync(new GuildStore(r.Db, null, r.Ct), guild, r.User, GuildPerm.Threads, r.Ct);

    private sealed partial class Request
    {
        public GuildRequest ThreadGuild => new(Http, new GuildStore(db, null, Ct), User, Http.RequestServices.GetRequiredService<SpacebarSnowflake>());
    }

    private static async Task<Channel> ThreadParent(Request r, bool forumOnly = false)
    {
        var ch = await r.GetChannel();
        if (ch.Guild is null || ch.Type is not (0 or 5 or 15 or 16))
            throw Invalid("Invalid thread parent channel type");
        // tags.ts getForum: DiscordApiErrors.CANNOT_EXECUTE_ON_THIS_CHANNEL_TYPE (50024).
        if (forumOnly && ch.Type is not (15 or 16)) throw new ChatError(400, 50024, "Cannot execute action on this channel type");
        return ch;
    }

    private static async Task<Channel> ExistingThread(Request r)
    {
        var thread = await r.GetChannel();
        if (thread.Guild == null || !thread.IsThread) throw Invalid("Expected a thread channel");
        return thread;
    }

    private static async Task<IResult> CreateThread(Request r, bool fromMessage)
    {
        var data = await r.Body();
        return await CreateThreadCore(r, data, fromMessage);
    }

    private static async Task<IResult> CreateThreadCore(Request r, JsonObject data, bool fromMessage)
    {
        var parent = await ThreadParent(r);
        var guild = parent.Guild!.Value;
        bool forum = parent.Type is 15 or 16;
        // discord-oss threads.ts: a forum/media post checks SEND_MESSAGES (the starter is a normal
        // message); every other parent checks CREATE_PRIVATE_THREADS or CREATE_PUBLIC_THREADS once
        // the thread type is resolved (the default type is private).
        if (forum) await r.Require(parent, Send);
        string name = Text(data, "name")?.Trim() ?? "";
        if (name.Length is < 1 or > 100 || name.Any(char.IsControl)) throw Invalid("Invalid thread name");

        int type = fromMessage ? (parent.Type == 5 ? 10 : 11) : forum ? 11 : Integer(data, "type", 12);
        if (fromMessage && forum || !fromMessage && !forum && (type is not (11 or 12) || type == 12 && parent.Type != 0)) throw Invalid("Invalid thread type for parent");
        if (!forum) await r.Require(parent, type == 12 ? CreatePrivateThread : CreatePublicThread);
        var parentRow = await GuildEndpoints.ThreadChannel(r.ThreadGuild, parent.Id);
        int duration = Integer(data, "auto_archive_duration", parentRow["default_auto_archive_duration"] == null ? (forum ? 10080 : 4320) : parentRow.Int("default_auto_archive_duration"));
        int slowmode = forum ? (parentRow["default_thread_rate_limit_per_user"] == null ? 0 : parentRow.Int("default_thread_rate_limit_per_user"))
            : Integer(data, "rate_limit_per_user", 0);
        if (duration is not (60 or 1440 or 4320 or 10080) || slowmode is < 0 or > 21600) throw Invalid("Invalid auto-archive duration or slowmode");
        string[] tags = await AppliedTags(r, parent, data, parentRow.Int("flags"));
        var starter = data["message"] as JsonObject;
        if (data["message"] != null && starter == null || !fromMessage && forum && starter == null || r.Uploads.Count != 0 && starter == null) throw Invalid("A forum post requires a starter message");
        long id = fromMessage ? r.MessageId : r.Next();
        // discord-oss threads.ts: the title is a title check (code 200001) and the starter
        // message is a normal message check, both before the thread row is inserted.
        await EnforceThreadAutomod(r, parent, name, starter);
        if (fromMessage)
        {
            var previous = await r.Rows($"SELECT thread_id FROM dbo.messages m WITH (UPDLOCK,HOLDLOCK) WHERE id=@m AND channel_id=@c AND {VisibleMessage}",
                row => Long(row, 0), ("@m", id), ("@c", parent.Id));
            if (previous.Count == 0) throw MissingMessage();
            if (previous[0] != null || await r.Scalar("SELECT 1 FROM dbo.channels WITH (UPDLOCK,HOLDLOCK) WHERE id=@m", ("@m", id)) != null)
                throw new ChatError(400, 160004, "A thread has already been created for this message");
        }
        var time = DateTime.UtcNow;
        var metadata = new JsonObject { ["archived"] = false, ["locked"] = false, ["auto_archive_duration"] = duration,
            ["archive_timestamp"] = time, ["create_timestamp"] = time };
        if (type == 12) metadata["invitable"] = Bool(data, "invitable", true);
        // The owner must already be a thread member when access is first evaluated (especially for private threads).
        await r.Execute("""
            INSERT dbo.channels (id,guild_id,parent_id,owner_id,type,name,created_at,nsfw,flags,permission_overwrites,rate_limit_per_user,
                thread_metadata,applied_tags,member_count,message_count,total_message_sent)
            VALUES (@id,@g,@c,@u,@type,@name,@time,@nsfw,0,N'[]',@slow,@meta,@tags,1,0,0);
            INSERT dbo.thread_members (id,member_idx,join_timestamp,muted,flags)
            SELECT @id,m.[index],@time,0,2 FROM dbo.members m WHERE m.guild_id=@g AND m.id=@u;
            """, ("@id", id), ("@g", guild), ("@c", parent.Id), ("@u", r.User), ("@type", type), ("@name", name),
            ("@time", time), ("@slow", slowmode), ("@nsfw", parentRow["nsfw"]), ("@tags", JsonSerializer.Serialize(tags)), ("@meta", metadata.ToJsonString()));
        await GuildEndpoints.OrderNewThread(r.ThreadGuild, guild, id);
        // discord-oss createThread: a forum/media post becomes the parent channel's last message.
        if (forum) await r.Execute("UPDATE dbo.channels SET last_message_id=@id WHERE id=@c", ("@id", id), ("@c", parent.Id));
        var thread = await r.GetChannel(id);
        // Dispatch thread creation before the starter message so a new thread is known by the client.
        // The payload can be completed after writing its messages; FlushEvents runs after commit.
        var announcement = new Dictionary<string, object?> { ["newly_created"] = true };
        r.Notify(thread, "THREAD_CREATE", announcement);
        if (fromMessage)
        {
            await r.Execute("UPDATE dbo.messages SET thread_id=@id, flags=(flags | 32) WHERE id=@id AND channel_id=@parent", ("@id", id), ("@parent", parent.Id));
            await ThreadSystemMessage(r, thread, 21, "", EventIds(parent, id));
        }
        if (!forum && type != 12) await ThreadSystemMessage(r, parent, 18, name, EventIds(thread));
        JsonObject? starterMessage = null;
        if (starter != null) starterMessage = await ForumStarter(r, parent, thread, starter);
        var result = await GuildEndpoints.ThreadChannel(r.ThreadGuild, id);
        foreach (var field in result) announcement[field.Key] = field.Value;
        // discord-oss returns { ...thread.toJSON(), member, message } for a forum/media post; the
        // THREAD_CREATE dispatch above stays the thread object only.
        if (starterMessage != null) result["message"] = starterMessage;
        if (fromMessage)
        {
            var original = await OneMessage(r, parent.Id, id);
            original["thread"] = JsonSerializer.SerializeToNode(result);
            r.Notify(parent, "MESSAGE_UPDATE", original, true);
        }
        return Results.Json(result);
    }

    private static async Task EnforceThreadAutomod(Request r, Channel parent, string name, JsonObject? starter)
    {
        async Task Act(AutomodResult? result, bool title)
        {
            if (result?.Triggered != null)
            {
                var events = r.Services.GetRequiredService<SpacebarEvents>();
                var snowflake = r.Services.GetRequiredService<SpacebarSnowflake>();
                await AutomodEnforcer.ExecuteActionsAsync(r.Db, events, snowflake, result.Triggered, r.Ct);
            }
            if (result?.Blocked != true) return;
            throw new ChatError(400, title ? 200001 : 200000, result.CustomMessage ?? (title
                ? "Your post could not be created because its title contains content blocked by this server."
                : "Your message could not be delivered because it contains content blocked by this server."));
        }

        await Act(await EvaluateAutomod(r, parent, name, 0, title: true), true);
        if (starter == null) return;
        var content = (Text(starter, "content") ?? "").Trim();
        if (content.Length == 0) return;
        var attachments = ArrayField(starter, "attachments").Count + r.Uploads.Count;
        await Act(await EvaluateAutomod(r, parent, content, attachments), false);
    }

    private static async Task<string[]> AppliedTags(Request r, Channel parent, JsonObject body, int flags)
    {
        var ids = ArrayField(body, "applied_tags").Select(t => Id(Snowflake(t?.ToString(), "applied_tags"))).Distinct().ToArray();
        // discord-oss threads.ts: REQUIRE_TAG (flag 16) is waived for MANAGE_THREADS, and its
        // error is TAG_REQUIRED (40067), not a generic field error.
        if (ids.Length > 5) throw Invalid("Invalid number of applied tags");
        if ((flags & 16) != 0 && ids.Length == 0)
        {
            if (!await r.Has(parent, GuildPerm.Threads))
                throw new ChatError(400, 40067, "A tag is required to create a forum post in this channel");
            await RequireThreadMfa(r, parent.Guild!.Value);
        }
        if (ids.Length == 0) return ids;
        var tags = await r.Rows("SELECT moderated FROM dbo.tags WHERE channel_id=@c AND id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@ids))",
            row => row.GetBoolean(0), ("@c", parent.Id), ("@ids", JsonSerializer.Serialize(ids)));
        if (tags.Count != ids.Length) throw Invalid("Unknown forum tag");
        if (tags.Contains(true)) { await r.Require(parent, GuildPerm.Threads); await RequireThreadMfa(r, parent.Guild!.Value); }
        return ids;
    }
}

public static partial class GuildEndpoints
{
    internal static Task<GuildRow> ThreadChannel(GuildRequest r, long id) => ChannelRow(r, id);
    internal static async Task<Dictionary<long, GuildRow>> ThreadMemberRows(GuildRequest r, long guild, IEnumerable<long> users)
    {
        var ids = users.Distinct().ToArray();
        if (ids.Length == 0) return [];
        var rows = await r.Db.Rows(MemberSelect + " AND m.id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@ids))",
            ("g", guild), ("ids", JsonSerializer.Serialize(ids)), ("limit", ids.Length));
        return rows.ToDictionary(m => m.Id());
    }
    internal static async Task OrderNewThread(GuildRequest r, long guild, long id)
    {
        var order = await ChannelOrder(r, guild);
        if (order.Count >= await Setting(r, "limits_guild_maxChannels", 65535)) throw new GuildError(400, 30013, "Maximum number of guild channels reached");
        order.Insert(0, GuildInput.Snow(id));
        await SaveOrder(r, guild, order);
    }
}
