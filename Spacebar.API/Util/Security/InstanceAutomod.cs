// SPDX-License-Identifier: AGPL-3.0-or-later
// Instance-wide automod implementing 8 spam rules.
// Ported from discord-oss automod.js and admin/automod routes.
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

/// <summary>
/// Instance-wide automod with 8 spam rules:
/// 1. Flood: 15 messages in 10 seconds
/// 2. Duplicate: Same content across channels
/// 3. Link spam: Too many links/invites
/// 4. Mention spam: Too many mentions in one message or across messages
/// 5. @everyone abuse: Unpermitted @everyone/@here pings
/// 6. New account burst: Multiple new accounts posting same content
/// 7. Duplicate attachment: Same file hash across channels
/// 8. DM spam: Too many DMs/friend requests in short time
/// </summary>
public sealed class InstanceAutomod
{
    public const string RuleFlood = "flood";
    public const string RuleDuplicate = "duplicate";
    public const string RuleLinkSpam = "link_spam";
    public const string RuleMentionSpam = "mention_spam";
    public const string RuleEveryoneSpam = "everyone_spam";
    public const string RuleNewAccountBurst = "new_account_burst";
    public const string RuleDuplicateAttachment = "duplicate_attachment";
    public const string RuleDmSpam = "dm_spam";

    public const string ActionLog = "log";
    public const string ActionDelete = "delete";
    public const string ActionTimeout = "timeout";
    public const string ActionHold = "hold";
    public const string ActionSuspend = "suspend";
    public const string ActionDisable = "disable";

    public const string SourceReport = "report";
    public const string RuleHardR = "hard_r";
    public const string RuleSoftA = "soft_a";

    private readonly SpacebarDatabase _database;
    private readonly SpacebarSnowflake _snowflakes;
    private readonly SpacebarEvents _events;
    private readonly ILogger<InstanceAutomod> _logger;

    // In-memory tracking for rate limiting (sliding windows)
    private readonly ConcurrentDictionary<long, MessageWindow> _messageWindows = new();
    private readonly ConcurrentDictionary<long, ChannelWindow> _channelWindows = new();
    private readonly ConcurrentDictionary<string, ContentWindow> _contentWindows = new();
    private readonly ConcurrentDictionary<string, AttachmentWindow> _attachmentWindows = new();
    private readonly ConcurrentDictionary<long, DmWindow> _dmWindows = new();
    private readonly ConcurrentDictionary<long, MentionWindow> _mentionWindows = new();
    private readonly SpamDetector _spamDetector = new();
    private readonly ConcurrentDictionary<long, DateTime> _instanceMutes = new();

    // Default configuration (can be overridden in DB)
    private AutomodConfig _config = AutomodConfig.Default;
    private DateTime _configLoaded = DateTime.MinValue;

    public InstanceAutomod(SpacebarDatabase database, SpacebarSnowflake snowflakes, SpacebarEvents events, ILogger<InstanceAutomod> logger)
    {
        _database = database;
        _snowflakes = snowflakes;
        _events = events;
        _logger = logger;
    }

