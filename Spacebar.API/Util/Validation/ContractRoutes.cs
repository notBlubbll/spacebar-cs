// SPDX-License-Identifier: AGPL-3.0-or-later
// Schema bindings derived from spacebarchat/server fb69198a, scripts/openapi.js and src/api/routes.
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Routing.Patterns;

namespace Spacebar.Server;

internal sealed record RouteContract(string Path, string? Schema, bool RequiredAuth, bool StripAll = false,
    bool StripMessageFields = false, bool UnwrapPayload = false)
{
    internal string[] Segments { get; } = Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
}

internal sealed class ContractRoutes
{
    private readonly Dictionary<(string Method, string Path), RouteContract> contracts = new();
    private readonly ConcurrentDictionary<(RouteEndpoint, string), RouteContract[]> registered = new();
    internal IEnumerable<string> SchemaNames => contracts.Values.Select(c => c.Schema).OfType<string>().Distinct();

    internal ContractRoutes()
    {
        using var doc = Asset("openapi.json");
        foreach (var path in doc.RootElement.GetProperty("paths").EnumerateObject())
        foreach (var op in path.Value.EnumerateObject())
        {
            if (!op.Value.TryGetProperty("security", out var security)) continue;
            var auth = security.GetArrayLength() > 0 && security.EnumerateArray().All(s => s.TryGetProperty("bearer", out _));
            string? name = null;
            if (op.Value.TryGetProperty("requestBody", out var body))
            {
                var reference = body.GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString()!;
                const string prefix = "#/components/schemas/";
                if (!reference.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidDataException($"Unexpected request schema: {reference}");
                name = reference[prefix.Length..];
                if (name == "SettingsProtoUpdateJsonSchema") name = null; // Ignored for validation, still authenticated.
            }
            var key = (op.Name.ToUpperInvariant(), path.Name.TrimEnd('/'));
            contracts.Add(key, new(key.Item2, name, auth));
        }

        // The upstream route extractor attributed messages/ack to threads and omitted the
        // collection POST. Body validation is defined by the mounted router, not that artifact.
        const string messages = "/api/channels/{channel_id}/messages";
        contracts.Remove(("GET", "/api/channels/{channel_id}/threads"));
        contracts.Add(("GET", messages), new(messages, null, true));
        contracts.Remove(("DELETE", "/api/channels/{channel_id}/threads/ack"));
        contracts.Add(("DELETE", messages + "/ack"), new(messages + "/ack", "AcknowledgeDeleteSchema", true));
        contracts.Add(("POST", messages), new(messages, "MessageCreateSchema", true, StripMessageFields: true, UnwrapPayload: true));
        // greet.ts feeds the same message-create parser, and the native handler is SendMessage
        // (it enforces exactly one sticker). The pinned GreetRequestSchema only lists
        // sticker_ids/allowed_mentions/message_reference, but the official client also sends
        // the usual content/nonce/tts fields, so validate the body as a message create.
        var greet = ("POST", "/api/channels/{channel_id}/greet");
        if (contracts.TryGetValue(greet, out var greetContract)) contracts[greet] = greetContract with { Schema = "MessageCreateSchema" };

        const string hook = "/api/webhooks/{webhook_id}/{webhook_token}";
        foreach (var key in new[] { ("PUT", messages + "/{message_id}"), ("POST", "/api/channels/{channel_id}/threads"),
                     ("POST", "/api/channels/{channel_id}/post-data"), ("POST", hook) })
            if (contracts.TryGetValue(key, out var contract)) contracts[key] = contract with { UnwrapPayload = true, StripAll = key == ("POST", hook) };
        // fb69198a's GitHub adapter (routes/webhooks/#webhook_id/#token/github.ts) translates
        // the untyped upstream payload itself; WebhookExecuteSchema never applies to it.
        contracts.Remove(("POST", hook + "/github"));
        var callback = ("POST", "/api/interactions/{interaction_id}/{interaction_token}/callback");
        contracts[callback] = contracts[callback] with { StripAll = true };
        // reset.ts reads optional MFA fields (ticket, code, method) that the pinned
        // PasswordResetSchema does not declare. The handler validates token/password itself.
        var reset = ("POST", "/api/auth/reset");
        if (contracts.TryGetValue(reset, out var resetContract)) contracts[reset] = resetContract with { Schema = null };
        // The pinned UserModifySchema omits theme_colors and the primary_guild object that the
        // native UpdateUser accepts on both routes (it validates every field itself).
        foreach (var self in new[] { ("PATCH", "/api/users/@me"), ("PATCH", "/api/users/@me/profile") })
            if (contracts.TryGetValue(self, out var selfContract)) contracts[self] = selfContract with { Schema = null };
        // The pinned OpenAPI document describes only GET member-verification (the generator drops
        // operations when a route file exports more than one router). The mounted PATCH validates
        // its body with GuildMemberVerificationModifySchema
        // (src/api/routes/guilds/#guild_id/member-verification.ts:42).
        const string verification = "/api/guilds/{guild_id}/member-verification";
        if (!contracts.ContainsKey(("PATCH", verification)))
            contracts.Add(("PATCH", verification), new(verification, "GuildMemberVerificationModifySchema", true));
    }

    internal static JsonDocument Asset(string file)
    {
        using var stream = typeof(ContractRoutes).Assembly.GetManifestResourceStream("Spacebar.Server.API.Resources.Assets." + file)
            ?? throw new InvalidDataException($"Missing embedded protocol asset {file}.");
        return JsonDocument.Parse(stream);
    }

    internal RouteContract? Match(HttpContext http)
    {
        if (http.GetEndpoint() is not RouteEndpoint route) return null;
        var method = http.Request.Method.ToUpperInvariant();
        if (route.Metadata.GetMetadata<IHttpMethodMetadata>() is not { } methods || !methods.HttpMethods.Contains(method, StringComparer.OrdinalIgnoreCase)) return null;
        var candidates = registered.GetOrAdd((route, method), key =>
            contracts.Where(x => x.Key.Method == key.Item2 && Compatible(key.Item1.RoutePattern, x.Value))
                .Select(x => x.Value).OrderByDescending(x => x.Segments.Count(s => s[0] != '{')).ToArray());
        if (candidates.Length == 0) return null;
        // Generic native parameters may represent a finite upstream literal set (e.g. settings-proto/1, /2).
        var actual = http.Request.Path.Value!.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return candidates.FirstOrDefault(c => c.Segments.Length == actual.Length && c.Segments.Select((s, i) =>
            s[0] == '{' || string.Equals(s, actual[i], StringComparison.OrdinalIgnoreCase)).All(match => match));
    }

    private static bool Compatible(RoutePattern pattern, RouteContract contract)
    {
        if (pattern.PathSegments.Count != contract.Segments.Length) return false;
        for (int i = 0; i < contract.Segments.Length; i++)
        {
            var parts = pattern.PathSegments[i].Parts;
            if (parts.Count != 1) return false;
            // This specific native handler accepts an encoded upload key. Match only an
            // actual single upstream path segment (Match also checks the concrete arity).
            if (parts[0] is RoutePatternParameterPart { IsCatchAll: true } && i == 4 &&
                contract.Path == "/api/channels/{channel_id}/attachments/{cloud_attachment_url}") continue;
            if (parts[0] is RoutePatternParameterPart { IsCatchAll: false })
            {
                // Do not give an unrelated dynamic native route a missing literal route's
                // contract. Only these known finite upstream route families can be generalized.
                if (contract.Segments[i][0] == '{' || i == 4 && contract.Path.StartsWith("/api/users/@me/settings-proto/", StringComparison.Ordinal)
                    || i == 2 && contract.Path.StartsWith("/api/reporting/", StringComparison.Ordinal)) continue;
                return false;
            }
            if (parts[0] is not RoutePatternLiteralPart literal) return false;
            if (string.Equals(literal.Content, contract.Segments[i], StringComparison.OrdinalIgnoreCase)) continue;
            // The native profile PATCH registers only the self alias accepted by the
            // upstream users/#user_id/profile.ts handler (which always modifies req.user_id).
            if (i == 2 && literal.Content == "@me" && contract.Path == "/api/users/{user_id}/profile") continue;
            return false;
        }
        return true;
    }
}
