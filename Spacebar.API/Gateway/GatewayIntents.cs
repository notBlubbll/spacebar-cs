// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss e9d908f3 src/gateway/util/GatewayIntents.ts and src/util/util/Intents.ts.
// Bot dispatches are filtered per intent in the send path (util/Send.ts:21), and the three
// privileged intents are admitted only when the application is approved for them.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Spacebar.Server;

internal static class GatewayIntents
{
    internal const long Guilds = 1L << 0;
    internal const long GuildMembers = 1L << 1;
    internal const long GuildModeration = 1L << 2;
    internal const long GuildExpressions = 1L << 3;
    internal const long GuildIntegrations = 1L << 4;
    internal const long GuildWebhooks = 1L << 5;
    internal const long GuildInvites = 1L << 6;
    internal const long GuildVoiceStates = 1L << 7;
    internal const long GuildPresences = 1L << 8;
    internal const long GuildMessages = 1L << 9;
    internal const long GuildMessageReactions = 1L << 10;
    internal const long GuildMessageTyping = 1L << 11;
    internal const long DirectMessages = 1L << 12;
    internal const long DirectMessageReactions = 1L << 13;
    internal const long DirectMessageTyping = 1L << 14;
    internal const long GuildMessagesContent = 1L << 15;
    internal const long AutoModerationConfiguration = 1L << 20;
    internal const long AutoModerationExecution = 1L << 21;

    // Identify.ts:151: an omitted intents field means every user bit and no bot bit.
    internal const long AllUser = 0b11011111111111111111111111111111111L;

    private static readonly HashSet<string> SharedEvents = new(StringComparer.Ordinal) {
        "MESSAGE_CREATE", "MESSAGE_UPDATE", "MESSAGE_DELETE", "CHANNEL_PINS_UPDATE",
        "MESSAGE_REACTION_ADD", "MESSAGE_REACTION_REMOVE", "MESSAGE_REACTION_REMOVE_ALL", "MESSAGE_REACTION_REMOVE_EMOJI",
        "TYPING_START", "MESSAGE_POLL_VOTE_ADD", "MESSAGE_POLL_VOTE_REMOVE",
    };
    private static readonly Dictionary<string,long> IntentByEvent = new(StringComparer.Ordinal);
    private static readonly Dictionary<string,long> GuildIntentByEvent = new(StringComparer.Ordinal);
    private static readonly Dictionary<string,long> DmIntentByEvent = new(StringComparer.Ordinal);

