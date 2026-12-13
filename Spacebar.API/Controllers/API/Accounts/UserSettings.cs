// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private static readonly Dictionary<string,object?> SettingsDefaults = new() {
        ["afk_timeout"]=3600, ["allow_accessibility_detection"]=true, ["animate_emoji"]=true, ["animate_stickers"]=0,
        ["contact_sync_enabled"]=false, ["convert_emoticons"]=false, ["custom_status"]=null, ["default_guilds_restricted"]=false,
        ["detect_platform_accounts"]=false, ["developer_mode"]=true, ["disable_games_tab"]=true, ["enable_tts_command"]=false,
        ["explicit_content_filter"]=0, ["friend_discovery_flags"]=0, ["friend_source_flags"]=new { all=true, mutual_guilds=true, mutual_friends=true, contextual=true }, ["gateway_connected"]=false,
        ["gif_auto_play"]=false, ["guild_folders"]=Array.Empty<object>(), ["guild_positions"]=Array.Empty<string>(), ["inline_attachment_media"]=true,
        ["inline_embed_media"]=true, ["locale"]="en-US", ["message_display_compact"]=false, ["native_phone_integration_enabled"]=true,
        ["render_embeds"]=true, ["render_reactions"]=true, ["restricted_guilds"]=Array.Empty<string>(), ["show_current_game"]=true,
        ["status"]="online", ["stream_notifications_enabled"]=false, ["theme"]="dark", ["timezone_offset"]=0, ["view_nsfw_guilds"]=true
    };
    private static readonly string[] SettingsJson = ["custom_status","friend_source_flags","guild_folders","guild_positions","restricted_guilds"];
    private static async Task<int> CreateSettings(SqlConnection db, SqlTransaction tx, CancellationToken ct)
    {
        var columns = string.Join(',',SettingsDefaults.Keys.Select(k => $"[{k}]"));
        var names = string.Join(',',SettingsDefaults.Keys.Select(k => $"@{k}"));
        var values = SettingsDefaults.Select(x => (x.Key, x.Value is not null && SettingsJson.Contains(x.Key) ? JsonSerializer.Serialize(x.Value) : x.Value)).ToArray();
        await using var cmd = AccountSql.Command(db,$"INSERT INTO dbo.user_settings ({columns}) OUTPUT inserted.[index] VALUES ({names});",tx,values);
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }
    private static async Task<Dictionary<string,object?>> ReadSettings(SqlConnection db, long id, SqlTransaction? tx, CancellationToken ct)
    {
        // Plain join on the caller's connection (and transaction, when one is open). Cells mirror
        // AccountSql.Row: the JSON columns deserialize, everything else is boxed as stored.
        UserSetting? row;
        await using (var ef = EfAccountReads.Bound(db, tx))
            row = await EfAccountReads.SettingsRow(ef, id, ct);
        var values = new Dictionary<string,object?>(SettingsDefaults);
        if (row is not null) foreach (var (k, v) in SettingCells(row)) if (v is not null) values[k] = v;
        // Pinned @me/settings.ts returns UserSettings.toLegacy(protos.userSettings): the proto document
        // wins for every field it carries. The fields below are the ones this server also keeps in
        // dbo.user_settings; upstream fields with no legacy column here (activity restricted guilds,
        // passwordless, view_nsfw_commands) have no native counterpart to overwrite.
        string? protoJson;
        await using (var proto = AccountSql.Command(db, "SELECT user_settings FROM dbo.user_settings_protos WHERE user_id=@id;", tx, ("id", id)))
            protoJson = await proto.ExecuteScalarAsync(ct) as string;
        var document = protoJson is not null ? JsonNode.Parse(protoJson) as JsonObject : null;
        if (document is not null) ApplyProtoLegacy(document, values);
        ApplyLegacyOnly(document, values);
        return values;
    }

    // Fields UserSettings.toLegacy returns that have no legacy column in dbo.user_settings
    // (src/database/entities/UserSettings.ts:118). They come only from the proto document, with the
    // upstream defaults when it is absent. guildFolders overrides the stored folder columns.
    private static void ApplyLegacyOnly(JsonObject? document, Dictionary<string,object?> values)
    {
        List<string>? Ids(string section, string field) =>
            document is not null && At(document, section, field) is JsonArray array
                ? array.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList() : null;
        bool? Flag(string section, string field)
        {
            var node = document is null ? null : At(document, section, field);
            if (node is JsonObject wrapper) node = wrapper["value"];
            return node is JsonValue value && bool.TryParse(value.ToString(), out var parsed) ? parsed : null;
        }
        long? WrappedLong(JsonNode? node) => node is JsonObject wrapper ? wrapper["value"]?.ToString() is string w && long.TryParse(w, out var l) ? l : null
            : long.TryParse(node?.ToString(), out var direct) ? direct : null;
        int? WrappedInt(JsonNode? node) => node is JsonObject wrapper ? wrapper["value"]?.ToString() is string w && int.TryParse(w, out var i) ? i : null
            : int.TryParse(node?.ToString(), out var direct) ? direct : null;

        values["activity_restricted_guild_ids"] = Ids("privacy", "activityRestrictedGuildIds") ?? [];
        values["activity_joining_restricted_guild_ids"] = Ids("privacy", "activityJoiningRestrictedGuildIds") ?? [];
        values["allow_activity_party_privacy_friends"] = Flag("privacy", "allowActivityPartyPrivacyFriends") ?? true;
        values["allow_activity_party_privacy_voice_channel"] = Flag("privacy", "allowActivityPartyPrivacyVoiceChannel") ?? true;
        values["passwordless"] = Flag("privacy", "passwordless") ?? true;
        values["view_nsfw_commands"] = Flag("textAndImages", "viewNsfwCommands") ?? false;
        if (document is not null && At(document, "guildFolders", "guildPositions") is JsonArray positions)
            values["guild_positions"] = positions.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToArray();
        if (document is not null && At(document, "guildFolders", "folders") is JsonArray folders)
            values["guild_folders"] = folders.OfType<JsonObject>().Select(folder => new Dictionary<string, object?>
            {
                ["guild_ids"] = (folder["guildIds"] as JsonArray ?? []).Select(x => x?.ToString() ?? "").ToArray(),
                ["id"] = WrappedLong(folder["id"]),
                ["name"] = folder["name"]?.ToString(),
                ["color"] = WrappedInt(folder["color"]),
            }).ToArray();
    }

    private static JsonNode? At(JsonObject document, params string[] path)
    {
        JsonNode? node = document;
        foreach (var part in path) node = (node as JsonObject)?[part];
        return node;
    }
    private static bool? ProtoBool(JsonObject document, params string[] path) =>
        At(document, path) is JsonValue value && bool.TryParse(value.ToString(), out var parsed) ? parsed : null;
    private static int? ProtoInt(JsonObject document, params string[] path) =>
        At(document, path) is JsonValue value && int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    private static string? ProtoString(JsonObject document, params string[] path) =>
        At(document, path) is JsonValue value && value.TryGetValue<string>(out var parsed) ? parsed : null;
    private static List<string>? ProtoIds(JsonObject document, params string[] path) =>
        At(document, path) is JsonArray array ? array.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList() : null;

    private static readonly string[] LegacyThemes = ["dark", "light", "darker", "midnight"];
    private static void ApplyProtoLegacy(JsonObject document, Dictionary<string,object?> values)
    {
        void Set(string key, object? value) { if (value is not null) values[key] = value; }
        Set("afk_timeout", ProtoInt(document, "voiceAndVideo", "afkTimeout"));
        Set("native_phone_integration_enabled", ProtoBool(document, "voiceAndVideo", "nativePhoneIntegrationEnabled"));
        Set("stream_notifications_enabled", ProtoBool(document, "voiceAndVideo", "streamNotificationsEnabled"));
        Set("allow_accessibility_detection", ProtoBool(document, "privacy", "allowAccessibilityDetection"));
        Set("contact_sync_enabled", ProtoBool(document, "privacy", "contactSyncEnabled"));
        Set("default_guilds_restricted", ProtoBool(document, "privacy", "defaultGuildsRestricted"));
        Set("detect_platform_accounts", ProtoBool(document, "privacy", "detectPlatformAccounts"));
        Set("friend_discovery_flags", ProtoInt(document, "privacy", "friendDiscoveryFlags"));
        if (ProtoInt(document, "privacy", "friendSourceFlags") is int sources)
            values["friend_source_flags"] = (sources & 14) == 14
                ? new { all = true }
                : (object)new { mutual_friends = (sources & 2) != 0, mutual_guilds = (sources & 4) != 0 };
        Set("restricted_guilds", ProtoIds(document, "privacy", "restrictedGuildIds"));
        Set("animate_emoji", ProtoBool(document, "textAndImages", "animateEmoji"));
        Set("animate_stickers", ProtoInt(document, "textAndImages", "animateStickers"));
        Set("convert_emoticons", ProtoBool(document, "textAndImages", "convertEmoticons"));
        Set("enable_tts_command", ProtoBool(document, "textAndImages", "enableTtsCommand"));
        Set("explicit_content_filter", ProtoInt(document, "textAndImages", "explicitContentFilter"));
        Set("gif_auto_play", ProtoBool(document, "textAndImages", "gifAutoPlay"));
        Set("inline_attachment_media", ProtoBool(document, "textAndImages", "inlineAttachmentMedia"));
        Set("inline_embed_media", ProtoBool(document, "textAndImages", "inlineEmbedMedia"));
        Set("message_display_compact", ProtoBool(document, "textAndImages", "messageDisplayCompact"));
        Set("render_embeds", ProtoBool(document, "textAndImages", "renderEmbeds"));
        Set("render_reactions", ProtoBool(document, "textAndImages", "renderReactions"));
        Set("view_nsfw_guilds", ProtoBool(document, "textAndImages", "viewNsfwGuilds"));
        Set("developer_mode", ProtoBool(document, "appearance", "developerMode"));
        Set("disable_games_tab", ProtoBool(document, "gameLibrary", "disableGamesTab"));
        Set("locale", ProtoString(document, "localization", "locale"));
        Set("timezone_offset", ProtoInt(document, "localization", "timezoneOffset"));
        Set("status", ProtoString(document, "status", "status"));
        Set("show_current_game", ProtoBool(document, "status", "showCurrentGame"));
        if (ProtoInt(document, "appearance", "theme") is int theme and >= 1 and <= 4) values["theme"] = LegacyThemes[theme - 1];
        if (At(document, "status", "customStatus") is JsonObject custom)
        {
            var text = custom["text"]?.ToString();
            var emojiName = custom["emojiName"]?.ToString();
            var expires = long.TryParse(custom["expiresAtMs"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var at) && at > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(at).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) : null;
            values["custom_status"] = text is null && emojiName is null ? null : new
            {
                text = string.IsNullOrEmpty(text) ? null : text, emoji_id = custom["emojiId"]?.ToString() is { Length: > 0 } id ? id : null,
                emoji_name = string.IsNullOrEmpty(emojiName) ? null : emojiName, expires_at = expires
            };
        }
    }

    // Same per-cell conversions as AccountSql.Row over the settings projection: JSON columns become
    // JsonElements, DateTimes would be stamped UTC (none of these columns are timestamps).
    private static IEnumerable<(string Key, object? Value)> SettingCells(UserSetting s)
    {
        object? Cell(string key, object? value) => value is string json && SettingsJson.Contains(key)
            ? JsonSerializer.Deserialize<JsonElement>(json) : value;
        yield return ("afk_timeout", s.AfkTimeout);
        yield return ("allow_accessibility_detection", s.AllowAccessibilityDetection);
        yield return ("animate_emoji", s.AnimateEmoji);
        yield return ("animate_stickers", s.AnimateStickers);
        yield return ("contact_sync_enabled", s.ContactSyncEnabled);
        yield return ("convert_emoticons", s.ConvertEmoticons);
        yield return ("custom_status", Cell("custom_status", s.CustomStatus));
        yield return ("default_guilds_restricted", s.DefaultGuildsRestricted);
        yield return ("detect_platform_accounts", s.DetectPlatformAccounts);
        yield return ("developer_mode", s.DeveloperMode);
        yield return ("disable_games_tab", s.DisableGamesTab);
        yield return ("enable_tts_command", s.EnableTtsCommand);
        yield return ("explicit_content_filter", s.ExplicitContentFilter);
        yield return ("friend_discovery_flags", s.FriendDiscoveryFlags);
        yield return ("friend_source_flags", Cell("friend_source_flags", s.FriendSourceFlags));
        yield return ("gateway_connected", s.GatewayConnected);
        yield return ("gif_auto_play", s.GifAutoPlay);
        yield return ("guild_folders", Cell("guild_folders", s.GuildFolders));
        yield return ("guild_positions", Cell("guild_positions", s.GuildPositions));
        yield return ("inline_attachment_media", s.InlineAttachmentMedia);
        yield return ("inline_embed_media", s.InlineEmbedMedia);
        yield return ("locale", s.Locale);
        yield return ("message_display_compact", s.MessageDisplayCompact);
        yield return ("native_phone_integration_enabled", s.NativePhoneIntegrationEnabled);
        yield return ("render_embeds", s.RenderEmbeds);
        yield return ("render_reactions", s.RenderReactions);
        yield return ("restricted_guilds", Cell("restricted_guilds", s.RestrictedGuilds));
        yield return ("show_current_game", s.ShowCurrentGame);
        yield return ("status", s.Status);
        yield return ("stream_notifications_enabled", s.StreamNotificationsEnabled);
        yield return ("theme", s.Theme);
        yield return ("timezone_offset", s.TimezoneOffset);
        yield return ("view_nsfw_guilds", s.ViewNsfwGuilds);
    }

    // Writes one settings column from the closed SettingsDefaults key set. JSON columns arrive as raw
    // JSON text (or null); the scalars arrive already typed by the PATCH switch.
    private static void ApplySetting(UserSetting row, string key, object? value)
    {
        switch (key)
        {
            case "afk_timeout": row.AfkTimeout = (int?)value; break;
            case "allow_accessibility_detection": row.AllowAccessibilityDetection = (bool?)value; break;
            case "animate_emoji": row.AnimateEmoji = (bool?)value; break;
            case "animate_stickers": row.AnimateStickers = (int?)value; break;
            case "contact_sync_enabled": row.ContactSyncEnabled = (bool?)value; break;
            case "convert_emoticons": row.ConvertEmoticons = (bool?)value; break;
            case "custom_status": row.CustomStatus = (string?)value; break;
            case "default_guilds_restricted": row.DefaultGuildsRestricted = (bool?)value; break;
            case "detect_platform_accounts": row.DetectPlatformAccounts = (bool?)value; break;
            case "developer_mode": row.DeveloperMode = (bool?)value; break;
            case "disable_games_tab": row.DisableGamesTab = (bool?)value; break;
            case "enable_tts_command": row.EnableTtsCommand = (bool?)value; break;
            case "explicit_content_filter": row.ExplicitContentFilter = (int?)value; break;
            case "friend_discovery_flags": row.FriendDiscoveryFlags = (int?)value; break;
            case "friend_source_flags": row.FriendSourceFlags = (string?)value; break;
            case "gateway_connected": row.GatewayConnected = (bool?)value; break;
            case "gif_auto_play": row.GifAutoPlay = (bool?)value; break;
            case "guild_folders": row.GuildFolders = (string?)value; break;
            case "guild_positions": row.GuildPositions = (string?)value; break;
            case "inline_attachment_media": row.InlineAttachmentMedia = (bool?)value; break;
            case "inline_embed_media": row.InlineEmbedMedia = (bool?)value; break;
            case "locale": row.Locale = (string?)value; break;
            case "message_display_compact": row.MessageDisplayCompact = (bool?)value; break;
            case "native_phone_integration_enabled": row.NativePhoneIntegrationEnabled = (bool?)value; break;
            case "render_embeds": row.RenderEmbeds = (bool?)value; break;
            case "render_reactions": row.RenderReactions = (bool?)value; break;
            case "restricted_guilds": row.RestrictedGuilds = (string?)value; break;
            case "show_current_game": row.ShowCurrentGame = (bool?)value; break;
            case "status": row.Status = (string?)value; break;
            case "stream_notifications_enabled": row.StreamNotificationsEnabled = (bool?)value; break;
            case "theme": row.Theme = (string?)value; break;
            case "timezone_offset": row.TimezoneOffset = (int?)value; break;
            case "view_nsfw_guilds": row.ViewNsfwGuilds = (bool?)value; break;
            default: throw new InvalidOperationException("Unknown user setting " + key);
        }
    }
    private static async Task<IResult> GetSettings(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        return Results.Json(await ReadSettings(db,Me(http).UserId,null,ct));
    }
    private static async Task<IResult> PatchSettings(JsonElement body,HttpContext http,SpacebarDatabase database,CancellationToken ct)
    {
        Object(body);
        var changes = new Dictionary<string,object?>();
        foreach (var prop in body.EnumerateObject())
        {
            if (!SettingsDefaults.TryGetValue(prop.Name,out var basis)) throw Field(prop.Name,"BASE_TYPE_INVALID","Unknown user setting.");
            var val = prop.Value; object? value;
            if (SettingsJson.Contains(prop.Name))
            {
                bool valid = prop.Name switch {
                    "custom_status" => val.ValueKind is JsonValueKind.Object or JsonValueKind.Null,
                    "friend_source_flags" => val.ValueKind == JsonValueKind.Object && val.EnumerateObject().All(x => x.Value.ValueKind is JsonValueKind.True or JsonValueKind.False),
                    "guild_folders" => val.ValueKind == JsonValueKind.Array && val.EnumerateArray().All(x => x.ValueKind == JsonValueKind.Object),
                    _ => val.ValueKind == JsonValueKind.Array && val.EnumerateArray().All(x => x.ValueKind == JsonValueKind.String && long.TryParse(x.GetString(),out var n) && n > 0)
                };
                if (!valid || val.GetRawText().Length > 131072) throw Field(prop.Name,"BASE_TYPE_INVALID","Invalid setting value.");
                value = val.ValueKind == JsonValueKind.Null ? null : val.GetRawText();
            }
            else if (basis is bool && val.ValueKind is JsonValueKind.True or JsonValueKind.False) value = val.GetBoolean();
            else if (basis is int && val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var i)) value = i;
            else if (basis is string && val.ValueKind == JsonValueKind.String && val.GetString() is { Length: >0 and <=32 } text)
            {
                if (prop.Name=="status" && text is not ("online" or "offline" or "idle" or "dnd" or "invisible") || prop.Name=="theme" && text is not ("light" or "dark" or "darker" or "midnight"))
                    throw Field(prop.Name,"BASE_TYPE_INVALID","Unknown setting value.");
                value = prop.Name == "locale" && text == "en" ? "en-US" : text;
            }
            else throw Field(prop.Name,"BASE_TYPE_INVALID","Invalid setting value.");
            changes[prop.Name]=value;
        }
        var me = Me(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        if (changes.Count > 0)
        {
            await using var lookup = AccountSql.Command(db,"SELECT settings_index FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id AND bot=0;",tx,("id",me.UserId));
            var existing = await lookup.ExecuteScalarAsync(ct);
            if (existing is null) return Error(404,10013,"Unknown user.");
            int index;
            if (existing is int n) index = n;
            else
            {
                index = await CreateSettings(db,tx,ct);
                // Single-statement link write on the caller's connection and transaction.
                await using var link = EfAccountReads.Bound(db, tx);
                await EfAccountReads.LinkSettings(link, me.UserId, index, ct);
            }
            // The column set is the closed SettingsDefaults key set, so this is one UPDATE of those
            // properties on the caller's connection and Serializable transaction.
            await using (var ef = EfAccountReads.Bound(db, tx))
            {
                var row = await ef.UserSettings.AsTracking().FirstAsync(s => s.Index == index, ct);
                foreach (var (key, value) in changes) ApplySetting(row, key, value);
                await ef.SaveChangesAsync(ct);
            }
            if (changes.TryGetValue("status",out var status))
            {
                // Pinned UserPreferenceSettings.ts updates every non-offline session of the user, not only the caller's.
                await using var ef = EfAccountReads.Bound(db, tx);
                await EfAccountReads.BroadcastSessionStatus(ef, me.UserId, (string)status!, ct);
            }
            // The same request also mirrors the changed legacy settings into the client proto document
            // (UserSettings.toProtoCategories + UserSettingsProtos.stageUserSettings), so the announcement below carries them.
            var categories = ProtoCategories(changes);
            if (categories.Count > 0) await StageProtos(db,tx,me.UserId,categories,ct);
        }
        var settings=await ReadSettings(db,me.UserId,tx,ct);
        await tx.CommitAsync(ct);
        // Upstream announces only when a proto category changed (categories.length), and presence only for a status change.
        if (changes.Count > 0)
        {
            var gateway=http.RequestServices.GetRequiredService<SpacebarEvents>();
            // Announce to every session of this user, the caller's included: UserSettingsProtos.announceUserSettings().
            await AnnounceSettings(db,gateway,me.UserId,ct);
            if (changes.ContainsKey("status")) await BroadcastPresence(db,gateway,me.UserId,ct);
        }
        return Results.Json(settings);
    }

    // Subset of the pinned UserSettings.toProtoCategories for the settings this endpoint accepts. A
    // category maps to the same proto field names the stored document uses (Google.Protobuf JsonFormatter camelCase).
    private static Dictionary<string,Dictionary<string,JsonNode?>> ProtoCategories(Dictionary<string,object?> changes)
    {
        var categories = new Dictionary<string,Dictionary<string,JsonNode?>>(StringComparer.Ordinal);
        void Set(string category,string field,JsonNode? value)
        {
            if (value is null || value is JsonValue v && v.GetValueKind() is JsonValueKind.Undefined) return;
            if (!categories.TryGetValue(category,out var fields)) categories[category] = fields = [];
            fields[field] = value;
        }
        JsonNode? Str(string key) => changes.TryGetValue(key,out var value) && value is string text ? JsonValue.Create(text) : null;
        JsonNode? Bool(string key) => changes.TryGetValue(key,out var value) && value is bool b ? JsonValue.Create(b) : null;
        JsonNode? Num(string key) => changes.TryGetValue(key,out var value) && value is int i ? JsonValue.Create(i) : null;
        JsonNode? Ids(string key) => changes.TryGetValue(key,out var value) && value is string json && JsonNode.Parse(json) is JsonArray array
            ? new JsonArray(array.Select(x => JsonValue.Create(x!.GetValue<string>())).ToArray()) : null;
        Set("voiceAndVideo","afkTimeout",Num("afk_timeout"));
        Set("voiceAndVideo","nativePhoneIntegrationEnabled",Bool("native_phone_integration_enabled"));
        Set("voiceAndVideo","streamNotificationsEnabled",Bool("stream_notifications_enabled"));
        Set("privacy","allowAccessibilityDetection",Bool("allow_accessibility_detection"));
        Set("privacy","contactSyncEnabled",Bool("contact_sync_enabled"));
        Set("privacy","defaultGuildsRestricted",Bool("default_guilds_restricted"));
        Set("privacy","detectPlatformAccounts",Bool("detect_platform_accounts"));
        Set("privacy","friendDiscoveryFlags",Num("friend_discovery_flags"));
        // Friend-source bits: ALL (14) when "all" or unset, otherwise MUTUAL_FRIENDS (2) | MUTUAL_GUILDS (4).
        if (changes.TryGetValue("friend_source_flags",out var sources) && sources is string sourceJson && JsonNode.Parse(sourceJson) is JsonObject source)
        {
            bool all = source["all"] is JsonValue a && a.GetValue<bool>();
            int flags = all ? 14 : ((source["mutual_friends"] is JsonValue f && f.GetValue<bool>() ? 2 : 0) | (source["mutual_guilds"] is JsonValue g && g.GetValue<bool>() ? 4 : 0));
            // google.protobuf.UInt32Value maps to a bare JSON number (PreloadedUserSettings.proto:331).
            Set("privacy","friendSourceFlags",JsonValue.Create(flags));
        }
        Set("privacy","restrictedGuildIds",Ids("restricted_guilds"));
        Set("textAndImages","animateEmoji",Bool("animate_emoji"));
        Set("textAndImages","animateStickers",Num("animate_stickers"));
        Set("textAndImages","convertEmoticons",Bool("convert_emoticons"));
        Set("textAndImages","enableTtsCommand",Bool("enable_tts_command"));
        Set("textAndImages","explicitContentFilter",Num("explicit_content_filter"));
        Set("textAndImages","gifAutoPlay",Bool("gif_auto_play"));
        Set("textAndImages","inlineAttachmentMedia",Bool("inline_attachment_media"));
        Set("textAndImages","inlineEmbedMedia",Bool("inline_embed_media"));
        Set("textAndImages","messageDisplayCompact",Bool("message_display_compact"));
        Set("textAndImages","renderEmbeds",Bool("render_embeds"));
        Set("textAndImages","renderReactions",Bool("render_reactions"));
        Set("textAndImages","viewNsfwGuilds",Bool("view_nsfw_guilds"));
        Set("appearance","developerMode",Bool("developer_mode"));
        Set("appearance","theme",changes.TryGetValue("theme",out var theme) && theme is string themeName && themeName is "dark" or "light" or "darker" or "midnight"
            ? JsonValue.Create(Array.IndexOf(new[] { "dark", "light", "darker", "midnight" }, themeName) + 1) : null);
        Set("gameLibrary","disableGamesTab",Bool("disable_games_tab"));
        Set("localization","locale",Str("locale"));
        Set("localization","timezoneOffset",Num("timezone_offset"));
        Set("status","status",Str("status"));
        Set("status","showCurrentGame",Bool("show_current_game"));
        if (changes.TryGetValue("custom_status",out var custom))
        {
            if (custom is null) Set("status","customStatus",null);
            else if (custom is string customJson && JsonNode.Parse(customJson) is JsonObject c)
                Set("status","customStatus",new JsonObject {
                    ["text"] = c["text"]?.GetValue<string>() ?? "", ["emojiId"] = c["emoji_id"]?.GetValue<string>() ?? "0",
                    ["emojiName"] = c["emoji_name"]?.GetValue<string>() ?? "",
                    ["expiresAtMs"] = c["expires_at"] is JsonValue exp && DateTimeOffset.TryParse(exp.GetValue<string>(),out var at) ? JsonValue.Create(at.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)) : JsonValue.Create("0"),
                    ["createdAtMs"] = JsonValue.Create(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)) });
        }
        return categories;
    }

    // Read-modify-write of the proto document under UPDLOCK/HOLDLOCK, inside the caller's transaction. An absent
    // row is created first (the same "getOrDefault" initialisation the settings-proto endpoint performs).
    private static async Task StageProtos(SqlConnection db,SqlTransaction tx,long user,Dictionary<string,Dictionary<string,JsonNode?>> categories,CancellationToken ct)
    {
        await using var ensure = AccountSql.Command(db,"""
            IF NOT EXISTS (SELECT 1 FROM dbo.user_settings_protos WITH (UPDLOCK,HOLDLOCK) WHERE user_id=@u)
                INSERT dbo.user_settings_protos (user_id,user_settings,frecency_settings) VALUES (@u,N'{"versions":{}}',N'{"versions":{"clientVersion":0,"serverVersion":0,"dataVersion":0}}');
            """,tx,("u",user));
        await ensure.ExecuteNonQueryAsync(ct);
        await using var read = AccountSql.Command(db,"SELECT user_settings FROM dbo.user_settings_protos WITH (UPDLOCK,HOLDLOCK) WHERE user_id=@u;",tx,("u",user));
        var stored = await read.ExecuteScalarAsync(ct) as string;
        var current = JsonNode.Parse(stored ?? SettingsMessage.DefaultJson)!.AsObject();
        foreach (var (category,fields) in categories)
        {
            var section = current[category] as JsonObject ?? [];
            foreach (var (field,value) in fields) section[field] = value?.DeepClone();
            current[category] = section;
        }
        var versions = current["versions"] as JsonObject ?? [];
        versions["clientVersion"] = versions["clientVersion"] is JsonNode cv && ulong.TryParse(cv.ToString(),out var c) ? c : 0;
        versions["serverVersion"] = versions["serverVersion"] is JsonNode sv && ulong.TryParse(sv.ToString(),out var s) ? s : 0;
        versions["dataVersion"] = (versions["dataVersion"] is JsonNode dv && ulong.TryParse(dv.ToString(),out var d) ? d : 0) + 1;
        current["versions"] = versions;
        // Single-statement column write on the caller's connection and transaction (the row was locked above).
        await using (var ef = EfAccountReads.Bound(db, tx))
            await EfAccountReads.WriteProtoSettings(ef, user, current.ToJsonString(), ct);
    }

    // Same wire shape as SettingsProtoEndpoints.Patch: USER_SETTINGS_PROTO_UPDATE to every session of the user.
    private static async Task AnnounceSettings(SqlConnection db,SpacebarEvents gateway,long user,CancellationToken ct)
    {
        // Plain autocommit read on the caller's connection (the settings transaction has committed).
        string? stored;
        await using (var ef = EfAccountReads.Bound(db))
            stored = await EfAccountReads.ProtoSettings(ef, user, ct);
        var value = SettingsMessage.Preloaded.FromStorage(stored);
        gateway.PublishToUser(user,"USER_SETTINGS_PROTO_UPDATE",new
        {
            settings = new { proto = value.Base64, type = 1 },
            json_settings = new { proto = value.Json, type = "user_settings" },
            partial = false
        });
    }

    // User.theme_colors is a numeric array upstream (TypeORM int4[]); this schema stores its JSON text.
    // Normalise both a JSON array cell and a double-encoded JSON string before publishing presence.
    private static object? ThemeColorArray(object? value) => value switch
    {
        null => null,
        JsonElement { ValueKind: JsonValueKind.Array } array => array.EnumerateArray().Select(x => x.GetInt32()).ToArray(),
        JsonElement { ValueKind: JsonValueKind.String } text => ParseThemeColors(text.GetString()),
        string text => ParseThemeColors(text),
        _ => value
    };

    private static int[]? ParseThemeColors(string? text)
    {
        if (text is null) return null;
        try { return JsonSerializer.Deserialize<int[]>(text); }
        catch (JsonException) { return []; }
    }

    // Pinned broadcastPresence: the user's own public presence to friends and open-DM peers (GatewayMembers.PresenceAudience).
    internal static async Task BroadcastPresence(SqlConnection db,SpacebarEvents gateway,long user,CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db,$"""
            SELECT CONVERT(varchar(20),u.id) id,u.username,u.discriminator,u.avatar,u.public_flags,u.accent_color,u.banner,u.bio,u.bot,
              u.premium_since,u.premium_type,u.theme_colors,u.pronouns,u.badge_ids,u.avatar_decoration_data,u.display_name_styles,u.collectibles,u.primary_guild,
              s.status,s.activities,s.client_status
            FROM dbo.users u OUTER APPLY (SELECT TOP (1) x.status,x.activities,x.client_status FROM dbo.sessions x
              WHERE x.user_id=u.id AND x.is_admin_session=0
              ORDER BY CASE x.status WHEN 'online' THEN 0 WHEN 'idle' THEN 1 WHEN 'dnd' THEN 2 WHEN 'invisible' THEN 3 WHEN 'offline' THEN 4 ELSE 5 END
                + 2*(SELECT COUNT(*) FROM OPENJSON(x.activities)),x.last_seen DESC,x.session_id) s
            WHERE u.id=@u;
            """,null,("u",user));
        Dictionary<string,object?> row;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return;
            row = AccountSql.Row(reader,"theme_colors","badge_ids","avatar_decoration_data","display_name_styles","collectibles","primary_guild","activities","client_status");
        }
        await using var audienceCmd = AccountSql.Command(db,GatewayState.PresenceAudience,null,("subject",user));
        var audience = new HashSet<long>();
        await using (var reader = await audienceCmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) audience.Add(reader.GetInt64(0));
        // Hidden statuses are never published as such; GatewayMembers.PublicPresence maps unknown/hidden to offline.
        string status = row["status"] as string switch { "online" => "online", "idle" => "idle", "dnd" => "dnd", _ => "offline" };
        var presence = new Dictionary<string,object?> {
            ["user"] = new Dictionary<string,object?> {
                ["id"]=row["id"], ["username"]=row["username"], ["discriminator"]=row["discriminator"], ["avatar"]=row["avatar"],
                ["public_flags"]=row["public_flags"], ["accent_color"]=row["accent_color"], ["banner"]=row["banner"], ["bio"]=row["bio"], ["bot"]=row["bot"],
                ["premium_since"]=row["premium_since"], ["premium_type"]=row["premium_type"], ["theme_colors"]=ThemeColorArray(row["theme_colors"]), ["pronouns"]=row["pronouns"],
                ["badge_ids"]=row["badge_ids"], ["avatar_decoration_data"]=row["avatar_decoration_data"], ["display_name_styles"]=row["display_name_styles"],
                ["collectibles"]=row["collectibles"], ["primary_guild"]=row["primary_guild"] },
            ["status"] = status,
            ["activities"] = status == "offline" ? new JsonArray() : row["activities"] ?? new JsonArray(),
            ["client_status"] = status == "offline" ? new JsonObject() : row["client_status"] ?? new JsonObject() };
        gateway.PublishPresence(user,presence,audience,null);
    }
}
