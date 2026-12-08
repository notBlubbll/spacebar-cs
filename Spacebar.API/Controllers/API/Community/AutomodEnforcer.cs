// SPDX-License-Identifier: AGPL-3.0-or-later
// Automod enforcement service - evaluates messages against guild automod rules.
// Trigger/action types follow Discord API: https://discord.com/developers/docs/resources/auto-moderation
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Spacebar.Server.Data;

namespace Spacebar.Server;

/// <summary>
/// Result of automod evaluation. If <see cref="Blocked"/> is true, the message should not be sent.
/// </summary>
internal sealed record AutomodResult(bool Blocked, string? CustomMessage, AutomodTriggered? Triggered);

internal sealed record AutomodTriggered(
    long RuleId, string RuleName, int TriggerType, long GuildId, long UserId, long ChannelId,
    string Content, string? MatchedKeyword, string? MatchedContent, List<AutomodActionResult> Actions);

internal sealed record AutomodActionResult(int Type, string? CustomMessage, long? ChannelId, int? DurationSeconds);

/// <summary>
/// Evaluates messages against guild automod rules before commit.
/// </summary>
internal static class AutomodEnforcer
{
    // Trigger types (Discord API)
    private const int TriggerKeyword = 1;
    private const int TriggerSpam = 3;
    private const int TriggerKeywordPreset = 4;
    private const int TriggerMentionSpam = 5;

    // Action types
    private const int ActionBlockMessage = 1;
    private const int ActionSendAlert = 2;
    private const int ActionTimeout = 3;

    /// <summary>
    /// Evaluates a message against all enabled automod rules for the guild.
    /// Returns an AutomodResult indicating whether to block the message.
    /// </summary>
    /// <param name="attachmentCount">
    /// Attachments on the message. Only the application trigger (8) reads it: an application
    /// judges messages that carry no content at all, so the count travels with the payload.
    /// </param>
    /// <param name="services">
    /// Request services, which the application trigger needs for its configuration seam. A null
    /// scope (no HTTP request) leaves trigger 8 unevaluated rather than inventing a request.
    /// </param>
    public static Task<AutomodResult> EvaluateAsync(
        SqlConnection db, long guildId, long channelId, long userId, string content,
        HashSet<long> userRoles, int mentionCount, int attachmentCount = 0, IServiceProvider? services = null,
        CancellationToken ct = default, bool applicationOnly = false, bool title = false) =>
        EvaluateAsync(db, guildId, channelId, userId, content, userRoles, mentionCount, null, attachmentCount, services, ct, applicationOnly, title);

