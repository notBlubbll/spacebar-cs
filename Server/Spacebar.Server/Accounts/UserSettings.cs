// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private static readonly Dictionary<string,object?> SettingsDefaults = new() {
        ["afk_timeout"]=3600, ["allow_accessibility_detection"]=true, ["animate_emoji"]=true, ["animate_stickers"]=0,
        ["contact_sync_enabled"]=false, ["convert_emoticons"]=false, ["custom_status"]=null, ["default_guilds_restricted"]=false,
        ["detect_platform_accounts"]=false, ["developer_mode"]=true, ["disable_games_tab"]=true, ["enable_tts_command"]=false,
        ["explicit_content_filter"]=0, ["friend_discovery_flags"]=0, ["friend_source_flags"]=new { all=true }, ["gateway_connected"]=false,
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
        string fields = string.Join(',',SettingsDefaults.Keys.Select(k => "s.[" + k + "]"));
        await using var cmd = AccountSql.Command(db,$"SELECT {fields} FROM dbo.users u JOIN dbo.user_settings s ON s.[index]=u.settings_index WHERE u.id=@id;",tx,("id",id));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var values = new Dictionary<string,object?>(SettingsDefaults);
        if (await reader.ReadAsync(ct)) foreach (var (k,v) in AccountSql.Row(reader,SettingsJson)) if (v is not null) values[k]=v;
        return values;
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
            string setters = string.Join(',',changes.Keys.Select(k => $"[{k}]=@{k}")); // keys are restricted to SettingsDefaults
            await using var lookup = AccountSql.Command(db,"SELECT settings_index FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id AND bot=0;",tx,("id",me.UserId));
            var existing = await lookup.ExecuteScalarAsync(ct);
            if (existing is null) return Error(404,10013,"Unknown user.");
            int index;
            if (existing is int n) index = n;
            else
            {
                index = await CreateSettings(db,tx,ct);
                await using var link = AccountSql.Command(db,"UPDATE dbo.users SET settings_index=@s WHERE id=@id;",tx,("s",index),("id",me.UserId));
                await link.ExecuteNonQueryAsync(ct);
            }
            await using var cmd = AccountSql.Command(db,$"UPDATE dbo.user_settings SET {setters} WHERE [index]=@s;",tx,changes.Select(x => (x.Key,x.Value)).Append(("s",(object?)index)).ToArray());
            await cmd.ExecuteNonQueryAsync(ct);
            if (changes.TryGetValue("status",out var status))
            {
                // Pinned UserPreferenceSettings.ts updates every non-offline session of the user, not only the caller's.
                await using var set = AccountSql.Command(db,"UPDATE dbo.sessions SET status=@status WHERE user_id=@id AND status<>N'offline' AND is_admin_session=0;",tx,("status",status),("id",me.UserId));
                await set.ExecuteNonQueryAsync(ct);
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
            Set("privacy","friendSourceFlags",new JsonObject { ["value"] = flags });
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
        await using var write = AccountSql.Command(db,"UPDATE dbo.user_settings_protos SET user_settings=@json WHERE user_id=@u;",tx,("u",user),("json",current.ToJsonString()));
        await write.ExecuteNonQueryAsync(ct);
    }

    // Same wire shape as SettingsProtoEndpoints.Patch: USER_SETTINGS_PROTO_UPDATE to every session of the user.
    private static async Task AnnounceSettings(SqlConnection db,SpacebarEvents gateway,long user,CancellationToken ct)
    {
        await using var read = AccountSql.Command(db,"SELECT user_settings FROM dbo.user_settings_protos WHERE user_id=@u;",null,("u",user));
        var value = SettingsMessage.Preloaded.FromStorage(await read.ExecuteScalarAsync(ct) as string);
        gateway.PublishToUser(user,"USER_SETTINGS_PROTO_UPDATE",new
        {
            settings = new { proto = value.Base64, type = 1 },
            json_settings = new { proto = value.Json, type = "user_settings" },
            partial = false
        });
    }

    // Pinned broadcastPresence: the user's own public presence to friends and open-DM peers (GatewayMembers.PresenceAudience).
    private static async Task BroadcastPresence(SqlConnection db,SpacebarEvents gateway,long user,CancellationToken ct)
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
                ["premium_since"]=row["premium_since"], ["premium_type"]=row["premium_type"], ["theme_colors"]=row["theme_colors"], ["pronouns"]=row["pronouns"],
                ["badge_ids"]=row["badge_ids"], ["avatar_decoration_data"]=row["avatar_decoration_data"], ["display_name_styles"]=row["display_name_styles"],
                ["collectibles"]=row["collectibles"], ["primary_guild"]=row["primary_guild"] },
            ["status"] = status,
            ["activities"] = status == "offline" ? new JsonArray() : row["activities"] ?? new JsonArray(),
            ["client_status"] = status == "offline" ? new JsonObject() : row["client_status"] ?? new JsonObject() };
        gateway.PublishPresence(user,presence,audience,null);
    }
}
