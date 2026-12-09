// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss e9d908f3 src/connections/Steam/index.ts and openid.ts. Steam is OpenID 2.0:
// the callback carries openid_params, not an authorization code.
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace Spacebar.Server;

internal static class SteamLinking
{
    private const string DefaultOpenIdEndpoint = "https://steamcommunity.com/openid/login";
    private const string DefaultPlayerSummaries = "https://api.steampowered.com/ISteamUser/GetPlayerSummaries/v2/";
    private const string DefaultProfileXml = "https://steamcommunity.com/profiles/";
    private static string OpenIdEndpoint(IConfiguration configuration) => configuration["Spacebar:Connections:steam:openIdEndpoint"] ?? DefaultOpenIdEndpoint;
    private static string PlayerSummaries(IConfiguration configuration) => configuration["Spacebar:Connections:steam:playerSummariesUrl"] ?? DefaultPlayerSummaries;
    private static string ProfileXml(IConfiguration configuration) => configuration["Spacebar:Connections:steam:profileXmlBase"] ?? DefaultProfileXml;
    private const string OpenIdNs = "http://specs.openid.net/auth/2.0";
    private const string IdentifierSelect = OpenIdNs + "/identifier_select";
    private const long NonceLifetimeMs = 10 * 60 * 1000;
    private static readonly Regex ClaimedId = new(@"^https://steamcommunity\.com/openid/id/(\d{17})$", RegexOptions.CultureInvariant);
    private static readonly string[] RequiredSignedFields = ["op_endpoint", "claimed_id", "identity", "return_to", "response_nonce"];

    // Steam.isAvailable: enabled (thirdParty proxy included) and an origin (isConfigured is publicWebOrigin()).
    internal static async Task<bool> AvailableAsync(IntegrationSettings settings, CancellationToken ct)
    {
        if (!(await settings.ConnectionsAsync(ct))["steam"].Enabled) return false;
        return await settings.ConnectionOriginAsync(ct) is not (null, _);
    }