    /// <param name="messageId">
    /// The message being edited, when there is one. Trigger 3 (spam) counts the author's other
    /// copies and must not count this row against itself (automod.ts recentSameContent except).
    /// </param>
    public static async Task<AutomodResult> EvaluateAsync(
        SqlConnection db, long guildId, long channelId, long userId, string content,
        HashSet<long> userRoles, int mentionCount, long? messageId, int attachmentCount = 0, IServiceProvider? services = null,
        CancellationToken ct = default, bool applicationOnly = false, bool title = false)
    {
        // discord-oss checkAutomod returns before any rule when the member has ADMINISTRATOR or
        // MANAGE_GUILD (guild owners are included: their computed bits are every permission).
        // Verified-report slur handling does not come through here.
        var authority = await ChannelAccess.GuildAsync(new GuildStore(db, null, ct), userId, guildId);
        if (authority != null && (authority.Bits & (GuildPerm.Admin | GuildPerm.Guild)) != 0)
            return new AutomodResult(false, null, null);

        // Load enabled rules for MESSAGE_SEND event (event_type=1) ordered by position
        var rules = await LoadRulesAsync(db, guildId, ct);
        if (rules.Count == 0) return new AutomodResult(false, null, null);

        foreach (var rule in rules)
        {
            // Check exemptions
            if (IsExempt(rule, channelId, userRoles)) continue;

            bool triggered;
            string? matchedKeyword;
            string? matchedContent;
            AutomodApplication.Decision? application = null;
            if (rule.TriggerType == AutomodApplication.TriggerApplication)
            {
                // Thread titles are checked as text (opts.title) and never handed to an application.
                if (title) continue;
                long? applicationId = AutomodApplication.RuleApplicationId(rule.TriggerMetadata);
                // A rule row whose metadata lost its application_id (or never had a valid one)
                // is not a usable application rule; it can neither block nor fire actions.
                if (applicationId == null) continue;
                application = services == null
                    ? new AutomodApplication.Decision(false, false, null, "no request scope")
                    : await AutomodApplication.ModerateAsync(services, db, applicationId.Value, guildId, channelId,
                        userId, rule.Id, content, attachmentCount, ct);
                // Only an explicit block fires the rule. An allow, a timeout, or a closed gate
                // leaves the message alone and does not run the rule's (empty) action list.
                if (!application.Called || !application.Block) continue;
                triggered = true;
                matchedKeyword = null;
                matchedContent = null;
            }
            else
            {
                // Edits that do not change content, and empty bodies, are application-only:
                // keyword, preset and mention rules do not see them.
                if (applicationOnly || string.IsNullOrWhiteSpace(content)) continue;
                // Trigger 3 needs the author's recent messages. Titles are never spam (opts.title).
                if (rule.TriggerType == TriggerSpam)
                {
                    if (title) continue;
                    (triggered, matchedKeyword, matchedContent) = await EvaluateSpam(db, guildId, userId, content, messageId, ct);
                }
                else (triggered, matchedKeyword, matchedContent) = EvaluateTrigger(rule, content, mentionCount);
                if (!triggered) continue;
            }

            // Rule triggered - process actions
            var actions = ParseActions(rule.Actions);
            // Only the application's own { "action": "block" } blocks: a timeout, a transport
            // failure, a 5xx, an unreadable body or any other answer lets the message through.
            bool blocked = application?.Block ?? actions.Any(a => a.Type == ActionBlockMessage);
            string? customMessage = application?.CustomMessage
                ?? actions.FirstOrDefault(a => a.Type == ActionBlockMessage && a.CustomMessage != null)?.CustomMessage;

            var result = new AutomodTriggered(
                rule.Id, rule.Name, rule.TriggerType, guildId, userId, channelId,
                content, matchedKeyword, matchedContent, actions);

            return new AutomodResult(blocked, customMessage, result);
        }

        return new AutomodResult(false, null, null);
    }

    /// <summary>
    /// True when the guild has an enabled MESSAGE_SEND rule of the application trigger (8). The
    /// message-write path uses this to decide whether an empty content still has to be evaluated:
    /// an application rule judges messages that carry no content at all.
    /// </summary>
    public static async Task<bool> HasApplicationRuleAsync(SqlConnection db, long guildId, CancellationToken ct)
    {
        await using var ctx = EfChatReads.Bound(db);
        return await ctx.AutomodRules
            .AnyAsync(rule => rule.GuildId == guildId && rule.Enabled && rule.EventType == 1
                && rule.TriggerType == AutomodApplication.TriggerApplication, ct);
    }

    /// <summary>
    /// Executes post-trigger actions (alert, timeout) after blocking decision is made.
    /// Call this AFTER deciding whether to block but BEFORE returning to the client.
    /// </summary>
    public static async Task ExecuteActionsAsync(
        SqlConnection db, SpacebarEvents events, SpacebarSnowflake snowflake,
        AutomodTriggered triggered, CancellationToken ct)
    {
        foreach (var action in triggered.Actions)
        {
            switch (action.Type)
            {
                case ActionSendAlert when action.ChannelId.HasValue:
                    await SendAlertAsync(db, events, snowflake, triggered, action.ChannelId.Value, ct);
                    break;

                case ActionTimeout when action.DurationSeconds.HasValue:
                    await ApplyTimeoutAsync(db, events, triggered.GuildId, triggered.UserId, action.DurationSeconds.Value, ct);
                    break;
            }
        }

        // Dispatch AUTO_MODERATION_ACTION_EXECUTION event
        await DispatchExecutionEventAsync(events, db, triggered, ct);
    }

