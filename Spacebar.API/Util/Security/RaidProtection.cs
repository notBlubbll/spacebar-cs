// SPDX-License-Identifier: AGPL-3.0-or-later
// Raid protection for join raids and DM raids.
// Ported from discord-oss automod raid detection.
using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

/// <summary>
/// Raid protection with automatic detection and response:
/// - Join raid: 15 joins in 120s → pause invites 60min
/// - DM raid: 10 DMs in 300s → pause DMs 60min
/// - Auto-resume after timeout
/// </summary>
public sealed class RaidProtection
{
    public const string TypeJoinRaid = "join_raid";
    public const string TypeDmRaid = "dm_raid";
    public const string TypeMentionRaid = "mention_raid";
    public const string TypeSpamWave = "spam_wave";

    public const string StatusActive = "active";
    public const string StatusResolved = "resolved";
    public const string StatusDismissed = "dismissed";

    private readonly SpacebarDatabase _database;
    private readonly SpacebarSnowflake _snowflakes;
    private readonly SpacebarEvents _events;
    private readonly ILogger<RaidProtection> _logger;

    // Per-guild tracking
    private readonly ConcurrentDictionary<long, GuildRaidState> _guildStates = new();
    // safety.ts joinRates: a decaying count of recent joins per guild, used to scale the threshold.
    private readonly ConcurrentDictionary<long, (double Score, long At)> _joinRates = new();
    private const long JoinRateMemoryMs = 6 * 60 * 60 * 1000;
    private const double UsualJoinHeadroom = 3;
    private const double MemberSharePerWindow = 0.005;

    // Configuration (can be overridden from DB)
    private RaidConfig _config = RaidConfig.Default;
    private DateTime _configLoaded = DateTime.MinValue;

    public RaidProtection(SpacebarDatabase database, SpacebarSnowflake snowflakes, SpacebarEvents events, ILogger<RaidProtection> logger)
    {
        _database = database;
        _snowflakes = snowflakes;
        _events = events;
        _logger = logger;
    }

