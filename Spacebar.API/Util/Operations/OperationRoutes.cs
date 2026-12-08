// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Spacebar.Server;

internal enum RateScope { Ip, Global, Error, Guild, GuildCreate, Webhook, Channel, User, UserProfile, Invite, Application, Expression, Interaction, Oauth2, Report, ReadState, Stream, Connection, DomainConnection, Attachment, InstanceInvite, Login, Register, Phone, AgeAppealStatus, AgeWallet, GamesDetectable, ErrorProxy, Identify, Ping, Cap, Capacity }

internal sealed partial class OperationRoutes
{
    private readonly Dictionary<string, string> paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConditionalWeakTable<RouteEndpoint, string> labels = new();

    internal OperationRoutes()
    {
        // Only ship-time strings can become labels. RawText is used as a lookup key, never emitted.
        using var stream = typeof(OperationRoutes).Assembly.GetManifestResourceStream("Spacebar.Server.API.Resources.Assets.openapi.json")
            ?? throw new InvalidDataException("Missing embedded OpenAPI route allowlist.");
        using var document = JsonDocument.Parse(stream);
        foreach (var item in document.RootElement.GetProperty("paths").EnumerateObject())
        {
            string canonical = item.Name.TrimEnd('/');
            paths.TryAdd(Shape(canonical), canonical);
        }
        foreach (var path in new[] { "/", "/metrics", "/gateway", "/api/metrics", "/api/metrics/v2", "/api/channels/{channel_id}/messages", "/imageproxy/{hash}/{size}/{url}" })
            paths.TryAdd(Shape(path), path);
    }

    [GeneratedRegex(@"\{[^{}]+\}", RegexOptions.CultureInvariant)]
    private static partial Regex Parameter();
    private static string Shape(string path) => Parameter().Replace(path.TrimEnd('/'), "{}");

    internal string Label(HttpContext http) => http.GetEndpoint() is RouteEndpoint route
        ? labels.GetValue(route, r => paths.GetValueOrDefault(Shape(r.RoutePattern.RawText ?? "<unknown>"), "other")) : "unmatched";

