// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Text.Json;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    private const string CommandFields = "c.id,c.application_id,c.guild_id,c.type,c.name,c.name_localizations,c.description,c.description_localizations,c.options,c.default_member_permissions,c.dm_permission,c.permissions,c.nsfw,c.integration_types,c.global_popularity_rank,c.contexts,c.version,c.handler";
    private const string CommandScope = "c.application_id=@a AND (c.guild_id=@g OR (c.guild_id IS NULL AND @g IS NULL))";

    private static async Task<string> Locale(Request r) => await r.Db.Scalar("SELECT s.locale FROM dbo.users u JOIN dbo.user_settings s ON s.[index]=u.settings_index WHERE u.id=@u", ("u", r.User)) as string ?? "en-US";
    private static GuildRow ProjectCommand(GuildRow row, string locale)
    {
        ParseColumns(row, "name_localizations", "description_localizations", "options", "integration_types", "contexts", "permissions");
        row["version"] = Snow(row.Id("version"));
        foreach (string field in new[] { "name", "description" })
            row[field + "_localized"] = row[field + "_localizations"] is JsonElement { ValueKind: JsonValueKind.Object } values &&
                values.TryGetProperty(locale, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : row[field];
        if (row.Int("type") != 1) row.Remove("options");
        return row;
    }

    private static async Task<IResult> Commands(Request r)
    {
        var app = await AuthorizedApp(r);
        long? guild = r.OptionalId("guildId"), command = r.OptionalId("commandId");
        if (guild != null && (app["bot_user_id"] == null || await r.Db.Scalar("SELECT 1 FROM dbo.members WHERE id=@bot AND guild_id=@g", ("bot", app["bot_user_id"]), ("g", guild)) == null)) throw GuildError.NotMember();
        var args = new (string, object?)[] { ("a", app.Id()), ("g", guild), ("c", command) };
        var existing = await r.Db.Rows($"SELECT {CommandFields} FROM dbo.application_commands c WHERE {CommandScope} AND (@c IS NULL OR c.id=@c) ORDER BY c.id", args);
        if (command != null && existing.Count == 0) throw new GuildError(404, 10063, "Unknown application command");
        var locale = await Locale(r);
        if (r.Method == "GET")
        {
            foreach (var row in existing) ProjectCommand(row, locale);
            return command == null ? Results.Json(existing) : Results.Json(existing.Single());
        }
        if (r.Method == "DELETE")
        {
            await r.Db.Write($"DELETE c FROM dbo.application_commands c WHERE {CommandScope} AND c.id=@c", args);
            return Results.NoContent();
        }
        var bulk = r.Method == "PUT";
        var body = await r.Guild.Body(bulk ? JsonValueKind.Array : JsonValueKind.Object);
        if (bulk && body.GetArrayLength() > 200) throw GuildError.Invalid("Too many commands");
        var maxName = await r.Setting("limits_application_commandLimits_maxNameLength", 32);
        var unique = new HashSet<(int, string)>();
        var kept = new HashSet<long>();
        var output = new List<GuildRow>();
        foreach (var item in bulk ? body.EnumerateArray().ToArray() : new[] { body })
        {
            var fields = CommandInput(item, maxName);
            string name = (string)fields["name"]!;
            int type = (int)fields["type"]!;
            if (!unique.Add((type, name))) throw GuildError.Invalid("Duplicate command name and type");
            var found = await r.Db.Scalar($"SELECT c.id FROM dbo.application_commands c WHERE {CommandScope} AND c.name=@n AND c.type=@t", ("a", app.Id()), ("g", guild), ("n", name), ("t", type));
            if (command != null && found != null && Convert.ToInt64(found) != command.Value) throw GuildError.Invalid("This command name is already in use");
            long id = command ?? (long?)found ?? r.Next();
            fields["version"] = r.Next();
            if (found == null && command == null)
            {
                fields["id"] = id; fields["application_id"] = app.Id(); fields["guild_id"] = guild;
                // Only columns returned by CommandInput or set above enter the statement.
                await r.Db.Write($"INSERT INTO dbo.application_commands ({string.Join(',', fields.Keys.Select(k => "[" + k + "]"))}) VALUES ({string.Join(',', fields.Keys.Select(k => "@" + k))})", fields.Select(p => (p.Key, p.Value)).ToArray());
            }
            else await r.Db.Update("application_commands", fields, "id=@id", ("id", id));
            kept.Add(id);
            var result = (await r.Db.Rows($"SELECT {CommandFields} FROM dbo.application_commands c WHERE c.id=@c", ("c", id))).Single();
            output.Add(ProjectCommand(result, locale));
        }
        if (bulk)
            foreach (var previous in existing.Where(e => !kept.Contains(e.Id())))
                await r.Db.Write("DELETE FROM dbo.application_commands WHERE id=@id", ("id", previous.Id()));
        return bulk ? Results.Json(output) : Results.Json(output.Single());
    }

    private static Dictionary<string, object?> CommandInput(JsonElement item, int maxName)
    {
        GuildInput.Only(item, "name", "description", "type", "handler", "dm_permission", "nsfw", "default_member_permissions", "name_localizations", "description_localizations", "options", "integration_types", "contexts");
        var fields = new Dictionary<string, object?> {
            ["name"] = Name(item, "name", maxName), ["description"] = "", ["type"] = 1, ["handler"] = 0,
            ["dm_permission"] = true, ["nsfw"] = false, ["options"] = "[]", ["global_popularity_rank"] = 1,
            ["default_member_permissions"] = null, ["name_localizations"] = null, ["description_localizations"] = null,
            ["integration_types"] = null, ["contexts"] = null
        };
        foreach (var prop in item.EnumerateObject())
        {
            var key = prop.Name;
            var value = prop.Value;
            switch (key)
            {
                case "name": break;
                case "description": fields[key] = GuildInput.String(value, key, 0, 100).Trim(); break;
                case "type": fields[key] = GuildInput.Number(value, key, 1, 4); break;
                case "handler": fields[key] = GuildInput.Number(value, key, 0, 3); break;
                case "dm_permission": case "nsfw": fields[key] = GuildInput.Bool(value, key); break;
                case "default_member_permissions":
                    if (value.ValueKind != JsonValueKind.Null) fields[key] = GuildInput.Bits(value, key).ToString(CultureInfo.InvariantCulture);
                    break;
                case "name_localizations": case "description_localizations":
                    if (value.ValueKind == JsonValueKind.Null) break;
                    if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Any(p => p.Name.Length > 32 || p.Value.ValueKind != JsonValueKind.String || p.Value.GetString()!.Length > (key == "name_localizations" ? maxName : 100))) throw GuildError.Invalid(key);
                    fields[key] = value.GetRawText(); break;
                case "options":
                    ValidateOptions(value, maxName);
                    fields[key] = value.GetRawText(); break;
                case "contexts": case "integration_types":
                    if (value.ValueKind == JsonValueKind.Null) break;
                    if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 3) throw GuildError.Invalid(key);
                    foreach (var n in value.EnumerateArray()) GuildInput.Number(n, key, 0, key == "contexts" ? 2 : 1);
                    fields[key] = value.GetRawText(); break;
            }
        }
        return fields;
    }
    private static void ValidateOptions(JsonElement options, int maxName, int depth = 0)
    {
        if (options.ValueKind != JsonValueKind.Array || options.GetArrayLength() > 25 || depth > 2) throw GuildError.Invalid("options");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in options.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !names.Add(Name(item, "name", maxName)) || !item.TryGetProperty("type", out var type)) throw GuildError.Invalid("options");
            var kind = GuildInput.Number(type, "option.type", 1, 11);
            RequiredText(item, "description", 1, 100);
            if (item.TryGetProperty("options", out var sub))
            {
                if (kind is not (1 or 2)) throw GuildError.Invalid("options");
                ValidateOptions(sub, maxName, depth + 1);
            }
        }
    }

    private static async Task<IResult> CommandIndex(Request r)
    {
        long guild = r.Id("guildId");
        await r.Guild.Authority(guild);
        var apps = await r.Db.Rows("""
            SELECT a.id,a.name,a.icon,a.description,CONVERT(varchar(20),a.flags) AS flags,a.bot_user_id AS bot_id
            FROM dbo.applications a JOIN dbo.members m ON m.id=a.bot_user_id JOIN dbo.users u ON u.id=m.id
            WHERE m.guild_id=@g AND u.bot=1 ORDER BY a.id
            """, ("g", guild));
        var commands = await r.Db.Rows($"""
            SELECT {CommandFields} FROM dbo.application_commands c JOIN dbo.applications a ON a.id=c.application_id
            JOIN dbo.members m ON m.id=a.bot_user_id JOIN dbo.users u ON u.id=m.id
            WHERE m.guild_id=@g AND u.bot=1 AND (c.guild_id IS NULL OR c.guild_id=@g) ORDER BY c.id
            """, ("g", guild));
        string locale = await Locale(r);
        return Results.Json(new { applications = apps, application_commands = commands.Select(c => ProjectCommand(c, locale)).ToArray(), version = Snow(r.Next()) });
    }
}
