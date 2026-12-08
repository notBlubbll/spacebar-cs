// SPDX-License-Identifier: AGPL-3.0-or-later
// Instance-wide automod implementing 8 spam rules.
// Ported from discord-oss automod.js and admin/automod routes.
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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

        var now = DateTime.UtcNow;
        var accountAge = now - accountCreatedAt;

        // Skip if account is old enough to be exempt from all rules
        if (accountAge.TotalDays > _config.ExemptAccountAgeDays) return null;

        AutomodResult? result = null;

        // 1. Flood check: 15 messages in 10 seconds
        if (_config.Flood.Enabled)
        {
            var window = _messageWindows.GetOrAdd(userId, _ => new MessageWindow());
            lock (window)
            {
                window.Prune(now, _config.Flood.WindowSeconds);
                window.Add(now);
                if (window.Count >= _config.Flood.MessageLimit)
                {
                    result = new AutomodResult(RuleFlood, _config.Flood.Action, $"Sent {window.Count} messages in {_config.Flood.WindowSeconds}s");
                }
            }
        }

        // 2. Channel spam check: posting in too many channels too quickly
        if (result == null && _config.Flood.Enabled && _config.Flood.ChannelLimit > 0)
        {
            var window = _channelWindows.GetOrAdd(userId, _ => new ChannelWindow());
            lock (window)
            {
                window.Prune(now, _config.Flood.ChannelWindowSeconds);
                window.Add(channelId, now);
                if (window.ChannelCount >= _config.Flood.ChannelLimit)
                {
                    result = new AutomodResult(RuleFlood, _config.Flood.Action, $"Posted in {window.ChannelCount} channels in {_config.Flood.ChannelWindowSeconds}s");
                }
            }
        }

        // 3. Duplicate content check
        if (result == null && _config.Duplicate.Enabled && !string.IsNullOrEmpty(content) && content.Length >= _config.Duplicate.MinLength)
        {
            var normalized = NormalizeContent(content);
            var hash = ComputeContentHash(normalized);
            var key = $"{userId}:{hash}";

            var window = _contentWindows.GetOrAdd(key, _ => new ContentWindow());
            lock (window)
            {
                window.Prune(now, _config.Duplicate.WindowSeconds);
                window.Add(channelId, now);
                if (window.ChannelCount >= _config.Duplicate.ChannelLimit)
                {
                    result = new AutomodResult(RuleDuplicate, _config.Duplicate.Action, $"Duplicate content in {window.ChannelCount} channels");
                }
            }

            // Also check across accounts (new account burst)
            if (result == null && _config.NewAccountBurst.Enabled && accountAge.TotalDays < _config.NewAccountBurst.AccountAgeDays)
            {
                var burstWindow = _contentWindows.GetOrAdd($"burst:{hash}", _ => new ContentWindow());
                lock (burstWindow)
                {
                    burstWindow.Prune(now, _config.NewAccountBurst.WindowSeconds);
                    burstWindow.AddUser(userId, now);
                    if (burstWindow.UserCount >= _config.NewAccountBurst.AccountLimit)
                    {
                        result = new AutomodResult(RuleNewAccountBurst, _config.NewAccountBurst.Action, $"{burstWindow.UserCount} new accounts posting same content");
                    }
                }
            }
        }

        // 4. Link spam check
        if (result == null && _config.LinkSpam.Enabled && !string.IsNullOrEmpty(content))
        {
            var inviteCount = CountInvites(content);
            var linkCount = CountLinks(content) - inviteCount;

            if (inviteCount > 0 || linkCount > 0)
            {
                var window = _contentWindows.GetOrAdd($"links:{userId}", _ => new ContentWindow());
                lock (window)
                {
                    window.Prune(now, _config.LinkSpam.WindowSeconds);
                    for (int i = 0; i < inviteCount; i++) window.AddInvite(now);
                    for (int i = 0; i < linkCount; i++) window.AddLink(now);

                    if (window.InviteCount >= _config.LinkSpam.InviteLimit)
                    {
                        result = new AutomodResult(RuleLinkSpam, _config.LinkSpam.Action, $"Posted {window.InviteCount} invite links");
                    }
                    else if (window.LinkCount >= _config.LinkSpam.LinkLimit)
                    {
                        result = new AutomodResult(RuleLinkSpam, _config.LinkSpam.Action, $"Posted {window.LinkCount} links");
                    }
                }
            }
        }

        // 5. Mention spam check
        if (result == null && _config.MentionSpam.Enabled && mentionCount > 0)
        {
            if (mentionCount >= _config.MentionSpam.MessageLimit)
            {
                result = new AutomodResult(RuleMentionSpam, _config.MentionSpam.Action, $"{mentionCount} mentions in one message");
            }
            else
            {
                var window = _mentionWindows.GetOrAdd(userId, _ => new MentionWindow());
                lock (window)
                {
                    window.Prune(now, _config.MentionSpam.WindowSeconds);
                    window.Add(mentionCount, now);
                    if (window.TotalMentions >= _config.MentionSpam.WindowLimit)
                    {
                        result = new AutomodResult(RuleMentionSpam, _config.MentionSpam.Action, $"{window.TotalMentions} mentions across messages");
                    }
                }
            }
        }

        // 6. @everyone spam check
        if (result == null && _config.EveryoneSpam.Enabled && mentionsEveryone)
        {
            var window = _contentWindows.GetOrAdd($"everyone:{userId}", _ => new ContentWindow());
            lock (window)
            {
                window.Prune(now, _config.EveryoneSpam.WindowSeconds);
                if (hasEveryonePermission)
                    window.AddPermitted(now);
                else
                    window.AddUnpermitted(now);

                if (!hasEveryonePermission && window.UnpermittedCount >= _config.EveryoneSpam.UnpermittedLimit)
                {
                    result = new AutomodResult(RuleEveryoneSpam, _config.EveryoneSpam.Action, $"{window.UnpermittedCount} @everyone attempts without permission");
                }
                else if (hasEveryonePermission && window.PermittedCount >= _config.EveryoneSpam.PermittedLimit)
                {
                    result = new AutomodResult(RuleEveryoneSpam, _config.EveryoneSpam.Action, $"{window.PermittedCount} @everyone pings");
                }
            }
        }

        // 7. Duplicate attachment check
        if (result == null && _config.DuplicateAttachment.Enabled && attachmentHashes?.Count > 0)
        {
            foreach (var hash in attachmentHashes)
            {
                var userKey = $"attach:{userId}:{hash}";
                var globalKey = $"attach:global:{hash}";

                var userWindow = _attachmentWindows.GetOrAdd(userKey, _ => new AttachmentWindow());
                var globalWindow = _attachmentWindows.GetOrAdd(globalKey, _ => new AttachmentWindow());

                lock (userWindow)
                {
                    userWindow.Prune(now, _config.DuplicateAttachment.WindowSeconds);
                    userWindow.Add(channelId, now);
                    if (userWindow.ChannelCount >= _config.DuplicateAttachment.ChannelLimit)
                    {
                        result = new AutomodResult(RuleDuplicateAttachment, _config.DuplicateAttachment.Action, $"Same file in {userWindow.ChannelCount} channels");
                        break;
                    }
                }

                lock (globalWindow)
                {
                    globalWindow.Prune(now, _config.DuplicateAttachment.WindowSeconds);
                    globalWindow.AddUser(userId, now);
                    if (globalWindow.UserCount >= _config.DuplicateAttachment.AccountLimit)
                    {
                        result = new AutomodResult(RuleDuplicateAttachment, _config.DuplicateAttachment.Action, $"Same file from {globalWindow.UserCount} accounts");
                        break;
                    }
                }
            }
        }

        if (result != null)
        {
            await LogActionAsync(db, userId, guildId, channelId, null, result, content, ct);
        }

        return result;
    }

    /// <summary>
    /// Check DM/friend request spam.
    /// </summary>
    public async Task<AutomodResult?> CheckDmAsync(
        long userId, long targetUserId, bool isFriendRequest,
        string? content, DateTime accountCreatedAt,
        SqlConnection db, CancellationToken ct)
    {
        await EnsureConfigAsync(db, ct);
        if (!_config.Enabled || !_config.DmSpam.Enabled) return null;

        var now = DateTime.UtcNow;
        var accountAge = now - accountCreatedAt;

        var window = _dmWindows.GetOrAdd(userId, _ => new DmWindow());

        lock (window)
        {
            window.Prune(now, _config.DmSpam.WindowSeconds);

            if (isFriendRequest)
            {
                window.AddFriendRequest(now);
                if (_config.DmSpam.FriendRequestLimit > 0 && window.FriendRequestCount >= _config.DmSpam.FriendRequestLimit)
                {
                    var result = new AutomodResult(RuleDmSpam, _config.DmSpam.Action, $"{window.FriendRequestCount} friend requests");
                    _ = LogActionAsync(db, userId, null, null, null, result, null, ct);
                    return result;
                }
            }
            else
            {
                window.AddDm(targetUserId, now);

                // Check new DM limit
                if (_config.DmSpam.OpenLimit > 0 && window.NewDmCount >= _config.DmSpam.OpenLimit)
                {
                    var result = new AutomodResult(RuleDmSpam, _config.DmSpam.Action, $"{window.NewDmCount} new DMs opened");
                    _ = LogActionAsync(db, userId, null, null, null, result, null, ct);
                    return result;
                }

                // Check same content limit
                if (_config.DmSpam.SameContentLimit > 0 && !string.IsNullOrEmpty(content) && content.Length >= _config.DmSpam.MinLength)
                {
                    var normalized = NormalizeContent(content);
                    var hash = ComputeContentHash(normalized);
                    var contentWindow = _contentWindows.GetOrAdd($"dm:{userId}:{hash}", _ => new ContentWindow());

                    lock (contentWindow)
                    {
                        contentWindow.Prune(now, _config.DmSpam.WindowSeconds);
                        contentWindow.AddUser(targetUserId, now);

                        if (contentWindow.UserCount >= _config.DmSpam.SameContentLimit)
                        {
                            var result = new AutomodResult(RuleDmSpam, _config.DmSpam.Action, $"Same DM sent to {contentWindow.UserCount} people");
                            _ = LogActionAsync(db, userId, null, null, null, result, content, ct);
                            return result;
                        }
                    }
                }

                // New account DM rate limit
                if (_config.DmSpam.NewAccountHours > 0 && accountAge.TotalHours < _config.DmSpam.NewAccountHours)
                {
                    var hourWindow = _dmWindows.GetOrAdd(userId, _ => new DmWindow());
                    lock (hourWindow)
                    {
                        hourWindow.PruneHour(now);
                        if (hourWindow.DmsThisHour >= _config.DmSpam.NewAccountDmsPerHour)
                        {
                            var result = new AutomodResult(RuleDmSpam, _config.DmSpam.Action, $"New account sent {hourWindow.DmsThisHour} DMs in one hour");
                            _ = LogActionAsync(db, userId, null, null, null, result, null, ct);
                            return result;
                        }
                    }
                }
            }
        }

        return null;
    }

    // ========================================================================
    // Helpers
    // ========================================================================

    private async Task EnsureConfigAsync(SqlConnection db, CancellationToken ct)
    {
        if ((DateTime.UtcNow - _configLoaded).TotalMinutes < 5) return;

        try
        {
            await using var cmd = db.CreateCommand();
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
            await using var cmd = db.CreateCommand();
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
        public FloodConfig Flood { get; set; } = new();
        public DuplicateConfig Duplicate { get; set; } = new();
        public LinkSpamConfig LinkSpam { get; set; } = new();
        public MentionSpamConfig MentionSpam { get; set; } = new();
        public EveryoneSpamConfig EveryoneSpam { get; set; } = new();
        public NewAccountBurstConfig NewAccountBurst { get; set; } = new();
        public DuplicateAttachmentConfig DuplicateAttachment { get; set; } = new();
        public DmSpamConfig DmSpam { get; set; } = new();

        public static AutomodConfig Default => new();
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
    }
}
