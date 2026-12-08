// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    private const string CommandFields = "c.id,c.application_id,c.guild_id,c.type,c.name,c.name_localizations,c.description,c.description_localizations,c.options,c.default_member_permissions,c.dm_permission,c.permissions,c.nsfw,c.integration_types,c.global_popularity_rank,c.contexts,c.version,c.handler";
    private const string CommandScope = "c.application_id=@a AND (c.guild_id=@g OR (c.guild_id IS NULL AND @g IS NULL))";

    // EF twin of SELECT s.locale FROM dbo.users u JOIN dbo.user_settings s ON s.[index]=u.settings_index WHERE u.id=@u.
    // A missing settings row (or a null locale) stays the raw scalar's "en-US" fallback.
    private static async Task<string> Locale(Request r)
    {
        await using var ef = EfApplicationReads.Bound(r.Connection, r.Transaction);
        var locale = await ef.Users.AsNoTracking()
            .Where(u => u.Id == r.User && u.SettingsIndex != null)
            .Join(ef.UserSettings.AsNoTracking(), u => u.SettingsIndex, s => (int?)s.Index, (u, s) => s.Locale)
            .FirstOrDefaultAsync(r.Ct);
        return locale ?? "en-US";
    }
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
        if (guild != null && (app["bot_user_id"] == null || !await EfApplicationReads.BotInGuild(r.Http, app.Id("bot_user_id"), guild.Value, r.Ct))) throw GuildError.NotMember();
        // EF twin of SELECT CommandFields WHERE CommandScope AND (@c IS NULL OR c.id=@c) ORDER BY c.id.
        await using var listed = EfApplicationReads.Bound(r.Connection, r.Transaction);
        var existingQuery = EfApplicationReads.ScopedCommands(listed, app.Id(), guild);
        if (command != null) existingQuery = existingQuery.Where(c => c.Id == command.Value);
        var existing = (await existingQuery.AsNoTracking().OrderBy(c => c.Id).ToListAsync(r.Ct)).Select(EfApplicationReads.CommandRow).ToList();
        if (command != null && existing.Count == 0) throw new GuildError(404, 10063, "Unknown application command");
        var locale = await Locale(r);
        if (r.Method == "GET")
        {
            foreach (var row in existing) ProjectCommand(row, locale);
            return command == null ? Results.Json(existing) : Results.Json(existing.Single());
        }
        if (r.Method == "DELETE")
        {
            // EF twin of DELETE ... WHERE CommandScope AND c.id=@c. A null command id matches no row, same as id = NULL.
            if (command != null)
            {
                await using var removed = EfApplicationReads.Bound(r.Connection, r.Transaction);
                await EfApplicationReads.ScopedCommands(removed, app.Id(), guild).Where(c => c.Id == command.Value).ExecuteDeleteAsync(r.Ct);
            }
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
            // EF twin of SELECT c.id WHERE CommandScope AND c.name=@n AND c.type=@t. Name equality keeps the column collation.
            await using var named = EfApplicationReads.Bound(r.Connection, r.Transaction);
            var found = await EfApplicationReads.ScopedCommands(named, app.Id(), guild)
                .Where(c => c.Name == name && c.Type == type).Select(c => (long?)c.Id).FirstOrDefaultAsync(r.Ct);
            if (command != null && found != null && found.Value != command.Value) throw GuildError.Invalid("This command name is already in use");
            long id = command ?? found ?? r.Next();
            fields["version"] = r.Next();
            if (found == null && command == null)
            {
                fields["id"] = id; fields["application_id"] = app.Id(); fields["guild_id"] = guild;
                // Only columns returned by CommandInput or set above enter the statement.
                // EF twin of the single-row INSERT. permissions is omitted by CommandInput, so it stays NULL
                // (the column's SQL default) rather than an empty string.
                await using var inserted = EfApplicationReads.Bound(r.Connection, r.Transaction);
                inserted.ApplicationCommands.Add(new Data.Entities.ApplicationCommand {
                    Id = id, ApplicationId = app.Id(), GuildId = guild, Name = (string)fields["name"]!,
                    Description = (string)fields["description"]!, Type = (int)fields["type"]!, Handler = (int)fields["handler"]!,
                    DmPermission = (bool)fields["dm_permission"]!, Nsfw = (bool)fields["nsfw"]!, Options = (string)fields["options"]!,
                    GlobalPopularityRank = (int)fields["global_popularity_rank"]!, Version = (long)fields["version"]!,
                    DefaultMemberPermissions = (string?)fields["default_member_permissions"],
                    NameLocalizations = (string?)fields["name_localizations"],
                    DescriptionLocalizations = (string?)fields["description_localizations"],
                    IntegrationTypes = (string?)fields["integration_types"], Contexts = (string?)fields["contexts"]
                });
                await inserted.SaveChangesAsync(r.Ct);
            }
            else
            {
                // EF twin of UPDATE dbo.application_commands SET <CommandInput columns> WHERE id=@id.
                await using var updated = EfApplicationReads.Bound(r.Connection, r.Transaction);
                await updated.ApplicationCommands.Where(c => c.Id == id).ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.Name, (string)fields["name"]!)
                    .SetProperty(c => c.Description, (string)fields["description"]!)
                    .SetProperty(c => c.Type, (int)fields["type"]!)
                    .SetProperty(c => c.Handler, (int)fields["handler"]!)
                    .SetProperty(c => c.DmPermission, (bool)fields["dm_permission"]!)
                    .SetProperty(c => c.Nsfw, (bool)fields["nsfw"]!)
                    .SetProperty(c => c.Options, (string)fields["options"]!)
                    .SetProperty(c => c.GlobalPopularityRank, (int)fields["global_popularity_rank"]!)
                    .SetProperty(c => c.DefaultMemberPermissions, (string?)fields["default_member_permissions"])
                    .SetProperty(c => c.NameLocalizations, (string?)fields["name_localizations"])
                    .SetProperty(c => c.DescriptionLocalizations, (string?)fields["description_localizations"])
                    .SetProperty(c => c.IntegrationTypes, (string?)fields["integration_types"])
                    .SetProperty(c => c.Contexts, (string?)fields["contexts"])
                    .SetProperty(c => c.Version, (long)fields["version"]!), r.Ct);
            }
            kept.Add(id);
            // EF twin of the post-write SELECT CommandFields WHERE c.id=@c. Bound so this transaction's insert/update is visible.
            await using var saved = EfApplicationReads.Bound(r.Connection, r.Transaction);
            var result = EfApplicationReads.CommandRow(await saved.ApplicationCommands.AsNoTracking().SingleAsync(c => c.Id == id, r.Ct));
            output.Add(ProjectCommand(result, locale));
        }
        if (bulk)
            foreach (var previous in existing.Where(e => !kept.Contains(e.Id())))
            {
                await using var dropped = EfApplicationReads.Bound(r.Connection, r.Transaction);
                await dropped.ApplicationCommands.Where(c => c.Id == previous.Id()).ExecuteDeleteAsync(r.Ct);
            }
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
        // EF twin of the guild command index. flags stays a varchar-shaped string (CONVERT(varchar(20),flags));
        // bot_user_id is projected as bot_id. Global commands and this guild's commands, ordered by id.
        await using var ef = EfApplicationReads.Bound(r.Connection, r.Transaction);
        var installed = ef.Applications.AsNoTracking()
            .Join(ef.Members.AsNoTracking().Where(m => m.GuildId == guild), a => a.BotUserId, m => (long?)m.Id, (a, m) => a)
            .Join(ef.Users.AsNoTracking().Where(u => u.Bot), a => a.BotUserId, u => (long?)u.Id, (a, u) => a);
        var appEntities = await installed.OrderBy(a => a.Id).ToListAsync(r.Ct);
        var apps = appEntities.Select(a => EfGuildReads.Row(
            ("id", (object?)a.Id), ("name", (object?)a.Name), ("icon", (object?)a.Icon), ("description", (object?)a.Description),
            ("flags", (object?)a.Flags.ToString(CultureInfo.InvariantCulture)), ("bot_id", (object?)a.BotUserId))).ToList();
        var appIds = appEntities.Select(a => a.Id).ToArray();
        var commands = (await ef.ApplicationCommands.AsNoTracking()
            .Where(c => appIds.Contains(c.ApplicationId) && (c.GuildId == null || c.GuildId == guild))
            .OrderBy(c => c.Id).ToListAsync(r.Ct)).Select(EfApplicationReads.CommandRow).ToList();
        string locale = await Locale(r);
        var projected = commands.Select(c => ProjectCommand(c, locale)).ToArray();
        var stored = await CommandPermissionRows(r, guild, null);
        OverlayIndexedPermissions(projected, stored, r.User);
        OverlayIndexedPermissions(apps, stored, r.User);
        return Results.Json(new { applications = apps, application_commands = projected, version = Snow(r.Next()) });
    }

    // discord-oss src/api/util/handlers/ApplicationCommands.ts commandPermissionsRouter (e9d908f3).
    // Overwrites live in dbo.application_command_permissions (id = command id, or the application id
    // for the application-wide default). The table is created here because Database/*.sql is outside
    // this slice; a formal migration is needs-parent.
    private static async Task EnsureCommandPermissionTable(Request r) => await r.Db.Write("""
        IF OBJECT_ID(N'dbo.application_command_permissions', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.application_command_permissions (
                id bigint NOT NULL,
                guild_id bigint NOT NULL,
                application_id bigint NOT NULL,
                permissions nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
                CONSTRAINT pk_application_command_permissions PRIMARY KEY (id, guild_id),
                CONSTRAINT fk_application_command_permissions_guild FOREIGN KEY (guild_id) REFERENCES dbo.guilds(id) ON DELETE CASCADE,
                CONSTRAINT fk_application_command_permissions_application FOREIGN KEY (application_id) REFERENCES dbo.applications(id) ON DELETE CASCADE,
                CONSTRAINT ck_application_command_permissions_json CHECK (ISJSON(permissions) = 1)
            );
        END
        """);

    private static async Task<List<GuildRow>> CommandPermissionRows(Request r, long guild, long? application)
    {
        await EnsureCommandPermissionTable(r);
        // EF twin of SELECT id, application_id, guild_id, permissions WHERE guild_id=@g AND (@a IS NULL OR application_id=@a) ORDER BY id.
        await using var ef = EfApplicationReads.Bound(r.Connection, r.Transaction);
        var query = ef.ApplicationCommandPermissions.AsNoTracking().Where(p => p.GuildId == guild);
        if (application != null) query = query.Where(p => p.ApplicationId == application.Value);
        return (await query.OrderBy(p => p.Id).ToListAsync(r.Ct)).Select(EfApplicationReads.PermissionRow).ToList();
    }

    private static Dictionary<string, object?> WirePermission(GuildRow row) => new()
    {
        ["id"] = Snow(row.Id()),
        ["application_id"] = Snow(row.Id("application_id")),
        ["guild_id"] = Snow(row.Id("guild_id")),
        ["permissions"] = JsonSerializer.Deserialize<JsonElement>((string)row["permissions"]!),
    };

    // buildCommandIndex indexPermissions: type 1 role, type 2 the viewing user, type 3 channel.
    private static Dictionary<string, object?> IndexPermissions(JsonElement overwrites, long viewer)
    {
        var roles = new Dictionary<string, bool>();
        var channels = new Dictionary<string, bool>();
        bool? user = null;
        if (overwrites.ValueKind == JsonValueKind.Array)
            foreach (var item in overwrites.EnumerateArray())
            {
                int type = item.GetProperty("type").GetInt32();
                string id = item.GetProperty("id").GetString() ?? "";
                bool allowed = item.GetProperty("permission").GetBoolean();
                if (type == 2 && id == Snow(viewer)) user = allowed;
                else if (type == 1) roles[id] = allowed;
                else if (type == 3) channels[id] = allowed;
            }
        var result = new Dictionary<string, object?>();
        if (user != null) result["user"] = user;
        if (roles.Count > 0) result["roles"] = roles;
        if (channels.Count > 0) result["channels"] = channels;
        return result;
    }

    private static void OverlayIndexedPermissions(IEnumerable<GuildRow> rows, IReadOnlyList<GuildRow> stored, long viewer)
    {
        var byTarget = stored.ToDictionary(row => row.Id());
        foreach (var row in rows)
            if (byTarget.TryGetValue(row.Id(), out var hit))
                row["permissions"] = IndexPermissions(JsonSerializer.Deserialize<JsonElement>((string)hit["permissions"]!), viewer);
    }

    private static async Task AssertCanReadCommandPermissions(Request r, long applicationId, long guildId)
    {
        // Member id is the application id: CreateBot provisions the bot user with the application's id.
        await using var member = EfApplicationReads.Bound(r.Connection, r.Transaction);
        if (!await member.Members.AsNoTracking().AnyAsync(m => m.GuildId == guildId && m.Id == applicationId, r.Ct))
            throw UnknownApp();
        if (r.User == applicationId) return;
        await r.Guild.Authority(guildId, GuildPerm.Guild);
    }

    private static async Task AssertCommandPermissionTarget(Request r, long applicationId, long guildId, long commandId)
    {
        if (commandId == applicationId) return;
        // EF twin of SELECT 1 WHERE id=@c AND application_id=@a AND (guild_id IS NULL OR guild_id=@g).
        await using var target = EfApplicationReads.Bound(r.Connection, r.Transaction);
        if (!await target.ApplicationCommands.AsNoTracking().AnyAsync(c => c.Id == commandId && c.ApplicationId == applicationId && (c.GuildId == null || c.GuildId == guildId), r.Ct))
            throw new GuildError(404, 10063, "Unknown application command");
    }

    private static async Task<IResult> CommandPermissionList(Request r)
    {
        long applicationId = r.Id("appId"), guildId = r.Id("guildId");
        await AssertCanReadCommandPermissions(r, applicationId, guildId);
        var rows = await CommandPermissionRows(r, guildId, applicationId);
        return Results.Json(rows.Select(WirePermission).ToArray());
    }

    private static async Task<IResult> CommandPermissionOne(Request r)
    {
        long applicationId = r.Id("appId"), guildId = r.Id("guildId"), commandId = r.Id("commandId");
        if (r.Method == "PUT") return await PutCommandPermissions(r, applicationId, guildId, commandId);
        await AssertCanReadCommandPermissions(r, applicationId, guildId);
        await AssertCommandPermissionTarget(r, applicationId, guildId, commandId);
        var row = (await CommandPermissionRows(r, guildId, applicationId)).FirstOrDefault(item => item.Id() == commandId);
        if (row == null) throw new GuildError(404, 10066, "Unknown application command permissions");
        return Results.Json(WirePermission(row));
    }

    private static async Task<IResult> PutCommandPermissions(Request r, long applicationId, long guildId, long commandId)
    {
        // Upstream checks user_bot before the command exists, so a bot token is 20001 even for an unknown command.
        await using var actor = EfApplicationReads.Bound(r.Connection, r.Transaction);
        if (await actor.Users.AsNoTracking().Where(u => u.Id == r.User).Select(u => (bool?)u.Bot).FirstOrDefaultAsync(r.Ct) is true)
            throw new GuildError(400, 20001, "Bots cannot use this endpoint");
        await AssertCommandPermissionTarget(r, applicationId, guildId, commandId);
        await using var installed = EfApplicationReads.Bound(r.Connection, r.Transaction);
        if (!await installed.Members.AsNoTracking().AnyAsync(m => m.GuildId == guildId && m.Id == applicationId, r.Ct))
            throw UnknownApp();
        await r.Guild.Authority(guildId, GuildPerm.Guild | GuildPerm.Roles);
        var overwrites = await ValidatedOverwrites(r, guildId);
        await EnsureCommandPermissionTable(r);
        string json = JsonSerializer.Serialize(overwrites);
        if (overwrites.Count == 0)
        {
            await using var cleared = EfApplicationReads.Bound(r.Connection, r.Transaction);
            await cleared.ApplicationCommandPermissions.Where(p => p.Id == commandId && p.GuildId == guildId).ExecuteDeleteAsync(r.Ct);
        }
        else
            await r.Db.Write("""
                MERGE dbo.application_command_permissions AS target
                USING (SELECT @id AS id, @g AS guild_id) AS source ON target.id=source.id AND target.guild_id=source.guild_id
                WHEN MATCHED THEN UPDATE SET application_id=@a, permissions=@p
                WHEN NOT MATCHED THEN INSERT (id, guild_id, application_id, permissions) VALUES (@id, @g, @a, @p);
                """, ("id", commandId), ("g", guildId), ("a", applicationId), ("p", json));
        var wire = new Dictionary<string, object?>
        {
            ["id"] = Snow(commandId), ["application_id"] = Snow(applicationId), ["guild_id"] = Snow(guildId),
            ["permissions"] = overwrites,
        };
        r.Committed += () => GatewayEventProducers.ApplicationCommandPermissionsUpdate(
            r.Http.RequestServices.GetRequiredService<SpacebarEvents>(), guildId, wire);
        return Results.Json(wire);
    }

    private static async Task<List<Dictionary<string, object?>>> ValidatedOverwrites(Request r, long guildId)
    {
        var body = await r.Body();
        GuildInput.Only(body, "permissions");
        if (!body.TryGetProperty("permissions", out var list) || list.ValueKind != JsonValueKind.Array)
            throw GuildError.Invalid("permissions");
        if (list.GetArrayLength() > 100)
            throw new GuildError(400, 50035, "Invalid form body: permissions must be 100 or fewer in length.");
        var parsed = new List<(long Id, int Type, bool Allow)>();
        var seen = new HashSet<long>();
        foreach (var item in list.EnumerateArray())
        {
            GuildInput.Only(item, "id", "type", "permission");
            if (!item.TryGetProperty("id", out var idValue) || idValue.ValueKind != JsonValueKind.String || idValue.GetString() is not { Length: > 0 and <= 64 } idText)
                throw GuildError.Invalid("permissions.id");
            long id = GuildInput.Id(idText, "permissions.id");
            if (!item.TryGetProperty("type", out var typeValue)) throw GuildError.Invalid("permissions.type");
            int type = GuildInput.Number(typeValue, "permissions.type", 1, 3);
            if (!item.TryGetProperty("permission", out var allowValue)) throw GuildError.Invalid("permissions.permission");
            if (!seen.Add(id)) throw GuildError.Invalid("permissions");
            parsed.Add((id, type, GuildInput.Bool(allowValue, "permissions.permission")));
        }
        // EF twins of SELECT id FROM dbo.{roles,members,channels} WHERE guild_id=@g AND id IN (...).
        await using var present = EfApplicationReads.Bound(r.Connection, r.Transaction);
        var roles = await IdsOf(present.Roles.AsNoTracking().Where(x => x.GuildId == guildId).Select(x => x.Id), parsed.Where(p => p.Type == 1).Select(p => p.Id), r.Ct);
        var members = await IdsOf(present.Members.AsNoTracking().Where(x => x.GuildId == guildId).Select(x => x.Id), parsed.Where(p => p.Type == 2).Select(p => p.Id), r.Ct);
        var channels = await IdsOf(present.Channels.AsNoTracking().Where(x => x.GuildId == guildId).Select(x => x.Id), parsed.Where(p => p.Type == 3).Select(p => p.Id), r.Ct);
        long allChannels = guildId - 1;
        foreach (var (id, type, _) in parsed)
        {
            bool known = type switch
            {
                1 => id == guildId || roles.Contains(id),
                2 => members.Contains(id),
                _ => id == allChannels || channels.Contains(id),
            };
            if (!known) throw GuildError.Invalid(type == 1 ? "permissions.role" : type == 2 ? "permissions.user" : "permissions.channel");
        }
        return parsed.Select(p => new Dictionary<string, object?>
        {
            ["id"] = Snow(p.Id), ["type"] = p.Type, ["permission"] = p.Allow,
        }).ToList();
    }

    private static async Task<HashSet<long>> IdsOf(IQueryable<long> ids, IEnumerable<long> wanted, CancellationToken ct)
    {
        var list = wanted.Distinct().ToArray();
        if (list.Length == 0) return [];
        var found = await ids.Where(id => list.Contains(id)).ToListAsync(ct);
        return found.ToHashSet();
    }
}
