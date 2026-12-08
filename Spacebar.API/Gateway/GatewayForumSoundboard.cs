// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from discord-oss-full (pinned 5ca66ac39edc4083cf2c20243ae1d5972e2a2577)
// src/gateway/opcodes/{RequestForumUnreads,RequestSoundboardSounds}.ts.
using System.Globalization;
using System.Text.Json;

namespace Spacebar.Server;

internal sealed partial class GatewayState
{
    private const int MaxForumUnreadThreads = 180; // RequestForumUnreads.ts MAX_FORUM_UNREAD_THREADS
    private const int MaxSoundboardGuildIds = 200;
    private const int ForumChannelType = 15, MediaChannelType = 16; // GUILD_FORUM, GUILD_MEDIA

    private static bool IsSnowflake(string? value) => value is { Length: >= 1 and <= 20 } text && text.All(char.IsAsciiDigit);

    // Upstream accepts malformed/missing fields by silently doing nothing (no reply, no error, no
    // connection close) rather than the GatewayInput.Text/Invalid() throw-on-wrong-type behavior used
    // by the opcodes that DO close the connection on a bad payload.
    private static string? TextOrNull(JsonElement body, string key)
    {
        var value = GatewayInput.Property(body, key);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    // Op 28 (RequestForumUnreads). Reply is always "FORUM_UNREADS", { guild_id, channel_id, threads, permission_denied? }.
    internal async Task RequestForumUnreads(JsonElement data, Func<string, object, Task> send)
    {
        string? guildText = TextOrNull(data, "guild_id");
        string? channelText = TextOrNull(data, "channel_id");
        var threadsValue = GatewayInput.Property(data, "threads");
        if (!IsSnowflake(guildText) || !IsSnowflake(channelText) || threadsValue.ValueKind != JsonValueKind.Array) return;
        long guild = long.Parse(guildText!, NumberStyles.None, CultureInfo.InvariantCulture);
        long channel = long.Parse(channelText!, NumberStyles.None, CultureInfo.InvariantCulture);

        var requested = new Dictionary<long, long?>();
        foreach (var entry in threadsValue.EnumerateArray())
        {
            if (requested.Count >= MaxForumUnreadThreads) break;
            string? threadText = TextOrNull(entry, "thread_id");
            if (!IsSnowflake(threadText) || !long.TryParse(threadText, NumberStyles.None, CultureInfo.InvariantCulture, out long threadId)) continue;
            string? ackText = TextOrNull(entry, "ack_message_id");
            long? ack = IsSnowflake(ackText) && long.TryParse(ackText, NumberStyles.None, CultureInfo.InvariantCulture, out long parsed) ? parsed : null;
            requested[threadId] = ack;
        }

        async Task Reply(List<object> threads, bool denied = false)
        {
            var body = new Dictionary<string, object?> { ["guild_id"] = AccountSql.Id(guild), ["channel_id"] = AccountSql.Id(channel), ["threads"] = threads };
            if (denied) body["permission_denied"] = true;
            await send("FORUM_UNREADS", body);
        }

        // The forum channel must belong to the named guild; only then is VIEW_CHANNEL + READ_MESSAGE_HISTORY checked.
        int? forumType;
        await using (var ef = EfGatewayReads.Bound(db, tx))
            forumType = await EfGatewayReads.ForumChannelType(ef, ct, channel, guild);
        ulong bits = forumType is ForumChannelType or MediaChannelType ? await ChannelAccess.BitsAsync(store, User, channel) : 0;
        const ulong needed = GuildPerm.View | GuildPerm.History;
        if ((bits & needed) != needed) { await Reply([], denied: true); return; }

        // Only direct (non-private) thread children of the forum that were actually requested.
        var threads = requested.Count == 0 ? [] : await store.Rows(
            "SELECT id,last_message_id FROM dbo.channels WHERE parent_id=@p AND type IN (10,11) AND id IN (SELECT id FROM OPENJSON(@ids) WITH (id bigint '$'))",
            ("p", channel), ("ids", JsonSerializer.Serialize(requested.Keys)));
        var byId = threads.ToDictionary(t => t.Id());

        var unreads = new List<object>();
        foreach (var (threadId, ack) in requested)
        {
            if (!byId.TryGetValue(threadId, out var thread)) { unreads.Add(new { thread_id = AccountSql.Id(threadId), missing = true }); continue; }
            long after = ack ?? threadId; // No explicit ack: a forum thread's starter message id equals its own id.
            if (thread["last_message_id"] == null || thread.Id("last_message_id") <= after) { unreads.Add(new { thread_id = AccountSql.Id(threadId), count = 0 }); continue; }
            long count;
            await using (var ef = EfGatewayReads.Bound(db, tx))
                count = await EfGatewayReads.MessagesAfter(ef, ct, threadId, after);
            unreads.Add(new { thread_id = AccountSql.Id(threadId), count });
        }
        await Reply(unreads);
    }

    // Op 31 (RequestSoundboardSounds). One "SOUNDBOARD_SOUNDS" dispatch per authorized guild,
    // { guild_id, soundboard_sounds } (empty array if the guild has none), sounds ordered by ascending id.
    internal async Task RequestSoundboardSounds(JsonElement data, Func<string, object, Task> send)
    {
        var requestedValue = GatewayInput.Property(data, "guild_ids");
        if (requestedValue.ValueKind != JsonValueKind.Array) return;
        var ids = new List<long>();
        foreach (var entry in requestedValue.EnumerateArray())
        {
            if (ids.Count >= MaxSoundboardGuildIds) break;
            if (entry.ValueKind == JsonValueKind.String && entry.GetString() is { } text && IsSnowflake(text) &&
                long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long id)) ids.Add(id);
        }
        if (ids.Count == 0) return;

        // Restrict to the caller's actual guild memberships among the requested ids.
        var memberOf = (await store.Rows(
            "SELECT guild_id FROM dbo.members WHERE id=@u AND guild_id IN (SELECT id FROM OPENJSON(@ids) WITH (id bigint '$'))",
            ("u", User), ("ids", JsonSerializer.Serialize(ids.Distinct())))).Select(r => r.Id("guild_id")).ToList();
        if (memberOf.Count == 0) return;

        var sounds = await store.Rows("""
            SELECT id,guild_id,name,volume,emoji_id,emoji_name,available,user_id FROM dbo.soundboard_sounds
            WHERE guild_id IN (SELECT id FROM OPENJSON(@guilds) WITH (id bigint '$')) ORDER BY id
            """, ("guilds", JsonSerializer.Serialize(memberOf)));

        // Batch-fetch public uploader info once (SoundboardSound.toJSON()'s optional "user"), rather
        // than one query per sound.
        var userIds = sounds.Where(s => s["user_id"] != null).Select(s => s.Id("user_id")).Distinct().ToArray();
        var users = userIds.Length == 0 ? new Dictionary<string, System.Text.Json.Nodes.JsonObject>() :
            (await Rows($"SELECT CONVERT(varchar(20),u.id) id,{PublicUser} [user] FROM dbo.users u WHERE u.id IN (SELECT id FROM OPENJSON(@u) WITH (id bigint '$'))",
                ["user"], ("u", JsonSerializer.Serialize(userIds)))).ToDictionary(u => u["id"]!.ToString());

        var byGuild = sounds.ToLookup(s => s.Id("guild_id"));
        foreach (long guild in memberOf)
        {
            var payload = byGuild[guild].Select(s => {
                // Field names match the real wire contract (SoundboardSound.ts toJSON(): sound_id, not
                // the "id" some native REST soundboard projections happen to use).
                var sound = new Dictionary<string, object?> { ["sound_id"] = s["id"], ["name"] = s["name"], ["volume"] = s["volume"],
                    ["emoji_id"] = s["emoji_id"], ["emoji_name"] = s["emoji_name"], ["guild_id"] = s["guild_id"], ["available"] = s["available"] };
                if (s["user_id"] is string uid)
                {
                    sound["user_id"] = uid;
                    if (users.TryGetValue(uid, out var row)) sound["user"] = row["user"];
                }
                return (object)sound;
            }).ToArray();
            await send("SOUNDBOARD_SOUNDS", new { guild_id = AccountSql.Id(guild), soundboard_sounds = payload });
        }
    }
}
