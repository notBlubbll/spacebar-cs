// SPDX-License-Identifier: AGPL-3.0-or-later
// Provider protocols: Copyright (C) Spacebar and Spacebar Contributors.
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Spacebar.Server;

internal sealed record ExternalIdentity(string Id, string Name, bool Verified = true);
internal sealed record ExternalConnection(ExternalIdentity Identity, string? TokenData);

internal sealed record ConnectionProvider(string Id, string AuthorizeUrl, string TokenUrl, string ProfileUrl, string Scope,
    string NameField = "name", bool OpenId = false, bool NeedsApiKey = false,
    bool AuthorizeScope = true, bool AuthorizeRedirect = true,
    bool TokenRedirect = true, bool TokenClientId = true, bool BasicTokenAuth = false)
{
    // Endpoint overrides for local integration contracts. Unset keys keep the pinned upstream URLs.
    internal ConnectionProvider WithOverrides(IConfiguration configuration)
    {
        string? Get(string key) => configuration[$"Spacebar:Connections:{Id}:{key}"];
        return this with
        {
            AuthorizeUrl = Get("authorizeUrl") ?? AuthorizeUrl,
            TokenUrl = Get("tokenUrl") ?? TokenUrl,
            ProfileUrl = Get("profileUrl") ?? ProfileUrl,
        };
    }

    // handleCallback's missing-code branch differs per provider in discord-oss: a plain
    // Error("No code provided") for most, GENERAL_ERROR for Twitter, and providerFailure for
    // Bungie/Roblox. The generic route used to answer one shape for all of them.
    internal (int Status, int Code, string Message) MissingCode => Id switch
    {
        "twitter" => (400, 0, "General error (such as a malformed request body, amongst other things)"),
        "bungie" => (400, 0, "Bungie.net: the sign in was cancelled."),
        "roblox" => (400, 0, "Roblox: the sign in was cancelled."),
        _ => (500, 0, "No code provided"),
    };

    internal string AuthorizationUrl(string state, ConnectionGrant grant)
    {
        var query = new Dictionary<string, string?> { ["client_id"] = grant.ClientId, ["state"] = state };
        if (AuthorizeRedirect) query["redirect_uri"] = grant.RedirectUri;
        if (AuthorizeScope) query["scope"] = Scope;
        if (Id != "github") query.Add("response_type", "code");
        switch (Id)
        {
            case "facebook": query.Add("display", "popup"); break;
            case "discord": query.Add("consent", "none"); break;
            case "xbox": query.Add("approval_prompt", "auto"); break;
            case "twitter":
                query.Add("code_challenge_method", "S256");
                query.Add("code_challenge", WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(grant.Verifier!))));
                break;
        }
        return QueryHelpers.AddQueryString(AuthorizeUrl, query);
    }

    internal async Task<ExternalConnection> ConnectAsync(HttpClient client, ConnectionGrant grant, string secret, string code, CancellationToken ct)
    {
        using var request = TokenRequest(grant, secret, code);
        if (NeedsApiKey) request.Headers.TryAddWithoutValidation("X-API-Key", grant.Extra ?? "");
        var token = await ProviderHttp.ReadAsync(client, request, ct);
        var accessToken = token.Text("access_token");
        if (accessToken.Any(c => c is < '!' or > '~')) throw new ProviderResponseException();
        var identity = Id == "xbox" ? await XboxIdentityAsync(client, accessToken, ct) : await IdentityAsync(client, grant.ClientId, accessToken, token, grant.Extra, ct);

        string? tokenData = null;
        if (Id is "spotify" or "twitch" or "twitter" or "xbox" or "youtube")
        {
            var data = new Dictionary<string, object?> { ["access_token"] = accessToken, ["fetched_at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
            foreach (var key in new[] { "refresh_token", "token_type", "scope", "expires_in", "expires_at" })
                if (token.TryGetProperty(key, out var value)) data[key] = value;
            tokenData = JsonSerializer.Serialize(data);
        }
        return new(identity, tokenData);
    }

    private HttpRequestMessage TokenRequest(ConnectionGrant grant, string secret, string code)
    {
        if (Id == "facebook")
            return new(HttpMethod.Get, QueryHelpers.AddQueryString(TokenUrl, new Dictionary<string, string?>
            {
                ["client_id"] = grant.ClientId, ["client_secret"] = secret, ["code"] = code, ["redirect_uri"] = grant.RedirectUri
            }));

        var form = new Dictionary<string, string> { ["code"] = code };
        var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl);
        if (Id != "github") form.Add("grant_type", "authorization_code");
        if (TokenRedirect) form.Add("redirect_uri", grant.RedirectUri);
        if (BasicTokenAuth)
            request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(grant.ClientId + ":" + secret)));
        else form.Add("client_secret", secret);
        if (TokenClientId) form.Add("client_id", grant.ClientId);
        if (Id == "twitter") form.Add("code_verifier", grant.Verifier!);
        if (Id == "xbox") form.Add("scope", Scope);
        request.Content = new FormUrlEncodedContent(form);
        return request;
    }

    private async Task<ExternalIdentity> IdentityAsync(HttpClient client, string clientId, string accessToken, JsonElement token, string? apiKey, CancellationToken ct)
    {
        var url = ProfileUrl;
        string? accountId = null;
        if (Id == "epicgames")
        {
            accountId = EpicAccountId(token, accessToken);
            url = QueryHelpers.AddQueryString(url, "accountId", accountId);
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (Id == "twitch") request.Headers.Add("Client-Id", clientId);
        if (NeedsApiKey) request.Headers.TryAddWithoutValidation("X-API-Key", apiKey ?? "");
        var user = await ProviderHttp.ReadAsync(client, request, ct);
        switch (Id)
        {
            case "epicgames":
                user = user.FirstItem();
                if (user.Identifier("accountId") != accountId) throw new ProviderResponseException();
                return new(accountId!, user.Text("displayName", 255));
            case "youtube":
                user = user.Field("items").FirstItem();
                return new(user.Identifier("id"), user.Field("snippet").Text("title", 255));
            case "bungie":
            {
                // Bungie/index.ts: ErrorCode must be 1 and the token membership must match the user.
                var error = user.TryGetProperty("ErrorCode", out var code) && code.ValueKind == JsonValueKind.Number ? code.GetInt32() : 0;
                var netUser = user.TryGetProperty("Response", out var response) && response.ValueKind == JsonValueKind.Object
                    ? response.Field("bungieNetUser") : throw new ProviderResponseException();
                if (error != 1) throw new ProviderResponseException();
                var external = netUser.Identifier("membershipId");
                var membership = token.TryGetProperty("membership_id", out var raw)
                    ? raw.ValueKind == JsonValueKind.String ? raw.GetString() : raw.ToString() : null;
                if (external != membership) throw new ProviderResponseException();
                var display = BungieDisplayName(netUser);
                return new(external, display.Length > 100 ? display[..100] : display);
            }
            case "twitch": user = user.Field("data").FirstItem(); break;
            case "twitter": user = user.Field("data"); break;
        }
        if (Id == "roblox")
        {
            // Roblox/index.ts: sub must be numeric; preferred_username, then nickname, then name.
            var sub = user.Identifier("sub");
            if (!sub.All(char.IsAsciiDigit)) throw new ProviderResponseException();
            var name = Optional(user, "preferred_username") ?? Optional(user, "nickname") ?? Optional(user, "name") ?? sub;
            return new(sub, name.Length > 100 ? name[..100] : name, true);
        }
        var displayName = Id switch
        {
            "battlenet" => user.Text("battletag", 255),
            "discord" => DiscordAccountName(user),
            "github" => user.Text("login", 255),
            "spotify" or "twitch" => user.Text("display_name", 255),
            "twitter" => user.Text("username", 64),
            _ => user.Text(NameField, 255)
        };
        var verified = Id != "reddit" || user.Field("has_verified_email").ValueKind == JsonValueKind.True;
        return new(user.Identifier("id"), displayName, verified);
    }

    private static string? Optional(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

    // Bungie/index.ts bungieDisplayName: global name#0000, else uniqueName, displayName, membershipId.
    private static string BungieDisplayName(JsonElement user)
    {
        var cached = Optional(user, "cachedBungieGlobalDisplayName");
        if (cached is not null && user.TryGetProperty("cachedBungieGlobalDisplayNameCode", out var code)
            && code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var number))
            return cached + "#" + number.ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
        return Optional(user, "uniqueName") ?? Optional(user, "displayName") ?? user.Identifier("membershipId");
    }

    // Discord/accountName.ts: the legacy "name#tag" only when the discriminator is present and not "0".
    private static string DiscordAccountName(JsonElement user)
    {
        var username = user.Text("username", 240);
        var discriminator = user.TryGetProperty("discriminator", out var tag) && tag.ValueKind == JsonValueKind.String ? tag.GetString() : null;
        return string.IsNullOrEmpty(discriminator) || discriminator == "0" ? username : username + "#" + discriminator;
    }

    private static string EpicAccountId(JsonElement token, string accessToken)
    {
        if (token.TryGetProperty("account_id", out _)) return token.Text("account_id", 255);
        // Older Epic responses expose the account ID only in the token they just issued.
        var parts = accessToken.Split('.');
        if (parts.Length != 3) throw new ProviderResponseException();
        try
        {
            using var payload = JsonDocument.Parse(WebEncoders.Base64UrlDecode(parts[1]));
            return payload.RootElement.Text("sub", 255);
        }
        catch (Exception e) when (e is FormatException or JsonException) { throw new ProviderResponseException(); }
    }

    private async Task<ExternalIdentity> XboxIdentityAsync(HttpClient client, string token, CancellationToken ct)
    {
        const string userAuth = "https://user.auth.xboxlive.com/user/authenticate";
        var userToken = await XboxPostAsync(client, userAuth, new
        {
            RelyingParty = "http://auth.xboxlive.com", TokenType = "JWT",
            Properties = new { AuthMethod = "RPS", SiteName = "user.auth.xboxlive.com", RpsTicket = "d=" + token }
        }, ct);
        var claims = await XboxPostAsync(client, ProfileUrl, new
        {
            RelyingParty = "http://xboxlive.com", TokenType = "JWT",
            Properties = new { UserTokens = new[] { userToken.Text("Token") }, SandboxId = "RETAIL" }
        }, ct);
        var account = claims.Field("DisplayClaims").Field("xui").FirstItem();
        return new(account.Identifier("xid"), account.Text("gtg", 255));
    }

    private static async Task<JsonElement> XboxPostAsync(HttpClient client, string url, object body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body, options: JsonSerializerOptions.Default) };
        request.Headers.Add("x-xbl-contract-version", "3");
        return await ProviderHttp.ReadAsync(client, request, ct);
    }
}

