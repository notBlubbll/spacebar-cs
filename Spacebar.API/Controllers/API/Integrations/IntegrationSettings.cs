// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;

namespace Spacebar.Server;

internal sealed record OAuthSettings(bool Enabled, string? ClientId, string? ClientSecret, string? ApiKey = null)
{
    internal bool Available => Enabled && !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);
}

// Upstream's loader materializes defaults so operators can update existing configuration rows.
// Host startup runs after database migrations. Do not copy environment credentials into the database.
internal sealed class IntegrationDefaults(SpacebarDatabase database) : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var tx = db.BeginTransaction();
        await using var command = AccountSql.Command(db, """
            INSERT dbo.connection_config ([key],[value])
            SELECT provider.[value] + leaf.suffix, leaf.default_value
            FROM OPENJSON(@providers) AS provider
            CROSS JOIN (VALUES (N'_enabled',N'false'), (N'_clientId',NULL), (N'_clientSecret',NULL)) AS leaf(suffix,default_value)
            WHERE NOT EXISTS (SELECT 1 FROM dbo.connection_config WITH (TABLOCKX,HOLDLOCK) WHERE [key]=provider.[value] + leaf.suffix);
            -- Steam defaults to enabled upstream (SteamSettings.enabled = true), so it is not seeded false.
            IF NOT EXISTS (SELECT 1 FROM dbo.connection_config WITH (TABLOCKX,HOLDLOCK) WHERE [key]=N'steam_enabled')
                INSERT dbo.connection_config ([key],[value]) VALUES (N'steam_enabled',N'true');
            -- Optional provider API keys (Bungie requires one, Steam's is optional).
            IF NOT EXISTS (SELECT 1 FROM dbo.connection_config WITH (TABLOCKX,HOLDLOCK) WHERE [key]=N'bungie_apiKey')
                INSERT dbo.connection_config ([key],[value]) VALUES (N'bungie_apiKey',NULL);
            IF NOT EXISTS (SELECT 1 FROM dbo.connection_config WITH (TABLOCKX,HOLDLOCK) WHERE [key]=N'steam_apiKey')
                INSERT dbo.connection_config ([key],[value]) VALUES (N'steam_apiKey',NULL);
            IF NOT EXISTS (SELECT 1 FROM dbo.config WITH (UPDLOCK,HOLDLOCK) WHERE [key]=N'integrations_gifs_klipy_enabled')
                INSERT dbo.config ([key],[value]) VALUES (N'integrations_gifs_klipy_enabled',N'false');
            """, tx, ("providers", JsonSerializer.Serialize(ConnectionProviders.All.Keys.Where(id => id != "steam"))));
        await command.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}

internal sealed class IntegrationSettings(SpacebarDatabase database, IConfiguration configuration, InstanceSettings instance)
{
    // TypeORM stores each leaf as JSON in a key/value row. Native settings override individual leaves.
    internal async Task<Dictionary<string, OAuthSettings>> ConnectionsAsync(CancellationToken ct)
    {
        var rows = await ReadSettingsAsync("SELECT [key],[value] FROM dbo.connection_config", ct);
        // ConnectionLoader reads settings.enabled through a proxy that returns false while
        // externalRequests.thirdParty is off, so every isAvailable (and the /connections map) follows it.
        var thirdParty = await ThirdPartyAsync(ct);
        var result = new Dictionary<string, OAuthSettings>(StringComparer.Ordinal);
        foreach (var id in ConnectionProviders.All.Keys)
        {
            string? Get(string key) => configuration[$"Spacebar:Connections:{id}:{key}"] ?? rows.GetValueOrDefault(id + "_" + key);
            result.Add(id, new(thirdParty && bool.TryParse(Get("enabled"), out var enabled) && enabled, Get("clientId"), Get("clientSecret"), Get("apiKey")));
        }
        return result;
    }

    /// <summary>
    /// discord-oss src/util/connections/ConnectionOrigin.ts: the public origin baked into provider
    /// callback URLs. connectionsOrigin wins, then the API origin, then serverName, then frontPage.
    /// </summary>
    internal async Task<(string? Origin, string? Source)> ConnectionOriginAsync(CancellationToken ct)
    {
        var rows = await ReadSettingsAsync("SELECT [key],[value] FROM dbo.config WHERE [key] IN (N'api_connectionsOrigin',N'general_frontPage')", ct);
        var configured = configuration["Spacebar:Api:ConnectionsOrigin"] ?? rows.GetValueOrDefault("api_connectionsOrigin");
        if (OriginOf(configured, bareHttps: false) is { } forced) return (forced, "connectionsOrigin");
        if (OriginOf(instance.Api, bareHttps: false) is { } api) return (api, "apiEndpoint");
        var serverName = instance.Get("ServerName");
        if (OriginOf(serverName, bareHttps: true) is { } server) return (server, "serverName");
        var front = instance.Get("FrontPage") ?? rows.GetValueOrDefault("general_frontPage");
        return OriginOf(front, bareHttps: false) is { } page ? (page, "frontPage") : (null, null);
    }

    internal async Task<string?> RedirectUriAsync(string provider, CancellationToken ct)
    {
        var (origin, _) = await ConnectionOriginAsync(ct);
        return origin is null ? null : origin + "/connections/" + provider + "/callback";
    }

