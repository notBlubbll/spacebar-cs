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

    internal sealed record Snapshot(object Ready, object Supplemental, List<object> BotGuilds, object[] Sessions);

    internal async Task<Snapshot> Ready(bool clientStateV2, string url, string? gatewaySession = null)
    {
        var user = await AccountEndpoints.GatewayUser(db, User, true, tx, ct);
        user["rights"] = identity.Rights.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var settings = (Dictionary<string, object?>)user["settings"]!;
        var relatedUsers = new Dictionary<string, JsonNode?>();
        // The relationship and peer rows embed a FOR JSON public-user document, which stays raw.
        var relationships = await Rows($"""
            SELECT r.to_id id,r.type,r.nickname,r.user_ignored,r.note,r.stranger_request,r.is_spam_request,r.since,{PublicUser} [user]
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
            var preferences = membership["settings"]?.DeepClone().AsObject() ?? new();
            preferences["guild_id"] = id;
            var overrides = new JsonArray();
            if (preferences["channel_overrides"] is JsonObject channelOverrides)
            foreach (var entry in channelOverrides)
            {
                if (entry.Value?.DeepClone() is not JsonObject value) continue;
                value["channel_id"] = entry.Key;
                overrides.Add(value);
            }
            preferences["channel_overrides"] = overrides;
            guildSettings.Add(preferences);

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
            var guildPresences = bot ? new List<JsonObject>() : await GuildPresences(gid);
            mergedPresenceGuilds.Add(guildPresences.Select(item => {
                var entry = item.DeepClone().AsObject();
                entry["user_id"] = entry["user"]?["id"]?.DeepClone();
                entry.Remove("user");
                return (object)entry;
            }).ToArray());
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
                supplementalGuilds.Add(new { id, voice_states = voices, embedded_activities = Empty, activity_instances = Empty });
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
            ["sessions"] = sessions, ["resume_gateway_url"] = url, ["consents"] = new { personalization = new { consented = false } },
            // Identify.ts: experiments is getUserExperiments, apex_experiments is getApexExperiments.
            // Top-level guild_experiments stays empty on both sides; per-guild experiments ride the guild.
            ["experiments"] = AdminUsersAndConfig.UserExperiments(User),
            ["apex_experiments"] = await AdminUsersAndConfig.ApexExperiments(db, tx, User, ct),
            ["guild_join_requests"] = Empty, ["connected_accounts"] = Empty, ["guild_experiments"] = Empty,
            ["geo_ordered_rtc_regions"] = Empty, ["api_code_version"] = 1, ["friend_suggestion_count"] = 0, ["analytics_token"] = "",
            ["tutorial"] = null, ["session_type"] = "normal", ["notification_settings"] = new { flags = 0 }, ["game_relationships"] = Empty,
            ["auth_session_id_hash"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity.DeviceId)))
        };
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
        var emptyPerGuild = guilds.Select(_ => Empty).ToArray();
        return new(ready, new { guilds = supplementalGuilds, merged_members = emptyPerGuild, merged_presences = new { friends = friendEntries, guilds = mergedPresenceGuilds },
            lazy_private_channels = Empty, disclose = Empty, game_invites = Empty }, botGuilds, sessions);
    }
}
