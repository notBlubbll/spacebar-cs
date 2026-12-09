// SPDX-License-Identifier: AGPL-3.0-or-later
// Scheduled refresh of the remote scam-domain list.
// discord-oss e9d908f3 src/api/util/utility/scamGuard.ts startScamListRefresh /
// refreshScamListWhenDue, and parseScamList in src/util/util/ScamLinks.ts.
//
// The list is stored in dbo.instance_automod_config settings.ScamList, which
// Community/AdminAutomod.cs already reads (that file is owned by another worker; its
// GET shape is still the older remote_list_url/domain_count/last_error object).
// Fetches refuse non-public addresses the same way previews do. Registration is from
// MapAdminSystem, which Program.cs already calls, so this does not need a new hosted-service line.
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Spacebar.Server;

public static class ScamListRefresh
{
    private static readonly string[] OfficialHosts =
    [
        "discord.com", "discord.gg", "discordapp.com", "discordapp.net", "discord.media", "discordcdn.com", "discord.new",
        "discord.gift", "discord.co", "discord.dev", "discord.design", "discord.store", "discordstatus.com", "discordmerch.com",
        "discordpartygames.com", "discord-activities.com", "dis.gd", "steampowered.com", "steamcommunity.com", "steamstatic.com",
        "steamgames.com", "steamusercontent.com", "steam-chat.com", "steamdeck.com", "valvesoftware.com", "s.team",
        "epicgames.com", "epicgames.dev", "unrealengine.com", "fortnite.com", "epic.gm", "roblox.com", "rbxcdn.com", "roblox.cn",
        "rbx.com", "robloxlabs.com", "roblox.qq.com", "ro.blox.com", "metamask.io", "coinbase.com", "trustwallet.com", "opensea.io",
        "uniswap.org", "app.uniswap.org", "walletconnect.com", "walletconnect.org", "walletconnect.network", "binance.com", "binance.us",
    ];

    private static readonly Regex DomainPattern = new(@"^[a-z0-9-]+(?:\.[a-z0-9-]+)+$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static int started;

    public static void Start(WebApplication app)
    {
        if (Interlocked.Exchange(ref started, 1) != 0) return;
        var database = app.Services.GetRequiredService<SpacebarDatabase>();
        var log = app.Logger;
        app.Lifetime.ApplicationStarted.Register(() => _ = Loop(app.Lifetime.ApplicationStopping, database, app.Configuration, log));
    }

    private static async Task Loop(CancellationToken stopping, SpacebarDatabase database, IConfiguration configuration, ILogger log)
    {
        var last = DateTime.MinValue;
        string? attempted = null;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            do
            {
                try
                {
                    var (url, minutes) = await Schedule(database, stopping);
                    var every = TimeSpan.FromMinutes(Math.Max(15, minutes));
                    if (url != attempted || DateTime.UtcNow - last >= every)
                    {
                        attempted = url;
                        last = DateTime.UtcNow;
                        await Refresh(database, url, AllowPrivate(configuration), log, stopping);
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    log.LogWarning(error, "Scam list refresh failed");
                }
            }
            while (await timer.WaitForNextTickAsync(stopping));
        }
        catch (OperationCanceledException) { }
    }

    private static async Task<(string? Url, int Minutes)> Schedule(SpacebarDatabase database, CancellationToken ct)
    {
        var settings = await Load(database, ct);
        var list = settings["ScamList"] as JsonObject;
        var minutes = list?["RemoteListRefreshMinutes"]?.GetValue<int>() ?? 360;
        return (list?["RemoteListUrl"]?.GetValue<string>(), minutes);
    }

    /// <summary>The preview pipeline's explicit operator waiver (ExternalMediaRoutes.AllowPrivateNetwork).</summary>
    internal static bool AllowPrivate(IConfiguration configuration) =>
        configuration.GetValue("Spacebar:Security:allowPrivateNetworkRequests", false);

    internal static async Task Refresh(SpacebarDatabase database, string? url, bool allowPrivate, ILogger log, CancellationToken ct)
    {
        var settings = await Load(database, ct);
        var list = settings["ScamList"] as JsonObject ?? new JsonObject();
        if (string.IsNullOrWhiteSpace(url))
        {
            list["Domains"] = new JsonArray();
            list["FetchedAt"] = null;
            list["LastError"] = null;
            settings["ScamList"] = list;
            await Save(database, settings, ct);
            return;
        }
        try
        {
            var text = await Download(url, allowPrivate, ct);
            var domains = Parse(text);
            list["RemoteListUrl"] = url;
            list["Domains"] = new JsonArray(domains.Select(domain => (JsonNode?)JsonValue.Create(domain)).ToArray());
            list["FetchedAt"] = DateTime.UtcNow;
            list["LastError"] = null;
            log.LogInformation("Loaded {Count} scam domains", domains.Count);
        }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or JsonException or IOException)
        {
            var message = error.Message;
            list["LastError"] = message.Length > 300 ? message[..300] : message;
        }
        settings["ScamList"] = list;
        await Save(database, settings, ct);
    }

