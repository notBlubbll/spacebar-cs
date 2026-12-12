// SPDX-License-Identifier: AGPL-3.0-or-later
// Consolidated into ChatEndpoints from Docs/ThreadsDocGaps.cs; the middleware is installed at
// the end of MapThreadsExtra (Chat/ThreadsExtra.cs).
// Doc gaps for pages/topics/threads.mdx
// (https://docs.discord.food/topics/threads, discord-userdoccers master).
//
// The page has no RouteHeader blocks. Every route it links is already served natively:
//   GET    /guilds/{guild_id}/threads/active                          Chat/ThreadsExtra.cs
//   GET    /channels/{channel_id}/threads/active                      Chat/ThreadsExtra.cs
//   GET    /channels/{channel_id}/threads/search                      Community/ThreadsSearch.cs
//   GET    /channels/{channel_id}/users/@me/threads/archived/private  Chat/ThreadsExtra.cs
//   GET    /channels/{channel_id}/threads/archived/public             Chat/ThreadsExtra.cs
//   GET    /channels/{channel_id}/threads/archived/private            Chat/ThreadsExtra.cs
//   GET    /channels/{channel_id}/thread-members                      Community/Threads.cs
//   POST   /channels/{channel_id}/threads                             Community/Threads.cs
//   POST   /channels/{channel_id}/messages/{message_id}/threads       Community/Threads.cs
//   PUT    /channels/{channel_id}/thread-members/{user_id}            Community/Threads.cs
//   DELETE /channels/{channel_id}/thread-members/{user_id}            Community/Threads.cs
//   PATCH  /channels/{channel_id}/thread-members/@me/settings         Community/ThreadsMembers.cs
//   PATCH  /channels/{channel_id}                                     Guilds/GuildChannels.cs
//   DELETE /channels/{channel_id}                                     Guilds/GuildChannels.cs
//
// The documented behaviour the native server lacks is implemented by the middleware below,
// without editing the shared controllers:
//
// 1. "Active & Archived Threads": "Sending a message will automatically unarchive the thread,
//    unless the thread has been locked by a moderator." After a successful message create in an
//    archived, unlocked thread, the thread is unarchived and the documented
//    "Unarchiving a Thread" gateway sequence is emitted: THREAD_UPDATE with the full channel
//    object, then THREAD_MEMBER_UPDATE for every member of the thread.
//
// 2. "Editing & Deleting Threads": archived threads only allow unarchiving -- any other edit
//    needs MANAGE_THREADS (CANNOT_EDIT_ARCHIVED_THREAD, 50083) -- and a locked thread can only be
//    unarchived by a user with MANAGE_THREADS (THREAD_IS_LOCKED, 160005). Additionally,
//    "Editing a thread to set archived to false only requires the current user has already been
//    added to the thread": the shared PATCH handler gates every thread edit on owner-or-
//    MANAGE_THREADS, so a plain member cannot unarchive; the middleware handles that
//    unarchive-only case itself.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    // /api/channels/{channelId}[/messages] after ApiVersionPath.Normalize.
    private static bool TryChannelPath(PathString path, out long channelId, out string tail)
    {
        channelId = 0;
        tail = "";
        var parts = (path.Value ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || parts[0] != "api" || parts[1] != "channels") return false;
        if (!long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out channelId) || channelId <= 0) return false;
        tail = string.Join('/', parts[3..]);
        return true;
    }

    internal static async Task ThreadDocLifecycle(HttpContext http, Func<Task> next)
    {
        bool channel = TryChannelPath(http.Request.Path, out long channelId, out string tail);
        if (HttpMethods.IsPatch(http.Request.Method) && channel && tail.Length == 0
            && await GuardThreadEdit(http, channelId)) return;
        await next();
        if (HttpMethods.IsPost(http.Request.Method) && channel && tail == "messages"
            && http.Response.StatusCode == StatusCodes.Status200OK)
            await UnarchiveAfterSend(http, channelId);
    }

    private static async Task<long?> ThreadDocUser(HttpContext http) =>
        await http.RequestServices.GetRequiredService<SpacebarSessions>()
            .FindUserAsync(http.Request.Headers.Authorization.ToString(), http.RequestAborted);

    private static async Task<bool> ThreadDocFail(HttpContext http, int status, int code, string message)
    {
        http.Response.StatusCode = status;
        await http.Response.WriteAsJsonAsync(new { message, code });
        return true;
    }

    private static JsonObject ThreadMetadata(object? value, out bool archived, out bool locked)
    {
        JsonObject meta = new();
        try
        {
            if (value is JsonElement element && element.ValueKind == JsonValueKind.Object) meta = JsonNode.Parse(element.GetRawText())?.AsObject() ?? new();
            else if (value is string text) meta = JsonNode.Parse(text)?.AsObject() ?? new();
        }
        catch (JsonException) { meta = new(); }
        archived = meta["archived"] is JsonValue a && a.TryGetValue<bool>(out bool archivedValue) && archivedValue;
        locked = meta["locked"] is JsonValue l && l.TryGetValue<bool>(out bool lockedValue) && lockedValue;
        return meta;
    }

    // PATCH /channels/{thread.id} pre-check, mirroring discord-oss channels/#channel_id/index.ts
    // (the thread branch of the PATCH handler).
    private static async Task<bool> GuardThreadEdit(HttpContext http, long channelId)
    {
        if (http.Request.ContentLength is 0 || http.Request.HasFormContentType) return false;
        http.Request.EnableBuffering();
        string text;
        using (var reader = new StreamReader(http.Request.Body, Encoding.UTF8, false, 1024, leaveOpen: true))
            text = await reader.ReadToEndAsync(http.RequestAborted);
        http.Request.Body.Position = 0;
        JsonObject? body;
        try { body = JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return false; }
        if (body is null || body.Count == 0) return false;
        long? user = await ThreadDocUser(http);
        if (user is null) return false;

        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        var store = new GuildStore(db, null, http.RequestAborted);
        // Direct row read: FindChannel would throw the VIEW_CHANNEL denial before the shared
        // endpoint gets its chance to answer with its own error shape.
        var channel = (await store.Rows("SELECT id,guild_id,type,owner_id,thread_metadata FROM dbo.channels WHERE id=@c", ("c", channelId))).SingleOrDefault();
        if (channel is null || channel.Int("type") is not (10 or 11 or 12)) return false;
        var r = new Request(http, db, user.Value);
        var metaText = channel["thread_metadata"] is JsonElement metaElement ? metaElement.GetRawText() : channel["thread_metadata"] as string;
        JsonObject meta;
        bool archived;
        bool locked;
        try { meta = ThreadMetadata(metaText, out archived, out locked); }
        catch (JsonException) { return false; }
        bool? requested = body["archived"] is JsonValue value && value.TryGetValue<bool>(out bool requestedValue) ? requestedValue : null;
        bool wantsUnarchive = requested == false;
        bool manage = await ChannelAccess.HasAsync(db, user.Value, channelId, GuildPerm.Threads, http.RequestAborted);

        // Archived threads only allow unarchiving; a locked thread only MANAGE_THREADS may unarchive.
        if (archived && !wantsUnarchive && !manage)
            return await ThreadDocFail(http, 400, 50083, "Tried to perform an operation on an archived thread, such as editing a message or adding a user to the thread");
        if (archived && locked && wantsUnarchive && !manage)
            return await ThreadDocFail(http, 400, 160005, "Thread is locked");

        bool unarchiveOnly = wantsUnarchive && body.All(field => field.Key is "archived" or "locked");
        long owner = channel["owner_id"] is null ? 0 : channel.Id("owner_id");
        if (!archived || !unarchiveOnly || manage || owner == user.Value) return false;
        if (channel["guild_id"] is null) return false;
        long guild = channel.Id("guild_id");
        // The caller may not be the creator: unarchiving is allowed when they are already a
        // member, while a locked-flag change still needs MANAGE_THREADS.
        bool member = await r.Scalar("""
            SELECT 1 FROM dbo.thread_members t JOIN dbo.members m ON m.[index]=t.member_idx
            WHERE t.id=@c AND m.id=@u AND m.guild_id=@g
            """, ("@c", (object?)channelId), ("@u", (object?)user.Value), ("@g", (object?)guild)) != null;
        if (!member) return await ThreadDocFail(http, 403, 50001, "Missing Access");
        if (body["locked"] is JsonValue lockedValue && lockedValue.TryGetValue<bool>(out bool lockedBody) && lockedBody != locked)
            return await ThreadDocFail(http, 403, 50001, "Missing Access");
        await UnarchiveThread(r, channelId);
        try { await Results.Json(await GuildEndpoints.ThreadChannel(r.ThreadGuild, channelId)).ExecuteAsync(http); }
        catch (GuildError error) { await error.Result.ExecuteAsync(http); }
        return true;
    }

    private static async Task UnarchiveAfterSend(HttpContext http, long threadId)
    {
        long? user = await ThreadDocUser(http);
        if (user is null) return;
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        var r = new Request(http, db, user.Value);
        Channel? thread;
        try { thread = await r.FindChannel(threadId); }
        catch (ChatError) { return; }
        // "unless the thread has been locked by a moderator": a locked thread stays archived
        // (and the send itself is already refused by the message route).
        if (thread is null || !thread.IsThread || thread.Locked) return;
        await UnarchiveThread(r, threadId);
    }

    // Flips thread_metadata.archived back to false and emits the documented
    // Unarchiving a Thread sequence (THREAD_UPDATE, then THREAD_MEMBER_UPDATE per member).
    private static async Task<bool> UnarchiveThread(Request r, long threadId)
    {
        var metadata = await r.Scalar("SELECT thread_metadata FROM dbo.channels WHERE id=@c", ("@c", (object?)threadId)) as string;
        if (metadata is null) return false;
        JsonObject meta;
        bool archived;
        bool locked;
        try { meta = ThreadMetadata(metadata, out archived, out locked); }
        catch (JsonException) { return false; }
        if (!archived) return false;
        meta["archived"] = false;
        meta["archive_timestamp"] = DateTime.UtcNow;
        int claimed = await r.Execute(
            "UPDATE dbo.channels SET thread_metadata=@meta WHERE id=@c AND JSON_VALUE(thread_metadata,'$.archived')='true'",
            ("@meta", meta.ToJsonString()), ("@c", (object?)threadId));
        if (claimed == 0) return false;
        Channel? thread;
        try { thread = await r.FindChannel(threadId); }
        catch (ChatError) { return true; }
        if (thread is null) return true;
        GuildRow payload;
        try { payload = await GuildEndpoints.ThreadChannel(r.ThreadGuild, threadId); }
        catch (GuildError) { return true; }
        r.Notify(thread, "THREAD_UPDATE", payload);
        var members = await r.Rows(ThreadMemberSelect + " WHERE t.id=@c ORDER BY m.id", ReadThreadMember, ("@c", (object?)threadId));
        foreach (var member in members)
        {
            if (thread.Guild is long guild) member["guild_id"] = Id(guild);
            r.NotifyUser(Snowflake(member["user_id"]?.ToString(), "user_id"), "THREAD_MEMBER_UPDATE", member, thread);
        }
        await r.FlushEvents();
        return true;
    }
}