    internal static async Task<IResult> AuthorizeAsync(HttpContext http, IntegrationSettings settings, ConnectionState states, IConfiguration configuration, CancellationToken ct)
    {
        if (!await AvailableAsync(settings, ct)) return IntegrationEndpoints.DisabledProvider(http.Request);
        var (origin, _) = await settings.ConnectionOriginAsync(ct);
        var redirect = await settings.RedirectUriAsync("steam", ct);
        if (origin is null || redirect is null)
            return IntegrationEndpoints.FieldError(http.Request, "provider_id", "This connection has no valid frontend callback configured.");
        var state = states.Issue("steam", new ConnectionGrant(ClientCompatibility.UserId(http), "", redirect, null));
        if (state is null) return IntegrationEndpoints.Error(http.Request, 429, 0, "Too many pending connection requests.");
        var returnTo = QueryHelpers.AddQueryString(redirect, "state", state);
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { url = LoginUrl(returnTo, origin, OpenIdEndpoint(configuration)) });
    }

    internal static async Task<IResult> CallbackAsync(HttpContext http, IntegrationSettings settings, ConnectionState states,
        IHttpClientFactory clients, SpacebarDatabase database, SpacebarSnowflake snowflakes, SpacebarEvents events, IConfiguration configuration, CancellationToken ct)
    {
        var request = http.Request;
        if (!await AvailableAsync(settings, ct)) return IntegrationEndpoints.DisabledProvider(request);
        if (!request.HasJsonContentType()) return Results.StatusCode(415);
        JsonElement body;
        try { body = await request.ReadFromJsonAsync<JsonElement>(ct); }
        catch (JsonException) { return IntegrationEndpoints.Error(request, 400, 50109, "The request body contains invalid JSON."); }
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("state", out var stateEl) || stateEl.ValueKind != JsonValueKind.String)
            return IntegrationEndpoints.FieldError(request, "state", "A state is required.");
        var openid = new Dictionary<string, string>(StringComparer.Ordinal);
        if (body.TryGetProperty("openid_params", out var rawParams) && rawParams.ValueKind == JsonValueKind.Object)
            foreach (var property in rawParams.EnumerateObject())
                if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { } text) openid[property.Name] = text;
        var state = stateEl.GetString()!;
        var grant = states.Take("steam", state);
        if (grant is null) return IntegrationEndpoints.Error(request, 400, 50012, "Invalid OAuth2 state");
        var steamId = SteamIdFromAssertion(openid, grant.RedirectUri, state, OpenIdEndpoint(configuration));
        if (steamId is null)
            return IntegrationEndpoints.Error(request, 400, 0, "Steam: the sign in response was incomplete or expired. Try connecting again.");

        using var client = clients.CreateClient(ProviderHttp.ClientName);
        using var check = new HttpRequestMessage(HttpMethod.Post, OpenIdEndpoint(configuration)) { Content = new FormUrlEncodedContent(CheckAuthenticationBody(openid)) };
        try
        {
            using var response = await client.SendAsync(check, ct);
            if (!response.IsSuccessStatusCode || !IsValidCheckAuthenticationResponse(await response.Content.ReadAsStringAsync(ct)))
                return IntegrationEndpoints.Error(request, 400, 0, "Steam: the sign in wasn't confirmed. Try connecting again.");
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return IntegrationEndpoints.Error(request, 400, 0, "Steam: the sign in wasn't confirmed. Try connecting again.");
        }

        var apiKey = (await settings.ConnectionsAsync(ct))["steam"].ApiKey;
        var name = await PersonaNameAsync(client, steamId, apiKey, configuration, ct);
        return await StoreAsync(database, snowflakes, events, grant.UserId, steamId, name, ct);
    }

    // openid.ts steamLoginUrl.
    private static string LoginUrl(string returnTo, string realm, string endpoint) => QueryHelpers.AddQueryString(endpoint, new Dictionary<string, string?>
    {
        ["openid.ns"] = OpenIdNs, ["openid.mode"] = "checkid_setup", ["openid.return_to"] = returnTo,
        ["openid.realm"] = realm, ["openid.identity"] = IdentifierSelect, ["openid.claimed_id"] = IdentifierSelect,
    });

    // openid.ts steamIdFromAssertion: claimed id, signed fields, return_to (same origin/path and state) and a fresh nonce.
    private static string? SteamIdFromAssertion(Dictionary<string, string> p, string redirectUri, string state, string openIdEndpoint)
    {
        if (p.GetValueOrDefault("openid.ns") != OpenIdNs || p.GetValueOrDefault("openid.mode") != "id_res" || p.GetValueOrDefault("openid.op_endpoint") != openIdEndpoint) return null;
        var claimed = p.GetValueOrDefault("openid.claimed_id");
        var match = claimed is null ? Match.Empty : ClaimedId.Match(claimed);
        if (!match.Success || p.GetValueOrDefault("openid.identity") != claimed) return null;
        var signed = (p.GetValueOrDefault("openid.signed") ?? "").Split(',');
        if (!RequiredSignedFields.All(signed.Contains) || !p.ContainsKey("openid.sig") || !p.ContainsKey("openid.assoc_handle")) return null;
        if (!Uri.TryCreate(p.GetValueOrDefault("openid.return_to"), UriKind.Absolute, out var returnTo)) return null;
        if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out var expected)) return null;
        if (returnTo.GetLeftPart(UriPartial.Authority) != expected.GetLeftPart(UriPartial.Authority) || returnTo.AbsolutePath != expected.AbsolutePath) return null;
        if (QueryHelpers.ParseQuery(returnTo.Query).GetValueOrDefault("state").ToString() != state) return null;
        var nonce = p.GetValueOrDefault("openid.response_nonce") ?? "";
        if (!DateTimeOffset.TryParse(nonce.Length >= 20 ? nonce[..20] : nonce, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var issuedAt)) return null;
        if (Math.Abs((DateTimeOffset.UtcNow - issuedAt).TotalMilliseconds) > NonceLifetimeMs) return null;
        return match.Groups[1].Value;
    }

    private static Dictionary<string, string> CheckAuthenticationBody(Dictionary<string, string> parameters)
    {
        var body = parameters.Where(pair => pair.Key.StartsWith("openid.", StringComparison.Ordinal))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        body["openid.mode"] = "check_authentication";
        return body;
    }

    private static bool IsValidCheckAuthenticationResponse(string text) =>
        text.Split('\n').Any(line => line.Trim() == "is_valid:true");

    // Steam/index.ts personaName: the Web API (with a key), then the profile XML, then the id.
    private static async Task<string> PersonaNameAsync(HttpClient client, string steamId, string? apiKey, IConfiguration configuration, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(apiKey))
        {
            try
            {
                var url = QueryHelpers.AddQueryString(PlayerSummaries(configuration),
                    new Dictionary<string, string?> { ["key"] = apiKey, ["steamids"] = steamId });
                using var response = await client.GetAsync(url, ct);
                if (response.IsSuccessStatusCode)
                {
                    using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                    if (document.RootElement.TryGetProperty("response", out var root) && root.TryGetProperty("players", out var players) && players.ValueKind == JsonValueKind.Array)
                        foreach (var player in players.EnumerateArray())
                            if (player.TryGetProperty("steamid", out var id) && id.GetString() == steamId
                                && player.TryGetProperty("personaname", out var persona) && persona.GetString()?.Trim() is { Length: > 0 } name)
                                return name.Length > 100 ? name[..100] : name;
                }
            }
            catch (Exception e) when (e is HttpRequestException or IOException or JsonException or OperationCanceledException && !ct.IsCancellationRequested) { }
        }
        try
        {
            using var response = await client.GetAsync(ProfileXml(configuration) + steamId + "/?xml=1", ct);
            if (response.IsSuccessStatusCode)
            {
                var match = Regex.Match(await response.Content.ReadAsStringAsync(ct), @"<steamID>\s*(?:<!\[CDATA\[([\s\S]*?)\]\]>|([^<]*))\s*</steamID>");
                var name = (match.Success ? match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value : "").Trim();
                if (name.Length > 0) return name.Length > 100 ? name[..100] : name;
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested) { }
        return steamId;
    }

    private static async Task<IResult> StoreAsync(SpacebarDatabase database, SpacebarSnowflake snowflakes, SpacebarEvents events,
        long userId, string steamId, string name, CancellationToken ct)
    {
        var id = snowflakes.Next();
        await using var db = await database.OpenAsync(ct);
        await using var tx = db.BeginTransaction();
        await using var command = AccountSql.Command(db, """
            IF EXISTS (SELECT 1 FROM dbo.users WITH (UPDLOCK, ROWLOCK) WHERE id=@user AND deleted=0 AND disabled=0)
                INSERT INTO dbo.connected_accounts (id,user_id,external_id,type,name,friend_sync,revoked,show_activity,verified,
                                                    visibility,integrations,metadata_visibility,two_way_link)
                OUTPUT inserted.id
                SELECT @id,@user,@external,N'steam',@name,0,0,0,1,1,N'[]',0,0
                WHERE NOT EXISTS (SELECT 1 FROM dbo.connected_accounts WHERE user_id=@user AND type=N'steam' AND external_id=@external);
            """, tx, ("id", id), ("user", userId), ("external", steamId), ("name", name));
        var inserted = await command.ExecuteScalarAsync(ct) is long;
        await tx.CommitAsync(ct);
        if (inserted)
            events.PublishToUser(userId, "USER_CONNECTIONS_UPDATE", new
            {
                id = AccountSql.Id(id), user_id = AccountSql.Id(userId), external_id = steamId, type = "steam", name,
                friend_sync = false, verified = true, revoked = false, show_activity = 0,
                visibility = 1, integrations = Array.Empty<string>(), metadata_visibility = 0, two_way_link = false
            });
        return Results.NoContent();
    }
}
