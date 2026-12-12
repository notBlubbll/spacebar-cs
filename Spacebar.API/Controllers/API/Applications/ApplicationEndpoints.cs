// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar application / bot / OAuth2 / incoming webhook HTTP API, based on fb69198a.
using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    private const string Apps = "/api/applications";
    private const string App = Apps + "/{appId:long}";
    private const string OAuth = "/api/oauth2";
    private const string Hooks = "/api/webhooks/{hookId:long}";
    private const string TokenHook = Hooks + "/{hookToken}";

    public static void MapApplications(this WebApplication app)
    {
        void Map(string method, string path, Func<Request, Task<IResult>> handler) =>
            app.MapMethods(path, [method], (Func<HttpContext, Task<IResult>>)(context => Run(context, handler)));

        Map("GET", Apps, ListApps);
        Map("POST", Apps, CreateApp);
        Map("GET", App, GetApp);
        Map("PATCH", App, EditApp);
        Map("POST", App + "/delete", DeleteApp);
        Map("GET", Apps + "/@me", GetApp);
        Map("PATCH", Apps + "/@me", EditApp);
        Map("POST", App + "/bot", CreateBot);
        Map("PATCH", App + "/bot", EditBot);
        Map("POST", App + "/bot/reset", ResetBot);
        Map("GET", OAuth + "/applications/@me", GetApp);
        OAuth2Routes.MapUserInfo(app);
        Map("GET", OAuth + "/authorize", Authorize);
        Map("POST", OAuth + "/authorize", Authorize);
        OAuth2Routes.Map(app);
        // /api/games/detectable is served by Community/Games.cs from the shared game catalog.
        app.MapGet(Apps + "/detectable", (Func<HttpContext, Task<IResult>>)Detectable).AddEndpointFilter(InstanceEndpoints.RequireSession);
        // OAuth authorizations are mapped above. SKU/entitlement rows are native entities
        // (dbo.store_skus / dbo.entitlements); both routes are [] until something is granted.
        // The pinned handlers ignore the application id (always []), so leave it unconstrained:
        // a non-numeric id answers [] instead of an ASP.NET route-miss 404.
        Map("GET", Apps + "/{appId}/entitlements", ApplicationEntitlements);
        Map("GET", Apps + "/{appId}/skus", ApplicationSkus);
        const string allowlist = OAuth + "/applications/{appId:long}/allowlist";
        foreach (var (method, path) in new[] { ("GET", allowlist), ("POST", allowlist), ("DELETE", allowlist + "/{target:long}") })
            Map(method, path, TesterPreview);
        // discord-oss allowlist.ts inserts testers already accepted. There is no accept route and no invitation token, so this native path cannot authorize one.
        Map("POST", OAuth + "/applications/allowlist/accept", _ => throw new GuildError(400, 50014, "Invalid tester invitation token"));
        var interactions = new InteractionRegistry(app.Services.GetRequiredService<SpacebarEvents>());
        Registry = interactions;
        app.Lifetime.ApplicationStopping.Register(interactions.Dispose);
        Map("POST", "/api/interactions", r => StartInteraction(r, interactions));
        Map("POST", "/api/interactions/{interactionId:long}/{interactionToken}/callback", r => InteractionCallback(r, interactions));

        foreach (string scope in new[] { App + "/commands", App + "/guilds/{guildId:long}/commands" })
        {
            foreach (string method in new[] { "GET", "POST", "PUT" }) Map(method, scope, Commands);
            foreach (string method in new[] { "GET", "PATCH", "DELETE" }) Map(method, scope + "/{commandId:long}", Commands);
        }
        // discord-oss ApplicationCommands.ts commandPermissionsRouter / commandPermissionsListRouter.
        // Guild-scoped only: global commands have no permissions URL of their own.
        Map("GET", App + "/guilds/{guildId:long}/commands/permissions", CommandPermissionList);
        Map("GET", App + "/guilds/{guildId:long}/commands/{commandId:long}/permissions", CommandPermissionOne);
        Map("PUT", App + "/guilds/{guildId:long}/commands/{commandId:long}/permissions", CommandPermissionOne);
        Map("GET", "/api/guilds/{guildId:long}/application-command-index", CommandIndex);
        Map("GET", App + "/emojis", Emojis);
        Map("POST", App + "/emojis", Emojis);
        foreach (string method in new[] { "GET", "PATCH", "DELETE" }) Map(method, App + "/emojis/{emojiId:long}", Emojis);
        Map("GET", "/api/channels/{channelId:long}/webhooks", ChannelHooks);
        Map("POST", "/api/channels/{channelId:long}/webhooks", ChannelHooks);
        Map("GET", "/api/guilds/{guildId:long}/webhooks", GuildHooks);
        foreach (string path in new[] { Hooks, TokenHook })
            foreach (string method in new[] { "GET", "PATCH", "DELETE" }) Map(method, path, Hook);
        Map("POST", TokenHook, HookMessage);
        Map("POST", TokenHook + "/github", GithubMessage);
        MapWebhookDocs(app);
        // messageId is unconstrained so "@original" (the callback's response message) can reach the handler.
        foreach (string method in new[] { "GET", "PATCH", "DELETE" }) Map(method, TokenHook + "/messages/{messageId}", HookMessage);
        Map("POST", App + "/reset", ResetClientSecret);
        MapApplicationsStoreAndRoleConnections(app);
        MapApplicationManagement(app);
        MapOAuth2ApplicationManagement(app);
        MapEntitlementDocGaps(app);
        // pages/resources/widgets.mdx (ApplicationEndpoints.Widgets.cs).
        MapWidgetDocGaps(app);
    }

    private sealed class Request(HttpContext http, SqlConnection connection, SqlTransaction transaction, long user, SpacebarSnowflake ids)
    {
        internal HttpContext Http => http;
        internal SqlConnection Connection => connection;
        internal SqlTransaction Transaction => transaction;
        internal GuildRequest Guild { get; } = new(http, new GuildStore(connection, transaction, http.RequestAborted), user, ids);
        internal GuildStore Db => Guild.Db;
        internal long User => user;
        internal OAuthGrant? OAuth { get; init; }
        internal long Next() => ids.Next();
        internal string Method => http.Request.Method;
        internal long Id(string key) => Guild.Id(key);
        internal long? OptionalId(string key) => http.Request.RouteValues.ContainsKey(key) ? Id(key) : null;
        internal CancellationToken Ct => http.RequestAborted;
        internal InstanceSettings Settings => http.RequestServices.GetRequiredService<InstanceSettings>();
        internal List<(string Key, byte[] Data)> Files { get; } = [];
        internal List<string> DeletedFiles { get; } = [];
        internal Action? Committed { get; set; }
        internal Action? RolledBack { get; set; }
        internal bool CommitStarted { get; set; }
        internal long? CreatedBot { get; set; }
        internal Task<JsonElement> Body() => Guild.Body();
        // An absent body is empty even when the client still sends Content-Type: application/json
        // (DELETE and reset calls regularly do); only a framed body is parsed.
        internal async Task<JsonElement> OptionalBody() => http.Request.ContentLength is null or 0 &&
            !http.Request.Headers.ContainsKey("Transfer-Encoding")
            ? JsonSerializer.SerializeToElement(new { }) : await Body();

        internal async Task<T> Setting<T>(string key, T fallback)
        {
            var native = http.RequestServices.GetRequiredService<IConfiguration>().GetSection("Spacebar:" + key.Replace('_', ':'));
            if (native.Exists()) return native.Get<T>()!;
            await using var ef = EfApplicationReads.Bound(Connection, Transaction);
            var raw = await ef.ConfigEntries.AsNoTracking().Where(c => c.Key == key).Select(c => c.Value).FirstOrDefaultAsync(Ct);
            return raw is string json ? JsonSerializer.Deserialize<T>(json)! : fallback;
        }
    }

    private static Task<IResult> Run(HttpContext http, Func<Request, Task<IResult>> handler) => Run(http, handler, null);

    // oauthScopes is null for Bot/session-only routes. When set, an opaque OAuth2 bearer token
    // carrying one of those scopes is accepted in place of (never in addition to) a session.
    private static async Task<IResult> Run(HttpContext http, Func<Request, Task<IResult>> handler, IReadOnlyCollection<string>? oauthScopes)
    {
        var ct = http.RequestAborted;
        var services = http.RequestServices;
        var user = 0L;
        bool credential = !http.Request.RouteValues.ContainsKey("hookToken") && !http.Request.RouteValues.ContainsKey("interactionToken");
        if (credential && !(oauthScopes != null && IsOpaqueBearer(http.Request)))
        {
            var sessions = services.GetRequiredService<SpacebarSessions>();
            var fingerprint = http.Request.Cookies["__sb_sessid"] ?? http.Request.Headers["X-Fingerprint"].FirstOrDefault();
            var identity = await sessions.AuthenticateAsync(http.Request.Headers.Authorization, http.Connection.RemoteIpAddress?.ToString(), fingerprint is {Length: <= 256} ? fingerprint : null, ct);
            if (identity != null) user = identity.UserId;
            // Endpoints the docs mark unauthenticated (e.g. Get RPC Application) opt out with AllowAnonymous.
            else if (oauthScopes == null && http.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute>() == null)
                return SpacebarHttp.Unauthenticated(http.Request);
        }
        try
        {
            await using var db = await services.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
            OAuthGrant? oauth = null;
            // oauthScopes is null on session-only and AllowAnonymous routes; there is no scope
            // set to check an opaque bearer against, so only session identity applies there.
            if (credential && user == 0 && oauthScopes != null)
            {
                var (grant, error) = await AuthenticateOAuth(http, db, oauthScopes, ct);
                if (error != null) return error;
                oauth = grant;
                user = grant!.UserId;
            }
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var r = new Request(http, db, tx, user, services.GetRequiredService<SpacebarSnowflake>()) { OAuth = oauth };
            IResult result;
            MediaStore? media;
            try
            {
                result = await handler(r);
                media = r.Files.Count + r.DeletedFiles.Count == 0 ? null : new MediaStore(services.GetRequiredService<IConfiguration>(), services.GetRequiredService<IHostEnvironment>().ContentRootPath);
                if (media != null) await PublishFiles(media, r);
                r.CommitStarted = true;
                await tx.CommitAsync(ct);
            }
            catch { r.RolledBack?.Invoke(); throw; }
            r.Committed?.Invoke();
            foreach (var key in r.DeletedFiles)
            {
                try { media!.Delete(key); }
                catch (IOException e) { services.GetRequiredService<ILoggerFactory>().CreateLogger("Applications").LogWarning(e, "Could not remove unlinked media object"); }
            }
            if (r.Guild.Events.Count != 0)
            {
                var gateway = services.GetRequiredService<SpacebarEvents>();
                foreach (var (recipient, name, data) in r.Guild.Events) gateway.PublishToUser(recipient, name, data);
            }
            if (r.CreatedBot is long bot)
            {
                var stopping = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
                try { await GuildEndpoints.AutoJoinRegisteredAsync(http, bot, true, stopping); }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
                catch (Exception e)
                {
                    services.GetRequiredService<ILoggerFactory>().CreateLogger("Spacebar.Applications").LogWarning("Post-registration auto-join failed for bot {BotId} ({ErrorType}); the account was committed.",bot,e.GetType().Name);
                }
            }
            return result;
        }
        catch (GuildError e) { return e.Result; }
        catch (BadHttpRequestException e) { return Results.Json(new { code = 50035, message = e.Message }, statusCode: e.StatusCode); }
        catch (JsonException) { return GuildError.Invalid("Invalid JSON").Result; }
        catch (SqlException e) when (e.Number is 547 or 1205 or 2601 or 2627)
        { return Results.Json(new { code = 0, message = "The operation conflicts with an existing or concurrent change." }, statusCode: 409); }
    }

    private static GuildError Unsupported(string capability) => new(501, 0, capability + " is not implemented.");
    private static GuildError UnknownApp() => new(404, 10002, "Unknown Application");
    private static GuildError AppDenied() => new(400, 20012, "You are not authorized to perform this action on this application");
    private static GuildError BotAbsent() => new(400, 50010, "OAuth2 application does not have a bot");
    internal static string Snow(long n) => n.ToString(CultureInfo.InvariantCulture);
    private static string RequiredText(JsonElement obj, string field, int min, int max) => obj.TryGetProperty(field, out var value)
        ? GuildInput.String(value, field, min, max) : throw GuildError.Invalid(field);
    private static string Name(JsonElement obj, string field, int max)
    {
        string name = RequiredText(obj, field, 1, max).Trim();
        return name.Length == 0 || name.Any(char.IsControl) ? throw GuildError.Invalid(field) : name;
    }
    // Application names are 2..max (oldcord's application schema and the developer docs agree
    // on a two-character floor); bot names and asset keys keep Name's one-character floor.
    private static string ApplicationName(JsonElement obj, string field, int max)
    {
        string name = Name(obj, field, max);
        return name.Length < 2 ? throw GuildError.Invalid(field) : name;
    }
    private static void ParseColumns(GuildRow row, params string[] fields)
    {
        foreach (string f in fields) if (row.TryGetValue(f, out var v) && v is string json) row[f] = JsonSerializer.Deserialize<JsonElement>(json);
    }

    private const string PublicUserFields = "id,username,discriminator,avatar,bot,system,banner,accent_color,public_flags,avatar_decoration_data";
    private static async Task<GuildRow?> PublicUser(Request r, object? id) => id == null ? null :
        (await r.Db.Rows("SELECT " + PublicUserFields + " FROM dbo.users WHERE id=@id", ("id", id))).SingleOrDefault();

    private const string AppFields = "id,name,icon,description,summary,type,hook,bot_public,bot_require_code_grant,verify_key,flags,redirect_uris,rpc_application_state,store_application_state,verification_state,interactions_endpoint_url,integration_public,integration_require_code_grant,discoverability_state,discovery_eligibility_flags,tags,cover_image,install_params,terms_of_service_url,privacy_policy_url,owner_id,bot_user_id,team_id,guild_id,custom_install_url,integration_types_config,max_participants,role_connections_verification_url";
    private static async Task<GuildRow> FindApp(Request r, long id)
    {
        GuildRow row;
        if (r.Method == "GET")
        {
            // EF twin of SELECT AppFields FROM dbo.applications WHERE id=@id. Non-GET keeps UPDLOCK.
            await using var ef = EfApplicationReads.Bound(r.Connection, r.Transaction);
            var app = await ef.Applications.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, r.Ct) ?? throw UnknownApp();
            row = EfApplicationReads.AppRow(app);
        }
        else row = (await r.Db.Rows($"SELECT {AppFields} FROM dbo.applications WITH (UPDLOCK) WHERE id=@id", ("id", id))).SingleOrDefault() ?? throw UnknownApp();
        ParseColumns(row, "type", "redirect_uris", "install_params", "tags", "integration_types_config");
        // discord-oss toPublicApplication: when integration_types_config is stored, install_params
        // is its "0" entry's oauth2_install_params (undefined when "0" is absent), otherwise the
        // legacy install_params column.
        if (row.TryGetValue("integration_types_config", out var configValue) && configValue is JsonElement config)
            row["install_params"] = config.ValueKind == JsonValueKind.Object && config.TryGetProperty("0", out var first) && first.ValueKind == JsonValueKind.Object && first.TryGetProperty("oauth2_install_params", out var params0)
                ? params0 : null;
        return row;
    }
    private static async Task<GuildRow> AuthorizedApp(Request r, bool ownerOnly = false)
    {
        var id = r.OptionalId("appId");
        long? actual = id;
        if (actual == null)
        {
            // EF twin of SELECT id FROM dbo.applications WHERE bot_user_id=@u. bot_user_id is unique, so first is the only row.
            await using var ef = EfApplicationReads.Bound(r.Connection, r.Transaction);
            actual = await ef.Applications.AsNoTracking().Where(a => a.BotUserId == r.User).Select(a => (long?)a.Id).FirstOrDefaultAsync(r.Ct);
        }
        var app = await FindApp(r, actual ?? throw BotAbsent());
        if (r.OAuth is { } oauth)
        {
            if (oauth.ApplicationId != app.Id()) throw new GuildError(403, 50001, "Missing Access");
            return app;
        }
        if (app.Id("owner_id") != r.User && (ownerOnly || app["bot_user_id"] == null || app.Id("bot_user_id") != r.User)) throw AppDenied();
        return app;
    }
    private static async Task<GuildRow> ProjectApp(Request r, GuildRow app)
    {
        app["owner"] = await PublicUser(r, app["owner_id"]);
        app["bot"] = await PublicUser(r, app["bot_user_id"]);
        return app;
    }
    private static async Task<IResult> GetApp(Request r)
    {
        var app = await AuthorizedApp(r, r.OptionalId("appId") != null);
        return Results.Json(await EfApplicationReads.AttachOwnerBot(r.Http, app, r.Ct));
    }
    private static async Task<IResult> ListApps(Request r)
    {
        var rows = await r.Db.Rows("SELECT " + AppFields + " FROM dbo.applications WHERE owner_id=@u ORDER BY id", ("u", r.User));
        foreach (var app in rows) { ParseColumns(app, "type", "redirect_uris", "install_params", "tags"); await EfApplicationReads.AttachOwnerBot(r.Http, app, r.Ct); }
        return Results.Json(rows);
    }

    private static async Task<IResult> TesterPreview(Request r)
    {
        await AuthorizedApp(r, true);
        // fb69198a's tester routes only preview the invitation; there is no persisted tester relation or grant.
        if (r.Method == "GET") return Results.Json(Array.Empty<object>());
        if (r.Method == "DELETE") return Results.NoContent();
        if (await r.Setting("limits_application_maxTesters", 50) <= 1) throw new GuildError(400, 30011, "Maximum number of testers reached");
        var body = await r.Body();
        GuildInput.Only(body, "username", "discriminator");
        var name = RequiredText(body, "username", 1, 256);
        var tag = body.TryGetProperty("discriminator", out var d) && d.ValueKind != JsonValueKind.Null ? GuildInput.String(d, "discriminator", 1, 4) : "0";
        var user = await EfApplicationReads.UserByNameTag(r.Http, name, tag, r.Ct) ?? throw new GuildError(404, 10013, "Unknown User");
        return Results.Json(new { user, state = 1 });
    }

    private static async Task<IResult> CreateApp(Request r)
    {
        var body = await r.Body();
        GuildInput.Only(body, "name", "team_id", "type");
        // Application Type (discord-userdoccers#635): the docs only allow GUILD_ROLE_SUBSCRIPTIONS
        // on creation; the value is stored as the JSON number the type column check expects.
        int? type = null;
        if (body.TryGetProperty("type", out var typeValue) && typeValue.ValueKind != JsonValueKind.Null)
        {
            type = GuildInput.Number(typeValue, "type", 1, 6);
            if (!ApplicationTypes.CanCreate(type.Value)) throw GuildError.Invalid("type");
        }
        long? teamId = null;
        if (body.TryGetProperty("team_id", out var team) && team.ValueKind != JsonValueKind.Null)
        {
            teamId = GuildInput.Id(team, "team_id");
            await using var teams = EfApplicationReads.Bound(r.Connection, r.Transaction);
            if (!await teams.Teams.AsNoTracking().AnyAsync(t => t.Id == teamId && t.OwnerUserId == r.User, r.Ct)) throw AppDenied();
        }
        var name = ApplicationName(body, "name", await r.Setting("limits_user_maxUsername", 32));
        var id = r.Next();
        // Pinned upstream TODO: no outgoing interaction signer; keep its literal key marker.
        // EF twin of the applications INSERT. Columns the statement omits stay null, matching the table defaults.
        await using var created = EfApplicationReads.Bound(r.Connection, r.Transaction);
        created.Applications.Add(new Application
        {
            Id = id, Name = name, Description = "", Summary = "", Hook = true, BotPublic = true, BotRequireCodeGrant = false,
            VerifyKey = "IMPLEMENTME", Flags = 0, RedirectUris = "[]", RpcApplicationState = 0, StoreApplicationState = 1,
            VerificationState = 1, IntegrationPublic = true, IntegrationRequireCodeGrant = false, DiscoverabilityState = 1,
            DiscoveryEligibilityFlags = 2240, OwnerId = r.User, TeamId = teamId,
            Type = type?.ToString(CultureInfo.InvariantCulture),
        });
        await created.SaveChangesAsync(r.Ct);
        if (await r.Setting("general_autoCreateBotUsers", false)) await AddBotUser(r, id, name);
        return Results.Json(await ProjectApp(r, await FindApp(r, id)));
    }

    private static async Task CheckMfa(Request r, JsonElement body)
    {
        var owner = await EfApplicationReads.MfaOwnerRow(r.Http, r.User, r.Ct);
        if (owner["totp_secret"] is string {Length: > 0} secret)
        {
            if (body.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String && AccountEndpoints.ValidTotp(secret, code.GetString()!, DateTimeOffset.UtcNow.ToUnixTimeSeconds())) return;
            throw new GuildError(400, 60008, "Invalid two-factor code");
        }
        if (owner["mfa_enabled"] is true || owner["webauthn_enabled"] is true) throw new GuildError(403, 60003, "Two-factor authentication is required");
    }

    private static async Task<IResult> EditApp(Request r)
    {
        var ownerRoute = r.OptionalId("appId") != null;
        var app = await AuthorizedApp(r, ownerRoute);
        var body = await r.Body();
        if (ownerRoute) await CheckMfa(r, body);
        else
        {
            // applications/@me.ts: the bot-token route only accepts profile fields; everything else
            // is owner-only and refused before any validation or write.
            string[] selfEditable = ["description", "icon", "cover_image", "tags"];
            if (body.ValueKind == JsonValueKind.Object && body.EnumerateObject().FirstOrDefault(prop => !selfEditable.Contains(prop.Name, StringComparer.Ordinal)) is { Name: string forbidden })
                throw new GuildError(403, 0, $"{forbidden} can only be changed by the application's owner");
        }
        GuildInput.Only(body, "name", "description", "icon", "cover_image", "tags", "flags", "bot_public", "bot_require_code_grant", "guild_id", "terms_of_service_url", "privacy_policy_url", "custom_install_url", "interactions_endpoint_url", "redirect_uris", "discoverability_state", "integration_types_config", "max_participants", "role_connections_verification_url", "code");
        var fields = new Dictionary<string, object?>();
        bool enablingActivity = false;
        foreach (var prop in body.EnumerateObject())
        {
            var key = prop.Name;
            var value = prop.Value;
            switch (key)
            {
                case "code": break;
                case "name": fields[key] = ApplicationName(body, key, await r.Setting("limits_user_maxUsername", 32)); break;
                case "description": fields[key] = GuildInput.String(value, key, 0, 4000); break;
                case "bot_public": case "bot_require_code_grant": fields[key] = GuildInput.Bool(value, key); break;
                case "flags":
                    // discord-oss index.ts: only the client-editable bits survive; everything else is
                    // masked back to the stored value (not rejected). RELEASED is cleared unless
                    // EMBEDDED is also set, and enabling EMBEDDED provisions the activity.
                    int proposed = GuildInput.Number(value, key, 0, int.MaxValue);
                    const int embeddedFlag = 1 << 17, releasedFlag = 1 << 1;
                    const int editable = (1 << 8) | (1 << 13) | (1 << 15) | (1 << 19) | embeddedFlag | releasedFlag;
                    if ((proposed & embeddedFlag) != 0 && (app.Int(key) & embeddedFlag) == 0) enablingActivity = true;
                    int incoming = (proposed & embeddedFlag) != 0 ? proposed : proposed & ~releasedFlag;
                    fields[key] = (app.Int(key) & ~editable) | (incoming & editable); break;
                case "integration_types_config":
                    fields[key] = IntegrationTypesConfig(value); break;
                case "max_participants":
                    fields[key] = value.ValueKind == JsonValueKind.Null ? null : GuildInput.Number(value, key, 0, int.MaxValue); break;
                case "tags":
                    // ApplicationModifySchema: at most 5 tags, each 1-20 characters (index.ts trims and dedupes).
                    if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 5 || value.EnumerateArray().Any(t => t.ValueKind != JsonValueKind.String || t.GetString()!.Trim().Length is < 1 or > 20)) throw GuildError.Invalid(key);
                    fields[key] = JsonSerializer.Serialize(value.EnumerateArray().Select(t => t.GetString()!.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).ToArray()); break;
                case "redirect_uris":
                    if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 10) throw GuildError.Invalid(key);
                    var redirects = new List<string>();
                    foreach (var item in value.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String || !OAuth2Routes.IsAllowedRedirectUri(item.GetString()!)) throw GuildError.Invalid(key);
                        if (!redirects.Contains(item.GetString()!, StringComparer.Ordinal)) redirects.Add(item.GetString()!);
                    }
                    fields[key] = JsonSerializer.Serialize(redirects); break;
                case "discoverability_state":
                    int discoverability = GuildInput.Number(value, key, 0, int.MaxValue);
                    if (discoverability is not (2 or 3)) throw GuildError.Invalid(key);
                    fields[key] = discoverability; break;
                case "guild_id":
                    if (value.ValueKind == JsonValueKind.Null) { fields[key] = null; break; }
                    long guild = GuildInput.Id(value, key);
                    if (!await EfApplicationReads.OwnsGuild(r.Http, guild, r.User, r.Ct)) throw GuildError.Denied();
                    fields[key] = guild; break;
                case "icon": case "cover_image": fields[key] = await Image(r, "app-icons", app.Id(), value); break;
                default: fields[key] = PublicUrl(value, key); break;
            }
        }
        await r.Db.Update("applications", fields, "id=@id", ("id", app.Id()));
        if (enablingActivity) await EnableApplicationActivity(r, app.Id());
        if (fields.TryGetValue("description", out var description) && app["bot_user_id"] != null)
        {
            await using var bots = EfApplicationReads.Bound(r.Connection, r.Transaction);
            await bots.Users.Where(u => u.Id == app.Id("bot_user_id") && u.Bot).ExecuteUpdateAsync(s => s.SetProperty(u => u.Bio, (string)description!), r.Ct);
        }
        return Results.Json(await ProjectApp(r, await FindApp(r, app.Id())));
    }

    // discord-oss index.ts:133-155: at least one installation context, per-context allowed scopes,
    // numeric permissions, and permissions forced to 0 when the bot scope is absent.
    private static string IntegrationTypesConfig(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("integration_types_config");
        var entries = new Dictionary<string, object?>();
        foreach (var context in value.EnumerateObject())
        {
            if (context.Name is not ("0" or "1")) throw GuildError.Invalid("integration_types_config");
            if (context.Value.ValueKind == JsonValueKind.Null) { entries[context.Name] = null; continue; }
            if (context.Value.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("integration_types_config");
            if (!context.Value.TryGetProperty("oauth2_install_params", out var parameters) || parameters.ValueKind == JsonValueKind.Null)
            { entries[context.Name] = new Dictionary<string, object?> { ["oauth2_install_params"] = null }; continue; }
            if (parameters.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("integration_types_config");
            GuildInput.Only(parameters, "scopes", "permissions");
            if (!parameters.TryGetProperty("scopes", out var scopesElement) || scopesElement.ValueKind != JsonValueKind.Array || scopesElement.GetArrayLength() is 0 or > 10)
                throw GuildError.Invalid("integration_types_config");
            var scopes = new List<string>();
            foreach (var scope in scopesElement.EnumerateArray())
            {
                if (scope.ValueKind != JsonValueKind.String || scope.GetString()!.Length is < 1 or > 64) throw GuildError.Invalid("integration_types_config");
                scopes.Add(scope.GetString()!);
            }
            string[] allowed = context.Name == "1" ? ["applications.commands"] : ["bot", "applications.commands", "webhook.incoming"];
            if (scopes.Any(s => !allowed.Contains(s, StringComparer.Ordinal))) throw GuildError.Invalid("integration_types_config");
            string permissions = "0";
            if (parameters.TryGetProperty("permissions", out var permissionElement))
            {
                if (permissionElement.ValueKind != JsonValueKind.String || permissionElement.GetString() is not string text || text.Length > 20 || text.Any(c => !char.IsAsciiDigit(c)))
                    throw GuildError.Invalid("integration_types_config");
                permissions = text.Length == 0 ? "0" : text;
            }
            if (!scopes.Contains("bot")) permissions = "0";
            entries[context.Name] = new Dictionary<string, object?> { ["oauth2_install_params"] = new { scopes, permissions } };
        }
        if (!entries.Values.Any(entry => entry is not null)) throw GuildError.Invalid("integration_types_config");
        return JsonSerializer.Serialize(entries);
    }

    // discord-oss activities/index.ts enableApplicationActivity: create the embedded-activity row
    // and the PRIMARY_ENTRY_POINT (type 4) launch command, updating it when its text or handler drift.
    private static async Task EnableApplicationActivity(Request r, long appId)
    {
        await r.Db.Write("IF NOT EXISTS (SELECT 1 FROM dbo.embedded_activities WHERE application_id=@id) INSERT dbo.embedded_activities (application_id) VALUES (@id);", ("id", appId));
        string name = (string)(await r.Db.Rows("SELECT name FROM dbo.applications WHERE id=@id", ("id", appId))).Single()["name"]!;
        string description = ("Launch " + name);
        if (description.Length > 100) description = description[..100];
        var entry = (await r.Db.Rows("SELECT id,description,handler FROM dbo.application_commands WHERE application_id=@a AND type=4", ("a", appId))).FirstOrDefault();
        if (entry == null)
            await r.Db.Write("""
                INSERT dbo.application_commands (id,type,application_id,name,description,options,dm_permission,nsfw,global_popularity_rank,version,handler,integration_types,contexts)
                VALUES (@id,4,@a,N'launch',@description,N'[]',1,0,1,0,2,N'[0,1]',N'[0,1,2]');
                """, ("id", r.Next()), ("a", appId), ("description", description));
        else if ((entry["description"] as string) != description || entry.Int("handler") != 2)
            await r.Db.Write("UPDATE dbo.application_commands SET name=N'launch',description=@description,handler=2,integration_types=N'[0,1]',contexts=N'[0,1,2]' WHERE id=@id",
                ("description", description), ("id", entry.Id("id")));
    }

    // These URLs are display-only metadata. The server never dereferences them or uses them as OAuth redirects.
    private static string? PublicUrl(JsonElement value, string key)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        var text = GuildInput.String(value, key, 0, 2048);
        if (text.Length == 0) return null;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0 || text.Any(char.IsControl)) throw GuildError.Invalid(key);
        return url.AbsoluteUri;
    }

    private static async Task<IResult> DeleteApp(Request r)
    {
        await DeleteApplication(r);
        return Results.Ok();
    }

    // Shared by DELETE /oauth2/applications/{id} (204) and POST /applications/{id}/delete (200,
    // the legacy shape the oldcord/smoke clients expect).
    private static async Task DeleteApplication(Request r)
    {
        var app = await AuthorizedApp(r, true);
        await CheckMfa(r, await r.OptionalBody());
        var events = r.Http.RequestServices.GetRequiredService<SpacebarEvents>();
        if (app["bot_user_id"] is not null)
        {
            long bot = app.Id("bot_user_id");
            // applications/#application_id/index.ts: leave every guild the bot does not own, then
            // announce the integration change and refresh each guild's command index.
            var memberships = await r.Db.Rows("SELECT m.guild_id FROM dbo.members m JOIN dbo.guilds g ON g.id=m.guild_id WHERE m.id=@bot AND g.owner_id<>@bot ORDER BY m.guild_id", ("bot", bot));
            foreach (var membership in memberships)
            {
                long guild = membership.Id("guild_id");
                await r.Db.Write("DELETE FROM dbo.members WHERE id=@bot AND guild_id=@g; UPDATE dbo.guilds SET member_count=CASE WHEN member_count>0 THEN member_count-1 ELSE 0 END WHERE id=@g", ("bot", bot), ("g", guild));
                GatewayEventProducers.GuildIntegrationsUpdate(events, guild);
                var counts = await r.Db.Rows("""
                    SELECT c.type, COUNT_BIG(*) AS n FROM dbo.application_commands c
                    JOIN dbo.applications a ON a.id=c.application_id
                    JOIN dbo.members m ON m.id=a.bot_user_id AND m.guild_id=@g
                    WHERE c.guild_id IS NULL OR c.guild_id=@g GROUP BY c.type
                    """, ("g", guild));
                var index = new Dictionary<string, int> { ["1"] = 0, ["2"] = 0, ["3"] = 0 };
                foreach (var row in counts) index[Convert.ToString(row["type"], CultureInfo.InvariantCulture)!] = Convert.ToInt32(row["n"], CultureInfo.InvariantCulture);
                GatewayEventProducers.GuildApplicationCommandIndexUpdate(events, guild, new { guild_id = Snow(guild), application_command_counts = index, version = Snow(r.Next()) });
            }
            await r.Db.Write("DELETE FROM dbo.sessions WHERE user_id=@bot", ("bot", bot));
            // Soft delete: keep the row, rename it, so references from messages and the audit trail survive.
            await r.Db.Write("UPDATE dbo.users SET deleted=1, username=N'Deleted User', discriminator=N'0000', avatar=NULL, banner=NULL, bio=N'' WHERE id=@bot", ("bot", bot));
        }
        await r.Db.Write("DELETE dbo.oauth2_tokens WHERE application_id=@id; DELETE dbo.oauth2_authorization_codes WHERE application_id=@id; DELETE dbo.application_authorizations WHERE application_id=@id; DELETE FROM dbo.application_commands WHERE application_id=@id; DELETE FROM dbo.messages WHERE webhook_id IN (SELECT id FROM dbo.webhooks WHERE application_id=@id); UPDATE dbo.messages SET application_id=NULL WHERE application_id=@id; DELETE FROM dbo.applications WHERE id=@id", ("id", app.Id()));
    }
/// <summary>Application Type (pages/resources/application.mdx#application-type, discord-userdoccers#635).</summary>
internal enum ApplicationType
{
    DeprecatedGame = 1,
    Music = 2, // struck out in the docs; kept so legacy rows can still be read
    TicketedEvents = 3,
    GuildRoleSubscriptions = 4,
    Game = 5,
    NonGameDetectable = 6,
}

internal static class ApplicationTypes
{
    /// <summary>A value the current docs still list (2 is struck out).</summary>
    internal static bool IsDocumented(int value) => value is 1 or 3 or 4 or 5 or 6;

    /// <summary>A listed value or the removed MUSIC type, accepted when reading/filtering rows.</summary>
    internal static bool IsKnown(int value) => value is >= 1 and <= 6;

    /// <summary>Create Application: the docs say only GUILD_ROLE_SUBSCRIPTIONS is supported.</summary>
    internal static bool CanCreate(int value) => value == (int)ApplicationType.GuildRoleSubscriptions;
}

}
