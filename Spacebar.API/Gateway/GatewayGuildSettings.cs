// SPDX-License-Identifier: AGPL-3.0-or-later
// Member.ts:669-676 userGuildSettingsEntry, shared by READY and the settings routes.
using System.Text.Json.Nodes;

namespace Spacebar.Server;

internal static class GatewayGuildSettings
{
    internal static JsonObject Defaults() => new()
    {
        ["channel_overrides"] = null, ["message_notifications"] = 3, ["flags"] = 0, ["hide_muted_channels"] = false,
        ["mobile_push"] = true, ["mute_config"] = null, ["mute_scheduled_events"] = false, ["muted"] = false,
        ["notify_highlights"] = 0, ["suppress_everyone"] = false, ["suppress_roles"] = false, ["version"] = 453
    };

    internal static JsonObject Entry(JsonObject settings, long? guildId, int? guildDefaultLevel = null)
    {
        var entry = Defaults();
        foreach (var (key, value) in settings) entry[key] = value?.DeepClone();
        entry["guild_id"] = guildId is long id ? AccountSql.Id(id) : null;
        if (guildId is not null && entry["message_notifications"] is JsonValue level && level.TryGetValue<int>(out int messages) && messages == 3)
            entry["message_notifications"] = guildDefaultLevel ?? 1;
        var overrides = new JsonArray();
        if (entry["channel_overrides"] is JsonObject channelOverrides)
            foreach (var item in channelOverrides)
                if (item.Value?.DeepClone() is JsonObject value) { value["channel_id"] = item.Key; overrides.Add(value); }
        entry["channel_overrides"] = overrides;
        return entry;
    }
}
