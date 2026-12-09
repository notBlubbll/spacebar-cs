// SPDX-License-Identifier: AGPL-3.0-or-later
// New-account quarantine for DM/message paths, ported from discord-oss
// src/api/util/utility/quarantine.ts and src/util/util/Quarantine.ts.
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    private sealed record QuarantinePolicy(bool Enabled, int Hours, bool AllowLinks, bool AllowAttachments,
        bool AllowEmbeds, int MaxMentions, int MaxDms);

    // Upstream defaults (AutomodQuarantineConfiguration): disabled, 24h, links/files/embeds off,
    // 2 mentions, 3 DMs. Native admin settings keep the values in instance_automod_config.
    private static async Task<QuarantinePolicy> QuarantinePolicyAsync(Request r)
    {
        var json = await r.Scalar("SELECT settings FROM dbo.instance_automod_config WHERE id=1") as string;
        var root = string.IsNullOrEmpty(json) ? null : JsonNode.Parse(json) as JsonObject;
        JsonNode? At(params string[] path)
        {
            JsonNode? node = root;
            foreach (var part in path) node = (node as JsonObject)?[part];
            return node;
        }
        JsonNode? First(params string[][] paths)
        {
            foreach (var path in paths) if (At(path) is { } found) return found;
            return null;
        }
        bool Flag(bool fallback, params string[][] paths) =>
            First(paths) is JsonValue value && bool.TryParse(value.ToString(), out var parsed) ? parsed : fallback;
        int Number(int fallback, params string[][] paths) =>
            First(paths) is JsonValue value && int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;
        return new QuarantinePolicy(
            Flag(false, ["quarantine", "enabled"], ["Quarantine", "Enabled"], ["QuarantineEnabled"]),
            Math.Clamp(Number(24, ["quarantine", "hours"], ["QuarantineHours"]), 1, 720),
            Flag(false, ["quarantine", "allowLinks"], ["Quarantine", "AllowLinks"]),
            Flag(false, ["quarantine", "allowAttachments"], ["Quarantine", "AllowAttachments"]),
            Flag(false, ["quarantine", "allowEmbeds"], ["Quarantine", "AllowEmbeds"]),
            Math.Max(0, Number(2, ["quarantine", "maxMentions"], ["Quarantine", "MaxMentions"])),
            Math.Max(0, Number(3, ["quarantine", "maxDms"], ["Quarantine", "MaxDms"])));
    }

    private static async Task<(QuarantinePolicy Policy, DateTime Until)?> QuarantineAsync(Request r)
    {
        var policy = await QuarantinePolicyAsync(r);
        if (!policy.Enabled || policy.Hours <= 0) return null;
        if (await r.HasRight(1L << 9)) return null; // BYPASS_RATE_LIMITS
        var row = (await r.Rows("""
            SELECT u.created_at,u.bot,COALESCE(u.[system],0),s.quarantine_cleared_at
            FROM dbo.users u LEFT JOIN dbo.automod_user_state s ON s.user_id=u.id WHERE u.id=@u
            """, row => (Created: row.GetDateTime(0), Bot: row.GetBoolean(1), System: Convert.ToBoolean(row.GetValue(2), CultureInfo.InvariantCulture),
                Cleared: row.IsDBNull(3) ? (DateTime?)null : DateTime.SpecifyKind(row.GetDateTime(3), DateTimeKind.Utc)), ("@u", r.User))).FirstOrDefault();
        if (row.Created == default || row.Bot || row.System) return null;
        var now = DateTime.UtcNow;
        var ends = DateTime.SpecifyKind(row.Created, DateTimeKind.Utc).AddHours(policy.Hours);
        if (ends <= now || row.Cleared is DateTime cleared && cleared > now) return null;
        return (policy, ends);
    }

    private static readonly Regex QuarantineLink = new(@"https?://", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex QuarantineMention = new(@"<@[!&]?\d+>", RegexOptions.CultureInvariant);
    private static readonly Regex QuarantineEveryone = new(@"@(?:everyone|here)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string QuarantineMessage(string reason, QuarantinePolicy policy, DateTime until)
    {
        var what = reason switch
        {
            "links" => "post links",
            "attachments" => "upload files",
            "embeds" => "send embeds",
            "mentions" => $"mention more than {policy.MaxMentions} {(policy.MaxMentions == 1 ? "person" : "people")} or use @everyone",
            _ => $"start more than {policy.MaxDms} new direct message{(policy.MaxDms == 1 ? "" : "s")}",
        };
        return $"New accounts on this instance can't {what} for their first {policy.Hours} hours. This lifts on {until.ToString("R", CultureInfo.InvariantCulture)}, or sooner if a moderator clears your account.";
    }

    // quarantine.enforceQuarantine for a message: links, attachments, embeds or mentions.
    private static async Task EnforceQuarantineMessage(Request r, string content, int attachments, int embeds)
    {
        var state = await QuarantineAsync(r);
        if (state is null) return;
        var (policy, until) = state.Value;
        string? reason = null;
        if (!policy.AllowLinks && QuarantineLink.IsMatch(content)) reason = "links";
        else if (!policy.AllowAttachments && attachments > 0) reason = "attachments";
        else if (!policy.AllowEmbeds && embeds > 0) reason = "embeds";
        else
        {
            int mentions = QuarantineMention.Matches(content).Select(m => m.Value).Distinct(StringComparer.Ordinal).Count();
            if (QuarantineEveryone.IsMatch(content) || mentions > Math.Max(0, policy.MaxMentions)) reason = "mentions";
        }
        if (reason is null) return;
        throw new ChatError(400, 200000, QuarantineMessage(reason, policy, until));
    }

    // quarantine.enforceQuarantineDm: at most maxDms new DM conversations while quarantined.
    private static async Task EnforceQuarantineDm(Request r)
    {
        var state = await QuarantineAsync(r);
        if (state is null) return;
        var (policy, until) = state.Value;
        if (policy.MaxDms > 0)
        {
            int count = Convert.ToInt32(await r.Scalar("""
                SELECT COUNT(DISTINCT c.id) FROM dbo.channels c JOIN dbo.recipients rc ON rc.channel_id=c.id
                WHERE rc.user_id=@u AND c.type IN (1,3) AND c.created_at>=DATEADD(hour,-@hours,SYSUTCDATETIME())
                """, ("@u", r.User), ("@hours", policy.Hours)), CultureInfo.InvariantCulture);
            if (count < policy.MaxDms) return;
        }
        throw new ChatError(429, 40003, QuarantineMessage("dms", policy, until));
    }
}