    /// <summary>
    /// Check a message against all automod rules.
    /// </summary>
    public async Task<AutomodResult?> CheckMessageAsync(
        long userId, long channelId, long? guildId, string? content,
        int mentionCount, bool mentionsEveryone, bool hasEveryonePermission,
        IReadOnlyList<string>? attachmentHashes, DateTime accountCreatedAt,
        SqlConnection db, CancellationToken ct)
    {
        await EnsureConfigAsync(db, ct);
        if (!_config.Enabled) return null;
        // Same early return as guild checkAutomod. ActOnVerifiedReportAsync does not use this method.
        if (guildId is long gid)
        {
            var authority = await ChannelAccess.GuildAsync(new GuildStore(db, null, ct), userId, gid);
            if (authority != null && (authority.Bits & (GuildPerm.Admin | GuildPerm.Guild)) != 0) return null;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var created = new DateTimeOffset(DateTime.SpecifyKind(accountCreatedAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        // Skip if account is old enough to be exempt from all rules.
        if (_config.ExemptAccountAgeDays > 0 && now - created > (long)_config.ExemptAccountAgeDays * 86_400_000) return null;

        var settings = ToSpamSettings(_config);
        var hits = _spamDetector.Inspect(new SpamInput
        {
            Id = "",
            UserId = userId.ToString(CultureInfo.InvariantCulture),
            ChannelId = channelId.ToString(CultureInfo.InvariantCulture),
            GuildId = guildId?.ToString(CultureInfo.InvariantCulture),
            Content = content,
            At = now,
            AccountCreatedAt = created,
            CanMentionEveryone = hasEveryonePermission,
            Moderator = false,
            Dm = guildId is null,
            Attachments = attachmentHashes?.ToList(),
            IgnoredLinkHosts = settings.IgnoreLinkDomains,
        }, settings);
        if (hits.Count == 0) return null;

        // Highest-action hit first (SpamDetector.finish sorts them), matching spamGuard.
        var hit = hits[0];
        var result = new AutomodResult(hit.Rule, hit.Action, DescribeSpamHit(hit));
        if (hit.Action != ActionLog)
            await ApplySpamActionAsync(db, userId, guildId, hit.Action, ct);
        await LogActionAsync(db, userId, guildId, channelId, null, result, content, ct);
        _ = mentionCount;
        _ = mentionsEveryone;
        return result;
    }

    private static string DescribeSpamHit(SpamHit hit) =>
        hit.Rule + ": " + string.Join(", ", hit.Detail.Select(entry => entry.Key + "=" + entry.Value.ToString(CultureInfo.InvariantCulture)));

    // applySpamAction's account-level effects. A contact check has no guild, so a timeout is an
    // instance mute (in memory, like spamGuard's instanceMutes) rather than a member timeout.
    private async Task ApplySpamActionAsync(SqlConnection db, long userId, long? guildId, string action, CancellationToken ct)
    {
        if (action is ActionLog or ActionDelete) return;
        if (action == ActionTimeout)
        {
            if (guildId is long gid)
            {
                await using var timeout = SqlScope.Command(db);
                timeout.CommandText = "UPDATE dbo.members SET communication_disabled_until = DATEADD(MINUTE, @min, SYSUTCDATETIME()) WHERE id = @id AND guild_id = @guild;";
                timeout.Parameters.AddWithValue("@id", userId);
                timeout.Parameters.AddWithValue("@guild", gid);
                timeout.Parameters.AddWithValue("@min", _config.TimeoutMinutes);
                await timeout.ExecuteNonQueryAsync(ct);
            }
            else _instanceMutes[userId] = DateTime.UtcNow.AddMinutes(_config.TimeoutMinutes);
            return;
        }
        // suspend / hold / disable share the account-state writes used by verified reports.
        await ApplySlurActionAsync(db, userId, guildId, action, _config.SuspendHours / 24, ct);
    }

    // Native engine sections -> the SpamDetector configuration shape. Field names and defaults
    // follow AutomodConfiguration.spam; the engine sections keep the existing admin surface.
    internal static SpamSettings ToSpamSettings(AutomodConfig config) => new()
    {
        Everyone = new SpamEveryoneSettings
        {
            Enabled = config.EveryoneSpam.Enabled, Action = config.EveryoneSpam.Action,
            WindowSeconds = config.EveryoneSpam.WindowSeconds, UnpermittedLimit = config.EveryoneSpam.UnpermittedLimit,
            PermittedLimit = config.EveryoneSpam.PermittedLimit,
        },
        Mentions = new SpamMentionSettings
        {
            Enabled = config.MentionSpam.Enabled, Action = config.MentionSpam.Action,
            MessageLimit = config.MentionSpam.MessageLimit, WindowLimit = config.MentionSpam.WindowLimit,
            WindowSeconds = config.MentionSpam.WindowSeconds,
        },
        Flood = new SpamFloodSettings
        {
            Enabled = config.Flood.Enabled, Action = config.Flood.Action,
            MessageLimit = config.Flood.MessageLimit, WindowSeconds = config.Flood.WindowSeconds,
            ChannelLimit = config.Flood.ChannelLimit, ChannelWindowSeconds = config.Flood.ChannelWindowSeconds,
        },
        Duplicates = new SpamDuplicateSettings
        {
            Enabled = config.Duplicate.Enabled, Action = config.Duplicate.Action,
            MinLength = config.Duplicate.MinLength, WindowSeconds = config.Duplicate.WindowSeconds,
            ChannelLimit = config.Duplicate.ChannelLimit, AccountLimit = config.Duplicate.AccountLimit,
        },
        Links = new SpamLinkSettings
        {
            Enabled = config.LinkSpam.Enabled, Action = config.LinkSpam.Action,
            InviteLimit = config.LinkSpam.InviteLimit, LinkLimit = config.LinkSpam.LinkLimit,
            WindowSeconds = config.LinkSpam.WindowSeconds,
        },
        Burst = new SpamBurstSettings
        {
            Enabled = config.NewAccountBurst.Enabled, Action = config.NewAccountBurst.Action,
            AccountLimit = config.NewAccountBurst.AccountLimit, MinLength = config.NewAccountBurst.MinLength,
            WindowSeconds = config.NewAccountBurst.WindowSeconds,
            ExemptAccountAgeDays = config.NewAccountBurst.AccountAgeDays,
        },
        Attachments = new SpamAttachmentSettings
        {
            Enabled = config.DuplicateAttachment.Enabled, Action = config.DuplicateAttachment.Action,
            ChannelLimit = config.DuplicateAttachment.ChannelLimit, AccountLimit = config.DuplicateAttachment.AccountLimit,
            MinBytes = config.DuplicateAttachment.MinBytes, WindowSeconds = config.DuplicateAttachment.WindowSeconds,
        },
        Dms = new SpamDmSettings
        {
            Enabled = config.DmSpam.Enabled, Action = config.DmSpam.Action,
            OpenLimit = config.DmSpam.OpenLimit, FriendRequestLimit = config.DmSpam.FriendRequestLimit,
            SameContentLimit = config.DmSpam.SameContentLimit, MinLength = config.DmSpam.MinLength,
            WindowSeconds = config.DmSpam.WindowSeconds, ExemptAccountAgeDays = config.DmSpam.ExemptAccountAgeDays,
            NewAccountHours = config.DmSpam.NewAccountHours, NewAccountDmsPerHour = config.DmSpam.NewAccountDmsPerHour,
        },
        TimeoutMinutes = config.TimeoutMinutes,
        SuspendHours = config.SuspendHours,
    };

    /// <summary>
    /// Check DM/friend request spam.
    /// </summary>
    public async Task<AutomodResult?> CheckDmAsync(
        long userId, long targetUserId, bool isFriendRequest,
        string? content, DateTime accountCreatedAt,
        SqlConnection db, CancellationToken ct)
    {
        await EnsureConfigAsync(db, ct);
        var dms = _config.DmSpam;
        if (!_config.Enabled || !dms.Enabled) return null;

        // spamGuard.checkContactSpam: a still-muted account is refused before any window check.
        if (_instanceMutes.TryGetValue(userId, out var muted) && muted > DateTime.UtcNow)
            return new AutomodResult(RuleDmSpam, ActionTimeout, "This account is muted for spam");

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var created = new DateTimeOffset(DateTime.SpecifyKind(accountCreatedAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        var age = now - created;
        var kind = isFriendRequest ? SpamDetector.ContactFriend : SpamDetector.ContactDm;
        var user = userId.ToString(CultureInfo.InvariantCulture);
        var settings = ToSpamSettings(_config);

        // New accounts get a stricter hourly conversation limit, exempt once the target is known.
        if (!isFriendRequest && dms.NewAccountHours > 0 && dms.NewAccountDmsPerHour > 0 &&
            age < (long)dms.NewAccountHours * 3_600_000 &&
            _spamDetector.RecentContacts(user, SpamDetector.ContactDm, 3_600_000, now) >= dms.NewAccountDmsPerHour &&
            !_spamDetector.HasContact(user, SpamDetector.ContactDm, targetUserId.ToString(CultureInfo.InvariantCulture)) &&
            !(dms.ExemptAccountAgeDays > 0 && age >= (long)dms.ExemptAccountAgeDays * 86_400_000))
        {
            var limit = new AutomodResult(RuleDmSpam, dms.Action, "New account opened " + dms.NewAccountDmsPerHour + " DMs in an hour");
            if (dms.Action != ActionLog) await ApplySpamActionAsync(db, userId, null, dms.Action, ct);
            await LogActionAsync(db, userId, null, null, null, limit, null, ct);
            return limit;
        }

        var hits = _spamDetector.Contact(new ContactInput
        {
            UserId = user,
            TargetId = targetUserId.ToString(CultureInfo.InvariantCulture),
            Kind = kind,
            AccountCreatedAt = created,
            At = now,
        }, settings);
        if (hits.Count == 0) return null;
        var hit = hits[0];
        var result = new AutomodResult(hit.Rule, hit.Action, DescribeSpamHit(hit));
        if (hit.Action != ActionLog) await ApplySpamActionAsync(db, userId, null, hit.Action, ct);
        await LogActionAsync(db, userId, null, null, null, result, content, ct);
        return result;
    }
    /// <summary>
    /// discord-oss instanceAutomod.ts automodVerifiedReport: a verified encrypted report snapshot
    /// is matched as a slur (word lists do not count). A hit deletes the message and records the
    /// action with source "report". Both the slur section's actOnVerifiedReports switch (default
    /// true) and the slurs policy switch have to be on. A second report of the same message is a no-op.
    /// </summary>
    public async Task<AutomodResult?> ActOnVerifiedReportAsync(
        SqlConnection db, long reportId, long userId, string content, long? guildId, long? channelId, long? messageId, CancellationToken ct)
    {
        // Read past the five-minute engine cache: the switch is patched on the admin route and must apply to the next report.
        var config = await ReadConfigAsync(db, ct) ?? _config;
        var slurs = config.Slurs ?? new SlurConfig();
        if (!slurs.Enabled || !slurs.ActOnVerifiedReports || !SlursPolicyOn(config)) return null;
        var match = MatchSlur(content, slurs.IncludeSoftA, ReadAllowList(config));
        if (match is null) return null;
        var planned = config.Policies?.Slurs?.Action is { Length: > 0 } chosen && SlurActions.Contains(chosen) ? chosen
            : SlurActions.Contains(slurs.Action) ? slurs.Action : ActionSuspend;
        var dryRun = config.Policies?.Slurs?.DryRun == true;
        var action = dryRun || planned == ActionLog ? ActionLog : planned;

        if (messageId is long mid)
        {
            await using var prior = SqlScope.Command(db);
            prior.CommandText = "SELECT 1 FROM dbo.instance_automod_log WHERE message_id = @mid AND source = @source;";
            prior.Parameters.AddWithValue("@mid", mid);
            prior.Parameters.AddWithValue("@source", SourceReport);
            if (await prior.ExecuteScalarAsync(ct) is not null) return null;

            long? messageGuild = guildId, messageChannel = channelId;
            await using (var lookup = SqlScope.Command(db))
            {
                lookup.CommandText = "SELECT channel_id, guild_id FROM dbo.messages WHERE id = @mid;";
                lookup.Parameters.AddWithValue("@mid", mid);
                await using var reader = await lookup.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    messageChannel = reader.IsDBNull(0) ? messageChannel : reader.GetInt64(0);
                    messageGuild = reader.IsDBNull(1) ? messageGuild : reader.GetInt64(1);
                }
                else messageChannel = null;
            }
            if (messageChannel is long cid)
            {
                await using var delete = SqlScope.Command(db);
                delete.CommandText = "DELETE FROM dbo.messages WHERE id = @mid;";
                delete.Parameters.AddWithValue("@mid", mid);
                if (await delete.ExecuteNonQueryAsync(ct) > 0)
                {
                    var payload = new { ids = new[] { mid.ToString(CultureInfo.InvariantCulture) }, channel_id = cid.ToString(CultureInfo.InvariantCulture), guild_id = messageGuild?.ToString(CultureInfo.InvariantCulture) };
                    if (messageGuild is long gid) _events.PublishToGuild(gid, "MESSAGE_DELETE_BULK", payload);
                    else _events.PublishToUser(userId, "MESSAGE_DELETE_BULK", payload);
                }
            }
        }

        if (!dryRun) await ApplySlurActionAsync(db, userId, guildId, action, slurs.SuspendDays, ct);
        var result = new AutomodResult(match, action, "A verified report matched a slur");
        await LogReportActionAsync(db, userId, guildId, channelId, messageId, reportId, result, dryRun ? planned : null, content, ct);
        return result;
    }

    private static async Task<AutomodConfig?> ReadConfigAsync(SqlConnection db, CancellationToken ct)
    {
        await using var cmd = SqlScope.Command(db);
        cmd.CommandText = "SELECT settings FROM dbo.instance_automod_config WHERE id = 1";
        var json = await cmd.ExecuteScalarAsync(ct) as string;
        return string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<AutomodConfig>(json);
    }

    // applyAutomodMatch's non-log branch, limited to the account-level effects this port already stores.
    private static async Task ApplySlurActionAsync(SqlConnection db, long userId, long? guildId, string action, int suspendDays, CancellationToken ct)
    {
        if (action == ActionSuspend)
        {
            var days = Math.Clamp(suspendDays, 1, 365);
            await using var merge = SqlScope.Command(db);
            merge.CommandText = """
                MERGE dbo.automod_user_state AS target USING (SELECT @id AS user_id) AS source ON target.user_id = source.user_id
                WHEN MATCHED THEN UPDATE SET suspended_until = DATEADD(DAY, @days, SYSUTCDATETIME()), updated_at = SYSUTCDATETIME()
                WHEN NOT MATCHED THEN INSERT (user_id, suspended_until) VALUES (@id, DATEADD(DAY, @days, SYSUTCDATETIME()));
                """;
            merge.Parameters.AddWithValue("@id", userId);
            merge.Parameters.AddWithValue("@days", days);
            await merge.ExecuteNonQueryAsync(ct);
        }
        else if (action == ActionDisable)
        {
            await using var disable = SqlScope.Command(db);
            disable.CommandText = "UPDATE dbo.users SET disabled = 1 WHERE id = @id;";
            disable.Parameters.AddWithValue("@id", userId);
            await disable.ExecuteNonQueryAsync(ct);
        }
        else if (action == ActionHold)
        {
            await using var hold = SqlScope.Command(db);
            hold.CommandText = """
                MERGE dbo.automod_user_state AS target USING (SELECT @id AS user_id) AS source ON target.user_id = source.user_id
                WHEN MATCHED THEN UPDATE SET join_status = N'pending', updated_at = SYSUTCDATETIME()
                WHEN NOT MATCHED THEN INSERT (user_id, join_status) VALUES (@id, N'pending');
                """;
            hold.Parameters.AddWithValue("@id", userId);
            await hold.ExecuteNonQueryAsync(ct);
        }
        else if (action == ActionTimeout && guildId is long gid)
        {
            await using var timeout = SqlScope.Command(db);
            timeout.CommandText = "UPDATE dbo.members SET communication_disabled_until = DATEADD(MINUTE, 60, SYSUTCDATETIME()) WHERE id = @id AND guild_id = @guild;";
            timeout.Parameters.AddWithValue("@id", userId);
            timeout.Parameters.AddWithValue("@guild", gid);
            await timeout.ExecuteNonQueryAsync(ct);
        }
    }

    // SlurMatcher.ts HARD_R / SOFT_A. foldForMatching is NFKC, lower case, marks stripped,
    // the named confusable letters swapped, then a run of three or more collapsed to two.
    /// <summary>
    /// Reusable slur predicate for callers outside automod (for example the registration join
    /// reason). It runs the same matcher, folding and allow-list subtraction as a verified report,
    /// and records or acts on nothing. Pass the instance's configured allow list and soft-a switch
    /// to get exactly the report classification.
    /// </summary>
    public static bool MatchesSlur(string? text, IReadOnlyCollection<string>? allowList = null, bool includeSoftA = true) =>
        MatchSlur(text, includeSoftA, allowList ?? []) is not null;

    private static string? MatchSlur(string? text, bool softA, IReadOnlyCollection<string> allowList)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var folded = FoldForMatching(text);
        foreach (var entry in allowList)
        {
            var allowed = FoldForMatching(entry.Trim());
            if (allowed.Length >= 2) folded = folded.Replace(allowed, new string(' ', allowed.Length), StringComparison.Ordinal);
        }
        var cyrillic = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        if (HardR.IsMatch(folded) || CyrillicHardR.IsMatch(cyrillic)) return RuleHardR;
        if (!softA) return null;
        return SoftA.IsMatch(folded) || CyrillicSoftA.IsMatch(cyrillic) ? RuleSoftA : null;
    }

    private static string FoldForMatching(string text)
    {
        var folded = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(folded.Length);
        foreach (var character in folded.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(character) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format) continue;
            if (character.Value is 0x115F or 0x1160 or 0x3164 or 0xFFA0) continue;
            var point = character.Value;
            if (point is >= 0x1F1E6 and < 0x1F1E6 + 26) { builder.Append((char)('a' + point - 0x1F1E6)); continue; }
            builder.Append(Confusables.TryGetValue(point, out var plain) ? plain : character.ToString());
        }
        return Repeated.Replace(builder.ToString(), "$1$1");
    }

    private static bool SlursPolicyOn(AutomodConfig config) =>
        config.PolicySwitches?.Slurs ?? config.Policies?.Slurs?.Enabled ?? true;

    private static string[] ReadAllowList(AutomodConfig config) => config.AllowList ?? [];

    private static readonly HashSet<string> SlurActions = new(StringComparer.Ordinal) { ActionLog, ActionDelete, ActionTimeout, ActionHold, ActionSuspend, ActionDisable };
    private const string Separator = @"[^\p{L}\p{N}]{0,4}";
    private static string RepeatedLetter(string letter) => letter + "(?:" + Separator + letter + ")*";
    private static readonly Regex HardR = new(@"(?<![s5$])" + RepeatedLetter("n") + Separator + RepeatedLetter(@"[i1!|l¡]") + Separator + @"[g69q](?:" + Separator + @"[g69q])+" + Separator + @"(?:" + RepeatedLetter(@"[e3]") + Separator + @"r|[a4@uo]+r(?!d))", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex SoftA = new(@"(?<![s5$])" + RepeatedLetter("n") + Separator + RepeatedLetter(@"[i1!|l¡]") + Separator + @"[g69q](?:" + Separator + @"[g69q])+" + Separator + @"(?:" + RepeatedLetter(@"[a4@]") + @"(?!r?d)|u+h)", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex CyrillicHardR = new(@"(?<![сc])н+и+г{2,}[еэ]+р", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex CyrillicSoftA = new(@"(?<![сc])н+и+г{2,}а", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Repeated = new(@"(.)\1{2,}", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Dictionary<int, string> Confusables = new()
    {
        [0x0430] = "a", [0x0251] = "a", [0x03B1] = "a", [0x1D00] = "a",
        [0x0435] = "e", [0x0451] = "e", [0x0454] = "e", [0x03B5] = "e", [0x025B] = "e", [0x0190] = "e", [0x1D07] = "e", [0x20AC] = "e",
        [0x0131] = "i", [0x0456] = "i", [0x0457] = "i", [0x03B9] = "i", [0x026A] = "i", [0x0269] = "i", [0x04C0] = "i", [0xA781] = "i",
        [0x0261] = "g", [0x0262] = "g", [0x01E5] = "g", [0x0260] = "g", [0x050D] = "g", [0x0561] = "g",
        [0x03B7] = "n", [0x014B] = "n", [0x0274] = "n", [0x0272] = "n", [0x019E] = "n", [0x0578] = "n", [0x057C] = "n", [0x043F] = "n",
        [0x0280] = "r", [0x027E] = "r", [0x027C] = "r", [0x044F] = "r", [0x00AE] = "r",
        [0x043E] = "o", [0x03BF] = "o", [0x0441] = "c", [0x0440] = "p", [0x0445] = "x", [0x0443] = "y", [0x043A] = "k",
        [0x0455] = "s", [0x0282] = "s", [0x0442] = "t", [0x03C4] = "t",
    };

    private async Task LogReportActionAsync(
        SqlConnection db, long userId, long? guildId, long? channelId, long? messageId, long reportId,
        AutomodResult result, string? wouldAction, string? content, CancellationToken ct)
    {
        try
        {
            await using var cmd = SqlScope.Command(db);
            cmd.CommandText = """
                INSERT INTO dbo.instance_automod_log
                    (id, user_id, guild_id, channel_id, message_id, [rule], action, would_action, source, matched_content, report_id, created_at)
                VALUES
                    (@id, @userId, @guildId, @channelId, @messageId, @rule, @action, @would, @source, @content, @reportId, SYSUTCDATETIME())
            """;
            cmd.Parameters.AddWithValue("@id", _snowflakes.Next());
            cmd.Parameters.AddWithValue("@userId", userId);
            cmd.Parameters.AddWithValue("@guildId", (object?)guildId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@channelId", (object?)channelId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@messageId", (object?)messageId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@rule", result.Rule);
            cmd.Parameters.AddWithValue("@action", result.Action);
            cmd.Parameters.AddWithValue("@would", (object?)wouldAction ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@source", SourceReport);
            cmd.Parameters.AddWithValue("@content", content != null && content.Length > 500 ? content[..500] : (object?)content ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@reportId", reportId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to log a verified-report automod action");
        }
    }

    // ========================================================================
    // Helpers
    // ========================================================================

    /// <summary>Replace the cached engine configuration (admin settings PATCH).</summary>
    public void ApplyConfig(AutomodConfig config)
    {
        _config = config ?? AutomodConfig.Default;
        _configLoaded = DateTime.UtcNow;
    }

    public AutomodConfig Config => _config;

    /// <summary>Drop all in-memory windows (contracts and manual moderation resets).</summary>
    public void ResetState()
    {
        _spamDetector.Reset();
        _instanceMutes.Clear();
        _messageWindows.Clear();
        _channelWindows.Clear();
        _contentWindows.Clear();
        _attachmentWindows.Clear();
        _dmWindows.Clear();
        _mentionWindows.Clear();
    }

    private async Task EnsureConfigAsync(SqlConnection db, CancellationToken ct)
    {
        if ((DateTime.UtcNow - _configLoaded).TotalMinutes < 5) return;

        try
        {
            await using var cmd = SqlScope.Command(db);
            cmd.CommandText = "SELECT settings FROM dbo.instance_automod_config WHERE id = 1";
            var json = await cmd.ExecuteScalarAsync(ct) as string;

            if (!string.IsNullOrEmpty(json))
            {
                var config = JsonSerializer.Deserialize<AutomodConfig>(json);
                if (config != null) _config = config;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load automod config, using defaults");
        }

        _configLoaded = DateTime.UtcNow;
    }

    private static string NormalizeContent(string content)
    {
        // Normalize for comparison: lowercase, collapse whitespace, remove numbers
        var normalized = content.ToLowerInvariant();
        normalized = Regex.Replace(normalized, @"\s+", " ");
        normalized = Regex.Replace(normalized, @"[0-9]", "");
        // Normalize common leetspeak
        normalized = normalized.Replace("0", "o").Replace("1", "l").Replace("3", "e").Replace("4", "a").Replace("5", "s");
        return normalized.Trim();
    }

    private static string ComputeContentHash(string normalized)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(bytes[..8]);
    }

    private static readonly Regex InvitePattern = new(@"(?:discord\.gg|discord(?:app)?\.com/invite)/[\w-]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LinkPattern = new(@"https?://[^\s<>""]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static int CountInvites(string content) => InvitePattern.Matches(content).Count;
    private static int CountLinks(string content) => LinkPattern.Matches(content).Count;

    private async Task LogActionAsync(
        SqlConnection db, long userId, long? guildId, long? channelId, long? messageId,
        AutomodResult result, string? content, CancellationToken ct)
    {
        try
        {
            var id = _snowflakes.Next();
            await using var cmd = SqlScope.Command(db);
            cmd.CommandText = """
                INSERT INTO dbo.instance_automod_log
                    (id, user_id, guild_id, channel_id, message_id, rule, action, source, matched_content, created_at)
                VALUES
                    (@id, @userId, @guildId, @channelId, @messageId, @rule, @action, @source, @content, SYSUTCDATETIME())
            """;
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@userId", userId);
            cmd.Parameters.AddWithValue("@guildId", guildId.HasValue ? guildId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@channelId", channelId.HasValue ? channelId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@messageId", messageId.HasValue ? messageId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@rule", result.Rule);
            cmd.Parameters.AddWithValue("@action", result.Action);
            cmd.Parameters.AddWithValue("@source", "message");
            cmd.Parameters.AddWithValue("@content", content != null && content.Length > 500 ? content[..500] : (object?)content ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to log automod action");
        }
    }

    // ========================================================================
    // Window Classes (sliding window rate limiting)
    // ========================================================================

    private sealed class MessageWindow
    {
        private readonly List<DateTime> _timestamps = new();
        public int Count => _timestamps.Count;

        public void Add(DateTime now) => _timestamps.Add(now);

        public void Prune(DateTime now, int windowSeconds)
        {
            var cutoff = now.AddSeconds(-windowSeconds);
            _timestamps.RemoveAll(t => t < cutoff);
        }
    }

    private sealed class ChannelWindow
    {
        private readonly Dictionary<long, DateTime> _channels = new();
        public int ChannelCount => _channels.Count;

        public void Add(long channelId, DateTime now) => _channels[channelId] = now;

        public void Prune(DateTime now, int windowSeconds)
        {
            var cutoff = now.AddSeconds(-windowSeconds);
            var stale = _channels.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList();
            foreach (var key in stale) _channels.Remove(key);
        }
    }

    private sealed class ContentWindow
    {
        private readonly Dictionary<long, DateTime> _channels = new();
        private readonly Dictionary<long, DateTime> _users = new();
        private readonly List<DateTime> _invites = new();
        private readonly List<DateTime> _links = new();
        private readonly List<DateTime> _permitted = new();
        private readonly List<DateTime> _unpermitted = new();

        public int ChannelCount => _channels.Count;
        public int UserCount => _users.Count;
        public int InviteCount => _invites.Count;
        public int LinkCount => _links.Count;
        public int PermittedCount => _permitted.Count;
        public int UnpermittedCount => _unpermitted.Count;

        public void Add(long channelId, DateTime now) => _channels[channelId] = now;
        public void AddUser(long userId, DateTime now) => _users[userId] = now;
        public void AddInvite(DateTime now) => _invites.Add(now);
        public void AddLink(DateTime now) => _links.Add(now);
        public void AddPermitted(DateTime now) => _permitted.Add(now);
        public void AddUnpermitted(DateTime now) => _unpermitted.Add(now);

        public void Prune(DateTime now, int windowSeconds)
        {
            var cutoff = now.AddSeconds(-windowSeconds);
            foreach (var key in _channels.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
                _channels.Remove(key);
            foreach (var key in _users.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
                _users.Remove(key);
            _invites.RemoveAll(t => t < cutoff);
            _links.RemoveAll(t => t < cutoff);
            _permitted.RemoveAll(t => t < cutoff);
            _unpermitted.RemoveAll(t => t < cutoff);
        }
    }

    private sealed class AttachmentWindow
    {
        private readonly Dictionary<long, DateTime> _channels = new();
        private readonly Dictionary<long, DateTime> _users = new();

        public int ChannelCount => _channels.Count;
        public int UserCount => _users.Count;

        public void Add(long channelId, DateTime now) => _channels[channelId] = now;
        public void AddUser(long userId, DateTime now) => _users[userId] = now;

        public void Prune(DateTime now, int windowSeconds)
        {
            var cutoff = now.AddSeconds(-windowSeconds);
            foreach (var key in _channels.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
                _channels.Remove(key);
            foreach (var key in _users.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
                _users.Remove(key);
        }
    }

    private sealed class DmWindow
    {
        private readonly HashSet<long> _dmTargets = new();
        private readonly List<DateTime> _friendRequests = new();
        private readonly List<DateTime> _dmsThisHour = new();

        public int NewDmCount => _dmTargets.Count;
        public int FriendRequestCount => _friendRequests.Count;
        public int DmsThisHour => _dmsThisHour.Count;

        public void AddDm(long targetId, DateTime now)
        {
            _dmTargets.Add(targetId);
            _dmsThisHour.Add(now);
        }

        public void AddFriendRequest(DateTime now) => _friendRequests.Add(now);

        public void Prune(DateTime now, int windowSeconds)
        {
            var cutoff = now.AddSeconds(-windowSeconds);
            _friendRequests.RemoveAll(t => t < cutoff);
            // Don't prune DM targets - they represent unique users messaged
        }

        public void PruneHour(DateTime now)
        {
            var cutoff = now.AddHours(-1);
            _dmsThisHour.RemoveAll(t => t < cutoff);
        }
    }

    private sealed class MentionWindow
    {
        private readonly List<(int Count, DateTime Time)> _mentions = new();
        public int TotalMentions => _mentions.Sum(m => m.Count);

        public void Add(int count, DateTime now) => _mentions.Add((count, now));

        public void Prune(DateTime now, int windowSeconds)
        {
            var cutoff = now.AddSeconds(-windowSeconds);
            _mentions.RemoveAll(m => m.Time < cutoff);
        }
    }

    // ========================================================================
    // Result and Config Classes
    // ========================================================================

    public sealed record AutomodResult(string Rule, string Action, string Reason);

    public sealed class AutomodConfig
    {
        public bool Enabled { get; set; } = true;
        public int ExemptAccountAgeDays { get; set; } = 0;
        public int TimeoutMinutes { get; set; } = 60;
        public int SuspendHours { get; set; } = 24;
        public FloodConfig Flood { get; set; } = new();
        public DuplicateConfig Duplicate { get; set; } = new();
        public LinkSpamConfig LinkSpam { get; set; } = new();
        public MentionSpamConfig MentionSpam { get; set; } = new();
        public EveryoneSpamConfig EveryoneSpam { get; set; } = new();
        public NewAccountBurstConfig NewAccountBurst { get; set; } = new();
        public DuplicateAttachmentConfig DuplicateAttachment { get; set; } = new();
        public DmSpamConfig DmSpam { get; set; } = new();

        // discord-oss AutomodConfiguration.slurs. The section is stored under "slurs" (camelCase),
        // distinct from the engine sections, which keep the PascalCase property names above.
        [JsonPropertyName("slurs")]
        public SlurConfig Slurs { get; set; } = new();

        // discord-oss automod.allowList, subtracted before a slur match.
        [JsonPropertyName("allowList")]
        public string[]? AllowList { get; set; }

        // AdminAutomod stores the per-policy bag and the holder switches next to the engine sections.
        [JsonPropertyName("Policies")]
        public PolicyBag? Policies { get; set; }

        [JsonPropertyName("PolicySwitches")]
        public PolicySwitchBag? PolicySwitches { get; set; }

        public static AutomodConfig Default => new();
    }

    public sealed class SlurConfig
    {
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;
        [JsonPropertyName("action")]
        public string Action { get; set; } = ActionSuspend;
        [JsonPropertyName("includeSoftA")]
        public bool IncludeSoftA { get; set; }
        [JsonPropertyName("suspendDays")]
        public int SuspendDays { get; set; } = 7;
        [JsonPropertyName("deleteAllMessages")]
        public bool DeleteAllMessages { get; set; } = true;
        [JsonPropertyName("violationDays")]
        public int ViolationDays { get; set; } = 90;

        // Default true, matching AutomodSlurConfiguration. Off means a verified report is stored and nothing else.
        [JsonPropertyName("actOnVerifiedReports")]
        public bool ActOnVerifiedReports { get; set; } = true;
    }

    public sealed class PolicyBag
    {
        [JsonPropertyName("slurs")]
        public PolicyEnabled? Slurs { get; set; }
    }

    public sealed class PolicySwitchBag
    {
        [JsonPropertyName("slurs")]
        public bool? Slurs { get; set; }
    }

    public sealed class PolicyEnabled
    {
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;
        [JsonPropertyName("dryRun")]
        public bool DryRun { get; set; }
        [JsonPropertyName("action")]
        public string? Action { get; set; }
    }

    public sealed class FloodConfig
    {
        public bool Enabled { get; set; } = true;
        public string Action { get; set; } = ActionDelete;
        public int MessageLimit { get; set; } = 15;
        public int WindowSeconds { get; set; } = 10;
        public int ChannelLimit { get; set; } = 10;
        public int ChannelWindowSeconds { get; set; } = 30;
    }

    public sealed class DuplicateConfig
    {
        public bool Enabled { get; set; } = true;
        public string Action { get; set; } = ActionDelete;
        public int MinLength { get; set; } = 20;
        public int ChannelLimit { get; set; } = 3;
        public int AccountLimit { get; set; } = 5;
        public int WindowSeconds { get; set; } = 60;
    }

    public sealed class LinkSpamConfig
    {
        public bool Enabled { get; set; } = true;
        public string Action { get; set; } = ActionDelete;
        public int InviteLimit { get; set; } = 5;
        public int LinkLimit { get; set; } = 10;
        public int WindowSeconds { get; set; } = 60;
    }

    public sealed class MentionSpamConfig
    {
        public bool Enabled { get; set; } = true;
        public string Action { get; set; } = ActionDelete;
        public int MessageLimit { get; set; } = 20;
        public int WindowLimit { get; set; } = 50;
        public int WindowSeconds { get; set; } = 60;
    }

    public sealed class EveryoneSpamConfig
    {
        public bool Enabled { get; set; } = true;
        public string Action { get; set; } = ActionDelete;
        public int UnpermittedLimit { get; set; } = 3;
        public int PermittedLimit { get; set; } = 10;
        public int WindowSeconds { get; set; } = 60;
    }

    public sealed class NewAccountBurstConfig
    {
        public bool Enabled { get; set; } = true;
        public string Action { get; set; } = ActionSuspend;
        public int AccountLimit { get; set; } = 3;
        public int MinLength { get; set; } = 50;
        public int WindowSeconds { get; set; } = 300;
        public int AccountAgeDays { get; set; } = 7;
    }

    public sealed class DuplicateAttachmentConfig
    {
        public bool Enabled { get; set; } = true;
        public string Action { get; set; } = ActionDelete;
        public int ChannelLimit { get; set; } = 3;
        public int AccountLimit { get; set; } = 5;
        public int MinBytes { get; set; } = 1024;
        public int WindowSeconds { get; set; } = 300;
    }

    public sealed class DmSpamConfig
    {
        public bool Enabled { get; set; } = true;
        public string Action { get; set; } = ActionTimeout;
        public int OpenLimit { get; set; } = 20;
        public int FriendRequestLimit { get; set; } = 30;
        public int SameContentLimit { get; set; } = 10;
        public int MinLength { get; set; } = 20;
        public int WindowSeconds { get; set; } = 300;
        public int NewAccountHours { get; set; } = 24;
        public int NewAccountDmsPerHour { get; set; } = 5;
        public int ExemptAccountAgeDays { get; set; }
    }
}