    // parseScamList: hosts files, JSON arrays, or {"domains":[...]}, skipping official brand domains.
    internal static List<string> Parse(string body, int max = 200_000)
    {
        var trimmed = body.Trim();
        IEnumerable<string> entries;
        if (trimmed.StartsWith('[') || trimmed.StartsWith('{'))
        {
            using var doc = JsonDocument.Parse(trimmed);
            var array = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement
                : doc.RootElement.TryGetProperty("domains", out var domains) && domains.ValueKind == JsonValueKind.Array ? domains
                : default;
            var parsed = new List<string>();
            if (array.ValueKind == JsonValueKind.Array)
                foreach (var item in array.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { } text) parsed.Add(text);
            entries = parsed;
        }
        else
        {
            entries = trimmed.Split('\n').Select(line =>
            {
                var hash = line.IndexOf('#');
                return (hash >= 0 ? line[..hash] : line).Trim();
            });
        }
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var domain = entry.Trim().ToLowerInvariant();
            if (domain.StartsWith("0.0.0.0 ", StringComparison.Ordinal) || domain.StartsWith("127.0.0.1 ", StringComparison.Ordinal))
                domain = domain[(domain.IndexOf(' ') + 1)..].Trim();
            if (domain.StartsWith("*.", StringComparison.Ordinal)) domain = domain[2..];
            if (domain.StartsWith("https://", StringComparison.Ordinal)) domain = domain[8..];
            else if (domain.StartsWith("http://", StringComparison.Ordinal)) domain = domain[7..];
            var slash = domain.IndexOfAny(['/', ':']);
            if (slash >= 0) domain = domain[..slash];
            if (domain.StartsWith("www.", StringComparison.Ordinal)) domain = domain[4..];
            if (!DomainPattern.IsMatch(domain) || domain.Length > 253) continue;
            if (OfficialHosts.Any(official => domain == official || domain.EndsWith("." + official, StringComparison.Ordinal))) continue;
            if (!seen.Add(domain)) continue;
            result.Add(domain);
            if (result.Count >= max) break;
        }
        return result;
    }

    internal static async Task<string> Download(string url, bool allowPrivate, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0)
            throw new InvalidOperationException("the list address is not a public http(s) url");
        // The waiver is consulted here only; DNS/address vetting stays the default for every other
        // caller (previews, Bluesky, domain verification).
        if (!allowPrivate)
        {
            if (IPAddress.TryParse(uri.IdnHost, out var literal))
            {
                if (!PublicPreviewHttp.PublicAddress(literal)) throw new InvalidOperationException("the list address is not public");
            }
            else
            {
                var records = await Dns.GetHostAddressesAsync(uri.IdnHost, ct);
                if (records.Length == 0 || records.Any(address => !PublicPreviewHttp.PublicAddress(address)))
                    throw new InvalidOperationException("the list address is not public");
            }
        }
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(5) };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd("text/plain, application/json");
        request.Headers.UserAgent.ParseAdd("Spacebar/1.0");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"the list answered {(int)response.StatusCode}");
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length > 8 * 1024 * 1024) throw new InvalidOperationException("the list is larger than 8MB");
        return System.Text.Encoding.UTF8.GetString(bytes);
    }

    private static async Task<JsonObject> Load(SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, "SELECT settings FROM dbo.instance_automod_config WITH (UPDLOCK, HOLDLOCK) WHERE id = 1;", null);
        var json = await cmd.ExecuteScalarAsync(ct) as string;
        return string.IsNullOrEmpty(json) ? new JsonObject() : JsonNode.Parse(json) as JsonObject ?? new JsonObject();
    }

    private static async Task Save(SpacebarDatabase database, JsonObject settings, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, """
            MERGE dbo.instance_automod_config AS target
            USING (SELECT 1 AS id) AS source ON target.id = source.id
            WHEN MATCHED THEN UPDATE SET settings = @settings, updated_at = SYSUTCDATETIME()
            WHEN NOT MATCHED THEN INSERT (id, settings) VALUES (1, @settings);
            """, null, ("settings", settings.ToJsonString()));
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