internal static class ConnectionProviders
{
    // Only these pinned endpoints may receive Spacebar's OAuth credentials or a provider's bearer token.
    internal static readonly IReadOnlyDictionary<string, ConnectionProvider> All = new ConnectionProvider[]
    {
        new("battlenet", "https://oauth.battle.net/authorize", "https://oauth.battle.net/token", "https://us.battle.net/oauth/userinfo", ""),
        // Bungie: no redirect_uri or scope on authorize; Basic token auth plus X-API-Key.
        new("bungie", "https://www.bungie.net/en/OAuth/Authorize", "https://www.bungie.net/Platform/App/OAuth/token/", "https://www.bungie.net/Platform/User/GetMembershipsForCurrentUser/", "",
            NeedsApiKey: true, AuthorizeScope: false, AuthorizeRedirect: false, TokenRedirect: false, TokenClientId: false, BasicTokenAuth: true),
        new("discord", "https://discord.com/api/oauth2/authorize", "https://discord.com/api/oauth2/token", "https://discord.com/api/users/@me", "identify"),
        new("epicgames", "https://www.epicgames.com/id/authorize", "https://api.epicgames.dev/epic/oauth/v1/token", "https://api.epicgames.dev/epic/id/v1/accounts", "basic profile",
            TokenRedirect: false, TokenClientId: false, BasicTokenAuth: true),
        new("facebook", "https://www.facebook.com/v14.0/dialog/oauth", "https://graph.facebook.com/v14.0/oauth/access_token", "https://graph.facebook.com/v14.0/me", "public_profile"),
        new("github", "https://github.com/login/oauth/authorize", "https://github.com/login/oauth/access_token", "https://api.github.com/user", "read:user"),
        new("reddit", "https://www.reddit.com/api/v1/authorize", "https://www.reddit.com/api/v1/access_token", "https://oauth.reddit.com/api/v1/me", "identity",
            TokenClientId: false, BasicTokenAuth: true),
        new("roblox", "https://apis.roblox.com/oauth/v1/authorize", "https://apis.roblox.com/oauth/v1/token", "https://apis.roblox.com/oauth/v1/userinfo", "openid profile",
            TokenRedirect: false),
        new("spotify", "https://accounts.spotify.com/authorize", "https://accounts.spotify.com/api/token", "https://api.spotify.com/v1/me", "user-read-private user-read-playback-state user-read-currently-playing user-modify-playback-state",
            TokenClientId: false, BasicTokenAuth: true),
        // Steam is OpenID, handled by SteamLinking; the entry only feeds the provider lists.
        new("steam", "https://steamcommunity.com/openid/login", "https://steamcommunity.com/openid/login", "https://api.steampowered.com/ISteamUser/GetPlayerSummaries/v2/", "",
            NameField: "personaname", OpenId: true),
        new("twitch", "https://id.twitch.tv/oauth2/authorize", "https://id.twitch.tv/oauth2/token", "https://api.twitch.tv/helix/users", "channel_subscriptions channel_check_subscription channel:read:subscriptions"),
        new("twitter", "https://x.com/i/oauth2/authorize", "https://api.x.com/2/oauth2/token", "https://api.x.com/2/users/me", "users.read tweet.read offline.access",
            BasicTokenAuth: true),
        new("xbox", "https://login.live.com/oauth20_authorize.srf", "https://login.live.com/oauth20_token.srf", "https://xsts.auth.xboxlive.com/xsts/authorize", "Xboxlive.signin Xboxlive.offline_access",
            BasicTokenAuth: true),
        new("youtube", "https://accounts.google.com/o/oauth2/v2/auth", "https://oauth2.googleapis.com/token", "https://www.googleapis.com/youtube/v3/channels?mine=true&part=snippet", "https://www.googleapis.com/auth/youtube.readonly")
    }.ToDictionary(provider => provider.Id, StringComparer.Ordinal);
}
