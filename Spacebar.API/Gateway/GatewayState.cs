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
            bool hidden = row["status"]?.ToString() is "offline" or "invisible";
            object? session = device != null && row["session_id"]?.ToString() == device ? gateway : (object?)row["session_id"];
            return (object)new { session_id = session, status = row["status"], active = row["active"],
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
        var user = await AccountEndpoints.GatewayUser(db, User, true, tx, ct);
        user["rights"] = identity.Rights.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var settings = (Dictionary<string, object?>)user["settings"]!;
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
        foreach (var relationship in relationships) relatedUsers[relationship["id"]!.ToString()] = relationship["user"];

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
            var users = recipients[dm["id"]!.ToString()].Select(r => r["user"]!.DeepClone()).ToList();
            if (users.Count == 0 && dm["type"]!.GetValue<int>() == 1)
                users.Add(JsonSerializer.SerializeToNode(await AccountEndpoints.GatewayUser(db, User, false, tx, ct))!);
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
        bool bot = user["bot"] is true;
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
            if (self["user"] is JsonNode selfUser) relatedUsers[self["id"]!.ToString()] = selfUser;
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
            var threads = channels.Where(c => c.Int("type") is 10 or 11 or 12 && c["thread_metadata"] is JsonElement meta && meta.TryGetProperty("archived", out var a) && a.ValueKind == JsonValueKind.False).ToArray();
            guild["channels"] = rooms; guild["threads"] = threads; guild["voice_states"] = voices;
            // Identify.ts:437,600: guild presences are omitted for the prioritized payload and for
            // bots without the presences intent (bots are filtered again in the dispatch path).
            // Identify.ts:379: a bot only loads guild sessions/presences when it has the
            // GUILD_PRESENCES intent; a user always does.
            var guildPresences = bot && intents >= 0 && (intents & GatewayIntents.GuildPresences) == 0
                ? new List<JsonObject>() : await GuildPresences(gid);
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
                    if (entry["user"] is JsonNode memberUser) relatedUsers[memberUser["id"]!.ToString()] = memberUser;
                    entry["user_id"] = entry["id"]?.DeepClone();
                    entry.Remove("user");
                    return (object)entry;
                }).ToArray());
            }
            else supplementalMergedMembers.Add(Empty);
            guild["guild_scheduled_events"] = Empty;
            guild["presences"] = clientStateV2 ? Empty : guildPresences;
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
        var ready = new Dictionary<string, object?> {
            ["v"] = 9, ["user"] = user, ["user_settings"] = settings, ["guilds"] = guilds, ["relationships"] = relationships,
            ["read_state"] = new { entries = readStates, partial = false, version = 0 },
            ["user_guild_settings"] = new { entries = guildSettings, partial = false, version = 0 },
            ["private_channels"] = privateChannels, ["presences"] = clientStateV2 ? (object)Empty : friends, ["session_id"] = identity.DeviceId,
            ["country_code"] = CountryCode(settings["locale"]), ["users"] = relatedUsers.Values, ["merged_members"] = mergedMembers,
            ["sessions"] = sessions, ["resume_gateway_url"] = url, ["consents"] = new { personalization = new { consented = personalization } },
            ["auth"] = new { authenticator_types = authenticatorTypes },
            // Identify.ts: experiments is getUserExperiments, apex_experiments is getApexExperiments.
            // Top-level guild_experiments stays empty on both sides; per-guild experiments ride the guild.
            ["experiments"] = AdminUsersAndConfig.UserExperiments(User),
            ["apex_experiments"] = await AdminUsersAndConfig.ApexExperiments(db, tx, User, ct),
            ["guild_join_requests"] = joinRequests, ["connected_accounts"] = connected, ["guild_experiments"] = Empty,
            ["geo_ordered_rtc_regions"] = Empty, ["api_code_version"] = 1, ["friend_suggestion_count"] = 0, ["analytics_token"] = "",
            ["tutorial"] = null, ["session_type"] = "normal", ["notification_settings"] = new { flags = notificationFlags }, ["game_relationships"] = Empty,
            ["auth_session_id_hash"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity.DeviceId)))
        };
        // RequiredAction.ts: only an unverified human gets the key; the reference omits it otherwise.
        if (requireVerification && !bot && user["verified"] is not true) ready["required_action"] = "REQUIRE_VERIFIED_EMAIL";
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
