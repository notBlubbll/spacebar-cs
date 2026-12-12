// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord API docs: resources/directory-entry
// (pages/resources/directory-entry.mdx, discord-userdoccers master;
// https://docs.discord.food/resources/directory-entry).
//
// The canary-client routes for this page already exist as stubs in MissingClientRoutes /
// GuildExtras (an empty guild list, guild-shaped entries, no create/modify semantics). This file
// serves the documented directory-entry shapes instead. It registers the same paths with
// constrained parameters ({channelId:long}, {entityId:long}, {guildId:long}) so they outrank the
// unconstrained stubs without editing those controllers; the one path whose stub already uses the
// same constrained pattern is served by a short-circuiting middleware instead.
//
// There is no native directory-entry table, so entries are stored as JSON documents in
// dbo.config under "directory-entry:{channel_id}:{entity_id}" (the key/value store other client
// surfaces already use); no migration was needed. Entities are projected from dbo.guilds and
// dbo.guild_scheduled_events.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class DirectoryEntryDocGapsEndpoints
{
    // Directory Entry Type (docs): 0 GUILD, 1 GUILD_SCHEDULED_EVENT.
    private const int GuildEntry = 0, EventEntry = 1;
    // Directory Category (docs): 0 UNCATEGORIZED, 1 SCHOOL_CLUB, 2 CLASS, 3 STUDY_SOCIAL, 5 MISC.
    // 4 (SUBJECT_MAJOR) is struck from the documentation.
    private static readonly int[] Categories = [0, 1, 2, 3, 5];

    private static readonly string[] JsonColumns = ["features", "entity_metadata", "recurrence_rule"];

    private static JsonElement Empty { get; } = JsonSerializer.SerializeToElement(new { });

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api");
        Map(api, "GET", "/channels/{channelId:long}/directory-entries/counts", Counts);
        Map(api, "GET", "/channels/{channelId:long}/directory-entries/list", ListPartial);
        Map(api, "GET", "/channels/{channelId:long}/directory-entries/search", Search);
        Map(api, "GET", "/channels/{channelId:long}/directory-entry/{entityId:long}", Get);
        Map(api, "POST", "/channels/{channelId:long}/directory-entry/{entityId:long}", Create);
        Map(api, "PATCH", "/channels/{channelId:long}/directory-entry/{entityId:long}", Modify);
        Map(api, "DELETE", "/channels/{channelId:long}/directory-entry/{entityId:long}", Delete);
        Map(api, "GET", "/guilds/{guildId:long}/directory-entries/broadcast", Broadcast);

        // GuildExtras already maps GET /channels/{channel.id}/directory-entries with this exact
        // constrained pattern, so a second endpoint would make routing ambiguous. Program.cs calls
        // UseRouting before this middleware, so the stub endpoint is already selected: serve the
        // documented listing instead of the stub's empty array, and leave every other request alone.
        app.Use(async (context, next) =>
        {
            if (HttpMethods.IsGet(context.Request.Method) &&
                context.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: "/api/channels/{channelId:long}/directory-entries" })
            {
                var result = await Serve(context, List);
                await result.ExecuteAsync(context);
                return;
            }
            await next(context);
        });
    }

    // ---- request plumbing -------------------------------------------------------------------

    private static void Map(RouteGroupBuilder api, string method, string path, Func<DocRequest, Task<IResult>> handler) =>
        api.MapMethods(path, [method], (Func<HttpContext, Task<IResult>>)(http => Serve(http, handler)));

    private static async Task<IResult> Serve(HttpContext http, Func<DocRequest, Task<IResult>> handler)
    {
        var ct = http.RequestAborted;
        var services = http.RequestServices;
        long? user = await services.GetRequiredService<SpacebarSessions>().FindUserAsync(http.Request.Headers.Authorization, ct);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        try
        {
            await using var db = await services.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
            return await handler(new DocRequest(http, db, user.Value));
        }
        catch (GuildError error) { return error.Result; }
        catch (JsonException) { return Results.Json(new { code = 50035, message = "Invalid JSON body" }, statusCode: 400); }
        catch (SqlException error) when (error.Number is 2601 or 2627)
        {
            return Results.Json(new { code = 50035, message = "Directory entry already exists" }, statusCode: 400);
        }
    }

    private sealed class DocRequest(HttpContext http, SqlConnection db, long user)
    {
        internal HttpContext Http => http;
        internal SqlConnection Db => db;
        internal long User => user;
        internal CancellationToken Ct => http.RequestAborted;

        internal string? Query(string name) => http.Request.Query.TryGetValue(name, out var value) ? value.ToString() : null;

        internal long RouteId(string name) => GuildInput.Id(http.Request.RouteValues[name]?.ToString(), name);

        internal async Task<object?> Scalar(string sql, params (string, object?)[] args)
        {
            await using var cmd = AccountSql.Command(db, sql, null, args);
            var result = await cmd.ExecuteScalarAsync(Ct);
            return result is DBNull ? null : result;
        }

        internal async Task<int> Execute(string sql, params (string, object?)[] args)
        {
            await using var cmd = AccountSql.Command(db, sql, null, args);
            return await cmd.ExecuteNonQueryAsync(Ct);
        }

        internal async Task<List<Dictionary<string, object?>>> Rows(string sql, params (string, object?)[] args)
        {
            await using var cmd = AccountSql.Command(db, sql, null, args);
            await using var reader = await cmd.ExecuteReaderAsync(Ct);
            var rows = new List<Dictionary<string, object?>>();
            while (await reader.ReadAsync(Ct)) rows.Add(AccountSql.Row(reader, JsonColumns));
            return rows;
        }
    }

    // ---- entry storage (dbo.config documents) ----------------------------------------------

    private sealed record Entry(int Type, int? Category, string? Description, long AuthorId, string CreatedAt);

    private static string Key(long channel, long entity) =>
        $"directory-entry:{channel.ToString(CultureInfo.InvariantCulture)}:{entity.ToString(CultureInfo.InvariantCulture)}";

    private static string Prefix(long channel) => $"directory-entry:{channel.ToString(CultureInfo.InvariantCulture)}:";

    private static Entry? Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            if (JsonNode.Parse(raw) is not JsonObject node) return null;
            int type = node["type"] is JsonValue typeValue && typeValue.TryGetValue<int>(out var parsedType) ? parsedType : GuildEntry;
            int? category = node["primary_category_id"] is JsonValue categoryValue && categoryValue.TryGetValue<int>(out var parsedCategory) ? parsedCategory : null;
            string? description = node["description"] is JsonValue descriptionValue && descriptionValue.TryGetValue<string>(out var parsedDescription) ? parsedDescription : null;
            long author = long.TryParse(node["author_id"]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedAuthor) ? parsedAuthor : 0;
            string created = node["created_at"]?.ToString() ?? DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            return new Entry(type, category, description, author, created);
        }
        catch (JsonException) { return null; }
    }

    private static async Task<List<(long Entity, Entry Entry)>> Entries(DocRequest r, long channel)
    {
        string prefix = Prefix(channel);
        var rows = await r.Rows("SELECT [key],[value] FROM dbo.config WHERE [key] LIKE @p", ("p", prefix + "%"));
        var result = new List<(long, Entry)>();
        foreach (var row in rows)
        {
            string key = row["key"] as string ?? "";
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (!long.TryParse(key[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out long entity)) continue;
            if (Parse(row["value"] as string) is Entry entry) result.Add((entity, entry));
        }
        return result;
    }

    private static async Task<List<(long Channel, long Entity, Entry Entry)>> AllEntries(DocRequest r)
    {
        const string prefix = "directory-entry:";
        var rows = await r.Rows("SELECT [key],[value] FROM dbo.config WHERE [key] LIKE @p", ("p", prefix + "%"));
        var result = new List<(long, long, Entry)>();
        foreach (var row in rows)
        {
            string[] parts = (row["key"] as string ?? "").Split(':');
            if (parts.Length != 3 || parts[0] != "directory-entry") continue;
            if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long channel)) continue;
            if (!long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out long entity)) continue;
            if (Parse(row["value"] as string) is Entry entry) result.Add((channel, entity, entry));
        }
        return result;
    }

    private static async Task<Entry?> FindEntry(DocRequest r, long channel, long entity)
    {
        var raw = await r.Scalar("SELECT [value] FROM dbo.config WHERE [key]=@k", ("k", Key(channel, entity)));
        return Parse(raw as string);
    }

    private static async Task Save(DocRequest r, long channel, long entity, Entry entry)
    {
        string json = new JsonObject
        {
            ["type"] = entry.Type,
            ["primary_category_id"] = entry.Category,
            ["description"] = entry.Description,
            ["author_id"] = entry.AuthorId.ToString(CultureInfo.InvariantCulture),
            ["created_at"] = entry.CreatedAt
        }.ToJsonString();
        await r.Execute("""
            UPDATE dbo.config SET [value]=@v WHERE [key]=@k;
            IF @@ROWCOUNT=0 INSERT dbo.config([key],[value]) VALUES(@k,@v);
            """, ("k", Key(channel, entity)), ("v", json));
    }

    private static async Task Remove(DocRequest r, long channel, long entity) =>
        await r.Execute("DELETE dbo.config WHERE [key]=@k", ("k", Key(channel, entity)));

    // ---- access ----------------------------------------------------------------------------

    private sealed record DirectoryChannel(long Id, long? Guild);

    private static async Task<DirectoryChannel> RequireChannel(DocRequest r)
    {
        long id = r.RouteId("channelId");
        var rows = await r.Rows("SELECT id,guild_id FROM dbo.channels WHERE id=@c", ("c", id));
        var row = rows.SingleOrDefault() ?? throw GuildError.Channel();
        if (!await ChannelAccess.HasAsync(r.Db, r.User, id, 0, r.Ct)) throw GuildError.NotMember();
        return new DirectoryChannel(Convert.ToInt64(row["id"], CultureInfo.InvariantCulture),
            row["guild_id"] is null ? null : Convert.ToInt64(row["guild_id"], CultureInfo.InvariantCulture));
    }

    private static async Task<long?> EntityGuild(DocRequest r, int type, long entity)
    {
        if (type == GuildEntry)
            return await r.Scalar("SELECT id FROM dbo.guilds WHERE id=@e", ("e", entity)) is null ? null : entity;
        var owner = await r.Scalar("SELECT guild_id FROM dbo.guild_scheduled_events WHERE id=@e", ("e", entity));
        return owner is null ? null : Convert.ToInt64(owner, CultureInfo.InvariantCulture);
    }

    private static async Task<long> RequireEntity(DocRequest r, int type, long entity)
    {
        if (await EntityGuild(r, type, entity) is long owner) return owner;
        if (type == GuildEntry) throw GuildError.Guild();
        throw new GuildError(404, 10070, "Unknown Guild Scheduled Event");
    }

    private static async Task RequireManage(DocRequest r, long guildId)
    {
        var store = new GuildStore(r.Db, null, r.Ct);
        var authority = await ChannelAccess.GuildAsync(store, r.User, guildId) ?? throw GuildError.NotMember();
        if ((authority.Bits & GuildPerm.Guild) == 0) throw GuildError.Denied();
    }

    // ---- projection ------------------------------------------------------------------------

    private static JsonNode? Val(object? value) => value is null ? null : JsonSerializer.SerializeToNode(value);

    private static JsonNode? Node(object? value) => value switch
    {
        null => null,
        JsonElement element => element.ValueKind == JsonValueKind.Null ? null : JsonNode.Parse(element.GetRawText()),
        string text => string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text),
        _ => JsonSerializer.SerializeToNode(value)
    };

    private static string? Iso(object? value) => value switch
    {
        DateTimeOffset offset => offset.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        DateTime time => DateTime.SpecifyKind(time, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture),
        _ => null
    };

    private static JsonObject GuildJson(Dictionary<string, object?> row) => new()
    {
        ["id"] = Val(row["id"]),
        ["name"] = Val(row["name"]),
        ["icon"] = Val(row["icon"]),
        ["banner"] = Val(row["banner"]),
        ["splash"] = Val(row["splash"]),
        ["description"] = Val(row["description"]),
        ["features"] = Node(row["features"]) ?? new JsonArray(),
        ["verification_level"] = Val(row["verification_level"]),
        ["vanity_url_code"] = Val(row["vanity_url_code"]),
        ["premium_subscription_count"] = Val(row["premium_subscription_count"]),
        ["premium_tier"] = Val(row["premium_tier"]),
        ["nsfw"] = Val(row["nsfw"]),
        ["nsfw_level"] = Val(row["nsfw_level"]),
        ["member_count"] = Val(row["member_count"]),
        ["presence_count"] = Val(row["presence_count"]),
        ["primary_category_id"] = Val(row["primary_category_id"]),
        // docs: Directory Guild Structure adds this to the partial guild object.
        ["featurable_in_directory"] = row["discovery_excluded"] is not bool excluded || !excluded
    };

    private static async Task<JsonObject?> Guild(DocRequest r, long guildId)
    {
        var rows = await r.Rows("""
            SELECT id,name,icon,banner,splash,description,features,verification_level,vanity_url_code,
              premium_subscription_count,premium_tier,nsfw,nsfw_level,member_count,presence_count,
              primary_category_id,discovery_excluded
            FROM dbo.guilds WHERE id=@g
            """, ("g", guildId));
        return rows.SingleOrDefault() is { } row ? GuildJson(row) : null;
    }

    private static async Task<JsonObject?> Event(DocRequest r, long eventId)
    {
        var rows = await r.Rows("""
            SELECT id,guild_id,channel_id,creator_id,name,description,scheduled_start_time,scheduled_end_time,
              privacy_level,status,entity_type,entity_id,entity_metadata,image,recurrence_rule,auto_start
            FROM dbo.guild_scheduled_events WHERE id=@e
            """, ("e", eventId));
        if (rows.SingleOrDefault() is not { } row) return null;
        int userCount = Convert.ToInt32(await r.Scalar("""
            SELECT COUNT(*) FROM dbo.guild_scheduled_event_users
            WHERE guild_scheduled_event_id=@e AND guild_scheduled_event_exception_id IS NULL AND response=1
            """, ("e", eventId)) ?? 0, CultureInfo.InvariantCulture);
        var rsvp = await r.Scalar("""
            SELECT TOP(1) response FROM dbo.guild_scheduled_event_users
            WHERE guild_scheduled_event_id=@e AND user_id=@u AND guild_scheduled_event_exception_id IS NULL
            """, ("e", eventId), ("u", r.User));
        var result = new JsonObject
        {
            ["id"] = Val(row["id"]),
            ["guild_id"] = Val(row["guild_id"]),
            ["channel_id"] = Val(row["channel_id"]),
            ["creator_id"] = Val(row["creator_id"]),
            ["name"] = Val(row["name"]),
            ["description"] = Val(row["description"]),
            ["scheduled_start_time"] = Iso(row["scheduled_start_time"]),
            ["scheduled_end_time"] = Iso(row["scheduled_end_time"]),
            ["privacy_level"] = Val(row["privacy_level"]),
            ["status"] = Val(row["status"]),
            ["entity_type"] = Val(row["entity_type"]),
            ["entity_id"] = Val(row["entity_id"]),
            ["entity_metadata"] = Node(row["entity_metadata"]),
            ["image"] = Val(row["image"]),
            ["recurrence_rule"] = Node(row["recurrence_rule"]),
            ["auto_start"] = Val(row["auto_start"]),
            ["user_count"] = userCount
        };
        if (rsvp is not null) result["user_rsvp"] = Convert.ToInt32(rsvp, CultureInfo.InvariantCulture) == 1;
        if (row["guild_id"] is string owner && long.TryParse(owner, NumberStyles.None, CultureInfo.InvariantCulture, out long guildId)
            && await Guild(r, guildId) is JsonObject guild) result["guild"] = guild;
        return result;
    }

    private static async Task<JsonObject> Project(DocRequest r, long channel, long entity, Entry entry, bool full)
    {
        var result = new JsonObject
        {
            ["type"] = entry.Type,
            ["directory_channel_id"] = AccountSql.Id(channel),
            ["entity_id"] = AccountSql.Id(entity),
            ["created_at"] = entry.CreatedAt,
            ["description"] = entry.Description,
            ["author_id"] = AccountSql.Id(entry.AuthorId)
        };
        if (entry.Category is int category) result["primary_category_id"] = category;
        if (!full) return result;
        if (entry.Type == GuildEntry)
        {
            if (await Guild(r, entity) is JsonObject guild) result["guild"] = guild;
        }
        else if (entry.Type == EventEntry)
        {
            if (await Event(r, entity) is JsonObject scheduled) result["guild_scheduled_event"] = scheduled;
        }
        return result;
    }

    // ---- gateway ---------------------------------------------------------------------------

    private static async Task Emit(DocRequest r, DirectoryChannel channel, string name, JsonObject payload)
    {
        if (channel.Guild is not long guildId) return;
        var events = r.Http.RequestServices.GetRequiredService<SpacebarEvents>();
        var store = new GuildStore(r.Db, null, r.Ct);
        var members = await r.Rows("SELECT id FROM dbo.members WHERE guild_id=@g", ("g", guildId));
        var memo = new ChannelAccess.LoopCache();
        var data = JsonSerializer.Deserialize<JsonElement>(payload.ToJsonString());
        foreach (var member in members)
        {
            long user = Convert.ToInt64(member["id"], CultureInfo.InvariantCulture);
            if ((await ChannelAccess.BitsAsync(store, user, channel.Id, memo) & GuildPerm.View) == 0) continue;
            events.PublishToUser(user, name, data);
        }
    }

    // ---- query helpers ---------------------------------------------------------------------

    private static int? QueryInt(DocRequest r, string name, int min, int max)
    {
        string? raw = r.Query(name);
        if (string.IsNullOrEmpty(raw)) return null;
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || value < min || value > max)
            throw GuildError.Invalid(name);
        return value;
    }

    private static long? QuerySnowflake(DocRequest r, string name)
    {
        string? raw = r.Query(name);
        if (string.IsNullOrEmpty(raw)) return null;
        if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0)
            throw GuildError.Invalid(name);
        return id;
    }

    private static HashSet<long>? QueryIds(DocRequest r, string name)
    {
        if (!r.Http.Request.Query.TryGetValue(name, out var values)) return null;
        var ids = new HashSet<long>();
        foreach (string? value in values)
            foreach (string part in (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0)
                    throw GuildError.Invalid(name);
                ids.Add(id);
            }
        // docs: at most 100 entity ids.
        if (ids.Count > 100) throw GuildError.Invalid(name);
        return ids;
    }

    private static async Task<JsonElement?> Body(DocRequest r)
    {
        if (r.Http.Request.ContentLength is null or 0 && !r.Http.Request.Headers.ContainsKey("Transfer-Encoding")) return null;
        using var document = await JsonDocument.ParseAsync(r.Http.Request.Body, cancellationToken: r.Ct);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("body");
        return document.RootElement.Clone();
    }

    private static string? Text(JsonElement value, string field)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw GuildError.Invalid(field);
        string text = value.GetString()!;
        // docs: description is at most 200 characters.
        if (text.Length > 200) throw GuildError.Invalid(field);
        return text;
    }

    private static async Task<List<(long Entity, Entry Entry)>> Sorted(DocRequest r, long channel) =>
        (await Entries(r, channel))
            .OrderByDescending(entry => entry.Entry.CreatedAt, StringComparer.Ordinal)
            .ThenBy(entry => entry.Entity)
            .ToList();

    // ---- GET /channels/{channel.id}/directory-entries/counts --------------------------------

    private static async Task<IResult> Counts(DocRequest r)
    {
        var channel = await RequireChannel(r);
        var counts = new SortedDictionary<int, int>();
        foreach (int category in Categories) counts[category] = 0;
        foreach (var (_, entry) in await Entries(r, channel.Id))
        {
            int category = entry.Category ?? 0;
            counts[category] = counts.GetValueOrDefault(category) + 1;
        }
        var result = new JsonObject();
        foreach (var (category, count) in counts)
            result[category.ToString(CultureInfo.InvariantCulture)] = count;
        return Results.Json(result);
    }

    // ---- GET /channels/{channel.id}/directory-entries --------------------------------------

    private static async Task<IResult> List(DocRequest r)
    {
        var channel = await RequireChannel(r);
        int? type = QueryInt(r, "type", 0, 1);
        int? category = QueryInt(r, "category_id", 0, 5);
        var result = new JsonArray();
        foreach (var (entity, entry) in await Sorted(r, channel.Id))
        {
            if (type is int wantedType && entry.Type != wantedType) continue;
            if (category is int wantedCategory && (entry.Category ?? 0) != wantedCategory) continue;
            result.Add(await Project(r, channel.Id, entity, entry, full: true));
        }
        return Results.Json(result);
    }

    // ---- GET /channels/{channel.id}/directory-entries/list ---------------------------------

    private static async Task<IResult> ListPartial(DocRequest r)
    {
        var channel = await RequireChannel(r);
        var wanted = QueryIds(r, "entity_ids");
        var result = new JsonArray();
        foreach (var (entity, entry) in await Sorted(r, channel.Id))
        {
            if (wanted is { Count: > 0 } && !wanted.Contains(entity)) continue;
            // docs: guild / guild_scheduled_event are not included in partial entries.
            result.Add(await Project(r, channel.Id, entity, entry, full: false));
        }
        return Results.Json(result);
    }

    // ---- GET /channels/{channel.id}/directory-entries/search --------------------------------

    private static async Task<IResult> Search(DocRequest r)
    {
        var channel = await RequireChannel(r);
        string query = r.Query("query") ?? "";
        // docs: 1-100 characters.
        if (query.Length is < 1 or > 100) throw GuildError.Invalid("query");
        int? type = QueryInt(r, "type", 0, 1);
        int? category = QueryInt(r, "category_id", 0, 5);
        var result = new JsonArray();
        foreach (var (entity, entry) in await Sorted(r, channel.Id))
        {
            if (type is int wantedType && entry.Type != wantedType) continue;
            if (category is int wantedCategory && (entry.Category ?? 0) != wantedCategory) continue;
            var projected = await Project(r, channel.Id, entity, entry, full: true);
            if (!Matches(projected, entry, query)) continue;
            result.Add(projected);
        }
        return Results.Json(result);
    }

    private static bool Matches(JsonObject projected, Entry entry, string query)
    {
        static bool Has(string? text, string query) => text is not null && text.Contains(query, StringComparison.OrdinalIgnoreCase);
        if (Has(entry.Description, query)) return true;
        var entity = entry.Type == GuildEntry ? projected["guild"] : projected["guild_scheduled_event"];
        return entity is JsonObject json && (Has(json["name"]?.ToString(), query) || Has(json["description"]?.ToString(), query));
    }

    // ---- GET /channels/{channel.id}/directory-entry/{entity.id} ----------------------------

    private static async Task<IResult> Get(DocRequest r)
    {
        var channel = await RequireChannel(r);
        long entity = r.RouteId("entityId");
        var entry = await FindEntry(r, channel.Id, entity);
        if (entry is null)
        {
            var unknown = await Unknown(r, entity);
            throw unknown;
        }
        return Results.Json(await Project(r, channel.Id, entity, entry, full: true));
    }

    private static async Task<GuildError> Unknown(DocRequest r, long entity)
    {
        var guild = await r.Scalar("SELECT 1 FROM dbo.guilds WHERE id=@e", ("e", entity));
        return guild is null ? new GuildError(404, 10070, "Unknown Guild Scheduled Event") : GuildError.Guild();
    }

    // ---- POST /channels/{channel.id}/directory-entry/{entity.id} ---------------------------

    private static async Task<IResult> Create(DocRequest r)
    {
        var channel = await RequireChannel(r);
        long entity = r.RouteId("entityId");
        var body = await Body(r) ?? Empty;
        GuildInput.Only(body, "type", "primary_category_id", "description");
        int type = body.TryGetProperty("type", out var typeValue) ? GuildInput.Number(typeValue, "type", 0, 1) : GuildEntry;
        int category = body.TryGetProperty("primary_category_id", out var categoryValue) ? GuildInput.Number(categoryValue, "primary_category_id", 0, 5) : 0;
        string? description = body.TryGetProperty("description", out var descriptionValue) ? Text(descriptionValue, "description") : null;
        long owner = await RequireEntity(r, type, entity);
        await RequireManage(r, owner);
        if (await FindEntry(r, channel.Id, entity) is not null)
            throw new GuildError(400, 50035, "Directory entry already exists");
        var entry = new Entry(type, category, description, r.User, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await Save(r, channel.Id, entity, entry);
        var projected = await Project(r, channel.Id, entity, entry, full: true);
        await Emit(r, channel, "GUILD_DIRECTORY_ENTRY_CREATE", projected);
        return Results.Json(projected);
    }

    // ---- PATCH /channels/{channel.id}/directory-entry/{entity.id} --------------------------

    private static async Task<IResult> Modify(DocRequest r)
    {
        var channel = await RequireChannel(r);
        long entity = r.RouteId("entityId");
        var entry = await FindEntry(r, channel.Id, entity);
        if (entry is null)
        {
            var unknown = await Unknown(r, entity);
            throw unknown;
        }
        await RequireManage(r, await EntityGuild(r, entry.Type, entity) ?? channel.Guild ?? throw GuildError.Guild());
        var body = await Body(r) ?? Empty;
        GuildInput.Only(body, "primary_category_id", "description");
        int? category = body.TryGetProperty("primary_category_id", out var categoryValue) ? GuildInput.Number(categoryValue, "primary_category_id", 0, 5) : entry.Category;
        string? description = body.TryGetProperty("description", out var descriptionValue) ? Text(descriptionValue, "description") : entry.Description;
        var updated = entry with { Category = category, Description = description };
        await Save(r, channel.Id, entity, updated);
        var projected = await Project(r, channel.Id, entity, updated, full: true);
        await Emit(r, channel, "GUILD_DIRECTORY_ENTRY_UPDATE", projected);
        return Results.Json(projected);
    }

    // ---- DELETE /channels/{channel.id}/directory-entry/{entity.id} -------------------------

    private static async Task<IResult> Delete(DocRequest r)
    {
        var channel = await RequireChannel(r);
        long entity = r.RouteId("entityId");
        var entry = await FindEntry(r, channel.Id, entity);
        if (entry is null)
        {
            var unknown = await Unknown(r, entity);
            throw unknown;
        }
        await RequireManage(r, await EntityGuild(r, entry.Type, entity) ?? channel.Guild ?? throw GuildError.Guild());
        await Remove(r, channel.Id, entity);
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
        await Emit(r, channel, "GUILD_DIRECTORY_ENTRY_DELETE", payload);
        return Results.NoContent();
    }

    // ---- GET /guilds/{guild.id}/directory-entries/broadcast --------------------------------

    private static async Task<IResult> Broadcast(DocRequest r)
    {
        long guildId = r.RouteId("guildId");
        var store = new GuildStore(r.Db, null, r.Ct);
        // docs: the user must be a member of the guild.
        var authority = await ChannelAccess.GuildAsync(store, r.User, guildId) ?? throw GuildError.Member();
        int? type = QueryInt(r, "type", 0, 1);
        if (type is null) throw GuildError.Invalid("type");
        long? entityId = QuerySnowflake(r, "entity_id");
        var entries = await AllEntries(r);
        int linked = entries.Where(entry => entry.Entity == guildId).Select(entry => entry.Channel).Distinct().Count();
        var result = new JsonObject
        {
            ["can_broadcast"] = (authority.Bits & GuildPerm.Guild) != 0 && linked > 0
        };
        // docs: has_broadcast is only included when entity_id is provided.
        if (entityId is long entity)
            result["has_broadcast"] = entries.Any(entry => entry.Entity == entity && entry.Entry.Type == type.Value);
        return Results.Json(result);
    }
}
