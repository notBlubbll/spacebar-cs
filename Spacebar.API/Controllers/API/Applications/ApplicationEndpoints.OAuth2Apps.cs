// SPDX-License-Identifier: AGPL-3.0-or-later
// rigel src/routes/api/oauth2.rs -- OAuth2 application management. The application read,
// write, bot-profile and bot-token handlers already live in this module for the
// /applications owner (ApplicationEndpoints.cs / BotsAndAuthorization.cs); this file adds
// their /oauth2 aliases, the public projection, the consent endpoint and the owner-404
// wrapper that oldcord clients (which mounted the same paths first) expect.
//
// Routes in this file:
//   POST   /oauth2/applications
//   GET    /oauth2/applications/{application.id}
//   PATCH  /oauth2/applications/{application.id}
//   DELETE /oauth2/applications/{application.id}
//   PATCH  /oauth2/applications/{application.id}/bot
//   POST   /oauth2/applications/{application.id}/bot/reset-token
//   GET    /oauth2/applications/{application.id}/public
//   POST   /oauth2/authorize/consent
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Primitives;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    private static void MapOAuth2ApplicationManagement(WebApplication app)
    {
        void Map(string method, string path, Func<Request, Task<IResult>> handler) =>
            app.MapMethods(path, [method], (Func<HttpContext, Task<IResult>>)(context => Run(context, handler)));

        Map("POST", OAuth + "/applications", CreateApp);
        Map("GET", OAuth + "/applications/{appId:long}", OAuthGetApp);
        Map("PATCH", OAuth + "/applications/{appId:long}", OAuthEditApp);
        Map("DELETE", OAuth + "/applications/{appId:long}", OAuthDeleteApp);
        Map("PATCH", OAuth + "/applications/{appId:long}/bot", OAuthEditBot);
        Map("POST", OAuth + "/applications/{appId:long}/bot/reset-token", OAuthResetBotToken);
        Map("POST", OAuth + "/authorize/consent", AuthorizeConsent);
        // rigel's OptionalAuthUser: public application info needs no session, but a session still
        // personalizes bot_public and current_user.
        app.MapMethods(OAuth + "/applications/{appId:long}/public", ["GET"],
                (Func<HttpContext, Task<IResult>>)(context => Run(context, OAuthPublicApp)))
            .WithMetadata(new AllowAnonymousAttribute());
    }

    // The oldcord compatibility layer mounted GET/PATCH/DELETE /oauth2/applications/:id on the
    // same paths before this owner took them over, and its contract treats a non-owner exactly
    // like an unknown id (404 Unknown Application). Keep that wire behavior on the /oauth2
    // family; the /applications owner keeps its 20012 Access Denied.
    private static async Task<GuildRow> OAuthOwnedApp(Request r)
    {
        var app = await FindApp(r, r.Id("appId"));
        if (r.OAuth is { } oauth)
        {
            if (oauth.ApplicationId != app.Id()) throw new GuildError(403, 50001, "Missing Access");
            return app;
        }
        if (app.Id("owner_id") != r.User) throw UnknownApp();
        return app;
    }

    private static async Task<IResult> OAuthGetApp(Request r) =>
        Results.Json(await EfApplicationReads.AttachOwnerBot(r.Http, await OAuthOwnedApp(r), r.Ct));

    private static async Task<IResult> OAuthEditApp(Request r)
    {
        await OAuthOwnedApp(r);
        return await EditApp(r);
    }

    private static async Task<IResult> OAuthDeleteApp(Request r)
    {
        await OAuthOwnedApp(r);
        await DeleteApplication(r);
        return Results.NoContent();
    }

    private static async Task<IResult> OAuthEditBot(Request r)
    {
        await OAuthOwnedApp(r);
        return await EditBot(r);
    }

    private static async Task<IResult> OAuthResetBotToken(Request r)
    {
        await OAuthOwnedApp(r);
        return await ResetBot(r);
    }

    // rigel PublicApplicationResponse: application metadata, the install scopes, the public bot
    // summary and (when signed in) the viewer. bot_public is widened for the owner.
    private static async Task<IResult> OAuthPublicApp(Request r)
    {
        var app = await FindApp(r, r.Id("appId"));
        var bot = await PublicUser(r, app["bot_user_id"]);
        var current = r.User == 0 ? null : await PublicUser(r, r.User);
        var scopes = new List<string>();
        if (app.TryGetValue("install_params", out var install) && install is JsonElement { ValueKind: JsonValueKind.Object } parameters &&
            parameters.TryGetProperty("scopes", out var scopeArray) && scopeArray.ValueKind == JsonValueKind.Array)
            foreach (var scope in scopeArray.EnumerateArray())
                if (scope.GetString() is { Length: > 0 } text) scopes.Add(text);
        if (scopes.Count == 0) scopes.Add("bot");
        return Results.Json(new
        {
            id = Snow(app.Id()),
            name = app["name"],
            icon = app["icon"],
            description = app["description"] ?? "",
            redirect_uris = app.TryGetValue("redirect_uris", out var redirects) ? redirects : JsonSerializer.SerializeToElement(Array.Empty<string>()),
            scopes,
            bot_public = (r.User != 0 && app.Id("owner_id") == r.User) || app["bot_public"] is true,
            bot,
            current_user = current,
        });
    }

    // POST /oauth2/authorize/consent: the same consent/install pipeline as POST
    // /oauth2/authorize, but every documented field arrives in the JSON body (rigel
    // AuthorizeConsentRequest) instead of the query string. The response uses rigel's
    // {redirect_to} key; the shared core keeps {location} for the query-shaped route.
    private static async Task<IResult> AuthorizeConsent(Request r)
    {
        var body = await r.Body();
        GuildInput.Only(body, "authorize", "response_type", "client_id", "redirect_uri", "scope", "state",
            "permissions", "guild_id", "channel_id", "code_challenge", "code_challenge_method");
        if (!body.TryGetProperty("scope", out var scopeValue) || scopeValue.ValueKind != JsonValueKind.String ||
            scopeValue.GetString()!.Trim().Length == 0)
            throw GuildError.Invalid("scope");
        if (body.TryGetProperty("authorize", out var authorize) && !GuildInput.Bool(authorize, "authorize"))
            throw new GuildError(403, 50001, "OAuth2 authorization was not granted");
        if (body.TryGetProperty("channel_id", out var channel) && channel.ValueKind != JsonValueKind.Null)
            throw GuildError.Invalid("channel_id");
        var query = new Dictionary<string, StringValues>(StringComparer.Ordinal);
        foreach (var key in new[] { "client_id", "scope", "redirect_uri", "state", "response_type", "code_challenge", "code_challenge_method" })
            if (body.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null)
                query[key] = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
        var core = new Dictionary<string, object?>();
        foreach (var key in new[] { "guild_id", "permissions" })
            if (body.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null)
                core[key] = key == "guild_id" ? value.ToString() : JsonSerializer.Deserialize<object>(value.GetRawText());
        return await AuthorizeCore(r, new QueryCollection(query), JsonSerializer.SerializeToElement(core), impliedConsent: true);
    }
}
