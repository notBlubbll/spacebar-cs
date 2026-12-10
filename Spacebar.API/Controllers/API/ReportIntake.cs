// SPDX-License-Identifier: AGPL-3.0-or-later
// Public report intake: ported from discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577
// src/api/util/utility/reports.ts (createReport) and reportMenus.ts (pathLabels). Menu validation lives
// in Protocol/ReportEndpoints.cs; this file resolves the reported target, snapshots it and stores the row
// the admin queue (Community/AdminAutomod.cs) reads.
using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Spacebar.Server;

internal static class ReportIntake
{
    private const int ReportsPerHour = 30;
    private const int ContextBefore = 15, ContextAfter = 10;

    private static readonly Regex Digits = new("^[0-9]{1,20}$", RegexOptions.Compiled);

    private static IResult Error(int status, string message) => Results.Json(new { message, code = status }, statusCode: status);
    private static IResult Discord(int status, int code, string message) => Results.Json(new { code, message }, statusCode: status);

    private static IResult UnknownMessage() => Discord(404, 10008, "Unknown Message");
    private static IResult UnknownGuild() => Discord(404, 10004, "Unknown Guild");
    private static IResult UnknownChannel() => Discord(404, 10003, "Unknown Channel");
    private static IResult UnknownUser() => Discord(404, 10013, "Unknown User");
    private static IResult UnknownApplication() => Discord(404, 10002, "Unknown Application");

    private static long? Snowflake(JsonElement body, string field)
    {
        if (!body.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString();
        return text is not null && Digits.IsMatch(text) && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    // Date#toISOString in statusPage/reports: UTC with exactly three fractional digits and a Z.
    private static string Iso(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    // The native attachment URL shape (Chat/MessageProjection.cs): {cdn}/attachments/{channel}/{attachment}/{filename}.
    private static string Cdn(IConfiguration configuration, IServiceProvider services, string? stored)
    {
        var endpoint = configuration["Spacebar:CdnUrl"] ?? stored ?? services.GetRequiredService<InstanceSettings>().Cdn;
        return endpoint.TrimEnd('/');
    }

    // AccountSql.Row renders id/*_id columns as invariant strings; parse them back for storage.
    private static long? IdOf(Dictionary<string, object?> row, string key) =>
        row[key] is string text && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    private static long Long(Dictionary<string, object?> row, string key) => Convert.ToInt64(row[key], CultureInfo.InvariantCulture);
    private static int Int(Dictionary<string, object?> row, string key) => Convert.ToInt32(row[key], CultureInfo.InvariantCulture);

    // A boxed row cell as a JSON node: null, number, string, bool or UTC timestamp.
    private static JsonNode? Node(object? value) => value switch
    {
        null or DBNull => null,
        long n => JsonValue.Create(n), int n => JsonValue.Create(n), short n => JsonValue.Create(n), byte n => JsonValue.Create(n),
        bool b => JsonValue.Create(b), string s => JsonValue.Create(s), DateTime t => JsonValue.Create(Iso(t)),
        JsonNode node => node.DeepClone(), _ => JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture))
    };

    /// <summary>Labels of the menu nodes along the submitted breadcrumb path, joined like upstream pathLabels.</summary>
    internal static string Reason(JsonElement menu, JsonElement breadcrumbs)
    {
        if (breadcrumbs.ValueKind != JsonValueKind.Array || !menu.TryGetProperty("nodes", out var nodes)) return "";
        var path = breadcrumbs.EnumerateArray().ToList();
        var labels = new List<string>();
        for (int i = 1; i < path.Count; i++)
        {
            if (!path[i - 1].TryGetInt32(out var parent) || !path[i].TryGetInt32(out var child)) continue;
            if (!nodes.TryGetProperty(parent.ToString(CultureInfo.InvariantCulture), out var node) || !node.TryGetProperty("children", out var children) || children.ValueKind != JsonValueKind.Array) continue;
            foreach (var entry in children.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Array || entry.GetArrayLength() < 2 || !entry[1].TryGetInt32(out var target) || target != child) continue;
                var label = entry[0].GetString();
                if (!string.IsNullOrEmpty(label)) labels.Add(label);
                break;
            }
        }
        return string.Join(" › ", labels);
    }

