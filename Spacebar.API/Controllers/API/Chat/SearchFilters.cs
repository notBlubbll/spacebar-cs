// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss e9d908f3 src/api/util/utility/MessageSearch.ts: the structured
// message-search filters shared by GET .../messages/search (MessageReads.cs) and
// POST .../messages/search/tabs (SearchTabs.cs).
using System.Text;
using System.Text.Json.Nodes;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    private sealed record SearchOptions(
        List<string> Words, List<string> AuthorTypes, bool? MentionEveryone,
        List<string> Has, bool? Pinned, bool IncludeNsfw);

    // MessageSearch.bool: only the JSON boolean true or the string "true" are true.
    private static bool? SearchBool(string? raw) => raw is null ? null : raw == "true";

    private static bool? SearchBool(JsonObject q, string key) => q.ContainsKey(key) ? BoolValue(q[key]) : null;

    private static bool BoolValue(JsonNode? node) => node switch
    {
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<string>(out var s) => s == "true",
        _ => false,
    };

    // MessageSearch.list: an array keeps every entry, a single value becomes a one-item list,
    // empty strings are dropped.
    private static List<string> SearchList(IEnumerable<string?> values) =>
        values.Select(v => v ?? "").Where(v => v.Length != 0).ToList();

    private static List<string> JsonSearchList(JsonObject q, string key) => q[key] switch
    {
        null => [],
        JsonArray a => SearchList(a.Select(x => x?.ToString())),
        var v => SearchList([v.ToString()]),
    };

    private static bool IncludeNsfw(Request r, bool fallback)
    {
        var raw = r.Query("include_nsfw");
        return raw is null ? fallback : SearchBool(raw) ?? false;
    }

    private static string LikeEscape(string word) =>
        word.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static SearchOptions QuerySearchOptions(Request r, bool includeNsfwDefault) => new(
        (r.Query("content") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList(),
        SearchList(r.Http.Request.Query["author_type"].Select(x => (string?)x)),
        SearchBool(r.Query("mention_everyone")),
        SearchList(r.Http.Request.Query["has"].Select(x => (string?)x)),
        SearchBool(r.Query("pinned")),
        IncludeNsfw(r, includeNsfwDefault));

    private static SearchOptions JsonSearchOptions(JsonObject q, bool includeNsfwDefault) => new(
        (Text(q, "content") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList(),
        JsonSearchList(q, "author_type"),
        SearchBool(q, "mention_everyone"),
        JsonSearchList(q, "has"),
        SearchBool(q, "pinned"),
        q.ContainsKey("include_nsfw") ? BoolValue(q["include_nsfw"]) : includeNsfwDefault);

    // hasFilters(): the SQL behind each has: value, keyed like upstream.
    private static string? HasFilter(string name) => name switch
    {
        "link" => "(m.content LIKE '%http://%' OR m.content LIKE '%https://%')",
        "embed" => "EXISTS (SELECT 1 FROM OPENJSON(CASE WHEN ISJSON(m.embeds)=1 THEN m.embeds ELSE N'[]' END))",
        "file" => "EXISTS (SELECT 1 FROM dbo.attachments a WHERE a.message_id=m.id)",
        "image" => "(EXISTS (SELECT 1 FROM dbo.attachments a WHERE a.message_id=m.id AND a.content_type LIKE 'image/%') OR " +
                   "EXISTS (SELECT 1 FROM OPENJSON(CASE WHEN ISJSON(m.embeds)=1 THEN m.embeds ELSE N'[]' END) WITH (type nvarchar(64) '$.type') e WHERE e.type IN ('image','gifv')))",
        "video" => "(EXISTS (SELECT 1 FROM dbo.attachments a WHERE a.message_id=m.id AND a.content_type LIKE 'video/%') OR " +
                   "EXISTS (SELECT 1 FROM OPENJSON(CASE WHEN ISJSON(m.embeds)=1 THEN m.embeds ELSE N'[]' END) WITH (type nvarchar(64) '$.type') e WHERE e.type='video'))",
        "sound" => "EXISTS (SELECT 1 FROM dbo.attachments a WHERE a.message_id=m.id AND a.content_type LIKE 'audio/%')",
        "sticker" => "EXISTS (SELECT 1 FROM dbo.message_stickers s WHERE s.message_id=m.id)",
        "poll" => "m.poll IS NOT NULL",
        "forward" => "JSON_VALUE(m.message_reference,'$.type')='1'",
        "snapshot" => "EXISTS (SELECT 1 FROM OPENJSON(CASE WHEN ISJSON(m.message_snapshots)=1 THEN m.message_snapshots ELSE N'[]' END))",
        _ => null,
    };

    private static string? AuthorTypeFilter(string kind) => kind switch
    {
        "webhook" => "m.webhook_id IS NOT NULL",
        "bot" => "EXISTS (SELECT 1 FROM dbo.users u WHERE u.id=m.author_id AND u.bot=1) AND m.webhook_id IS NULL",
        "user" => "EXISTS (SELECT 1 FROM dbo.users u WHERE u.id=m.author_id AND u.bot=0) AND m.webhook_id IS NULL",
        _ => null,
    };

    // MessageSearch.ts:124-131: the mentions filter matches an explicit user mention or an
    // @everyone message only; role mentions are not expanded to their members (CHAT-S01).
    // Shared by the GET search (MessageReads.cs) and the POST tabs search (SearchTabs.cs);
    // both bind @mentions as a JSON array of user ids.
    private static string MentionsCondition() =>
        " AND (@mentions=N'[]' OR m.mention_everyone=1 OR EXISTS (" +
        "SELECT 1 FROM dbo.message_user_mentions u JOIN OPENJSON(@mentions) WITH (id bigint '$') j ON j.id=u.user_id WHERE u.message_id=m.id))";

    // searchMessages' WHERE additions after the channel list: searchable types, every content
    // word, author_type, mentions-everyone, has, pinned and the nsfw channel gate.
    private static (string Sql, List<(string Name, object? Value)> Args) SearchConditions(SearchOptions o)
    {
        var sql = new StringBuilder(" AND m.type IN (0,19,20,23)");
        var args = new List<(string, object?)>();
        for (int i = 0; i < o.Words.Count; i++)
        {
            sql.Append($" AND m.content LIKE @sw{i} ESCAPE '\\'");
            args.Add(($"@sw{i}", "%" + LikeEscape(o.Words[i]) + "%"));
        }
        foreach (var type in o.AuthorTypes)
        {
            var negate = type.StartsWith('-');
            var clause = AuthorTypeFilter(negate ? type[1..] : type);
            if (clause != null) sql.Append(negate ? $" AND NOT ({clause})" : $" AND ({clause})");
        }
        if (o.MentionEveryone is bool everyone)
        {
            sql.Append(" AND ISNULL(m.mention_everyone,0)=@sEveryone");
            args.Add(("@sEveryone", everyone ? 1 : 0));
        }
        var wanted = o.Has.Where(x => !x.StartsWith('-')).Select(x => HasFilter(x)).OfType<string>().ToList();
        if (wanted.Count != 0) sql.Append($" AND ({string.Join(" OR ", wanted)})");
        foreach (var clause in o.Has.Where(x => x.StartsWith('-')).Select(x => HasFilter(x[1..])).OfType<string>())
            sql.Append($" AND NOT ({clause})");
        if (o.Pinned is bool pinned) sql.Append(pinned ? " AND m.pinned_at IS NOT NULL" : " AND m.pinned_at IS NULL");
        if (!o.IncludeNsfw) sql.Append(" AND NOT EXISTS (SELECT 1 FROM dbo.channels sc WHERE sc.id=m.channel_id AND sc.nsfw=1)");
        return (sql.ToString(), args);
    }
}
