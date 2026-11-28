// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Spacebar.Server;

internal enum RateScope { Ip, Global, Error, Guild, Webhook, Channel, Login, Register, Capacity }

internal sealed partial class OperationRoutes
{
    private readonly Dictionary<string, string> paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConditionalWeakTable<RouteEndpoint, string> labels = new();

    internal OperationRoutes()
    {
        // Only ship-time strings can become labels. RawText is used as a lookup key, never emitted.
        using var stream = typeof(OperationRoutes).Assembly.GetManifestResourceStream("Spacebar.Server.Protocol.Assets.openapi.json")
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

    internal static (RateScope? Scope, long Major) Classify(PathString path)
    {
        if (path.StartsWithSegments("/api/auth/login")) return (RateScope.Login, 0);
        if (path.StartsWithSegments("/api/auth/register")) return (RateScope.Register, 0);
        RateScope scope;
        if (path.StartsWithSegments("/api/channels", out var rest)) scope = RateScope.Channel;
        else if (path.StartsWithSegments("/api/guilds", out rest)) scope = RateScope.Guild;
        else if (path.StartsWithSegments("/api/webhooks", out rest)) scope = RateScope.Webhook;
        else return (null, 0);
        var segment = rest.Value.AsSpan().TrimStart('/');
        if (segment.IsEmpty) return (null, 0); // the collection isn't mounted under /:id
        int end = segment.IndexOf('/');
        if (end >= 0) segment = segment[..end];
        return (scope, long.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0 ? id : 0);
    }

    internal static string Method(string value) => value switch
    {
        "GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE" or "OPTIONS" => value,
        _ => "OTHER"
    };
}