    private static async Task<Dictionary<string, object?>?> Read(SqlCommand cmd, CancellationToken ct)
    {
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? AccountSql.Row(reader) : null;
    }

    private static async Task<bool> Exists(SqlConnection db, string sql, CancellationToken ct, params (string, object?)[] args)
    {
        await using var cmd = AccountSql.Command(db, sql, null, args);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<bool> IsMember(SqlConnection db, long user, long guild, CancellationToken ct) =>
        await Exists(db, "SELECT TOP (1) 1 FROM dbo.members WHERE id=@u AND guild_id=@g;", ct, ("u", user), ("g", guild));

    private static async Task<JsonObject> ContextEntry(SqlConnection db, long channelId, Dictionary<string, object?> entry, IReadOnlyDictionary<string, string> keys, bool after, CancellationToken ct)
    {
        string content = entry["content"] as string ?? "";
        object? files = entry["files"];
        JsonObject? encrypted = null;
        if (entry["encrypted"] is string envelope && IdOf(entry, "id") is long id)
        {
            DateTime? sent = entry["timestamp"] is DateTimeOffset stamp ? stamp.UtcDateTime : entry["timestamp"] as DateTime?;
            keys.TryGetValue(id.ToString(CultureInfo.InvariantCulture), out var key);
            var opened = await MessageEnvelope.OpenAsync(db, id, channelId, IdOf(entry, "author_id"), sent, entry["nonce"] as string, envelope, key, ct);
            // contextEntry uses the opened text even when verification failed (empty), and only records verified.
            content = opened.Content ?? "";
            files = opened.Files.Count;
            encrypted = new JsonObject { ["verified"] = opened.Verified };
        }
        var node = new JsonObject
        {
            ["id"] = Node(entry["id"]), ["type"] = Node(entry["type"]),
            ["author"] = entry["author_id"] is null ? null : new JsonObject {
                ["id"] = Node(entry["author_id"]), ["username"] = Node(entry["username"]), ["discriminator"] = Node(entry["discriminator"]), ["global_name"] = Node(entry["global_name"]), ["avatar"] = Node(entry["avatar"]) },
            ["content"] = Truncate(content, 2000), ["sent_at"] = Node(entry["timestamp"]),
            ["files"] = Node(files), ["embeds"] = Node(entry["embeds"]), ["after"] = after
        };
        if (encrypted is not null) node["encrypted"] = encrypted;
        return node;
    }

    /// <summary>Resolved report target and snapshot; written to dbo.reports by Create.</summary>
    private sealed record Target(long? GuildId, long? ChannelId, long? MessageId, long? ApplicationId, long? StageInstanceId,
        long? ScheduledEventId, long? ReportedUserId, string? WidgetId, JsonObject? Snapshot, string? VerifiedContent = null);

    internal static async Task<IResult> Create(HttpContext http, string type, JsonElement menu, JsonElement body, SpacebarDatabase database,
        SpacebarSnowflake snowflakes, IConfiguration configuration, CancellationToken ct)
    {
        long reporter = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        // Upstream first counts the reporter's submissions over the last hour.
        await using var recent = AccountSql.Command(db, "SELECT COUNT_BIG(*) FROM dbo.reports WHERE reporter_id=@r AND created_at>DATEADD(hour,-1,SYSUTCDATETIME());", null, ("r", reporter));
        if ((long)(await recent.ExecuteScalarAsync(ct))! >= ReportsPerHour) return Error(429, "You are sending too many reports. Try again later.");

        long? guildClaim = Snowflake(body, "guild_id"), channelClaim = Snowflake(body, "channel_id"), messageClaim = Snowflake(body, "message_id");
        long? applicationClaim = Snowflake(body, "application_id"), stageClaim = Snowflake(body, "stage_instance_id"), eventClaim = Snowflake(body, "guild_scheduled_event_id");
        long? userClaim = Snowflake(body, "reported_user_id") ?? Snowflake(body, "user_id");

        // Each resolver returns the upstream-specific error (UNKNOWN_MESSAGE, UNKNOWN_GUILD, ...) rather than a generic 404.
        var (target, failure) = type switch
        {
            "message" or "first_dm" => await MessageTarget(db, reporter, messageClaim, channelClaim, body, configuration, http.RequestServices, ct),
            "guild" or "guild_discovery" or "guild_directory_entry" => await GuildTarget(db, reporter, type, guildClaim, channelClaim, ct),
            "guild_scheduled_event" => await EventTarget(db, reporter, eventClaim, guildClaim, ct),
            "stage_channel" => await StageTarget(db, reporter, stageClaim, channelClaim, guildClaim, userClaim, ct),
            "application" => await ApplicationTarget(db, applicationClaim, ct),
            _ => await UserTarget(db, reporter, type, userClaim, guildClaim, channelClaim, body, configuration, http.RequestServices, ct)
        };
        if (failure is not null) return failure;
        if (target is null) return Error(404, "Unknown report target");

        if (target.ReportedUserId == reporter) return Error(400, "You can't report yourself.");
        // A guild report's snapshot gains the guild name when the branch above did not set one.
        if (target.GuildId is long gid && target.Snapshot?["name"] is null)
        {
            await using var name = AccountSql.Command(db, "SELECT name FROM dbo.guilds WHERE id=@g;", null, ("g", gid));
            if (await name.ExecuteScalarAsync(ct) is string guildName && target.Snapshot is not null) target.Snapshot["guild_name"] = guildName;
        }

        string breadcrumbs = body.GetProperty("breadcrumbs").GetRawText();
        var elements = new JsonObject();
        if (body.TryGetProperty("elements", out var supplied) && supplied.ValueKind == JsonValueKind.Object)
            foreach (var property in supplied.EnumerateObject().Take(100))
                elements[Truncate(property.Name, 100)] = property.Value.ValueKind == JsonValueKind.Array
                    ? new JsonArray(property.Value.EnumerateArray().Select(v => (JsonNode)JsonValue.Create(Truncate(v.ToString(), 200))).ToArray())
                    : JsonValue.Create(Truncate(property.Value.ToString(), 4000));
        string reason = Reason(menu, body.GetProperty("breadcrumbs"));

        // Upstream folds a resubmission into the reporter's still-open report of the same type and target.
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var duplicate = await FindDuplicate(db, tx, reporter, type, target, ct);
        long id = duplicate ?? snowflakes.Next();
        await using (var save = db.CreateCommand())
        {
            save.Transaction = tx;
            // Nulls are typed to their column types so SQL Server never guesses a conversion for a JSON or id column.
            save.CommandText = duplicate is null ? """
                INSERT INTO dbo.reports (id,type,status,reporter_id,reported_user_id,guild_id,channel_id,message_id,application_id,stage_instance_id,
                  guild_scheduled_event_id,widget_id,reason,breadcrumbs,elements,snapshot)
                VALUES (@id,@type,N'open',@reporter,@user,@guild,@channel,@message,@application,@stage,@event,@widget,@reason,@breadcrumbs,@elements,@snapshot);
                """ : "UPDATE dbo.reports SET breadcrumbs=@breadcrumbs,elements=@elements,reason=@reason,snapshot=@snapshot WHERE id=@id;";
            void Add(string name, SqlDbType type, object? value, int size = 0)
            {
                var p = new SqlParameter(name, type) { Value = value ?? DBNull.Value };
                if (size > 0) p.Size = size;
                if (type == SqlDbType.NVarChar && size == 0) p.Size = -1;
                save.Parameters.Add(p);
            }
            Add("@id", SqlDbType.BigInt, id);
            Add("@type", SqlDbType.NVarChar, type, 32);
            Add("@reporter", SqlDbType.BigInt, reporter);
            Add("@user", SqlDbType.BigInt, target.ReportedUserId);
            Add("@guild", SqlDbType.BigInt, target.GuildId);
            Add("@channel", SqlDbType.BigInt, target.ChannelId);
            Add("@message", SqlDbType.BigInt, target.MessageId);
            Add("@application", SqlDbType.BigInt, target.ApplicationId);
            Add("@stage", SqlDbType.BigInt, target.StageInstanceId);
            Add("@event", SqlDbType.BigInt, target.ScheduledEventId);
            Add("@widget", SqlDbType.NVarChar, target.WidgetId, 64);
            Add("@reason", SqlDbType.NVarChar, reason);
            Add("@breadcrumbs", SqlDbType.NVarChar, breadcrumbs);
            Add("@elements", SqlDbType.NVarChar, elements.ToJsonString());
            Add("@snapshot", SqlDbType.NVarChar, target.Snapshot?.ToJsonString());
            await save.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        // reports.ts actOnVerifiedReport: only a verified encrypted snapshot with content, a reported user and a message.
        if (target.VerifiedContent is { Length: > 0 } verified && target.ReportedUserId is long reported && target.MessageId is long reportedMessage)
        {
            try
            {
                await http.RequestServices.GetRequiredService<InstanceAutomod>().ActOnVerifiedReportAsync(
                    db, id, reported, verified, target.GuildId, target.ChannelId, reportedMessage, ct);
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException)
            {
                // Upstream logs and still returns the stored report.
            }
        }
        return Results.Json(new { report_id = AccountSql.Id(id), id = AccountSql.Id(id) });
    }

    private static async Task<long?> FindDuplicate(SqlConnection db, SqlTransaction tx, long reporter, string type, Target target, CancellationToken ct)
    {
        // Same key as upstream: the message when there is one, otherwise the user/guild/application/widget tuple.
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = target.MessageId is not null
            ? "SELECT TOP (1) id FROM dbo.reports WITH (UPDLOCK,HOLDLOCK) WHERE reporter_id=@r AND type=@t AND status=N'open' AND message_id=@m;"
            : """
            SELECT TOP (1) id FROM dbo.reports WITH (UPDLOCK,HOLDLOCK)
            WHERE reporter_id=@r AND type=@t AND status=N'open' AND reported_user_id IS NOT DISTINCT FROM @u
              AND guild_id IS NOT DISTINCT FROM @g AND application_id IS NOT DISTINCT FROM @a AND widget_id IS NOT DISTINCT FROM @w;
            """;
        // Typed parameters: a NULL must not arrive as nvarchar(1), and widget_id must not be truncated to one character.
        cmd.Parameters.Add("@r", SqlDbType.BigInt).Value = reporter;
        cmd.Parameters.Add("@t", SqlDbType.NVarChar, 32).Value = type;
        cmd.Parameters.Add("@m", SqlDbType.BigInt).Value = (object?)target.MessageId ?? DBNull.Value;
        cmd.Parameters.Add("@u", SqlDbType.BigInt).Value = (object?)target.ReportedUserId ?? DBNull.Value;
        cmd.Parameters.Add("@g", SqlDbType.BigInt).Value = (object?)target.GuildId ?? DBNull.Value;
        cmd.Parameters.Add("@a", SqlDbType.BigInt).Value = (object?)target.ApplicationId ?? DBNull.Value;
        cmd.Parameters.Add("@w", SqlDbType.NVarChar, 64).Value = (object?)target.WidgetId ?? DBNull.Value;
        return await cmd.ExecuteScalarAsync(ct) is long existing ? existing : null;
    }

    private static async Task<(Target? Target, IResult? Error)> MessageTarget(SqlConnection db, long reporter, long? messageId, long? channelId, JsonElement body, IConfiguration configuration, IServiceProvider services, CancellationToken ct)
    {
        if (messageId is not long mid || channelId is not long cid) return (null, UnknownMessage());
        Dictionary<string, object?>? message;
        await using (var lookup = AccountSql.Command(db, """
            SELECT m.id,m.channel_id,m.guild_id,m.author_id,m.content,m.timestamp,m.nonce,m.encrypted,(SELECT COUNT(*) FROM OPENJSON(m.embeds)) embeds,
              (SELECT u.username,u.discriminator,JSON_VALUE(u.data,'$.global_name') AS global_name,u.avatar FROM dbo.users u WHERE u.id=m.author_id FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) author
            FROM dbo.messages m WHERE m.id=@m AND m.channel_id=@c;
            """, null, ("m", mid), ("c", cid)))
            message = await Read(lookup, ct);
        if (message is null || !await ChannelAccess.HasAsync(db, reporter, cid, 0, ct)) return (null, UnknownMessage());

        var snapshot = new JsonObject
        {
            ["author_id"] = Node(message["author_id"]), ["author"] = message["author"] is string authorJson ? JsonNode.Parse(authorJson) : null,
            ["content"] = message["content"] as string ?? "", ["embeds"] = Node(message["embeds"]), ["sent_at"] = Node(message["timestamp"])
        };
        var files = new JsonArray();
        string cdn = Cdn(configuration, services, await ConfigValue(db, "cdn_endpointPublic", ct));
        await using (var attachments = AccountSql.Command(db, "SELECT id,filename,content_type FROM dbo.attachments WHERE message_id=@m ORDER BY id;", null, ("m", mid)))
        {
            await using var reader = await attachments.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                files.Add(new JsonObject { ["id"] = AccountSql.Id(reader.GetInt64(0)), ["filename"] = reader.GetString(1),
                    ["url"] = cdn + "/attachments/" + AccountSql.Id(cid) + "/" + AccountSql.Id(reader.GetInt64(0)) + "/" + Uri.EscapeDataString(reader.GetString(1)),
                    ["content_type"] = reader.IsDBNull(2) ? null : reader.GetString(2) });
        }
        snapshot["attachments"] = files;
        var keys = ContextKeys(body);
        string? verifiedSlur = null;
        if (message["encrypted"] is string envelope)
        {
            // reports.ts: the reporter's e2ee_content_key opens the reported message. A failed
            // check keeps the stored placeholder and records why; it does not reject the report.
            DateTime? sent = message["timestamp"] is DateTimeOffset stamp ? stamp.UtcDateTime : message["timestamp"] as DateTime?;
            var opened = await MessageEnvelope.OpenAsync(db, mid, cid, IdOf(message, "author_id"), sent, message["nonce"] as string, envelope, ContentKey(body), ct);
            snapshot["content"] = opened.Verified ? opened.Content ?? "" : message["content"] as string ?? "";
            snapshot["attachments"] = new JsonArray();
            var encrypted = new JsonObject { ["verified"] = opened.Verified };
            if (opened.Reason is not null) encrypted["reason"] = opened.Reason;
            if (opened.Files.Count > 0) encrypted["files"] = new JsonArray(opened.Files.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray());
            snapshot["encrypted"] = encrypted;
            // reports.ts actOnVerifiedReport runs once the row is stored. The snapshot has to be verified first.
            verifiedSlur = opened.Verified ? opened.Content : null;
        }
        snapshot["context"] = await Context(db, mid, cid, keys, ct);
        return (new Target(IdOf(message, "guild_id"), cid, mid, null, null, null, IdOf(message, "author_id"), null, snapshot, verifiedSlur), null);
    }

    private static string? ContentKey(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty("e2ee_content_key", out var key) && key.ValueKind == JsonValueKind.String ? key.GetString() : null;

    private static Dictionary<string, string> ContextKeys(JsonElement body)
    {
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("e2ee_context_keys", out var map) || map.ValueKind != JsonValueKind.Object) return keys;
        foreach (var property in map.EnumerateObject())
            if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is string value) keys[property.Name] = value;
        return keys;
    }

    private static async Task<JsonArray> Context(SqlConnection db, long messageId, long channelId, IReadOnlyDictionary<string, string> keys, CancellationToken ct)
    {
        // Up to 15 messages before and 10 after the reported one, taken independently like upstream, oldest first.
        const string columns = """
            SELECT TOP (@take) m.id,m.type,m.author_id,m.content,m.timestamp,m.nonce,m.encrypted,(SELECT COUNT(*) FROM OPENJSON(m.embeds)) embeds,(SELECT COUNT(*) FROM dbo.attachments a WHERE a.message_id=m.id) files,
              u.username,u.discriminator,JSON_VALUE(u.data,'$.global_name') AS global_name,u.avatar
            FROM dbo.messages m LEFT JOIN dbo.users u ON u.id=m.author_id WHERE m.channel_id=@c AND m.id {0} @m
            ORDER BY m.id {1};
            """;
        async Task<List<Dictionary<string, object?>>> Rows(int take, string op, string order)
        {
            await using var cmd = AccountSql.Command(db, string.Format(CultureInfo.InvariantCulture, columns, op, order), null, ("c", channelId), ("m", messageId), ("take", take));
            var rows = new List<Dictionary<string, object?>>();
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) rows.Add(AccountSql.Row(reader));
            return rows;
        }
        var before = (await Rows(ContextBefore, "<", "DESC")).AsEnumerable().Reverse();
        var after = await Rows(ContextAfter, ">", "ASC");
        var entries = new JsonArray();
        foreach (var row in before.Concat(after))
            entries.Add(await ContextEntry(db, channelId, row, keys, after.Contains(row), ct));
        return entries;
    }

