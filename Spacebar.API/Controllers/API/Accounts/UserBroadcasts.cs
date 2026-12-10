// SPDX-License-Identifier: AGPL-3.0-or-later
// Ports of discord-oss e9d908f3 src/util/util/Presence.ts broadcastUserUpdate and
// src/api/util/utility/automod.ts checkProfileAcrossGuilds (the USER_PROFILE member event).
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private const long QuarantinedNameFlag = 128;

    /// <summary>Presence.ts broadcastUserUpdate: one GUILD_MEMBER_UPDATE per guild the user is in,
    /// then the public presence fan-out.</summary>
    private static async Task BroadcastUserUpdate(SqlConnection db, SqlTransaction? tx, HttpContext http, long userId, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        var request = new GuildRequest(http, new GuildStore(db, tx, ct), userId, snowflakes);
        // Presence.ts uses User.getPublicUser(); GuildEndpoints' member projection omits
        // global_name, so the account's own public row is the user object.
        var publicUser = await ReadUser(db, userId, false, tx, ct);
        var guilds = new List<long>();
        await using (var cmd = AccountSql.Command(db, "SELECT guild_id FROM dbo.members WHERE id=@id;", tx, ("id", userId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) guilds.Add(reader.GetInt64(0));
        foreach (var guild in guilds)
        {
            GuildRow member;
            try { member = await GuildEndpoints.MemberRow(request, guild, userId); }
            catch (GuildError) { continue; }
            // Member.toPublicMember's roles exclude the implicit @everyone role (the guild id).
            if (member.GetValueOrDefault("roles") is JsonElement rolesElement && rolesElement.ValueKind == JsonValueKind.Array)
                member["roles"] = rolesElement.EnumerateArray().Select(x => x.GetString()).Where(x => x is not null && x != AccountSql.Id(guild)).ToArray();
            member["guild_id"] = AccountSql.Id(guild);
            member["user"] = publicUser;
            events.PublishToGuild(guild, "GUILD_MEMBER_UPDATE", member);
        }
        await BroadcastPresence(db, events, userId, ct);
    }

    /// <summary>automod.ts checkProfileAcrossGuilds: re-run the USER_PROFILE rules for every guild
    /// the member is in, and for guilds where the member is already quarantined by name.</summary>
    private static async Task CheckProfileAcrossGuilds(SqlConnection db, SqlTransaction? tx, HttpContext http, long userId, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        string username; string? globalName;
        await using (var cmd = AccountSql.Command(db, "SELECT username,JSON_VALUE(data,'$.global_name') FROM dbo.users WHERE id=@id;", tx, ("id", userId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return;
            username = reader.GetString(0); globalName = reader.IsDBNull(1) ? null : reader.GetString(1);
        }
        var members = new List<(long Guild, string? Nick, long Flags)>();
        await using (var cmd = AccountSql.Command(db, "SELECT guild_id,nick,flags FROM dbo.members WHERE id=@id;", tx, ("id", userId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                members.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? 0 : Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture)));

        foreach (var member in members)
        {
            var rules = new List<(long Id, string Name, string? Metadata, string Actions)>();
            await using (var cmd = AccountSql.Command(db, """
                SELECT id,name,trigger_metadata,actions FROM dbo.automod_rules
                WHERE guild_id=@g AND enabled=1 AND trigger_type=6 AND event_type=2 ORDER BY position,id;
                """, tx, ("g", member.Guild)))
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                    rules.Add((reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3)));

            bool flagged = (member.Flags & QuarantinedNameFlag) != 0;
            if (rules.Count == 0 && !flagged) continue;

            // automod.ts:392-394: the guild owner and members with ADMINISTRATOR or MANAGE_GUILD
            // are not judged (their rule list is emptied, which also clears an old quarantine).
            var authority = await ChannelAccess.GuildAsync(new GuildStore(db, tx, ct), userId, member.Guild);
            if (authority is null) continue;
            long owner;
            await using (var ownerCmd = AccountSql.Command(db, "SELECT owner_id FROM dbo.guilds WHERE id=@g;", tx, ("g", member.Guild)))
                owner = Convert.ToInt64(await ownerCmd.ExecuteScalarAsync(ct) ?? 0L, CultureInfo.InvariantCulture);
            bool elevated = owner == userId || (authority.Bits & (GuildPerm.Admin | GuildPerm.Guild)) != 0;
            if (elevated) rules.Clear();

            var roles = new HashSet<long>();
            await using (var roleCmd = AccountSql.Command(db, """
                SELECT mr.role_id FROM dbo.member_roles mr JOIN dbo.members m ON m.[index]=mr.[index]
                WHERE m.guild_id=@g AND m.id=@u;
                """, tx, ("g", member.Guild), ("u", userId)))
            await using (var reader = await roleCmd.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) roles.Add(reader.GetInt64(0));

            var names = new List<(string Field, string Value)>();
            if (!string.IsNullOrEmpty(member.Nick)) names.Add(("nickname", member.Nick!));
            if (!string.IsNullOrEmpty(globalName)) names.Add(("display_name", globalName!));
            if (!string.IsNullOrEmpty(username)) names.Add(("username", username));

            (long Rule, string Field, string Keyword, string Content)? match = null;
            foreach (var rule in rules)
            {
                if (rule.Metadata is null) continue;
                using var metadata = JsonDocument.Parse(rule.Metadata);
                var root = metadata.RootElement;
                foreach (var (field, value) in names)
                {
                    if (MatchProfileKeywords(value, root) is not { } found) continue;
                    match = (rule.Id, field, found.Keyword, found.Content);
                    break;
                }
                if (match != null) break;
            }
            bool quarantine = match is { } hit && ActionsContain(hit.Rule, rules, 4);
            if (quarantine != flagged)
            {
                long next = quarantine ? member.Flags | QuarantinedNameFlag : member.Flags & ~QuarantinedNameFlag;
                await using (var update = AccountSql.Command(db, "UPDATE dbo.members SET flags=@flags WHERE guild_id=@g AND id=@u;", tx, ("flags", next), ("g", member.Guild), ("u", userId)))
                    await update.ExecuteNonQueryAsync(ct);
                GuildRow row;
                try { row = await GuildEndpoints.MemberRow(new GuildRequest(http, new GuildStore(db, tx, ct), userId, snowflakes), member.Guild, userId); }
                catch (GuildError) { row = new GuildRow(); }
                row["guild_id"] = AccountSql.Id(member.Guild);
                events.PublishToGuild(member.Guild, "GUILD_MEMBER_UPDATE", row);
            }
            if (match is not { } foundMatch) continue;
            var actionJson = rules.First(x => x.Id == foundMatch.Rule).Actions;
            foreach (var action in ParseActionTypes(actionJson))
                events.PublishToGuild(member.Guild, "AUTO_MODERATION_ACTION_EXECUTION", new
                {
                    guild_id = AccountSql.Id(member.Guild),
                    action = new { type = action },
                    rule_id = AccountSql.Id(foundMatch.Rule),
                    rule_trigger_type = 6,
                    user_id = AccountSql.Id(userId),
                    content = "",
                    matched_keyword = foundMatch.Keyword,
                    matched_content = foundMatch.Content
                });
        }
    }

    private static bool ActionsContain(long ruleId, List<(long Id, string Name, string? Metadata, string Actions)> rules, int type)
    {
        var rule = rules.FirstOrDefault(x => x.Id == ruleId);
        return rule.Actions is not null && ParseActionTypes(rule.Actions).Contains(type);
    }

    private static List<int> ParseActionTypes(string json)
    {
        var types = new List<int>();
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return types;
            foreach (var action in document.RootElement.EnumerateArray())
                if (action.ValueKind == JsonValueKind.Object && action.TryGetProperty("type", out var type) && type.TryGetInt32(out var value))
                    types.Add(value);
        }
        catch (JsonException) { }
        return types;
    }

    // matchKeywords for one name: keyword_filter with upstream's * wildcards, then regex_patterns,
    // both subtracted by allow_list.
    private static (string Keyword, string Content)? MatchProfileKeywords(string content, JsonElement metadata)
    {
        var keywords = JsonStrings(metadata, "keyword_filter");
        var patterns = JsonStrings(metadata, "regex_patterns");
        var allow = JsonStrings(metadata, "allow_list").Select(x => x.ToLowerInvariant()).ToArray();
        bool Allowed(string found) => allow.Any(entry =>
        {
            var regex = KeywordRegex(entry);
            return (regex is not null && regex.IsMatch(found)) || entry == found.ToLowerInvariant();
        });
        foreach (var keyword in keywords)
        {
            var regex = KeywordRegex(keyword);
            if (regex is null) continue;
            var found = regex.Match(content);
            if (found.Success && !Allowed(found.Value)) return (keyword, found.Value);
        }
        foreach (var pattern in patterns)
        {
            try
            {
                var found = Regex.Match(content, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
                if (found.Success && !Allowed(found.Value)) return (pattern, found.Value);
            }
            catch (ArgumentException) { }
            catch (RegexMatchTimeoutException) { }
        }
        return null;
    }

    private static string[] JsonStrings(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
            : [];

    /// <summary>RequiredAction.ts:11 emitRequiredAction - the user-addressed required-action
    /// notice, with a null action when none applies (the reference always emits it).</summary>
    private static async Task EmitRequiredAction(SqlConnection db, SqlTransaction? tx, HttpContext http, IConfiguration config, long userId, CancellationToken ct)
    {
        bool bot, verified;
        await using (var cmd = AccountSql.Command(db, "SELECT bot,verified FROM dbo.users WHERE id=@id;", tx, ("id", userId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return;
            bot = reader.GetBoolean(0); verified = reader.GetBoolean(1);
        }
        var policy = await Policy.Read(db, config, ct);
        string? action = policy.Get("login_requireVerification", false) && !bot && !verified ? "REQUIRE_VERIFIED_EMAIL" : null;
        GatewayEventProducers.UserRequiredActionUpdate(http.RequestServices.GetRequiredService<SpacebarEvents>(), userId, action!);
    }

    private static Regex? KeywordRegex(string keyword)
    {
        bool prefix = keyword.StartsWith('*');
        bool suffix = keyword.EndsWith('*') && keyword.Length > 1;
        var core = Regex.Escape(keyword.TrimStart('*').TrimEnd('*').Trim());
        if (core.Length == 0) return null;
        var pattern = (prefix ? @"[\p{L}\p{N}_]*" : @"(?<![\p{L}\p{N}_])") + core + (suffix ? @"[\p{L}\p{N}_]*" : @"(?![\p{L}\p{N}_])");
        return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    }
}