    /// <summary>
    /// Track a guild join and check for join raids.
    /// </summary>
    public async Task<RaidCheckResult> OnGuildJoinAsync(long guildId, long userId, DateTime accountCreatedAt, SqlConnection db, CancellationToken ct, string? inviteCode = null, SqlTransaction? transaction = null)
    {
        await EnsureConfigAsync(db, ct, transaction);

        var now = DateTime.UtcNow;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var state = _guildStates.GetOrAdd(guildId, _ => new GuildRaidState());
        var memberCount = 0;
        try
        {
            await using var memberCmd = SqlScope.Command(db);
            if (transaction is not null) memberCmd.Transaction = transaction;
            memberCmd.CommandText = "SELECT ISNULL(member_count, 0) FROM dbo.guilds WHERE id = @g";
            memberCmd.Parameters.AddWithValue("@g", guildId);
            if (await memberCmd.ExecuteScalarAsync(ct) is { } count) memberCount = Convert.ToInt32(count);
        }
        catch (InvalidOperationException)
        {
            // The join route owns this connection's transaction and did not hand it over; the
            // threshold still applies with the member-share term at zero.
        }

        // Check if invites are currently paused
        if (state.InvitesPausedUntil.HasValue && now < state.InvitesPausedUntil.Value)
        {
            return new RaidCheckResult(false, true, state.InvitesPausedUntil.Value);
        }

        // The incident log is awaited on the caller's shared connection/transaction, and an
        // await cannot appear inside a lock; capture what to log here and write it after the lock.
        List<long>? raidJoined = null;
        string? raidReason = null;
        DateTime raidUntil = default;

        lock (state)
        {
            // Prune old joins
            var joinCutoff = now.AddSeconds(-_config.JoinWindowSeconds);
            state.RecentJoins.RemoveAll(j => j.Time < joinCutoff);
            state.RecentInvites.RemoveAll(j => j.Time < joinCutoff);

            // Add this join
            var isNewAccount = (now - accountCreatedAt).TotalHours < _config.NewAccountHours;
            state.RecentJoins.Add((userId, now, isNewAccount));
            if (inviteCode is not null) state.RecentInvites.Add((inviteCode, now));

            // Check thresholds. safety.ts recordGuildJoin scales each one by joinThresholdScale so a
            // busy guild is not raided by its usual traffic and a large guild tolerates more joins.
            var totalJoins = state.RecentJoins.Count;
            var newAccountJoins = state.RecentJoins.Count(j => j.IsNew);
            // safety.ts recordGuildJoin also counts joins through one invite code.
            var inviteJoins = inviteCode is null ? 0 : state.RecentInvites.Count(j => j.Invite == inviteCode);
            var scale = JoinThresholdScale(guildId, nowMs, (long)_config.JoinWindowSeconds * 1000, memberCount, _config.JoinThreshold);

            bool isRaid = false;
            string? reason = null;
            bool Reached(int count, int threshold) => threshold > 0 && count >= (int)Math.Ceiling(threshold * scale);

            if (Reached(totalJoins, _config.JoinThreshold))
            {
                isRaid = true;
                reason = $"{totalJoins} joins in {_config.JoinWindowSeconds}s (threshold {Math.Ceiling(_config.JoinThreshold * scale):0.##})";
            }
            else if (Reached(newAccountJoins, _config.NewAccountJoinThreshold))
            {
                isRaid = true;
                reason = $"{newAccountJoins} new account joins in {_config.JoinWindowSeconds}s";
            }
            else if (Reached(inviteJoins, _config.InviteJoinThreshold))
            {
                isRaid = true;
                reason = $"{inviteJoins} joins through invite {inviteCode} in {_config.JoinWindowSeconds}s";
            }

            if (isRaid && _config.PauseInvitesMinutes > 0)
            {
                state.InvitesPausedUntil = now.AddMinutes(_config.PauseInvitesMinutes);
                // Capture the joins that tripped it before clearing the window.
                raidJoined = state.RecentJoins.Select(j => j.UserId).ToList();
                raidReason = reason;
                raidUntil = state.InvitesPausedUntil.Value;
                state.RecentJoins.Clear();
                state.RecentInvites.Clear();
            }
        }

        if (raidJoined is not null)
        {
            // Awaited: the caller shares this connection (and transaction) with the join, so a
            // fire-and-forget task must not run a second command on it concurrently.
            await LogRaidIncidentAsync(db, guildId, TypeJoinRaid, raidJoined, raidReason!, raidUntil, ct, transaction);

            _events.PublishToGuild(guildId, "GUILD_RAID_ALERT", new
            {
                guild_id = guildId.ToString(),
                raid_type = TypeJoinRaid,
                invites_paused_until = raidUntil.ToString("O"),
                reason = raidReason
            });

            _logger.LogWarning("Join raid detected in guild {GuildId}: {Reason}. Invites paused until {Until}",
                guildId, raidReason, raidUntil);

            return new RaidCheckResult(true, true, raidUntil);
        }

        return new RaidCheckResult(false, false, null);
    }