    private static async Task<string?> ConfigValue(SqlConnection db, string key, CancellationToken ct)
    {
        // dbo.config values are JSON documents; a bare string setting is stored as a JSON string.
        await using var cmd = AccountSql.Command(db, "SELECT [value] FROM dbo.config WHERE [key]=@k;", null, ("k", key));
        var raw = await cmd.ExecuteScalarAsync(ct) as string;
        return raw is not null && JsonNode.Parse(raw) is JsonValue value ? value.GetValue<string>() : null;
    }

    private static async Task<(Target? Target, IResult? Error)> GuildTarget(SqlConnection db, long reporter, string type, long? guildId, long? channelId, CancellationToken ct)
    {
        if (guildId is not long gid) return (null, UnknownGuild());
        await using var lookup = AccountSql.Command(db, "SELECT name,owner_id FROM dbo.guilds WHERE id=@g;", null, ("g", gid));
        var guild = await Read(lookup, ct);
        if (guild is null) return (null, UnknownGuild());
        long? channel = null;
        if (type == "guild_directory_entry")
        {
            if (channelId is not long cid || !await ChannelAccess.HasAsync(db, reporter, cid, 0, ct)) return (null, UnknownChannel());
            channel = cid;
        }
        return (new Target(gid, channel, null, null, null, null, IdOf(guild, "owner_id"), null, new JsonObject { ["name"] = guild["name"]?.ToString() }), null);
    }

