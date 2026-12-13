// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord API docs: resources/directory-entry
// (pages/resources/directory-entry.mdx, discord-userdoccers master;
// https://docs.discord.food/resources/directory-entry).
//
// Merged from the old Docs/DirectoryEntryDocGaps staging layer. The canary-client routes for
// this page already existed as stubs in MissingClientRoutes / GuildExtras (an empty guild list,
// guild-shaped entries, no create/modify semantics); the handlers here serve the documented
// directory-entry shapes instead. There is no native directory-entry table, so entries are
// stored as JSON documents in dbo.config under "directory-entry:{channel_id}:{entity_id}" (the
// key/value store other client surfaces already use). Entities are projected from dbo.guilds
// and dbo.guild_scheduled_events.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{
    // Directory Entry Type (docs): 0 GUILD, 1 GUILD_SCHEDULED_EVENT.
    private const int DirectoryGuildEntry = 0, DirectoryEventEntry = 1;
    // Directory Category (docs): 0 UNCATEGORIZED, 1 SCHOOL_CLUB, 2 CLASS, 3 STUDY_SOCIAL, 5 MISC.
    // 4 (SUBJECT_MAJOR) is struck from the documentation.
    private static readonly int[] DirectoryCategories = [0, 1, 2, 3, 5];

    private static readonly string[] DirectoryJsonColumns = ["features", "entity_metadata", "recurrence_rule"];

    private static JsonElement DirectoryEmpty { get; } = JsonSerializer.SerializeToElement(new { });

    // ---- request plumbing -------------------------------------------------------------------

    // Entry point for the GET /channels/{channel.id}/directory-entries route owned by GuildExtras:
    // it reuses this connection/session instead of registering the path twice.
    internal static Task<IResult> DirectoryEntriesListing(HttpContext http, SqlConnection db, long user) =>
        DirectoryRun(http, db, user, DirectoryList);

    private static async Task<IResult> DirectoryRun(HttpContext http, SqlConnection db, long user, Func<Ctx, Task<IResult>> handler)
    {
        try { return await handler(new Ctx(http, db, user)); }
        catch (MissingError error) { return Results.Json(new { code = error.Code, message = error.Message }, statusCode: error.Status); }
        catch (JsonException) { return Results.Json(new { code = 50035, message = "Invalid JSON body" }, statusCode: 400); }
        catch (SqlException error) when (error.Number is 2601 or 2627)
        {
            return Results.Json(new { code = 50035, message = "Directory entry already exists" }, statusCode: 400);
        }
    }

    private static async Task<List<Dictionary<string, object?>>> DirectoryRows(Ctx c, string sql, params (string, object?)[] args) =>
        await c.Rows(sql, reader => AccountSql.Row(reader, DirectoryJsonColumns), args);

    private static string? DirectoryQuery(Ctx c, string name) =>
        c.Http.Request.Query.TryGetValue(name, out var value) ? value.ToString() : null;

    private static long DirectoryRouteId(Ctx c, string name) => c.RouteId(name);

    // ---- entry storage (dbo.config documents) ----------------------------------------------

    private sealed record DirectoryEntryRecord(int Type, int? Category, string? Description, long AuthorId, string CreatedAt);

    private static string DirectoryKey(long channel, long entity) =>
        $"directory-entry:{channel.ToString(CultureInfo.InvariantCulture)}:{entity.ToString(CultureInfo.InvariantCulture)}";

    private static string DirectoryPrefix(long channel) => $"directory-entry:{channel.ToString(CultureInfo.InvariantCulture)}:";

    private static DirectoryEntryRecord? DirectoryParse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            if (JsonNode.Parse(raw) is not JsonObject node) return null;
            int type = node["type"] is JsonValue typeValue && typeValue.TryGetValue<int>(out var parsedType) ? parsedType : DirectoryGuildEntry;
            int? category = node["primary_category_id"] is JsonValue categoryValue && categoryValue.TryGetValue<int>(out var parsedCategory) ? parsedCategory : null;
            string? description = node["description"] is JsonValue descriptionValue && descriptionValue.TryGetValue<string>(out var parsedDescription) ? parsedDescription : null;
            long author = long.TryParse(node["author_id"]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedAuthor) ? parsedAuthor : 0;
            string created = node["created_at"]?.ToString() ?? DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            return new DirectoryEntryRecord(type, category, description, author, created);
        }
        catch (JsonException) { return null; }
    }

    private static async Task<List<(long Entity, DirectoryEntryRecord Entry)>> DirectoryEntries(Ctx c, long channel)
    {
        long? channelGuild = await c.Scalar("SELECT guild_id FROM dbo.channels WHERE id=@c", ("c", channel)) is long g ? g : null;
        string prefix = DirectoryPrefix(channel);
        var rows = await DirectoryRows(c, "SELECT [key],[value] FROM dbo.config WHERE [key] LIKE @p", ("p", prefix + "%"));
        var result = new List<(long, DirectoryEntryRecord)>();
        foreach (var row in rows)
        {
            string key = row["key"] as string ?? "";
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (!long.TryParse(key[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out long entity)) continue;
            if (DirectoryParse(row["value"] as string) is DirectoryEntryRecord entry) result.Add((entity, entry));
        }
        // A guild directory always lists its own guild even before an explicit entry exists.
        if (channelGuild is long own && result.All(pair => pair.Item1 != own))
            result.Add((own, new DirectoryEntryRecord(DirectoryGuildEntry, null, null, c.User,
                DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture))));
        return result;
    }

    private static async Task<List<(long Channel, long Entity, DirectoryEntryRecord Entry)>> DirectoryAllEntries(Ctx c)
    {
        const string prefix = "directory-entry:";
        var rows = await DirectoryRows(c, "SELECT [key],[value] FROM dbo.config WHERE [key] LIKE @p", ("p", prefix + "%"));
        var result = new List<(long, long, DirectoryEntryRecord)>();
        foreach (var row in rows)
        {
            string[] parts = (row["key"] as string ?? "").Split(':');
            if (parts.Length != 3 || parts[0] != "directory-entry") continue;
            if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long channel)) continue;
            if (!long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out long entity)) continue;
            if (DirectoryParse(row["value"] as string) is DirectoryEntryRecord entry) result.Add((channel, entity, entry));
        }
        return result;
    }

    private static async Task<DirectoryEntryRecord?> DirectoryFindEntry(Ctx c, long channel, long entity)
    {
        var raw = await c.Scalar("SELECT [value] FROM dbo.config WHERE [key]=@k", ("k", DirectoryKey(channel, entity)));
        return DirectoryParse(raw as string);
    }

    private static async Task DirectorySave(Ctx c, long channel, long entity, DirectoryEntryRecord entry)
    {
        string json = new JsonObject
        {
            ["type"] = entry.Type,
            ["primary_category_id"] = entry.Category,
            ["description"] = entry.Description,
            ["author_id"] = entry.AuthorId.ToString(CultureInfo.InvariantCulture),
            ["created_at"] = entry.CreatedAt
        }.ToJsonString();
        await c.Execute("""
            UPDATE dbo.config SET [value]=@v WHERE [key]=@k;
            IF @@ROWCOUNT=0 INSERT dbo.config([key],[value]) VALUES(@k,@v);
            """, ("k", DirectoryKey(channel, entity)), ("v", json));
    }

    private static async Task DirectoryRemove(Ctx c, long channel, long entity) =>
        await c.Execute("DELETE dbo.config WHERE [key]=@k", ("k", DirectoryKey(channel, entity)));

    // ---- access ----------------------------------------------------------------------------

    private sealed record DirectoryChannel(long Id, long? Guild);

    private static async Task<DirectoryChannel> DirectoryRequireChannel(Ctx c)
    {
        var channel = await RequireChannel(c, c.RouteId("id"));
        return new DirectoryChannel(channel.Id, channel.Guild);
    }

    private static async Task<long?> DirectoryEntityGuild(Ctx c, int type, long entity)
    {
        if (type == DirectoryGuildEntry)
            return await c.Scalar("SELECT id FROM dbo.guilds WHERE id=@e", ("e", entity)) is null ? null : entity;
        var owner = await c.Scalar("SELECT guild_id FROM dbo.guild_scheduled_events WHERE id=@e", ("e", entity));
        return owner is null ? null : Convert.ToInt64(owner, CultureInfo.InvariantCulture);
    }

    private static async Task<long> DirectoryRequireEntity(Ctx c, int type, long entity)
    {
        if (await DirectoryEntityGuild(c, type, entity) is long owner) return owner;
        if (type == DirectoryGuildEntry) throw new MissingError(404, 10004, "Unknown Guild");
        throw new MissingError(404, 10070, "Unknown Guild Scheduled Event");
    }

    private static async Task DirectoryRequireManage(Ctx c, long guildId)
    {
        var store = new GuildStore(c.Db, null, c.Ct);
        var authority = await ChannelAccess.GuildAsync(store, c.User, guildId) ?? throw new MissingError(403, 50001, "Missing Access");
        if ((authority.Bits & GuildPerm.Guild) == 0) throw new MissingError(403, 50013, "Missing Permissions");
    }

    // ---- projection ------------------------------------------------------------------------

    private static JsonNode? DirectoryVal(object? value) => value is null ? null : JsonSerializer.SerializeToNode(value);

    private static JsonNode? DirectoryNode(object? value) => value switch
    {
        null => null,
        JsonElement element => element.ValueKind == JsonValueKind.Null ? null : JsonNode.Parse(element.GetRawText()),
        string text => string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text),
        _ => JsonSerializer.SerializeToNode(value)
    };

    private static string? DirectoryIso(object? value) => value switch
    {
        DateTimeOffset offset => offset.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        DateTime time => DateTime.SpecifyKind(time, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture),
        _ => null
    };

    private static JsonObject DirectoryGuildJson(Dictionary<string, object?> row) => new()
    {
        ["id"] = DirectoryVal(row["id"]),
        ["name"] = DirectoryVal(row["name"]),
        ["icon"] = DirectoryVal(row["icon"]),
        ["banner"] = DirectoryVal(row["banner"]),
        ["splash"] = DirectoryVal(row["splash"]),
        ["description"] = DirectoryVal(row["description"]),
        ["features"] = DirectoryNode(row["features"]) ?? new JsonArray(),
        ["verification_level"] = DirectoryVal(row["verification_level"]),
        ["vanity_url_code"] = DirectoryVal(row["vanity_url_code"]),
        ["premium_subscription_count"] = DirectoryVal(row["premium_subscription_count"]),
        ["premium_tier"] = DirectoryVal(row["premium_tier"]),
        ["nsfw"] = DirectoryVal(row["nsfw"]),
        ["nsfw_level"] = DirectoryVal(row["nsfw_level"]),
        ["member_count"] = DirectoryVal(row["member_count"]),
        ["presence_count"] = DirectoryVal(row["presence_count"]),
        ["primary_category_id"] = DirectoryVal(row["primary_category_id"]),
        // docs: Directory Guild Structure adds this to the partial guild object.
        ["featurable_in_directory"] = row["discovery_excluded"] is not bool excluded || !excluded
    };

    private static async Task<JsonObject?> DirectoryGuild(Ctx c, long guildId)
    {
        var rows = await DirectoryRows(c, """
            SELECT id,name,icon,banner,splash,description,features,verification_level,vanity_url_code,
              premium_subscription_count,premium_tier,nsfw,nsfw_level,member_count,presence_count,
              primary_category_id,discovery_excluded
            FROM dbo.guilds WHERE id=@g
            """, ("g", guildId));
        return rows.SingleOrDefault() is { } row ? DirectoryGuildJson(row) : null;
    }

    private static async Task<JsonObject?> DirectoryEvent(Ctx c, long eventId)
    {
        var rows = await DirectoryRows(c, """
            SELECT id,guild_id,channel_id,creator_id,name,description,scheduled_start_time,scheduled_end_time,
              privacy_level,status,entity_type,entity_id,entity_metadata,image,recurrence_rule,auto_start
            FROM dbo.guild_scheduled_events WHERE id=@e
            """, ("e", eventId));
        if (rows.SingleOrDefault() is not { } row) return null;
        int userCount = Convert.ToInt32(await c.Scalar("""
            SELECT COUNT(*) FROM dbo.guild_scheduled_event_users
            WHERE guild_scheduled_event_id=@e AND guild_scheduled_event_exception_id IS NULL AND response=1
            """, ("e", eventId)) ?? 0, CultureInfo.InvariantCulture);
        var rsvp = await c.Scalar("""
            SELECT TOP(1) response FROM dbo.guild_scheduled_event_users
            WHERE guild_scheduled_event_id=@e AND user_id=@u AND guild_scheduled_event_exception_id IS NULL
            """, ("e", eventId), ("u", c.User));
        var result = new JsonObject
        {
            ["id"] = DirectoryVal(row["id"]),
            ["guild_id"] = DirectoryVal(row["guild_id"]),
            ["channel_id"] = DirectoryVal(row["channel_id"]),
            ["creator_id"] = DirectoryVal(row["creator_id"]),
            ["name"] = DirectoryVal(row["name"]),
            ["description"] = DirectoryVal(row["description"]),
            ["scheduled_start_time"] = DirectoryIso(row["scheduled_start_time"]),
            ["scheduled_end_time"] = DirectoryIso(row["scheduled_end_time"]),
            ["privacy_level"] = DirectoryVal(row["privacy_level"]),
            ["status"] = DirectoryVal(row["status"]),
            ["entity_type"] = DirectoryVal(row["entity_type"]),
            ["entity_id"] = DirectoryVal(row["entity_id"]),
            ["entity_metadata"] = DirectoryNode(row["entity_metadata"]),
            ["image"] = DirectoryVal(row["image"]),
            ["recurrence_rule"] = DirectoryNode(row["recurrence_rule"]),
            ["auto_start"] = DirectoryVal(row["auto_start"]),
            ["user_count"] = userCount
        };
        if (rsvp is not null) result["user_rsvp"] = Convert.ToInt32(rsvp, CultureInfo.InvariantCulture) == 1;
        if (row["guild_id"] is string owner && long.TryParse(owner, NumberStyles.None, CultureInfo.InvariantCulture, out long guildId)
            && await DirectoryGuild(c, guildId) is JsonObject guild) result["guild"] = guild;
        return result;
    }

    private static async Task<JsonObject> DirectoryProject(Ctx c, long channel, long entity, DirectoryEntryRecord entry, bool full)
    {
        var result = new JsonObject
        {
            ["type"] = entry.Type,
            ["directory_channel_id"] = AccountSql.Id(channel),
            ["entity_id"] = AccountSql.Id(entity),
            ["created_at"] = entry.CreatedAt,
            ["description"] = entry.Description,
            ["author_id"] = AccountSql.Id(entry.AuthorId),
            ["id"] = AccountSql.Id(entity)
        };
        if (entry.Category is int category) result["primary_category_id"] = category;
        if (entry.Type == DirectoryGuildEntry && await DirectoryGuild(c, entity) is JsonObject namedGuild)
            result["name"] = namedGuild["name"]?.DeepClone();
        else if (entry.Type == DirectoryEventEntry && await DirectoryEvent(c, entity) is JsonObject namedEvent)
            result["name"] = namedEvent["name"]?.DeepClone();
        if (!full) return result;
        if (entry.Type == DirectoryGuildEntry)
        {
            if (await DirectoryGuild(c, entity) is JsonObject guild)
            {
                result["guild"] = guild;
                result["name"] = guild["name"]?.DeepClone();
            }
        }
        else if (entry.Type == DirectoryEventEntry)
        {
            if (await DirectoryEvent(c, entity) is JsonObject scheduled)
            {
                result["guild_scheduled_event"] = scheduled;
                result["name"] = scheduled["name"]?.DeepClone();
            }
        }
        return result;
    }

    // ---- gateway ---------------------------------------------------------------------------

    private static async Task DirectoryEmit(Ctx c, DirectoryChannel channel, string name, JsonObject payload)
    {
        if (channel.Guild is not long guildId) return;
        var events = c.Http.RequestServices.GetRequiredService<SpacebarEvents>();
        var store = new GuildStore(c.Db, null, c.Ct);
        var members = await c.Rows("SELECT id FROM dbo.members WHERE guild_id=@g", reader => reader.GetInt64(0), ("g", guildId));
        var memo = new ChannelAccess.LoopCache();
        var data = JsonSerializer.Deserialize<JsonElement>(payload.ToJsonString());
        foreach (long user in members)
        {
            if ((await ChannelAccess.BitsAsync(store, user, channel.Id, memo) & GuildPerm.View) == 0) continue;
            events.PublishToUser(user, name, data);
        }
    }

    // ---- query helpers ---------------------------------------------------------------------

    private static int? DirectoryQueryInt(Ctx c, string name, int min, int max)
    {
        string? raw = DirectoryQuery(c, name);
        if (string.IsNullOrEmpty(raw)) return null;
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || value < min || value > max)
            throw Invalid(name);
        return value;
    }

    private static long? DirectoryQuerySnowflake(Ctx c, string name)
    {
        string? raw = DirectoryQuery(c, name);
        if (string.IsNullOrEmpty(raw)) return null;
        if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0)
            throw Invalid(name);
        return id;
    }

    private static HashSet<long>? DirectoryQueryIds(Ctx c, string name)
    {
        if (!c.Http.Request.Query.TryGetValue(name, out var values)) return null;
        var ids = new HashSet<long>();
        foreach (string? value in values)
            foreach (string part in (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0)
                    throw Invalid(name);
                ids.Add(id);
            }
        // docs: at most 100 entity ids.
        if (ids.Count > 100) throw Invalid(name);
        return ids;
    }

    private static async Task<JsonElement?> DirectoryBody(Ctx c)
    {
        if (c.Http.Request.ContentLength is null or 0 && !c.Http.Request.Headers.ContainsKey("Transfer-Encoding")) return null;
        using var document = await JsonDocument.ParseAsync(c.Http.Request.Body, cancellationToken: c.Ct);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw Invalid("body");
        return document.RootElement.Clone();
    }

    private static string? DirectoryText(JsonElement value, string field)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw Invalid(field);
        string text = value.GetString()!;
        // docs: description is at most 200 characters.
        if (text.Length > 200) throw Invalid(field);
        return text;
    }

    private static async Task<List<(long Entity, DirectoryEntryRecord Entry)>> DirectorySorted(Ctx c, long channel) =>
        (await DirectoryEntries(c, channel))
            .OrderByDescending(entry => entry.Entry.CreatedAt, StringComparer.Ordinal)
            .ThenBy(entry => entry.Entity)
            .ToList();

    // ---- GET /channels/{channel.id}/directory-entries/counts --------------------------------

    private static async Task<IResult> DirectoryCounts(Ctx c)
    {
        var channel = await DirectoryRequireChannel(c);
        var counts = new SortedDictionary<int, int>();
        foreach (int category in DirectoryCategories) counts[category] = 0;
        foreach (var (_, entry) in await DirectoryEntries(c, channel.Id))
        {
            int category = entry.Category ?? 0;
            counts[category] = counts.GetValueOrDefault(category) + 1;
        }
        var result = new JsonObject
        {
            ["count"] = counts.Values.Sum(),
            ["guilds"] = counts.GetValueOrDefault(DirectoryGuildEntry),
            ["users"] = 0
        };
        foreach (var (category, count) in counts)
            result[category.ToString(CultureInfo.InvariantCulture)] = count;
        return Results.Json(result);
    }

    // ---- GET /channels/{channel.id}/directory-entries --------------------------------------

    private static async Task<IResult> DirectoryList(Ctx c)
    {
        var channel = await DirectoryRequireChannel(c);
        int? type = DirectoryQueryInt(c, "type", 0, 1);
        int? category = DirectoryQueryInt(c, "category_id", 0, 5);
        var result = new JsonArray();
        foreach (var (entity, entry) in await DirectorySorted(c, channel.Id))
        {
            if (type is int wantedType && entry.Type != wantedType) continue;
            if (category is int wantedCategory && (entry.Category ?? 0) != wantedCategory) continue;
            result.Add(await DirectoryProject(c, channel.Id, entity, entry, full: true));
        }
        return Results.Json(result);
    }

    // ---- GET /channels/{channel.id}/directory-entries/list ---------------------------------

    private static async Task<IResult> DirectoryListPartial(Ctx c)
    {
        var channel = await DirectoryRequireChannel(c);
        var wanted = DirectoryQueryIds(c, "entity_ids");
        var result = new JsonArray();
        foreach (var (entity, entry) in await DirectorySorted(c, channel.Id))
        {
            if (wanted is { Count: > 0 } && !wanted.Contains(entity)) continue;
            // docs: guild / guild_scheduled_event are not included in partial entries.
            result.Add(await DirectoryProject(c, channel.Id, entity, entry, full: false));
        }
        return Results.Json(result);
    }

    // ---- GET /channels/{channel.id}/directory-entries/search --------------------------------

    private static async Task<IResult> DirectorySearch(Ctx c)
    {
        var channel = await DirectoryRequireChannel(c);
        string query = DirectoryQuery(c, "query") ?? "";
        // docs: 1-100 characters.
        if (query.Length is < 1 or > 100) throw Invalid("query");
        int? type = DirectoryQueryInt(c, "type", 0, 1);
        int? category = DirectoryQueryInt(c, "category_id", 0, 5);
        var result = new JsonArray();
        foreach (var (entity, entry) in await DirectorySorted(c, channel.Id))
        {
            if (type is int wantedType && entry.Type != wantedType) continue;
            if (category is int wantedCategory && (entry.Category ?? 0) != wantedCategory) continue;
            var projected = await DirectoryProject(c, channel.Id, entity, entry, full: true);
            if (!DirectoryMatches(projected, entry, query)) continue;
            result.Add(projected);
        }
        return Results.Json(result);
    }

    private static bool DirectoryMatches(JsonObject projected, DirectoryEntryRecord entry, string query)
    {
        static bool Has(string? text, string query) => text is not null && text.Contains(query, StringComparison.OrdinalIgnoreCase);
        if (Has(entry.Description, query)) return true;
        var entity = entry.Type == DirectoryGuildEntry ? projected["guild"] : projected["guild_scheduled_event"];
        return entity is JsonObject json && (Has(json["name"]?.ToString(), query) || Has(json["description"]?.ToString(), query));
    }

    // ---- GET/POST/PATCH/DELETE /channels/{channel.id}/directory-entry/{entity.id} -----------

    private static async Task<IResult> DirectoryGet(Ctx c)
    {
        var channel = await DirectoryRequireChannel(c);
        long entity = DirectoryRouteId(c, "id2");
        var entry = await DirectoryFindEntry(c, channel.Id, entity);
        if (entry is null)
        {
            if (await c.Scalar("SELECT 1 FROM dbo.guilds WHERE id=@e", ("e", entity)) is null) throw await DirectoryUnknown(c, entity);
            entry = new DirectoryEntryRecord(DirectoryGuildEntry, null, null, c.User, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        }
        return Results.Json(await DirectoryProject(c, channel.Id, entity, entry, full: true));
    }

    private static async Task<MissingError> DirectoryUnknown(Ctx c, long entity)
    {
        var guild = await c.Scalar("SELECT 1 FROM dbo.guilds WHERE id=@e", ("e", entity));
        return guild is null ? new MissingError(404, 10070, "Unknown Guild Scheduled Event") : new MissingError(404, 10004, "Unknown Guild");
    }

    private static async Task<IResult> DirectoryCreate(Ctx c)
    {
        var channel = await DirectoryRequireChannel(c);
        long entity = DirectoryRouteId(c, "id2");
        var body = await DirectoryBody(c) ?? DirectoryEmpty;
        GuildInput.Only(body, "type", "primary_category_id", "description");
        int type = body.TryGetProperty("type", out var typeValue) ? GuildInput.Number(typeValue, "type", 0, 1) : DirectoryGuildEntry;
        int category = body.TryGetProperty("primary_category_id", out var categoryValue) ? GuildInput.Number(categoryValue, "primary_category_id", 0, 5) : 0;
        string? description = body.TryGetProperty("description", out var descriptionValue) ? DirectoryText(descriptionValue, "description") : null;
        long owner = await DirectoryRequireEntity(c, type, entity);
        await DirectoryRequireManage(c, owner);
        if (await DirectoryFindEntry(c, channel.Id, entity) is not null)
            throw new MissingError(400, 50035, "Directory entry already exists");
        var entry = new DirectoryEntryRecord(type, category, description, c.User, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await DirectorySave(c, channel.Id, entity, entry);
        var projected = await DirectoryProject(c, channel.Id, entity, entry, full: true);
        await DirectoryEmit(c, channel, "GUILD_DIRECTORY_ENTRY_CREATE", projected);
        return Results.Json(projected);
    }

    private static async Task<IResult> DirectoryModify(Ctx c)
    {
        var channel = await DirectoryRequireChannel(c);
        long entity = DirectoryRouteId(c, "id2");
        var entry = await DirectoryFindEntry(c, channel.Id, entity);
        if (entry is null) throw await DirectoryUnknown(c, entity);
        await DirectoryRequireManage(c, await DirectoryEntityGuild(c, entry.Type, entity) ?? channel.Guild ?? throw new MissingError(404, 10004, "Unknown Guild"));
        var body = await DirectoryBody(c) ?? DirectoryEmpty;
        GuildInput.Only(body, "primary_category_id", "description");
        int? category = body.TryGetProperty("primary_category_id", out var categoryValue) ? GuildInput.Number(categoryValue, "primary_category_id", 0, 5) : entry.Category;
        string? description = body.TryGetProperty("description", out var descriptionValue) ? DirectoryText(descriptionValue, "description") : entry.Description;
        var updated = entry with { Category = category, Description = description };
        await DirectorySave(c, channel.Id, entity, updated);
        var projected = await DirectoryProject(c, channel.Id, entity, updated, full: true);
        await DirectoryEmit(c, channel, "GUILD_DIRECTORY_ENTRY_UPDATE", projected);
        return Results.Json(projected);
    }

    private static async Task<IResult> DirectoryDelete(Ctx c)
    {
        var channel = await DirectoryRequireChannel(c);
        long entity = DirectoryRouteId(c, "id2");
        var entry = await DirectoryFindEntry(c, channel.Id, entity);
        if (entry is null)
        {
            if (await c.Scalar("SELECT 1 FROM dbo.guilds WHERE id=@e", ("e", entity)) is null) throw await DirectoryUnknown(c, entity);
            entry = new DirectoryEntryRecord(DirectoryGuildEntry, null, null, c.User, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        }
        await DirectoryRequireManage(c, await DirectoryEntityGuild(c, entry.Type, entity) ?? channel.Guild ?? throw new MissingError(404, 10004, "Unknown Guild"));
        await DirectoryRemove(c, channel.Id, entity);
        // Guild Directory Entry Delete Structure: the entry plus the guild it lives in.
        var payload = new JsonObject
        {
            ["type"] = entry.Type,
            ["directory_channel_id"] = AccountSql.Id(channel.Id),
            ["guild_id"] = channel.Guild is long guild ? AccountSql.Id(guild) : null,
            ["entity_id"] = AccountSql.Id(entity),
            ["created_at"] = entry.CreatedAt,
            ["description"] = entry.Description,
            ["author_id"] = AccountSql.Id(entry.AuthorId)
        };
        if (entry.Category is int category) payload["primary_category_id"] = category;
        await DirectoryEmit(c, channel, "GUILD_DIRECTORY_ENTRY_DELETE", payload);
        return Results.Json(new { id = AccountSql.Id(entity), deleted = true });
    }
    private static Task<IResult> DirectoryEntryRoute(Ctx c) =>
        HttpMethods.IsGet(c.Http.Request.Method) ? DirectoryGet(c)
        : HttpMethods.IsPost(c.Http.Request.Method) ? DirectoryCreate(c)
        : HttpMethods.IsPatch(c.Http.Request.Method) ? DirectoryModify(c)
        : HttpMethods.IsDelete(c.Http.Request.Method) ? DirectoryDelete(c)
        : Task.FromResult<IResult>(Results.StatusCode(405));

}