    /// <summary>
    /// Track DM activity in a guild context and check for DM raids.
    /// </summary>
    public async Task<RaidCheckResult> OnDmSentAsync(long guildId, long senderUserId, long recipientUserId, SqlConnection db, CancellationToken ct)
    {
        await EnsureConfigAsync(db, ct);
        if (_config.DmRaidThreshold <= 0) return new RaidCheckResult(false, false, null);

        var now = DateTime.UtcNow;
        var state = _guildStates.GetOrAdd(guildId, _ => new GuildRaidState());

        // Check if DMs are currently paused
        if (state.DmsPausedUntil.HasValue && now < state.DmsPausedUntil.Value)
        {
            return new RaidCheckResult(false, true, state.DmsPausedUntil.Value);
        }

        List<long>? raidUsers = null;
        string? raidReason = null;
        DateTime raidUntil = default;

        lock (state)
        {
            // Prune old DMs
            var dmCutoff = now.AddSeconds(-_config.DmWindowSeconds);
            state.RecentDms.RemoveAll(d => d.Time < dmCutoff);

            // Add this DM (track unique senders)
            if (!state.RecentDms.Any(d => d.UserId == senderUserId))
            {
                state.RecentDms.Add((senderUserId, now));
            }

            var uniqueSenders = state.RecentDms.Count;

            if (uniqueSenders >= _config.DmRaidThreshold && _config.PauseDmsMinutes > 0)
            {
                state.DmsPausedUntil = now.AddMinutes(_config.PauseDmsMinutes);
                raidUsers = state.RecentDms.Select(d => d.UserId).ToList();
                state.RecentDms.Clear();

                raidReason = $"{uniqueSenders} members starting DMs in {_config.DmWindowSeconds}s";
                raidUntil = state.DmsPausedUntil.Value;
            }
        }

        if (raidUsers is not null)
        {
            // discord-oss safety.ts recordGuildMemberDm: the sender's member row gets a 24h
            // unusual_dm_activity_until before the incident is flagged.
            await using (var flag = SqlScope.Command(db))
            {
                flag.CommandText = "UPDATE dbo.members SET unusual_dm_activity_until=DATEADD(day,1,SYSUTCDATETIME()) WHERE guild_id=@g AND id=@u;";
                flag.Parameters.AddWithValue("@g", guildId);
                flag.Parameters.AddWithValue("@u", senderUserId);
                await flag.ExecuteNonQueryAsync(ct);
            }
            // Awaited for the same shared-connection reason as the join raid.
            await LogRaidIncidentAsync(db, guildId, TypeDmRaid, raidUsers, raidReason!, raidUntil, ct);

            _events.PublishToGuild(guildId, "GUILD_RAID_ALERT", new
            {
                guild_id = guildId.ToString(),
                raid_type = TypeDmRaid,
                dms_paused_until = raidUntil.ToString("O"),
                reason = raidReason
            });

            _logger.LogWarning("DM raid detected in guild {GuildId}: {Reason}. DMs paused until {Until}",
                guildId, raidReason, raidUntil);

            return new RaidCheckResult(true, true, raidUntil);
        }

        return new RaidCheckResult(false, false, null);
    }

    /// <summary>
    /// Track mention spam and raise a mention raid. discord-oss safety.ts recordMentionSpam:
    /// distinct accounts in the window, then AUTO_MODERATION_MENTION_RAID_DETECTION.
    /// </summary>
    public async Task<bool> OnMentionSpamAsync(long guildId, long userId, SqlConnection db, CancellationToken ct)
    {
        await EnsureConfigAsync(db, ct);
        if (_config.MentionRaidThreshold <= 0) return false;
        var now = DateTime.UtcNow;
        var state = _guildStates.GetOrAdd(guildId, _ => new GuildRaidState());
        bool raised = false; List<long> users = []; DateTime until = default;
        lock (state)
        {
            if (state.MentionRaidUntil.HasValue && now < state.MentionRaidUntil.Value) return true;
            var cutoff = now.AddSeconds(-_config.MentionWindowSeconds);
            state.RecentMentions.RemoveAll(m => m.Time < cutoff);
            state.RecentMentions.Add((userId, now));
            users = state.RecentMentions.Select(m => m.UserId).Distinct().ToList();
            if (users.Count >= _config.MentionRaidThreshold)
            {
                state.MentionRaidUntil = now.AddMinutes(60);
                until = state.MentionRaidUntil.Value;
                state.RecentMentions.Clear();
                raised = true;
            }
        }
        if (!raised) return false;
        await LogRaidIncidentAsync(db, guildId, TypeMentionRaid, users, $"{users.Count} accounts sent mention spam", until, ct);
        _events.PublishToGuild(guildId, "AUTO_MODERATION_MENTION_RAID_DETECTION", new
        {
            guild_id = guildId.ToString(),
            decision_id = _snowflakes.Next().ToString(),
            suspicious_mention_activity_until = until.ToString("O"),
        });
        _logger.LogWarning("Mention raid detected in guild {GuildId}: {Count} accounts", guildId, users.Count);
        return true;
    }

    /// <summary>
    /// Check if invites are paused for a guild.
    /// </summary>
    public bool AreInvitesPaused(long guildId)
    {
        if (!_guildStates.TryGetValue(guildId, out var state)) return false;
        return state.InvitesPausedUntil.HasValue && DateTime.UtcNow < state.InvitesPausedUntil.Value;
    }

