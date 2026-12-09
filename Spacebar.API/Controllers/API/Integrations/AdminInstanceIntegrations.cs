// SPDX-License-Identifier: AGPL-3.0-or-later
// Operator settings for GIF providers and connected-account providers.
// discord-oss e9d908f3 src/api/routes/admin/gifs.ts and src/api/routes/admin/connections/*.
//
// Secrets (API keys, client secrets) are written only to dbo.config / dbo.connection_config
// from the request body and are never returned. The response reports set: true/false.
// Tenor has no fetch implementation in this port; its enabled/key_set flags are stored and
// reported, and it is omitted from `providers` (GifProviderManager only lists a provider
// after init succeeds).
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class AdminInstanceIntegrations
{
    private static readonly Dictionary<string, string> Names = new(StringComparer.Ordinal)
    {
        ["battlenet"] = "Battle.net", ["bungie"] = "Bungie.net", ["discord"] = "Discord", ["epicgames"] = "Epic Games",
        ["facebook"] = "Facebook", ["github"] = "GitHub", ["reddit"] = "Reddit", ["roblox"] = "Roblox", ["spotify"] = "Spotify",
        ["steam"] = "Steam", ["twitch"] = "Twitch", ["twitter"] = "Twitter", ["xbox"] = "Xbox", ["youtube"] = "YouTube",
    };

    public static void Map(WebApplication app)
    {
        var gifs = app.MapGroup("/api/admin/gifs").AddEndpointFilter(InstanceEndpoints.RequireSession);
        gifs.MapGet("/", (Delegate)GetGifs).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        gifs.MapPatch("/", (Delegate)PatchGifs).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));

        var connections = app.MapGroup("/api/admin/connections").AddEndpointFilter(InstanceEndpoints.RequireSession);
        connections.MapGet("/", (Delegate)GetConnections).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        connections.MapPatch("/", (Delegate)PatchConnections).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        connections.MapPatch("/{connectionId}", (Delegate)PatchConnection).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
    }

    private static async Task<IResult> GetGifs(SpacebarDatabase database, IConfiguration configuration, CancellationToken ct) =>
        Results.Json(await GifSettings(database, configuration, ct));

    private static async Task<IResult> PatchGifs(JsonElement body, SpacebarDatabase database, IConfiguration configuration, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
            if (body.ValueKind != JsonValueKind.Object) throw new AdminAccess.Invalid("Invalid GIF settings");
            foreach (var property in body.EnumerateObject())
                if (property.Name is not ("enabled" or "defaultProvider" or "klipy" or "tenor"))
                    throw new AdminAccess.Invalid("Invalid GIF settings");
            if (body.TryGetProperty("enabled", out var enabled) && enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new AdminAccess.Invalid("Invalid GIF setting");
            if (body.TryGetProperty("defaultProvider", out var provider) && (provider.ValueKind != JsonValueKind.String || provider.GetString() is not ("klipy" or "tenor")))
                throw new AdminAccess.Invalid("Invalid GIF provider");
            foreach (var name in new[] { "klipy", "tenor" })
                if (body.TryGetProperty(name, out var section)) ValidateProvider(section);

            await using var db = await database.OpenAsync(ct);
            if (enabled.ValueKind is JsonValueKind.True or JsonValueKind.False)
                await Upsert(db, "dbo.config", "integrations_gifs_enabled", enabled.GetBoolean() ? "true" : "false", ct);
            if (provider.ValueKind == JsonValueKind.String)
                await Upsert(db, "dbo.config", "integrations_gifs_defaultProvider", JsonSerializer.Serialize(provider.GetString()), ct);
            foreach (var name in new[] { "klipy", "tenor" })
            {
                if (!body.TryGetProperty(name, out var section)) continue;
                var prefix = "integrations_gifs_" + name + "_";
                if (section.TryGetProperty("enabled", out var on))
                    await Upsert(db, "dbo.config", prefix + "enabled", on.GetBoolean() ? "true" : "false", ct);
                if (section.TryGetProperty("clearKey", out var clear) && clear.ValueKind == JsonValueKind.True)
                {
                    await Upsert(db, "dbo.config", prefix + "apiKey", "null", ct);
                    await Upsert(db, "dbo.config", prefix + "apiKeyPath", "null", ct);
                }
                if (section.TryGetProperty("apiKey", out var key) && key.GetString() is { Length: > 0 } text)
                    await Upsert(db, "dbo.config", prefix + "apiKey", JsonSerializer.Serialize(text), ct);
            }
            return Results.Json(await GifSettings(database, configuration, ct));
        });

    private static void ValidateProvider(JsonElement section)
    {
        if (section.ValueKind != JsonValueKind.Object) throw new AdminAccess.Invalid("Invalid GIF provider settings");
        foreach (var property in section.EnumerateObject())
            if (property.Name is not ("enabled" or "apiKey" or "clearKey")) throw new AdminAccess.Invalid("Invalid GIF provider settings");
        if (section.TryGetProperty("enabled", out var enabled) && enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new AdminAccess.Invalid("Invalid GIF provider setting");
        if (section.TryGetProperty("apiKey", out var key) && key.ValueKind != JsonValueKind.Null)
        {
            if (key.ValueKind != JsonValueKind.String || key.GetString() is not { Length: <= 512 } text || text.Any(c => char.IsWhiteSpace(c) || c is '/' or '?' or '#'))
                throw new AdminAccess.Invalid("Invalid API key");
        }
        if (section.TryGetProperty("clearKey", out var clear) && clear.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new AdminAccess.Invalid("Invalid API key setting");
    }

    private static async Task<object> GifSettings(SpacebarDatabase database, IConfiguration configuration, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var rows = await Rows(db, "dbo.config", ct);
        string? Leaf(string key) => configuration["Spacebar:Integrations:Gifs:" + key.Replace('_', ':')] ?? rows.GetValueOrDefault("integrations_gifs_" + key);
        bool On(string? value) => bool.TryParse(value, out var parsed) && parsed;
        var enabled = On(Leaf("enabled"));
        var klipyKey = !string.IsNullOrEmpty(Leaf("klipy_apiKey")) || !string.IsNullOrEmpty(Leaf("klipy_apiKeyPath"));
        var tenorKey = !string.IsNullOrEmpty(Leaf("tenor_apiKey")) || !string.IsNullOrEmpty(Leaf("tenor_apiKeyPath"));
        var providers = new Dictionary<string, object>();
        if (enabled && On(Leaf("klipy_enabled")) && klipyKey) providers["klipy"] = new { available = true };
        return new
        {
            enabled,
            defaultProvider = Leaf("defaultProvider") ?? "klipy",
            klipy = new { enabled = On(Leaf("klipy_enabled")), key_set = klipyKey },
            tenor = new { enabled = On(Leaf("tenor_enabled")), key_set = tenorKey },
            providers,
        };
    }

    private static async Task<IResult> GetConnections(SpacebarDatabase database, IntegrationSettings settings, IConfiguration configuration, CancellationToken ct) =>
        Results.Json(await Overview(database, settings, configuration, ct));

    private static async Task<IResult> PatchConnections(JsonElement body, SpacebarDatabase database, IntegrationSettings settings, IConfiguration configuration, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
            if (body.ValueKind != JsonValueKind.Object) throw new AdminAccess.Invalid("Invalid connection settings");
            foreach (var property in body.EnumerateObject())
                if (property.Name is not ("third_party" or "connections_origin")) throw new AdminAccess.Invalid("Invalid connection settings");
            if (body.TryGetProperty("third_party", out var third) && third.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new AdminAccess.Invalid("Invalid connection settings");
            string? originJson = null;
            if (body.TryGetProperty("connections_origin", out var origin))
            {
                var normalized = NormalizeOrigin(origin);
                if (normalized == Invalid) throw new AdminAccess.Invalid("Enter only the instance's public address, such as https://example.com");
                originJson = normalized is null ? "null" : JsonSerializer.Serialize(normalized);
            }
            await using var db = await database.OpenAsync(ct);
            if (third.ValueKind is JsonValueKind.True or JsonValueKind.False)
                await Upsert(db, "dbo.config", "externalRequests_thirdParty", third.GetBoolean() ? "true" : "false", ct);
            if (originJson is not null) await Upsert(db, "dbo.config", "api_connectionsOrigin", originJson, ct);
            return Results.Json(await Overview(database, settings, configuration, ct));
        });

    private static async Task<IResult> PatchConnection(string connectionId, JsonElement body, SpacebarDatabase database, IntegrationSettings settings, IConfiguration configuration, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
            if (!ConnectionProviders.All.ContainsKey(connectionId))
                return Results.Json(new { code = 0, message = "Unknown connection provider" }, statusCode: 404);
            if (body.ValueKind != JsonValueKind.Object) throw new AdminAccess.Invalid("Invalid connection settings");
            foreach (var property in body.EnumerateObject())
                if (property.Name is not ("enabled" or "values" or "clear")) throw new AdminAccess.Invalid("Invalid connection settings");
            if (body.TryGetProperty("enabled", out var enabled) && enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new AdminAccess.Invalid("Invalid connection setting");
            var editable = EditableFields(connectionId);
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            if (body.TryGetProperty("values", out var rawValues))
            {
                if (rawValues.ValueKind != JsonValueKind.Object) throw new AdminAccess.Invalid("Invalid connection settings");
                foreach (var property in rawValues.EnumerateObject())
                {
                    if (!editable.Contains(property.Name) || property.Value.ValueKind != JsonValueKind.String
                        || property.Value.GetString() is not { Length: <= 512 } text || text.Any(char.IsWhiteSpace))
                        throw new AdminAccess.Invalid($"Invalid value for {property.Name}");
                    if (text.Length > 0) values[property.Name] = text;
                }
            }
            var clear = new List<string>();
            if (body.TryGetProperty("clear", out var rawClear))
            {
                if (rawClear.ValueKind != JsonValueKind.Array) throw new AdminAccess.Invalid("Invalid connection settings");
                foreach (var item in rawClear.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || !editable.Contains(item.GetString()!))
                        throw new AdminAccess.Invalid("Invalid connection settings");
                    clear.Add(item.GetString()!);
                }
            }
            await using var db = await database.OpenAsync(ct);
            var stored = await ConnectionRow(db, connectionId, ct);
            foreach (var field in clear) stored[field] = null;
            foreach (var (field, value) in values) stored[field] = value;
            if (enabled.ValueKind is JsonValueKind.True or JsonValueKind.False) stored["enabled"] = enabled.GetBoolean() ? "true" : "false";
            // Connection.requiredSettings: clientId/clientSecret when the provider has them, plus
            // Bungie's API key; Steam needs none (its isConfigured is only the public origin).
            var missing = RequiredFields(connectionId).Where(field => string.IsNullOrEmpty(stored.GetValueOrDefault(field))).ToArray();
            if (stored.GetValueOrDefault("enabled") == "true" && missing.Length > 0)
                throw new AdminAccess.Invalid($"Add {string.Join(" and ", missing)} before turning {Names[connectionId]} on");
            foreach (var field in new[] { "enabled", "clientId", "clientSecret", "apiKey" })
                if (stored.ContainsKey(field))
                    await Upsert(db, "dbo.connection_config", connectionId + "_" + field, stored[field] is null ? "null" : field == "enabled" ? stored[field]! : JsonSerializer.Serialize(stored[field]), ct);
            return Results.Json(await Describe(database, settings, connectionId, ct));
        });

    private static async Task<object> Overview(SpacebarDatabase database, IntegrationSettings settings, IConfiguration configuration, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var rows = await Rows(db, "dbo.config", ct);
        var (origin, source) = await settings.ConnectionOriginAsync(ct);
        var configured = configuration["Spacebar:externalRequests:thirdParty"];
        bool thirdParty = configured switch
        {
            not null when bool.TryParse(configured, out var flag) => flag,
            not null when int.TryParse(configured, out var number) => number != 0,
            _ => bool.TryParse(rows.GetValueOrDefault("externalRequests_thirdParty"), out var stored) && stored,
        };
        var list = new List<object>();
        foreach (var id in ConnectionProviders.All.Keys.OrderBy(id => Names[id], StringComparer.Ordinal))
            list.Add(await Describe(database, settings, id, ct));
        return new
        {
            third_party = thirdParty,
            callback_origin = origin,
            callback_origin_source = source,
            connections_origin = rows.GetValueOrDefault("api_connectionsOrigin"),
            connections = list,
        };
    }

    private static async Task<object> Describe(SpacebarDatabase database, IntegrationSettings settings, string id, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var row = await ConnectionRow(db, id, ct);
        var clientId = row.GetValueOrDefault("clientId");
        var secret = row.GetValueOrDefault("clientSecret");
        var apiKey = row.GetValueOrDefault("apiKey");
        var enabled = row.GetValueOrDefault("enabled") == "true";
        // Provider.isConfigured: Steam only needs a public origin, Bungie also needs its API key,
        // every generic OAuth provider needs a client id and secret.
        var (origin, _) = await settings.ConnectionOriginAsync(ct);
        var configured = id switch
        {
            "steam" => origin is not null,
            "bungie" => !string.IsNullOrEmpty(clientId) && !string.IsNullOrEmpty(secret) && !string.IsNullOrEmpty(apiKey),
            _ => !string.IsNullOrEmpty(clientId) && !string.IsNullOrEmpty(secret),
        };
        var fields = new List<object>();
        if (HasClientCredentials(id))
        {
            fields.Add(new { name = "clientId", secret = false, set = !string.IsNullOrEmpty(clientId), value = clientId });
            fields.Add(new { name = "clientSecret", secret = true, set = !string.IsNullOrEmpty(secret) });
        }
        if (HasApiKey(id)) fields.Add(new { name = "apiKey", secret = true, set = !string.IsNullOrEmpty(apiKey) });
        return new
        {
            id,
            name = Names[id],
            enabled,
            configured,
            available = enabled && configured,
            callback_url = await settings.RedirectUriAsync(id, ct),
            link_url = await settings.RedirectUriAsync(id, ct),
            setup_url = (string?)null,
            fields,
        };
    }

    // Connection.settings keys, minus enabled: Steam stores only an API key, Bungie both
    // credentials and a key, every other provider the client pair.
    private static bool HasClientCredentials(string id) => id != "steam";
    private static bool HasApiKey(string id) => id is "bungie" or "steam";
    private static string[] EditableFields(string id) =>
        (HasClientCredentials(id) ? new[] { "clientId", "clientSecret" } : Array.Empty<string>())
        .Concat(HasApiKey(id) ? new[] { "apiKey" } : Array.Empty<string>()).ToArray();
    private static string[] RequiredFields(string id) => id switch
    {
        "steam" => [],
        "bungie" => ["clientId", "clientSecret", "apiKey"],
        _ => ["clientId", "clientSecret"],
    };

    private const string Invalid = "\u0000";

    // ConnectionOrigin.ts normalizeConnectionsOrigin: null/"" clears, anything else must be an origin.
    private static string? NormalizeOrigin(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) return Invalid;
        var text = value.GetString() ?? "";
        if (text.Length == 0) return null;
        if (text.Length > 253 || text.Any(char.IsWhiteSpace)) return Invalid;
        var withScheme = text.Contains("://", StringComparison.Ordinal) ? text : "https://" + text;
        if (!Uri.TryCreate(withScheme, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return Invalid;
        return uri.GetLeftPart(UriPartial.Authority);
    }

    private static async Task<Dictionary<string, string?>> ConnectionRow(SqlConnection db, string id, CancellationToken ct)
    {
        var rows = await Rows(db, "dbo.connection_config", ct);
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var field in new[] { "enabled", "clientId", "clientSecret", "apiKey" })
            if (rows.TryGetValue(id + "_" + field, out var value)) result[field] = value;
        return result;
    }

    private static async Task<Dictionary<string, string?>> Rows(SqlConnection db, string table, CancellationToken ct)
    {
        if (table is not ("dbo.config" or "dbo.connection_config")) throw new InvalidOperationException();
        await using var cmd = AccountSql.Command(db, "SELECT [key],[value] FROM " + table + ";", null);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync(ct))
        {
            if (reader.IsDBNull(1)) continue;
            using var json = JsonDocument.Parse(reader.GetString(1));
            var value = json.RootElement;
            if (value.ValueKind is JsonValueKind.String or JsonValueKind.True or JsonValueKind.False)
                result[reader.GetString(0)] = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetBoolean() ? "true" : "false";
        }
        return result;
    }

    private static async Task Upsert(SqlConnection db, string table, string key, string json, CancellationToken ct)
    {
        if (table is not ("dbo.config" or "dbo.connection_config")) throw new InvalidOperationException();
        await using var cmd = AccountSql.Command(db, $"""
            MERGE {table} AS target
            USING (SELECT @key AS [key]) AS source ON target.[key] = source.[key]
            WHEN MATCHED THEN UPDATE SET [value] = @value
            WHEN NOT MATCHED THEN INSERT ([key],[value]) VALUES (@key, @value);
            """, null, ("key", key), ("value", json));
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