    private static async Task<(Target? Target, IResult? Error)> EventTarget(SqlConnection db, long reporter, long? eventId, long? guildClaim, CancellationToken ct)
    {
        if (eventId is not long eid) return (null, Error(404, "Unknown scheduled event"));
        await using var lookup = AccountSql.Command(db, "SELECT guild_id,channel_id,creator_id,name FROM dbo.guild_scheduled_events WHERE id=@e;", null, ("e", eid));
        var row = await Read(lookup, ct);
        if (row is null) return (null, Error(404, "Unknown scheduled event"));
        long guild = Long(row, "guild_id");
        // A supplied guild_id must agree with the event's own guild; the reporter must be a member of it.
        if (guildClaim is long claimed && claimed != guild || !await IsMember(db, reporter, guild, ct)) return (null, Error(404, "Unknown scheduled event"));
        return (new Target(guild, IdOf(row, "channel_id"), null, null, null, eid, IdOf(row, "creator_id"), null, new JsonObject { ["name"] = row["name"]?.ToString() }), null);
    }

    private static async Task<(Target? Target, IResult? Error)> StageTarget(SqlConnection db, long reporter, long? stageId, long? channelClaim, long? guildClaim, long? userClaim, CancellationToken ct)
    {
        if (stageId is not long sid) return (null, Error(404, "Unknown stage instance"));
        await using var lookup = AccountSql.Command(db, "SELECT guild_id,channel_id,topic FROM dbo.stage_instances WHERE id=@s;", null, ("s", sid));
        var row = await Read(lookup, ct);
        if (row is null) return (null, Error(404, "Unknown stage instance"));
        long guild = Long(row, "guild_id"), channel = Long(row, "channel_id");
        if (channelClaim is long cc && cc != channel || guildClaim is long cg && cg != guild || !await ChannelAccess.HasAsync(db, reporter, channel, 0, ct)) return (null, Error(404, "Unknown stage instance"));
        // The reported user is kept only when they are a member of the stage's guild.
        long? reported = userClaim is long ru && await IsMember(db, ru, guild, ct) ? ru : null;
        return (new Target(guild, channel, null, null, sid, null, reported, null, new JsonObject { ["name"] = row["topic"]?.ToString() }), null);
    }

