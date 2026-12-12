// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    private static async Task<string> Discriminator(Request r, string name, long id)
    {
        var tags = await r.Db.Rows("SELECT discriminator FROM dbo.users WITH (UPDLOCK) WHERE username=@name AND id<>@id", ("name", name), ("id", id));
        var used = tags.Select(t => Convert.ToString(t["discriminator"], CultureInfo.InvariantCulture)).ToHashSet();
        var start = await r.Setting("register_incrementingDiscriminators", false) ? 0 : RandomNumberGenerator.GetInt32(9999);
        for (int i = 0; i < 9999; i++)
        {
            var tag = (1 + (i + start) % 9999).ToString("D4", CultureInfo.InvariantCulture);
            if (!used.Contains(tag)) return tag;
        }
        throw GuildError.Invalid("Too many users have this username.");
    }

    private static async Task AddBotUser(Request r, long id, string name)
    {
        string tag = await Discriminator(r, name, id);
        var settings = await r.Db.Scalar("INSERT INTO dbo.user_settings (locale,theme,status) OUTPUT inserted.[index] VALUES (N'en-US',N'dark',N'online')");
        var rights = long.Parse(await r.Setting("register_defaultRights", "875069521787904"), CultureInfo.InvariantCulture);
        await r.Db.Write("""
            DECLARE @now datetime2=SYSUTCDATETIME();
            INSERT INTO dbo.users (id,username,discriminator,data,fingerprints,settings_index,created_at,premium_since,rights,premium,premium_type,verified,
              desktop,mobile,bot,bio,system,nsfw_allowed,mfa_enabled,webauthn_enabled,disabled,deleted,flags,public_flags,purchased_flags,premium_usage_flags)
            VALUES (@id,@name,@tag,(SELECT CONVERT(varchar(33),@now,126)+'Z' AS valid_tokens_since FOR JSON PATH,WITHOUT_ARRAY_WRAPPER),
              N'[]',@settings,@now,@now,@rights,@premium,@premiumType,@verified,0,0,1,N'',0,1,0,0,0,0,0,0,0,0);
            UPDATE dbo.applications SET bot_user_id=@id WHERE id=@id AND bot_user_id IS NULL;
            """, ("id", id), ("name", name), ("tag", tag), ("settings", settings), ("rights", rights),
            ("premium", await r.Setting("defaults_user_premium", true)), ("premiumType", await r.Setting("defaults_user_premiumType", 2)),
            ("verified", await r.Setting("defaults_user_verified", true)));
        r.CreatedBot = id;
    }

    private static async Task<string> IssueBotToken(Request r, long id) =>
        await r.Http.RequestServices.GetRequiredService<SpacebarSessions>().IssueAsync(r.Connection, r.Transaction, id, r.Http.Connection.RemoteIpAddress?.ToString(), r.Ct);
    private static async Task<IResult> BotToken(Request r, long id)
    {
        string token = await IssueBotToken(r, id);
        r.Http.Response.Headers.CacheControl = "no-store";
        return Results.Json(new { token });
    }
    private static async Task<IResult> CreateBot(Request r)
    {
        var app = await AuthorizedApp(r, true);
        if (app["bot_user_id"] != null) throw new GuildError(400, 0, "Application already has a bot");
        await AddBotUser(r, app.Id(), (string)app["name"]!);
        return await BotToken(r, app.Id());
    }
    private static async Task<IResult> ResetBot(Request r)
    {
        var app = await AuthorizedApp(r, true);
        if (app["bot_user_id"] == null) throw BotAbsent();
        await CheckMfa(r, await r.OptionalBody());
        var bot = app.Id("bot_user_id");
        await r.Db.Write("""
            DELETE FROM dbo.sessions WHERE user_id=@bot;
            UPDATE dbo.users SET data=JSON_MODIFY(JSON_MODIFY(data,'$.legacy_disabled',CAST(1 AS bit)),'$.valid_tokens_since',CONVERT(varchar(33),SYSUTCDATETIME(),126)+'Z') WHERE bot=1 AND id=@bot;
            """, ("bot", bot));
        // rigel BotTokenResetResponse: the fresh token plus the bot summary it belongs to.
        string token = await IssueBotToken(r, bot);
        r.Http.Response.Headers.CacheControl = "no-store";
        return Results.Json(new { token, bot = await PublicUser(r, bot) });
    }
    private static async Task<IResult> EditBot(Request r)
    {
        var app = await AuthorizedApp(r, true);
        if (app["bot_user_id"] == null) throw BotAbsent();
        var bot = app.Id("bot_user_id");
        var body = await r.Body();
        GuildInput.Only(body, "username", "discriminator", "avatar", "banner", "bio", "bot_flags");
        var fields = new Dictionary<string, object?>();
        GuildRow? identity = body.TryGetProperty("username", out _) || body.TryGetProperty("discriminator", out _)
            ? await EfApplicationReads.BotIdentityRow(r.Http, bot, r.Ct) : null;
        if (body.TryGetProperty("username", out _))
        {
            var name = Name(body, "username", await r.Setting("limits_user_maxUsername", 32));
            if (await EfApplicationReads.IdentityTaken(r.Http, bot, name, (string)identity!["discriminator"]!, r.Ct))
                fields["discriminator"] = await Discriminator(r, name, bot);
            fields["username"] = name;
        }
        if (body.TryGetProperty("discriminator", out var discriminator) && discriminator.ValueKind != JsonValueKind.Null)
        {
            // rigel normalize_bot_discriminator_input: 1-4 digits, padded; changing it is refused.
            string requested = GuildInput.String(discriminator, "discriminator", 1, 4);
            if (!requested.All(char.IsAsciiDigit)) throw GuildError.Invalid("discriminator");
            if ((requested.PadLeft(4, '0')) != (string)identity!["discriminator"]!)
                throw new GuildError(400, 50035, "Bot discriminator cannot be changed");
        }
        if (body.TryGetProperty("avatar", out var avatar)) fields["avatar"] = await Image(r, "avatars", bot, avatar);
        if (body.TryGetProperty("banner", out var banner)) fields["banner"] = await Image(r, "banners", bot, banner);
        if (body.TryGetProperty("bio", out var bio)) fields["bio"] = bio.ValueKind == JsonValueKind.Null ? "" : GuildInput.String(bio, "bio", 0, 4000);
        if (body.TryGetProperty("bot_flags", out var botFlags)) fields["public_flags"] = (long)GuildInput.Bits(botFlags, "bot_flags");
        await r.Db.Update("users", fields, "bot=1 AND id=@id", ("id", bot));
        // bot/index.ts responds with the bot's PublicUser, not the application; rigel's
        // BotProfileResponse also carries the profile bio and the (public) flags.
        var profile = await PublicUser(r, bot) ?? throw BotAbsent();
        var extras = (await r.Db.Rows("SELECT bio,public_flags FROM dbo.users WHERE id=@id", ("id", bot))).Single();
        profile["bio"] = extras["bio"];
        profile["flags"] = extras["public_flags"];
        return Results.Json(profile);
    }

    // Gateway snapshot of an application for OAUTH2_TOKEN_CREATE, same visible-field subset this
    // method already projects for the two GET previews above.
    private static readonly string[] OAuth2EventAppFields =
        ["id", "name", "icon", "description", "summary", "type", "hook", "guild_id", "bot_public", "bot_require_code_grant", "verify_key", "flags"];

    // authorize.ts integrationTypeOf: body wins over query, a config with only "1" defaults to
    // user install, and a requested context the application did not configure is refused.
    private static int IntegrationTypeOf(GuildRow app, IQueryCollection query, JsonElement? body)
    {
        JsonElement config = app.TryGetValue("integration_types_config", out var configValue) && configValue is JsonElement element ? element : default;
        bool hasConfig = config.ValueKind == JsonValueKind.Object;
        int requested;
        if (body is JsonElement b && b.TryGetProperty("integration_type", out var fromBody) && fromBody.ValueKind != JsonValueKind.Null)
            requested = GuildInput.Number(fromBody, "integration_type", 0, 1);
        else if (query["integration_type"].ToString() is { Length: > 0 } raw)
        {
            if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out requested) || requested is not (0 or 1))
                throw GuildError.Invalid("integration_type");
        }
        else if (hasConfig && !config.TryGetProperty("0", out _) && config.TryGetProperty("1", out _))
            requested = 1;
        else requested = 0;
        if (hasConfig && !config.TryGetProperty(requested.ToString(CultureInfo.InvariantCulture), out _))
            throw new GuildError(400, 50035, "This application does not support this installation type.");
        return requested;
    }

    // authorize.ts consent-preview user: exactly id/username/avatar/avatar_decoration/discriminator/public_flags.
    private static Dictionary<string, object?> ConsentUser(GuildRow user) => new()
    {
        ["id"] = user["id"], ["username"] = user["username"], ["avatar"] = user["avatar"],
        ["avatar_decoration"] = null, ["discriminator"] = user["discriminator"], ["public_flags"] = user["public_flags"],
    };

    // authorize.ts guild picker: every guild the user belongs to plus the caller's computed
    // permission bitfield, shared by the bot-install and consent previews.
    private static async Task<List<GuildRow>> AuthorizerGuilds(Request r)
    {
        var guilds = await EfApplicationReads.AuthorizerGuilds(r.Http, r.User, r.Ct);
        foreach (var g in guilds) g["permissions"] = ((await ChannelAccess.GuildAsync(r.Db, r.User, g.Id()))?.Bits ?? 0).ToString(CultureInfo.InvariantCulture);
        return guilds;
    }

    private static Task<IResult> Authorize(Request r) =>
        AuthorizeCore(r, r.Http.Request.Query, null, impliedConsent: false);

    // Shared by GET/POST /oauth2/authorize (query-shaped) and POST /oauth2/authorize/consent
    // (body-shaped, rigel AuthorizeConsentRequest). impliedConsent means the request itself is
    // the consent action, so the body need not repeat authorize=true.
    private static async Task<IResult> AuthorizeCore(Request r, IQueryCollection q, JsonElement? preloadedBody, bool impliedConsent)
    {
        IResult Redirect(string location) => impliedConsent
            ? Results.Json(new { redirect_to = location })
            : Results.Json(new { location });
        foreach (var (key, limit) in new[] { ("client_id",20), ("scope",1024), ("redirect_uri",2048), ("state",1024), ("response_type",32), ("code_challenge",128), ("code_challenge_method",16), ("integration_type",8) })
            if (q[key].ToString().Length > limit) throw GuildError.Invalid(key);
        long id = GuildInput.Id(q["client_id"].ToString(), "client_id");
        var app = await FindApp(r, id);
        // Read the body once: integration_type may come from it, and both branches below reuse it.
        JsonElement? requestBody = preloadedBody ?? (r.Method == "POST" ? await r.Body() : null);
        int integrationType = IntegrationTypeOf(app, q, requestBody);
        string[] scopes = q["scope"].ToString().Split([' ', '+'], StringSplitOptions.RemoveEmptyEntries);
        if (scopes.Length == 0) scopes = integrationType == 1 ? ["applications.commands"] : ["bot"];
        if (scopes.Any(s => !OAuth2Routes.AllScopes.Contains(s, StringComparer.Ordinal)) || (scopes.Length > 0 && scopes.Contains("bot") && scopes.Any(s => s != "bot" && s != "applications.commands")))
            throw new GuildError(400, 50035, "Invalid OAuth2 scope");
        // authorize.ts: a bot-scope install needs the application to actually have a bot, unless
        // this is the user-install (integration_type=1) context.
        if (app["bot_user_id"] == null && scopes.Contains("bot") && integrationType != 1) throw BotAbsent();
        string responseTypeForBot = q["response_type"].ToString();
        // Only the bot-install flow is code-only; the non-bot consent flow also accepts the
        // implicit grant (response_type=token), which it validates in its own branch.
        if (scopes.Contains("bot") && responseTypeForBot.Length > 0 && responseTypeForBot != "code") throw new GuildError(400, 50035, "Invalid response_type");
        string? botRedirect = responseTypeForBot == "code" ? OAuth2Routes.ResolveRedirect(app, q["redirect_uri"].ToString()) : null;
        string? botChallenge = responseTypeForBot == "code"
            ? OAuth2Routes.ValidateChallenge(q["code_challenge"].ToString(), q["code_challenge_method"].ToString()) : null;
        if (responseTypeForBot == "code" && (app.Int("flags") & OAuth2Routes.PublicClientFlag) != 0 && botChallenge is null)
            throw new GuildError(400, 50035, "Public clients must use PKCE S256");
        if (app["bot_public"] is false && app.Id("owner_id") != r.User) throw AppDenied();
        var user = await PublicUser(r, r.User) ?? throw GuildError.NotMember();
        if (user["bot"] is true) throw GuildError.Denied();
        // authorize.ts: user-install (integration_type=1) only records the authorization and answers
        // the authorized page; it never installs a bot or issues a code.
        if (integrationType == 1 && r.Method == "POST")
        {
            var installBody = requestBody!.Value;
            GuildInput.Only(installBody, "authorize", "guild_id", "permissions", "code", "captcha_key", "integration_type");
            if (!impliedConsent && (!installBody.TryGetProperty("authorize", out var installConsent) || !GuildInput.Bool(installConsent, "authorize")))
                throw new GuildError(403, 50001, "OAuth2 authorization was not granted");
            await SaveAuthorization(r, app, scopes, integrationType: 1);
            return Redirect("/oauth2/authorized");
        }
        if (!scopes.Contains("bot"))
        {
            string responseType = q["response_type"].ToString();
            if (responseType.Length == 0) responseType = "code";
            if (responseType is not ("code" or "token")) throw new GuildError(400, 50035, "Invalid response_type");
            // authorize.ts redirectFor: omitted redirect falls back to the sole registered one, else null.
            string? redirect = OAuth2Routes.ResolveRedirect(app, q["redirect_uri"].ToString());
            string? challenge = OAuth2Routes.ValidateChallenge(q["code_challenge"].ToString(), q["code_challenge_method"].ToString());
            // PKCE only matters when a code will be exchanged; the implicit grant and the
            // user-install context issue no code (upstream does not require it there either).
            if (responseType == "code" && integrationType != 1 && (app.Int("flags") & OAuth2Routes.PublicClientFlag) != 0 && challenge is null)
                throw new GuildError(400, 50035, "Public clients must use PKCE S256");
            var existing = await r.Db.Rows("SELECT id,scopes,integration_type FROM dbo.application_authorizations WITH (UPDLOCK,HOLDLOCK) WHERE user_id=@u AND application_id=@a", ("u",r.User),("a",id));
            var priorScopes = existing.Count == 0 ? [] : JsonSerializer.Deserialize<string[]>((string)existing[0]["scopes"]!) ?? [];
            if (r.Method == "GET")
            {
                var fields = new[] { "id", "name", "icon", "description", "summary", "type", "hook", "guild_id", "bot_public", "bot_require_code_grant", "verify_key", "flags" };
                // authorize.ts: the consent preview lists every guild the user belongs to with its
                // computed permissions, and flags an existing grant that already covers every scope.
                var guilds = await AuthorizerGuilds(r);
                bool authorized = integrationType == 1
                    ? existing.Count > 0 && existing[0].Int("integration_type") == 1
                    : existing.Count > 0 && scopes.All(s => priorScopes.Contains(s, StringComparer.Ordinal));
                return Results.Json(new { guilds, user = ConsentUser(user), application = fields.ToDictionary(k => k, k => app[k]), redirect_uri = redirect, authorized });
            }
            var grantBody = requestBody!.Value;
            GuildInput.Only(grantBody, "authorize", "guild_id", "permissions", "code", "captcha_key", "integration_type");
            if (!impliedConsent && (!grantBody.TryGetProperty("authorize", out var grantConsent) || !GuildInput.Bool(grantConsent, "authorize")))
                throw new GuildError(403, 50001, "OAuth2 authorization was not granted");
            long authorizationId;
            var grantScopes = scopes.Distinct(StringComparer.Ordinal).ToArray();
            if (existing.Count == 0)
            {
                authorizationId = r.Next();
                await r.Db.Write("INSERT dbo.application_authorizations(id,user_id,application_id,scopes,integration_type) VALUES(@id,@u,@a,@scopes,0)",
                    ("id",authorizationId),("u",r.User),("a",id),("scopes",JsonSerializer.Serialize(grantScopes)));
            }
            else
            {
                authorizationId = existing[0].Id("id");
                grantScopes = grantScopes.Concat(priorScopes).Distinct(StringComparer.Ordinal).ToArray();
                await using var grants = EfApplicationReads.Bound(r.Connection, r.Transaction);
                await grants.OAuth2Authorizations.Where(a => a.Id == authorizationId).ExecuteUpdateAsync(s => s.SetProperty(a => a.Scopes, JsonSerializer.Serialize(grantScopes)), r.Ct);
            }
            r.Guild.Emit([r.User], "OAUTH2_TOKEN_CREATE", new { id = Snow(authorizationId), scopes = grantScopes, application = OAuth2EventAppFields.ToDictionary(k => k, k => app[k]) });
            if (existing.Count > 0 && existing[0].Int("integration_type") == 1)
                r.Guild.Emit([r.User], "USER_APPLICATION_UPDATE", new { application_id = Snow(id) });
            // authorize.ts implicit grant (response_type=token): issue a non-refreshable token and
            // return it in the fragment instead of an authorization code.
            if (responseType == "token")
            {
                var issued = await OAuth2Routes.IssueTokenFor(r.Connection, r.Transaction, r.Next(), r.User, id, authorizationId, scopes, refresh: false, codeHash: null, r.Ct);
                var fragment = issued is Dictionary<string, object?> token
                    ? token.Where(p => p.Value is not null).ToDictionary(p => p.Key, p => Convert.ToString(p.Value, CultureInfo.InvariantCulture) ?? "")
                    : new Dictionary<string, string>();
                if (q["state"].ToString() is { Length: > 0 } tokenState) fragment["state"] = tokenState;
                string encoded = string.Join("&", fragment.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));
                return Redirect((redirect ?? "/oauth2/authorized") + "#" + encoded);
            }
            string code = OAuth2Routes.RandomToken(32);
            await r.Db.Write("DELETE dbo.oauth2_authorization_codes WHERE expires_at<SYSUTCDATETIME(); INSERT dbo.oauth2_authorization_codes(code_hash,user_id,application_id,authorization_id,scopes,redirect_uri,code_challenge,expires_at) VALUES(@hash,@u,@a,@auth,@scopes,@redirect,@challenge,DATEADD(second,600,SYSUTCDATETIME()))",
                ("hash",OAuth2Routes.Hash(code)),("u",r.User),("a",id),("auth",authorizationId),("scopes",JsonSerializer.Serialize(scopes)),("redirect",redirect ?? ""),("challenge",challenge));
            if (redirect is null) return Redirect("/oauth2/authorized");
            var location = new UriBuilder(redirect);
            var callback = System.Web.HttpUtility.ParseQueryString(location.Query);
            callback["code"] = code;
            if (q["state"].ToString().Length > 0) callback["state"] = q["state"].ToString();
            location.Query = callback.ToString();
            return Redirect(location.Uri.AbsoluteUri);
        }
        if (app["bot_user_id"] == null) throw BotAbsent();
        long botId = app.Id("bot_user_id");
        var bot = await PublicUser(r, botId) ?? throw BotAbsent();
        if (bot["bot"] is not true) throw GuildError.Denied();
        if (r.Method == "POST" && app["bot_require_code_grant"] is true && responseTypeForBot != "code")
            throw new GuildError(400, 50035, "This application requires the OAuth2 code grant");
        if (r.Method == "GET")
        {
            var guilds = await AuthorizerGuilds(r);
            var visible = new[] {"id","name","icon","description","summary","type","hook","guild_id","bot_public","bot_require_code_grant","verify_key","flags"};
            bot["approximated_guild_count"] = await EfApplicationReads.ApproximateGuildCount(r.Http, botId, r.Ct);
            return Results.Json(new { guilds, user = ConsentUser(user), application = visible.ToDictionary(k => k, k => app[k]), bot, authorized = false });
        }
        var body = requestBody!.Value;
        GuildInput.Only(body, "authorize", "guild_id", "permissions", "code", "captcha_key", "integration_type");
        if (!impliedConsent && (!body.TryGetProperty("authorize", out var consent) || !GuildInput.Bool(consent, "authorize"))) throw new GuildError(403, 50001, "Bot installation was not authorized");
        long guildId = GuildInput.Id(RequiredText(body, "guild_id", 1, 20), "guild_id");
        var authority = await r.Guild.Authority(guildId, GuildPerm.Guild);
        ulong requested = body.TryGetProperty("permissions", out var perms) ? GuildInput.Bits(perms, "permissions") : 0;
        if ((requested & ~authority.Bits) != 0) throw GuildError.Denied();
        var guild = (await r.Db.Rows("SELECT id,mfa_level,default_message_notifications,max_members,member_count FROM dbo.guilds WITH (UPDLOCK) WHERE id=@g", ("g", guildId))).Single();
        if (guild.Int("mfa_level") > 0 && !await EfApplicationReads.MfaCapable(r.Http, r.User, r.Ct))
            throw new GuildError(403, 60003, "Two-factor authentication is required");
        if (await EfApplicationReads.Banned(r.Http, guildId, botId, r.Ct)) throw new GuildError(403, 40007, "User is banned from this guild");
        if (await EfApplicationReads.BotInGuild(r.Http, botId, guildId, r.Ct))
        {
            if (botRedirect is not null)
                return await SaveBotAuthorization(r, q, impliedConsent, app, scopes, botRedirect, botChallenge, guildId, requested);
            throw new GuildError(400, 0, "Bot is already a member");
        }
        if (await EfApplicationReads.ApproximateGuildCount(r.Http, botId, r.Ct) >= await r.Setting("limits_user_maxGuilds", 1048576)) throw new GuildError(403, 30001, "Maximum number of guilds reached");
        if (guild["max_members"] is int max && max > 0 && guild.Int("member_count") >= max) throw new GuildError(403, 30019, "Maximum number of guild members reached");

        var settings = new { guild_id = (string?)null, mute_config = (string?)null, mute_scheduled_events = false, flags = 0, hide_muted_channels = false, notify_highlights = 0,
            channel_overrides = new { }, message_notifications = guild["default_message_notifications"], mobile_push = true, muted = false, suppress_everyone = false, suppress_roles = false, version = 0 };
        var member = (await r.Db.Rows("""
            DECLARE @out TABLE ([index] int, joined_at datetime2);
            INSERT INTO dbo.members (id,guild_id,joined_at,deaf,mute,pending,bio,settings) OUTPUT inserted.[index],inserted.joined_at INTO @out
            VALUES (@bot,@g,SYSUTCDATETIME(),0,0,0,N'',@settings);
            SELECT [index], joined_at FROM @out;
            """, ("bot", botId), ("g", guildId), ("settings", JsonSerializer.Serialize(settings)))).Single();
        await r.Db.Write("INSERT INTO dbo.member_roles ([index],role_id) VALUES (@i,@g); UPDATE dbo.guilds SET member_count=COALESCE(member_count,0)+1 WHERE id=@g", ("i", member.Int("index")), ("g", guildId));
        var roles = new List<string> { Snow(guildId) };
        var audience = await r.Guild.Audience(guildId);
        if (requested != 0)
        {
            long roleId = r.Next();
            var role = (await r.Db.Rows("""
                DECLARE @out TABLE (id bigint, name nvarchar(max), permissions bigint, managed bit, color int, colors nvarchar(max), hoist bit, mentionable bit, position int, tags nvarchar(max), flags int);
                INSERT INTO dbo.roles (id,guild_id,name,permissions,managed,color,colors,hoist,mentionable,position,tags)
                OUTPUT inserted.id,inserted.name,inserted.permissions,inserted.managed,inserted.color,inserted.colors,inserted.hoist,inserted.mentionable,inserted.position,inserted.tags,inserted.flags INTO @out
                VALUES (@role,@g,@name,@permissions,1,0,N'{"primary_color":0}',0,0,1,@tags);
                SELECT id,name,permissions,managed,color,colors,hoist,mentionable,position,tags,flags FROM @out;
                """, ("role", roleId), ("g", guildId), ("name", app["name"]), ("permissions", requested.ToString(CultureInfo.InvariantCulture)), ("tags", JsonSerializer.Serialize(new { bot_id = Snow(botId) })))).Single();
            await using var linked = EfApplicationReads.Bound(r.Connection, r.Transaction);
            linked.MemberRoles.Add(new MemberRole { Index = member.Int("index"), RoleId = roleId });
            await linked.SaveChangesAsync(r.Ct);
            roles.Add(Snow(roleId));
            r.Guild.Emit(audience, "GUILD_ROLE_CREATE", new { guild_id = Snow(guildId), role });
        }
        var membership = new { user = bot, guild_id = Snow(guildId), joined_at = member["joined_at"], roles, flags = 0, deaf = false, mute = false, pending = false };
        r.Guild.Emit(audience, "GUILD_MEMBER_ADD", membership);
        var botRequest = new GuildRequest(r.Http, r.Db, botId, r.Http.RequestServices.GetRequiredService<SpacebarSnowflake>());
        var joined = await GuildEndpoints.GatewayGuild(botRequest, guildId);
        var channels = await GuildEndpoints.GatewayChannels(botRequest, guildId);
        joined["channels"] = channels.Where(c => c.Int("type") is not (10 or 11 or 12)).ToArray();
        joined["threads"] = channels.Where(c => c.Int("type") is 10 or 11 or 12 && c["thread_metadata"] is JsonElement meta && meta.TryGetProperty("archived", out var archived) && archived.ValueKind == JsonValueKind.False).ToArray();
        joined["members"] = new[] { membership };
        r.Guild.Emit([botId], "GUILD_CREATE", joined);
        if (botRedirect is not null)
            return await SaveBotAuthorization(r, q, impliedConsent, app, scopes, botRedirect, botChallenge, guildId, requested);
        await SaveAuthorization(r, app, scopes);
        return Redirect("/oauth2/authorized");
    }

    private static async Task<(long Id, string[] Scopes)> SaveAuthorization(Request r, GuildRow app, string[] requested, int integrationType = 0)
    {
        long appId = app.Id();
        var existing = await r.Db.Rows("SELECT id,scopes,integration_type FROM dbo.application_authorizations WITH (UPDLOCK,HOLDLOCK) WHERE user_id=@u AND application_id=@a", ("u",r.User),("a",appId));
        long authorizationId; string[] scopes;
        if (existing.Count == 0)
        {
            authorizationId = r.Next();
            scopes = requested.Where(s => s != "bot").Distinct(StringComparer.Ordinal).ToArray();
            await r.Db.Write("INSERT dbo.application_authorizations(id,user_id,application_id,scopes,integration_type) VALUES(@id,@u,@a,@scopes,@type)",
                ("id",authorizationId),("u",r.User),("a",appId),("scopes",JsonSerializer.Serialize(scopes)),("type",integrationType));
        }
        else
        {
            authorizationId = existing[0].Id("id");
            scopes = (JsonSerializer.Deserialize<string[]>((string)existing[0]["scopes"]!) ?? []).Concat(requested.Where(s => s != "bot"))
                .Distinct(StringComparer.Ordinal).ToArray();
            int storedType = integrationType == 1 ? 1 : existing[0].Int("integration_type");
            await using var grants = EfApplicationReads.Bound(r.Connection, r.Transaction);
            await grants.OAuth2Authorizations.Where(a => a.Id == authorizationId)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.Scopes, JsonSerializer.Serialize(scopes)).SetProperty(a => a.IntegrationType, storedType), r.Ct);
        }
        r.Guild.Emit([r.User], "OAUTH2_TOKEN_CREATE", new { id = Snow(authorizationId), scopes, application = OAuth2EventAppFields.ToDictionary(k => k, k => app[k]) });
        if (integrationType == 1 || (existing.Count > 0 && existing[0].Int("integration_type") == 1))
            r.Guild.Emit([r.User], "USER_APPLICATION_UPDATE", new { application_id = Snow(appId) });
        return (authorizationId, scopes);
    }

    private static async Task<IResult> SaveBotAuthorization(Request r, IQueryCollection q, bool consent, GuildRow app, string[] scopes, string redirect,
        string? challenge, long guildId, ulong permissions)
    {
        var (authorizationId, _) = await SaveAuthorization(r, app, scopes);
        long appId = app.Id();
        string code = OAuth2Routes.RandomToken(32);
        await r.Db.Write("INSERT dbo.oauth2_authorization_codes(code_hash,user_id,application_id,authorization_id,scopes,redirect_uri,code_challenge,guild_id,expires_at) VALUES(@hash,@u,@a,@auth,@scopes,@redirect,@challenge,@guild,DATEADD(second,600,SYSUTCDATETIME()))",
            ("hash",OAuth2Routes.Hash(code)),("u",r.User),("a",appId),("auth",authorizationId),
            ("scopes",JsonSerializer.Serialize(scopes)),("redirect",redirect),("challenge",challenge),("guild",guildId));
        var location = new UriBuilder(redirect);
        var callback = System.Web.HttpUtility.ParseQueryString(location.Query);
        callback["code"] = code;
        callback["guild_id"] = Snow(guildId);
        callback["permissions"] = permissions.ToString(CultureInfo.InvariantCulture);
        if (q["state"].ToString() is { Length: > 0 } state) callback["state"] = state;
        location.Query = callback.ToString();
        return consent
            ? Results.Json(new { redirect_to = location.Uri.AbsoluteUri })
            : Results.Json(new { location = location.Uri.AbsoluteUri });
    }
}