    /// <summary>
    /// The persisted half of the invitation pause. The join path calls this (or
    /// <see cref="AreInvitesPaused"/>) before accepting an invite; after a restart the in-memory
    /// map is empty but dbo.guild_raid_state still holds the pause.
    /// </summary>
    public async Task<bool> AreInvitesPausedAsync(long guildId, SqlConnection db, CancellationToken ct)
    {
        if (AreInvitesPaused(guildId)) return true;
        await using var cmd = SqlScope.Command(db);
        cmd.CommandText = "SELECT 1 FROM dbo.guild_raid_state WHERE guild_id = @g AND invites_paused_until IS NOT NULL AND invites_paused_until > SYSUTCDATETIME();";
        cmd.Parameters.AddWithValue("@g", guildId);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    /// <summary>Pause invitations for a guild (manual or automatic) and publish the alert.</summary>
    public void PauseInvites(long guildId, DateTime until)
    {
        var state = _guildStates.GetOrAdd(guildId, _ => new GuildRaidState());
        lock (state) state.InvitesPausedUntil = until;
        _events.PublishToGuild(guildId, "GUILD_RAID_ALERT", new
        {
            guild_id = guildId.ToString(),
            raid_type = TypeJoinRaid,
            invites_paused_until = until.ToString("O"),
        });
    }

    /// <summary>Replace the active raid configuration (admin settings PATCH or a contract seed).</summary>
    public void ApplyConfig(RaidConfig config)
    {
        _config = config ?? RaidConfig.Default;
        _configLoaded = DateTime.UtcNow;
    }

    public RaidConfig Config => _config;

    /// <summary>
    /// safety.ts joinThresholdScale, exposed for callers and contracts that want the scale alone.
    /// The usual join rate decays exponentially with a six-hour memory; the result is never below 1.
    /// </summary>
    public double JoinThresholdScale(long guildId, long now, long windowMs, int memberCount, int joinThreshold)
    {
        _joinRates.TryGetValue(guildId, out var previous);
        var decayed = previous.Score * Math.Exp(-(double)(now - previous.At) / JoinRateMemoryMs);
        _joinRates[guildId] = (decayed + 1, now);
        return ScaleFromDecayed(decayed, windowMs, memberCount, joinThreshold);
    }

    /// <summary>Pure half of joinThresholdScale, for a seeded history.</summary>
    public static double ComputeJoinThresholdScale(double previousScore, long previousAt, long now, long windowMs, int memberCount, int joinThreshold) =>
        ScaleFromDecayed(previousScore * Math.Exp(-(double)(now - previousAt) / JoinRateMemoryMs), windowMs, memberCount, joinThreshold);

    private static double ScaleFromDecayed(double decayed, long windowMs, int memberCount, int joinThreshold)
    {
        if (joinThreshold <= 0) return 1;
        var usualPerWindow = decayed * windowMs / JoinRateMemoryMs;
        return Math.Max(1, Math.Max(UsualJoinHeadroom * usualPerWindow / joinThreshold,
            memberCount * MemberSharePerWindow / joinThreshold));
    }

    /// <summary>
    /// Check if DMs are paused for a guild.
    /// </summary>
    public bool AreDmsPaused(long guildId)
    {
        if (!_guildStates.TryGetValue(guildId, out var state)) return false;
        return state.DmsPausedUntil.HasValue && DateTime.UtcNow < state.DmsPausedUntil.Value;
    }

    /// <summary>
    /// Manually resume invites for a guild (e.g., by guild owner).
    /// </summary>
    public void ResumeInvites(long guildId)
    {
        if (_guildStates.TryGetValue(guildId, out var state))
        {
            lock (state) { state.InvitesPausedUntil = null; }
            _events.PublishToGuild(guildId, "GUILD_RAID_ALERT_CLEARED", new { guild_id = guildId.ToString(), cleared = "invites" });
        }
    }

    /// <summary>
    /// Manually resume DMs for a guild.
    /// </summary>
    public void ResumeDms(long guildId)
    {
        if (_guildStates.TryGetValue(guildId, out var state))
        {
            lock (state) { state.DmsPausedUntil = null; }
            _events.PublishToGuild(guildId, "GUILD_RAID_ALERT_CLEARED", new { guild_id = guildId.ToString(), cleared = "dms" });
        }
    }

    /// <summary>
    /// Get current raid state for a guild.
    /// </summary>
    public GuildRaidStatus GetGuildStatus(long guildId)
    {
        var now = DateTime.UtcNow;
        if (!_guildStates.TryGetValue(guildId, out var state))
        {
            return new GuildRaidStatus(false, false, null, null);
        }

        return new GuildRaidStatus(
            state.InvitesPausedUntil.HasValue && now < state.InvitesPausedUntil.Value,
            state.DmsPausedUntil.HasValue && now < state.DmsPausedUntil.Value,
            state.InvitesPausedUntil,
            state.DmsPausedUntil
        );
    }

    /// <summary>
    /// Clean up expired state periodically.
    /// </summary>
    public void CleanupExpiredState()
    {
        var now = DateTime.UtcNow;
        var expiredThreshold = now.AddHours(-2);

        var toRemove = new List<long>();
        foreach (var (guildId, state) in _guildStates)
        {
            lock (state)
            {
                // Clear expired pauses
                if (state.InvitesPausedUntil.HasValue && now > state.InvitesPausedUntil.Value)
                {
                    state.InvitesPausedUntil = null;
                    _events.PublishToGuild(guildId, "GUILD_RAID_ALERT_CLEARED", new { guild_id = guildId.ToString(), cleared = "invites" });
                }

                if (state.DmsPausedUntil.HasValue && now > state.DmsPausedUntil.Value)
                {
                    state.DmsPausedUntil = null;
                    _events.PublishToGuild(guildId, "GUILD_RAID_ALERT_CLEARED", new { guild_id = guildId.ToString(), cleared = "dms" });
                }

                // Remove guild from tracking if no recent activity and no active pauses
                if (!state.InvitesPausedUntil.HasValue && !state.DmsPausedUntil.HasValue &&
                    state.RecentJoins.Count == 0 && state.RecentDms.Count == 0)
                {
                    if (state.LastActivity < expiredThreshold)
                        toRemove.Add(guildId);
                }
            }
        }

        foreach (var guildId in toRemove)
        {
            _guildStates.TryRemove(guildId, out _);
        }
    }

    // ========================================================================
    // Private Helpers
    // ========================================================================

    private async Task EnsureConfigAsync(SqlConnection db, CancellationToken ct, SqlTransaction? transaction = null)
    {
        if ((DateTime.UtcNow - _configLoaded).TotalMinutes < 5) return;

        try
        {
            await using var cmd = SqlScope.Command(db);
            if (transaction is not null) cmd.Transaction = transaction;
            cmd.CommandText = "SELECT settings FROM dbo.instance_automod_config WHERE id = 1";
            var json = await cmd.ExecuteScalarAsync(ct) as string;

            if (!string.IsNullOrEmpty(json))
            {
                var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("raids", out var raids))
                {
                    _config = JsonSerializer.Deserialize<RaidConfig>(raids.GetRawText()) ?? RaidConfig.Default;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load raid protection config, using defaults");
        }

        _configLoaded = DateTime.UtcNow;
    }

    private async Task LogRaidIncidentAsync(SqlConnection db, long guildId, string type, List<long> affectedUsers, string reason, DateTime pausedUntil, CancellationToken ct, SqlTransaction? transaction = null)
    {
        try
        {
            var id = _snowflakes.Next();
            var usersJson = JsonSerializer.Serialize(affectedUsers.Select(u => u.ToString()));
            var metadata = JsonSerializer.Serialize(new { reason, paused_until = pausedUntil.ToString("O") });

            await using var cmd = SqlScope.Command(db);
            if (transaction is not null) cmd.Transaction = transaction;
            // Legacy columns (type/affected_users/metadata/paused_until), the upstream
            // RaidIncident columns added by 0047 (last_event_at/event_count/details/
            // actions/...) and the upstream kind/user_ids columns (Sql/0074, ADM-12)
            // are written together so both projections read the same incident.
            cmd.CommandText = """
                INSERT INTO dbo.raid_incidents
                    (id, guild_id, type, status, started_at, last_event_at, paused_until, affected_users, metadata,
                     event_count, deleted_messages, invite_code, details, actions, kind, user_ids)
                VALUES
                    (@id, @guildId, @type, @status, SYSUTCDATETIME(), SYSUTCDATETIME(), @pausedUntil, @users, @metadata,
                     @eventCount, 0, NULL, @metadata, N'[]', @type, @users)
            """;
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@guildId", guildId);
            cmd.Parameters.AddWithValue("@type", type);
            cmd.Parameters.AddWithValue("@status", StatusActive);
            cmd.Parameters.AddWithValue("@pausedUntil", pausedUntil);
            cmd.Parameters.AddWithValue("@users", usersJson);
            cmd.Parameters.AddWithValue("@metadata", metadata);
            cmd.Parameters.AddWithValue("@eventCount", affectedUsers.Count);
            await cmd.ExecuteNonQueryAsync(ct);

            // dbo.raid_events: one row per account in the incident. Upstream keeps this inside
            // RaidIncident.users; the native table is the per-event log the admin surface reads.
            foreach (var affected in affectedUsers)
            {
                await using var eventCmd = SqlScope.Command(db);
                if (transaction is not null) eventCmd.Transaction = transaction;
                eventCmd.CommandText = "INSERT INTO dbo.raid_events (id, incident_id, user_id, event_type) VALUES (@id, @incident, @user, @type);";
                eventCmd.Parameters.AddWithValue("@id", _snowflakes.Next());
                eventCmd.Parameters.AddWithValue("@incident", id);
                eventCmd.Parameters.AddWithValue("@user", affected);
                eventCmd.Parameters.AddWithValue("@type", type);
                await eventCmd.ExecuteNonQueryAsync(ct);
            }

            // Also update guild_raid_state
            await using var stateCmd = SqlScope.Command(db);
            if (transaction is not null) stateCmd.Transaction = transaction;
            stateCmd.CommandText = """
                MERGE dbo.guild_raid_state AS target
                USING (SELECT @guildId AS guild_id) AS source
                ON target.guild_id = source.guild_id
                WHEN MATCHED THEN
                    UPDATE SET invites_paused_until = CASE WHEN @type = 'join_raid' THEN @pausedUntil ELSE invites_paused_until END,
                               dms_paused_until = CASE WHEN @type = 'dm_raid' THEN @pausedUntil ELSE dms_paused_until END
                WHEN NOT MATCHED THEN
                    INSERT (guild_id, invites_paused_until, dms_paused_until)
                    VALUES (@guildId,
                            CASE WHEN @type = 'join_raid' THEN @pausedUntil ELSE NULL END,
                            CASE WHEN @type = 'dm_raid' THEN @pausedUntil ELSE NULL END);
            """;
            stateCmd.Parameters.AddWithValue("@guildId", guildId);
            stateCmd.Parameters.AddWithValue("@type", type);
            stateCmd.Parameters.AddWithValue("@pausedUntil", pausedUntil);
            await stateCmd.ExecuteNonQueryAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to log raid incident for guild {GuildId}", guildId);
        }
    }

    // ========================================================================
    // State Classes
    // ========================================================================

    private sealed class GuildRaidState
    {
        public DateTime? InvitesPausedUntil { get; set; }
        public DateTime? DmsPausedUntil { get; set; }
        public List<(long UserId, DateTime Time, bool IsNew)> RecentJoins { get; } = new();
        public List<(string Invite, DateTime Time)> RecentInvites { get; } = new();
        public List<(long UserId, DateTime Time)> RecentDms { get; } = new();
        public List<(long UserId, DateTime Time)> RecentMentions { get; } = new();
        public DateTime? MentionRaidUntil { get; set; }
        public DateTime LastActivity { get; set; } = DateTime.UtcNow;
    }

    // ========================================================================
    // Result and Config Classes
    // ========================================================================

    public sealed record RaidCheckResult(bool IsRaid, bool IsPaused, DateTime? PausedUntil);

    public sealed record GuildRaidStatus(bool InvitesPaused, bool DmsPaused, DateTime? InvitesPausedUntil, DateTime? DmsPausedUntil);

    public sealed class RaidConfig
    {
        // Join raid settings
        public int JoinThreshold { get; set; } = 15;
        public int JoinWindowSeconds { get; set; } = 120;
        public int NewAccountJoinThreshold { get; set; } = 10;
        public int NewAccountHours { get; set; } = 24;
        public int InviteJoinThreshold { get; set; } = 20;
        public int PauseInvitesMinutes { get; set; } = 60;

        // DM raid settings
        public int DmRaidThreshold { get; set; } = 10;
        public int DmWindowSeconds { get; set; } = 300;
        public int PauseDmsMinutes { get; set; } = 60;

        // Mention raid settings
        public int MentionRaidThreshold { get; set; } = 5;
        public int MentionWindowSeconds { get; set; } = 300;

        public static RaidConfig Default => new();
    }
}

/// <summary>
/// Background service to periodically clean up expired raid states.
/// </summary>
public sealed class RaidProtectionCleanupService : BackgroundService
{
    private readonly RaidProtection _raidProtection;
    private readonly ILogger<RaidProtectionCleanupService> _logger;

    public RaidProtectionCleanupService(RaidProtection raidProtection, ILogger<RaidProtectionCleanupService> logger)
    {
        _raidProtection = raidProtection;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
                _raidProtection.CleanupExpiredState();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in raid protection cleanup");
            }
        }
    }
}