    private static async Task<(Target? Target, IResult? Error)> ApplicationTarget(SqlConnection db, long? applicationId, CancellationToken ct)
    {
        if (applicationId is not long aid) return (null, UnknownApplication());
        await using var lookup = AccountSql.Command(db, "SELECT name,owner_id FROM dbo.applications WHERE id=@a;", null, ("a", aid));
        var row = await Read(lookup, ct);
        // reports.ts attributes the application's owner as the reported user.
        return row is null ? (null, UnknownApplication()) : (new Target(null, null, null, aid, null, null, IdOf(row, "owner_id"), null, new JsonObject { ["name"] = row["name"]?.ToString() }), null);
    }

    private static async Task<(Target? Target, IResult? Error)> UserTarget(SqlConnection db, long reporter, string type, long? userId, long? guildClaim, long? channelClaim, JsonElement body, IConfiguration configuration, IServiceProvider services, CancellationToken ct)
    {
        if (userId is not long uid) return (null, UnknownUser());
        await using var lookup = AccountSql.Command(db, "SELECT id,username,discriminator,JSON_VALUE(data,'$.global_name') AS global_name,avatar,profile_widgets FROM dbo.users WHERE id=@u;", null, ("u", uid));
        var row = await Read(lookup, ct);
        if (row is null) return (null, UnknownUser());
        var snapshot = new JsonObject { ["author"] = JsonSerializer.SerializeToNode(new Dictionary<string, object?>
            { ["id"] = row["id"], ["username"] = row["username"], ["discriminator"] = row["discriminator"], ["global_name"] = row["global_name"], ["avatar"] = row["avatar"] }) };
        long? guild = null, channel = null, widgetApplication = null; string? widgetId = null;
        if (type == "widget")
        {
            // reports.ts: the widget must be one of the reported user's own profile widgets.
            string claimed = body.TryGetProperty("widget_id", out var w) && w.ValueKind == JsonValueKind.String ? Truncate(w.GetString()!, 64) : "";
            var widgets = row["profile_widgets"] is string widgetsJson ? JsonNode.Parse(widgetsJson) as JsonArray : null;
            var widget = widgets?.OfType<JsonObject>().FirstOrDefault(x => x["id"]?.ToString() == claimed);
            widgetId = widget is null ? null : claimed;
            if (widgetId is null) return (null, Error(404, "Unknown profile widget"));
            // An application widget also attributes the report to the application and merges
            // snapshotWidget (what the widget showed the user) into the snapshot.
            if (widget["data"] is JsonObject data && data["type"]?.ToString() == "application" &&
                long.TryParse(data["application_id"]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out long applicationId) && applicationId > 0)
            {
                widgetApplication = applicationId;
                if (await SnapshotWidget(db, applicationId, uid, Cdn(configuration, services, await ConfigValue(db, "cdn_endpointPublic", ct)), ct) is { } widgetSnapshot)
                    foreach (var property in widgetSnapshot) snapshot[property.Key] = property.Value?.DeepClone();
            }
        }
        else if (guildClaim is long gid && await IsMember(db, reporter, gid, ct) && await IsMember(db, uid, gid, ct)) guild = gid;
        // A user report may attach the DM conversation with the reported user when the reporter is a participant.
        if (type == "user" && channelClaim is long cid && await PrivateConversation(db, cid, reporter, uid, snapshot, ContextKeys(body), ct)) channel = cid;
        return (new Target(guild, channel, null, widgetApplication, null, null, uid, widgetId, snapshot), null);
    }

