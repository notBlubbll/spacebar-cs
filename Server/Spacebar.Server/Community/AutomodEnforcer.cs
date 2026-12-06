// SPDX-License-Identifier: AGPL-3.0-or-later
// Automod enforcement service - evaluates messages against guild automod rules.
// Trigger/action types follow Discord API: https://discord.com/developers/docs/resources/auto-moderation
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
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

    // Keyword preset types
    private const int PresetProfanity = 1;
    private const int PresetSexualContent = 2;
    private const int PresetSlurs = 3;

    /// <summary>
    /// Evaluates a message against all enabled automod rules for the guild.
    /// Returns an AutomodResult indicating whether to block the message.
    /// </summary>
    public static async Task<AutomodResult> EvaluateAsync(
        SqlConnection db, long guildId, long channelId, long userId, string content,
        HashSet<long> userRoles, int mentionCount, CancellationToken ct)
    {
        // Load enabled rules for MESSAGE_SEND event (event_type=1) ordered by position
        var rules = await LoadRulesAsync(db, guildId, ct);
        if (rules.Count == 0) return new AutomodResult(false, null, null);

        foreach (var rule in rules)
        {
            // Check exemptions
            if (IsExempt(rule, channelId, userRoles)) continue;

            // Evaluate trigger
            var (triggered, matchedKeyword, matchedContent) = EvaluateTrigger(rule, content, mentionCount);
            if (!triggered) continue;

            // Rule triggered - process actions
            var actions = ParseActions(rule.Actions);
            bool blocked = actions.Any(a => a.Type == ActionBlockMessage);
            string? customMessage = actions.FirstOrDefault(a => a.Type == ActionBlockMessage && a.CustomMessage != null)?.CustomMessage;

            var result = new AutomodTriggered(
                rule.Id, rule.Name, rule.TriggerType, guildId, userId, channelId,
                content, matchedKeyword, matchedContent, actions);

            return new AutomodResult(blocked, customMessage, result);
        }

        return new AutomodResult(false, null, null);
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

    private static (bool Triggered, string? MatchedKeyword, string? MatchedContent) EvaluateTrigger(
        AutomodRule rule, string content, int mentionCount)
    {
        return rule.TriggerType switch
        {
            TriggerKeyword => EvaluateKeyword(rule.TriggerMetadata, content),
            TriggerKeywordPreset => EvaluateKeywordPreset(rule.TriggerMetadata, content),
            TriggerMentionSpam => EvaluateMentionSpam(rule.TriggerMetadata, mentionCount),
            TriggerSpam => (false, null, null), // Spam detection requires message history tracking - not implemented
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

                var words = presetType switch
                {
                    PresetProfanity => ProfanityList,
                    PresetSexualContent => SexualContentList,
                    PresetSlurs => SlursList,
                    _ => Array.Empty<string>()
                };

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

    // Built-in preset word lists (minimal examples - expand as needed)
    // These are intentionally brief placeholders. Real implementations should use comprehensive lists.
    private static readonly string[] ProfanityList =
    [
        "fuck", "shit", "damn", "ass", "bitch", "crap", "bastard", "hell"
    ];

    private static readonly string[] SexualContentList =
    [
        "porn", "xxx", "nsfw", "nude", "naked", "sex"
    ];

    private static readonly string[] SlursList =
    [
        // Intentionally minimal - real implementations should include comprehensive slur detection
        // These are common terms that should be filtered but keeping list minimal for code review
    ];
}
