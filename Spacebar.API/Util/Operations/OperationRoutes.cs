// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Spacebar.Server;

internal enum RateScope { Ip, Global, Error, Guild, GuildCreate, Webhook, Channel, User, UserProfile, Invite, Application, Expression, Interaction, Oauth2, Report, ReadState, Stream, Connection, DomainConnection, Attachment, InstanceInvite, Billing, Login, Register, Phone, AgeAppealStatus, AgeWallet, GamesDetectable, ErrorProxy, Identify, Ping, Cap, Capacity, E2eeChannel, E2eeEmbeds, E2eeKeysQuery, E2eeSoundmoji, Anonymous }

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
    internal static (RateScope? Scope, long Major, string? Bucket) Classify(PathString path, string method)
    {
        // Contracts and clients call the versioned API (/api/v9/...); upstream's path-based
        // buckets are defined without the version segment, so strip it before classifying.
        var raw = path.Value ?? string.Empty;
        var versionMatch = System.Text.RegularExpressions.Regex.Match(raw, "^/api/v[0-9]+", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (versionMatch.Success) path = new PathString("/api" + raw.Substring(versionMatch.Length));
        // RateLimit.ts anonymousRouteLimits: /error-reporting-proxy is onlyIp, 15/30s, every method.
        if (path.StartsWithSegments("/error-reporting-proxy")) return (RateScope.ErrorProxy, 0, null);
        // RateLimit.ts anonymousRouteLimits: /- and /ping, onlyIp, 60/30s.
        if (path.StartsWithSegments("/api/ping")) return (RateScope.Ping, 0, null);
        // RateLimit.ts anonymousRouteLimits: /auth/cap, onlyIp, 60/30s.
        if (path.StartsWithSegments("/api/auth/cap")) return (RateScope.Cap, 0, null);
        // RateLimit.ts anonymousRouteLimits: the remaining anonymous families. Each is its own
        // bucket upstream (no explicit bucket id, so routeBucket keys it by method+path).
        if (path.StartsWithSegments("/api/auth/captcha")) return Anonymous("POST auth/captcha");
        if (path.StartsWithSegments("/api/auth/fingerprint")) return Anonymous("POST auth/fingerprint");
        if (path.StartsWithSegments("/api/auth/location-metadata")) return Anonymous("POST auth/location-metadata");
        if (path.StartsWithSegments("/api/apex/experiments") || path.StartsWithSegments("/api/experiments")) return Anonymous("GET apex/experiments");
        if (path.StartsWithSegments("/api/auth/password/validate")) return Anonymous("POST auth/password/validate");
        if (path.StartsWithSegments("/api/unique-username")) return Anonymous("GET unique-username");
        if (path.StartsWithSegments("/api/data-packages")) return Anonymous("GET data-packages");
        if (path.StartsWithSegments("/api/oembed")) return Anonymous("GET oembed");
        if (path.StartsWithSegments("/api/science") || path.StartsWithSegments("/api/track")) return Anonymous("POST science/track");
        if (path.StartsWithSegments("/api/auth/pride-badges")) return Anonymous("GET auth/pride-badges");
        if (path.StartsWithSegments("/api/auth/instance-invite")) return Anonymous("GET auth/instance-invite");
        if (path.StartsWithSegments("/api/invites") && method == "GET") return Anonymous("GET invites/:code");
        if (path.StartsWithSegments("/api/connections") && method == "GET") return Anonymous("GET connections");
        if (path.StartsWithSegments("/api/auth/login")) return (RateScope.Login, 0, null);
        // The upstream login limiter also mounts every other credential/MFA recovery route.
        if (path.StartsWithSegments("/api/auth/appeal") || path.StartsWithSegments("/api/auth/mfa")
            || path.StartsWithSegments("/api/mfa/finish") || path.StartsWithSegments("/api/auth/conditional")
            || path.StartsWithSegments("/api/auth/passwordless") || path.StartsWithSegments("/api/auth/forgot")
            || path.StartsWithSegments("/api/auth/reset") || path.StartsWithSegments("/api/auth/verify")) return (RateScope.Login, 0, null);
        if (path.StartsWithSegments("/api/auth/register")) return (RateScope.Register, 0, null);
        if (path.StartsWithSegments("/api/auth/logout") || path.StartsWithSegments("/api/auth/sessions")
            || path.StartsWithSegments("/api/messages")) return (RateScope.User, 0, null);
        if (path.StartsWithSegments("/api/users/@me/billing")) return (RateScope.Billing, 0, null);
        if (path.StartsWithSegments("/api/users/@me/phone")) return (RateScope.Phone, 0, null);
        if (path.StartsWithSegments("/api/phone-verifications")) return (RateScope.Phone, 0, null);
        if (path.StartsWithSegments("/api/users/@me/connections")) return (RateScope.DomainConnection, 0, null);
        if (path.StartsWithSegments("/api/users/@me/instance-invites")) return (RateScope.InstanceInvite, 0, null);
        if (path.StartsWithSegments("/api/applications")) return (RateScope.Application, 0, null);
        if (path.StartsWithSegments("/api/teams") || path.StartsWithSegments("/api/oauth2/applications")) return (RateScope.Application, 0, null);
        if (path.StartsWithSegments("/api/interactions")) return (RateScope.Interaction, 0, null);
        if (path.StartsWithSegments("/api/oauth2")) return (RateScope.Oauth2, 0, null);
        if (path.StartsWithSegments("/api/reporting")) return (RateScope.Report, 0, null);
        if (path.StartsWithSegments("/api/safety-hub", out var safety) && method == "POST")
        {
            // discord-oss RateLimit.ts mounts its report limiter on "/safety-hub" writes but exempts
            // the suspended age-verification endpoints from it, giving them their own anonymous
            // route limits instead (anonymousRouteLimits): check-verification is the age-appeal-status
            // bucket (12/60s) and the two google-wallet calls share the age-wallet bucket (12/300s),
            // all onlyIp and POST-only. Native has no generic safety-hub limiter, so only the
            // exempt paths need classification.
            if (safety.Value.Equals("/suspended/check-verification/v2", StringComparison.OrdinalIgnoreCase)) return (RateScope.AgeAppealStatus, 0, null);
            if (safety.Value.Equals("/suspended/google-wallet/start", StringComparison.OrdinalIgnoreCase)
                || safety.Value.Equals("/suspended/google-wallet/verify", StringComparison.OrdinalIgnoreCase)) return (RateScope.AgeWallet, 0, null);
        }
        // anonymousRouteLimits: the detectable-executables download is an anonymous IP bucket
        // (onlyIp, GET-only, 10 requests / 60s) rather than part of any resource family.
        if (path.StartsWithSegments("/api/games/detectable/executables") && method == "GET") return (RateScope.GamesDetectable, 0, null);
        if (path.StartsWithSegments("/api/read-states")) return (RateScope.ReadState, 0, null);
        if (path.StartsWithSegments("/api/streams")) return (RateScope.Stream, 0, null);
        if (path.StartsWithSegments("/api/connections")) return (RateScope.Connection, 0, null);
        if (path.StartsWithSegments("/api/attachments")) return (RateScope.Attachment, 0, null);
        // discord-oss e2eeRateLimit buckets (src/api/routes/e2ee/**, channels/#channel_id/e2ee.ts).
        if (path.StartsWithSegments("/api/e2ee", out var e2ee) && method == "POST")
        {
            if (e2ee.Value.StartsWith("/keys/query", StringComparison.OrdinalIgnoreCase)) return (RateScope.E2eeKeysQuery, 0, null);
            if (e2ee.Value.StartsWith("/embeds", StringComparison.OrdinalIgnoreCase)) return (RateScope.E2eeEmbeds, 0, null);
            if (e2ee.Value.StartsWith("/soundmoji", StringComparison.OrdinalIgnoreCase)) return (RateScope.E2eeSoundmoji, 0, null);
        }
        if (path.StartsWithSegments("/api/users", out var users))
        {
            // A profile read is its own, stricter bucket; every other user path shares the general
            // user bucket. Both are keyed by the path label, not the target account.
            var after = users.Value.AsSpan().TrimStart('/');
            int split = after.IndexOf('/');
            return (split >= 0 && after[(split + 1)..].StartsWith("profile") ? RateScope.UserProfile : RateScope.User, 0, null);
        }
        RateScope scope;
        if (path.StartsWithSegments("/api/guilds", out var rest))
        {
            var segment = rest.Value.AsSpan().TrimStart('/');
            int first = segment.IndexOf('/');
            var head = first >= 0 ? segment[..first] : segment;
            if (head is "templates")
            {
                // POST /guilds/templates is the guild-create limiter; GET is its own 15/30 bucket.
                if (method == "POST") return (RateScope.GuildCreate, 0, null);
                return Anonymous("GET guilds/templates/:code");
            }
            if (head is "emojis" or "stickers" or "soundboard-sounds") return (RateScope.Expression, 0, null);
            if (segment.IsEmpty) return (method is "POST" ? RateScope.GuildCreate : null, 0, null); // no id: the collection
            // GET /guilds/:id/widget.json|widget.png|shield.svg share one anonymous widget bucket.
            if (method == "GET" && (segment.EndsWith("/widget.json") || segment.EndsWith("/widget.png") || segment.EndsWith("/shield.svg")))
                return Anonymous("guild-widget");
            scope = RateScope.Guild;
        }
        else if (path.StartsWithSegments("/api/stage-instances", out rest)) scope = RateScope.Channel;
        else if (path.StartsWithSegments("/api/channels", out rest))
        {
            if (method == "PUT" && (rest.Value ?? "").EndsWith("/e2ee", StringComparison.OrdinalIgnoreCase))
                return (RateScope.E2eeChannel, 0, null);
            scope = RateScope.Channel;
        }
        else if (path.StartsWithSegments("/api/webhooks", out rest)) scope = RateScope.Webhook;
        else if (path.StartsWithSegments("/api/gateway") || path.StartsWithSegments("/api/download")
            || path.StartsWithSegments("/api/updates") || path.StartsWithSegments("/api/incidents")
            || path.StartsWithSegments("/api/scheduled-maintenances") || path.StartsWithSegments("/api/status")
            || path.StartsWithSegments("/api/policies")) return Anonymous("GET status/policies");
        else return (null, 0, null);
        var segment2 = rest.Value.AsSpan().TrimStart('/');
        if (segment2.IsEmpty) return (null, 0, null); // the collection isn't mounted under /:id
        int end = segment2.IndexOf('/');
        if (end >= 0) segment2 = segment2[..end];
        return (scope, long.TryParse(segment2, NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0 ? id : 0, null);

        static (RateScope? Scope, long Major, string? Bucket) Anonymous(string bucket) => (RateScope.Anonymous, 0, bucket);
    }

    internal static string Method(string value) => value switch
    {
        "GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE" or "OPTIONS" => value,
        _ => "OTHER"
    };
}