    // ApplicationWidgets.ts snapshotWidget: every text field the reporter's widget showed, with the
    // application's name and the images it referenced. findWidgetApplications only returns an app
    // whose widget config has top, bottom and preview surfaces; a missing identity row still renders
    // the "{{data_key}}" placeholders.
    private static async Task<JsonObject?> SnapshotWidget(SqlConnection db, long applicationId, long userId, string cdn, CancellationToken ct)
    {
        await using var lookup = AccountSql.Command(db, """
            SELECT a.name,c.surfaces,c.assets FROM dbo.applications a
            JOIN dbo.application_widget_configs c ON c.application_id=a.id WHERE a.id=@a;
            """, null, ("a", applicationId));
        var row = await Read(lookup, ct);
        if (row is null || row["surfaces"] is not string surfacesJson ||
            JsonNode.Parse(surfacesJson) is not JsonObject surfaces ||
            surfaces["widget_top"] is not JsonObject || surfaces["widget_bottom"] is not JsonObject || surfaces["add_widget_preview"] is not JsonObject)
            return null;
        await using var identity = AccountSql.Command(db, "SELECT data FROM dbo.application_widget_data WHERE application_id=@a AND user_id=@u;", null,
            ("a", applicationId), ("u", userId));
        var data = await identity.ExecuteScalarAsync(ct) is string dataJson && JsonNode.Parse(dataJson) is JsonObject values ? values : new JsonObject();

        var lines = new List<string>();
        var images = new HashSet<string>(StringComparer.Ordinal);
        foreach (var surface in new[] { "widget_top", "widget_bottom", "mini_profile", "activity_accessory" })
        {
            if (surfaces[surface]?["components"] is not JsonObject components) continue;
            foreach (var component in components.Select(pair => pair.Value).OfType<JsonObject>())
            {
                if (component["fields"] is not JsonObject fields) continue;
                foreach (var raw in fields.Select(pair => pair.Value).OfType<JsonObject>())
                {
                    // A data field with no stored value falls back to its configured fallback field.
                    var field = raw["value_type"]?.ToString() == "data" && data[raw["value"]?.ToString() ?? ""] is null &&
                                raw["fallback"] is JsonObject fallback ? fallback : raw;
                    string value = field["value"]?.ToString() ?? "";
                    switch (field["value_type"]?.ToString())
                    {
                        case "application_asset": images.Add(value); break;
                        case "custom_string": lines.Add(value); break;
                        default: lines.Add(data[value]?.ToString() ?? "{{" + value + "}}"); break;
                    }
                }
            }
        }
        var assets = new JsonArray();
        if (row["assets"] is string assetsJson && JsonNode.Parse(assetsJson) is JsonArray configured)
            foreach (var asset in configured.OfType<JsonObject>())
            {
                string key = asset["key"]?.ToString() ?? "", assetId = asset["asset_id"]?.ToString() ?? "";
                if (!images.Contains(key) || assetId.Length == 0) continue;
                assets.Add(new JsonObject {
                    ["filename"] = key + ".png",
                    ["url"] = cdn.TrimEnd('/') + "/app-assets/" + AccountSql.Id(applicationId) + "/" + assetId + ".png",
                    ["content_type"] = "image/png" });
            }
        return new JsonObject {
            ["name"] = row["name"]?.ToString(),
            ["content"] = string.Join("\n", lines.Distinct(StringComparer.Ordinal)),
            ["attachments"] = assets };
    }

