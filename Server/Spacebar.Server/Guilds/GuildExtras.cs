// SPDX-License-Identifier: AGPL-3.0-or-later
// Adapted from Spacebar fb69198a src/api/routes/guilds and channels/#channel_id/directory-entries.ts.
using System.Globalization;
using System.Net.Mail;
using System.Resources;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    private static readonly ResourceManager GuildAssets = new("Spacebar.Server.Guilds.GuildAssets", typeof(GuildEndpoints).Assembly);
    private static readonly Lazy<HashSet<string>> EmailProviders = new(() => GuildAsset("EmailProviders").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase));
    private static string GuildAsset(string name) => GuildAssets.GetString(name, CultureInfo.InvariantCulture) ?? throw new InvalidDataException("Missing guild resource: " + name);

    private static void MapGuildExtras(WebApplication app)
    {
        Map(app, "GET", GuildPath + "/welcome-screen", WelcomeScreen);
        Map(app, "PATCH", GuildPath + "/welcome-screen", WelcomeScreen);
        Map(app, "GET", GuildPath + "/widget", WidgetSettings);
        Map(app, "PATCH", GuildPath + "/widget", WidgetSettings);
        Map(app, "GET", GuildPath + "/widget.json", WidgetJson, anonymous: true, transactionalGet: true);
        Map(app, "GET", GuildPath + "/widget.png", WidgetPng, anonymous: true);
        Map(app, "GET", GuildPath + "/shield.svg", Shield, anonymous: true);
        Map(app, "GET", GuildPath + "/profile", GuildProfile);
        // These routes deliberately return fixed/unsupported responses in the pinned upstream handlers.
        Map(app, "GET", GuildPath + "/premium/subscriptions", EmptyGuildList);
        Map(app, "GET", "/api/users/@me/guilds/premium/subscription-slots", EmptyGuildList);
        Map(app, "GET", ChannelPath + "/directory-entries", EmptyGuildList);
        Map(app, "GET", GuildPath + "/integrations", async r => { await r.Authority(r.Guild, GuildPerm.Guild); return Results.Json(Array.Empty<object>()); });
        Map(app, "GET", GuildPath + "/member-verification", _ => Task.FromResult(new GuildError(404, 10068, "Unknown Guild Member Verification Form").Result));
        const string domain = "/api/guilds/automations/email-domain-lookup";
        Map(app, "POST", domain, LookupEmail);
        Map(app, "POST", domain + "/verify-code", LookupEmail);
    }

    private static Task<IResult> EmptyGuildList(GuildRequest _) => Task.FromResult(Results.Json(Array.Empty<object>()));

    private static async Task<IResult> LookupEmail(GuildRequest r)
    {
        var body = await r.Body();
        bool verify = r.Http.Request.Path.Value!.TrimEnd('/').EndsWith("/verify-code", StringComparison.OrdinalIgnoreCase);
        if (verify) Only(body, "email", "guild_id", "code"); else Only(body, "email", "allow_multiple_guilds", "use_verification_code", "guild_id");
        if (!body.TryGetProperty("email", out var email)) throw GuildError.Invalid("email");
        string text = String(email, "email", 3, 254);
        if (!MailAddress.TryCreate(text, out var address) || !string.Equals(text, address.Address, StringComparison.Ordinal)) throw GuildError.Invalid("email");
        if (verify)
        {
            if (!body.TryGetProperty("code", out var code) || !body.TryGetProperty("guild_id", out var guild)) throw GuildError.Invalid("code and guild_id");
            String(code, "code", 1, 256); String(guild, "guild_id", 1, 32);
        }
        else
        {
            if (!body.TryGetProperty("allow_multiple_guilds", out var multiple) || !body.TryGetProperty("use_verification_code", out var use)) throw GuildError.Invalid("allow_multiple_guilds and use_verification_code");
            Bool(multiple, "allow_multiple_guilds"); Bool(use, "use_verification_code");
        }
        if (EmailProviders.Value.Contains(address.Host))
            return Results.Json(new { code = 50035, message = "Invalid Form Body", errors = new { name = new { _errors = new[] { new { code = "EMAIL_IS_UNOFFICIAL", message = "That looks like a personal email address. Please use your official student email." } } } } }, statusCode: 400);
        if (verify) throw new GuildError(501, 0, "Not implemented");
        return Results.Json(new { guilds_info = Array.Empty<object>(), has_matching_guild = false });
    }

    private static async Task<IResult> GuildProfile(GuildRequest r)
    {
        var g = (await r.Db.Rows("SELECT id,name,icon,member_count,description,banner,features,premium_subscription_count,premium_tier FROM dbo.guilds WHERE id=@g", ("g", r.Guild))).SingleOrDefault() ?? throw GuildError.Guild();
        string name = (string)g["name"]!;
        return Results.Json(new { id = g["id"], name, icon_hash = g["icon"], member_count = g["member_count"], online_count = g["member_count"],
            description = g["description"] ?? "A Spacebar guild", brand_color_primary = "#FF00FF", banner_hash = (string?)null,
            game_application_ids = Array.Empty<string>(), game_activity = new Dictionary<string, object>(), tag = name[..Math.Min(name.Length, 4)].ToUpperInvariant(),
            badge = 0, badge_color_primary = "#FF00FF", badge_color_secondary = "#00FFFF", badge_hash = "", traits = Array.Empty<object>(), features = g["features"],
            visibility = 1, custom_banner_hash = g["banner"], premium_subscription_count = g["premium_subscription_count"] ?? 0, premium_tier = g["premium_tier"] ?? 0 });
    }

    private static async Task<IResult> WelcomeScreen(GuildRequest r)
    {
        long gid = r.Guild;
        bool patch = HttpMethods.IsPatch(r.Http.Request.Method);
        await r.Authority(gid, patch ? GuildPerm.Guild : 0);
        var raw = await r.Db.Scalar("SELECT welcome_screen FROM dbo.guilds WHERE id=@g", ("g", gid)) as string ?? throw GuildError.Guild();
        var screen = JsonNode.Parse(raw)!.AsObject();
        if (!patch) return Results.Json(screen);
        var body = await r.Body();
        Only(body, "enabled", "description", "welcome_channels");
        if (body.TryGetProperty("enabled", out var e)) screen["enabled"] = Bool(e, "enabled");
        if (body.TryGetProperty("description", out var d)) screen["description"] = String(d, "description", 0, 1000);
        if (body.TryGetProperty("welcome_channels", out var channels))
        {
            if (channels.ValueKind != JsonValueKind.Array || channels.GetArrayLength() > 5) throw GuildError.Invalid("welcome_channels");
            var entries = new JsonArray();
            foreach (var item in channels.EnumerateArray())
            {
                Only(item, "channel_id", "description", "emoji_id", "emoji_name");
                if (!item.TryGetProperty("channel_id", out var id) || !item.TryGetProperty("description", out var desc)) throw GuildError.Invalid("welcome_channels");
                long channel = Id(id, "channel_id");
                if (await r.Db.Scalar("SELECT 1 FROM dbo.channels WHERE id=@c AND guild_id=@g", ("c", channel), ("g", gid)) == null) throw GuildError.Channel();
                var entry = new JsonObject { ["channel_id"] = Snow(channel), ["description"] = String(desc, "description", 0, 140) };
                if (item.TryGetProperty("emoji_id", out var emoji)) entry["emoji_id"] = emoji.ValueKind == JsonValueKind.Null ? null : Snow(Id(emoji, "emoji_id"));
                if (item.TryGetProperty("emoji_name", out var emojiName)) entry["emoji_name"] = emojiName.ValueKind == JsonValueKind.Null ? null : String(emojiName, "emoji_name", 0, 100);
                entries.Add(entry);
            }
            screen["welcome_channels"] = entries;
        }
        await r.Db.Write("UPDATE dbo.guilds SET welcome_screen=@s WHERE id=@g", ("s", screen.ToJsonString()), ("g", gid));
        return Results.Json(screen);
    }

    private static async Task<IResult> WidgetSettings(GuildRequest r)
    {
        long gid = r.Guild;
        if (HttpMethods.IsPatch(r.Http.Request.Method))
        {
            await r.Authority(gid, GuildPerm.Guild);
            var body = await r.Body();
            Only(body, "enabled", "channel_id");
            var updates = new Dictionary<string, object?>();
            if (body.TryGetProperty("enabled", out var enabled)) updates["widget_enabled"] = Bool(enabled, "enabled");
            if (body.TryGetProperty("channel_id", out var channel))
            {
                long? id = channel.ValueKind == JsonValueKind.Null ? null : Id(channel, "channel_id");
                if (id != null && await r.Db.Scalar("SELECT 1 FROM dbo.channels WHERE id=@c AND guild_id=@g AND type NOT IN (10,11,12)", ("c", id), ("g", gid)) == null) throw GuildError.Channel();
                updates["widget_channel_id"] = id;
            }
            await r.Db.Update("guilds", updates, "id=@g", ("g", gid));
            return Results.Json(body);
        }
        var row = (await r.Db.Rows("SELECT widget_enabled AS enabled,widget_channel_id AS channel_id FROM dbo.guilds WHERE id=@g", ("g", gid))).SingleOrDefault() ?? throw GuildError.Guild();
        return Results.Json(row);
    }

    private static async Task<GuildRow> PublicWidget(GuildRequest r, bool lockGuild = false)
    {
        string hint = lockGuild ? " WITH (UPDLOCK)" : "";
        var g = (await r.Db.Rows("SELECT id,name,widget_enabled,widget_channel_id,presence_count,features FROM dbo.guilds" + hint + " WHERE id=@g", ("g", r.Guild))).SingleOrDefault() ?? throw GuildError.Guild();
        if (g["widget_enabled"] is not true) throw new GuildError(400, 50004, "Widget Disabled");
        return g;
    }

    private const string RecentSession = "EXISTS(SELECT 1 FROM dbo.sessions s WHERE s.user_id=m.id AND s.last_seen>DATEADD(minute,-5,SYSUTCDATETIME()))";
    private static async Task<IResult> WidgetJson(GuildRequest r)
    {
        long gid = r.Guild;
        var g = await PublicWidget(r, true);
        var widget = new GuildRow { ["id"] = Snow(gid), ["name"] = g["name"] };
        if (g["widget_channel_id"] != null && !((JsonElement)g["features"]!).EnumerateArray().Any(x => x.GetString() == "INVITES_DISABLED"))
        {
            long cid = g.Id("widget_channel_id");
            if (await r.Db.Scalar("SELECT 1 FROM dbo.channels WHERE id=@c AND guild_id=@g", ("c", cid), ("g", gid)) == null) throw GuildError.Channel();
            var existing = await r.Db.Scalar("""
                SELECT TOP(1) code FROM dbo.invites WHERE guild_id=@g AND channel_id=@c AND target_user_id IS NULL AND
                (max_age=0 OR expires_at>SYSUTCDATETIME()) AND (max_uses=0 OR uses<max_uses) ORDER BY created_at DESC
                """, ("g", gid), ("c", cid)) as string;
            if (existing == null)
            {
                existing = RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", 6);
                await r.Db.Write("""
                    INSERT dbo.invites(code,temporary,uses,max_uses,max_age,created_at,expires_at,guild_id,channel_id,flags)
                    VALUES(@code,0,0,0,86400,SYSUTCDATETIME(),DATEADD(day,1,SYSUTCDATETIME()),@g,@c,0)
                    """, ("code", existing), ("g", gid), ("c", cid));
            }
            widget["instant_invite"] = existing;
        }
        var voices = await r.Db.Rows(ChannelSelect + " WHERE c.guild_id=@g AND c.type=2 AND o.position IS NOT NULL ORDER BY position,c.id", ("g", gid));
        var channels = new List<object>();
        if (ulong.TryParse((await r.Db.Scalar("SELECT permissions FROM dbo.roles WHERE guild_id=@g AND id=@g", ("g", gid)))?.ToString(), out ulong everyone))
        {
            foreach (var voice in voices)
            {
                const ulong connect = 1UL << 20;
                if (voice["permission_overwrites"] is JsonElement acl && acl.ValueKind != JsonValueKind.Array) continue;
                var permission = everyone;
                if (voice["permission_overwrites"] is JsonElement overwrites)
                foreach (var entry in overwrites.EnumerateArray())
                {
                    var rule = GuildOverwrite.Parse(entry);
                    if (rule.Type == 0 && rule.Id == Snow(gid)) permission = (permission & ~ulong.Parse(rule.Deny, CultureInfo.InvariantCulture)) | ulong.Parse(rule.Allow, CultureInfo.InvariantCulture);
                }
                if ((permission & (connect | GuildPerm.View)) == (connect | GuildPerm.View)) channels.Add(new { id = voice["id"], name = voice["name"] ?? "Unknown channel", position = voice["position"] });
            }
        }
        widget["channels"] = channels;
        var online = await r.Db.Rows("SELECT m.id,u.username,u.discriminator,m.avatar AS member_avatar,u.avatar FROM dbo.members m JOIN dbo.users u ON u.id=m.id WHERE m.guild_id=@g AND " + RecentSession + " ORDER BY m.id", ("g", gid));
        string cdn = r.Http.RequestServices.GetRequiredService<InstanceSettings>().Cdn;
        foreach (var m in online)
        {
            long uid = m.Id();
            m["avatar_url"] = m["member_avatar"] is string ma ? $"{cdn}/guilds/{gid}/users/{uid}/avatars/{ma}.png" : m["avatar"] is string avatar ? $"{cdn}/avatars/{uid}/{avatar}.png" : $"{cdn}/embed/avatars/{uid % 6}.png";
            m.Remove("member_avatar"); m["avatar"] = null; m["status"] = "online";
        }
        widget["members"] = online;
        widget["member_count"] = await r.Db.Scalar("SELECT COUNT(*) FROM dbo.members WHERE guild_id=@g", ("g", gid));
        widget["presence_count"] = g.Int("presence_count") is > 0 and var count ? count : online.Count;
        r.Http.Response.Headers.CacheControl = "public, max-age=300, s-maxage=300, immutable";
        return Results.Json(widget);
    }

    private static async Task<IResult> Shield(GuildRequest r)
    {
        await PublicWidget(r);
        var online = Convert.ToInt32(await r.Db.Scalar("SELECT COUNT(*) FROM dbo.members m WHERE m.guild_id=@g AND " + RecentSession, ("g", r.Guild)));
        // badge-maker 6.0.0 / anafanafo 2.0.0: integer digits are equal-width in 11px Verdana.
        ReadOnlySpan<int> rightWidths = [55, 61, 69, 75, 83, 89, 95, 103, 109, 117];
        string count = online.ToString(CultureInfo.InvariantCulture);
        int right = rightWidths[count.Length - 1], textWidth = right - 10;
        var svg = GuildAsset("ShieldSvg").Replace("{online}", count, StringComparison.Ordinal)
            .Replace("{width}", Snow(78 + right), StringComparison.Ordinal).Replace("{right}", Snow(right), StringComparison.Ordinal)
            .Replace("{x}", Snow(820 + 5 * textWidth), StringComparison.Ordinal).Replace("{textLength}", Snow(10 * textWidth), StringComparison.Ordinal)
            .Replace("{logo}", GuildAsset("WhiteLogo"), StringComparison.Ordinal);
        r.Http.Response.Headers.CacheControl = "public, max-age=300, s-maxage=300, immutable";
        return Results.Text(svg, "image/svg+xml; charset=utf-8");
    }

    private static async Task<IResult> WidgetPng(GuildRequest r)
    {
        await PublicWidget(r);
        string style = r.Http.Request.Query["style"].ToString();
        if (style is not ("" or "shield" or "banner1" or "banner2" or "banner3" or "banner4"))
            throw new GuildError(400, 0, "Value must be one of ('shield', 'banner1', 'banner2', 'banner3', 'banner4').");
        // fb69198a contains no assets/widget/{style}.png; the TS handler returns this error.
        throw new GuildError(400, 0, "Widget template does not exist.");
    }
}