    static GatewayIntents()
    {
        // Intents.ts INTENT_TO_EVENTS_MAP.
        foreach (var name in new[] { "AUTO_MODERATION_RULE_CREATE", "AUTO_MODERATION_RULE_UPDATE", "AUTO_MODERATION_RULE_DELETE" })
            IntentByEvent[name] = AutoModerationConfiguration;
        IntentByEvent["AUTO_MODERATION_ACTION_EXECUTION"] = AutoModerationExecution;

        // Intents.ts GUILD_INTENT_TO_EVENTS_MAP, in bit order.
        AddGuild(0, "GUILD_CREATE", "GUILD_UPDATE", "GUILD_DELETE", "GUILD_ROLE_CREATE", "GUILD_ROLE_UPDATE", "GUILD_ROLE_DELETE",
            "CHANNEL_CREATE", "CHANNEL_UPDATE", "CHANNEL_DELETE", "CHANNEL_PINS_UPDATE", "THREAD_CREATE", "THREAD_UPDATE",
            "THREAD_DELETE", "THREAD_LIST_SYNC", "THREAD_MEMBER_UPDATE", "THREAD_MEMBERS_UPDATE ", "STAGE_INSTANCE_CREATE",
            "STAGE_INSTANCE_UPDATE", "STAGE_INSTANCE_DELETE");
        AddGuild(1, "GUILD_MEMBER_ADD", "GUILD_MEMBER_UPDATE", "GUILD_MEMBER_REMOVE", "THREAD_MEMBERS_UPDATE ");
        AddGuild(2, "GUILD_AUDIT_LOG_ENTRY_CREATE", "GUILD_BAN_ADD", "GUILD_BAN_REMOVE");
        AddGuild(3, "GUILD_EMOJIS_UPDATE", "GUILD_STICKERS_UPDATE", "GUILD_SOUNDBOARD_SOUND_CREATE", "GUILD_SOUNDBOARD_SOUND_UPDATE",
            "GUILD_SOUNDBOARD_SOUND_DELETE", "GUILD_SOUNDBOARD_SOUNDS_UPDATE");
        AddGuild(4, "GUILD_INTEGRATIONS_UPDATE", "INTEGRATION_CREATE", "INTEGRATION_UPDATE", "INTEGRATION_DELETE");
        AddGuild(5, "WEBHOOKS_UPDATE");
        AddGuild(6, "GUILD_INVITE_CREATE", "GUILD_INVITE_DELETE");
        AddGuild(7, "VOICE_CHANNEL_EFFECT_SEND", "VOICE_STATE_UPDATE");
        AddGuild(8, "PRESENCE_UPDATE");
        AddGuild(9, "MESSAGE_CREATE", "MESSAGE_UPDATE", "MESSAGE_DELETE", "MESSAGE_DELETE_BULK");
        AddGuild(10, "MESSAGE_REACTION_ADD", "MESSAGE_REACTION_REMOVE", "MESSAGE_REACTION_REMOVE_ALL", "MESSAGE_REACTION_REMOVE_EMOJI");
        AddGuild(11, "TYPING_START");
        AddGuild(16, "GUILD_SCHEDULED_EVENT_CREATE", "GUILD_SCHEDULED_EVENT_UPDATE", "GUILD_SCHEDULED_EVENT_DELETE",
            "GUILD_SCHEDULED_EVENT_USER_ADD", "GUILD_SCHEDULED_EVENT_USER_REMOVE");
        AddGuild(24, "MESSAGE_POLL_VOTE_ADD", "MESSAGE_POLL_VOTE_REMOVE");

        // Intents.ts DM_INTENT_TO_EVENTS_MAP.
        AddDm(12, "MESSAGE_CREATE", "MESSAGE_UPDATE", "MESSAGE_DELETE", "CHANNEL_PINS_UPDATE");
        AddDm(13, "MESSAGE_REACTION_ADD", "MESSAGE_REACTION_REMOVE", "MESSAGE_REACTION_REMOVE_ALL", "MESSAGE_REACTION_REMOVE_EMOJI");
        AddDm(14, "TYPING_START");
        AddDm(25, "MESSAGE_POLL_VOTE_ADD", "MESSAGE_POLL_VOTE_REMOVE");

        // GatewayIntents.ts:15-17.
        IntentByEvent["INVITE_CREATE"] = GuildInvites;
        IntentByEvent["INVITE_DELETE"] = GuildInvites;
        IntentByEvent["VOICE_CHANNEL_STATUS_UPDATE"] = 1;
        IntentByEvent["VOICE_CHANNEL_START_TIME_UPDATE"] = 1;
    }

    private static void AddGuild(int bit, params string[] events)
    {
        foreach (var name in events)
            (SharedEvents.Contains(name) ? GuildIntentByEvent : IntentByEvent)[name] = 1L << bit;
    }

    private static void AddDm(int bit, params string[] events)
    {
        foreach (var name in events) DmIntentByEvent[name] = 1L << bit;
    }

    // GatewayIntents.ts:20-28. An application approved for a privileged intent may use it; otherwise
    // it may use the "limited" bit while it reaches fewer than 10,000 users (discord-userdoccers
    // #637 raised the old 100-guild threshold to 10k users).
    internal static bool BotIntentsAllowed(long intents, long flags, long userCount)
    {
        static bool Approved(long intents, long intent, long approved, long limited, long flags, long userCount) =>
            (intents & intent) == 0 || (flags & approved) != 0 || (userCount < 10_000 && (flags & limited) != 0);
        return Approved(intents, GuildPresences, 1L << 12, 1L << 13, flags, userCount)
            && Approved(intents, GuildMembers, 1L << 14, 1L << 15, flags, userCount)
            && Approved(intents, GuildMessagesContent, 1L << 18, 1L << 19, flags, userCount);
    }