/// <summary>
/// Creates a command on a caller-owned connection and carries over the transaction the
/// connection is already enlisted in. ADO.NET does not expose the current transaction, so the
/// private field is located once per connection type. Without it a command on a request
/// connection with a pending local transaction throws before it reaches SQL Server.
/// </summary>
internal static class SqlScope
{
    private static readonly ConcurrentDictionary<Type, MemberInfo[]> CandidateMembers = new();

    public static SqlCommand Command(SqlConnection db)
    {
        var command = db.CreateCommand();
        if (Transaction(db) is { } transaction) command.Transaction = transaction;
        return command;
    }

    /// <summary>
    /// The local transaction the connection is enlisted in, if any. ADO.NET keeps it private, so
    /// the direct members are inspected first and, when the connection stores it on an inner
    /// object, a shallow breadth-first walk finds it. Returns null outside a transaction.
    /// </summary>
    public static SqlTransaction? Transaction(SqlConnection db)
    {
        if (Direct(db) is { } direct) return direct;
        var queue = new Queue<(object Value, int Depth)>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        queue.Enqueue((db, 0));
        while (queue.Count != 0)
        {
            var (value, depth) = queue.Dequeue();
            if (!seen.Add(value)) continue;
            foreach (var field in Fields(value.GetType()))
            {
                object? child;
                try { child = field.GetValue(value); }
                catch { continue; }
                if (child is SqlTransaction transaction && transaction.Connection != null) return transaction;
                if (child == null || depth >= 3 || !field.FieldType.IsClass || field.FieldType == typeof(string) ||
                    typeof(System.Collections.IEnumerable).IsAssignableFrom(field.FieldType)) continue;
                queue.Enqueue((child, depth + 1));
            }
        }
        return null;
    }

    private static SqlTransaction? Direct(SqlConnection db)
    {
        foreach (var member in Members(db.GetType()))
        {
            object? value = member is FieldInfo field ? field.GetValue(db) : ((PropertyInfo)member).GetValue(db);
            if (value is SqlTransaction transaction && transaction.Connection != null) return transaction;
        }
        return null;
    }

    private static MemberInfo[] Members(Type type) => CandidateMembers.GetOrAdd(type, _ =>
    {
        var found = new List<MemberInfo>();
        for (var current = type; current != null; current = current.BaseType)
        {
            found.AddRange(current.GetFields(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
                .Where(field => typeof(System.Data.Common.DbTransaction).IsAssignableFrom(field.FieldType)));
            found.AddRange(current.GetProperties(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
                .Where(property => property.GetIndexParameters().Length == 0 &&
                    typeof(System.Data.Common.DbTransaction).IsAssignableFrom(property.PropertyType)));
        }
        return found.ToArray();
    });

    private static FieldInfo[] Fields(Type type) =>
        type.GetFields(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
}
