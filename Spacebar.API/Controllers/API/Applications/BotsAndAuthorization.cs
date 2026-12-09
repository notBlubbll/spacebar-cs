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

    private static async Task<IResult> BotToken(Request r, long id)
    {
        string token = await r.Http.RequestServices.GetRequiredService<SpacebarSessions>().IssueAsync(r.Connection, r.Transaction, id, r.Http.Connection.RemoteIpAddress?.ToString(), r.Ct);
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
        return await BotToken(r, bot);
    }
    private static async Task<IResult> EditBot(Request r)
    {
        var app = await AuthorizedApp(r, true);
        if (app["bot_user_id"] == null) throw BotAbsent();
        var bot = app.Id("bot_user_id");
        var body = await r.Body();
        GuildInput.Only(body, "username", "avatar", "banner");
        var fields = new Dictionary<string, object?>();
        if (body.TryGetProperty("username", out _))
        {
            var name = Name(body, "username", await r.Setting("limits_user_maxUsername", 32));
            var current = await EfApplicationReads.BotIdentityRow(r.Http, bot, r.Ct);
            if (await EfApplicationReads.IdentityTaken(r.Http, bot, name, (string)current["discriminator"]!, r.Ct))
                fields["discriminator"] = await Discriminator(r, name, bot);
            fields["username"] = name;
        }
        if (body.TryGetProperty("avatar", out var avatar)) fields["avatar"] = await Image(r, "avatars", bot, avatar);
        if (body.TryGetProperty("banner", out var banner)) fields["banner"] = await Image(r, "banners", bot, banner);
        await r.Db.Update("users", fields, "bot=1 AND id=@id", ("id", bot));
        // bot/index.ts responds with the bot's PublicUser, not the application.
        return Results.Json(await PublicUser(r, bot));
    }

    // Gateway snapshot of an application for OAUTH2_TOKEN_CREATE, same visible-field subset this
    // method already projects for the two GET previews above.
    private static readonly string[] OAuth2EventAppFields =
        ["id", "name", "icon", "description", "summary", "type", "hook", "guild_id", "bot_public", "bot_require_code_grant", "verify_key", "flags"];

    private static async Task<IResult> Authorize(Request r)
    {
        var q = r.Http.Request.Query;
        foreach (var (key, limit) in new[] { ("client_id",20), ("scope",1024), ("redirect_uri",2048), ("state",1024), ("response_type",32), ("code_challenge",128), ("code_challenge_method",16) })
            if (q[key].ToString().Length > limit) throw GuildError.Invalid(key);
        long id = GuildInput.Id(q["client_id"].ToString(), "client_id");
        string[] scopes = q["scope"].ToString().Split([' ', '+'], StringSplitOptions.RemoveEmptyEntries);
        if (scopes.Length == 0) scopes = ["bot"];
        if (scopes.Any(s => !OAuth2Routes.AllScopes.Contains(s, StringComparer.Ordinal)) || (scopes.Length > 0 && scopes.Contains("bot") && scopes.Any(s => s != "bot" && s != "applications.commands")))
            throw new GuildError(400, 50035, "Invalid OAuth2 scope");
        var app = await FindApp(r, id);
        string responseTypeForBot = q["response_type"].ToString();
        if (responseTypeForBot.Length > 0 && responseTypeForBot != "code") throw new GuildError(400, 50035, "Invalid response_type");
        string? botRedirect = responseTypeForBot == "code" ? OAuth2Routes.ValidateRedirect(app, q["redirect_uri"].ToString()) : null;
        string? botChallenge = responseTypeForBot == "code"
            ? OAuth2Routes.ValidateChallenge(q["code_challenge"].ToString(), q["code_challenge_method"].ToString()) : null;
        if (responseTypeForBot == "code" && (app.Int("flags") & OAuth2Routes.PublicClientFlag) != 0 && botChallenge is null)
            throw new GuildError(400, 50035, "Public clients must use PKCE S256");
        if (app["bot_public"] is false && app.Id("owner_id") != r.User) throw AppDenied();
        var user = await PublicUser(r, r.User) ?? throw GuildError.NotMember();
        if (user["bot"] is true) throw GuildError.Denied();
        if (!scopes.Contains("bot"))
        {
            string responseType = q["response_type"].ToString();
            if (responseType.Length == 0) responseType = "code";
            if (responseType != "code") throw new GuildError(400, 50035, "Invalid response_type");
            string redirect = OAuth2Routes.ValidateRedirect(app, q["redirect_uri"].ToString());
            string? challenge = OAuth2Routes.ValidateChallenge(q["code_challenge"].ToString(), q["code_challenge_method"].ToString());
            if ((app.Int("flags") & OAuth2Routes.PublicClientFlag) != 0 && challenge is null)
                throw new GuildError(400, 50035, "Public clients must use PKCE S256");
            if (string.IsNullOrEmpty(q["scope"])) throw new GuildError(400, 50035, "The scope parameter is required");
            if (r.Method == "GET")
            {
                var fields = new[] { "id", "name", "icon", "description", "summary", "type", "hook", "guild_id", "bot_public", "bot_require_code_grant", "verify_key", "flags" };
                return Results.Json(new { guilds = Array.Empty<object>(), user, application = fields.ToDictionary(k => k, k => app[k]), redirect_uri = redirect, authorized = false });
            }
            var grantBody = await r.Body();
            GuildInput.Only(grantBody, "authorize", "guild_id", "permissions", "code", "captcha_key");
            if (!grantBody.TryGetProperty("authorize", out var grantConsent) || !GuildInput.Bool(grantConsent, "authorize"))
                throw new GuildError(403, 50001, "OAuth2 authorization was not granted");
            var existing = await r.Db.Rows("SELECT id,scopes,integration_type FROM dbo.application_authorizations WITH (UPDLOCK,HOLDLOCK) WHERE user_id=@u AND application_id=@a", ("u",r.User),("a",id));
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
                var oldScopes = JsonSerializer.Deserialize<string[]>((string)existing[0]["scopes"]!) ?? [];
                grantScopes = grantScopes.Concat(oldScopes).Distinct(StringComparer.Ordinal).ToArray();
                await using var grants = EfApplicationReads.Bound(r.Connection, r.Transaction);
                await grants.OAuth2Authorizations.Where(a => a.Id == authorizationId).ExecuteUpdateAsync(s => s.SetProperty(a => a.Scopes, JsonSerializer.Serialize(grantScopes)), r.Ct);
            }
            r.Guild.Emit([r.User], "OAUTH2_TOKEN_CREATE", new { id = Snow(authorizationId), scopes = grantScopes, application = OAuth2EventAppFields.ToDictionary(k => k, k => app[k]) });
            if (existing.Count > 0 && existing[0].Int("integration_type") == 1)
                r.Guild.Emit([r.User], "USER_APPLICATION_UPDATE", new { application_id = Snow(id) });
            string code = OAuth2Routes.RandomToken(32);
            await r.Db.Write("DELETE dbo.oauth2_authorization_codes WHERE expires_at<SYSUTCDATETIME(); INSERT dbo.oauth2_authorization_codes(code_hash,user_id,application_id,authorization_id,scopes,redirect_uri,code_challenge,expires_at) VALUES(@hash,@u,@a,@auth,@scopes,@redirect,@challenge,DATEADD(second,600,SYSUTCDATETIME()))",
                ("hash",OAuth2Routes.Hash(code)),("u",r.User),("a",id),("auth",authorizationId),("scopes",JsonSerializer.Serialize(scopes)),("redirect",redirect),("challenge",challenge));
            var location = new UriBuilder(redirect);
            var callback = System.Web.HttpUtility.ParseQueryString(location.Query);
            callback["code"] = code;
            if (q["state"].ToString().Length > 0) callback["state"] = q["state"].ToString();
            location.Query = callback.ToString();
            return Results.Json(new { location = location.Uri.AbsoluteUri });
        }
        if (app["bot_user_id"] == null) throw BotAbsent();
        long botId = app.Id("bot_user_id");
        var bot = await PublicUser(r, botId) ?? throw BotAbsent();
        if (bot["bot"] is not true) throw GuildError.Denied();
        if (r.Method == "POST" && app["bot_require_code_grant"] is true && responseTypeForBot != "code")
            throw new GuildError(400, 50035, "This application requires the OAuth2 code grant");
        if (r.Method == "GET")
        {
            var guilds = await EfApplicationReads.AuthorizerGuilds(r.Http, r.User, r.Ct);
            foreach (var g in guilds) g["permissions"] = ((await ChannelAccess.GuildAsync(r.Db, r.User, g.Id()))?.Bits ?? 0).ToString(CultureInfo.InvariantCulture);
            var visible = new[] {"id","name","icon","description","summary","type","hook","guild_id","bot_public","bot_require_code_grant","verify_key","flags"};
            bot["approximated_guild_count"] = await EfApplicationReads.ApproximateGuildCount(r.Http, botId, r.Ct);
            return Results.Json(new { guilds, user, application = visible.ToDictionary(k => k, k => app[k]), bot, authorized = false });
        }
        var body = await r.Body();
        GuildInput.Only(body, "authorize", "guild_id", "permissions", "code", "captcha_key");
        if (!body.TryGetProperty("authorize", out var consent) || !GuildInput.Bool(consent, "authorize")) throw new GuildError(403, 50001, "Bot installation was not authorized");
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
                return await SaveBotAuthorization(r, app, scopes, botRedirect, botChallenge, guildId, requested);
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
            return await SaveBotAuthorization(r, app, scopes, botRedirect, botChallenge, guildId, requested);
        await SaveAuthorization(r, app, scopes);
        return Results.Json(new { location = "/oauth2/authorized" });
    }

    private static async Task<(long Id, string[] Scopes)> SaveAuthorization(Request r, GuildRow app, string[] requested)
    {
        long appId = app.Id();
        var existing = await r.Db.Rows("SELECT id,scopes,integration_type FROM dbo.application_authorizations WITH (UPDLOCK,HOLDLOCK) WHERE user_id=@u AND application_id=@a", ("u",r.User),("a",appId));
        long authorizationId; string[] scopes;
        if (existing.Count == 0)
        {
            authorizationId = r.Next();
            scopes = requested.Where(s => s != "bot").Distinct(StringComparer.Ordinal).ToArray();
            await r.Db.Write("INSERT dbo.application_authorizations(id,user_id,application_id,scopes,integration_type) VALUES(@id,@u,@a,@scopes,0)",
                ("id",authorizationId),("u",r.User),("a",appId),("scopes",JsonSerializer.Serialize(scopes)));
        }
        else
        {
            authorizationId = existing[0].Id("id");
            scopes = (JsonSerializer.Deserialize<string[]>((string)existing[0]["scopes"]!) ?? []).Concat(requested.Where(s => s != "bot"))
                .Distinct(StringComparer.Ordinal).ToArray();
            await using var grants = EfApplicationReads.Bound(r.Connection, r.Transaction);
            await grants.OAuth2Authorizations.Where(a => a.Id == authorizationId).ExecuteUpdateAsync(s => s.SetProperty(a => a.Scopes, JsonSerializer.Serialize(scopes)), r.Ct);
        }
        r.Guild.Emit([r.User], "OAUTH2_TOKEN_CREATE", new { id = Snow(authorizationId), scopes, application = OAuth2EventAppFields.ToDictionary(k => k, k => app[k]) });
        if (existing.Count > 0 && existing[0].Int("integration_type") == 1)
            r.Guild.Emit([r.User], "USER_APPLICATION_UPDATE", new { application_id = Snow(appId) });
        return (authorizationId, scopes);
    }

    private static async Task<IResult> SaveBotAuthorization(Request r, GuildRow app, string[] scopes, string redirect,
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
        if (r.Http.Request.Query["state"].ToString() is { Length: > 0 } state) callback["state"] = state;
        location.Query = callback.ToString();
        return Results.Json(new { location = location.Uri.AbsoluteUri });
    }
}
