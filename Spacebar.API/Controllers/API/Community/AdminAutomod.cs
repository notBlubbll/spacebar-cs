// SPDX-License-Identifier: AGPL-3.0-or-later
// Admin API: automod admin, reports admin and IP bans.
// Scope note (see .opencode-findings/admin-automod-implementation.md for the full
// rationale): upstream discord-oss backs this surface with a live-reloaded `Config`
// object (slurs/word-lists/signup-scoring/explicit-content-hash-matching/etc.) that
// has no equivalent engine anywhere in this port. This file instead manages and
// observes the automod/raid engines we DO have -- Security/InstanceAutomod.cs (8 spam
// rules) and Security/RaidProtection.cs (join/DM raid detection), both read-only here
// -- by reading/writing the exact same dbo.instance_automod_config row and reusing
// their own public config types (InstanceAutomod.AutomodConfig, RaidProtection.RaidConfig)
// for byte-for-byte compatibility with what those engines parse. ip-caps/ips read
// dbo.sessions.last_seen_ip, which new sessions store as an iph1_ HMAC (Security/IpIdentity).
// Listings show IpIdentity.Fingerprint for a hash and keep a legacy plaintext address visible.
// dbo.instance_bans still stores whichever form was inserted; auth matches both.
// "Reports"/"appeals"/"automod_user_state" are new tables
// (Database/0016_admin_automod.sql) this surface owns outright, since nothing else in
// the port produces or consumes report/appeal/suspension-state rows yet.
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static class AdminAutomod
{
    public static void MapAdminAutomod(this WebApplication app)
    {
        var automod = app.MapGroup("/api/admin/automod").AddEndpointFilter(InstanceEndpoints.RequireSession);
        var reports = app.MapGroup("/api/admin/reports").AddEndpointFilter(InstanceEndpoints.RequireSession);
        var ips = app.MapGroup("/api/admin/ips").AddEndpointFilter(InstanceEndpoints.RequireSession);

        automod.MapGet("/", GetOverview).AddEndpointFilter(RequireViewModeration);
        automod.MapPatch("/settings", PatchSettings).AddEndpointFilter(RequireManageUsers);
        automod.MapGet("/stats", GetStats).AddEndpointFilter(RequireViewModeration);
        automod.MapPost("/test", PostTest).AddEndpointFilter(RequireViewModeration);
        automod.MapGet("/scam-list", GetScamList).AddEndpointFilter(RequireViewModeration);
        automod.MapPost("/scam-list", PostScamListRefresh).AddEndpointFilter(RequireManageUsers);
        automod.MapGet("/quarantine", GetQuarantine).AddEndpointFilter(RequireViewModeration);
        automod.MapPost("/quarantine", PostQuarantineClear).AddEndpointFilter(RequireModerateUsers);
        automod.MapGet("/names", GetNames).AddEndpointFilter(RequireViewModeration);
        automod.MapPost("/names/disable", PostNamesDisable).AddEndpointFilter(RequireModerateUsers);
        automod.MapGet("/join-requests", GetJoinRequests).AddEndpointFilter(RequireViewModeration);
        automod.MapPost("/join-requests", PostJoinRequests).AddEndpointFilter(RequireModerateUsers);
        automod.MapGet("/ip-caps", GetIpCaps).AddEndpointFilter(RequireViewUsers);
        automod.MapGet("/raids", GetRaids).AddEndpointFilter(RequireViewModeration);
        automod.MapGet("/raids/{incidentId:long}", GetRaidIncident).AddEndpointFilter(RequireViewModeration);
        automod.MapPost("/raids/{incidentId:long}/action", PostRaidAction).AddEndpointFilter(RequireModerateUsers);
        automod.MapPost("/raids/{incidentId:long}/end", PostRaidEnd).AddEndpointFilter(RequireModerateUsers);
        automod.MapGet("/rules", GetRules).AddEndpointFilter(RequireViewModeration);
        automod.MapPatch("/rules/{ruleKey}", PatchRule).AddEndpointFilter(RequireManageUsers);
        automod.MapGet("/actions", GetActions).AddEndpointFilter(RequireViewModeration);
        automod.MapPost("/actions/{actionId:long}/confirm", PostActionConfirm).AddEndpointFilter(RequireModerateUsers);
        automod.MapPost("/actions/{actionId:long}/reverse", PostActionReverse).AddEndpointFilter(RequireModerateUsers);
        automod.MapGet("/appeals", GetAppeals).AddEndpointFilter(RequireViewModeration);
        automod.MapPost("/appeals/{appealId:long}", PostAppealDecision).AddEndpointFilter(RequireModerateUsers);

        reports.MapGet("/", GetReports).AddEndpointFilter(RequireViewModeration);
        reports.MapGet("/{reportId:long}", GetReport).AddEndpointFilter(RequireViewModeration);
        reports.MapPatch("/{reportId:long}", PatchReport).AddEndpointFilter(RequireModerateUsers);
        reports.MapPost("/{reportId:long}/violation", PostReportViolation).AddEndpointFilter(RequireModerateUsers);

        ips.MapGet("/", GetIps).AddEndpointFilter(RequireViewUsers);
        ips.MapGet("/bans", GetIpBans).AddEndpointFilter(RequireViewModeration);
        ips.MapPost("/bans", PostIpBan).AddEndpointFilter(RequireModerateUsers);
        ips.MapDelete("/bans/{banId:long}", DeleteIpBan).AddEndpointFilter(RequireModerateUsers);
        ips.MapPost("/bans/lift", PostIpBansLift).AddEndpointFilter(RequireModerateUsers);
    }

    // ========================================================================
    // Rights (instance-wide `users.rights` bitfield, not a guild permission bitfield).
    // Bit numbers follow discord-oss's own src/util/util/Rights.ts (OPERATOR=0,
    // MANAGE_USERS=7) where this port already agrees with upstream elsewhere
    // (Accounts/Lifecycle/AccountLifecycle.cs's `manageUsersOrOperator`); VIEW_USERS/
    // MODERATE_USERS/VIEW_MODERATION reuse upstream's own bit numbers (51/52/53) since
    // nothing else in this port claims them yet. Pre-existing admin files in this repo
    // (Admin/StaffEndpoints.cs bit 46, Protocol/BadgeEndpoints.cs bit 23) chose other
    // numbers for MANAGE_STAFF/MANAGE_USERS respectively before this file existed;
    // that mismatch is pre-existing and out of this slice's scope to reconcile.
    // ========================================================================
    private const long OperatorRight = 1L << 0;
    private const long ManageMessagesRight = 1L << 3;
    private const long ManageUsersRight = 1L << 7;
    private const long ViewUsersRight = 1L << 51;
    private const long ModerateUsersRight = 1L << 52;
    private const long ViewModerationRight = 1L << 53;

    private readonly record struct StaffGrant(long Effective, int? Position, bool Operator);

    // Raw users.rights OR'd with staff-role rights. A role cannot grant the operator bit
    // (upstream roleRightsOf strips it). Position is the highest assigned staff role.
    // EF twin of the raw users/staff-role join. A transient context shares the caller's
    // connection (EfCommunityReads.Bound) and is read-only, matching the original probe.
    private static async Task<StaffGrant> StaffGrantAsync(HttpContext http, long userId, CancellationToken ct)
    {
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        await using var ctx = EfCommunityReads.Bound(db);
        var raw = await ctx.Users.Where(u => u.Id == userId).Select(u => u.Rights).FirstOrDefaultAsync(ct);
        var roles = await (from m in ctx.StaffRoleMembers
                           join r in ctx.StaffRoles on m.RoleId equals r.Id
                           where m.UserId == userId
                           select new { r.Rights, r.Position }).ToListAsync(ct);
        long granted = 0;
        int? position = null;
        foreach (var role in roles)
        {
            granted |= role.Rights & ~OperatorRight;
            position = Math.Max(position ?? int.MinValue, role.Position);
        }
        return new(raw | granted, position, (raw & OperatorRight) != 0);
    }

    private static async ValueTask<object?> RequireRight(EndpointFilterInvocationContext context, EndpointFilterDelegate next, long right)
    {
        var http = context.HttpContext;
        var grant = await StaffGrantAsync(http, ClientCompatibility.UserId(http), http.RequestAborted);
        if ((grant.Effective & (right | OperatorRight)) == 0)
            return Results.Json(new { code = 50013, message = "Missing Permissions" }, statusCode: 403);
        return await next(context);
    }

    private static ValueTask<object?> RequireViewUsers(EndpointFilterInvocationContext c, EndpointFilterDelegate n) => RequireRight(c, n, ViewUsersRight);
    private static ValueTask<object?> RequireModerateUsers(EndpointFilterInvocationContext c, EndpointFilterDelegate n) => RequireRight(c, n, ModerateUsersRight);
    private static ValueTask<object?> RequireViewModeration(EndpointFilterInvocationContext c, EndpointFilterDelegate n) => RequireRight(c, n, ViewModerationRight);
    private static ValueTask<object?> RequireManageUsers(EndpointFilterInvocationContext c, EndpointFilterDelegate n) => RequireRight(c, n, ManageUsersRight);

    private static async Task<bool> CanManageMessages(HttpContext http, CancellationToken ct) =>
        ((await StaffGrantAsync(http, ClientCompatibility.UserId(http), ct)).Effective & (ManageMessagesRight | OperatorRight)) != 0;

    // Upstream canActOn: operator acts on anyone else; otherwise the actor's staff position
    // must be strictly above the target's (ordinary accounts rank as -1, unranked staff as 0).
    private static async Task<bool> CanActOnAsync(HttpContext http, long actorId, long targetId, CancellationToken ct)
    {
        if (actorId == targetId || !await EfAccountReads.UserExists(http, targetId, ct)) return false;
        var actor = await StaffGrantAsync(http, actorId, ct);
        if (actor.Operator) return true;
        var target = await StaffGrantAsync(http, targetId, ct);
        if (target.Operator) return false;
        var targetLevel = target.Position ?? -1;
        return (actor.Position ?? 0) > targetLevel;
    }

    private static long[] ParseIds(JsonElement body, string field)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty(field, out var arr) || arr.ValueKind != JsonValueKind.Array) return [];
        var ids = new List<long>();
        foreach (var item in arr.EnumerateArray())
        {
            var text = item.ValueKind == JsonValueKind.String ? item.GetString() : item.ValueKind == JsonValueKind.Number ? item.GetRawText() : null;
            if (text != null && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id)) ids.Add(id);
        }
        return [.. new HashSet<long>(ids)];
    }

    private static (string Placeholders, (string Name, object? Value)[] Params) InClause(string prefix, IReadOnlyList<long> ids)
    {
        var placeholders = string.Join(",", ids.Select((_, i) => $"@{prefix}{i}"));
        var pars = ids.Select((id, i) => ($"{prefix}{i}", (object?)id)).ToArray();
        return (placeholders, pars);
    }

    private static object? UserRef(long? id) => id is null ? null : new { id = AccountSql.Id(id.Value) };

    private static async Task<Dictionary<long, object>> UserSummariesAsync(SqlConnection db, IReadOnlyList<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        // EF twin of the SELECT ... WHERE id IN (...) projection (same column order/shape).
        await using var ctx = EfCommunityReads.Bound(db);
        var targets = ids.Distinct().ToArray();
        var rows = await ctx.Users.Where(u => targets.Contains(u.Id))
            .Select(u => new { u.Id, u.Username, u.Discriminator, u.Avatar, u.Disabled, u.CreatedAt })
            .ToListAsync(ct);
        return rows.ToDictionary(u => u.Id, u => (object)new
        {
            id = AccountSql.Id(u.Id),
            username = u.Username,
            discriminator = u.Discriminator,
            avatar = u.Avatar,
            disabled = u.Disabled,
            created_at = u.CreatedAt,
        });
    }

    // ========================================================================
    // Settings storage: dbo.instance_automod_config, single row (id = 1), shared
    // verbatim with Security/InstanceAutomod.cs and Security/RaidProtection.cs.
    // ========================================================================

    private static async Task<JsonObject> LoadSettingsAsync(SqlConnection db, CancellationToken ct)
    {
        // EF twin of the single-row settings read; the matching MERGE write below is
        // irreducible and stays raw T-SQL.
        await using var ctx = EfCommunityReads.Bound(db);
        var json = await ctx.InstanceAutomodConfigs.Where(c => c.Id == 1).Select(c => c.Settings).FirstOrDefaultAsync(ct);
        if (string.IsNullOrEmpty(json)) return new JsonObject();
        return JsonNode.Parse(json) as JsonObject ?? new JsonObject();
    }

    // The dashboard binds settings.spam.<rule> and one object per section; the stored JSON keeps the
    // engine's PascalCase sections. Map on read and fill sections the engine does not model with the
    // upstream defaults so the page renders before anything is saved.
    private static JsonObject AutomodUiSettings(JsonObject stored)
    {
        var cfg = ParseEngineConfig(stored);
        JsonObject Section(string key, JsonObject defaults)
        {
            if (stored[key] is JsonObject saved)
                foreach (var prop in saved) defaults[prop.Key] = prop.Value?.DeepClone();
            return defaults;
        }
        JsonObject Rule(bool enabled, string action, int exempt, params (string Key, int Value)[] fields)
        {
            var rule = new JsonObject { ["enabled"] = enabled, ["action"] = action, ["exemptAccountAgeDays"] = exempt };
            foreach (var (key, value) in fields) rule[key] = value;
            return rule;
        }
        JsonArray ArrayOf(string? key) => stored[key] is JsonArray saved ? (JsonArray)saved.DeepClone() : [];

        var spam = new JsonObject
        {
            ["everyone"] = Rule(cfg.EveryoneSpam.Enabled, cfg.EveryoneSpam.Action, cfg.ExemptAccountAgeDays,
                ("unpermittedLimit", cfg.EveryoneSpam.UnpermittedLimit), ("permittedLimit", cfg.EveryoneSpam.PermittedLimit), ("windowSeconds", cfg.EveryoneSpam.WindowSeconds)),
            ["mentions"] = Rule(cfg.MentionSpam.Enabled, cfg.MentionSpam.Action, cfg.ExemptAccountAgeDays,
                ("messageLimit", cfg.MentionSpam.MessageLimit), ("windowLimit", cfg.MentionSpam.WindowLimit), ("windowSeconds", cfg.MentionSpam.WindowSeconds)),
            ["flood"] = Rule(cfg.Flood.Enabled, cfg.Flood.Action, cfg.ExemptAccountAgeDays,
                ("messageLimit", cfg.Flood.MessageLimit), ("windowSeconds", cfg.Flood.WindowSeconds), ("channelLimit", cfg.Flood.ChannelLimit), ("channelWindowSeconds", cfg.Flood.ChannelWindowSeconds)),
            ["duplicates"] = Rule(cfg.Duplicate.Enabled, cfg.Duplicate.Action, cfg.ExemptAccountAgeDays,
                ("minLength", cfg.Duplicate.MinLength), ("channelLimit", cfg.Duplicate.ChannelLimit), ("accountLimit", cfg.Duplicate.AccountLimit), ("windowSeconds", cfg.Duplicate.WindowSeconds)),
            ["links"] = Rule(cfg.LinkSpam.Enabled, cfg.LinkSpam.Action, cfg.ExemptAccountAgeDays,
                ("inviteLimit", cfg.LinkSpam.InviteLimit), ("linkLimit", cfg.LinkSpam.LinkLimit), ("windowSeconds", cfg.LinkSpam.WindowSeconds)),
            ["burst"] = Rule(cfg.NewAccountBurst.Enabled, cfg.NewAccountBurst.Action, cfg.NewAccountBurst.AccountAgeDays,
                ("accountLimit", cfg.NewAccountBurst.AccountLimit), ("minLength", cfg.NewAccountBurst.MinLength), ("windowSeconds", cfg.NewAccountBurst.WindowSeconds)),
            ["attachments"] = Rule(cfg.DuplicateAttachment.Enabled, cfg.DuplicateAttachment.Action, cfg.ExemptAccountAgeDays,
                ("channelLimit", cfg.DuplicateAttachment.ChannelLimit), ("accountLimit", cfg.DuplicateAttachment.AccountLimit), ("minBytes", cfg.DuplicateAttachment.MinBytes), ("windowSeconds", cfg.DuplicateAttachment.WindowSeconds)),
            ["dms"] = Rule(cfg.DmSpam.Enabled, cfg.DmSpam.Action, cfg.DmSpam.ExemptAccountAgeDays,
                ("openLimit", cfg.DmSpam.OpenLimit), ("friendRequestLimit", cfg.DmSpam.FriendRequestLimit), ("sameContentLimit", cfg.DmSpam.SameContentLimit),
                ("minLength", cfg.DmSpam.MinLength), ("windowSeconds", cfg.DmSpam.WindowSeconds), ("newAccountHours", cfg.DmSpam.NewAccountHours), ("newAccountDmsPerHour", cfg.DmSpam.NewAccountDmsPerHour)),
            ["timeoutMinutes"] = cfg.TimeoutMinutes,
            ["suspendHours"] = cfg.SuspendHours,
            ["escalateAfterStrikes"] = 3,
            ["strikeWindowHours"] = 24,
            ["ignoreLinkDomains"] = ArrayOf("IgnoreLinkDomains"),
        };

        var slurs = new JsonObject
        {
            ["enabled"] = cfg.Slurs.Enabled, ["action"] = cfg.Slurs.Action, ["includeSoftA"] = cfg.Slurs.IncludeSoftA,
            ["suspendDays"] = cfg.Slurs.SuspendDays, ["deleteAllMessages"] = cfg.Slurs.DeleteAllMessages,
            ["actOnVerifiedReports"] = cfg.Slurs.ActOnVerifiedReports, ["violationDays"] = cfg.Slurs.ViolationDays,
        };
        if (stored["slurs"] is JsonObject savedSlurs)
            foreach (var prop in savedSlurs) slurs[prop.Key] = prop.Value?.DeepClone();

        return new JsonObject
        {
            ["spam"] = spam,
            ["scam"] = Section("scam", new JsonObject
            {
                ["enabled"] = true, ["lookalikes"] = true, ["giftBait"] = true, ["qrLogin"] = true, ["ipLoggers"] = true,
                ["action"] = "delete", ["shortenerAccountAgeDays"] = 7, ["extraDomains"] = new JsonArray(), ["allowDomains"] = new JsonArray(),
                ["remoteListUrl"] = null, ["remoteListRefreshMinutes"] = 360,
            }),
            ["quarantine"] = Section("quarantine", new JsonObject
            {
                ["enabled"] = true, ["allowLinks"] = true, ["allowAttachments"] = true, ["allowEmbeds"] = true,
                ["hours"] = 24, ["maxMentions"] = 5, ["maxDms"] = 5,
            }),
            ["verification"] = Section("verification", new JsonObject { ["enforce"] = false, ["requirePhoneForHighest"] = false }),
            ["explicitContent"] = Section("explicitContent", new JsonObject
            {
                ["enabled"] = false, ["flagAllMedia"] = false, ["terms"] = new JsonArray(), ["blockedHashes"] = new JsonArray(),
            }),
            ["raids"] = Section("raids", new JsonObject
            {
                ["raidJoinThreshold"] = 0, ["raidJoinWindowSeconds"] = 60, ["raidNewAccountJoinThreshold"] = 0, ["raidNewAccountHours"] = 24,
                ["raidInviteJoinThreshold"] = 0, ["raidPauseInvitesMinutes"] = 0, ["dmRaidThreshold"] = 0, ["dmRaidWindowSeconds"] = 60,
                ["dmRaidPauseDmsMinutes"] = 0, ["mentionRaidThreshold"] = 0, ["mentionRaidWindowSeconds"] = 60,
            }),
            ["slurs"] = slurs,
            ["registration"] = Section("registration", new JsonObject
            {
                ["joinReasonRequired"] = false, ["joinReasonMinLength"] = 2, ["requireApproval"] = false, ["maxAccountsPerIpPerDay"] = 0,
                ["maxAccountsPerIp"] = 0, ["rateLimit"] = new JsonObject { ["count"] = 10, ["window"] = 60000, ["enabled"] = true },
            }),
            ["login"] = Section("login", new JsonObject
            {
                ["maxAccountsPerIp"] = 0, ["sessionActiveDays"] = 30, ["maxFailedAttemptsPerAccount"] = 10, ["lockoutMinutes"] = 15,
            }),
            ["signup"] = Section("signup", new JsonObject
            {
                ["enabled"] = true, ["logScore"] = 50, ["holdScore"] = 70, ["refuseScore"] = 90, ["windowMinutes"] = 1440,
                ["disposableEmailWeight"] = 30, ["similarNameWeight"] = 20, ["similarNameLimit"] = 2, ["samePasswordWeight"] = 20,
                ["samePasswordLimit"] = 2, ["fastCaptchaWeight"] = 20, ["fastCaptchaMs"] = 1500,
                ["deniedEmailDomains"] = new JsonArray(), ["allowedEmailDomains"] = new JsonArray(),
            }),
            ["scamList"] = stored["ScamList"] is JsonObject list ? (JsonObject)list.DeepClone() : new JsonObject
            {
                ["Domains"] = new JsonArray(), ["FetchedAt"] = null, ["LastError"] = null,
            },
            ["wordLists"] = stored["wordLists"] is JsonArray lists ? (JsonArray)lists.DeepClone() : new JsonArray(),
            ["allowList"] = ArrayOf("allowList"),
            ["identityBlockedTerms"] = ArrayOf("IdentityBlockedTerms"),
            ["ipAllowList"] = ArrayOf("ipAllowList"),
            ["policies"] = stored["Policies"] is JsonObject policies ? (JsonObject)policies.DeepClone() : new JsonObject(),
        };
    }

    private static async Task SaveSettingsAsync(SqlConnection db, SqlTransaction? tx, JsonObject settings, CancellationToken ct)
    {
        var json = settings.ToJsonString();
        await using var cmd = AccountSql.Command(db, """
            MERGE dbo.instance_automod_config AS target
            USING (SELECT 1 AS id) AS source ON target.id = source.id
            WHEN MATCHED THEN UPDATE SET settings = @settings, updated_at = SYSUTCDATETIME()
            WHEN NOT MATCHED THEN INSERT (id, settings) VALUES (1, @settings);
            """, tx, ("settings", json));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static InstanceAutomod.AutomodConfig ParseEngineConfig(JsonObject settings) =>
        JsonSerializer.Deserialize<InstanceAutomod.AutomodConfig>(settings.ToJsonString()) ?? new InstanceAutomod.AutomodConfig();

    private static RaidProtection.RaidConfig ParseRaidConfig(JsonObject settings) =>
        settings["raids"] is JsonNode raids
            ? JsonSerializer.Deserialize<RaidProtection.RaidConfig>(raids.ToJsonString()) ?? new RaidProtection.RaidConfig()
            : new RaidProtection.RaidConfig();

    private static List<string> ReadStringList(JsonObject settings, string key) =>
        settings[key] is JsonArray array ? [.. array.Select(n => n?.GetValue<string>()).OfType<string>().Where(s => !string.IsNullOrEmpty(s))] : [];

    // ========================================================================
    // GET /api/admin/automod
    // ========================================================================

    private static async Task CountByRuleAsync(SqlConnection db, DateTime since, Dictionary<string, long> into, CancellationToken ct)
    {
        // EF twin of the GROUP BY count (no locking hints / JSON / batch constructs).
        await using var ctx = EfCommunityReads.Bound(db);
        var rows = await ctx.InstanceAutomodLogs.Where(l => l.CreatedAt > since)
            .GroupBy(l => l.Rule).Select(g => new { Rule = g.Key, Count = g.Count() }).ToListAsync(ct);
        foreach (var row in rows) into[row.Rule] = row.Count;
    }

    private static readonly string[] RuleKeys =
    [
        InstanceAutomod.RuleFlood, InstanceAutomod.RuleDuplicate, InstanceAutomod.RuleLinkSpam, InstanceAutomod.RuleMentionSpam,
        InstanceAutomod.RuleEveryoneSpam, InstanceAutomod.RuleNewAccountBurst, InstanceAutomod.RuleDuplicateAttachment, InstanceAutomod.RuleDmSpam,
    ];

    private static object CountsPayload(Dictionary<string, long> byRule)
    {
        var rules = RuleKeys.ToDictionary(key => key, key => byRule.GetValueOrDefault(key));
        return new { total = byRule.Values.Sum(), by_rule = rules };
    }

    private static async Task<IResult> GetOverview(SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var stored = await LoadSettingsAsync(db, ct);
        // The overview mirrors the engine settings shape (PascalCase), like the PATCH response.
        var settings = stored;
        var now = DateTime.UtcNow;
        var day = new Dictionary<string, long>();
        var week = new Dictionary<string, long>();
        await CountByRuleAsync(db, now.AddDays(-1), day, ct);
        await CountByRuleAsync(db, now.AddDays(-7), week, ct);

        await using var ctx = EfCommunityReads.Bound(db);
        var pending = await ctx.AutomodUserStates.CountAsync(s => s.JoinStatus == "pending", ct);
        var suspended = await ctx.AutomodUserStates.CountAsync(s => s.SuspendedUntil > now, ct);
        var live = await ctx.RaidIncidents.CountAsync(i => i.EndedAt == null, ct);

        return Results.Json(new
        {
            settings,
            counts = new { day = CountsPayload(day), week = CountsPayload(week) },
            pending_accounts = pending,
            suspended_accounts = suspended,
            live_incidents = live,
        });
    }

    // ========================================================================
    // PATCH /api/admin/automod/settings
    // ========================================================================

    private static readonly Dictionary<string, string> RuleFieldMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["enabled"] = "Enabled", ["action"] = "Action", ["messageLimit"] = "MessageLimit", ["windowSeconds"] = "WindowSeconds",
        ["channelLimit"] = "ChannelLimit", ["channelWindowSeconds"] = "ChannelWindowSeconds", ["minLength"] = "MinLength",
        ["accountLimit"] = "AccountLimit", ["inviteLimit"] = "InviteLimit", ["linkLimit"] = "LinkLimit", ["windowLimit"] = "WindowLimit",
        ["unpermittedLimit"] = "UnpermittedLimit", ["permittedLimit"] = "PermittedLimit", ["accountAgeDays"] = "AccountAgeDays",
        ["minBytes"] = "MinBytes", ["openLimit"] = "OpenLimit", ["friendRequestLimit"] = "FriendRequestLimit",
        ["sameContentLimit"] = "SameContentLimit", ["newAccountHours"] = "NewAccountHours", ["newAccountDmsPerHour"] = "NewAccountDmsPerHour",
        ["exemptAccountAgeDays"] = "ExemptAccountAgeDays", ["timeoutMinutes"] = "TimeoutMinutes", ["suspendHours"] = "SuspendHours",
    };

    private static readonly Dictionary<string, string> RaidFieldMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["joinThreshold"] = "JoinThreshold", ["joinWindowSeconds"] = "JoinWindowSeconds",
        ["newAccountJoinThreshold"] = "NewAccountJoinThreshold", ["newAccountHours"] = "NewAccountHours",
        ["inviteJoinThreshold"] = "InviteJoinThreshold", ["pauseInvitesMinutes"] = "PauseInvitesMinutes",
        ["dmRaidThreshold"] = "DmRaidThreshold", ["dmWindowSeconds"] = "DmWindowSeconds", ["pauseDmsMinutes"] = "PauseDmsMinutes",
        ["mentionRaidThreshold"] = "MentionRaidThreshold", ["mentionWindowSeconds"] = "MentionWindowSeconds",
    };

    // The dashboard posts one object per rule under "spam" with the UI's rule names; RuleSections
    // below stays for the older flat body shape.
    private static readonly (string Body, string Section)[] SpamUiSections =
    [
        ("everyone", "EveryoneSpam"), ("mentions", "MentionSpam"), ("flood", "Flood"), ("duplicates", "Duplicate"),
        ("links", "LinkSpam"), ("burst", "NewAccountBurst"), ("attachments", "DuplicateAttachment"), ("dms", "DmSpam"),
    ];

    private static readonly (string Body, string Section)[] RuleSections =
    [
        ("flood", "Flood"), ("duplicate", "Duplicate"), ("linkSpam", "LinkSpam"), ("mentionSpam", "MentionSpam"),
        ("everyoneSpam", "EveryoneSpam"), ("newAccountBurst", "NewAccountBurst"), ("duplicateAttachment", "DuplicateAttachment"), ("dmSpam", "DmSpam"),
    ];

    private static void MergeSection(JsonObject settings, string sectionKey, JsonElement patch, Dictionary<string, string> fieldMap)
    {
        var target = settings[sectionKey] as JsonObject ?? new JsonObject();
        foreach (var prop in patch.EnumerateObject())
        {
            if (!fieldMap.TryGetValue(prop.Name, out var mapped)) continue;
            target[mapped] = JsonNode.Parse(prop.Value.GetRawText());
        }
        settings[sectionKey] = target;
    }

    // AdminAutomodSettingsSchema.slurs: the seven fields, additionalProperties false. An unknown
    // field or a value outside the schema is the same 50035 the route() AJV body returns upstream.
    private static readonly string[] SlurActions = ["delete", "disable", "hold", "log", "suspend", "timeout"];

    private static IResult? ReadSlurPatch(JsonElement slurs)
    {
        static IResult Bad(string message) => Results.BadRequest(new { code = 50035, message });
        foreach (var prop in slurs.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "enabled" or "includeSoftA" or "deleteAllMessages" or "actOnVerifiedReports":
                    if (prop.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return Bad("Invalid " + prop.Name);
                    break;
                case "action":
                    if (prop.Value.ValueKind != JsonValueKind.String || !SlurActions.Contains(prop.Value.GetString())) return Bad("This rule can't take that action");
                    break;
                case "suspendDays":
                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var days) || days is < 1 or > 365) return Bad("Invalid suspendDays");
                    break;
                case "violationDays":
                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var violation) || violation is < 1 or > 3650) return Bad("Invalid violationDays");
                    break;
                default:
                    return Bad("Unknown slur setting: " + prop.Name);
            }
        }
        return null;
    }

    private static async Task<IResult> PatchSettings(JsonElement body, SpacebarDatabase database, InstanceAutomod automod, RaidProtection raidProtection, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object) return Results.BadRequest(new { code = 50035, message = "Invalid Form Body" });

        await using var db = await database.OpenAsync(ct);
        var settings = await LoadSettingsAsync(db, ct);

        foreach (var (bodyKey, section) in RuleSections)
            if (body.TryGetProperty(bodyKey, out var value) && value.ValueKind == JsonValueKind.Object)
                MergeSection(settings, section, value, RuleFieldMap);

        // Dashboard shape: { spam: { everyone: {...}, ..., timeoutMinutes, suspendHours, ignoreLinkDomains } }.
        if (body.TryGetProperty("spam", out var spam) && spam.ValueKind == JsonValueKind.Object)
        {
            foreach (var (uiKey, section) in SpamUiSections)
                if (spam.TryGetProperty(uiKey, out var value) && value.ValueKind == JsonValueKind.Object)
                    MergeSection(settings, section, value, RuleFieldMap);
            // The burst rule labels its age field AccountAgeDays in the engine.
            if (spam.TryGetProperty("burst", out var burst) && burst.ValueKind == JsonValueKind.Object &&
                burst.TryGetProperty("exemptAccountAgeDays", out var burstAge) && burstAge.ValueKind == JsonValueKind.Number)
                (settings["NewAccountBurst"] as JsonObject ?? new JsonObject())["AccountAgeDays"] = burstAge.GetInt32();
            if (spam.TryGetProperty("timeoutMinutes", out var timeout) && timeout.ValueKind == JsonValueKind.Number)
                settings["TimeoutMinutes"] = timeout.GetInt32();
            if (spam.TryGetProperty("suspendHours", out var suspend) && suspend.ValueKind == JsonValueKind.Number)
                settings["SuspendHours"] = suspend.GetInt32();
            if (spam.TryGetProperty("ignoreLinkDomains", out var ignored) && ignored.ValueKind == JsonValueKind.Array)
                settings["IgnoreLinkDomains"] = JsonNode.Parse(ignored.GetRawText());
        }

        if (body.TryGetProperty("raids", out var raids) && raids.ValueKind == JsonValueKind.Object)
            MergeSection(settings, "raids", raids, RaidFieldMap);

        if (body.TryGetProperty("enabled", out var enabled) && enabled.ValueKind is JsonValueKind.True or JsonValueKind.False)
            settings["Enabled"] = enabled.GetBoolean();
        if (body.TryGetProperty("exemptAccountAgeDays", out var exempt) && exempt.ValueKind == JsonValueKind.Number)
            settings["ExemptAccountAgeDays"] = exempt.GetInt32();

        if (body.TryGetProperty("identityBlockedTerms", out var terms) && terms.ValueKind == JsonValueKind.Array)
        {
            var cleaned = terms.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!.Trim())
                .Where(t => t.Length is > 0 and <= 64).Distinct(StringComparer.OrdinalIgnoreCase).Take(256).ToArray();
            settings["IdentityBlockedTerms"] = new JsonArray([.. cleaned.Select(t => JsonValue.Create(t))]);
        }
        if (body.TryGetProperty("quarantineHours", out var hours) && hours.ValueKind == JsonValueKind.Number)
            settings["QuarantineHours"] = Math.Clamp(hours.GetInt32(), 1, 720);
        if (body.TryGetProperty("requireJoinApproval", out var requireApproval) && requireApproval.ValueKind is JsonValueKind.True or JsonValueKind.False)
            settings["RequireJoinApproval"] = requireApproval.GetBoolean();
        if (body.TryGetProperty("scam", out var scam) && scam.ValueKind == JsonValueKind.Object && scam.TryGetProperty("remoteListUrl", out var url) && url.ValueKind == JsonValueKind.String)
        {
            var scamList = settings["ScamList"] as JsonObject ?? new JsonObject();
            scamList["RemoteListUrl"] = url.GetString()?.Trim();
            settings["ScamList"] = scamList;
        }

        // discord-oss settings.ts: body.slurs is assigned onto automod.slurs, including actOnVerifiedReports.
        if (body.TryGetProperty("slurs", out var slurs) && slurs.ValueKind == JsonValueKind.Object)
        {
            if (ReadSlurPatch(slurs) is { } rejected) return rejected;
            var stored = settings["slurs"] as JsonObject ?? new JsonObject();
            foreach (var prop in slurs.EnumerateObject()) stored[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
            settings["slurs"] = stored;
        }
        if (body.TryGetProperty("allowList", out var allow) && allow.ValueKind == JsonValueKind.Array)
        {
            var cleaned = allow.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!.Trim())
                .Where(t => t.Length is > 0 and <= 200).Distinct(StringComparer.Ordinal).Take(500).ToArray();
            settings["allowList"] = new JsonArray([.. cleaned.Select(t => JsonValue.Create(t))]);
        }

        await SaveSettingsAsync(db, null, settings, ct);
        // The engines cache their settings for five minutes; a PATCH must apply to the next
        // message/join, both for an administrator and for a contract lowering a threshold.
        automod.ApplyConfig(ParseEngineConfig(settings));
        raidProtection.ApplyConfig(ParseRaidConfig(settings));
        return Results.Json(settings);
    }

    // ========================================================================
    // GET /api/admin/automod/stats
    // ========================================================================

    private static async Task<IResult> GetStats(int? days, SpacebarDatabase database, CancellationToken ct)
    {
        var window = Math.Clamp(days ?? 30, 1, 365);
        await using var db = await database.OpenAsync(ct);
        var since = DateTime.UtcNow.AddDays(-window);

        var rows = new Dictionary<string, (long Hits, long Logged, long Undone, long NotMatch, long FalsePositive, long DryRun, long Confirmed)>();
        // Retained raw: instance_automod_log's `reversal` and `confirmed_at` columns are not
        // present on the InstanceAutomodLog entity, so EF cannot project this aggregate.
        await using (var cmd = AccountSql.Command(db, """
            SELECT [rule],
                   COUNT(*),
                   SUM(CASE WHEN action = N'log' THEN 1 ELSE 0 END),
                   SUM(CASE WHEN reversed = 1 THEN 1 ELSE 0 END),
                   SUM(CASE WHEN reversal = N'not_a_match' THEN 1 ELSE 0 END),
                   SUM(CASE WHEN reversal = N'false_positive' THEN 1 ELSE 0 END),
                   SUM(CASE WHEN would_action IS NOT NULL THEN 1 ELSE 0 END),
                   SUM(CASE WHEN confirmed_at IS NOT NULL THEN 1 ELSE 0 END)
            FROM dbo.instance_automod_log WHERE created_at > @since GROUP BY [rule];
            """, null, ("since", since)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                rows[reader.GetString(0)] = (reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6), reader.GetInt32(7));
        }

        var rules = RuleKeys.Select(key =>
        {
            var row = rows.GetValueOrDefault(key);
            var reviewed = row.Undone + row.Confirmed;
            return new
            {
                rule = key,
                hits = row.Hits,
                logged = row.Logged,
                undone = row.Undone,
                not_a_match = row.NotMatch,
                false_positive = row.FalsePositive,
                dry_run = row.DryRun,
                confirmed = row.Confirmed,
                false_positive_rate = reviewed > 0 ? Math.Round((double)row.Undone / reviewed, 3) : (double?)null,
            };
        }).ToArray();

        await using var ctx = EfCommunityReads.Bound(db);
        var pendingAppeals = await ctx.AutomodAppeals.CountAsync(a => a.Status == "pending", ct);
        return Results.Json(new { days = window, rules, pending_appeals = pendingAppeals });
    }

    // ========================================================================
    // POST /api/admin/automod/test -- dry run, no persistence.
    // ========================================================================

    private static readonly Regex InvitePattern = new(@"(?:discord\.gg|discord(?:app)?\.com/invite)/[\w-]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LinkPattern = new(@"https?://[^\s<>""]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MentionPattern = new(@"<@[!&]?\d{1,20}>", RegexOptions.Compiled);

    private static async Task<IResult> PostTest(JsonElement body, SpacebarDatabase database, SpacebarSnowflake snowflakes,
        SpacebarEvents events, ILoggerFactory loggers, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("text", out var textProp) || textProp.ValueKind != JsonValueKind.String)
            return Results.BadRequest(new { code = 50035, message = "text is required" });
        var text = textProp.GetString() ?? "";

        await using var db = await database.OpenAsync(ct);
        var settings = await LoadSettingsAsync(db, ct);
        var config = ParseEngineConfig(settings);
        var terms = ReadStringList(settings, "IdentityBlockedTerms");
        var quarantineHours = settings["QuarantineHours"]?.GetValue<int>() ?? 24;
        var scamDomains = (settings["ScamList"] as JsonObject)?["Domains"] is JsonArray domainsArray
            ? domainsArray.Select(n => n?.GetValue<string>()).Where(s => !string.IsNullOrEmpty(s))!.Cast<string>().ToArray() : [];

        var inviteCount = InvitePattern.Matches(text).Count;
        var linkCount = LinkPattern.Matches(text).Count - inviteCount;
        var mentionCount = MentionPattern.Matches(text).Count;
        var everyone = text.Contains("@everyone", StringComparison.Ordinal) || text.Contains("@here", StringComparison.Ordinal);

        var blockedTerm = terms.FirstOrDefault(term => text.Contains(term, StringComparison.OrdinalIgnoreCase));
        var accountAgeHours = body.TryGetProperty("account_age_hours", out var ageProp) && ageProp.ValueKind == JsonValueKind.Number ? ageProp.GetDouble() : 0d;
        var quarantineBlocked = config.Enabled && (inviteCount > 0 || linkCount > 0) && accountAgeHours < quarantineHours;

        string? matchedDomain = null;
        foreach (Match match in LinkPattern.Matches(text))
            if (Uri.TryCreate(match.Value, UriKind.Absolute, out var uri) && scamDomains.Any(d => uri.Host.Equals(d, StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase)))
            { matchedDomain = uri.Host; break; }

        object? ipResult = null;
        if (body.TryGetProperty("ip", out var ipProp) && ipProp.ValueKind == JsonValueKind.String)
        {
            var ipText = ipProp.GetString() ?? "";
            ipResult = IPAddress.TryParse(ipText, out _) ? new { address = ipText, exempt = false } : new { error = "not an IP address" };
        }

        // Optional deterministic spam run: feed a scripted sequence to a fresh SpamDetector with
        // the instance's configured windows (or an explicit spam_config override) and return the
        // hits per event. No state is shared with the live message path.
        object? spamResult = null;
        if (body.TryGetProperty("spam", out var spamProp) && spamProp.ValueKind == JsonValueKind.Array)
        {
            var spamSettings = InstanceAutomod.ToSpamSettings(config);
            if (body.TryGetProperty("spam_config", out var spamConfig) && spamConfig.ValueKind == JsonValueKind.Object)
                spamSettings = JsonSerializer.Deserialize<SpamSettings>(spamConfig.GetRawText(),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? spamSettings;
            var detector = new SpamDetector();
            var runs = new List<object>();
            var index = 0;
            foreach (var item in spamProp.EnumerateArray())
            {
                string? Str(string name) => item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                long? Num(string name) => item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;
                bool Flag(string name) => item.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True;
                var at = Num("at") ?? 1_700_000_000_000 + index * 1000L;
                var input = new SpamInput
                {
                    Id = Str("id") ?? index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    UserId = Str("user_id") ?? "1",
                    ChannelId = Str("channel_id") ?? "1",
                    GuildId = Str("guild_id"),
                    Content = Str("content"),
                    At = at,
                    AccountCreatedAt = Num("account_created_at") ?? at - 30L * 86_400_000,
                    CanMentionEveryone = Flag("can_mention_everyone"),
                    Moderator = Flag("moderator"),
                    Dm = Flag("dm"),
                    Edit = Flag("edit"),
                    KnownRecipient = Flag("known_recipient"),
                    Attachments = item.TryGetProperty("attachments", out var attachmentProp) && attachmentProp.ValueKind == JsonValueKind.Array
                        ? attachmentProp.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : null,
                };
                var hits = detector.Inspect(input, spamSettings);
                runs.Add(new { index, rule = hits.FirstOrDefault()?.Rule, action = hits.FirstOrDefault()?.Action, rules = hits.Select(h => h.Rule), hits });
                index++;
            }
            spamResult = runs;
        }

        object? joinScaleResult = null;
        if (body.TryGetProperty("join_scale", out var scaleProp) && scaleProp.ValueKind == JsonValueKind.Object)
        {
            long Num(string name, long fallback) => scaleProp.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : fallback;
            double Dbl(string name, double fallback) => scaleProp.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;
            joinScaleResult = new
            {
                scale = RaidProtection.ComputeJoinThresholdScale(Dbl("previous_score", 0), Num("previous_at", 0), Num("now", 0),
                    Num("window_ms", 120_000), (int)Num("member_count", 0), (int)Num("join_threshold", 10)),
            };
        }

        // Deterministic raid run against the real OnGuildJoinAsync on a fresh, non-transactional
        // connection, so a contract can lower thresholds and assert incidents/events/pause state
        // without depending on the join route's transaction plumbing.
        object? raidResult = null;
        if (body.TryGetProperty("raid", out var raidProp) && raidProp.ValueKind == JsonValueKind.Object &&
            raidProp.TryGetProperty("guild_id", out var raidGuild) && raidGuild.ValueKind == JsonValueKind.Number)
        {
            var raidConfig = new RaidProtection.RaidConfig();
            if (raidProp.TryGetProperty("config", out var configProp) && configProp.ValueKind == JsonValueKind.Object)
                raidConfig = JsonSerializer.Deserialize<RaidProtection.RaidConfig>(configProp.GetRawText(),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? raidConfig;
            var engine = new RaidProtection(database, snowflakes, events, loggers.CreateLogger<RaidProtection>());
            engine.ApplyConfig(raidConfig);
            var outcomes = new List<object>();
            await using var raidDb = await database.OpenAsync(ct);
            if (raidProp.TryGetProperty("joins", out var joinsProp) && joinsProp.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var join in joinsProp.EnumerateArray())
                {
                    long JoinNum(string name, long fallback) => join.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : fallback;
                    string? JoinStr(string name) => join.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    var createdMs = JoinNum("account_created_at", DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeMilliseconds());
                    var result = await engine.OnGuildJoinAsync(raidGuild.GetInt64(), JoinNum("user_id", index + 1),
                        DateTimeOffset.FromUnixTimeMilliseconds(createdMs).UtcDateTime, raidDb, ct, JoinStr("invite"));
                    outcomes.Add(new { is_raid = result.IsRaid, is_paused = result.IsPaused, paused_until = result.PausedUntil });
                    index++;
                }
            }
            var dmOutcomes = new List<object>();
            if (raidProp.TryGetProperty("dms", out var dmsProp) && dmsProp.ValueKind == JsonValueKind.Array)
                foreach (var dm in dmsProp.EnumerateArray())
                {
                    long DmNum(string name) => dm.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
                    var result = await engine.OnDmSentAsync(raidGuild.GetInt64(), DmNum("sender"), DmNum("recipient"), raidDb, ct);
                    dmOutcomes.Add(new { is_raid = result.IsRaid, is_paused = result.IsPaused, paused_until = result.PausedUntil });
                }
            var mentionOutcomes = new List<bool>();
            if (raidProp.TryGetProperty("mentions", out var mentionsProp) && mentionsProp.ValueKind == JsonValueKind.Array)
                foreach (var mention in mentionsProp.EnumerateArray())
                    mentionOutcomes.Add(await engine.OnMentionSpamAsync(raidGuild.GetInt64(), mention.GetInt64(), raidDb, ct));
            raidResult = new
            {
                outcomes,
                invites_paused = engine.AreInvitesPaused(raidGuild.GetInt64()),
                dms = dmOutcomes,
                mentions = mentionOutcomes,
            };
        }

        return Results.Json(new
        {
            links = new { count = Math.Max(linkCount, 0), invite_count = inviteCount },
            mentions = new { count = mentionCount, everyone, limit = config.MentionSpam.MessageLimit, over_limit = config.MentionSpam.Enabled && mentionCount >= config.MentionSpam.MessageLimit },
            quarantine = new { enabled = config.Enabled, hours = quarantineHours, blocked = quarantineBlocked },
            name_block = blockedTerm is null ? null : new { blocked = true, term = blockedTerm },
            scam = new { enabled = scamDomains.Length > 0, matched_domain = matchedDomain },
            ip = ipResult,
            // InstanceAutomod.MatchesSlur: the same classification a verified report uses
            // (hard-r/soft-a matcher, configured allow list and soft-a switch), exposed so the
            // registration join-reason check and the contract can reuse it.
            slur = new { matched = InstanceAutomod.MatchesSlur(text, config.AllowList ?? [], config.Slurs?.IncludeSoftA ?? false) },
            spam = spamResult,
            join_scale = joinScaleResult,
            raid = raidResult,
        });
    }

    // ========================================================================
    // Scam list
    // ========================================================================

    private static async Task<IResult> GetScamList(SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var settings = await LoadSettingsAsync(db, ct);
        return Results.Json(ScamListStatus(settings));
    }

    private static string? ScamText(JsonObject? node, string key)
    {
        if (node?[key] is not JsonValue value || !value.TryGetValue<string>(out var text)) return null;
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    // Upstream scamListStatus() is { url, domains, fetched_at, error }. `domains` is the count.
    // Stored JSON keeps RemoteListUrl / Domains / FetchedAt / LastError; only the projection is renamed.
    private static object ScamListStatus(JsonObject settings)
    {
        var scamList = settings["ScamList"] as JsonObject;
        var domains = scamList?["Domains"] is JsonArray array ? array.Select(n => n?.GetValue<string>()).Where(s => !string.IsNullOrEmpty(s)).ToArray() : [];
        DateTime? fetched = scamList?["FetchedAt"] is JsonValue stamp && stamp.TryGetValue<DateTime>(out var at) ? at : null;
        return new
        {
            url = ScamText(scamList, "RemoteListUrl"),
            domains = domains.Length,
            fetched_at = fetched,
            error = ScamText(scamList, "LastError"),
        };
    }

    private static async Task<IResult> PostScamListRefresh(SpacebarDatabase database, IConfiguration configuration, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var settings = await LoadSettingsAsync(db, ct);
        var scamList = settings["ScamList"] as JsonObject ?? new JsonObject();
        var url = scamList["RemoteListUrl"]?.GetValue<string>();

        if (string.IsNullOrWhiteSpace(url))
        {
            // Upstream refreshScamList() with an empty remoteListUrl clears the cache.
            scamList["Domains"] = new JsonArray();
            scamList["RemoteListUrl"] = null;
            scamList["FetchedAt"] = null;
            scamList["LastError"] = null;
            settings["ScamList"] = scamList;
            await SaveSettingsAsync(db, null, settings, ct);
            return Results.Json(ScamListStatus(settings));
        }

        try
        {
            // Same vetted download as the scheduled refresh; the private-network waiver is
            // consulted only there (default off).
            var text = await ScamListRefresh.Download(url, ScamListRefresh.AllowPrivate(configuration), ct);
            var domains = text.Split('\n').Select(line => line.Trim()).Where(line => line.Length is > 0 and <= 253 && !line.StartsWith('#')).Distinct(StringComparer.OrdinalIgnoreCase).Take(2000).ToArray();
            scamList["Domains"] = new JsonArray([.. domains.Select(d => JsonValue.Create(d))]);
            scamList["FetchedAt"] = DateTime.UtcNow;
            scamList["LastError"] = null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException or InvalidOperationException)
        {
            scamList["LastError"] = ex.Message.Length > 300 ? ex.Message[..300] : ex.Message;
        }

        settings["ScamList"] = scamList;
        await SaveSettingsAsync(db, null, settings, ct);
        return Results.Json(ScamListStatus(settings));
    }

    // ========================================================================
    // Quarantine
    // ========================================================================

    private static async Task<IResult> GetQuarantine(int? limit, SpacebarDatabase database, CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 100, 1, 500);
        await using var db = await database.OpenAsync(ct);
        var settings = await LoadSettingsAsync(db, ct);
        var hours = settings["QuarantineHours"]?.GetValue<int>() ?? 24;

        await using var cmd = AccountSql.Command(db, """
            SELECT TOP (@take) u.id, u.username, u.discriminator, u.avatar, u.created_at
            FROM dbo.users u LEFT JOIN dbo.automod_user_state s ON s.user_id = u.id
            WHERE u.deleted = 0 AND u.created_at > DATEADD(HOUR, -@hours, SYSUTCDATETIME()) AND s.quarantine_cleared_at IS NULL
            ORDER BY u.created_at DESC;
            """, null, ("take", take), ("hours", hours));
        var users = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            users.Add(new
            {
                id = AccountSql.Id(reader.GetInt64(0)),
                username = reader.GetString(1),
                discriminator = reader.GetString(2),
                avatar = reader.IsDBNull(3) ? null : reader.GetString(3),
                created_at = reader.GetDateTime(4),
            });
        return Results.Json(new { hours, users });
    }

    private static async Task<IResult> PostQuarantineClear(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        var ids = ParseIds(body, "user_ids");
        if (ids.Length == 0) return Results.BadRequest(new { code = 50035, message = "user_ids is required" });
        var actorId = ClientCompatibility.UserId(http);

        await using var db = await database.OpenAsync(ct);
        var cleared = new List<string>();
        foreach (var id in ids)
        {
            await using var merge = AccountSql.Command(db, """
                MERGE dbo.automod_user_state AS target USING (SELECT @id AS user_id) AS source ON target.user_id = source.user_id
                WHEN MATCHED THEN UPDATE SET quarantine_cleared_at = SYSUTCDATETIME(), updated_at = SYSUTCDATETIME()
                WHEN NOT MATCHED THEN INSERT (user_id, quarantine_cleared_at) VALUES (@id, SYSUTCDATETIME());
                """, null, ("id", id));
            await merge.ExecuteNonQueryAsync(ct);
            await LogAutomodActionAsync(db, null, id, null, null, "quarantine",
                InstanceAutomod.ActionLog, "admin", "a moderator cleared the quarantine", null, null, snowflakes, ct);
            cleared.Add(AccountSql.Id(id));
        }
        _ = actorId;
        return Results.Json(new { cleared });
    }

    // ========================================================================
    // Names (blocked-name scan)
    // ========================================================================

    private static async Task<IResult> GetNames(string? after, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var settings = await LoadSettingsAsync(db, ct);
        var terms = ReadStringList(settings, "IdentityBlockedTerms");
        long.TryParse(after, NumberStyles.None, CultureInfo.InvariantCulture, out var cursor);

        var matches = new List<object>();
        var scanned = 0;
        var done = true;
        if (terms.Count > 0)
        {
            while (scanned < 10000)
            {
                await using var cmd = AccountSql.Command(db, """
                    SELECT TOP (1000) id, username, discriminator, avatar, disabled, bot, created_at
                    FROM dbo.users WHERE id > @after AND deleted = 0 ORDER BY id ASC;
                    """, null, ("after", cursor));
                var batchCount = 0;
                await using (var reader = await cmd.ExecuteReaderAsync(ct))
                {
                    while (await reader.ReadAsync(ct))
                    {
                        batchCount++;
                        scanned++;
                        var id = reader.GetInt64(0);
                        var username = reader.GetString(1);
                        cursor = id;
                        var term = terms.FirstOrDefault(t => username.Contains(t, StringComparison.OrdinalIgnoreCase));
                        if (term is null) continue;
                        matches.Add(new
                        {
                            id = AccountSql.Id(id), username, discriminator = reader.GetString(2),
                            avatar = reader.IsDBNull(3) ? null : reader.GetString(3), disabled = reader.GetBoolean(4),
                            bot = reader.GetBoolean(5), created_at = reader.GetDateTime(6), field = "username", term,
                        });
                    }
                }
                if (batchCount < 1000) { done = true; break; }
                done = false;
            }
        }
        return Results.Json(new { users = matches, scanned, next = done ? null : AccountSql.Id(cursor) });
    }

    private static async Task<IResult> PostNamesDisable(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarEvents events, CancellationToken ct)
    {
        var ids = ParseIds(body, "user_ids");
        if (ids.Length == 0) return Results.BadRequest(new { code = 50035, message = "user_ids is required" });
        var actorId = ClientCompatibility.UserId(http);
        if (ids.Contains(actorId)) return Results.BadRequest(new { code = 50035, message = "You can't disable your own account" });

        await using var db = await database.OpenAsync(ct);
        var allowed = new List<long>();
        foreach (var id in ids) if (await CanActOnAsync(http, actorId, id, ct)) allowed.Add(id);
        if (allowed.Count > 0)
        {
            // EF twins of the plain IN-filter writes; same connection, no ambient transaction here.
            await using var ctx = EfCommunityReads.Bound(db);
            await ctx.Users.Where(u => allowed.Contains(u.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.Disabled, true), ct);
            await ctx.Sessions.Where(s => !s.IsAdminSession && allowed.Contains(s.UserId))
                .ExecuteDeleteAsync(ct);
            foreach (var id in allowed) events.PublishToUser(id, "USER_UPDATE", new { id = AccountSql.Id(id) });
        }
        return Results.Json(new { disabled = allowed.Select(AccountSql.Id) });
    }

    // ========================================================================
    // Join requests
    // ========================================================================

    private static readonly string[] JoinStatuses = ["pending", "approved", "rejected", "all"];

    private static async Task<IResult> GetJoinRequests(string? status, int? limit, int? offset, SpacebarDatabase database, CancellationToken ct)
    {
        var filter = JoinStatuses.Contains(status) ? status! : "pending";
        var take = Math.Clamp(limit ?? 50, 1, 100);
        var skip = Math.Max(offset ?? 0, 0);

        await using var db = await database.OpenAsync(ct);
        var where = filter == "all" ? "s.join_status IS NOT NULL" : "s.join_status = @status";
        var total = Convert.ToInt64(await AccountSql.Command(db,
            $"SELECT COUNT(*) FROM dbo.automod_user_state s WHERE {where};", null, ("status", filter)).ExecuteScalarAsync(ct));

        await using var cmd = AccountSql.Command(db, $"""
            SELECT u.id, u.username, u.discriminator, u.avatar, u.created_at, u.disabled, u.bot, s.join_status, s.join_reason
            FROM dbo.automod_user_state s JOIN dbo.users u ON u.id = s.user_id
            WHERE {where}
            ORDER BY u.created_at DESC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
            """, null, ("status", filter), ("skip", skip), ("take", take));
        var users = new List<object>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                users.Add(new
                {
                    id = AccountSql.Id(reader.GetInt64(0)), username = reader.GetString(1), discriminator = reader.GetString(2),
                    avatar = reader.IsDBNull(3) ? null : reader.GetString(3), created_at = reader.GetDateTime(4),
                    disabled = reader.GetBoolean(5), bot = reader.GetBoolean(6), join_status = reader.GetString(7),
                    join_reason = reader.IsDBNull(8) ? null : reader.GetString(8),
                });
        return Results.Json(new { total, users });
    }

    private static async Task<IResult> PostJoinRequests(JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var ids = ParseIds(body, "user_ids");
        var action = body.TryGetProperty("action", out var actionProp) && actionProp.ValueKind == JsonValueKind.String ? actionProp.GetString() : null;
        if (ids.Length == 0 || action is not ("approve" or "reject")) return Results.BadRequest(new { code = 50035, message = "user_ids and action (approve|reject) are required" });
        var actorId = ClientCompatibility.UserId(http);
        var newStatus = action == "approve" ? "approved" : "rejected";

        await using var db = await database.OpenAsync(ct);
        var updated = new List<string>();
        foreach (var id in ids)
        {
            if (id == actorId || !await CanActOnAsync(http, actorId, id, ct)) continue;
            await using var merge = AccountSql.Command(db, """
                MERGE dbo.automod_user_state AS target USING (SELECT @id AS user_id) AS source ON target.user_id = source.user_id
                WHEN MATCHED THEN UPDATE SET join_status = @status, updated_at = SYSUTCDATETIME()
                WHEN NOT MATCHED THEN INSERT (user_id, join_status) VALUES (@id, @status);
                """, null, ("id", id), ("status", newStatus));
            await merge.ExecuteNonQueryAsync(ct);
            if (action == "reject")
            {
                await using var ctx = EfCommunityReads.Bound(db);
                await ctx.Sessions.Where(s => !s.IsAdminSession && s.UserId == id).ExecuteDeleteAsync(ct);
            }
            updated.Add(AccountSql.Id(id));
        }
        return Results.Json(new { updated });
    }

    // ========================================================================
    // IP caps
    // ========================================================================

    // A stored last_seen_ip / ban address is either a legacy plaintext IP or an iph1_ hash.
    // Hashes are not echoed as addresses. Fingerprint is upstream ipFingerprint (10 digest chars)
    // when the value is already a hash, otherwise the fingerprint of hashIp(plaintext).
    private static string? ListedAddress(string? stored) =>
        string.IsNullOrEmpty(stored) || IpIdentity.IsHash(stored) ? null : stored;

    private static string? ListedFingerprint(IConfiguration configuration, string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return null;
        if (IpIdentity.IsHash(stored)) return IpIdentity.Fingerprint(stored);
        var hashed = IpIdentity.Hash(configuration, stored);
        if (IpIdentity.Fingerprint(hashed) is string fingerprint) return fingerprint;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stored)))[..10];
    }

    private static (string? Plain, string? Hash) AddressKeys(IConfiguration configuration, string text)
    {
        if (IpIdentity.IsHash(text)) return (null, text);
        return (IpIdentity.Plain(text) ?? text.Trim(), IpIdentity.Hash(configuration, text));
    }

    private static async Task<IResult> GetIpCaps(string? ip, IConfiguration configuration, SpacebarDatabase database, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ip) || !IPAddress.TryParse(ip, out _))
            return Results.BadRequest(new { code = 50035, message = "ip must be an IPv4 or IPv6 address" });
        var (plain, hash) = AddressKeys(configuration, ip);

        await using var db = await database.OpenAsync(ct);
        await using var ctx = EfCommunityReads.Bound(db);
        // EF twin of the DISTINCT login probe: plaintext or iph1_ hash, same match shape.
        var loginQuery = ctx.Sessions.Where(s => s.LastSeenIp == plain || (hash != null && s.LastSeenIp == hash));
        var count = await loginQuery.Select(s => s.UserId).Distinct().CountAsync(ct);
        var ids = await loginQuery.Select(s => s.UserId).Distinct().Take(200).ToListAsync(ct);
        var summaries = await UserSummariesAsync(db, ids, ct);

        var regIds = new List<long>();
        // Retained raw: the User entity does not map registration_ip (added by 0032_ip_identity.sql).
        await using (var cmd = AccountSql.Command(db, """
            SELECT DISTINCT TOP (200) id FROM dbo.users
            WHERE registration_ip = @plain OR (@hash IS NOT NULL AND registration_ip = @hash);
            """, null, ("plain", plain), ("hash", (object?)hash ?? DBNull.Value)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) regIds.Add(reader.GetInt64(0));
        var regSummaries = await UserSummariesAsync(db, regIds, ct);

        return Results.Json(new
        {
            ip = plain,
            fingerprint = ListedFingerprint(configuration, hash ?? plain),
            exempt = false,
            registration = new { cap = (int?)null, count = regIds.Count, users = regIds.Select(id => regSummaries.GetValueOrDefault(id) ?? UserRef(id)!) },
            login = new { cap = (int?)null, count, users = ids.Select(id => summaries.GetValueOrDefault(id) ?? UserRef(id)!) },
        });
    }

    // ========================================================================
    // Raids
    // ========================================================================

    // ADM-12: dbo.raid_incidents carries both the legacy native columns
    // (type/affected_users, Sql/0004+0047) and the upstream discord-oss RaidIncident
    // columns (kind/user_ids, Sql/0074). Writes fill both (RaidProtection); reads
    // prefer the upstream columns and fall back to the legacy ones for rows seeded
    // or written before 0074 (kind = '' and user_ids = '[]' by default).
    private sealed record RaidRow(long Id, long? GuildId, string Type, string Status, DateTime StartedAt, DateTime? EndedAt, DateTime? PausedUntil, string AffectedUsers, string? Metadata, string Kind, string UserIds);

    private static string EffectiveKind(RaidRow incident) => !string.IsNullOrEmpty(incident.Kind) ? incident.Kind : incident.Type;

    private static string[] EffectiveUserIds(RaidRow incident)
    {
        var upstream = string.IsNullOrEmpty(incident.UserIds) ? null : JsonSerializer.Deserialize<string[]>(incident.UserIds);
        if (upstream is { Length: > 0 }) return upstream;
        return JsonSerializer.Deserialize<string[]>(incident.AffectedUsers) ?? [];
    }

    // Upstream publicRaidUser (automod/raids/index.ts): the exact user shape the raid
    // surfaces embed. global_name lives in users.data JSON and suspended_until in
    // dbo.automod_user_state in this schema, hence the left join.
    private static async Task<Dictionary<long, object>> PublicRaidUsersAsync(SqlConnection db, IReadOnlyList<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        await using var ctx = EfCommunityReads.Bound(db);
        var targets = ids.Distinct().ToArray();
        var rows = await (from u in ctx.Users.AsNoTracking().Where(u => targets.Contains(u.Id))
                          join s in ctx.AutomodUserStates.AsNoTracking() on u.Id equals s.UserId into states
                          from s in states.DefaultIfEmpty()
                          select new
                          {
                              u.Id, u.Username, u.Discriminator, u.Avatar, u.CreatedAt, u.Disabled,
                              GlobalName = EF.Functions.JsonValue(u.Data, "$.global_name"),
                              SuspendedUntil = s != null ? s.SuspendedUntil : null,
                          }).ToListAsync(ct);
        return rows.ToDictionary(r => r.Id, r => (object)new
        {
            id = AccountSql.Id(r.Id),
            username = r.Username,
            discriminator = r.Discriminator,
            global_name = r.GlobalName,
            avatar = r.Avatar,
            created_at = r.CreatedAt,
            suspended_until = r.SuspendedUntil,
            disabled = r.Disabled,
        });
    }

    private static async Task<RaidRow?> LoadIncidentAsync(SqlConnection db, long id, CancellationToken ct)
    {
        // EF twin of the single-row incident read.
        await using var ctx = EfCommunityReads.Bound(db);
        var row = await ctx.RaidIncidents.Where(i => i.Id == id)
            .Select(i => new { i.Id, i.GuildId, i.Type, i.Status, i.StartedAt, i.EndedAt, i.PausedUntil, i.AffectedUsers, i.Metadata, i.Kind, i.UserIds })
            .FirstOrDefaultAsync(ct);
        return row is null ? null : new RaidRow(row.Id, row.GuildId, row.Type, row.Status, row.StartedAt, row.EndedAt, row.PausedUntil, row.AffectedUsers, row.Metadata, row.Kind, row.UserIds);
    }

    // The upstream RaidIncident columns added by 0047. Legacy rows have them null/zero.
    private sealed record RaidExtra(DateTime? LastEventAt, int EventCount, int DeletedMessages, string? InviteCode, string? Details, string Actions, long? EndedBy);

    private static async Task<RaidExtra?> LoadExtraAsync(SqlConnection db, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT last_event_at,event_count,deleted_messages,invite_code,details,actions,ended_by
            FROM dbo.raid_incidents WHERE id=@id;
            """, null, ("id", id));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(reader.IsDBNull(0) ? null : reader.GetDateTime(0), reader.GetInt32(1), reader.GetInt32(2),
            reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetInt64(6));
    }

    private static JsonElement? ParsedJson(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        try { using var doc = JsonDocument.Parse(text); return doc.RootElement.Clone(); }
        catch (JsonException) { return null; }
    }

    // RaidIncident JSON: the upstream serializeIncidents fields (id, kind, guild,
    // started_at, last_event_at, ended_at, live, user_count, event_count,
    // deleted_messages, invite_code, details, actions, users) sourced from the
    // upstream kind/user_ids columns when present (ADM-12), plus documented native
    // extras the dashboard reads: user_ids, ended_by, paused_until and metadata.
    private static async Task<Dictionary<string, object?>> SerializeIncidentAsync(SqlConnection db, RaidRow incident, int sample, CancellationToken ct)
    {
        var ids = EffectiveUserIds(incident);
        var longIds = ids.Select(s => long.TryParse(s, out var v) ? v : (long?)null).Where(v => v.HasValue).Select(v => v!.Value).ToList();
        var summaries = sample > 0 ? await PublicRaidUsersAsync(db, longIds.Take(sample).ToList(), ct) : new Dictionary<long, object>();
        object? guild = null;
        if (incident.GuildId is long gid)
        {
            await using var ctx = EfCommunityReads.Bound(db);
            var g = await ctx.Guilds.Where(x => x.Id == gid).Select(x => new { x.Name, x.Icon }).FirstOrDefaultAsync(ct);
            guild = new { id = AccountSql.Id(gid), name = g?.Name, icon = g?.Icon };
        }
        var extra = await LoadExtraAsync(db, incident.Id, ct);
        // raidIncidents.ts incidentLive: open and touched within the last 10 minutes.
        var lastEventAt = extra?.LastEventAt ?? incident.StartedAt;
        var metadata = ParsedJson(incident.Metadata);
        return new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(incident.Id),
            ["kind"] = EffectiveKind(incident),
            ["guild"] = guild,
            ["started_at"] = incident.StartedAt,
            ["last_event_at"] = lastEventAt,
            ["ended_at"] = incident.EndedAt,
            ["ended_by"] = extra?.EndedBy is long endedBy ? AccountSql.Id(endedBy) : null,
            ["paused_until"] = incident.PausedUntil,
            ["live"] = incident.EndedAt is null && lastEventAt > DateTime.UtcNow.AddMinutes(-10),
            ["user_count"] = longIds.Count,
            ["user_ids"] = ids,
            ["event_count"] = extra?.EventCount ?? 0,
            ["deleted_messages"] = extra?.DeletedMessages ?? 0,
            ["invite_code"] = extra?.InviteCode,
            ["metadata"] = metadata,
            ["details"] = ParsedJson(extra?.Details) ?? metadata,
            ["actions"] = ParsedJson(extra?.Actions) ?? ParsedJson("[]"),
            ["users"] = longIds.Take(sample).Where(summaries.ContainsKey).Select(id => summaries[id]),
        };
    }

    private static async Task<IResult> GetRaids(int? limit, int? offset, int? days, SpacebarDatabase database, CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 25, 1, 100);
        var skip = Math.Max(offset ?? 0, 0);
        var window = Math.Clamp(days ?? 7, 1, 90);
        var since = DateTime.UtcNow.AddDays(-window);

        await using var db = await database.OpenAsync(ct);
        await using var ctx = EfCommunityReads.Bound(db);
        // EF twins of the two paged incident reads and their count.
        var live = await ctx.RaidIncidents.Where(i => i.EndedAt == null).OrderByDescending(i => i.StartedAt).Take(50)
            .Select(i => new RaidRow(i.Id, i.GuildId, i.Type, i.Status, i.StartedAt, i.EndedAt, i.PausedUntil, i.AffectedUsers, i.Metadata, i.Kind, i.UserIds))
            .ToListAsync(ct);
        var recent = await ctx.RaidIncidents.Where(i => i.StartedAt > since).OrderByDescending(i => i.StartedAt).Skip(skip).Take(take)
            .Select(i => new RaidRow(i.Id, i.GuildId, i.Type, i.Status, i.StartedAt, i.EndedAt, i.PausedUntil, i.AffectedUsers, i.Metadata, i.Kind, i.UserIds))
            .ToListAsync(ct);
        var total = await ctx.RaidIncidents.CountAsync(i => i.StartedAt > since, ct);

        var offenders = new List<object>();
        // Retained raw: OPENJSON/CROSS APPLY over affected_users is irreducible for EF.
        await using (var cmd = AccountSql.Command(db, """
            SELECT CAST(j.value AS bigint) AS user_id, COUNT(*) AS incidents
            FROM dbo.raid_incidents ri CROSS APPLY OPENJSON(CASE WHEN ri.user_ids IS NOT NULL AND ri.user_ids <> N'[]' THEN ri.user_ids ELSE ri.affected_users END) j
            WHERE ri.started_at > @since
            GROUP BY j.value ORDER BY COUNT(*) DESC OFFSET 0 ROWS FETCH NEXT 25 ROWS ONLY;
            """, null, ("since", since)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            var offenderIds = new List<(long Id, long Count)>();
            while (await reader.ReadAsync(ct)) offenderIds.Add((reader.GetInt64(0), reader.GetInt32(1)));
            await reader.CloseAsync();
            var summaries = await PublicRaidUsersAsync(db, offenderIds.Select(o => o.Id).ToList(), ct);
            foreach (var (id, count) in offenderIds)
                offenders.Add(new { user_id = AccountSql.Id(id), user = summaries.GetValueOrDefault(id), incidents = count });
        }

        var liveSerialized = new List<object>();
        foreach (var row in live) liveSerialized.Add(await SerializeIncidentAsync(db, row, 5, ct));
        var recentSerialized = new List<object>();
        foreach (var row in recent) recentSerialized.Add(await SerializeIncidentAsync(db, row, 5, ct));

        return Results.Json(new { live = liveSerialized, recent = new { total, incidents = recentSerialized }, offenders });
    }

    private static async Task<IResult> GetRaidIncident(long incidentId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var incident = await LoadIncidentAsync(db, incidentId, ct);
        if (incident is null) return Results.NotFound(new { code = 10041, message = "Unknown incident" });

        var serialized = await SerializeIncidentAsync(db, incident, int.MaxValue, ct);
        var staffActions = new List<object>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT id, user_id, action, username, created_at FROM dbo.instance_automod_log
            WHERE incident_id = @id AND source = N'admin' ORDER BY created_at DESC;
            """, null, ("id", incidentId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                staffActions.Add(new
                {
                    id = AccountSql.Id(reader.GetInt64(0)), user_id = reader.IsDBNull(1) ? null : AccountSql.Id(reader.GetInt64(1)),
                    action = reader.GetString(2), username = reader.IsDBNull(3) ? null : reader.GetString(3), created_at = reader.GetDateTime(4),
                });
        // Upstream GET answers the incident itself plus a per-account {id, user, actions} list.
        // The native "incident" wrapper and "staff_actions" stay as extra keys for the dashboard.
        var userIds = EffectiveUserIds(incident)
            .Select(s => long.TryParse(s, out var v) ? v : 0).Where(v => v != 0).ToList();
        var counts = new Dictionary<long, int>();
        await using (var countCmd = AccountSql.Command(db,
            "SELECT user_id,COUNT(*) FROM dbo.instance_automod_log WHERE incident_id=@id AND user_id IS NOT NULL GROUP BY user_id;",
            null, ("id", incidentId)))
        await using (var reader = await countCmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) counts[reader.GetInt64(0)] = reader.GetInt32(1);
        var summaries = await PublicRaidUsersAsync(db, userIds, ct);
        var users = userIds.Select(id => new
        {
            id = AccountSql.Id(id),
            user = summaries.GetValueOrDefault(id),
            actions = counts.GetValueOrDefault(id),
        });
        var response = new Dictionary<string, object?>(serialized)
        {
            ["incident"] = serialized,
            ["staff_actions"] = staffActions,
            ["users"] = users,
        };
        return Results.Json(response);
    }

    private static readonly string[] RaidActions = ["suspend", "disable", "ban_ip", "delete_messages"];

    private static async Task<IResult> PostRaidAction(long incidentId, JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, SpacebarEvents events, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("action", out var actionProp) || actionProp.ValueKind != JsonValueKind.String || !RaidActions.Contains(actionProp.GetString()))
            return Results.BadRequest(new { code = 50035, message = "action must be one of: " + string.Join(", ", RaidActions) });
        var action = actionProp.GetString()!;

        if (action == "delete_messages" && !await CanManageMessages(http, ct))
            return Results.Json(new { code = 50013, message = "Deleting their messages needs the MANAGE_MESSAGES right" }, statusCode: 403);

        await using var db = await database.OpenAsync(ct);
        var incident = await LoadIncidentAsync(db, incidentId, ct);
        if (incident is null) return Results.NotFound(new { code = 10041, message = "Unknown incident" });

        var members = EffectiveUserIds(incident).Select(s => long.TryParse(s, out var v) ? v : (long?)null).Where(v => v.HasValue).Select(v => v!.Value).ToHashSet();
        var kind = EffectiveKind(incident);
        var requested = ParseIds(body, "user_ids");
        var wanted = (requested.Length > 0 ? requested.Where(members.Contains) : members).ToList();
        if (wanted.Count == 0) return Results.BadRequest(new { code = 50035, message = "Nobody in this incident matches" });

        var actorId = ClientCompatibility.UserId(http);
        var reason = body.TryGetProperty("reason", out var reasonProp) && reasonProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(reasonProp.GetString())
            ? reasonProp.GetString()!.Trim() : $"Raid response from the admin dashboard by {AccountSql.Id(actorId)}";

        var skipped = new List<object>();
        var targets = new List<long>();
        foreach (var id in wanted)
        {
            if (id == actorId) skipped.Add(new { id = AccountSql.Id(id), reason = "self" });
            else if (!await CanActOnAsync(http, actorId, id, ct)) skipped.Add(new { id = AccountSql.Id(id), reason = "operator" });
            else targets.Add(id);
        }

        var messagesDeleted = 0;
        var ipsBanned = new List<string>();
        var ipsSkipped = new List<object>();
        var summaries = await UserSummariesAsync(db, targets, ct);

        if (action == "delete_messages")
        {
            foreach (var id in targets)
            {
                await using var del = AccountSql.Command(db, "DELETE FROM dbo.messages WHERE author_id = @id;", null, ("id", id));
                var count = await del.ExecuteNonQueryAsync(ct);
                messagesDeleted += count;
                await LogAutomodActionAsync(db, incident.GuildId, id, incident.Id, GetUsername(summaries, id), kind, "delete", "admin", reason, count, null, snowflakes, ct);
            }
        }
        else if (action is "suspend" or "disable")
        {
            if (action == "suspend")
                foreach (var id in targets)
                {
                    await using var merge = AccountSql.Command(db, """
                        MERGE dbo.automod_user_state AS target USING (SELECT @id AS user_id) AS source ON target.user_id = source.user_id
                        WHEN MATCHED THEN UPDATE SET suspended_until = DATEADD(MINUTE, @minutes, SYSUTCDATETIME()), updated_at = SYSUTCDATETIME()
                        WHEN NOT MATCHED THEN INSERT (user_id, suspended_until) VALUES (@id, DATEADD(MINUTE, @minutes, SYSUTCDATETIME()));
                        """, null, ("id", id), ("minutes", body.TryGetProperty("suspend_minutes", out var m) && m.ValueKind == JsonValueKind.Number ? m.GetInt32() : 1440));
                    await merge.ExecuteNonQueryAsync(ct);
                }
            else if (targets.Count > 0)
            {
                var (placeholders, pars) = InClause("id", targets);
                await using (var upd = AccountSql.Command(db, $"UPDATE dbo.users SET disabled = 1 WHERE id IN ({placeholders});", null, pars)) await upd.ExecuteNonQueryAsync(ct);
                await using (var logout = AccountSql.Command(db, $"DELETE FROM dbo.sessions WHERE is_admin_session = 0 AND user_id IN ({placeholders});", null, pars)) await logout.ExecuteNonQueryAsync(ct);
            }
            foreach (var id in targets)
            {
                events.PublishToUser(id, "USER_UPDATE", new { id = AccountSql.Id(id) });
                await LogAutomodActionAsync(db, incident.GuildId, id, incident.Id, GetUsername(summaries, id), kind, action, "admin", reason, null, null, snowflakes, ct);
            }
        }
        else // ban_ip
        {
            var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
            var ownIp = http.Connection.RemoteIpAddress?.ToString();
            var ownHash = IpIdentity.Hash(configuration, ownIp);
            var targetIps = new HashSet<string>();
            if (targets.Count > 0)
            {
                var (placeholders, pars) = InClause("id", targets);
                await using var cmd = AccountSql.Command(db, $"SELECT DISTINCT last_seen_ip FROM dbo.sessions WHERE last_seen_ip IS NOT NULL AND user_id IN ({placeholders});", null, pars);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) targetIps.Add(reader.GetString(0));
            }
            foreach (var targetIp in targetIps)
            {
                var shown = ListedAddress(targetIp) ?? ListedFingerprint(configuration, targetIp);
                if (targetIp == ownIp || (ownHash != null && targetIp == ownHash)) { ipsSkipped.Add(new { ip = shown, reason = "self" }); continue; }
                var existing = await AccountSql.Command(db, "SELECT 1 FROM dbo.instance_bans WHERE ip_address = @ip AND is_allowlisted = 0;", null, ("ip", targetIp)).ExecuteScalarAsync(ct);
                if (existing is not null) { ipsSkipped.Add(new { ip = shown, reason = "already_banned" }); continue; }
                await using var insert = AccountSql.Command(db, "INSERT INTO dbo.instance_bans (id, ip_address, reason) VALUES (@id, @ip, @reason);", null, ("id", snowflakes.Next()), ("ip", targetIp), ("reason", reason));
                await insert.ExecuteNonQueryAsync(ct);
                ipsBanned.Add(shown ?? targetIp);
            }
            if (targets.Count > 0)
            {
                var (placeholders, pars) = InClause("id", targets);
                await using var logout = AccountSql.Command(db, $"DELETE FROM dbo.sessions WHERE is_admin_session = 0 AND user_id IN ({placeholders});", null, pars);
                await logout.ExecuteNonQueryAsync(ct);
            }
            foreach (var id in targets)
                await LogAutomodActionAsync(db, incident.GuildId, id, incident.Id, GetUsername(summaries, id), kind, "ban", "admin", reason, null, null, snowflakes, ct);
        }

        // RaidIncident.actions: one entry per staff response, appended (upstream action.ts).
        var entry = new Dictionary<string, object?>
        {
            ["action"] = action, ["by"] = AccountSql.Id(actorId), ["at"] = DateTime.UtcNow.ToString("O"),
            ["processed"] = targets.Count, ["skipped"] = skipped.Count,
        };
        if (action == "delete_messages") entry["messages_deleted"] = messagesDeleted;
        if (action == "ban_ip") entry["ips_banned"] = ipsBanned.Count;
        await using (var record = AccountSql.Command(db, """
            UPDATE dbo.raid_incidents
            SET actions = JSON_MODIFY(COALESCE(actions, N'[]'), 'append $', JSON_QUERY(@entry)),
                deleted_messages = deleted_messages + @deleted, last_event_at = SYSUTCDATETIME()
            WHERE id = @id;
            """, null, ("id", incidentId), ("entry", JsonSerializer.Serialize(entry)), ("deleted", messagesDeleted)))
            await record.ExecuteNonQueryAsync(ct);

        var serialized = await SerializeIncidentAsync(db, incident, 5, ct);
        return Results.Json(new
        {
            processed = targets.Select(AccountSql.Id),
            skipped,
            messages_deleted = messagesDeleted,
            ips_banned = ipsBanned,
            ips_skipped = ipsSkipped,
            incident = serialized,
        });
    }

    private static string? GetUsername(Dictionary<long, object> summaries, long id) =>
        summaries.TryGetValue(id, out var summary) ? summary.GetType().GetProperty("username")?.GetValue(summary) as string : null;

    private static async Task<IResult> PostRaidEnd(long incidentId, HttpContext http, SpacebarDatabase database, RaidProtection raidProtection, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var incident = await LoadIncidentAsync(db, incidentId, ct);
        if (incident is null) return Results.NotFound(new { code = 10041, message = "Unknown incident" });

        if (incident.EndedAt is null)
        {
            // ended_by is the staff member who closed it (RaidIncident.ended_by).
            await using var update = AccountSql.Command(db, "UPDATE dbo.raid_incidents SET status = N'resolved', ended_at = SYSUTCDATETIME(), ended_by = @by, last_event_at = SYSUTCDATETIME() WHERE id = @id;", null,
                ("id", incidentId), ("by", ClientCompatibility.UserId(http)));
            await update.ExecuteNonQueryAsync(ct);
            if (incident.GuildId is long gid)
            {
                var kind = EffectiveKind(incident);
                if (kind == RaidProtection.TypeJoinRaid) raidProtection.ResumeInvites(gid);
                else if (kind == RaidProtection.TypeDmRaid) raidProtection.ResumeDms(gid);
            }
            incident = incident with { EndedAt = DateTime.UtcNow, Status = "resolved" };
        }
        return Results.Json(await SerializeIncidentAsync(db, incident, 5, ct));
    }

    // ========================================================================
    // Rules
    // ========================================================================

    private sealed record StoredPolicy(bool Enabled, bool DryRun, bool ExemptStaff, bool ExemptBots, bool ExemptVerifiedEmail, int ExemptAccountAgeDays, string[] ExemptUserIds, string[] ExemptGuildIds, string? Action);

    private static StoredPolicy ReadStoredPolicy(JsonObject settings, AutomodPolicyCatalog.InstancePolicy policy)
    {
        var node = settings["Policies"]?[policy.Key] as JsonObject;
        static bool Flag(JsonObject? node, string name, bool fallback) => node?[name] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;
        static int Days(JsonObject? node) => node?["exemptAccountAgeDays"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0;
        static string[] Ids(JsonObject? node, string name)
        {
            if (node?[name] is not JsonArray array) return [];
            return array.Select(item => item?.GetValue<string>()).OfType<string>().ToArray();
        }
        var action = node?["action"]?.GetValue<string>();
        return new(
            Flag(node, "enabled", true),
            Flag(node, "dryRun", false),
            Flag(node, "exemptStaff", policy.ExemptStaff),
            Flag(node, "exemptBots", policy.ExemptBots),
            Flag(node, "exemptVerifiedEmail", false),
            Days(node),
            Ids(node, "exemptUserIds"),
            Ids(node, "exemptGuildIds"),
            string.IsNullOrEmpty(action) ? policy.DefaultAction : action);
    }

    private static bool HolderSwitch(JsonObject settings, AutomodPolicyCatalog.InstancePolicy policy, StoredPolicy stored)
    {
        if (!policy.HasHolder) return stored.Enabled;
        return settings["PolicySwitches"]?[policy.Key] is JsonValue value && value.TryGetValue<bool>(out var on) ? on : policy.HolderEnabled;
    }

    private static (bool Enabled, string? Action, object? Thresholds) EngineSwitch(AutomodPolicyCatalog.InstancePolicy policy, InstanceAutomod.AutomodConfig config, StoredPolicy stored, bool holderOn) => policy.Key switch
    {
        "flood" => (config.Flood.Enabled, config.Flood.Action, new { config.Flood.MessageLimit, config.Flood.WindowSeconds, config.Flood.ChannelLimit, config.Flood.ChannelWindowSeconds }),
        "duplicate" => (config.Duplicate.Enabled, config.Duplicate.Action, new { config.Duplicate.MinLength, config.Duplicate.ChannelLimit, config.Duplicate.AccountLimit, config.Duplicate.WindowSeconds }),
        "linkSpam" => (config.LinkSpam.Enabled, config.LinkSpam.Action, new { config.LinkSpam.InviteLimit, config.LinkSpam.LinkLimit, config.LinkSpam.WindowSeconds }),
        "mentionSpam" => (config.MentionSpam.Enabled, config.MentionSpam.Action, new { config.MentionSpam.MessageLimit, config.MentionSpam.WindowLimit, config.MentionSpam.WindowSeconds }),
        "everyoneSpam" => (config.EveryoneSpam.Enabled, config.EveryoneSpam.Action, new { config.EveryoneSpam.UnpermittedLimit, config.EveryoneSpam.PermittedLimit, config.EveryoneSpam.WindowSeconds }),
        "newAccountBurst" => (config.NewAccountBurst.Enabled, config.NewAccountBurst.Action, new { config.NewAccountBurst.AccountLimit, config.NewAccountBurst.MinLength, config.NewAccountBurst.WindowSeconds, config.NewAccountBurst.AccountAgeDays }),
        "duplicateAttachment" => (config.DuplicateAttachment.Enabled, config.DuplicateAttachment.Action, new { config.DuplicateAttachment.ChannelLimit, config.DuplicateAttachment.AccountLimit, config.DuplicateAttachment.MinBytes, config.DuplicateAttachment.WindowSeconds }),
        "dmSpam" => (config.DmSpam.Enabled, config.DmSpam.Action, new { config.DmSpam.OpenLimit, config.DmSpam.FriendRequestLimit, config.DmSpam.SameContentLimit, config.DmSpam.MinLength, config.DmSpam.WindowSeconds, config.DmSpam.NewAccountHours, config.DmSpam.NewAccountDmsPerHour }),
        _ => (holderOn, policy.Actions is null ? null : stored.Action, null),
    };

    private static object RuleDescriptor(AutomodPolicyCatalog.InstancePolicy policy, InstanceAutomod.AutomodConfig config, JsonObject settings, Dictionary<string, (long Hits, long DryRun, long Reversed, long Confirmed)> counts)
    {
        var stored = ReadStoredPolicy(settings, policy);
        var data = EngineSwitch(policy, config, stored, HolderSwitch(settings, policy, stored));
        long hits = 0, dry = 0, reversed = 0, confirmed = 0;
        foreach (var logRule in policy.LogRules)
        {
            var count = counts.GetValueOrDefault(logRule);
            hits += count.Hits;
            dry += count.DryRun;
            reversed += count.Reversed;
            confirmed += count.Confirmed;
        }
        return new
        {
            key = policy.Key,
            log_rules = policy.LogRules,
            section = policy.Section,
            enabled = data.Enabled,
            action = data.Action,
            actions = policy.Actions,
            exemptions = policy.Exemptions,
            policy = new
            {
                enabled = stored.Enabled,
                dryRun = stored.DryRun,
                exemptStaff = stored.ExemptStaff,
                exemptBots = stored.ExemptBots,
                exemptVerifiedEmail = stored.ExemptVerifiedEmail,
                exemptAccountAgeDays = stored.ExemptAccountAgeDays,
                exemptUserIds = stored.ExemptUserIds,
                exemptGuildIds = stored.ExemptGuildIds,
            },
            thresholds = data.Thresholds,
            counts = new { hits, dry_run = dry, false_positives = reversed, confirmed },
        };
    }

    private static async Task<IResult> GetRules(int? days, SpacebarDatabase database, CancellationToken ct)
    {
        var window = Math.Clamp(days ?? 7, 1, 90);
        await using var db = await database.OpenAsync(ct);
        var settings = await LoadSettingsAsync(db, ct);
        var config = ParseEngineConfig(settings);

        var counts = new Dictionary<string, (long, long, long, long)>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT [rule], COUNT(*), SUM(CASE WHEN would_action IS NOT NULL THEN 1 ELSE 0 END),
                   SUM(CASE WHEN reversed = 1 THEN 1 ELSE 0 END), SUM(CASE WHEN confirmed_at IS NOT NULL THEN 1 ELSE 0 END)
            FROM dbo.instance_automod_log WHERE created_at > @since GROUP BY [rule];
            """, null, ("since", DateTime.UtcNow.AddDays(-window))))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) counts[reader.GetString(0)] = (reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4));

        object Describe(AutomodPolicyCatalog.InstancePolicy policy) => RuleDescriptor(policy, config, settings, counts);
        // `rules` stays the eight engine-backed policies so the existing admin contract length holds.
        // `catalog` is the upstream 20-key list, including those eight, in AUTOMOD_POLICY_KEYS order.
        return Results.Json(new
        {
            days = window,
            rules = AutomodPolicyCatalog.Policies.Where(policy => policy.EngineSection is not null).Select(Describe),
            catalog = AutomodPolicyCatalog.Policies.Select(Describe),
            keyword_presets = AutomodPolicyCatalog.PresetCatalog(),
            triggers = AutomodPolicyCatalog.TriggerCatalog(),
            error_codes = AutomodPolicyCatalog.ErrorCatalog(),
        });
    }

    private static IResult? ReadPolicyPatch(JsonElement body, AutomodPolicyCatalog.InstancePolicy policy, JsonObject target)
    {
        static IResult Bad(string message) => Results.BadRequest(new { code = 50035, message });
        if (body.TryGetProperty("action", out var action))
        {
            var choices = policy.Actions;
            if (choices is null) return Bad("This rule has no action to choose");
            if (action.ValueKind != JsonValueKind.String || !choices.Contains(action.GetString())) return Bad("This rule can't take that action");
            target["action"] = action.GetString();
        }
        foreach (var name in new[] { "enabled", "dryRun", "exemptStaff", "exemptBots", "exemptVerifiedEmail" })
        {
            if (!body.TryGetProperty(name, out var value)) continue;
            if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return Bad("Invalid " + name);
            // Rules with a config switch keep policy.enabled independent of that switch.
            if (name == "enabled" && (policy.EngineSection is not null || policy.HasHolder)) continue;
            target[name] = value.GetBoolean();
        }
        if (body.TryGetProperty("exemptAccountAgeDays", out var days))
        {
            if (days.ValueKind != JsonValueKind.Number || !days.TryGetDouble(out var raw) || raw < 0 || raw > AutomodPolicyCatalog.MaxExemptAccountAgeDays)
                return Bad("Invalid exemptAccountAgeDays");
            target["exemptAccountAgeDays"] = (int)Math.Round(raw);
        }
        foreach (var (name, label) in new[] { ("exemptUserIds", "Exempt users"), ("exemptGuildIds", "Exempt servers") })
        {
            if (!body.TryGetProperty(name, out var list)) continue;
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > AutomodPolicyCatalog.MaxExemptIds) return Bad("Invalid " + name);
            var ids = new List<string>();
            foreach (var item in list.EnumerateArray())
            {
                var text = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                if (!AutomodPolicyCatalog.Snowflake(text)) return Bad($"{label} has an entry that isn't an ID: {(text ?? item.GetRawText()).Trim()[..Math.Min(40, (text ?? item.GetRawText()).Trim().Length)]}");
                if (!ids.Contains(text!)) ids.Add(text!);
            }
            target[name] = new JsonArray(ids.Select(id => JsonValue.Create(id)!).ToArray());
        }
        return null;
    }

    private static async Task<IResult> PatchRule(string ruleKey, JsonElement body, SpacebarDatabase database, CancellationToken ct)
    {
        var policy = AutomodPolicyCatalog.Find(ruleKey);
        if (policy is null) return Results.NotFound(new { code = 10041, message = "Unknown automod rule" });
        if (body.ValueKind != JsonValueKind.Object) return Results.BadRequest(new { code = 50035, message = "Invalid Form Body" });

        await using var db = await database.OpenAsync(ct);
        var settings = await LoadSettingsAsync(db, ct);
        var stored = ReadStoredPolicy(settings, policy);
        var patch = new JsonObject
        {
            ["enabled"] = stored.Enabled,
            ["dryRun"] = stored.DryRun,
            ["exemptStaff"] = stored.ExemptStaff,
            ["exemptBots"] = stored.ExemptBots,
            ["exemptVerifiedEmail"] = stored.ExemptVerifiedEmail,
            ["exemptAccountAgeDays"] = stored.ExemptAccountAgeDays,
            ["exemptUserIds"] = new JsonArray(stored.ExemptUserIds.Select(id => JsonValue.Create(id)!).ToArray()),
            ["exemptGuildIds"] = new JsonArray(stored.ExemptGuildIds.Select(id => JsonValue.Create(id)!).ToArray()),
        };
        if (stored.Action is not null) patch["action"] = stored.Action;
        if (ReadPolicyPatch(body, policy, patch) is { } error) return error;

        if (policy.EngineSection is not null)
        {
            var merged = new JsonObject();
            if (body.TryGetProperty("enabled", out var enabled) && enabled.ValueKind is JsonValueKind.True or JsonValueKind.False) merged["enabled"] = enabled.GetBoolean();
            if (patch["action"] is JsonValue actionValue && body.TryGetProperty("action", out _)) merged["action"] = actionValue.GetValue<string>();
            if (body.TryGetProperty("thresholds", out var thresholds) && thresholds.ValueKind == JsonValueKind.Object)
                foreach (var prop in thresholds.EnumerateObject()) merged[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
            MergeSection(settings, policy.EngineSection, merged.Deserialize<JsonElement>(), RuleFieldMap);
        }
        else if (policy.HasHolder && body.TryGetProperty("enabled", out var sw) && sw.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            var switches = settings["PolicySwitches"] as JsonObject ?? new JsonObject();
            settings["PolicySwitches"] = switches;
            switches[policy.Key] = sw.GetBoolean();
        }

        var bag = settings["Policies"] as JsonObject ?? new JsonObject();
        settings["Policies"] = bag;
        bag[policy.Key] = patch;
        await SaveSettingsAsync(db, null, settings, ct);

        var config = ParseEngineConfig(settings);
        var counts = new Dictionary<string, (long, long, long, long)>();
        return Results.Json(RuleDescriptor(policy, config, settings, counts));
    }

    // ========================================================================
    // Actions (instance_automod_log review queue)
    // ========================================================================

    private static async Task LogAutomodActionAsync(SqlConnection db, long? guildId, long? userId, long? incidentId, string? username,
        string rule, string action, string source, string? excerpt, int? deletedMessages, long? reportId, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO dbo.instance_automod_log (id, user_id, guild_id, [rule], action, source, matched_content, excerpt, incident_id, username, deleted_messages, report_id, created_at)
            VALUES (@id, @userId, @guildId, @rule, @action, @source, @content, @excerpt, @incidentId, @username, @deleted, @reportId, SYSUTCDATETIME());
            """;
        cmd.Parameters.AddWithValue("@id", snowflakes.Next());
        cmd.Parameters.AddWithValue("@userId", (object?)userId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@guildId", (object?)guildId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@rule", rule);
        cmd.Parameters.AddWithValue("@action", action);
        cmd.Parameters.AddWithValue("@source", source);
        cmd.Parameters.AddWithValue("@content", (object?)excerpt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@excerpt", (object?)(excerpt is { Length: > 500 } ? excerpt[..500] : excerpt) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@incidentId", (object?)incidentId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@username", (object?)username ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@deleted", (object?)deletedMessages ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@reportId", (object?)reportId ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static readonly string[] LogActions = ["suspend", "delete", "block", "log", "timeout", "disable", "ban", "hold", "flag"];

    private static async Task<IResult> GetActions(string? rule, string? action, [Microsoft.AspNetCore.Mvc.FromQuery(Name = "user_id")] string? userId, string? reversed, string? review, [Microsoft.AspNetCore.Mvc.FromQuery(Name = "dry_run")] string? dryRun,
        int? days, int? limit, int? offset, SpacebarDatabase database, CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 50, 1, 100);
        var skip = Math.Max(offset ?? 0, 0);
        var where = new List<string>();
        var pars = new List<(string, object?)>();

        if (RuleKeys.Contains(rule)) { where.Add("[rule] = @rule"); pars.Add(("rule", rule)); }
        if (LogActions.Contains(action)) { where.Add("action = @action"); pars.Add(("action", action)); }
        if (long.TryParse(userId, out var uid)) { where.Add("user_id = @userId"); pars.Add(("userId", uid)); }
        else if (!string.IsNullOrWhiteSpace(userId)) { where.Add("LOWER(username) = LOWER(@username)"); pars.Add(("username", userId!.TrimStart('@'))); }
        if (reversed == "yes") { where.Add("reversed = 1"); }
        if (reversed == "no") { where.Add("reversed = 0"); }
        if (dryRun == "yes") where.Add("would_action IS NOT NULL");
        if (days is > 0) { where.Add("created_at > @since"); pars.Add(("since", DateTime.UtcNow.AddDays(-Math.Min(days.Value, 365)))); }
        if (review == "yes") { where.Add("created_at > @reviewSince AND action <> N'log' AND reversed = 0 AND confirmed_at IS NULL"); pars.Add(("reviewSince", DateTime.UtcNow.AddDays(-1))); }

        var clause = where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "";
        await using var db = await database.OpenAsync(ct);
        var total = Convert.ToInt64(await AccountSql.Command(db, $"SELECT COUNT(*) FROM dbo.instance_automod_log {clause};", null, pars.ToArray()).ExecuteScalarAsync(ct));
        var listPars = new List<(string, object?)>(pars) { ("take", take), ("skip", skip) };
        await using var cmd = AccountSql.Command(db, $"""
            SELECT id, created_at, user_id, username, [rule], list_id, list_name, term, source, action, would_action, excerpt,
                   guild_id, channel_id, message_id, report_id, suspended_until, deleted_messages, violation_id, incident_id,
                   reversed, reversed_at, reversed_by, reversal, confirmed_at, confirmed_by
            FROM dbo.instance_automod_log {clause}
            ORDER BY created_at DESC, id DESC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
            """, null, listPars.ToArray());
        var actions = new List<object>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                actions.Add(new
                {
                    id = AccountSql.Id(reader.GetInt64(0)),
                    created_at = reader.GetDateTime(1),
                    user_id = reader.IsDBNull(2) ? null : AccountSql.Id(reader.GetInt64(2)),
                    username = reader.IsDBNull(3) ? null : reader.GetString(3),
                    rule = reader.GetString(4),
                    list_id = reader.IsDBNull(5) ? null : reader.GetString(5),
                    list_name = reader.IsDBNull(6) ? null : reader.GetString(6),
                    term = reader.IsDBNull(7) ? null : reader.GetString(7),
                    source = reader.GetString(8),
                    action = reader.GetString(9),
                    would_action = reader.IsDBNull(10) ? null : reader.GetString(10),
                    excerpt = reader.IsDBNull(11) ? null : reader.GetString(11),
                    guild_id = reader.IsDBNull(12) ? null : AccountSql.Id(reader.GetInt64(12)),
                    channel_id = reader.IsDBNull(13) ? null : AccountSql.Id(reader.GetInt64(13)),
                    message_id = reader.IsDBNull(14) ? null : AccountSql.Id(reader.GetInt64(14)),
                    report_id = reader.IsDBNull(15) ? null : AccountSql.Id(reader.GetInt64(15)),
                    suspended_until = reader.IsDBNull(16) ? null : (DateTime?)reader.GetDateTime(16),
                    deleted_messages = reader.IsDBNull(17) ? null : (int?)reader.GetInt32(17),
                    violation_id = reader.IsDBNull(18) ? null : AccountSql.Id(reader.GetInt64(18)),
                    incident_id = reader.IsDBNull(19) ? null : AccountSql.Id(reader.GetInt64(19)),
                    reversed = reader.GetBoolean(20),
                    reversed_at = reader.IsDBNull(21) ? null : (DateTime?)reader.GetDateTime(21),
                    reversed_by = reader.IsDBNull(22) ? null : AccountSql.Id(reader.GetInt64(22)),
                    reversal = reader.IsDBNull(23) ? null : reader.GetString(23),
                    confirmed_at = reader.IsDBNull(24) ? null : (DateTime?)reader.GetDateTime(24),
                    confirmed_by = reader.IsDBNull(25) ? null : AccountSql.Id(reader.GetInt64(25)),
                });
        return Results.Json(new { total, actions });
    }

    private static async Task<IResult> PostActionConfirm(long actionId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var row = await LoadActionRowAsync(db, actionId, ct);
        if (row is null) return Results.NotFound(new { code = 10041, message = "Unknown automod action" });
        if (row.Value.Reversed) return Results.BadRequest(new { code = 50035, message = "This action was already undone" });
        if (row.Value.ConfirmedAt is not null) return Results.BadRequest(new { code = 50035, message = "This action was already confirmed" });

        var actorId = ClientCompatibility.UserId(http);
        if (row.Value.UserId is long targetId && row.Value.Action == InstanceAutomod.ActionHold && targetId != actorId)
        {
            await using var merge = AccountSql.Command(db, """
                MERGE dbo.automod_user_state AS target USING (SELECT @id AS user_id) AS source ON target.user_id = source.user_id
                WHEN MATCHED THEN UPDATE SET join_status = N'rejected', updated_at = SYSUTCDATETIME()
                WHEN NOT MATCHED THEN INSERT (user_id, join_status) VALUES (@id, N'rejected');
                """, null, ("id", targetId));
            await merge.ExecuteNonQueryAsync(ct);
            await using var logout = AccountSql.Command(db, "DELETE FROM dbo.sessions WHERE is_admin_session = 0 AND user_id = @id;", null, ("id", targetId));
            await logout.ExecuteNonQueryAsync(ct);
        }
        await using var update = AccountSql.Command(db, "UPDATE dbo.instance_automod_log SET confirmed_at = SYSUTCDATETIME(), confirmed_by = @actor WHERE id = @id;", null, ("actor", actorId), ("id", actionId));
        await update.ExecuteNonQueryAsync(ct);
        return Results.NoContent();
    }

    private static readonly string[] Reversals = ["undo", "not_a_match", "false_positive"];

    private static async Task<IResult> PostActionReverse(long actionId, JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarEvents events, CancellationToken ct)
    {
        var reversal = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("reversal", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
        if (!Reversals.Contains(reversal)) return Results.BadRequest(new { code = 50035, message = "reversal must be one of: " + string.Join(", ", Reversals) });

        await using var db = await database.OpenAsync(ct);
        var row = await LoadActionRowAsync(db, actionId, ct);
        if (row is null) return Results.NotFound(new { code = 10041, message = "Unknown automod action" });
        if (row.Value.Reversed) return Results.BadRequest(new { code = 50035, message = "This action was already reversed" });
        if (row.Value.ConfirmedAt is not null) return Results.BadRequest(new { code = 50035, message = "This action was confirmed, so it can't be undone from the review queue" });

        var actorId = ClientCompatibility.UserId(http);
        await using var update = AccountSql.Command(db, """
            UPDATE dbo.instance_automod_log SET reversed = 1, reversed_by = @actor, reversed_at = SYSUTCDATETIME(),
                   reversal = @reversal, false_positive = CASE WHEN @reversal = N'false_positive' THEN 1 ELSE false_positive END
            WHERE id = @id;
            """, null, ("actor", actorId), ("reversal", reversal), ("id", actionId));
        await update.ExecuteNonQueryAsync(ct);

        if (row.Value.UserId is long targetId)
        {
            if (row.Value.SuspendedUntil is not null)
            {
                await using var clearSuspend = AccountSql.Command(db, "UPDATE dbo.automod_user_state SET suspended_until = NULL, updated_at = SYSUTCDATETIME() WHERE user_id = @id;", null, ("id", targetId));
                await clearSuspend.ExecuteNonQueryAsync(ct);
            }
            if (row.Value.Rule == "quarantine")
            {
                await using var clearQuarantine = AccountSql.Command(db, """
                    MERGE dbo.automod_user_state AS target USING (SELECT @id AS user_id) AS source ON target.user_id = source.user_id
                    WHEN MATCHED THEN UPDATE SET quarantine_cleared_at = SYSUTCDATETIME(), updated_at = SYSUTCDATETIME()
                    WHEN NOT MATCHED THEN INSERT (user_id, quarantine_cleared_at) VALUES (@id, SYSUTCDATETIME());
                    """, null, ("id", targetId));
                await clearQuarantine.ExecuteNonQueryAsync(ct);
            }
            events.PublishToUser(targetId, "USER_UPDATE", new { id = AccountSql.Id(targetId) });
        }
        return Results.NoContent();
    }

    private static async Task<(long? UserId, bool Reversed, DateTime? ConfirmedAt, string Action, string Rule, DateTime? SuspendedUntil)?> LoadActionRowAsync(SqlConnection db, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT user_id, reversed, confirmed_at, action, [rule], suspended_until FROM dbo.instance_automod_log WHERE id = @id;", null, ("id", id));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return (reader.IsDBNull(0) ? null : reader.GetInt64(0), reader.GetBoolean(1), reader.IsDBNull(2) ? null : reader.GetDateTime(2), reader.GetString(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetDateTime(5));
    }

    // ========================================================================
    // Appeals
    // ========================================================================

    private static readonly string[] AppealStatuses = ["pending", "accepted", "denied", "all"];

    private static async Task<IResult> GetAppeals(string? status, int? limit, int? offset, SpacebarDatabase database, CancellationToken ct)
    {
        var filter = AppealStatuses.Contains(status) ? status! : "pending";
        var take = Math.Clamp(limit ?? 50, 1, 100);
        var skip = Math.Max(offset ?? 0, 0);
        var where = filter == "all" ? "1=1" : "status = @status";

        await using var db = await database.OpenAsync(ct);
        var total = Convert.ToInt64(await AccountSql.Command(db, $"SELECT COUNT(*) FROM dbo.automod_appeals WHERE {where};", null, ("status", filter)).ExecuteScalarAsync(ct));
        await using var cmd = AccountSql.Command(db, $"""
            SELECT id, created_at, user_id, username, restriction, action_id, [rule], reason, message, status, resolved_at, resolved_by
            FROM dbo.automod_appeals WHERE {where} ORDER BY created_at DESC, id DESC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
            """, null, ("status", filter), ("skip", skip), ("take", take));
        var ids = new List<long>();
        var rows = new List<(long Id, DateTime CreatedAt, long UserId, string? Username, string Restriction, long? ActionId, string? Rule, string? Reason, string? Message, string Status, DateTime? ResolvedAt, long? ResolvedBy)>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var row = (reader.GetInt64(0), reader.GetDateTime(1), reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetString(4), reader.IsDBNull(5) ? null : (long?)reader.GetInt64(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8), reader.GetString(9),
                    reader.IsDBNull(10) ? null : (DateTime?)reader.GetDateTime(10), reader.IsDBNull(11) ? null : (long?)reader.GetInt64(11));
                rows.Add(row);
                ids.Add(row.Item3);
                if (row.Item12 is long resolvedBy) ids.Add(resolvedBy);
            }
        var summaries = await UserSummariesAsync(db, ids, ct);

        var appeals = rows.Select(row => (object)new
        {
            id = AccountSql.Id(row.Id), created_at = row.CreatedAt, user_id = AccountSql.Id(row.UserId), username = row.Username,
            user = summaries.GetValueOrDefault(row.UserId), restriction = row.Restriction, action_id = row.ActionId is null ? null : AccountSql.Id(row.ActionId.Value),
            rule = row.Rule, reason = row.Reason, message = row.Message, status = row.Status, resolved_at = row.ResolvedAt,
            resolved_by = row.ResolvedBy is null ? null : summaries.GetValueOrDefault(row.ResolvedBy.Value) ?? UserRef(row.ResolvedBy),
        });
        return Results.Json(new { total, appeals });
    }

    private static readonly string[] AppealDecisions = ["accept", "deny"];

    private static async Task<IResult> PostAppealDecision(long appealId, JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarEvents events, CancellationToken ct)
    {
        var decision = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("decision", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        if (!AppealDecisions.Contains(decision)) return Results.BadRequest(new { code = 50035, message = "decision must be accept or deny" });

        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, "SELECT user_id, restriction, action_id, status FROM dbo.automod_appeals WHERE id = @id;", null, ("id", appealId));
        long userId; string restriction; long? actionId; string status;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return Results.NotFound(new { code = 10041, message = "Unknown appeal" });
            userId = reader.GetInt64(0); restriction = reader.GetString(1); actionId = reader.IsDBNull(2) ? null : reader.GetInt64(2); status = reader.GetString(3);
        }
        if (status != "pending") return Results.BadRequest(new { code = 50035, message = "This appeal was already decided" });
        var actorId = ClientCompatibility.UserId(http);
        if (userId == actorId) return Results.Json(new { code = 50013, message = "You can't decide your own appeal" }, statusCode: 403);

        var accept = decision == "accept";
        await using var update = AccountSql.Command(db, "UPDATE dbo.automod_appeals SET status = @status, resolved_by = @actor, resolved_at = SYSUTCDATETIME() WHERE id = @id;",
            null, ("status", accept ? "accepted" : "denied"), ("actor", actorId), ("id", appealId));
        await update.ExecuteNonQueryAsync(ct);

        if (accept)
        {
            if (actionId is long aid)
            {
                await using var reverse = AccountSql.Command(db, """
                    UPDATE dbo.instance_automod_log SET reversed = 1, reversed_by = @actor, reversed_at = SYSUTCDATETIME(),
                           reversal = N'false_positive', false_positive = 1
                    WHERE id = @id AND reversed = 0;
                    """, null, ("actor", actorId), ("id", aid));
                await reverse.ExecuteNonQueryAsync(ct);
            }
            if (restriction == "suspended")
            {
                await using var clear = AccountSql.Command(db, "UPDATE dbo.automod_user_state SET suspended_until = NULL, updated_at = SYSUTCDATETIME() WHERE user_id = @id;", null, ("id", userId));
                await clear.ExecuteNonQueryAsync(ct);
            }
            else if (restriction == "disabled")
            {
                await using var enable = AccountSql.Command(db, "UPDATE dbo.users SET disabled = 0 WHERE id = @id;", null, ("id", userId));
                await enable.ExecuteNonQueryAsync(ct);
            }
            else if (restriction == "held")
            {
                await using var pend = AccountSql.Command(db, """
                    MERGE dbo.automod_user_state AS target USING (SELECT @id AS user_id) AS source ON target.user_id = source.user_id
                    WHEN MATCHED THEN UPDATE SET join_status = N'pending', updated_at = SYSUTCDATETIME()
                    WHEN NOT MATCHED THEN INSERT (user_id, join_status) VALUES (@id, N'pending');
                    """, null, ("id", userId));
                await pend.ExecuteNonQueryAsync(ct);
            }
            events.PublishToUser(userId, "USER_UPDATE", new { id = AccountSql.Id(userId) });
        }
        return Results.NoContent();
    }

    // ========================================================================
    // Reports
    // ========================================================================

    private static readonly string[] ReportStatuses = ["open", "resolved", "dismissed", "all"];

    private static async Task<object> DescribeReportAsync(SqlConnection db, long id, string type, string status, long? reporterId, long? reportedUserId,
        long? guildId, long? channelId, long? messageId, string? reason, string? snapshot, DateTime createdAt, long? resolvedBy, DateTime? resolvedAt, string? resolutionNote, long? violationId, CancellationToken ct)
    {
        var summaries = await UserSummariesAsync(db, new List<long?> { reporterId, reportedUserId, resolvedBy }.Where(x => x.HasValue).Select(x => x!.Value).ToList(), ct);
        return new
        {
            id = AccountSql.Id(id),
            type,
            status,
            reporter = reporterId is null ? null : summaries.GetValueOrDefault(reporterId.Value) ?? UserRef(reporterId),
            reported_user = reportedUserId is null ? null : summaries.GetValueOrDefault(reportedUserId.Value) ?? UserRef(reportedUserId),
            guild_id = guildId is null ? null : AccountSql.Id(guildId.Value),
            channel_id = channelId is null ? null : AccountSql.Id(channelId.Value),
            message_id = messageId is null ? null : AccountSql.Id(messageId.Value),
            reason,
            snapshot = snapshot is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(snapshot),
            created_at = createdAt,
            resolved_by = resolvedBy is null ? null : summaries.GetValueOrDefault(resolvedBy.Value) ?? UserRef(resolvedBy),
            resolved_at = resolvedAt,
            resolution_note = resolutionNote,
            violation_id = violationId is null ? null : AccountSql.Id(violationId.Value),
        };
    }

    private static async Task<IResult> GetReports(string? status, [Microsoft.AspNetCore.Mvc.FromQuery(Name = "user_id")] string? userId, int? limit, int? offset, SpacebarDatabase database, CancellationToken ct)
    {
        var filter = ReportStatuses.Contains(status) ? status! : "open";
        var take = Math.Clamp(limit ?? 50, 1, 100);
        var skip = Math.Max(offset ?? 0, 0);
        var targetUserId = long.TryParse(userId, out var uid) ? uid : (long?)null;

        var where = new List<string>();
        var pars = new List<(string, object?)>();
        if (filter != "all") { where.Add("status = @status"); pars.Add(("status", filter)); }
        if (targetUserId is not null) { where.Add("reported_user_id = @reportedUserId"); pars.Add(("reportedUserId", targetUserId.Value)); }
        var clause = where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "";

        await using var db = await database.OpenAsync(ct);
        var total = Convert.ToInt64(await AccountSql.Command(db, $"SELECT COUNT(*) FROM dbo.reports {clause};", null, pars.ToArray()).ExecuteScalarAsync(ct));
        var counts = new Dictionary<string, long>();
        await using (var countCmd = AccountSql.Command(db, "SELECT status, COUNT(*) FROM dbo.reports GROUP BY status;", null))
        await using (var reader = await countCmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) counts[reader.GetString(0)] = reader.GetInt32(1);

        var listPars = new List<(string, object?)>(pars) { ("skip", skip), ("take", take) };
        await using var cmd = AccountSql.Command(db, $"""
            SELECT id, type, status, reporter_id, reported_user_id, guild_id, channel_id, message_id, reason, snapshot, created_at, resolved_by, resolved_at, resolution_note, violation_id
            FROM dbo.reports {clause} ORDER BY created_at DESC, id DESC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
            """, null, listPars.ToArray());
        var reports = new List<object>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            var buffer = new List<object?[]>();
            while (await reader.ReadAsync(ct))
                buffer.Add([reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetInt64(3),
                    reader.IsDBNull(4) ? null : reader.GetInt64(4), reader.IsDBNull(5) ? null : reader.GetInt64(5), reader.IsDBNull(6) ? null : reader.GetInt64(6),
                    reader.IsDBNull(7) ? null : reader.GetInt64(7), reader.IsDBNull(8) ? null : reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetString(9),
                    reader.GetDateTime(10), reader.IsDBNull(11) ? null : reader.GetInt64(11), reader.IsDBNull(12) ? null : reader.GetDateTime(12),
                    reader.IsDBNull(13) ? null : reader.GetString(13), reader.IsDBNull(14) ? null : reader.GetInt64(14)]);
            await reader.CloseAsync();
            foreach (var row in buffer)
                reports.Add(await DescribeReportAsync(db, (long)row[0]!, (string)row[1]!, (string)row[2]!, (long?)row[3], (long?)row[4], (long?)row[5], (long?)row[6],
                    (long?)row[7], (string?)row[8], (string?)row[9], (DateTime)row[10]!, (long?)row[11], (DateTime?)row[12], (string?)row[13], (long?)row[14], ct));
        }
        return Results.Json(new { total, counts = ReportStatuses.Take(3).ToDictionary(s => s, s => counts.GetValueOrDefault(s)), reports });
    }

    private static async Task<(long Id, string Type, string Status, long? ReporterId, long? ReportedUserId, long? GuildId, long? ChannelId, long? MessageId, string? Reason, string? Snapshot, DateTime CreatedAt, long? ResolvedBy, DateTime? ResolvedAt, string? ResolutionNote, long? ViolationId)?> LoadReportAsync(SqlConnection db, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT id, type, status, reporter_id, reported_user_id, guild_id, channel_id, message_id, reason, snapshot, created_at, resolved_by, resolved_at, resolution_note, violation_id
            FROM dbo.reports WHERE id = @id;
            """, null, ("id", id));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return (reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetInt64(3), reader.IsDBNull(4) ? null : reader.GetInt64(4),
            reader.IsDBNull(5) ? null : reader.GetInt64(5), reader.IsDBNull(6) ? null : reader.GetInt64(6), reader.IsDBNull(7) ? null : reader.GetInt64(7),
            reader.IsDBNull(8) ? null : reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetString(9), reader.GetDateTime(10), reader.IsDBNull(11) ? null : reader.GetInt64(11),
            reader.IsDBNull(12) ? null : reader.GetDateTime(12), reader.IsDBNull(13) ? null : reader.GetString(13), reader.IsDBNull(14) ? null : reader.GetInt64(14));
    }

    private static async Task<IResult> GetReport(long reportId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var row = await LoadReportAsync(db, reportId, ct);
        if (row is null) return Results.NotFound(new { code = 10041, message = "Unknown report" });
        var r = row.Value;
        return Results.Json(await DescribeReportAsync(db, r.Id, r.Type, r.Status, r.ReporterId, r.ReportedUserId, r.GuildId, r.ChannelId, r.MessageId, r.Reason, r.Snapshot, r.CreatedAt, r.ResolvedBy, r.ResolvedAt, r.ResolutionNote, r.ViolationId, ct));
    }

    private static async Task<IResult> PatchReport(long reportId, JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarEvents events, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var row = await LoadReportAsync(db, reportId, ct);
        if (row is null) return Results.NotFound(new { code = 10041, message = "Unknown report" });
        var r = row.Value;

        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("delete_message", out var del) && del.ValueKind == JsonValueKind.True)
        {
            if (!await CanManageMessages(http, ct)) return Results.Json(new { code = 50013, message = "Deleting the reported message needs the MANAGE_MESSAGES right" }, statusCode: 403);
            if (r.MessageId is null || r.ChannelId is null) return Results.BadRequest(new { code = 50035, message = "This report isn't about a message" });
            if (r.ReportedUserId is long reported && !await CanActOnAsync(http, ClientCompatibility.UserId(http), reported, ct))
                return Results.Json(new { code = 50013, message = "You can't act on this account" }, statusCode: 403);
            await using var deleteCmd = AccountSql.Command(db, "DELETE FROM dbo.messages WHERE id = @mid AND channel_id = @cid;", null, ("mid", r.MessageId.Value), ("cid", r.ChannelId.Value));
            var affected = await deleteCmd.ExecuteNonQueryAsync(ct);
            if (affected > 0 && r.GuildId is long gid)
                events.PublishToGuild(gid, "MESSAGE_DELETE", new { id = AccountSql.Id(r.MessageId.Value), channel_id = AccountSql.Id(r.ChannelId.Value), guild_id = AccountSql.Id(gid) });
        }

        var includeRelated = false;
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("include_related", out var relatedFlag))
        {
            if (relatedFlag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return Results.BadRequest(new { code = 50035, message = "Invalid include_related" });
            includeRelated = relatedFlag.GetBoolean();
        }

        var updates = new List<string>();
        var pars = new List<(string, object?)> { ("id", reportId) };
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("resolution_note", out var note))
        {
            updates.Add("resolution_note = @note");
            pars.Add(("note", note.ValueKind == JsonValueKind.String ? note.GetString()?.Trim() : null));
        }
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("status", out var statusProp) && statusProp.ValueKind == JsonValueKind.String && ReportStatuses.Contains(statusProp.GetString()) && statusProp.GetString() != "all")
        {
            var newStatus = statusProp.GetString()!;
            updates.Add("status = @status");
            pars.Add(("status", newStatus));
            var actorId = ClientCompatibility.UserId(http);
            updates.Add("resolved_by = @resolvedBy");
            pars.Add(("resolvedBy", newStatus == "open" ? (object?)DBNull.Value : actorId));
            updates.Add("resolved_at = @resolvedAt");
            pars.Add(("resolvedAt", newStatus == "open" ? (object?)DBNull.Value : DateTime.UtcNow));
        }
        if (updates.Count > 0)
        {
            await using var update = AccountSql.Command(db, $"UPDATE dbo.reports SET {string.Join(", ", updates)} WHERE id = @id;", null, pars.ToArray());
            await update.ExecuteNonQueryAsync(ct);
        }
        // Upstream fans a non-open status out to other open reports on the same message, or
        // (when this report has no message) to other open user reports of the same account.
        if (includeRelated && body.TryGetProperty("status", out var fan) && fan.ValueKind == JsonValueKind.String && fan.GetString() is string fanStatus && fanStatus != "open" && ReportStatuses.Contains(fanStatus))
        {
            var noteSet = body.TryGetProperty("resolution_note", out var fanNote);
            var fanText = noteSet && fanNote.ValueKind == JsonValueKind.String ? fanNote.GetString()?.Trim() : null;
            await using var fanout = AccountSql.Command(db, """
                UPDATE dbo.reports SET status = @status, resolved_by = @actor, resolved_at = SYSUTCDATETIME(),
                       resolution_note = CASE WHEN @noteSet = 1 THEN @note ELSE resolution_note END
                WHERE status = N'open' AND id <> @id
                  AND ((@message IS NOT NULL AND message_id = @message)
                    OR (@message IS NULL AND reported_user_id = @user AND message_id IS NULL));
                """, null, ("status", fanStatus), ("actor", ClientCompatibility.UserId(http)), ("noteSet", noteSet), ("note", (object?)fanText ?? DBNull.Value),
                ("id", reportId), ("message", (object?)r.MessageId ?? DBNull.Value), ("user", (object?)r.ReportedUserId ?? DBNull.Value));
            await fanout.ExecuteNonQueryAsync(ct);
        }

        var updated = await LoadReportAsync(db, reportId, ct);
        var u = updated!.Value;
        return Results.Json(await DescribeReportAsync(db, u.Id, u.Type, u.Status, u.ReporterId, u.ReportedUserId, u.GuildId, u.ChannelId, u.MessageId, u.Reason, u.Snapshot, u.CreatedAt, u.ResolvedBy, u.ResolvedAt, u.ResolutionNote, u.ViolationId, ct));
    }

    private static async Task<IResult> PostReportViolation(long reportId, JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var row = await LoadReportAsync(db, reportId, ct);
        if (row is null) return Results.NotFound(new { code = 10041, message = "Unknown report" });
        var r = row.Value;
        if (r.ReportedUserId is null) return Results.BadRequest(new { code = 50035, message = "This report isn't about a user" });

        var actorId = ClientCompatibility.UserId(http);
        if (!await CanActOnAsync(http, actorId, r.ReportedUserId.Value, ct)) return Results.Json(new { code = 50013, message = "You can't act on this account" }, statusCode: 403);

        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("classification_type", out var classification) || classification.ValueKind != JsonValueKind.Number || !classification.TryGetInt32(out var kind) || kind < 1 ||
            !body.TryGetProperty("description", out var desc) || desc.ValueKind != JsonValueKind.String || desc.GetString()!.Trim().Length is 0 or > 2000)
            return Results.BadRequest(new { code = 50035, message = "A classification_type and description are required" });

        var actions = "[]";
        if (body.TryGetProperty("actions", out var supplied))
        {
            if (supplied.ValueKind != JsonValueKind.Array || supplied.GetArrayLength() > 10 || supplied.EnumerateArray().Any(a => a.ValueKind != JsonValueKind.Object || !a.TryGetProperty("action_type", out var t) || t.ValueKind != JsonValueKind.Number || !t.TryGetInt32(out var n) || n < 0 || (a.TryGetProperty("descriptions", out var ds) && (ds.ValueKind != JsonValueKind.Array || ds.GetArrayLength() > 10 || ds.EnumerateArray().Any(d => d.ValueKind != JsonValueKind.String || d.GetString()!.Length > 2000)))))
                return Results.BadRequest(new { code = 50035, message = "Invalid actions" });
            actions = supplied.GetRawText();
        }
        var now = DateTime.UtcNow;
        var expires = new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        if (body.TryGetProperty("expires_in_days", out var expiry) && expiry.ValueKind != JsonValueKind.Null)
        {
            if (expiry.ValueKind != JsonValueKind.Number || !expiry.TryGetDouble(out var days) || days < 1 || days >= (DateTime.MaxValue - now).TotalDays)
                return Results.BadRequest(new { code = 50035, message = "Invalid expires_in_days" });
            expires = now.AddDays(days);
        }
        var flagged = new JsonArray();
        if (r.MessageId is long mid && r.Snapshot is not null && JsonNode.Parse(r.Snapshot) is JsonObject snapshot)
        {
            var attachments = new JsonArray();
            if (snapshot["attachments"] is JsonArray files)
                foreach (var file in files.OfType<JsonObject>()) attachments.Add(new JsonObject { ["id"] = file["id"]?.DeepClone(), ["url"] = file["url"]?.DeepClone(), ["filename"] = file["filename"]?.DeepClone() });
            flagged.Add(new JsonObject { ["id"] = AccountSql.Id(mid), ["content"] = snapshot["content"]?.DeepClone() ?? "", ["attachments"] = attachments });
        }

        var violationId = snowflakes.Next();
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using (var insert = AccountSql.Command(db, """
            INSERT INTO dbo.user_violations (id, user_id, classification_type, description, actions, flagged_content, issued_by, expires_at)
            VALUES (@id,@user,@kind,@description,@actions,@flagged,@actor,@expires);
            INSERT INTO dbo.instance_automod_log (id,user_id,guild_id,[rule],action,source,report_id,violation_id)
            VALUES (@logId,@user,@guild,N'report',N'log',N'admin',@reportId,@id);
            """, tx, ("id", violationId), ("user", r.ReportedUserId.Value), ("kind", kind), ("description", desc.GetString()!.Trim()), ("actions", actions), ("flagged", flagged.ToJsonString()), ("actor", actorId), ("expires", expires), ("logId", snowflakes.Next()), ("guild", r.GuildId), ("reportId", reportId)))
            await insert.ExecuteNonQueryAsync(ct);
        await using (var resolveCmd = AccountSql.Command(db, """
            UPDATE dbo.reports SET status = N'resolved', resolved_by = @actor, resolved_at = SYSUTCDATETIME(), violation_id = @violationId
            WHERE id = @reportId OR (status = N'open' AND (message_id = @message OR (@message IS NULL AND reported_user_id = @user AND type = @type)));
            """, tx, ("reportId", reportId), ("message", r.MessageId), ("user", r.ReportedUserId.Value), ("type", r.Type), ("actor", actorId), ("violationId", violationId)))
            await resolveCmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);

        var updated = await LoadReportAsync(db, reportId, ct);
        var u = updated!.Value;
        return Results.Json(await DescribeReportAsync(db, u.Id, u.Type, u.Status, u.ReporterId, u.ReportedUserId, u.GuildId, u.ChannelId, u.MessageId, u.Reason, u.Snapshot, u.CreatedAt, u.ResolvedBy, u.ResolvedAt, u.ResolutionNote, u.ViolationId, ct), statusCode: 201);
    }

    // ========================================================================
    // IP bans (reuses dbo.instance_bans; no new table).
    // ========================================================================

    private static async Task<IResult> GetIps(string? q, int? limit, int? offset, IConfiguration configuration, SpacebarDatabase database, CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 50, 1, 100);
        var skip = Math.Max(offset ?? 0, 0);
        var filter = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        string? plain = null, hash = null;
        if (filter is not null)
        {
            if (!IPAddress.TryParse(filter, out _) && !IpIdentity.IsHash(filter))
                return Results.BadRequest(new { code = 50035, message = "q must be a full IPv4 or IPv6 address" });
            (plain, hash) = AddressKeys(configuration, filter);
        }

        await using var db = await database.OpenAsync(ct);
        const string match = "(@plain IS NULL AND @hash IS NULL OR last_seen_ip = @plain OR (@hash IS NOT NULL AND last_seen_ip = @hash))";
        var filterPars = new (string, object?)[] { ("plain", (object?)plain ?? DBNull.Value), ("hash", (object?)hash ?? DBNull.Value) };
        var total = Convert.ToInt64(await AccountSql.Command(db, $"""
            SELECT COUNT(*) FROM (SELECT last_seen_ip FROM dbo.sessions WHERE last_seen_ip IS NOT NULL AND {match} GROUP BY last_seen_ip) t;
            """, null, filterPars).ExecuteScalarAsync(ct));

        await using var cmd = AccountSql.Command(db, $"""
            SELECT last_seen_ip, COUNT(DISTINCT user_id) AS accounts
            FROM dbo.sessions WHERE last_seen_ip IS NOT NULL AND {match}
            GROUP BY last_seen_ip ORDER BY COUNT(DISTINCT user_id) DESC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
            """, null, [.. filterPars, ("skip", skip), ("take", take)]);
        var addresses = new List<object>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var stored = reader.GetString(0);
                addresses.Add(new { ip = ListedAddress(stored), fingerprint = ListedFingerprint(configuration, stored), accounts = reader.GetInt32(1) });
            }
        return Results.Json(new { total, addresses });
    }

    private static object SerializeBan(IConfiguration configuration, long id, string? ip, string reason, DateTime createdAt, bool propagated, long? userId, long? originBanId) => new
    {
        id = AccountSql.Id(id),
        ip = ListedAddress(ip),
        fingerprint = ListedFingerprint(configuration, ip),
        reason,
        created_at = createdAt,
        propagated,
        user_id = userId is null ? null : AccountSql.Id(userId.Value),
        origin_ban_id = originBanId is null ? null : AccountSql.Id(originBanId.Value),
    };

    private static readonly string[] IpBanKinds = ["all", "explicit", "spread"];

    private static async Task<IResult> GetIpBans(string? kind, string? q, int? limit, int? offset, IConfiguration configuration, SpacebarDatabase database, CancellationToken ct)
    {
        var kindFilter = kind ?? "all";
        if (!IpBanKinds.Contains(kindFilter)) return Results.BadRequest(new { code = 50035, message = "kind must be all, explicit or spread" });
        var address = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        string? plain = null, hash = null;
        if (address is not null)
        {
            if (!IPAddress.TryParse(address, out _) && !IpIdentity.IsHash(address))
                return Results.BadRequest(new { code = 50035, message = "q must be a full IPv4 or IPv6 address" });
            (plain, hash) = AddressKeys(configuration, address);
        }
        var take = Math.Clamp(limit ?? 50, 1, 100);
        var skip = Math.Max(offset ?? 0, 0);

        var where = new List<string> { "ip_address IS NOT NULL", "is_allowlisted = 0" };
        var pars = new List<(string, object?)>();
        if (kindFilter == "explicit") where.Add("is_from_other_instance_ban = 0");
        if (kindFilter == "spread") where.Add("is_from_other_instance_ban = 1");
        if (address is not null) { where.Add("(ip_address = @plain OR (@hash IS NOT NULL AND ip_address = @hash))"); pars.Add(("plain", plain)); pars.Add(("hash", hash)); }
        var clause = "WHERE " + string.Join(" AND ", where);

        await using var db = await database.OpenAsync(ct);
        var total = Convert.ToInt64(await AccountSql.Command(db, $"SELECT COUNT(*) FROM dbo.instance_bans {clause};", null, pars.ToArray()).ExecuteScalarAsync(ct));
        var explicitCount = Convert.ToInt64(await AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.instance_bans WHERE ip_address IS NOT NULL AND is_allowlisted = 0 AND is_from_other_instance_ban = 0;", null).ExecuteScalarAsync(ct));
        var spreadCount = Convert.ToInt64(await AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.instance_bans WHERE ip_address IS NOT NULL AND is_allowlisted = 0 AND is_from_other_instance_ban = 1;", null).ExecuteScalarAsync(ct));

        var listPars = new List<(string, object?)>(pars) { ("skip", skip), ("take", take) };
        await using var cmd = AccountSql.Command(db, $"""
            SELECT id, ip_address, reason, created_at, is_from_other_instance_ban, user_id, origin_instance_ban_id
            FROM dbo.instance_bans {clause} ORDER BY created_at DESC, id DESC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
            """, null, listPars.ToArray());
        var bans = new List<object?[]>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                bans.Add([reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2), reader.GetDateTime(3),
                    reader.GetBoolean(4), reader.IsDBNull(5) ? null : reader.GetInt64(5), reader.IsDBNull(6) ? null : reader.GetInt64(6)]);

        var userIds = bans.Select(b => (long?)b[5]).Where(x => x.HasValue).Select(x => x!.Value).ToList();
        var summaries = await UserSummariesAsync(db, userIds, ct);
        var banIds = bans.Select(b => (long)b[0]!).ToList();
        var spreadCounts = new Dictionary<long, long>();
        if (banIds.Count > 0)
        {
            var (placeholders, idPars) = InClause("b", banIds);
            await using var spreadCmd = AccountSql.Command(db, $"""
                SELECT origin_instance_ban_id, COUNT(*) FROM dbo.instance_bans WHERE origin_instance_ban_id IN ({placeholders}) GROUP BY origin_instance_ban_id;
                """, null, idPars);
            await using var reader = await spreadCmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) spreadCounts[reader.GetInt64(0)] = reader.GetInt32(1);
        }

        var result = bans.Select(row =>
        {
            var id = (long)row[0]!; var ip = (string?)row[1]; var reason = (string)row[2]!; var createdAt = (DateTime)row[3]!;
            var propagated = (bool)row[4]!; var userId = (long?)row[5]; var originId = (long?)row[6];
            return new
            {
                id = AccountSql.Id(id), ip = ListedAddress(ip), fingerprint = ListedFingerprint(configuration, ip),
                reason, created_at = createdAt, propagated, user = userId is null ? null : summaries.GetValueOrDefault(userId.Value) ?? UserRef(userId),
                origin_ban_id = originId is null ? null : AccountSql.Id(originId.Value), spread_count = spreadCounts.GetValueOrDefault(id),
            };
        });
        return Results.Json(new { total, counts = new { @explicit = explicitCount, spread = spreadCount }, bans = result });
    }

    private static async Task<IResult> PostIpBan(JsonElement body, HttpContext http, IConfiguration configuration, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("ip", out var ipProp) || ipProp.ValueKind != JsonValueKind.String)
            return Results.BadRequest(new { code = 50035, message = "ip is required" });
        var ip = ipProp.GetString()!.Trim();
        if (!IPAddress.TryParse(ip, out _)) return Results.BadRequest(new { code = 50035, message = "ip must be a full IPv4 or IPv6 address" });
        var (plain, hash) = AddressKeys(configuration, ip);
        var own = http.Connection.RemoteIpAddress?.ToString();
        if (plain == own || hash != null && hash == IpIdentity.Hash(configuration, own)) return Results.BadRequest(new { code = 50035, message = "You can't ban the address you are using" });

        await using var db = await database.OpenAsync(ct);
        await using var existingCmd = AccountSql.Command(db, "SELECT id, ip_address, reason, created_at, is_from_other_instance_ban, user_id, origin_instance_ban_id FROM dbo.instance_bans WHERE is_allowlisted = 0 AND (ip_address = @ip OR (@hash IS NOT NULL AND ip_address = @hash));", null, ("ip", plain ?? ip), ("hash", (object?)hash ?? DBNull.Value));
        await using (var reader = await existingCmd.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct))
                return Results.Json(SerializeBan(configuration, reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2), reader.GetDateTime(3), reader.GetBoolean(4), reader.IsDBNull(5) ? null : reader.GetInt64(5), reader.IsDBNull(6) ? null : reader.GetInt64(6)));

        var reason = body.TryGetProperty("reason", out var reasonProp) && reasonProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(reasonProp.GetString())
            ? reasonProp.GetString()!.Trim() : $"Banned from the admin dashboard by {AccountSql.Id(ClientCompatibility.UserId(http))}";
        var id = snowflakes.Next();
        await using var insert = AccountSql.Command(db, "INSERT INTO dbo.instance_bans (id, ip_address, reason) VALUES (@id, @ip, @reason);", null, ("id", id), ("ip", ip), ("reason", reason));
        await insert.ExecuteNonQueryAsync(ct);
        return Results.Json(SerializeBan(configuration, id, plain ?? ip, reason, DateTime.UtcNow, false, null, null), statusCode: 201);
    }

    private static async Task<(int Lifted, long Spread)> LiftIpBansAsync(SqlConnection db, IReadOnlyList<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return (0, 0);
        var (placeholders, pars) = InClause("id", ids);
        await using var existsCmd = AccountSql.Command(db, $"SELECT id FROM dbo.instance_bans WHERE id IN ({placeholders}) AND ip_address IS NOT NULL;", null, pars);
        var found = new List<long>();
        await using (var reader = await existsCmd.ExecuteReaderAsync(ct)) while (await reader.ReadAsync(ct)) found.Add(reader.GetInt64(0));
        if (found.Count == 0) return (0, 0);

        var (foundPlaceholders, foundPars) = InClause("f", found);
        await using var spreadDelete = AccountSql.Command(db, $"DELETE FROM dbo.instance_bans WHERE origin_instance_ban_id IN ({foundPlaceholders}) AND is_from_other_instance_ban = 1;", null, foundPars);
        var spread = await spreadDelete.ExecuteNonQueryAsync(ct);
        await using var mainDelete = AccountSql.Command(db, $"DELETE FROM dbo.instance_bans WHERE id IN ({foundPlaceholders});", null, foundPars);
        await mainDelete.ExecuteNonQueryAsync(ct);
        return (found.Count, spread);
    }

    private static async Task<IResult> DeleteIpBan(long banId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var (lifted, _) = await LiftIpBansAsync(db, [banId], ct);
        if (lifted == 0) return Results.NotFound(new { code = 10041, message = "Unknown IP ban" });
        return Results.NoContent();
    }

    private static async Task<IResult> PostIpBansLift(JsonElement body, IConfiguration configuration, SpacebarDatabase database, CancellationToken ct)
    {
        var ids = ParseIds(body, "ban_ids");
        if (ids.Length == 0) return Results.BadRequest(new { code = 50035, message = "ban_ids is required" });

        await using var db = await database.OpenAsync(ct);
        await using var existingCmd = AccountSql.Command(db, $"""
            SELECT id, ip_address, reason, created_at, is_from_other_instance_ban, user_id, origin_instance_ban_id
            FROM dbo.instance_bans WHERE id IN ({InClause("id", ids).Placeholders}) AND ip_address IS NOT NULL;
            """, null, InClause("id", ids).Params);
        var before = new List<object>();
        var foundIds = new HashSet<string>();
        await using (var reader = await existingCmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                before.Add(SerializeBan(configuration, reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2), reader.GetDateTime(3), reader.GetBoolean(4), reader.IsDBNull(5) ? null : reader.GetInt64(5), reader.IsDBNull(6) ? null : reader.GetInt64(6)));
                foundIds.Add(AccountSql.Id(reader.GetInt64(0)));
            }
        var (_, spread) = await LiftIpBansAsync(db, ids, ct);
        return Results.Json(new { lifted = before, missing = ids.Select(AccountSql.Id).Where(id => !foundIds.Contains(id)), spread_lifted = spread });
    }
}
