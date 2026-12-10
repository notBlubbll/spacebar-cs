// SPDX-License-Identifier: AGPL-3.0-or-later
// Adapted from Spacebar fb69198a src/api/routes/guilds/{templates,#guild_id/templates}.
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    private const string TemplateFields = "SELECT id,code,name,description,usage_count,creator_id,created_at,updated_at,source_guild_id,serialized_source_guild AS snapshot FROM dbo.templates";
    private static readonly HttpClient DiscordTemplates = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 1_048_576 };
    private static void MapTemplates(WebApplication app)
    {
        const string templates = GuildPath + "/templates";
        Map(app, "GET", templates, ListTemplates);
        Map(app, "POST", templates, ChangeTemplate);
        Map(app, "PATCH", templates + "/{code}", ChangeTemplate);
        Map(app, "PUT", templates + "/{code}", ChangeTemplate);
        Map(app, "DELETE", templates + "/{code}", ChangeTemplate);
        Map(app, "GET", "/api/guilds/templates/{code}", UseTemplate);
        Map(app, "POST", "/api/guilds/templates/{code}", UseTemplate);
    }

    private static GuildError UnknownTemplate() => new(404, 10057, "Unknown guild template");
    // discord-oss Template.toJSON(): no id, creator included, is_dirty is computed by the callers
    // (withDirty canonicalizes the stored snapshot against a fresh serialization of the guild).
    private static async Task<GuildRow> TemplateProjection(GuildRequest r, GuildRow row)
    {
        string snapshot = (string)row["snapshot"]!;
        long source = row.Id("source_guild_id");
        row["serialized_source_guild"] = JsonSerializer.Deserialize<JsonElement>(snapshot);
        row.Remove("snapshot");
        row.Remove("id");
        row["creator"] = row["creator_id"] is string creator
            ? await EfAccountReads.User(r.Http, Convert.ToInt64(creator, System.Globalization.CultureInfo.InvariantCulture), false, r.Http.RequestAborted)
            : null;
        row["is_dirty"] = Canonical(await TemplateSnapshot(r, source)) != Canonical(snapshot);
        return row;
    }

    private static string Canonical(string json)
    {
        static JsonNode? Sort(JsonNode? node) => node switch
        {
            JsonObject obj => new JsonObject(obj.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Sort(p.Value)))),
            JsonArray array => new JsonArray(array.Select(Sort).ToArray()),
            _ => node?.DeepClone(),
        };
        return Sort(JsonNode.Parse(json))!.ToJsonString();
    }

    private static async Task<IResult> ListTemplates(GuildRequest r)
    {
        // discord-oss templates.ts: route({ permission: "MANAGE_GUILD" }).
        await r.Authority(r.Guild, GuildPerm.Guild);
        var rows = await r.Db.Rows(TemplateFields + " WHERE source_guild_id=@g ORDER BY id", ("g", r.Guild));
        var projected = new List<GuildRow>();
        foreach (var row in rows) projected.Add(await TemplateProjection(r, row));
        return Results.Json(projected);
    }

    private static async Task<string> TemplateSnapshot(GuildRequest r, long gid)
    {
        var guild = (await r.Db.Rows("""
            SELECT id,name,description,region,verification_level,default_message_notifications,explicit_content_filter,
              preferred_locale,afk_timeout,afk_channel_id,system_channel_id,system_channel_flags,rules_channel_id,icon FROM dbo.guilds WHERE id=@g
            """, ("g", gid))).Single();
        guild["roles"] = (await RoleRows(r, gid)).Where(role => !(bool)role["managed"]!).ToList();
        guild["channels"] = (await r.Db.Rows(ChannelSelect + " WHERE c.guild_id=@g AND c.type IN (0,2,4,5,13,15,16) ORDER BY position,c.id", ("g", gid)));
        return JsonSerializer.Serialize(guild);
    }

    private static async Task<IResult> ChangeTemplate(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Guild);
        bool create = HttpMethods.IsPost(r.Http.Request.Method);
        if (create && (!await Setting(r, "templates_enabled", true) || !await Setting(r, "templates_allowTemplateCreation", true))) throw GuildError.Denied();
        string code = create ? RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", 12) : r.Route("code");
        var key = new (string, object?)[] { ("g", gid), ("code", code) };
        const string where = " WHERE source_guild_id=@g AND code=@code";
        if (!create)
        {
            var old = (await r.Db.Rows(TemplateFields + where, key)).SingleOrDefault() ?? throw UnknownTemplate();
            if (HttpMethods.IsDelete(r.Http.Request.Method))
            {
                await r.Db.Write("DELETE FROM dbo.templates" + where, key);
                return Results.Json(await TemplateProjection(r, old));
            }
        }
        if (HttpMethods.IsPut(r.Http.Request.Method))
            await r.Db.Write("UPDATE dbo.templates SET serialized_source_guild=@snapshot,updated_at=SYSUTCDATETIME()" + where,
                ("snapshot", await TemplateSnapshot(r, gid)), ("g", gid), ("code", code));
        else
        {
            var body = await r.Body();
            Only(body, "name", "description");
            var fields = new Dictionary<string, object?>();
            if (body.TryGetProperty("name", out var name)) fields["name"] = String(name, "name", 1, 100);
            if (body.TryGetProperty("description", out var desc)) fields["description"] = desc.ValueKind == JsonValueKind.Null ? null : String(desc, "description", 0, 120);
            if (create)
            {
                if (!fields.ContainsKey("name")) throw GuildError.Invalid("name");
                if (await r.Db.Scalar("SELECT 1 FROM dbo.templates WITH(UPDLOCK,HOLDLOCK) WHERE source_guild_id=@g", ("g", gid)) != null) throw new GuildError(400, 30031, "Template already exists");
                await r.Db.Write("""
                    INSERT dbo.templates(id,code,name,description,usage_count,creator_id,created_at,updated_at,source_guild_id,serialized_source_guild)
                    VALUES(@id,@code,@n,@d,0,@u,SYSUTCDATETIME(),SYSUTCDATETIME(),@g,@s)
                    """, ("id", r.Next()), ("code", code), ("n", fields["name"]), ("d", fields.GetValueOrDefault("description")), ("u", r.User), ("g", gid), ("s", await TemplateSnapshot(r, gid)));
            }
            else
            {
                await r.Db.Update("templates", fields, "source_guild_id=@g AND code=@code", key);
                await r.Db.Write("UPDATE dbo.templates SET updated_at=SYSUTCDATETIME()" + where, key);
            }
        }
        return Results.Json(await TemplateProjection(r, (await r.Db.Rows(TemplateFields + where, key)).Single()));
    }

    private static async Task<JsonElement> ResolveTemplate(GuildRequest r, string code)
    {
        if (!await Setting(r, "templates_enabled", true)) throw GuildError.Denied();
        if (code.StartsWith("discord:", StringComparison.Ordinal))
        {
            if (!await Setting(r, "templates_allowDiscordTemplates", true)) throw GuildError.Denied();
            string key = code[8..];
            if (key.Length is < 1 or > 128 || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))) throw UnknownTemplate();
            try
            {
                using var response = await DiscordTemplates.GetAsync("https://discord.com/api/v9/guilds/templates/" + key, r.Http.RequestAborted);
                if (response.StatusCode == HttpStatusCode.NotFound) throw UnknownTemplate();
                if (!response.IsSuccessStatusCode) throw new GuildError(502, 0, "Template provider unavailable");
                return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(r.Http.RequestAborted));
            }
            catch (HttpRequestException) { throw new GuildError(502, 0, "Template provider unavailable"); }
            catch (OperationCanceledException) when (!r.Http.RequestAborted.IsCancellationRequested) { throw new GuildError(502, 0, "Template provider timed out"); }
        }
        if (code.StartsWith("external:", StringComparison.Ordinal))
        {
            if (!await Setting(r, "templates_allowRaws", true)) throw GuildError.Denied();
            // The upstream GET returns the literal text, not a fetched URL.
            return JsonSerializer.SerializeToElement(code[9..]);
        }
        var row = (await r.Db.Rows(TemplateFields + " WHERE code=@code", ("code", code))).SingleOrDefault() ?? throw UnknownTemplate();
        return JsonSerializer.SerializeToElement(await TemplateProjection(r, row));
    }

    private static async Task<IResult> UseTemplate(GuildRequest r)
    {
        string code = r.Route("code");
        var template = await ResolveTemplate(r, code);
        if (HttpMethods.IsGet(r.Http.Request.Method)) return Results.Json(template);
        var body = await r.Body();
        Only(body, "name", "icon");
        if (!body.TryGetProperty("name", out var name)) throw GuildError.Invalid("name");
        if (template.ValueKind == JsonValueKind.String) template = JsonSerializer.Deserialize<JsonElement>(template.GetString()!);
        if (template.ValueKind != JsonValueKind.Object || !template.TryGetProperty("serialized_source_guild", out var source) || source.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("serialized_source_guild");
        string? sourceId = template.TryGetProperty("source_guild_id", out var gid) ? gid.ToString() : source.TryGetProperty("id", out var old) ? old.ToString() : null;
        // GuildTemplateCreateSchema: name has minLength 2 (TemplateCreateSchema is the 1..100 one).
        var definition = new JsonObject { ["name"] = String(name, "name", 2, 100) };
        // templates/index.ts enforceNameAutomod({source:"guild_name"}). The native match covers the
        // instance slur policy; the action/log side of applyAutomodMatch is not modelled here.
        if (await NameBlocked(r, definition["name"]!.GetValue<string>()))
            return Results.Json(new
            {
                code = 50035, message = "Invalid Form Body",
                errors = new { name = new { _errors = new[] { new { code = "NAME_NOT_ALLOWED", message = "Choose a different name. This name is not allowed on this instance." } } } }
            }, statusCode: 400);
        if (body.TryGetProperty("icon", out var icon)) definition["icon"] = JsonNode.Parse(icon.GetRawText());
        if (source.TryGetProperty("region", out var region) && region.ValueKind == JsonValueKind.String) definition["region"] = region.GetString();
        var roles = new JsonArray();
        var roleIds = new HashSet<string> { "0" };
        if (source.TryGetProperty("roles", out var sourceRoles) && sourceRoles.ValueKind == JsonValueKind.Array)
        foreach (var role in sourceRoles.EnumerateArray())
        {
            if (role.TryGetProperty("managed", out var managed) && managed.ValueKind == JsonValueKind.True) continue;
            var copy = Pick(role, "id", "name", "permissions", "color", "colors", "hoist", "mentionable", "unicode_emoji", "position");
            if (copy["id"]?.ToString() == sourceId || copy["name"]?.ToString() == "@everyone") copy["id"] = "0";
            if (copy["id"] is JsonValue roleId) roleIds.Add(roleId.ToString());
            roles.Add(copy);
        }
        definition["roles"] = roles;
        var channels = new JsonArray();
        if (source.TryGetProperty("channels", out var sourceChannels) && sourceChannels.ValueKind == JsonValueKind.Array)
        foreach (var ch in sourceChannels.EnumerateArray())
        {
            if (!ch.TryGetProperty("type", out var type) || type.GetInt32() is not (0 or 2 or 4 or 5 or 13 or 15 or 16)) continue;
            var copy = Pick(ch, "id", "type", "name", "position", "parent_id", "topic", "bitrate", "user_limit", "nsfw", "rate_limit_per_user", "default_auto_archive_duration", "flags");
            if (copy["position"] is JsonValue pos && pos.TryGetValue<int>(out var number) && number < 0) copy.Remove("position");
            var acl = new JsonArray();
            if (ch.TryGetProperty("permission_overwrites", out var entries) && entries.ValueKind == JsonValueKind.Array)
            foreach (var entry in entries.EnumerateArray())
            {
                var id = entry.GetProperty("id").ToString();
                if (id == sourceId) id = "0";
                if (entry.GetProperty("type").GetInt32() != 0 || !roleIds.Contains(id)) continue;
                var overwrite = Pick(entry, "type", "allow", "deny"); overwrite["id"] = id; acl.Add(overwrite);
            }
            copy["permission_overwrites"] = acl;
            channels.Add(copy);
        }
        definition["channels"] = channels;
        foreach (string key in new[] { "system_channel_id", "rules_channel_id" })
            if (source.TryGetProperty(key, out var channelId) && channelId.ValueKind != JsonValueKind.Null) definition[key] = channelId.ToString();
        var created = await CreateGuildFrom(r, JsonSerializer.SerializeToElement(definition));
        // discord-oss utility/guildTemplates.ts applyTemplateSettings: the server-wide settings a template
        // carries, which Guild.createGuild leaves at the instance defaults.
        var settings = new Dictionary<string, object?>();
        foreach (string key in new[] { "verification_level", "default_message_notifications", "explicit_content_filter", "afk_timeout", "system_channel_flags" })
            if (source.TryGetProperty(key, out var number) && number.ValueKind == JsonValueKind.Number && number.TryGetInt32(out var value)) settings[key] = value;
        if (source.TryGetProperty("preferred_locale", out var locale) && locale.ValueKind == JsonValueKind.String && locale.GetString() is { Length: > 0 } preferred) settings["preferred_locale"] = preferred;
        if (source.TryGetProperty("description", out var description) && description.ValueKind == JsonValueKind.String && description.GetString() is { Length: > 0 } text) settings["description"] = text;
        if (settings.Count > 0) await r.Db.Update("guilds", settings, "id=@g", ("g", created.Id()));
        // Re-read so the response reflects the applied settings; CreateGuildFrom already emitted the
        // GUILD_MEMBER_ADD / GUILD_CREATE pair, so this projection emits nothing.
        created = await LoadGuild(r, created.Id(), true);
        var hydratedChannels = await VisibleChannels(r, created.Id());
        created["channels"] = hydratedChannels.Where(x => x.Int("type") is not (10 or 11 or 12)).ToList();
        created["threads"] = hydratedChannels.Where(x => x.Int("type") is 10 or 11 or 12).ToList();
        created["members"] = new[] { await MemberRow(r, created.Id(), r.User) };
        if (!code.Contains(':')) await r.Db.Write("UPDATE dbo.templates SET usage_count=COALESCE(usage_count,0)+1 WHERE code=@code", ("code", code));
        return Results.Json(created, statusCode: 201);
    }

    private static async Task<bool> NameBlocked(GuildRequest r, string name)
    {
        if (await r.Db.Scalar("SELECT settings FROM dbo.instance_automod_config WHERE id=1") is not string json || json.Length == 0) return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var slurs = root.TryGetProperty("slurs", out var value) && value.ValueKind == JsonValueKind.Object ? value : default;
            // instanceAutomodMatch only runs the slur matcher when the policy is enabled.
            if (slurs.ValueKind == JsonValueKind.Object && slurs.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False) return false;
            string[] allow = root.TryGetProperty("allowList", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray() : [];
            bool softA = slurs.ValueKind == JsonValueKind.Object && slurs.TryGetProperty("includeSoftA", out var flag) && flag.ValueKind == JsonValueKind.True;
            return InstanceAutomod.MatchesSlur(name, allow, softA);
        }
        catch (JsonException) { return false; }
    }

    private static JsonObject Pick(JsonElement row, params string[] keys)
    {
        if (row.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("template entry");
        var result = new JsonObject();
        foreach (var key in keys)
            if (row.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null) result[key] = JsonNode.Parse(value.GetRawText());
        return result;
    }
}