    // The route categories mirror the fork's RouteRateLimit configuration (subconfigurations/limits/
    // ratelimits/Route.ts): one bucket per mounted resource family, keyed by the parent id where the
    // mount carries one. Every category named here exists in Protocol/Assets/limits.json. Upstream
    // mounts its guild/webhook/channel limiters under "/:id", so the plain collection paths have no
    // route limiter of their own -- except the guild creation POST, which is its own bucket.
    internal static (RateScope? Scope, long Major) Classify(PathString path, string method)
    {
        // Contracts and clients call the versioned API (/api/v9/...); upstream's path-based
        // buckets are defined without the version segment, so strip it before classifying.
        var raw = path.Value ?? string.Empty;
        var versionMatch = System.Text.RegularExpressions.Regex.Match(raw, "^/api/v[0-9]+", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (versionMatch.Success) path = new PathString("/api" + raw.Substring(versionMatch.Length));
        // RateLimit.ts anonymousRouteLimits: /error-reporting-proxy is onlyIp, 15/30s, every method.
        if (path.StartsWithSegments("/error-reporting-proxy")) return (RateScope.ErrorProxy, 0);
        // RateLimit.ts anonymousRouteLimits: /- and /ping, onlyIp, 60/30s.
        if (path.StartsWithSegments("/api/ping")) return (RateScope.Ping, 0);
        // RateLimit.ts anonymousRouteLimits: /auth/cap, onlyIp, 60/30s.
        if (path.StartsWithSegments("/api/auth/cap")) return (RateScope.Cap, 0);
        if (path.StartsWithSegments("/api/auth/login")) return (RateScope.Login, 0);
        if (path.StartsWithSegments("/api/auth/register")) return (RateScope.Register, 0);
        if (path.StartsWithSegments("/api/users/@me/phone")) return (RateScope.Phone, 0);
        if (path.StartsWithSegments("/api/phone-verifications")) return (RateScope.Phone, 0);
        if (path.StartsWithSegments("/api/users/@me/connections")) return (RateScope.DomainConnection, 0);
        if (path.StartsWithSegments("/api/invites")) return (RateScope.Invite, 0);
        if (path.StartsWithSegments("/api/applications")) return (RateScope.Application, 0);
        if (path.StartsWithSegments("/api/interactions")) return (RateScope.Interaction, 0);
        if (path.StartsWithSegments("/api/oauth2")) return (RateScope.Oauth2, 0);
        if (path.StartsWithSegments("/api/reporting")) return (RateScope.Report, 0);
        if (path.StartsWithSegments("/api/safety-hub", out var safety) && method == "POST")
        {
            // discord-oss RateLimit.ts mounts its report limiter on "/safety-hub" writes but exempts
            // the suspended age-verification endpoints from it, giving them their own anonymous
            // route limits instead (anonymousRouteLimits): check-verification is the age-appeal-status
            // bucket (12/60s) and the two google-wallet calls share the age-wallet bucket (12/300s),
            // all onlyIp and POST-only. Native has no generic safety-hub limiter, so only the
            // exempt paths need classification.
            if (safety.Value.Equals("/suspended/check-verification/v2", StringComparison.OrdinalIgnoreCase)) return (RateScope.AgeAppealStatus, 0);
            if (safety.Value.Equals("/suspended/google-wallet/start", StringComparison.OrdinalIgnoreCase)
                || safety.Value.Equals("/suspended/google-wallet/verify", StringComparison.OrdinalIgnoreCase)) return (RateScope.AgeWallet, 0);
        }
        // anonymousRouteLimits: the detectable-executables download is an anonymous IP bucket
        // (onlyIp, GET-only, 10 requests / 60s) rather than part of any resource family.
        if (path.StartsWithSegments("/api/games/detectable/executables") && method == "GET") return (RateScope.GamesDetectable, 0);
        if (path.StartsWithSegments("/api/read-states")) return (RateScope.ReadState, 0);
        if (path.StartsWithSegments("/api/streams")) return (RateScope.Stream, 0);
        if (path.StartsWithSegments("/api/connections")) return (RateScope.Connection, 0);
        if (path.StartsWithSegments("/api/attachments")) return (RateScope.Attachment, 0);
        if (path.StartsWithSegments("/api/instance-invites")) return (RateScope.InstanceInvite, 0);
        if (path.StartsWithSegments("/api/users", out var users))
        {
            // A profile read is its own, stricter bucket; every other user path shares the general
            // user bucket. Both are keyed by the path label, not the target account.
            var after = users.Value.AsSpan().TrimStart('/');
            int split = after.IndexOf('/');
            return (split >= 0 && after[(split + 1)..].StartsWith("profile") ? RateScope.UserProfile : RateScope.User, 0);
        }
        RateScope scope;
        if (path.StartsWithSegments("/api/guilds", out var rest))
        {
            var segment = rest.Value.AsSpan().TrimStart('/');
            int first = segment.IndexOf('/');
            var head = first >= 0 ? segment[..first] : segment;
            if (head is "emojis" or "stickers" or "soundboard-sounds") return (RateScope.Expression, 0);
            if (segment.IsEmpty) return (method is "POST" ? RateScope.GuildCreate : null, 0); // no id: the collection
            scope = RateScope.Guild;
        }
        else if (path.StartsWithSegments("/api/channels", out rest)) scope = RateScope.Channel;
        else if (path.StartsWithSegments("/api/webhooks", out rest)) scope = RateScope.Webhook;
        else return (null, 0);
        var segment2 = rest.Value.AsSpan().TrimStart('/');
        if (segment2.IsEmpty) return (null, 0); // the collection isn't mounted under /:id
        int end = segment2.IndexOf('/');
        if (end >= 0) segment2 = segment2[..end];
        return (scope, long.TryParse(segment2, NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0 ? id : 0);
    }

    internal static string Method(string value) => value switch
    {
        "GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE" or "OPTIONS" => value,
        _ => "OTHER"
    };
}
