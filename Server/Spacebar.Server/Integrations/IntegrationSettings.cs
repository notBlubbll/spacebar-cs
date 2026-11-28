// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;

namespace Spacebar.Server;

internal sealed record OAuthSettings(bool Enabled, string? ClientId, string? ClientSecret)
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
            IF NOT EXISTS (SELECT 1 FROM dbo.config WITH (UPDLOCK,HOLDLOCK) WHERE [key]=N'integrations_gifs_klipy_enabled')
                INSERT dbo.config ([key],[value]) VALUES (N'integrations_gifs_klipy_enabled',N'false');
            """, tx, ("providers", JsonSerializer.Serialize(ConnectionProviders.All.Keys)));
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
        var result = new Dictionary<string, OAuthSettings>(StringComparer.Ordinal);
        foreach (var id in ConnectionProviders.All.Keys)
        {
            string? Get(string key) => configuration[$"Spacebar:Connections:{id}:{key}"] ?? rows.GetValueOrDefault(id + "_" + key);
            result.Add(id, new(bool.TryParse(Get("enabled"), out var enabled) && enabled, Get("clientId"), Get("clientSecret")));
        }
        return result;
    }

    internal async Task<string?> RedirectUriAsync(string provider, CancellationToken ct)
    {
        var frontPage = instance.Get("FrontPage");
        if (frontPage is null)
        {
            var rows = await ReadSettingsAsync("SELECT [key],[value] FROM dbo.config WHERE [key]=N'general_frontPage'", ct);
            frontPage = rows.GetValueOrDefault("general_frontPage") ?? instance.PublicOrigin;
        }
        if (!Uri.TryCreate(frontPage, UriKind.Absolute, out var uri) ||
            !(uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback) ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.Query.Length != 0) return null;
        return uri.AbsoluteUri.TrimEnd('/') + "/connections/" + provider + "/callback";
    }

    internal async Task<string?> KlipyKeyAsync(CancellationToken ct)
    {
        const string prefix = "Spacebar:Integrations:Gifs:Klipy:";
        if (bool.TryParse(configuration[prefix + "enabled"], out var configured) && !configured) return null;
        var rows = await ReadSettingsAsync("""
            SELECT [key],[value] FROM dbo.config WHERE [key] IN
            (N'integrations_gifs_klipy_enabled',N'integrations_gifs_klipy_apiKey',N'integrations_gifs_klipy_apiKeyPath')
            """, ct);
        string? Get(string key) => configuration[prefix + key] ?? rows.GetValueOrDefault("integrations_gifs_klipy_" + key);
        if (!bool.TryParse(Get("enabled"), out var enabled) || !enabled) return null;
        var key = Get("apiKey");
        if (string.IsNullOrWhiteSpace(key) && Get("apiKeyPath") is { Length: > 0 } path)
        {
            try
            {
                using var file = File.OpenText(path);
                var buffer = new char[512];
                var length = await file.ReadBlockAsync(buffer.AsMemory(), ct);
                if (length == buffer.Length) return null;
                key = new string(buffer, 0, length).Trim();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
        }
        // The key is an opaque path segment on api.klipy.com; never allow path traversal or delimiters.
        return key is { Length: > 0 and <= 256 } && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && key is not ("." or "..") ? key : null;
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