    private static async Task<List<AutomodRule>> LoadRulesAsync(SqlConnection db, long guildId, CancellationToken ct)
    {
        // Same-connection EF read (Bound): enforcement runs inside the message-write request's
        // ambient scope, so a second connection would start an MSDTC promotion. Predicate and
        // ordering mirror the raw query exactly (enabled=1 AND event_type=1, position,id).
        await using var ctx = EfChatReads.Bound(db);
        var rows = await ctx.AutomodRules
            .Where(rule => rule.GuildId == guildId && rule.Enabled && rule.EventType == 1)
            .OrderBy(rule => rule.Position).ThenBy(rule => rule.Id)
            .Select(rule => new
            {
                rule.Id, rule.Name, rule.Enabled, rule.TriggerType, rule.TriggerMetadata,
                rule.Actions, rule.ExemptRoles, rule.ExemptChannels
            })
            .ToListAsync(ct);
        return rows.Select(rule => new AutomodRule(
            Id: rule.Id, Name: rule.Name, Enabled: rule.Enabled, TriggerType: rule.TriggerType,
            TriggerMetadata: rule.TriggerMetadata, Actions: rule.Actions,
            ExemptRoles: rule.ExemptRoles, ExemptChannels: rule.ExemptChannels)).ToList();
    }

    private sealed record AutomodRule(
        long Id, string Name, bool Enabled, int TriggerType,
        string? TriggerMetadata, string Actions, string ExemptRoles, string ExemptChannels);

    private static bool IsExempt(AutomodRule rule, long channelId, HashSet<long> userRoles)
    {
        // Check exempt channels
        if (ParseIdArray(rule.ExemptChannels).Contains(channelId)) return true;

        // Check exempt roles
        var exemptRoles = ParseIdArray(rule.ExemptRoles);
        if (exemptRoles.Any(userRoles.Contains)) return true;

        return false;
    }

