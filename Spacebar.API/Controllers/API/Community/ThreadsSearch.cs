// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    // Threads inherit their parent's channel ACL. The extra visibility condition is the same
    // private-thread membership/manager test as ChannelAccess.BitsAsync. Filter before counting or paging.
    private const string VisibleChildThread = """
        c.parent_id=@c AND c.guild_id=@g AND c.type IN (10,11,12) AND (c.type<>12 OR @manager=1 OR EXISTS
          (SELECT 1 FROM dbo.thread_members t JOIN dbo.members m ON m.[index]=t.member_idx WHERE t.id=c.id AND m.id=@u AND m.guild_id=c.guild_id))
        """;
    private static async Task<IResult> SearchThreads(Request r)
    {
        var parent = await ThreadParent(r);
        if (!await r.Has(parent, History)) return Results.Json(new { threads = Array.Empty<object>(), members = Array.Empty<object>(),
            first_messages = Array.Empty<object>(), most_recent_messages = Array.Empty<object>(), total_results = 0, has_more = false });
        // discord-oss threads.ts clamps paging instead of rejecting it:
        // take = min(max(Number(limit) || 25, 1), 25), skip = max(Number(offset) || 0, 0).
        static int? Parsed(string? raw) => int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : null;
        int limit = Parsed(r.Query("limit")) is int requested && requested != 0 ? Math.Clamp(requested, 1, 25) : 25;
        int offset = Math.Max(Parsed(r.Query("offset")) ?? 0, 0);
        // The upstream sort key is a bigint (thread id, last message id or archive instant); relevance
        // falls through to the last-message default.
        string sort = r.Query("sort_by") switch
        {
            "creation_time" => "c.id",
            "archive_time" => "TRY_CONVERT(datetime2(6),JSON_VALUE(c.thread_metadata,'$.archive_timestamp'))",
            null or "last_message_time" or "relevance" => "CASE WHEN c.last_message_id IS NULL THEN c.id ELSE c.last_message_id END",
            _ => throw Invalid("Invalid sort_by")
        };
        string order = r.Query("sort_order") switch { null or "desc" => "DESC", "asc" => "ASC", _ => throw Invalid("Invalid sort_order") };
        string? archived = r.Query("archived") switch { null => null, "true" => "true", "false" => "false", _ => throw Invalid("Invalid archived") };
        long[] tags = (r.Query("tag") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(t => Snowflake(t, "tag")).Distinct().ToArray();
        bool matchAll = r.Query("tag_setting") switch { null or "match_some" or "match_any" => false, "match_all" => true, _ => throw Invalid("Invalid tag_setting") };
        string? name = r.Query("name");
        if (name?.Length > 100 || tags.Length > 20) throw Invalid("Invalid thread search");
        const string predicate = VisibleChildThread + """
             AND (@name IS NULL OR CHARINDEX(@name,c.name)>0)
             AND (@archived IS NULL OR JSON_VALUE(c.thread_metadata,'$.archived')=@archived)
             AND (@min IS NULL OR c.id>@min) AND (@max IS NULL OR c.id<@max)
             AND (@tagCount=0 OR (SELECT COUNT(DISTINCT requested.value) FROM OPENJSON(@tags) requested
               JOIN OPENJSON(c.applied_tags) actual ON actual.value=requested.value)>=@required)
            """;
        var args = new (string, object?)[] { ("@c", parent.Id), ("@g", parent.Guild), ("@u", r.User), ("@manager", await r.Has(parent, GuildPerm.Threads)),
            ("@name", name), ("@archived", archived), ("@min", QueryId(r, "min_id")), ("@max", QueryId(r, "max_id")), ("@tags", Ids(tags)),
            ("@tagCount", tags.Length), ("@required", matchAll ? tags.Length : 1), ("@offset", offset), ("@limit", limit) };
        int total = Convert.ToInt32(await r.Scalar("SELECT COUNT(*) FROM dbo.channels c WHERE " + predicate, args));
        // The id tie-breaker is only needed when the primary key is not already the id.
        string ordering = sort == "c.id" ? $"c.id {order}" : $"{sort} {order},c.id {order}";
        var ids = await r.Rows($"SELECT c.id FROM dbo.channels c WHERE {predicate} ORDER BY {ordering} OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY", row => row.GetInt64(0), args);
        var threads = new List<GuildRow>();
        foreach (long id in ids) threads.Add(await GuildEndpoints.ThreadChannel(r.ThreadGuild, id));
        // threadSearchExtras: each thread carries its owner (public member, @everyone role removed).
        long? Column(GuildRow row, string key) => row[key] is null ? null : Convert.ToInt64(row[key], CultureInfo.InvariantCulture);
        var ownerIds = threads.Select(t => Column(t, "owner_id")).Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToArray();
        var owners = await GuildEndpoints.ThreadMemberRows(r.ThreadGuild, parent.Guild!.Value, ownerIds);
        foreach (var thread in threads)
        {
            var owner = owners.GetValueOrDefault(Column(thread, "owner_id") ?? 0);
            thread["owner"] = owner == null ? null : JsonSerializer.SerializeToNode(PublicThreadOwner(owner, parent.Guild!.Value));
        }
        var members = await r.Rows(ThreadMemberSelect + " WHERE m.guild_id=@g AND m.id=@u AND t.id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@ids))",
            ReadThreadMember, ("@g", parent.Guild), ("@u", r.User), ("@ids", Ids(ids)));
        var lastIds = threads.Select(t => Column(t, "last_message_id")).Where(id => id.HasValue && !ids.Contains(id.Value)).Select(id => id!.Value).Distinct().ToArray();
        var firsts = await Task.WhenAll((await LoadMessages(r, ids, ids)).Select(m => ForViewer(r, m, r.User)));
        JsonObject[] lasts = lastIds.Length == 0 ? [] : await Task.WhenAll((await LoadMessages(r, lastIds, ids)).Select(m => ForViewer(r, m, r.User)));
        return Results.Json(new { threads, members, first_messages = firsts, most_recent_messages = lasts, total_results = total,
            has_more = offset + threads.Count < total });
    }

    private static async Task<IResult> ThreadPostData(Request r)
    {
        var parent = await ThreadParent(r);
        await r.Require(parent, History);
        var body = await r.Body();
        if (r.Uploads.Count != 0 || body["thread_ids"] is not JsonArray requested || requested.Count > 100) throw Invalid("Invalid thread_ids");
        var ids = requested.Select(v => Snowflake(v?.ToString(), "thread_ids")).Distinct().ToArray();
        // Same visibility gate as every other thread read in this file (private threads stay scoped).
        var visible = await r.Rows("SELECT c.id,c.owner_id,c.last_message_id FROM dbo.channels c WHERE " + VisibleChildThread + " AND c.id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@ids))",
            row => (Id: row.GetInt64(0), Owner: Long(row, 1), Last: Long(row, 2)), ("@ids", Ids(ids)), ("@c", parent.Id), ("@g", parent.Guild), ("@u", r.User), ("@manager", await r.Has(parent, GuildPerm.Threads)));
        var threadIds = visible.Select(t => t.Id).ToArray();
        // post-data.ts loads the thread starters and then the distinct last_message_ids separately and
        // folds them into one id->message map in that order (a last message wins on an id clash).
        var lastIds = visible.Select(t => t.Last).Where(id => id.HasValue && !threadIds.Contains(id.Value)).Select(id => id!.Value).Distinct().ToArray();
        var firsts = (await LoadMessages(r, threadIds, threadIds)).Where(m => Equals(m["id"]?.ToString(), m["channel_id"]?.ToString())).ToList();
        var lasts = lastIds.Length == 0 ? [] : (await LoadMessages(r, lastIds, threadIds)).ToList();
        var messages = new Dictionary<string, JsonObject>();
        foreach (var message in firsts.Concat(lasts)) messages[message["id"]!.ToString()] = message;
        var owners = await GuildEndpoints.ThreadMemberRows(r.ThreadGuild, parent.Guild!.Value, visible.Where(t => t.Owner.HasValue).Select(t => t.Owner!.Value));
        var threads = new Dictionary<string, object>();
        foreach (var (id, owner, lastId) in visible)
        {
            messages.TryGetValue(Id(id), out var first);
            var last = lastId is long lastSnowflake ? messages.GetValueOrDefault(Id(lastSnowflake)) : null;
            var ownerRow = owner is long u ? owners.GetValueOrDefault(u) : null;
            threads[Id(id)] = new
            {
                owner = ownerRow == null ? null : PublicThreadOwner(ownerRow, parent.Guild.Value),
                first_message = first == null ? null : await ForViewer(r, first, r.User),
                most_recent_message = last == null || Equals(last["id"]?.ToString(), Id(id)) ? null : await ForViewer(r, last, r.User)
            };
        }
        return Results.Json(new { threads });
    }

    // post-data.ts owner projection: toPublicMember() with the @everyone role removed from roles.
    private static GuildRow PublicThreadOwner(GuildRow owner, long guild)
    {
        if (owner["roles"] is JsonElement roles && roles.ValueKind == JsonValueKind.Array)
            owner["roles"] = JsonSerializer.SerializeToElement(roles.EnumerateArray()
                .Select(role => role.GetString()).Where(role => role != null && role != Id(guild)).ToArray());
        return owner;
    }
}
