// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar guild API port; upstream copyright (C) 2023 Spacebar and Spacebar Contributors.
using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    private const string GuildPath = "/api/guilds/{guildId:long}";
    private const string ChannelPath = "/api/channels/{channelId:long}";
    private const string RolePath = GuildPath + "/roles/{roleId:long}";
    private const string MemberPath = GuildPath + "/members/{memberId}";

    public static void MapGuilds(this WebApplication app)
    {
        Map(app, "POST", "/api/guilds", CreateGuild);
        Map(app, "GET", GuildPath, GetGuild);
        Map(app, "PATCH", GuildPath, EditGuild);
        Map(app, "POST", GuildPath + "/delete", DeleteGuild);
        Map(app, "DELETE", GuildPath, DeleteGuild);
        Map(app, "GET", "/api/users/@me/guilds", MyGuilds);
        Map(app, "DELETE", "/api/users/@me/guilds/{guildId:long}", r => RemoveMember(r, r.User));
        Map(app, "GET", "/api/users/@me/guilds/{guildId:long}/settings", MemberSettings);
        Map(app, "PATCH", "/api/users/@me/guilds/{guildId:long}/settings", MemberSettings);
        MapChannels(app);
        MapRoles(app);
        MapMembers(app);
        MapTemplates(app);
        MapGuildExtras(app);
    }

    private static void Map(WebApplication app, string method, string path, Func<GuildRequest, Task<IResult>> handle, bool anonymous = false, bool transactionalGet = false)
    {
        app.MapMethods(path, [method], async (HttpContext context, SpacebarSessions sessions, SpacebarDatabase database,
            SpacebarSnowflake snowflakes, SpacebarEvents events, CancellationToken ct) =>
        {
            long? user = anonymous ? 0L : await sessions.FindUserAsync(context.Request.Headers.Authorization.ToString(), ct);
            if (user == null) return Results.Json(new { code = 0, message = "401: Unauthorized" }, statusCode: 401);
            try
            {
                await using var db = await database.OpenAsync(ct);
                await using var tx = method == "GET" && !transactionalGet ? null : (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                var request = new GuildRequest(context, new GuildStore(db, tx, ct), user.Value, snowflakes);
                var result = await handle(request);
                if (tx != null) await tx.CommitAsync(ct);
                foreach (var (recipient, name, data) in request.Events) events.PublishToUser(recipient, name, data);
                return result;
            }
            catch (GuildError error) { return error.Result; }
            catch (JsonException) { return GuildError.Invalid("JSON").Result; }
            catch (SqlException ex) when (ex.Number is 1205 or 2601 or 2627 or 547)
            {
                return Results.Json(new { code = 0, message = "Conflicting guild operation" }, statusCode: 409);
            }
        });
    }

    private const string GuildFields = """
        g.id,g.name,g.owner_id,g.icon,g.banner,g.splash,g.discovery_splash,g.description,g.features,g.region,
        g.afk_channel_id,g.afk_timeout,g.verification_level,g.default_message_notifications,g.explicit_content_filter,
        g.system_channel_id,g.system_channel_flags,g.rules_channel_id,g.public_updates_channel_id,g.preferred_locale,
        g.max_members,g.max_presences,g.max_video_channel_users,g.member_count,g.large,g.mfa_level,g.premium_tier,
        g.premium_subscription_count,g.premium_progress_bar_enabled,g.nsfw_level,g.widget_channel_id,g.widget_enabled,g.welcome_screen
        """;

    private static async Task<GuildRow> LoadGuild(GuildRequest r, long guildId, bool related = false)
    {
        var guild = (await r.Db.Rows($"SELECT {GuildFields},m.joined_at FROM dbo.guilds g JOIN dbo.members m ON m.guild_id=g.id AND m.id=@u WHERE g.id=@g",
            ("g", guildId), ("u", r.User))).FirstOrDefault() ?? throw GuildError.Guild();
        if (related)
        {
            guild["roles"] = await RoleRows(r, guildId);
            guild["emojis"] = await r.Db.Rows("SELECT id,name,animated,available,managed,require_colons,roles FROM dbo.emojis WHERE guild_id=@g", ("g", guildId));
            var stickers = await r.Db.Rows("SELECT id,name,description,available,tags AS sticker_tags,pack_id,guild_id,type,format_type FROM dbo.stickers WHERE guild_id=@g", ("g", guildId));
            foreach (var sticker in stickers) { sticker["tags"] = sticker["sticker_tags"]; sticker.Remove("sticker_tags"); }
            guild["stickers"] = stickers;
        }
        return guild;
    }

    private static async Task<IResult> GetGuild(GuildRequest r) => Results.Json(await LoadGuild(r, r.Guild, true));

    private static async Task<IResult> MyGuilds(GuildRequest r)
    {
        var query = r.Http.Request.Query;
        long after = query.ContainsKey("after") ? Id(query["after"].ToString(), "after") : 0;
        long before = query.ContainsKey("before") ? Id(query["before"].ToString(), "before") : long.MaxValue;
        int limit = query.ContainsKey("limit") ? QueryLimit(r, 200) : int.MaxValue;
        var guilds = await r.Db.Rows($"SELECT TOP (@limit) {GuildFields},m.joined_at FROM dbo.members m JOIN dbo.guilds g ON g.id=m.guild_id WHERE m.id=@u AND g.id>@after AND g.id<@before ORDER BY g.id",
            ("limit", limit), ("u", r.User), ("after", after), ("before", before));
        foreach (var guild in guilds)
        {
            var auth = await r.Authority(guild.Id());
            guild["owner"] = auth.Owner;
            guild["permissions"] = auth.Bits.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (string.Equals(query["with_counts"], "true", StringComparison.OrdinalIgnoreCase)) guild["approximate_member_count"] = guild["member_count"];
        }
        return Results.Json(guilds);
    }

    private static async Task<IResult> CreateGuild(GuildRequest r) => Results.Json(await CreateGuildFrom(r, await r.Body()), statusCode: 201);

    private static async Task<GuildRow> CreateGuildFrom(GuildRequest r, JsonElement body)
    {
        if (!await r.HasRight(1UL << 14)) throw GuildError.Denied();
        Only(body, "name", "icon", "region", "channels", "roles", "system_channel_id", "rules_channel_id");
        if (body.TryGetProperty("icon", out var icon) && icon.ValueKind != JsonValueKind.Null) throw GuildError.Invalid("icon upload");
        long gid = r.Next();
        string name = body.TryGetProperty("name", out var n) ? String(n, "name", 1, 100) : "Spacebar";
        string region = body.TryGetProperty("region", out var reg) ? String(reg, "region", 1, 100) : await Setting(r, "regions_default", "spacebar");
        var configuredFeatures = r.Http.RequestServices.GetRequiredService<IConfiguration>().GetSection("Spacebar:guild:defaultFeatures");
        var defaultFeatures = configuredFeatures.Exists() ? configuredFeatures.Get<string[]>()! :
            (await r.Db.Rows("SELECT [value] FROM dbo.config WHERE [key] LIKE 'guild[_]defaultFeatures[_]%' ORDER BY [key]"))
                .Select(x => JsonSerializer.Deserialize<string>((string)x["value"]!)).ToArray();
        await CheckGuildLimit(r);
        await r.Db.Write("""
            INSERT dbo.guilds (id,name,owner_id,region,member_count,presence_count,mfa_level,preferred_locale,premium_subscription_count,premium_tier,
              system_channel_flags,nsfw_level,verification_level,welcome_screen,channel_ordering,afk_timeout,default_message_notifications,explicit_content_filter,
              features,max_members,max_presences,max_video_channel_users,large,unavailable,widget_enabled,nsfw,premium_progress_bar_enabled,discovery_weight,discovery_excluded)
            VALUES (@g,@n,@u,@region,0,0,0,'en-US',0,0,4,0,0,N'{"enabled":false,"description":"","welcome_channels":[]}',N'[]',@afk,@notifications,@filter,@features,@members,@presences,@video,0,0,1,0,0,0,0);
            INSERT dbo.roles(id,guild_id,name,color,colors,position,hoist,managed,mentionable,permissions,flags)
            VALUES(@g,@g,'@everyone',0,N'{"primary_color":0}',0,0,0,0,'2251804225',0);
            """, ("g", gid), ("n", name), ("u", r.User), ("region", region), ("features", JsonSerializer.Serialize(defaultFeatures)),
            ("afk", await Setting(r, "defaults_guild_afkTimeout", 300)), ("notifications", await Setting(r, "defaults_guild_defaultMessageNotifications", 1)),
            ("filter", await Setting(r, "defaults_guild_explicitContentFilter", 0)), ("members", await Setting(r, "limits_guild_maxMembers", 25000000)),
            ("presences", await Setting(r, "defaults_guild_maxPresences", 250000)), ("video", await Setting(r, "defaults_guild_maxVideoChannelUsers", 200)));
        await AddMember(r, gid);
        var roleAliases = new Dictionary<string, long> { ["0"] = gid };
        if (body.TryGetProperty("roles", out var roles)) await CreateInitialRoles(r, gid, roles, roleAliases);
        var channels = body.TryGetProperty("channels", out var list) ? list : JsonSerializer.SerializeToElement(Array.Empty<object>());
        if (channels.ValueKind != JsonValueKind.Array || channels.GetArrayLength() > 65535) throw GuildError.Invalid("channels");
        if (channels.GetArrayLength() == 0) channels = JsonSerializer.SerializeToElement(new[] { new { type = 0, name = "general" } });
        var aliases = new Dictionary<string, long>();
        var definitions = new List<(long id, JsonObject body)>();
        foreach (var item in channels.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("channels");
            long id = r.Next();
            if (item.TryGetProperty("id", out var alias) && !aliases.TryAdd(Alias(alias), id)) throw GuildError.Invalid("channels.id");
            var channel = JsonNode.Parse(item.GetRawText())!.AsObject();
            channel.Remove("id");
            definitions.Add((id, channel));
        }
        foreach (var (id, channel) in definitions.OrderBy(p => p.body["parent_id"] != null))
        {
            if (channel["parent_id"] is JsonValue parent)
                channel["parent_id"] = Snow(aliases.TryGetValue(parent.ToString(), out var mapped) ? mapped : throw GuildError.Invalid("parent_id"));
            if (channel["permission_overwrites"] is JsonArray acl)
                foreach (var entry in acl.OfType<JsonObject>())
                    if (entry["type"]?.ToString() == "0" && entry["id"] is JsonValue role && roleAliases.TryGetValue(role.ToString(), out long mappedRole)) entry["id"] = Snow(mappedRole);
            await InsertChannel(r, gid, id, JsonSerializer.SerializeToElement(channel), GuildPerm.All);
        }
        var links = new Dictionary<string, object?>();
        foreach (var key in new[] { "system_channel_id", "rules_channel_id" })
            if (body.TryGetProperty(key, out var source) && source.ValueKind != JsonValueKind.Null)
                links[key] = aliases.TryGetValue(Alias(source), out var target) ? target : throw GuildError.Invalid(key);
        await r.Db.Update("guilds", links, "id=@g", ("g", gid));
        if (await Setting(r, "guild_autoJoin_enabled", true) && !r.Http.RequestServices.GetRequiredService<IConfiguration>().GetSection("Spacebar:guild:autoJoin:guilds").Exists())
            await r.Db.Write("IF NOT EXISTS(SELECT 1 FROM dbo.config WITH (UPDLOCK,HOLDLOCK) WHERE [key] LIKE 'guild[_]autoJoin[_]guilds[_]%') INSERT dbo.config([key],[value]) VALUES ('guild_autoJoin_guilds_0',@v)", ("v", JsonSerializer.Serialize(Snow(gid))));
        return await JoinedGuild(r, gid);
    }

    private static string Alias(JsonElement value) => value.ValueKind is JsonValueKind.String or JsonValueKind.Number && value.ToString().Length is > 0 and < 32
        ? value.ToString() : throw GuildError.Invalid("id");

    private static async Task<IResult> EditGuild(GuildRequest r)
    {
        var gid = r.Guild;
        await r.Authority(gid, GuildPerm.Guild);
        var body = await r.Body();
        var fields = new Dictionary<string, object?>();
        Only(body, "name", "region", "description", "features", "afk_timeout", "verification_level", "default_message_notifications", "explicit_content_filter", "system_channel_flags",
            "premium_progress_bar_enabled", "preferred_locale", "system_channel_id", "rules_channel_id", "public_updates_channel_id", "afk_channel_id", "icon", "banner", "splash", "discovery_splash");
        foreach (var p in body.EnumerateObject())
        {
            var v = p.Value;
            switch (p.Name)
            {
                case "icon": case "banner": case "splash": case "discovery_splash":
                    if (v.ValueKind != JsonValueKind.Null) throw GuildError.Invalid(p.Name + " upload");
                    fields[p.Name] = null; break;
                case "features":
                    if (v.ValueKind != JsonValueKind.Array) throw GuildError.Invalid(p.Name);
                    var features = v.EnumerateArray().Select(x => String(x, p.Name, 1, 100)).ToHashSet(StringComparer.Ordinal);
                    var current = JsonSerializer.Deserialize<HashSet<string>>((string)(await r.Db.Scalar("SELECT features FROM dbo.guilds WHERE id=@g", ("g", gid)))!)!;
                    current.SymmetricExceptWith(features);
                    if (current.Any(f => f is not ("COMMUNITY" or "DISCOVERABLE" or "INVITES_DISABLED"))) throw GuildError.Invalid("immutable guild feature");
                    fields[p.Name] = JsonSerializer.Serialize(features); break;
                case "system_channel_id": case "rules_channel_id": case "public_updates_channel_id": case "afk_channel_id":
                    long? channel = v.ValueKind == JsonValueKind.Null ? null : Id(v, p.Name);
                    if (channel == 1 && p.Name is "rules_channel_id" or "public_updates_channel_id")
                    {
                        channel = r.Next();
                        bool rules = p.Name == "rules_channel_id";
                        var definition = new { name = rules ? "rules" : "moderator-only", type = 0,
                            permission_overwrites = new[] { new GuildOverwrite(Snow(gid), 0, "0", rules ? "2048" : "1024") } };
                        await InsertChannel(r, gid, channel.Value, JsonSerializer.SerializeToElement(definition), GuildPerm.All);
                        await EmitChannel(r, gid, channel.Value, "CHANNEL_CREATE");
                    }
                    if (channel != null && await r.Db.Scalar("SELECT 1 FROM dbo.channels WHERE id=@c AND guild_id=@g", ("g", gid), ("c", channel)) == null) throw GuildError.Invalid(p.Name);
                    fields[p.Name] = channel; break;
                case "description": fields[p.Name] = v.ValueKind == JsonValueKind.Null ? null : String(v, p.Name, 0, 300); break;
                case "name": case "region": case "preferred_locale": fields[p.Name] = String(v, p.Name, 1, 100); break;
                case "premium_progress_bar_enabled": fields[p.Name] = Bool(v, p.Name); break;
                default:
                    int max = p.Name switch { "verification_level" => 4, "explicit_content_filter" => 2, "default_message_notifications" => 1, _ => int.MaxValue };
                    fields[p.Name] = Number(v, p.Name, 0, max); break;
            }
        }
        await r.Db.Update("guilds", fields, "id=@g", ("g", gid));
        var guild = await LoadGuild(r, gid, true);
        guild.Remove("joined_at");
        r.Emit(await r.Audience(gid), "GUILD_UPDATE", guild);
        return Results.Json(guild);
    }

    private static async Task<IResult> DeleteGuild(GuildRequest r)
    {
        var gid = r.Guild;
        if (!(await r.Authority(gid)).Owner) throw GuildError.Denied();
        var audience = await r.Audience(gid);
        await r.Db.Write("DELETE FROM dbo.guilds WHERE id=@g", ("g", gid));
        r.Emit(audience, "GUILD_DELETE", new { id = Snow(gid) });
        return Results.NoContent();
    }
}