    private static async Task<bool> PrivateConversation(SqlConnection db, long channelId, long reporter, long reported, JsonObject snapshot, IReadOnlyDictionary<string, string> keys, CancellationToken ct)
    {
        await using var lookup = AccountSql.Command(db, """
            SELECT (SELECT COUNT(*) FROM dbo.channels c WHERE c.id=@c AND c.guild_id IS NULL AND c.type IN (1,3)) dm,
              (SELECT COUNT(*) FROM dbo.recipients WHERE channel_id=@c AND user_id=@me) mine,
              (SELECT COUNT(*) FROM dbo.recipients WHERE channel_id=@c AND user_id=@them) theirs,
              (SELECT COUNT(*) FROM dbo.former_recipients WHERE channel_id=@c AND user_id=@them) former;
            """, null, ("c", channelId), ("me", reporter), ("them", reported));
        var row = await Read(lookup, ct);
        // reports.ts: the reporter must be a recipient; the reported user may have left the DM already.
        if (row is null || Int(row, "dm") == 0 || Int(row, "mine") == 0 || (Int(row, "theirs") == 0 && Int(row, "former") == 0)) return false;
        await using var messages = AccountSql.Command(db, """
            SELECT TOP (25) m.id,m.type,m.author_id,m.content,m.timestamp,m.nonce,m.encrypted,(SELECT COUNT(*) FROM OPENJSON(m.embeds)) embeds,
              (SELECT COUNT(*) FROM dbo.attachments a WHERE a.message_id=m.id) files,u.username,u.discriminator,u.avatar
            FROM dbo.messages m LEFT JOIN dbo.users u ON u.id=m.author_id WHERE m.channel_id=@c ORDER BY m.id DESC;
            """, null, ("c", channelId));
        var rows = new List<Dictionary<string, object?>>();
        await using (var reader = await messages.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) rows.Add(AccountSql.Row(reader));
        rows.Reverse();
        var context = new JsonArray();
        foreach (var entry in rows) context.Add(await ContextEntry(db, channelId, entry, keys, false, ct));
        snapshot["context"] = context;
        return true;
    }
}
