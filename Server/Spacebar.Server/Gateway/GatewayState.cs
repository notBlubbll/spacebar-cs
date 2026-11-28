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

    internal async Task<object[]> Sessions()
    {
        var rows = await Rows("""
            SELECT session_id,status,activities,JSON_VALUE(client_info,'$.platform') client,JSON_VALUE(client_info,'$.os') os,
                TRY_CONVERT(int,JSON_VALUE(client_info,'$.version')) version,
                CONVERT(bit,CASE WHEN last_seen>DATEADD(minute,-5,SYSUTCDATETIME()) THEN 1 ELSE 0 END) active
            FROM dbo.sessions WHERE user_id=@u AND is_admin_session=0 ORDER BY created_at,session_id
            """, ["activities"], ("u", User));
        return rows.Select(row => {
            bool hidden = row["status"]?.ToString() is "offline" or "invisible";
            return (object)new { session_id = row["session_id"], status = row["status"], active = row["active"],
                client_info = new { client = row["client"]?.ToString() ?? "", os = row["os"]?.ToString() ?? "", version = row["version"]?.GetValue<int>() ?? 0 },
                activities = hidden ? new JsonArray() : row["activities"], hidden_activities = hidden ? row["activities"] : new JsonArray() };
        }).ToArray();
    }

    internal sealed record Snapshot(object Ready, object Supplemental, List<object> BotGuilds, object[] Sessions);

    internal async Task<Snapshot> Ready(bool clientStateV2, string url)
    {
        var user = await AccountEndpoints.GatewayUser(db, User, true, tx, ct);
        user["rights"] = identity.Rights.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var settings = (Dictionary<string, object?>)user["settings"]!;
        var relatedUsers = new Dictionary<string, JsonNode?>();
        var relationships = await Rows($"""
            SELECT r.to_id id,r.type,r.nickname,r.user_ignored,r.note,r.stranger_request,r.is_spam_request,r.since,{PublicUser} [user]
            FROM dbo.relationships r JOIN dbo.users u ON u.id=r.to_id WHERE r.from_id=@u ORDER BY r.id
            """, ["user"], ("u", User));
        foreach (var relationship in relationships) relatedUsers[relationship["id"]!.ToString()] = relationship["user"];

        var privateChannels = await Rows("""
            SELECT c.id,c.type,c.flags,c.last_message_id,c.icon,c.name,c.owner_id FROM dbo.channels c
            JOIN dbo.recipients mine ON mine.channel_id=c.id AND mine.user_id=@u AND mine.closed=0
            WHERE c.guild_id IS NULL AND c.type IN (1,3) ORDER BY c.id
            """, [], ("u", User));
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

        var readStates = await Rows("SELECT channel_id id,channel_id,last_message_id,last_pin_timestamp,mention_count FROM dbo.read_states WHERE user_id=@u", [], ("u", User));
        var memberships = await Rows("SELECT guild_id,settings FROM dbo.members WHERE id=@u ORDER BY [index]", ["settings"], ("u", User));
        var guildSettings = new List<object>();
        var guilds = new List<object>();
        var mergedMembers = new List<object>();
        var supplementalGuilds = new List<object>();
        var botGuilds = new List<object>();
        bool bot = user["bot"] is true;
        var request = new GuildRequest(http, store, User, http.RequestServices.GetRequiredService<SpacebarSnowflake>());
        foreach (var membership in memberships)
        {
            string id = membership["guild_id"]!.ToString();
            long gid = long.Parse(id, System.Globalization.CultureInfo.InvariantCulture);
            var guild = await GuildEndpoints.GatewayGuild(request, gid);
            var channels = await GuildEndpoints.GatewayChannels(request, gid);
            var visible = channels.Select(c => c.Id()).ToHashSet();
            var voices = (await Rows("SELECT guild_id,channel_id,user_id,session_id,deaf,mute,self_deaf,self_mute,self_stream,self_video,suppress,request_to_speak_timestamp FROM dbo.voice_states WHERE guild_id=@g AND channel_id IS NOT NULL", [], ("g", gid)))
                .Where(v => visible.Contains(long.Parse(v["channel_id"]!.ToString(), System.Globalization.CultureInfo.InvariantCulture))).ToArray();
            var self = (await SelfMember(gid)).Member;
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

            var properties = new GuildRow();
            foreach (var (key,value) in guild) if (key is not ("roles" or "emojis" or "stickers")) properties[key] = value;
            if (guild["emojis"] is List<GuildRow> emojis)
            foreach (var emoji in emojis) if (emoji["roles"] is string roleIds) emoji["roles"] = JsonSerializer.Deserialize<string[]>(roleIds);
            var rooms = channels.Where(c => c.Int("type") is not (10 or 11 or 12)).ToArray();
            var threads = channels.Where(c => c.Int("type") is 10 or 11 or 12 && c["thread_metadata"] is JsonElement meta && meta.TryGetProperty("archived", out var a) && a.ValueKind == JsonValueKind.False).ToArray();
            guild["channels"] = rooms; guild["threads"] = threads; guild["voice_states"] = voices;
            guild["guild_scheduled_events"] = guild["presences"] = Empty;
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

        var sessions = await Sessions();
        var ready = new Dictionary<string, object?> {
            ["v"] = 9, ["user"] = user, ["user_settings"] = settings, ["guilds"] = guilds, ["relationships"] = relationships,
            ["read_state"] = new { entries = readStates, partial = false, version = 0 },
            ["user_guild_settings"] = new { entries = guildSettings, partial = false, version = 0 },
            ["private_channels"] = privateChannels, ["presences"] = Empty, ["session_id"] = identity.DeviceId,
            ["country_code"] = settings["locale"], ["users"] = relatedUsers.Values, ["merged_members"] = mergedMembers,
            ["sessions"] = sessions, ["resume_gateway_url"] = url, ["consents"] = new { personalization = new { consented = false } },
            ["experiments"] = Empty, ["guild_join_requests"] = Empty, ["connected_accounts"] = Empty, ["guild_experiments"] = Empty,
            ["geo_ordered_rtc_regions"] = Empty, ["api_code_version"] = 1, ["friend_suggestion_count"] = 0, ["analytics_token"] = "",
            ["tutorial"] = null, ["session_type"] = "normal", ["notification_settings"] = new { flags = 0 }, ["game_relationships"] = Empty,
            ["auth_session_id_hash"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity.DeviceId)))
        };
        var app = (await Rows("SELECT id,flags FROM dbo.applications WHERE id=@u", [], ("u", User))).SingleOrDefault();
        if (app != null) ready["application"] = app;
        if (await store.Scalar("SELECT user_settings FROM dbo.user_settings_protos WHERE user_id=@u", ("u", User)) is string stored)
        {
            var preloaded = SettingsProtoEndpoints.PreloadedFromStorage(stored);
            ready["user_settings_proto"] = preloaded.Base64;
            ready["user_settings_proto_json"] = preloaded.Json;
        }
        var friends = await FriendPresences();
        var emptyPerGuild = guilds.Select(_ => Empty).ToArray();
        return new(ready, new { guilds = supplementalGuilds, merged_members = emptyPerGuild, merged_presences = new { friends, guilds = emptyPerGuild },
            lazy_private_channels = Empty, disclose = Empty, game_invites = Empty }, botGuilds, sessions);
    }
}
