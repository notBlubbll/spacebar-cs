// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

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
            var current = (await r.Db.Rows("SELECT username,discriminator FROM dbo.users WHERE bot=1 AND id=@id", ("id", bot))).Single();
            if (await r.Db.Scalar("SELECT 1 FROM dbo.users WHERE id<>@id AND username=@name AND discriminator=@d", ("id", bot), ("name", name), ("d", current["discriminator"])) != null)
                fields["discriminator"] = await Discriminator(r, name, bot);
            fields["username"] = name;
        }
        if (body.TryGetProperty("avatar", out var avatar)) fields["avatar"] = await Image(r, "avatars", bot, avatar);
        if (body.TryGetProperty("banner", out var banner)) fields["banner"] = await Image(r, "banners", bot, banner);
        await r.Db.Update("users", fields, "bot=1 AND id=@id", ("id", bot));
        return Results.Json(await ProjectApp(r, app));
    }

    private static async Task<IResult> UserInfo(Request r)
    {
        var row = (await r.Db.Rows("""
            SELECT u.username AS preferred_username,u.username AS nickname,u.email,u.verified AS email_verified,u.avatar,COALESCE(s.locale,N'en-US') AS locale
            FROM dbo.users u LEFT JOIN dbo.user_settings s ON s.[index]=u.settings_index WHERE u.id=@u
            """, ("u", r.User))).Single();
        row["sub"] = Snow(r.User);
        row["picture"] = row["avatar"] is string avatar ? $"{r.Settings.Cdn}/avatars/{r.User}/{Uri.EscapeDataString(avatar)}.png" : null;
        row.Remove("avatar");
        r.Http.Response.Headers.CacheControl = "no-store";
        return Results.Json(row);
    }

    private static async Task<IResult> Authorize(Request r)
    {
        var q = r.Http.Request.Query;
        long id = GuildInput.Id(q["client_id"].ToString(), "client_id");
        string[] scopes = q["scope"].ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (scopes.Any(s => s != "bot" && s != "applications.commands") || (scopes.Length > 0 && !scopes.Contains("bot")) ||
            q.ContainsKey("response_type") || q.ContainsKey("redirect_uri") || q.ContainsKey("redirect_url")) throw Unsupported("OAuth2 code, redirect, or scoped token grants");
        var app = await FindApp(r, id);
        if (app["bot_user_id"] == null) throw BotAbsent();
        long botId = app.Id("bot_user_id");
        if (app["bot_public"] is false && app.Id("owner_id") != r.User) throw AppDenied();
        if (app["bot_require_code_grant"] is true) throw Unsupported("Bot installation requiring an OAuth2 code grant");
        var bot = await PublicUser(r, botId) ?? throw BotAbsent();
        var user = await PublicUser(r, r.User) ?? throw GuildError.NotMember();
        if (user["bot"] is true || bot["bot"] is not true) throw GuildError.Denied();
        if (r.Method == "GET")
        {
            var guilds = await r.Db.Rows("SELECT g.id,g.name,g.icon,g.mfa_level FROM dbo.guilds g JOIN dbo.members m ON m.guild_id=g.id WHERE m.id=@u ORDER BY g.id", ("u", r.User));
            foreach (var g in guilds) g["permissions"] = ((await ChannelAccess.GuildAsync(r.Db, r.User, g.Id()))?.Bits ?? 0).ToString(CultureInfo.InvariantCulture);
            var visible = new[] {"id","name","icon","description","summary","type","hook","guild_id","bot_public","bot_require_code_grant","verify_key","flags"};
            bot["approximated_guild_count"] = await r.Db.Scalar("SELECT COUNT_BIG(*) FROM dbo.members WHERE id=@bot", ("bot", botId));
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
        if (guild.Int("mfa_level") > 0 && await r.Db.Scalar("SELECT 1 FROM dbo.users WHERE id=@u AND (mfa_enabled=1 OR webauthn_enabled=1)", ("u", r.User)) == null)
            throw new GuildError(403, 60003, "Two-factor authentication is required");
        if (await r.Db.Scalar("SELECT 1 FROM dbo.bans WHERE guild_id=@g AND user_id=@bot", ("g", guildId), ("bot", botId)) != null) throw new GuildError(403, 40007, "User is banned from this guild");
        if (await r.Db.Scalar("SELECT 1 FROM dbo.members WHERE guild_id=@g AND id=@bot", ("g", guildId), ("bot", botId)) != null) throw new GuildError(400, 0, "Bot is already a member");
        if (Convert.ToInt64(await r.Db.Scalar("SELECT COUNT_BIG(*) FROM dbo.members WHERE id=@bot", ("bot", botId))) >= await r.Setting("limits_user_maxGuilds", 1048576)) throw new GuildError(403, 30001, "Maximum number of guilds reached");
        if (guild["max_members"] is int max && max > 0 && guild.Int("member_count") >= max) throw new GuildError(403, 30019, "Maximum number of guild members reached");

        var settings = new { guild_id = (string?)null, mute_config = (string?)null, mute_scheduled_events = false, flags = 0, hide_muted_channels = false, notify_highlights = 0,
            channel_overrides = new { }, message_notifications = guild["default_message_notifications"], mobile_push = true, muted = false, suppress_everyone = false, suppress_roles = false, version = 0 };
        var member = (await r.Db.Rows("""
            INSERT INTO dbo.members (id,guild_id,joined_at,deaf,mute,pending,bio,settings) OUTPUT inserted.[index],inserted.joined_at
            VALUES (@bot,@g,SYSUTCDATETIME(),0,0,0,N'',@settings)
            """, ("bot", botId), ("g", guildId), ("settings", JsonSerializer.Serialize(settings)))).Single();
        await r.Db.Write("INSERT INTO dbo.member_roles ([index],role_id) VALUES (@i,@g); UPDATE dbo.guilds SET member_count=COALESCE(member_count,0)+1 WHERE id=@g", ("i", member.Int("index")), ("g", guildId));
        var roles = new List<string> { Snow(guildId) };
        var audience = await r.Guild.Audience(guildId);
        if (requested != 0)
        {
            long roleId = r.Next();
            var role = (await r.Db.Rows("""
                INSERT INTO dbo.roles (id,guild_id,name,permissions,managed,color,colors,hoist,mentionable,position,tags)
                OUTPUT inserted.id,inserted.name,inserted.permissions,inserted.managed,inserted.color,inserted.colors,inserted.hoist,inserted.mentionable,inserted.position,inserted.tags,inserted.flags
                VALUES (@role,@g,@name,@permissions,1,0,N'{"primary_color":0}',0,0,1,@tags)
                """, ("role", roleId), ("g", guildId), ("name", app["name"]), ("permissions", requested.ToString(CultureInfo.InvariantCulture)), ("tags", JsonSerializer.Serialize(new { bot_id = Snow(botId) })))).Single();
            await r.Db.Write("INSERT INTO dbo.member_roles ([index],role_id) VALUES (@i,@role)", ("i", member.Int("index")), ("role", roleId));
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
        return Results.Json(new { location = "/oauth2/authorized" });
    }
}
