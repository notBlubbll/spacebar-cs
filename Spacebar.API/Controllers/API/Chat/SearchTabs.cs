// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss-full 5ca66ac39edc4083cf2c20243ae1d5972e2a2577:
//   src/api/routes/channels/#channel_id/messages/search.ts   (POST "/tabs")
//   src/api/routes/guilds/#guild_id/messages/search.ts        (POST "/tabs")
//   src/api/routes/users/@me/messages/search.ts                (POST "/tabs", no GET equivalent)
//   src/api/util/utility/MessageSearch.ts (searchTabs/searchMessages/searchResponse)
//
// Channel resolution and the final message projection/reply-filling reuse the exact same primitives
// as the existing GET .../messages/search route in Chat/MessageReads.cs (VisibleMessage, Ids,
// LoadMessages, ForViewer -- all shared private members of this same partial class). The WHERE-filter
// predicate itself is necessarily re-expressed here (body JSON per tab instead of one query string):
// Chat/MessageReads.cs is an existing file outside this slice's owned list and may not be edited to
// extract it into a shared helper. See .opencode-findings/calls-search-implementation.md.
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    private const int MaxSearchTabs = 10;

    public static void MapSearchTabs(this WebApplication app)
    {
        const string channel = "/api/channels/{channelId}";
        void Map(string verb, string path, Func<Request, Task<IResult>> handle) =>
            app.MapMethods(path, [verb], (Func<HttpContext, Task<IResult>>)(http => Run(http, handle)));

        Map("POST", channel + "/messages/search/tabs", SearchChannelTabs);
        Map("POST", "/api/guilds/{guildId}/messages/search/tabs", SearchGuildTabs);
        Map("POST", "/api/users/@me/messages/search/tabs", SearchDmTabs);
    }

    private static async Task<IResult> SearchChannelTabs(Request r)
    {
        var ch = await r.GetChannel();
        if (!await r.Has(ch, History)) throw Denied();
        return await RunSearchTabs(r, [ch.Id], await r.Body(), true);
    }

    private static async Task<IResult> SearchGuildTabs(Request r)
    {
        long guild = r.RouteId("guildId");
        // POST runs inside ChatEndpoints.Run's ambient TransactionScope: EfChatReads.Context(r.Services)
        // would resolve a SECOND SqlConnection via DI and auto-enlist it, promoting to MSDTC (not
        // configured in this environment or CI). Bound(r.Db) reuses the request's own connection instead,
        // same as every write-path EF probe elsewhere in Chat/** (e.g. MessageWrites.cs, DirectMessages.cs).
        await using var ef = EfChatReads.Bound(r.Db);
        if (!await EfChatReads.GuildSearchAccess(ef, r.Ct, guild, r.User)) throw Denied();
        var body = await r.Body();
        var requested = ArrayField(body, "channel_ids").Select(x => Snowflake(x?.ToString(), "channel_ids")).Distinct().ToList();
        var candidates = requested.Count > 0 ? requested : await ef.Channels.Where(c => c.GuildId == guild).Select(c => c.Id).ToListAsync(r.Ct);
        var memo = new ChannelAccess.LoopCache();
        var channels = new List<long>();
        foreach (var id in candidates)
        {
            Channel candidate;
            try { candidate = await r.GetChannel(id, memo); }
            catch (ChatError e) when (requested.Count == 0 && e.Status is 403 or 404) { continue; }
            if (candidate.Guild != guild) throw Denied();
            if (await r.Has(candidate, History, memo, null)) channels.Add(candidate.Id);
        }
        return await RunSearchTabs(r, channels, body, false);
    }

    private static async Task<IResult> SearchDmTabs(Request r)
    {
        var body = await r.Body();
        var requested = ArrayField(body, "channel_ids").Select(x => Snowflake(x?.ToString(), "channel_ids")).Distinct().ToArray();
        await using var ef = EfChatReads.Bound(r.Db); // see SearchGuildTabs: same-connection rule for POST.
        var query = ef.Recipients.Where(rc => rc.UserId == r.User);
        if (requested.Length > 0) query = query.Where(rc => requested.Contains(rc.ChannelId));
        var channels = await query.Select(rc => rc.ChannelId).Distinct().ToListAsync(r.Ct);
        return await RunSearchTabs(r, channels, body, true);
    }

    private static async Task<IResult> RunSearchTabs(Request r, List<long> channels, JsonObject body, bool includeNsfwDefault)
    {
        if (body["tabs"] is not JsonObject tabsBody) throw Invalid("tabs must be an object");
        if (tabsBody.Count > MaxSearchTabs) throw new ChatError(422, 50035, "search must contain at most 10 tabs");
        var tabs = new JsonObject();
        foreach (var (name, value) in tabsBody)
        {
            var (messages, total) = await TabSearch(r, channels, value as JsonObject ?? [], includeNsfwDefault);
            tabs[name] = new JsonObject
            {
                ["analytics_id"] = null,
                ["doing_deep_historical_index"] = false,
                ["total_results"] = total,
                ["messages"] = new JsonArray(messages.Select(m => { m["hit"] = true; return (JsonNode)new JsonArray(m.DeepClone()); }).ToArray()),
                ["threads"] = new JsonArray(),
                ["members"] = new JsonArray(),
                ["cursor"] = null,
            };
        }
        return Results.Json(new JsonObject { ["tabs"] = tabs, ["analytics_id"] = null, ["doing_deep_historical_index"] = false });
    }

    private static async Task<(List<JsonObject> Messages, long Total)> TabSearch(Request r, List<long> channels, JsonObject q, bool includeNsfwDefault)
    {
        // searchMessages validates instead of clamping (422 on an out-of-range page).
        var limit = Integer(q, "limit", 25);
        if (limit is < 1 or > 100) throw new ChatError(422, 50035, "limit must be between 1 and 100");
        var offset = Integer(q, "offset", 0);
        if (offset is < 0 or > 5000) throw new ChatError(422, 50035, "offset must be an integer between 0 and 5000");
        var order = (Text(q, "sort_order") ?? "desc").ToLowerInvariant() switch
        {
            "desc" => "DESC", "asc" => "ASC", _ => throw Invalid("sort_order must be desc or asc")
        };
        var authors = ArrayField(q, "author_id").Select(x => Snowflake(x?.ToString(), "author_id")).Distinct().ToList();
        var mentions = ArrayField(q, "mentions").Select(x => Snowflake(x?.ToString(), "mentions")).Distinct().ToList();
        long? min = q["min_id"] is JsonNode mn ? Snowflake(mn.ToString(), "min_id", true) : null;
        long? max = q["max_id"] is JsonNode mx ? Snowflake(mx.ToString(), "max_id", true) : null;
        var content = Text(q, "content");
        if (content is { Length: > 8000 }) throw Invalid("Search text exceeds the SQL Server search limit");
        // MessageSearch.searchMessages: structured filters shared with the GET route.
        var (conditions, conditionArgs) = SearchConditions(JsonSearchOptions(q, includeNsfwDefault));

        if (channels.Count == 0) return ([], 0);
        string filter = $"""
            FROM dbo.messages m WHERE {VisibleMessage}
            AND m.channel_id IN (SELECT id FROM OPENJSON(@channels) WITH (id bigint '$'))
            AND (@authors=N'[]' OR m.author_id IN (SELECT id FROM OPENJSON(@authors) WITH (id bigint '$')))
            AND (@min IS NULL OR m.id>@min)
            AND (@max IS NULL OR m.id<@max)
            AND (@mentions=N'[]' OR m.mention_everyone=1 OR EXISTS (
                SELECT 1 FROM dbo.message_user_mentions u JOIN OPENJSON(@mentions) WITH (id bigint '$') j ON j.id=u.user_id WHERE u.message_id=m.id)
                OR EXISTS (SELECT 1 FROM dbo.message_role_mentions mr JOIN dbo.member_roles rr ON rr.role_id=mr.role_id
                    JOIN dbo.members mb ON mb.[index]=rr.[index] JOIN OPENJSON(@mentions) WITH (id bigint '$') j ON j.id=mb.id
                    WHERE mr.message_id=m.id AND mb.guild_id=m.guild_id))
            {conditions}
            """;
        (string, object?)[] args = [("@channels", Ids(channels)), ("@authors", Ids(authors)), ("@mentions", Ids(mentions)),
            ("@min", min), ("@max", max), .. conditionArgs];
        var count = Math.Min(Convert.ToInt64(await r.Scalar("SELECT COUNT_BIG(*) " + filter, args) ?? 0L), 10000);
        var page = await r.Rows($"SELECT m.id {filter} ORDER BY m.id {order} OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY",
            row => row.GetInt64(0), [.. args, ("@offset", offset), ("@limit", limit)]);
        var messages = await ForViewer(r, await LoadMessages(r, page, channels, false));
        return (messages, count);
    }
}
