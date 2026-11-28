// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Spacebar.Server;

internal sealed class PreviewPolicy
{
    private readonly HashSet<string> hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly byte[] key = [];
    internal bool Enabled { get; }
    internal string ProxyBase { get; } = "";
    internal int Width { get; }
    internal int Height { get; }
    internal int DownloadLimit { get; }
    internal int MaxEmbeds { get; }
    internal int CacheSeconds { get; }
    internal const int MaxUrlLength = 2048;
    internal const int ProxyLimit = 10 * 1024 * 1024;

    internal PreviewPolicy(IConfiguration config, IReadOnlyDictionary<string, string>? imported = null)
    {
        Enabled = config.GetValue<bool>("Spacebar:Previews:Enabled");
        if (!Enabled) return;
        string? Setting(string name) => config["Spacebar:" + name.Replace('_', ':')] ?? imported?.GetValueOrDefault(name);
        int Limit(string name, int fallback, int min, int max) => int.TryParse(Setting(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? Math.Clamp(value, min, max) : fallback;
        foreach (var child in config.GetSection("Spacebar:Previews:AllowedOrigins").GetChildren())
        {
            if (!TryHttps(child.Value, out var uri) || uri!.PathAndQuery != "/" || uri.Fragment.Length != 0 || hosts.Count >= 128)
                throw new InvalidOperationException("AllowedOrigins must contain at most 128 exact HTTPS origins on port 443.");
            hosts.Add(uri.IdnHost);
        }
        if (hosts.Count == 0) throw new InvalidOperationException("Configure Spacebar:Previews:AllowedOrigins before enabling previews.");
        var secret = config["Spacebar:Previews:SigningKey"] ?? Setting("security_requestSignature");
        if (Encoding.UTF8.GetByteCount(secret ?? "") < 32) throw new InvalidOperationException("Enabled previews require a private signing key of at least 32 UTF-8 bytes.");
        key = Encoding.UTF8.GetBytes(secret!);
        var proxy = config["Spacebar:Previews:ProxyBaseUrl"] ?? Setting("cdn_imagorServerUrl") ?? config["Spacebar:PublicOrigin"]?.TrimEnd('/') + "/imageproxy";
        if (!TryHttps(proxy, out var proxyUri) || proxyUri!.Query.Length != 0 || proxyUri.Fragment.Length != 0)
            throw new InvalidOperationException("Configure an absolute HTTPS public proxy base URL.");
        ProxyBase = proxyUri.AbsoluteUri.TrimEnd('/');
        Width = Limit("cdn_resizeWidthMax", 1000, 1, 2048);
        Height = Limit("cdn_resizeHeightMax", 1000, 1, 2048);
        DownloadLimit = Limit("limits_message_maxEmbedDownloadSize", 5 * 1024 * 1024, 1, ProxyLimit);
        MaxEmbeds = Limit("limits_message_maxEmbeds", 20, 1, 20);
        CacheSeconds = Limit("cdn_proxyCacheHeaderSeconds", 86400, 0, 604800);
    }

    internal static async Task<PreviewPolicy> LoadAsync(IConfiguration config, SpacebarDatabase database, CancellationToken ct)
    {
        if (!config.GetValue<bool>("Spacebar:Previews:Enabled")) return new(config);
        await using var db = await database.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT [key],[value] FROM dbo.config WHERE [key] IN ('security_requestSignature','cdn_imagorServerUrl','cdn_resizeWidthMax','cdn_resizeHeightMax','limits_message_maxEmbedDownloadSize','limits_message_maxEmbeds','cdn_proxyCacheHeaderSeconds') AND [value] IS NOT NULL";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new Dictionary<string, string>();
        while (await reader.ReadAsync(ct))
        {
            var value = JsonSerializer.Deserialize<JsonElement>(reader.GetString(1));
            if (value.ValueKind != JsonValueKind.Null) rows[reader.GetString(0)] = value.ToString();
        }
        return new(config, rows);
    }

    private static bool TryHttps(string? raw, out Uri? uri)
    {
        uri = null;
        return raw is { Length: > 0 and <= MaxUrlLength } && !raw.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\') &&
            Uri.TryCreate(raw, UriKind.Absolute, out uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Port == 443 && uri.UserInfo.Length == 0 &&
            uri.HostNameType == UriHostNameType.Dns && uri.IdnHost.Contains('.') && !uri.IdnHost.EndsWith('.') && !IPAddress.TryParse(uri.IdnHost, out _);
    }

    internal bool AllowsHost(string host, int port) => Enabled && port == 443 && hosts.Contains(host);
    internal bool Allows(Uri uri) => TryHttps(uri.AbsoluteUri, out _) && AllowsHost(uri.IdnHost, uri.Port);
    internal Uri? Target(string? text, Uri? basis = null)
    {
        if (text is not { Length: > 0 and <= MaxUrlLength } || text.Any(c => c == '\\' || char.IsControl(c) || char.IsWhiteSpace(c))) return null;
        if (!Uri.TryCreate(basis, text, out var uri) || !Allows(uri)) return null;
        // Fragment identifiers never leave the client and are not part of an embed cache key.
        return uri.Fragment.Length == 0 ? uri : new Uri(uri.GetLeftPart(UriPartial.Query));
    }

    internal string ImageUrl(Uri url, int width, int height)
    {
        string path = $"{Math.Clamp(width, 1, Width)}x{Math.Clamp(height, 1, Height)}/{url.IdnHost}{url.PathAndQuery}";
        return ProxyBase + "/" + Sign(path) + "/" + path;
    }

    // Imagor/Spacebar format: HMAC-SHA1 of the exact UTF-8 size/host/path, base64url with '=' padding.
    private string Sign(string path) => Convert.ToBase64String(HMACSHA1.HashData(key, Encoding.UTF8.GetBytes(path))).Replace('+', '-').Replace('/', '_');
    internal bool ValidSignature(string path, string token) => Enabled && token.Length == 28 &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Sign(path)), Encoding.ASCII.GetBytes(token));
}
