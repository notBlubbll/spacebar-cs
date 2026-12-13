// SPDX-License-Identifier: AGPL-3.0-or-later
// READY assembly: spacebar/server fb69198a src/gateway/opcodes/Identify.ts and src/util/dtos/ReadyGuildDTO.ts.
// Native antecedent: spacebar/server-cs d75224a Spacebar.Gateway/Events/Identify.cs (scoped guilds, DMs and relationships).
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal sealed partial class GatewayState(SqlConnection db, SqlTransaction? tx, HttpContext http, SpacebarSessions.Identity identity, CancellationToken ct)
{
    private readonly GuildStore store = new(db, tx, ct);
    private long User => identity.UserId;
    private static readonly object[] Empty = [];

    // Identify.ts:769 `country_code`: the stored location country, otherwise the region of the
    // locale ("en-US" -> "US"), defaulting to "US" when the locale has no region.
    private static string CountryCode(object? locale)
    {
        var parts = (locale?.ToString() ?? "").Split('-');
        return (parts.Length > 1 ? parts[1] : "US").ToUpperInvariant();
    }

    // Explicit public projection. Used inside correlated queries; never serialize entire users or sessions rows.
    private const string PublicUser = """
        (SELECT CONVERT(varchar(20),u.id) id,u.username,u.discriminator,u.avatar,u.public_flags,u.accent_color,u.banner,u.bio,u.bot,
          u.premium_since,u.premium_type,JSON_QUERY(u.theme_colors) theme_colors,u.pronouns,JSON_QUERY(u.badge_ids) badge_ids,
          JSON_QUERY(u.avatar_decoration_data) avatar_decoration_data,JSON_QUERY(u.display_name_styles) display_name_styles,
          JSON_QUERY(u.collectibles) collectibles,JSON_QUERY(u.primary_guild) primary_guild FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER)
        """;

    // The native client decodes user_settings as nested group objects (TextAndImagesSettings,
    // VoiceAndVideoSettings, ...) and rejects unknown top-level keys, so map the flat Discord
    // settings document onto those groups and drop fields the client has no slot for.
    private static Dictionary<string, object?> NestedSettings(Dictionary<string, object?> flat)
    {
        var groups = new Dictionary<string, string>(StringComparer.Ordinal);
        void Group(string name, params string[] keys) { foreach (var key in keys) groups[key] = name; }
        Group("text_and_images_settings", "diversity_surrogate", "use_thread_sidebar", "render_spoilers", "emoji_picker_collapsed_sections",
            "sticker_picker_collapsed_sections", "view_image_descriptions", "show_command_suggestions", "inline_attachment_media",
            "inline_embed_media", "gif_auto_play", "render_embeds", "inline_emoji_suggestions_enabled", "display_compact_avatars",
            "use_rich_chat_input", "render_reactions", "animate_emoji", "animate_stickers", "enable_tts_command", "message_display_compact",
            "explicit_content_filter", "view_nsfw_guilds", "convert_emoticons", "expression_suggestions_enabled", "view_nsfw_commands",
            "use_legacy_chat_input", "soundboard_picker_collapsed_sections", "dm_spam_filter", "dm_spam_filter_v2",
            "include_stickers_in_autocomplete", "explicit_content_settings", "keyword_filter_settings", "include_soundmoji_in_autocomplete",
            "gore_content_settings", "default_reaction_emoji", "show_mention_suggestions", "self_harm_content_settings",
            "is_cross_dm_search_enabled", "search_provider", "custom_search_url", "include_game_mentions_in_autocomplete");
        Group("game_library_settings", "install_shortcut_desktop", "disable_games_tab", "install_shortcut_start_menu");
        Group("status_settings", "status_settings", "show_current_game", "status_expires_at_ms", "status_created_at_ms", "custom_status");
        Group("notification_settings", "show_in_app_notifications", "notification_center_acked_before_id", "enable_burst_reaction_notifications",
            "quiet_mode", "focus_mode_expires_at_ms", "reaction_notifications", "game_activity_notifications", "custom_status_push_notifications",
            "game_activity_exclude_steam_notifications", "enable_voice_activity_notifications", "enable_friend_online_notifications",
            "notify_friends_on_go_live", "enable_user_resurrection_notifications", "enable_friend_anniversary_notifications",
            "enable_game_update_notifications", "enable_profile_updates_notifications", "enable_server_trending_notifications",
            "enable_dm_reply_nudge_reminders", "enable_summary_reminder_notifications", "enable_gdm_all_reaction_notifications",
            "enable_friend_gaming_activity_notifications", "enable_upcoming_server_event_notifications",
            "enable_screen_downtime_schedule_notifications", "notify_friends_on_profile_update", "notify_friends_on_come_online",
            "notify_server_members_on_go_live", "notify_friends_on_custom_status_update");
        Group("privacy_settings", "allow_activity_party_privacy_friends", "restricted_guild_ids", "default_guilds_restricted",
            "allow_accessibility_detection", "detect_platform_accounts", "passwordless", "contact_sync_enabled", "friend_source_flags",
            "friend_discovery_flags", "activity_restricted_guild_ids", "default_guilds_activity_restricted",
            "allow_activity_party_privacy_voice_channel", "activity_joining_restricted_guild_ids", "message_request_restricted_guild_ids",
            "default_message_request_restricted", "drops_opted_out", "non_spam_retraining_opt_in", "family_center_enabled",
            "family_center_enabled_v2", "hide_legacy_username", "inappropriate_conversation_warnings", "recent_games_enabled",
            "guilds_leaderboard_opt_out_default", "allow_game_friend_dms_in_discord", "default_guilds_restricted_v2",
            "slayer_sdk_receive_dms_in_game", "default_guilds_activity_restricted_v2", "quests_3p_data_opted_out", "show_local_time",
            "profile_visibility", "hide_friend_request_notes", "ad_topic_opt_outs", "swp_message_promotion_opted_out", "personal_access_opted_out",
            "dm_friends_only");
        Group("debug_settings", "rtc_panel_show_voice_states");
        Group("localization_settings", "locale", "timezone_name", "timezone_offset");
        Group("guild_folders", "folders", "guild_positions");
        Group("voice_and_video_settings", "video_background_filter_desktop", "afk_timeout", "stream_notifications_enabled",
            "native_phone_integration_enabled", "soundboard_settings", "disable_stream_previews", "soundmoji_volume", "always_preview_video");
        var nested = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, group) in groups)
        {
            if (!flat.TryGetValue(key, out var value)) continue;
            if (nested.TryGetValue(group, out var existing) && existing is Dictionary<string, object?> bucket) bucket[key] = value;
            else nested[group] = new Dictionary<string, object?> { [key] = value };
        }
        return nested;
    }

    // libdiscord decodes users with a field-ordered reader, so every user document on the gateway
    // (READY.user, READY.users, member.user, presence.user) must follow the User struct order.
    private static readonly string[] UserKeyOrder = ["id", "username", "discriminator", "global_name", "avatar", "bot", "system", "public_flags", "banner", "accent_color", "avatar_decoration_data", "collectibles", "display_name_styles", "primary_guild", "incomplete", "nsfw_allowed", "bio", "premium_since", "premium_type", "theme_colors", "pronouns", "badge_ids", "typing_indicator_style", "pride_badges", "settings", "flags", "mfa_enabled", "email", "phone", "verified", "premium", "purchased_flags", "premium_usage_flags", "disabled"];

    internal static JsonObject OrderedUser(JsonNode? node)
    {
        var source = node?.AsObject() ?? new JsonObject();
        var ordered = new JsonObject();
        // Every known key is always emitted (null when absent): the reader consumes fields in order
        // and treats a missing key as the next field.
        foreach (var key in UserKeyOrder)
            ordered[key] = source.TryGetPropertyValue(key, out var value) ? value?.DeepClone() : null;
        ordered["incomplete"] = false;
        ordered["nsfw_allowed"] = source["nsfw_allowed"]?.DeepClone() ?? false;
        ordered["bot"] = source["bot"]?.DeepClone() ?? false;
        ordered["system"] = source["system"]?.DeepClone() ?? false;
        ordered["public_flags"] = source["public_flags"]?.DeepClone() ?? 0;
        ordered["premium_type"] = source["premium_type"]?.DeepClone() ?? 0;
        ordered["flags"] = source["flags"]?.DeepClone() ?? 0;
        ordered["mfa_enabled"] = source["mfa_enabled"]?.DeepClone() ?? false;
        ordered["verified"] = source["verified"]?.DeepClone() ?? false;
        ordered["premium"] = source["premium"]?.DeepClone() ?? false;
        ordered["purchased_flags"] = source["purchased_flags"]?.DeepClone() ?? 0;
        ordered["disabled"] = source["disabled"]?.DeepClone() ?? false;
        foreach (var (key, value) in source) if (!ordered.ContainsKey(key)) ordered[key] = value?.DeepClone();
        return ordered;
    }

    private async Task<List<JsonObject>> Rows(string sql, string[] json, params (string, object?)[] args)
    {
        await using var cmd = AccountSql.Command(db, sql, tx, args);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<JsonObject>();
        while (await reader.ReadAsync(ct)) result.Add(JsonSerializer.SerializeToNode(AccountSql.Row(reader, json))!.AsObject());
        return result;
    }

    // Identify.ts:704 / Presence.ts:299: only connected sessions (status not offline, last_seen
    // fresh within PRESENCE_STALE_AFTER_MS) are listed, and the identifying connection's auth
    // session id is reported as its gateway session id.
    internal async Task<object[]> Sessions(string? device = null, string? gateway = null)
    {
        var rows = await Rows("""
            SELECT session_id,status,activities,JSON_VALUE(client_info,'$.platform') client,JSON_VALUE(client_info,'$.os') os,
                TRY_CONVERT(int,JSON_VALUE(client_info,'$.version')) version,
                CONVERT(bit,CASE WHEN last_seen>DATEADD(minute,-5,SYSUTCDATETIME()) THEN 1 ELSE 0 END) active
            FROM dbo.sessions WHERE user_id=@u AND is_admin_session=0
              AND status<>N'offline' AND last_seen>DATEADD(second,-90,SYSUTCDATETIME())
            ORDER BY created_at,session_id
            """, ["activities"], ("u", User));
        return rows.Select(row => {
            bool hidden = row["status_settings"]?.ToString() is "offline" or "invisible";
            object? session = device != null && row["session_id"]?.ToString() == device ? gateway : (object?)row["session_id"];
            return (object)new { session_id = session, status = row["status_settings"], active = row["active"],
                client_info = new { client = row["client"]?.ToString() ?? "", os = row["os"]?.ToString() ?? "", version = row["version"]?.GetValue<int>() ?? 0 },
                activities = hidden ? new JsonArray() : row["activities"], hidden_activities = hidden ? row["activities"] : new JsonArray() };
        }).ToArray();
    }

    // Identify.ts:803,868: active join requests for the user, shaped like GuildJoinRequest.toJSON("self").
    private async Task<object[]> JoinRequests()
    {
        var rows = await Rows("""
            SELECT id,guild_id,user_id,application_status,form_responses,created_at,actioned_at,last_seen,rejection_reason,interview_channel_id
            FROM dbo.join_requests
            WHERE user_id=@u AND (application_status IN ('STARTED','SUBMITTED','REJECTED') OR (application_status='APPROVED' AND last_seen IS NULL))
            ORDER BY created_at DESC
            """, ["form_responses"], ("u", User));
        const long snowflakeEpoch = 1420070400000L;
        return rows.Select(row => {
            // The wire actioned_at is a snowflake derived from the timestamp, not the stored value.
            // Rows() serialises the UTC DateTimeOffset to a JSON string, so parse it back.
            DateTimeOffset? actionedAt = row["actioned_at"] is { } stamp &&
                DateTimeOffset.TryParse(stamp.ToString(), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;
            string? actioned = actionedAt is DateTimeOffset at
                ? ((at.ToUnixTimeMilliseconds() - snowflakeEpoch) << 22).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
            return (object)new {
                id = row["id"], join_request_id = row["id"], created_at = row["created_at"], application_status = row["application_status"],
                guild_id = row["guild_id"], user_id = row["user_id"], last_seen = row["last_seen"], rejection_reason = row["rejection_reason"],
                interview_channel_id = row["interview_channel_id"], actioned_at = actioned, form_responses = row["form_responses"]
            };
        }).ToArray();
    }

    internal sealed record Snapshot(object Ready, object Supplemental, List<object> BotGuilds, object[] Sessions);

    internal async Task<Snapshot> Ready(bool clientStateV2, string url, string? gatewaySession = null, long intents = -1)
    {
        var rawUser = await AccountEndpoints.GatewayUser(db, User, true, tx, ct);
        // libdiscord's user reader is field-ordered; emit the struct order and keep server-only
        // columns (premium_usage_flags, pride_badges, ...) at the tail where unknown keys are skipped.
        var user = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in OrderedUser(JsonSerializer.SerializeToNode(rawUser))) user[key] = value;
        var settings = (Dictionary<string, object?>)(rawUser["settings"] ?? new Dictionary<string, object?>());
        string countryCode = CountryCode(settings.TryGetValue("locale", out var localeValue) ? localeValue : null);
        settings = NestedSettings(settings);
        settings = new Dictionary<string, object?> { ["phoenix_client"] = true };
        user["settings"] = settings;
        user["grants"] = new[] { "phoenix" };
        user["flags"] = 2147483647; user["public_flags"] = 2147483647;
        // Identify.ts:790-820 account-derived READY fields, read through the account module without
        // editing its handlers (GatewayAccountAccess.cs).
        var accountPreferences = await AccountEndpoints.GatewayAccountPreferences(db: db, tx: tx, id: User, ct: ct);
        // Identify.ts:799-802,843-845: the private-channel settings entry is appended when the
        // user has stored any (users.private_channel_settings, User.ts:301-302).
        var privateRows = await Rows("SELECT private_channel_settings FROM dbo.users WHERE id=@u", ["private_channel_settings"], ("u", User));
        var privateNode = privateRows.Count > 0 ? privateRows[0]["private_channel_settings"] : null;
        var privateChannelSettings = privateNode is not null && privateNode.GetValueKind() == JsonValueKind.Object ? privateNode.AsObject() : null;
        List<EfAccountReads.ReadyConnectedAccount> connectedAccounts;
        await using (var ef = EfGatewayReads.Bound(db, tx))
            connectedAccounts = await EfAccountReads.ConnectedAccountsForReady(ef, User, ct);
        var authenticatorTypes = await AccountEndpoints.GatewayAuthenticatorTypes(db: db, tx: tx, id: User, ct: ct);
        bool requireVerification = await AccountEndpoints.GatewayRequireVerification(db, http.RequestServices.GetRequiredService<IConfiguration>(), ct);
        bool personalization = accountPreferences.TryGetValue("consents", out var consents) && consents.ValueKind == JsonValueKind.Object &&
            consents.TryGetProperty("personalization", out var granted) && granted.ValueKind == JsonValueKind.True;
        long notificationFlags = accountPreferences.TryGetValue("notification_flags", out var flagValue) && flagValue.ValueKind == JsonValueKind.Number
            ? flagValue.GetInt64() : 0;
        var clock = http.RequestServices.GetRequiredService<TimeProvider>();
        var connected = connectedAccounts.Select(account => {
            var row = new Dictionary<string, object?> {
                ["id"] = AccountSql.Id(account.Id), ["user_id"] = AccountSql.Id(User), ["type"] = account.Type, ["name"] = account.Name,
                ["verified"] = account.Verified, ["visibility"] = account.Visibility,
                ["integrations"] = JsonSerializer.Deserialize<JsonElement>(account.Integrations),
                ["metadata_"] = account.Metadata is string metadata ? JsonSerializer.Deserialize<JsonElement>(metadata) : null
            };
            // ConnectedAccountDTO(account, true): the owner's token, only while it is unexpired.
            if (UserConnectionEndpoints.AccessTokenOf(account.TokenData, clock) is { } accessToken) row["access_token"] = accessToken;
            return (object)row;
        }).ToArray();
        var joinRequests = await JoinRequests();
        var relatedUsers = new Dictionary<string, JsonNode?>();
        // The relationship and peer rows embed a FOR JSON public-user document, which stays raw.
        var relationships = await Rows($"""
            SELECT r.to_id id,r.type,r.nickname,r.user_ignored,r.note,COALESCE(r.stranger_request,CAST(0 AS bit)) stranger_request,COALESCE(r.is_spam_request,CAST(0 AS bit)) is_spam_request,r.since,{PublicUser} [user]
            FROM dbo.relationships r JOIN dbo.users u ON u.id=r.to_id WHERE r.from_id=@u ORDER BY r.id
            """, ["user"], ("u", User));
        foreach (var relationship in relationships) { relationship["user"] = OrderedUser(relationship["user"]); relatedUsers[relationship["id"]!.ToString()] = relationship["user"]; }

        List<JsonObject> privateChannels;
        await using (var ef = EfGatewayReads.Bound(db, tx))
            privateChannels = await EfGatewayReads.PrivateChannels(ef, ct, User);
        // Peer rows embed the FOR JSON public-user document, which stays raw.
        var recipients = (await Rows($"""
            SELECT p.channel_id,{PublicUser} [user] FROM dbo.recipients p JOIN dbo.users u ON u.id=p.user_id
            JOIN dbo.recipients mine ON mine.channel_id=p.channel_id AND mine.user_id=@u AND mine.closed=0
            WHERE p.user_id<>@u ORDER BY p.id
            """, ["user"], ("u", User))).ToLookup(r => r["channel_id"]!.ToString());
        foreach (var dm in privateChannels)
        {
            var users = recipients[dm["id"]!.ToString()].Select(r => OrderedUser(r["user"])).ToList();
            if (users.Count == 0 && dm["type"]!.GetValue<int>() == 1)
                users.Add(OrderedUser(JsonSerializer.SerializeToNode(await AccountEndpoints.GatewayUser(db, User, false, tx, ct))));
            dm["recipients"] = new JsonArray(users.ToArray());
            dm["is_spam"] = false;
            foreach (var peer in users) relatedUsers[peer["id"]!.ToString()] = peer;
        }

        List<JsonObject> readStates;
        await using (var ef = EfGatewayReads.Bound(db, tx))
            readStates = await EfGatewayReads.ReadStates(ef, ct, User);
        // Plain two-column/single-table probe: safe EF twin (dbo.read_states has no entity and stays raw).
        var memberships = await EfGatewayReads.Memberships(EfGatewayReads.Context(http), ct, User);
        var guildSettings = new List<object>();
        var guilds = new List<object>();
        var mergedMembers = new List<object>();
        var supplementalMergedMembers = new List<object>();
        var mergedPresenceGuilds = new List<object>();
        var supplementalGuilds = new List<object>();
        var botGuilds = new List<object>();
        bool bot = rawUser["bot"] is true;
        var request = new GuildRequest(http, store, User, http.RequestServices.GetRequiredService<SpacebarSnowflake>());
        // getGuildExperiments grants, loaded once. An empty config still yields the five defaults.
        var guildGrants = await AdminUsersAndConfig.GuildExperimentGrants(db, tx, ct);
        foreach (var membership in memberships)
        {
            string id = membership["guild_id"]!.ToString();
            long gid = long.Parse(id, System.Globalization.CultureInfo.InvariantCulture);
            var guild = await GuildEndpoints.GatewayGuild(request, gid);
            var channels = await GuildEndpoints.GatewayChannels(request, gid);
            var visible = channels.Select(c => c.Id()).ToHashSet();
            var voices = (await EfGatewayReads.VoiceStates(EfGatewayReads.Context(http), ct, gid))
                .Where(v => visible.Contains(long.Parse(v["channel_id"]!.ToString(), System.Globalization.CultureInfo.InvariantCulture))).ToArray();
            var self = (await SelfMember(gid)).Member;
            // Identify.ts:560-580 merged_members entries carry the member, its role ids (the
            // @everyone role is already excluded by the member query), the public user and the
            // guild id; `settings` is explicitly undefined in the reference.
            self["guild"] = new System.Text.Json.Nodes.JsonObject { ["id"] = id };
            self.Remove("settings");
            mergedMembers.Add(new[] { self });
            // Identify.ts: merged_member users also ride READY.users; the client invariant requires
            // every member user (including self) to resolve there.
            if (self["user"] is JsonNode selfUser) { self["user"] = OrderedUser(selfUser); relatedUsers[self["id"]!.ToString()] = self["user"]; }
            // Member.ts userGuildSettingsEntry: only members whose stored settings have a version
            // are listed, merged over DefaultUserGuildSettings, with the guild's default message
            // level filling in "3" (all messages) and channel_overrides as a list.
            var preferences = membership["settings"]?.DeepClone().AsObject() ?? new JsonObject();
            int storedVersion = preferences["version"] is JsonValue versionValue && versionValue.TryGetValue<int>(out var version) ? version : 0;
            if (storedVersion > 0)
            {
                var entry = new JsonObject {
                    ["channel_overrides"] = null, ["message_notifications"] = 3, ["flags"] = 0, ["hide_muted_channels"] = false,
                    ["mobile_push"] = true, ["mute_config"] = null, ["mute_scheduled_events"] = false, ["muted"] = false,
                    ["notify_highlights"] = 0, ["suppress_everyone"] = false, ["suppress_roles"] = false, ["version"] = 453
                };
                foreach (var (key, value) in preferences) entry[key] = value?.DeepClone();
                entry["guild_id"] = id;
                if (entry["message_notifications"] is JsonValue level && level.TryGetValue<int>(out int messages) && messages == 3)
                    entry["message_notifications"] = guild["default_message_notifications"] is { } defaultLevel
                        ? JsonSerializer.SerializeToNode(defaultLevel) : JsonValue.Create(1);
                var overrides = new JsonArray();
                if (entry["channel_overrides"] is JsonObject channelOverrides)
                    foreach (var item in channelOverrides)
                        if (item.Value?.DeepClone() is JsonObject value) { value["channel_id"] = item.Key; overrides.Add(value); }
                entry["channel_overrides"] = overrides;
                guildSettings.Add(entry);
            }

            // Identify.ts:843-845 appends the private-channel entry after the per-guild entries.
            if (privateChannelSettings != null) guildSettings.Add(GatewayGuildSettings.Entry(privateChannelSettings, null));

            // Identify.ts guild loop: experiments are attached before the client-state-v2 property copy,
            // so both the flat guild and properties carry them. A guild with nothing assigned omits the key.
            if (AdminUsersAndConfig.GuildExperiments(guildGrants, gid) is { } guildExperiments)
            {
                guild["experiments"] = guildExperiments;
            }
            var properties = new GuildRow();
            foreach (var (key,value) in guild) if (key is not ("roles" or "emojis" or "stickers")) properties[key] = value;
            if (guild["emojis"] is List<GuildRow> emojis)
            foreach (var emoji in emojis) if (emoji["roles"] is string roleIds) emoji["roles"] = JsonSerializer.Deserialize<string[]>(roleIds);
            var rooms = channels.Where(c => c.Int("type") is not (10 or 11 or 12)).ToArray();
            var threads = channels.Where(c => c.Int("type") is 10 or 11 or 12 && c.TryGetValue("thread_metadata", out var meta) && meta is JsonElement element && element.TryGetProperty("archived", out var a) && a.ValueKind == JsonValueKind.False).ToArray();
            int channelLimit = 999;
            try { channelLimit = int.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "channel-limit.txt")).Trim(), System.Globalization.CultureInfo.InvariantCulture); } catch { }
            var channelSkip = new HashSet<string>(StringComparer.Ordinal);
            try { foreach (var key in File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "channel-skip.txt")).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) channelSkip.Add(key); } catch { }
            Dictionary<string, JsonElement> channelExtra = new();
            try { channelExtra = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "channel-extra.json"))) ?? channelExtra; } catch { }
            guild["channels"] = rooms.Select(room => { var cut = new GuildRow(); foreach (var (key, value) in room.Take(channelLimit)) if (!channelSkip.Contains(key)) cut[key] = value; foreach (var (key, value) in channelExtra) cut[key] = value; return cut; }).ToArray(); guild["threads"] = threads; guild["voice_states"] = voices;
            // Identify.ts:437,600: guild presences are omitted for the prioritized payload and for
            // bots without the presences intent (bots are filtered again in the dispatch path).
            // Identify.ts:379: a bot only loads guild sessions/presences when it has the
            // GUILD_PRESENCES intent; a user always does.
            var guildPresences = bot && intents >= 0 && (intents & GatewayIntents.GuildPresences) == 0
                ? new List<JsonObject>() : await GuildPresences(gid);
            guild["presences"] = guildPresences;
            mergedPresenceGuilds.Add(guildPresences.Select(item => {
                var entry = item.DeepClone().AsObject();
                entry["user_id"] = entry["user"]?["id"]?.DeepClone();
                entry.Remove("user");
                return (object)entry;
            }).ToArray());
            if (!bot)
            {
                // Identify.ts:1036 supplemental merged members are the same online members,
                // projected as public member fields plus user_id (the user relation is separate).
                var presenceIds = guildPresences.Select(item =>
                    long.Parse(item["user"]!["id"]!.ToString(), System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                List<MemberInfo> listed = presenceIds.Length == 0 ? new() : await Members(gid, presenceIds, null, 0, presenceIds.Length);
                supplementalMergedMembers.Add(listed.Select(member => {
                    var entry = member.Member;
                    if (entry["user"] is JsonNode memberUser) { entry["user"] = OrderedUser(memberUser); relatedUsers[memberUser["id"]!.ToString()] = entry["user"]; }
                    entry["user_id"] = entry["id"]?.DeepClone();
                    entry.Remove("user");
                    return (object)entry;
                }).ToArray());
            }
            else supplementalMergedMembers.Add(Empty);
            var allowed = new[] { "id", "name", "icon", "owner_id", "features", "experiments", "channels", "stickers", "emojis", "roles", "presences", "joined_at", "member_count", "large", "voice_states", "unavailable" };
            var ordered = new GuildRow();
            foreach (var key in allowed) if (guild.TryGetValue(key, out var allowedValue)) ordered[key] = allowedValue;
            guild = ordered;
            foreach (var key in new[] { "afk_channel_id", "system_channel_id", "widget_channel_id", "safety_alerts_channel_id", "rules_channel_id", "public_updates_channel_id", "application_id" }) if (!guild.TryGetValue(key, out var idValue) || idValue is null) guild[key] = "0";
            guild["guild_scheduled_events"] = Empty;
            guild["vanity_url_code"] = guild.ContainsKey("vanity_url_code") ? guild["vanity_url_code"] : null;
            guild["application_id"] = null;
            if (long.TryParse(guild["owner_id"]?.ToString(), out long ownerNumeric)) guild["owner_id"] = ownerNumeric;
            guild["stage_instances"] = Empty;
            guild["soundboard_sounds"] = Empty;
            if (bot)
            {
                guild["members"] = new[] { self };
                guilds.Add(new { id, unavailable = true });
                botGuilds.Add(guild);
                supplementalGuilds.Add(new { id });
            }
            else
            {
                guilds.Add(clientStateV2 ? new { id, properties, channels = rooms, threads, roles = guild["roles"], emojis = guild["emojis"], stickers = guild["stickers"],
                    lazy = true, data_mode = "full", version = "1", member_count = guild["member_count"], large = guild["large"], joined_at = guild["joined_at"],
                    guild_scheduled_events = Empty, stage_instances = Empty, guild_hashes = new { } } : guild);
                supplementalGuilds.Add(new { id, voice_states = voices, presences = guildPresences, members = Empty,
                    embedded_activities = Empty, activity_instances = Empty });
            }
        }

        var sessions = await Sessions(identity.DeviceId, gatewaySession);
        // READY presences are the friend presences unless the client asked for the prioritized
        // payload (capability bit 10), where they move to READY_SUPPLEMENTAL (Identify.ts:709,867).
        var friends = await FriendPresences();
        var friendEntries = friends.Select(friend => {
            var entry = friend.DeepClone().AsObject();
            entry["user_id"] = entry["user"]?["id"]?.DeepClone();
            entry.Remove("user");
            return (object)entry;
        }).ToArray();
        // The native client decodes READY with a field-ordered reader: keys must appear in the same
        // order as libdiscord's Ready struct (users before guilds, presences after consents, ...).
        var ready = new Dictionary<string, object?> {
            ["v"] = 9, ["user"] = user, ["user_settings"] = settings, ["users"] = relatedUsers.Values,
            ["guilds"] = guilds, ["merged_members"] = mergedMembers, ["private_channels"] = privateChannels,
            ["relationships"] = relationships, ["game_relationships"] = Empty,
            ["read_state"] = new { entries = readStates, partial = false, version = 0 },
            ["user_guild_settings"] = new { entries = guildSettings, partial = false, version = 0 },
            ["resume_gateway_url"] = url, ["qos_token"] = "", ["auth_session_id_hash"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity.DeviceId))),
            ["static_client_session_id"] = identity.DeviceId, ["auth"] = new { authenticator_types = authenticatorTypes, grants = new[] { "phoenix" } }, ["analytics_token"] = "",
            ["country_code"] = countryCode, ["regional_feature_config"] = Empty, ["explicit_content_scan_version"] = 0,
            ["ad_personalization_toggles_disabled"] = false, ["swp_message_promotion_locked"] = false, ["swp_message_promotion_default_opted_out"] = false,
            ["pending_payments"] = Empty, ["consents"] = new { personalization = new { consented = personalization } }, ["tutorial"] = null,
            ["presences"] = clientStateV2 ? (object)Empty : friends, ["api_code_version"] = 1,
            // Identify.ts: experiments is getUserExperiments, apex_experiments is getApexExperiments.
            // Top-level guild_experiments stays empty on both sides; per-guild experiments ride the guild.
            ["experiments"] = AdminUsersAndConfig.UserExperiments(User),
            ["guild_experiments"] = Empty,
            ["apex_experiments"] = await AdminUsersAndConfig.ApexExperiments(db, tx, User, ct),
            ["friend_suggestion_count"] = 0, ["guild_join_requests"] = joinRequests,
            ["notification_settings"] = new { flags = notificationFlags }, ["linked_users"] = Empty, ["connected_accounts"] = connected,
            ["sessions"] = sessions, ["authenticator_types"] = authenticatorTypes, ["voice_states"] = Empty, ["activity_instances"] = Empty,
            ["friends"] = friends, ["merged_presences"] = new { friends = friendEntries, guilds = mergedPresenceGuilds },
            ["lazy_private_channels"] = Empty, ["indicators_suppressed"] = Empty, ["indicators_confirmed"] = Empty, ["grants"] = new[] { "phoenix" }, ["account_grants"] = new[] { "phoenix" }
        };
        // Client access gate experiments (ops-surfaces/client_access.rs) are looked up by name in
        // the apex assignment map, so grant them to every local account.
        if (ready["apex_experiments"] is { } apexValue)
        {
            var apexNode = JsonSerializer.SerializeToNode(apexValue)!.AsObject();
            var apexAssignments = apexNode["assignments"] as JsonObject ?? new JsonObject();
            foreach (var name in new[] { "2026-11-phoenix-app-access", "2026-12-phoenix-app-access-desktop", "2026-11-phoenix-switch-entrypoint" })
                apexAssignments[name] = 1;
            foreach (var name in new[] { "2026-11-phoenix-rollout", "2026-12-phoenix-rollout-desktop" })
                apexAssignments[name] = 0;
            apexNode["assignments"] = apexAssignments;
            ready["apex_experiments"] = apexNode;
        }
        // RequiredAction.ts: only an unverified human gets the key; the reference omits it otherwise.
        if (requireVerification && !bot && rawUser["verified"] is not true) ready["required_action"] = "REQUIRE_VERIFIED_EMAIL";
        var app = await EfGatewayReads.Application(EfGatewayReads.Context(http), ct, User);
        if (app != null) ready["application"] = app;
        string? stored;
        await using (var ef = EfGatewayReads.Bound(db, tx))
            stored = await EfGatewayReads.UserSettingsProto(ef, ct, User);
        if (stored is not null)
        {
            var preloaded = SettingsProtoEndpoints.PreloadedFromStorage(stored);
            ready["user_settings_proto"] = preloaded.Base64;
            ready["user_settings_proto_json"] = preloaded.Json;
        }
        return new(ready, new { guilds = supplementalGuilds, presences = friends, merged_members = supplementalMergedMembers, merged_presences = new { friends = friendEntries, guilds = mergedPresenceGuilds },
            lazy_private_channels = Empty, disclose = Empty, game_invites = Empty }, botGuilds, sessions);
    }
}