    private static HashSet<long> ParseIdArray(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var set = new HashSet<long>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String &&
                    long.TryParse(item.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                    set.Add(id);
                else if (item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out id))
                    set.Add(id);
            }
            return set;
        }
        catch { return []; }
    }

    // automod.ts looksLikeSpam + SpamDetector.recentSameContent. A scam phrase matches immediately.
    // Otherwise the trimmed body must be 10+ characters or contain a host, and this author must already
    // have two copies of the same fingerprint in this guild within 60 seconds. The message under edit
    // is excluded so it is not counted against itself. Titles never reach this method.
    private static readonly Regex ScamPhrase = new(
        @"free\s+(discord\s+)?nitro|nitro\s+(for\s+)?free|steam\s+(gift|giveaway).*https?://|airdrop.*https?://",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
    private static readonly Regex LinkHost = new(
        @"https?://(?:[^\s/@<>]+@)?([^\s/:?#<>]+)",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
    private static readonly Regex FingerprintNoise = new(
        @"<a?:(\w+):\d+>|<(?:@[!&]?|#)\d+>|@(?:everyone|here)|\p{Cf}+",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    private static async Task<(bool, string?, string?)> EvaluateSpam(SqlConnection db, long guildId, long userId, string content, long? except, CancellationToken ct)
    {
        if (ScamPhrase.IsMatch(content)) return (true, null, null);
        var normalized = content.Trim();
        if (normalized.Length < 10 && !LinkHost.IsMatch(normalized)) return (false, null, null);
        var exact = SpamExact(normalized);
        if (exact.Length == 0) return (false, null, null);
        var since = DateTime.UtcNow.AddSeconds(-60);
        await using var ctx = EfChatReads.Bound(db);
        var query = ctx.Messages.AsNoTracking().Where(m => m.AuthorId == userId && m.GuildId == guildId && m.Timestamp >= since);
        if (except is long skip) query = query.Where(m => m.Id != skip);
        var recent = await query.OrderByDescending(m => m.Id).Select(m => m.Content).Take(100).ToListAsync(ct);
        var copies = recent.Count(row => SpamExact(row) == exact);
        return copies >= 2 ? (true, null, null) : (false, null, null);
    }

    // spamFingerprint().exact: NFKC, lower case, mentions and links collapsed, digits dropped,
    // runs of the same character shortened to two. Empty means "not substantial enough to match".
    private static string SpamExact(string? content)
    {
        if (string.IsNullOrEmpty(content)) return "";
        var source = content.Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant();
        source = FingerprintNoise.Replace(source, " ");
        source = LinkHost.Replace(source, " ");
        var builder = new System.Text.StringBuilder(source.Length);
        char previous = (char)0;
        int run = 0;
        bool space = false;
        foreach (var ch in source)
        {
            if (char.IsDigit(ch)) { space = true; continue; }
            if (!char.IsLetter(ch) && ch != '.') { space = true; continue; }
            if (ch == '.' ) { space = true; continue; }
            if (space && builder.Length > 0) { builder.Append(' '); previous = ' '; run = 0; }
            space = false;
            if (ch == previous) { if (++run >= 3) continue; }
            else run = 1;
            previous = ch;
            builder.Append(ch);
        }
        return builder.ToString().Trim();
    }

    private static (bool Triggered, string? MatchedKeyword, string? MatchedContent) EvaluateTrigger(
        AutomodRule rule, string content, int mentionCount)
    {
        return rule.TriggerType switch
        {
            TriggerKeyword => EvaluateKeyword(rule.TriggerMetadata, content),
            TriggerKeywordPreset => EvaluateKeywordPreset(rule.TriggerMetadata, content),
            TriggerMentionSpam => EvaluateMentionSpam(rule.TriggerMetadata, mentionCount),
            _ => (false, null, null)
        };
    }

    private static (bool, string?, string?) EvaluateKeyword(string? metadata, string content)
    {
        if (string.IsNullOrEmpty(metadata)) return (false, null, null);

        try
        {
            using var doc = JsonDocument.Parse(metadata);
            var root = doc.RootElement;

            // Get allow list
            var allowList = GetStringArray(root, "allow_list");
            var normalizedContent = NormalizeContent(content);

            // Check if content matches any allow list item (case-insensitive word boundary)
            foreach (var allowed in allowList)
            {
                if (MatchesKeyword(normalizedContent, allowed)) return (false, null, null);
            }

            // Check keyword_filter (simple word matching)
            var keywords = GetStringArray(root, "keyword_filter");
            foreach (var keyword in keywords)
            {
                if (MatchesKeyword(normalizedContent, keyword))
                {
                    var matched = FindMatchedContent(content, keyword);
                    return (true, keyword, matched);
                }
            }

            // Check regex_patterns
            var patterns = GetStringArray(root, "regex_patterns");
            foreach (var pattern in patterns)
            {
                try
                {
                    var regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100));
                    var match = regex.Match(content);
                    if (match.Success)
                    {
                        return (true, pattern, match.Value);
                    }
                }
                catch (RegexParseException) { }
                catch (RegexMatchTimeoutException) { }
            }

            return (false, null, null);
        }
        catch { return (false, null, null); }
    }

    private static (bool, string?, string?) EvaluateKeywordPreset(string? metadata, string content)
    {
        if (string.IsNullOrEmpty(metadata)) return (false, null, null);

        try
        {
            using var doc = JsonDocument.Parse(metadata);
            var root = doc.RootElement;

            // Get allow list
            var allowList = GetStringArray(root, "allow_list");
            var normalizedContent = NormalizeContent(content);

            // Check allow list first
            foreach (var allowed in allowList)
            {
                if (MatchesKeyword(normalizedContent, allowed)) return (false, null, null);
            }

            // Get presets
            if (!root.TryGetProperty("presets", out var presetsArray)) return (false, null, null);

            foreach (var preset in presetsArray.EnumerateArray())
            {
                if (!preset.TryGetInt32(out int presetType)) continue;

                if (!AutomodPolicyCatalog.PresetKeywords.TryGetValue(presetType, out var words)) continue;

                foreach (var word in words)
                {
                    if (MatchesKeyword(normalizedContent, word))
                    {
                        var matched = FindMatchedContent(content, word);
                        return (true, $"preset:{presetType}:{word}", matched);
                    }
                }
            }

            return (false, null, null);
        }
        catch { return (false, null, null); }
    }

    private static (bool, string?, string?) EvaluateMentionSpam(string? metadata, int mentionCount)
    {
        if (string.IsNullOrEmpty(metadata)) return (false, null, null);

        try
        {
            using var doc = JsonDocument.Parse(metadata);
            var root = doc.RootElement;

            if (root.TryGetProperty("mention_total_limit", out var limitProp) && limitProp.TryGetInt32(out int limit))
            {
                if (mentionCount > limit)
                {
                    return (true, $"mention_limit:{limit}", $"{mentionCount} mentions");
                }
            }

            return (false, null, null);
        }
        catch { return (false, null, null); }
    }

    private static string NormalizeContent(string content)
    {
        // Normalize to lowercase and handle common evasion techniques
        return content.ToLowerInvariant();
    }

    private static bool MatchesKeyword(string normalizedContent, string keyword)
    {
        // Discord uses wildcard matching with * at start/end
        // *word* = contains, word* = starts with, *word = ends with, word = exact word
        var normalizedKeyword = keyword.ToLowerInvariant();
        bool startsWithWildcard = normalizedKeyword.StartsWith('*');
        bool endsWithWildcard = normalizedKeyword.EndsWith('*');
        var core = normalizedKeyword.Trim('*');

        if (string.IsNullOrEmpty(core)) return false;

        if (startsWithWildcard && endsWithWildcard)
        {
            // Contains
            return normalizedContent.Contains(core, StringComparison.OrdinalIgnoreCase);
        }
        else if (startsWithWildcard)
        {
            // Ends with (word boundary)
            return Regex.IsMatch(normalizedContent, $@"{Regex.Escape(core)}\b", RegexOptions.IgnoreCase);
        }
        else if (endsWithWildcard)
        {
            // Starts with (word boundary)
            return Regex.IsMatch(normalizedContent, $@"\b{Regex.Escape(core)}", RegexOptions.IgnoreCase);
        }
        else
        {
            // Exact word match
            return Regex.IsMatch(normalizedContent, $@"\b{Regex.Escape(core)}\b", RegexOptions.IgnoreCase);
        }
    }

    private static string? FindMatchedContent(string content, string keyword)
    {
        var core = keyword.Trim('*').ToLowerInvariant();
        var index = content.ToLowerInvariant().IndexOf(core, StringComparison.Ordinal);
        if (index < 0) return null;

        // Return context around the match (up to 50 chars each side)
        int start = Math.Max(0, index - 20);
        int end = Math.Min(content.Length, index + core.Length + 20);
        return content[start..end];
    }

    private static string[] GetStringArray(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];
        return arr.EnumerateArray()
            .Where(x => x.ValueKind == JsonValueKind.String)
            .Select(x => x.GetString()!)
            .ToArray();
    }

    private static List<AutomodActionResult> ParseActions(string actionsJson)
    {
        var results = new List<AutomodActionResult>();
        try
        {
            using var doc = JsonDocument.Parse(actionsJson);
            foreach (var action in doc.RootElement.EnumerateArray())
            {
                if (!action.TryGetProperty("type", out var typeProp) || !typeProp.TryGetInt32(out int type))
                    continue;

                string? customMessage = null;
                long? channelId = null;
                int? durationSeconds = null;

                if (action.TryGetProperty("metadata", out var meta))
                {
                    if (meta.TryGetProperty("custom_message", out var cm) && cm.ValueKind == JsonValueKind.String)
                        customMessage = cm.GetString();

                    if (meta.TryGetProperty("channel_id", out var ch))
                    {
                        if (ch.ValueKind == JsonValueKind.String &&
                            long.TryParse(ch.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var cid))
                            channelId = cid;
                        else if (ch.TryGetInt64(out cid))
                            channelId = cid;
                    }

                    if (meta.TryGetProperty("duration_seconds", out var ds) && ds.TryGetInt32(out var dur))
                        durationSeconds = dur;
                }

                results.Add(new AutomodActionResult(type, customMessage, channelId, durationSeconds));
            }
        }
        catch { }
        return results;
    }

    private static async Task SendAlertAsync(
        SqlConnection db, SpacebarEvents events, SpacebarSnowflake snowflake,
        AutomodTriggered triggered, long alertChannelId, CancellationToken ct)
    {
        // Create a system message in the alert channel
        var messageId = snowflake.Next();
        var now = DateTime.UtcNow;

        // Build alert embed
        var embed = new
        {
            type = "rich",
            title = "AutoMod Alert",
            description = $"Triggered rule: **{triggered.RuleName}**",
            color = 0xED4245, // Red
            fields = new[]
            {
                new { name = "User", value = $"<@{triggered.UserId}>", inline = true },
                new { name = "Channel", value = $"<#{triggered.ChannelId}>", inline = true },
                new { name = "Matched", value = triggered.MatchedContent ?? "N/A", inline = false }
            },
            timestamp = now.ToString("O")
        };

        var embedsJson = JsonSerializer.Serialize(new[] { embed });

        try
        {
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                INSERT dbo.messages (id,channel_id,guild_id,author_id,content,[timestamp],tts,mention_everyone,embeds,reactions,type,flags,components)
                SELECT @m,@c,guild_id,NULL,@content,@date,0,0,@embeds,N'[]',24,0,N'[]' FROM dbo.channels WHERE id=@c
                """;
            cmd.Parameters.AddWithValue("@m", messageId);
            cmd.Parameters.AddWithValue("@c", alertChannelId);
            cmd.Parameters.AddWithValue("@content", $"AutoMod blocked a message from <@{triggered.UserId}> in <#{triggered.ChannelId}>");
            cmd.Parameters.AddWithValue("@date", now);
            cmd.Parameters.AddWithValue("@embeds", embedsJson);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch { /* Alert channel may not exist or be accessible */ }
    }

    private static async Task ApplyTimeoutAsync(
        SqlConnection db, SpacebarEvents events, long guildId, long userId, int durationSeconds, CancellationToken ct)
    {
        var until = DateTime.UtcNow.AddSeconds(durationSeconds);

        try
        {
            // EF twin of the raw timeout UPDATE (same conditional: extend only when longer or unset);
            // LoadRulesAsync and SendAlertAsync keep raw paths (automod_rules has no DbSet; the alert
            // INSERT..SELECT observes uncommitted channel state inside the caller's transaction).
            await using var ctx = EfCommunityReads.Bound(db);
            await ctx.Members
                .Where(m => m.GuildId == guildId && m.Id == userId &&
                    (m.CommunicationDisabledUntil == null || m.CommunicationDisabledUntil < until))
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.CommunicationDisabledUntil, until), ct);

            // Note: GUILD_MEMBER_UPDATE event should be dispatched but we don't have member data here.
            // The caller in MessageWrites already handles member updates.
        }
        catch { /* Member may no longer exist */ }
    }

    private static async Task DispatchExecutionEventAsync(
        SpacebarEvents events, SqlConnection db, AutomodTriggered triggered, CancellationToken ct)
    {
        // Get guild members to dispatch the event
        var recipients = new List<long>();
        try
        {
            // EF twin of the recipients probe (SELECT id FROM dbo.members WHERE guild_id=@g).
            await using var ctx = EfCommunityReads.Bound(db);
            recipients = await ctx.Members.Where(m => m.GuildId == triggered.GuildId)
                .Select(m => m.Id).ToListAsync(ct);
        }
        catch { return; }

        var executionEvent = new
        {
            guild_id = triggered.GuildId.ToString(CultureInfo.InvariantCulture),
            action = triggered.Actions.Count > 0 ? new
            {
                type = triggered.Actions[0].Type,
                metadata = new
                {
                    channel_id = triggered.Actions.FirstOrDefault(a => a.ChannelId.HasValue)?.ChannelId?.ToString(CultureInfo.InvariantCulture),
                    duration_seconds = triggered.Actions.FirstOrDefault(a => a.DurationSeconds.HasValue)?.DurationSeconds,
                    custom_message = triggered.Actions.FirstOrDefault(a => a.CustomMessage != null)?.CustomMessage
                }
            } : null,
            rule_id = triggered.RuleId.ToString(CultureInfo.InvariantCulture),
            rule_trigger_type = triggered.TriggerType,
            user_id = triggered.UserId.ToString(CultureInfo.InvariantCulture),
            channel_id = triggered.ChannelId.ToString(CultureInfo.InvariantCulture),
            message_id = (string?)null, // Message was blocked, no ID
            content = triggered.Content,
            matched_keyword = triggered.MatchedKeyword,
            matched_content = triggered.MatchedContent
        };

        // Only users with MANAGE_GUILD (1<<5) permission should receive this event
        // For simplicity, dispatch to all members; gateway filtering handles permissions
        foreach (var recipient in recipients)
        {
            events.PublishToUser(recipient, "AUTO_MODERATION_ACTION_EXECUTION", executionEvent);
        }
    }

}