    // GatewayIntents.ts:46-80 filterBotDispatch. Returns null to drop the dispatch.
    internal static JsonElement? Filter(long intents, long self, string name, JsonElement data)
    {
        if (name == "READY_SUPPLEMENTAL") return null;
        if (name == "GUILD_MEMBER_UPDATE" && Snow(GatewayInput.Property(data, "user"), "id") == self) return data;
        if (name == "THREAD_MEMBERS_UPDATE")
        {
            if ((intents & GuildMembers) != 0) return data;
            if ((intents & Guilds) == 0) return null;
            var node = Object(data);
            var added = (node["added_members"] as JsonArray)?.Where(m => Snow(m, "user_id") == self).ToArray() ?? [];
            var removed = (node["removed_member_ids"] as JsonArray)?.Where(id => id?.ToString() == self.ToString()).ToArray() ?? [];
            if (added.Length == 0 && removed.Length == 0) return null;
            node["added_members"] = new JsonArray(added.Select(m => m!.DeepClone()).ToArray());
            node["removed_member_ids"] = new JsonArray(removed.Select(m => m!.DeepClone()).ToArray());
            return JsonSerializer.SerializeToElement(node);
        }

        bool inGuild = GatewayInput.Property(data, "guild_id").ValueKind is JsonValueKind.Number or JsonValueKind.String;
        long? required = null;
        if (SharedEvents.Contains(name))
        {
            if ((inGuild ? GuildIntentByEvent : DmIntentByEvent).TryGetValue(name, out long bit)) required = bit;
        }
        else if (IntentByEvent.TryGetValue(name, out long bit)) required = bit;
        if (required is long needed && (intents & needed) == 0) return null;

        if (name is "MESSAGE_CREATE" or "MESSAGE_UPDATE") return ProjectMessage(intents, self, data, inGuild);
        if (name is "GUILD_CREATE" or "GUILD_UPDATE")
        {
            var node = Object(data);
            if ((intents & GuildPresences) == 0) node["presences"] = new JsonArray();
            if ((intents & GuildVoiceStates) == 0) node["voice_states"] = new JsonArray();
            if ((intents & GuildMembers) == 0 && node["members"] is JsonArray members)
                node["members"] = new JsonArray(members.Where(m => Snow(m, "user", "id") == self).Select(m => m!.DeepClone()).ToArray());
            return JsonSerializer.SerializeToElement(node);
        }
        return data;
    }

    private static JsonElement ProjectMessage(long intents, long self, JsonElement value, bool guild)
    {
        var node = ProjectMessageNode(intents, self, Object(value), guild);
        return JsonSerializer.SerializeToElement(node);
    }

    private static JsonObject ProjectMessageNode(long intents, long self, JsonObject node, bool guild)
    {
        bool allowed = !guild || (intents & GuildMessagesContent) != 0 ||
            Snow(node["author"], "id") == self ||
            (node["mentions"] is JsonArray mentions && mentions.Any(m => Snow(m, "id") == self));
        if (!allowed)
        {
            node["content"] = "";
            node["embeds"] = new JsonArray();
            node["attachments"] = new JsonArray();
            node["components"] = new JsonArray();
            node.Remove("poll");
            node.Remove("encrypted");
        }
        if (node["referenced_message"] is JsonObject reference)
            node["referenced_message"] = ProjectMessageNode(intents, self, reference, guild);
        if (node["message_snapshots"] is JsonArray snapshots)
            foreach (var snapshot in snapshots.OfType<JsonObject>())
                if (snapshot["message"] is JsonObject message)
                    snapshot["message"] = ProjectMessageNode(intents, self, message, guild);
        return node;
    }

    private static JsonObject Object(JsonElement value) => JsonNode.Parse(value.GetRawText())!.AsObject();

    private static long? Snow(JsonElement? value, params string[] path)
    {
        var current = value;
        foreach (var key in path)
        {
            if (current is not { ValueKind: JsonValueKind.Object } obj || !obj.TryGetProperty(key, out var next)) return null;
            current = next;
        }
        return current is { } leaf && long.TryParse(leaf.ToString(), out long id) && id > 0 ? id : null;
    }

    private static long? Snow(JsonNode? value, params string[] path)
    {
        if (value is null) return null;
        var element = JsonSerializer.SerializeToElement(value);
        return Snow(element, path);
    }
}