    // ConnectionLoader forces every provider's enabled flag off while externalRequests.thirdParty is off.
    internal async Task<bool> ThirdPartyAsync(CancellationToken ct)
    {
        var configured = configuration["Spacebar:externalRequests:thirdParty"];
        if (configured is not null)
        {
            if (bool.TryParse(configured, out var flag)) return flag;
            if (int.TryParse(configured, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number)) return number != 0;
            return false;
        }
        var rows = await ReadSettingsAsync("SELECT [key],[value] FROM dbo.config WHERE [key]=N'externalRequests_thirdParty'", ct);
        return bool.TryParse(rows.GetValueOrDefault("externalRequests_thirdParty"), out var stored) && stored;
    }

    // Domain defaults to enabled and needs no client secret (Domain/index.ts isConfigured is always true).
    internal async Task<bool> DomainAvailableAsync(CancellationToken ct)
    {
        if (!await ThirdPartyAsync(ct)) return false;
        var configured = configuration["Spacebar:Connections:domain:enabled"];
        if (configured is not null) return bool.TryParse(configured, out var forced) && forced;
        var rows = await ReadSettingsAsync("SELECT [key],[value] FROM dbo.connection_config WHERE [key]=N'domain_enabled'", ct);
        return !rows.TryGetValue("domain_enabled", out var stored) || (bool.TryParse(stored, out var enabled) && enabled);
    }

    // Last.fm needs apiKey and sharedSecret (LastFm/index.ts). enabled defaults to false.
    internal async Task<(bool Available, string? ApiKey, string? SharedSecret)> LastFmAsync(CancellationToken ct)
    {
        if (!await ThirdPartyAsync(ct)) return (false, null, null);
        var rows = await ReadSettingsAsync("""
            SELECT [key],[value] FROM dbo.connection_config
            WHERE [key] IN (N'lastfm_enabled', N'lastfm_apiKey', N'lastfm_sharedSecret')
            """, ct);
        string? Leaf(string key) => configuration["Spacebar:Connections:lastfm:" + key] ?? rows.GetValueOrDefault("lastfm_" + key);
        var enabledText = Leaf("enabled");
        var enabled = enabledText is not null && bool.TryParse(enabledText, out var on) && on;
        var apiKey = Leaf("apiKey");
        var secret = Leaf("sharedSecret");
        return enabled && LastFmNowPlaying.SafeKey(apiKey) && LastFmNowPlaying.SafeKey(secret) ? (true, apiKey, secret) : (false, null, null);
    }

    internal static string? OriginOf(string? value, bool bareHttps)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        if (bareHttps && text.IndexOf("://", StringComparison.Ordinal) < 0) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return null;
        return uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }

    // IntegrationConfiguration.GifIntegrationConfiguration: the master switch, the preferred
    // provider, and per-provider enabled/apiKey/apiKeyPath. baseUrl is a native-only override used
    // by the local-stub contract; it is never stored in the database or returned by admin.
    internal async Task<GifSettings> GifSettingsAsync(CancellationToken ct)
    {
        var rows = await ReadSettingsAsync("SELECT [key],[value] FROM dbo.config WHERE [key] LIKE N'integrations[_]gifs[_]%'", ct);
        string? Leaf(string suffix) => configuration["Spacebar:Integrations:Gifs:" + suffix.Replace('_', ':')] ?? rows.GetValueOrDefault("integrations_gifs_" + suffix);
        bool? Flag(string suffix) => bool.TryParse(Leaf(suffix), out var on) ? on : null;
        GifProviderConfig Provider(string id) => new(id, Flag(id + "_enabled") ?? true, Leaf(id + "_apiKey"), Leaf(id + "_apiKeyPath"),
            configuration["Spacebar:Integrations:Gifs:" + id + ":baseUrl"]);
        return new(Flag("enabled") ?? true, Leaf("defaultProvider") is { Length: > 0 } name ? name : "klipy", Provider("klipy"), Provider("tenor"));
    }

    // The key a provider would initialise with: apiKey wins, otherwise apiKeyPath. Klipy's key is an
    // opaque path segment on api.klipy.com, so it keeps the path-safe validation; Tenor only needs
    // a non-empty key.
    internal async Task<string?> GifKeyAsync(GifProviderConfig provider, CancellationToken ct)
    {
        var key = provider.ApiKey;
        if (string.IsNullOrWhiteSpace(key) && provider.ApiKeyPath is { Length: > 0 } path)
        {
            try
            {
                // Bounded: a key file is a few dozen characters; anything near the cap is rejected.
                await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(file);
                var buffer = new char[513];
                var length = await reader.ReadBlockAsync(buffer.AsMemory(), ct);
                if (length == buffer.Length) return null;
                key = new string(buffer, 0, length).Trim();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
        }
        if (string.IsNullOrWhiteSpace(key)) return null;
        key = key.Trim();
        if (provider.Id == "klipy")
            return key.Length <= 256 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && key is not ("." or "..") ? key : null;
        return key.Length <= 512 ? key : null;
    }

    private async Task<Dictionary<string, string?>> ReadSettingsAsync(string sql, CancellationToken ct)
    {
        await using var connection = await database.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync(ct))
        {
            if (reader.IsDBNull(1)) continue;
            using var json = JsonDocument.Parse(reader.GetString(1));
            var value = json.RootElement;
            if (value.ValueKind is JsonValueKind.String or JsonValueKind.True or JsonValueKind.False)
                result[reader.GetString(0)] = value.ToString();
        }
        return result;
    }
}
