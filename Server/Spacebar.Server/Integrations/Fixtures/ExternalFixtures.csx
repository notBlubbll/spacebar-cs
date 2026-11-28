// Compiled only in the disposable verifier, never in the server. No real provider requests are possible.
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

internal sealed class FixtureClock : TimeProvider
{
    internal DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class ExternalFixtures : HttpMessageHandler
{
    private sealed record Service(string Id, string Authorize, string Token, string Profile, string UserJson, string Name);
    private static readonly Service[] Services =
    [
        new("battlenet", "oauth.battle.net/authorize", "oauth.battle.net/token", "us.battle.net/oauth/userinfo", """{"id":99,"battletag":"battle#123"}""", "battle#123"),
        new("discord", "discord.com/api/oauth2/authorize", "discord.com/api/oauth2/token", "discord.com/api/users/@me", """{"id":"99","username":"user","discriminator":"0001"}""", "user#0001"),
        new("epicgames", "www.epicgames.com/id/authorize", "api.epicgames.dev/epic/oauth/v1/token", "api.epicgames.dev/epic/id/v1/accounts", """[{"accountId":"99","displayName":"Epic"}]""", "Epic"),
        new("facebook", "www.facebook.com/v14.0/dialog/oauth", "graph.facebook.com/v14.0/oauth/access_token", "graph.facebook.com/v14.0/me", """{"id":"99","name":"Facebook"}""", "Facebook"),
        new("github", "github.com/login/oauth/authorize", "github.com/login/oauth/access_token", "api.github.com/user", """{"id":99,"login":"git-user"}""", "git-user"),
        new("reddit", "www.reddit.com/api/v1/authorize", "www.reddit.com/api/v1/access_token", "oauth.reddit.com/api/v1/me", """{"id":"99","has_verified_email":false,"name":"redditor"}""", "redditor"),
        new("spotify", "accounts.spotify.com/authorize", "accounts.spotify.com/api/token", "api.spotify.com/v1/me", """{"id":"99","display_name":"Spotify"}""", "Spotify"),
        new("twitch", "id.twitch.tv/oauth2/authorize", "id.twitch.tv/oauth2/token", "api.twitch.tv/helix/users", """{"data":[{"id":"99","display_name":"Twitch"}]}""", "Twitch"),
        new("twitter", "twitter.com/i/oauth2/authorize", "api.twitter.com/2/oauth2/token", "api.twitter.com/2/users/me", """{"data":{"id":"99","name":"Twitter"}}""", "Twitter"),
        new("xbox", "login.live.com/oauth20_authorize.srf", "login.live.com/oauth20_token.srf", "xsts.auth.xboxlive.com/xsts/authorize", """{"DisplayClaims":{"xui":[{"xid":"99","gtg":"Xbox"}]}}""", "Xbox"),
        new("youtube", "accounts.google.com/o/oauth2/v2/auth", "oauth2.googleapis.com/token", "www.googleapis.com/youtube/v3/channels", """{"items":[{"id":"99","snippet":{"title":"YouTube"}}]}""", "YouTube")
    ];
    internal static IReadOnlyList<string> Ids => Services.Select(x => x.Id).ToArray();
    internal static string Name(string id) => Services.Single(x => x.Id == id).Name;
    internal static string Authorize(string id) => "https://" + Services.Single(x => x.Id == id).Authorize;
    internal string? Challenge { get; set; }
    internal readonly ConcurrentDictionary<string, int> Requests = new();
    internal static void Check(bool result, string detail)
    {
        if (!result) throw new InvalidOperationException("Fixture assertion failed: " + detail);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        Check(uri.Scheme == "https", "fixed HTTPS transport");
        var target = uri.Host + uri.AbsolutePath;
        Requests.AddOrUpdate(target, 1, (_, count) => count + 1);
        var query = QueryHelpers.ParseQuery(uri.Query);
        var text = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        if (uri.Host == "api.klipy.com")
        {
            var action = uri.Segments.Last();
            Check(request.Method == HttpMethod.Get && uri.AbsolutePath == "/api/v1/fixture-key/gifs/" + action, "Klipy method and API key segment");
            Check(query.ContainsKey("locale"), "Klipy locale");
            if (action == "categories") return Json("""{"result":true,"data":{"categories":[{"query":"happy","preview_url":"https://media.fixture/cat.gif"}]}}""");
            Check(action is "trending" or "search", "Klipy fixed endpoint");
            if (action == "search")
            {
                if (query["q"] == "fixture-failure") return new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new("https://unknown.invalid/") } };
                Check(query["q"] == "a & b#c" && query.Count == 2, "Klipy search encoded as one value");
            }
            return Json("""{"result":true,"data":{"data":[{"id":21,"slug":"cat","title":"Cat","file":{"hd":{"gif":{"url":"https://media.fixture/cat.gif","width":120,"height":80},"mp4":{"url":"https://media.fixture/cat.mp4"}}}}]}}""");
        }
        if (target == "user.auth.xboxlive.com/user/authenticate")
        {
            using var json = JsonDocument.Parse(text);
            Check(request.Method == HttpMethod.Post && request.Headers.GetValues("x-xbl-contract-version").Single() == "3" &&
                json.RootElement.GetProperty("Properties").GetProperty("RpsTicket").GetString() == "d=fixture-access-xbox", "Xbox RPS ticket");
            return Json("""{"Token":"fixture-user-token"}""");
        }
        var service = Services.SingleOrDefault(x => x.Token == target || x.Profile == target) ?? throw new InvalidOperationException("Unexpected fixture URI: " + target);
        if (target == service.Profile)
        {
            if (service.Id == "xbox")
            {
                using var json = JsonDocument.Parse(text);
                Check(request.Method == HttpMethod.Post && json.RootElement.GetProperty("Properties").GetProperty("UserTokens")[0].GetString() == "fixture-user-token", "Xbox XSTS exchange");
            }
            else Check(request.Method == HttpMethod.Get && request.Headers.Authorization?.ToString() == "Bearer fixture-access-" + service.Id, "scoped profile bearer");
            if (service.Id == "epicgames") Check(query["accountId"] == "99", "Epic requested account");
            if (service.Id == "twitch") Check(request.Headers.GetValues("Client-Id").Single() == "fixture-client", "Twitch client ID");
            return Json(service.UserJson);
        }
        var fields = request.Method == HttpMethod.Post ? QueryHelpers.ParseQuery(text) : query;
        Check(request.Method == (service.Id == "facebook" ? HttpMethod.Get : HttpMethod.Post), "token request method for " + service.Id);
        if (fields["grant_type"] == "refresh_token")
        {
            Check(service.Id == "twitch" && request.Content?.Headers.ContentType?.MediaType == "application/x-www-form-urlencoded" &&
                fields["client_id"] == "fixture-client" && fields["client_secret"] == "fixture-secret", "fixed Twitch refresh endpoint and credentials");
            return fields["refresh_token"].ToString() switch
            {
                "fixture-rotate" => Json("""{"access_token":"fixture-new","refresh_token":"fixture-rotated","expires_in":3600,"token_type":"bearer"}"""),
                "fixture-revoked" => new HttpResponseMessage(HttpStatusCode.Unauthorized),
                "fixture-busy" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                _ => throw new InvalidOperationException("Unexpected fixture refresh token")
            };
        }
        if (service.Id == "github" && fields["code"] == "fixture-denied") return new HttpResponseMessage(HttpStatusCode.BadRequest);
        Check(fields["code"] == "fixture-code", "code passed to token endpoint");
        if (service.Id is "epicgames" or "reddit" or "spotify" or "twitter" or "xbox")
            Check(request.Headers.Authorization?.ToString() == "Basic " + Convert.ToBase64String("fixture-client:fixture-secret"u8.ToArray()), "HTTP Basic client credentials");
        else Check(fields["client_id"] == "fixture-client" && fields["client_secret"] == "fixture-secret", "client credentials");
        if (service.Id != "epicgames") Check(fields["redirect_uri"] == $"https://client.fixture.invalid/connections/{service.Id}/callback", "trusted callback URI");
        if (service.Id == "twitter")
        {
            var bytes = Encoding.ASCII.GetBytes(fields["code_verifier"].ToString());
            Check(Challenge == WebEncoders.Base64UrlEncode(SHA256.HashData(bytes)), "PKCE verifier");
        }
        return Json(JsonSerializer.Serialize(new { access_token = "fixture-access-" + service.Id, account_id = "99", refresh_token = "fixture-refresh", expires_in = 30 }));
    }

    private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
}
