// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord docs parity: pages/resources/ai.mdx
// (https://docs.discord.food/resources/ai, discord-userdoccers master), consolidated from
// Docs/AiDocGaps.cs.
//
// RouteHeader inventory on that page, all filled here:
//   POST /ai/translate                      -> { content }   (content 1-2000, locale 1-10)
//   POST /ai/title                          -> { title }
//   POST /ai/fix-grammar                    -> { content }
//   POST /ai/summarize-thread/{channel.id}   -> 204 empty, READ_MESSAGE_HISTORY required,
//                                              optional { ephemeral }
//
// The canary hub (Extras/MissingClientRoutes.cs) already maps every /api/ai/* template for every
// method, but with placeholder shapes: { text, ... } instead of { content }, and a 200 JSON body
// for summarize-thread where the docs specify an empty 204. RegisterConjureMissing swaps in
// these handlers for POST (the documented method) instead of mapping duplicate routes, so the
// hub keeps its placeholder handlers for every other method.
//
// No AI model provider is configured on this host, so every handler is deterministic and local:
//   translate    - the source content is returned unchanged, which the docs define as the
//                  fallback when the AI cannot translate the message.
//   title        - the first sentence of the content, capped at 100 characters.
//   fix-grammar  - collapsed whitespace, capitalized first letter, terminal punctuation.
//   summarize    - a short extractive summary of the latest messages, posted in the thread; an
//                  ephemeral summary is flagged (1 << 6) and delivered only to the requester.
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{
    // POST is the documented method; every other method keeps the hub's placeholder handler.
    private static Task<IResult> AiDocPost(HttpContext http, Func<HttpContext, Task<IResult>> documented, Func<HttpContext, Task<IResult>> legacy) =>
        HttpMethods.IsPost(http.Request.Method) ? documented(http) : legacy(http);

    // The documented thread id is a snowflake; the hub template is unconstrained, so a
    // non-numeric id keeps the hub handler (the old {id:long} route never matched those).
    private static Task<IResult> AiDocSummarizeThread(HttpContext http) =>
        HttpMethods.IsPost(http.Request.Method)
        && long.TryParse(RouteValue(http, "id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
            ? SummarizeThread(http) : AiSummarizeThread(http);

    private static async Task<long?> AiDocUser(HttpContext http) =>
        await http.RequestServices.GetRequiredService<SpacebarSessions>()
            .FindUserAsync(http.Request.Headers.Authorization.ToString(), http.RequestAborted);

    private static IResult Unauthorized() =>
        Results.Json(new { code = 0, message = "401: Unauthorized" }, statusCode: 401);

    private static async Task<JsonElement> Body(HttpContext http)
    {
        if (http.Request.ContentLength == 0) return default;
        try
        {
            using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            return document.RootElement.Clone();
        }
        catch (JsonException) { return default; }
    }

    private static IResult Invalid(string field, string code, string message) =>
        Results.Json(new
        {
            code = 50035,
            message = "Invalid Form Body",
            errors = new Dictionary<string, object>
            {
                [field] = new { _errors = new[] { new { code, message } } }
            }
        }, statusCode: 400);

    private static IResult? Content(JsonElement body, out string content)
    {
        content = "";
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("content", out var node) ||
            node.ValueKind != JsonValueKind.String)
            return Invalid("content", "BASE_TYPE_REQUIRED", "This field is required");
        content = node.GetString() ?? "";
        if (content.Length == 0) return Invalid("content", "BASE_TYPE_MIN_LENGTH", "Must be 1 or more in length.");
        if (content.Length > 2000) return Invalid("content", "BASE_TYPE_MAX_LENGTH", "Must be 2000 or fewer in length.");
        return null;
    }

    // POST /ai/translate: {"content": string, "locale": string} (or text/target_language).
    private static async Task<IResult> Translate(HttpContext http)
    {
        if (await AiDocUser(http) is null) return Unauthorized();
        var body = await Body(http);
        string content = "";
        IResult? invalid = null;
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("text", out var textNode) && textNode.ValueKind == JsonValueKind.String)
            content = textNode.GetString()!;
        else if (Content(body, out content) is { } contentInvalid)
            invalid = contentInvalid;
        if (invalid is not null) return invalid;
        string? locale = null;
        if (body.ValueKind == JsonValueKind.Object)
        {
            if (body.TryGetProperty("target_language", out var targetNode) && targetNode.ValueKind == JsonValueKind.String)
                locale = targetNode.GetString();
            else if (body.TryGetProperty("locale", out var localeNode) && localeNode.ValueKind == JsonValueKind.String)
                locale = localeNode.GetString();
        }
        if (locale is null) return Invalid("locale", "BASE_TYPE_REQUIRED", "This field is required");
        if (locale.Length == 0) return Invalid("locale", "BASE_TYPE_MIN_LENGTH", "Must be 1 or more in length.");
        if (locale.Length > 10) return Invalid("locale", "BASE_TYPE_MAX_LENGTH", "Must be 10 or fewer in length.");
        // No translation model is configured; the documented fallback is the original content.
        return Results.Json(new { content, text = content, source_language = "en", target_language = locale, translated = false });
    }

    // POST /ai/title: {"content": string} -> {"title": string}.
    private static async Task<IResult> Title(HttpContext http)
    {
        if (await AiDocUser(http) is null) return Unauthorized();
        var body = await Body(http);
        string content = "";
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("text", out var textNode) && textNode.ValueKind == JsonValueKind.String)
            content = textNode.GetString()!;
        else if (Content(body, out content) is { } invalid)
            return invalid;
        var first = content.Split(['.', '!', '?', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? content;
        var title = first.Length <= 100 ? first : first[..99].TrimEnd() + "\u2026";
        return Results.Json(new { title });
    }

    // POST /ai/fix-grammar: {"content": string} or {"text": string} -> both keys back.
    private static async Task<IResult> FixGrammar(HttpContext http)
    {
        if (await AiDocUser(http) is null) return Unauthorized();
        var body = await Body(http);
        string content = "";
        IResult? invalid = null;
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("text", out var textNode) && textNode.ValueKind == JsonValueKind.String)
            content = textNode.GetString()!;
        else if (Content(body, out content) is { } contentInvalid)
            invalid = contentInvalid;
        if (invalid is not null) return invalid;
        var words = content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var fixedText = words.Length > 0 ? string.Join(' ', words) : content.Trim();
        if (fixedText.Length > 0)
        {
            fixedText = char.ToUpperInvariant(fixedText[0]) + fixedText[1..];
            if (fixedText[^1] is not ('.' or '!' or '?')) fixedText += ".";
        }
        return Results.Json(new { content = fixedText, text = fixedText });
    }

    // POST /ai/summarize-thread/{channel.id}: {"ephemeral"?: boolean} -> 204 empty.
    // Requires READ_MESSAGE_HISTORY (and VIEW_CHANNEL) on the thread.
    private static async Task<IResult> SummarizeThread(HttpContext http)
    {
        if (await AiDocUser(http) is not long user) return Unauthorized();
        if (!long.TryParse(http.Request.RouteValues["id"]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var channelId))
            return Invalid("channel_id", "BASE_TYPE_SNOWFLAKE", "Value is not a valid snowflake.");
        var body = await Body(http);
        var ephemeral = false;
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("ephemeral", out var ephemeralNode) &&
            ephemeralNode.ValueKind != JsonValueKind.Null)
        {
            if (ephemeralNode.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return Invalid("ephemeral", "BASE_TYPE_BOOL", "Expected a boolean.");
            ephemeral = ephemeralNode.GetBoolean();
        }

        var ct = http.RequestAborted;
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        long? guildId = null;
        int? channelType = null;
        await using (var probe = AccountSql.Command(db, "SELECT guild_id, type FROM dbo.channels WHERE id=@c;", null, ("c", channelId)))
        await using (var reader = await probe.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                guildId = reader.IsDBNull(0) ? null : reader.GetInt64(0);
                channelType = reader.GetInt32(1);
            }
        }
        if (channelType is null) return Results.Json(new { code = 10003, message = "Unknown Channel" }, statusCode: 404);

        // Report the two documented failures distinctly: 50001 when the channel itself is not
        // visible, 50013 when it is visible but READ_MESSAGE_HISTORY is denied.
        var bits = await ChannelAccess.BitsAsync(new GuildStore(db, null, ct), user, channelId);
        if ((bits & GuildPerm.View) == 0) return Results.Json(new { code = 50001, message = "Missing Access" }, statusCode: 403);
        if ((bits & GuildPerm.History) == 0) return Results.Json(new { code = 50013, message = "Missing Permissions" }, statusCode: 403);

        var summary = await Summarize(db, channelId, ct);
        var messageId = http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next();
        var flags = ephemeral ? 1 << 6 : 0;
        await using (var insert = AccountSql.Command(db, """
            INSERT INTO dbo.messages (id, channel_id, guild_id, author_id, type, content, embeds, reactions, tts, mention_everyone, flags)
            VALUES (@id, @c, @g, @u, 0, @text, N'[]', N'[]', 0, 0, @flags);
            UPDATE dbo.channels SET last_message_id = CASE WHEN last_message_id > @id THEN last_message_id ELSE @id END WHERE id=@c;
            """, null, ("id", messageId), ("c", channelId), ("g", (object?)guildId ?? DBNull.Value), ("u", user),
            ("text", summary), ("flags", flags)))
            await insert.ExecuteNonQueryAsync(ct);

        // Project the committed row exactly like a REST message and fan it out: an ephemeral
        // summary is only delivered to the requester, a saved one to the channel's audience.
        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        try
        {
            var projected = await ChatEndpoints.GatewayMostRecentMessages(http, db, user, [messageId], [channelId]);
            if (projected.Count > 0)
            {
                if (ephemeral || guildId is null) events.PublishToUser(user, "MESSAGE_CREATE", projected[0]);
                else events.PublishToGuild(guildId.Value, "MESSAGE_CREATE", projected[0]);
            }
        }
        catch (ChatEndpoints.ChatError)
        {
            // The row is committed; the client still gets the documented 204 and sees the
            // summary on its next history fetch.
        }
        return Results.NoContent();
    }

    private static async Task<string> Summarize(SqlConnection db, long channelId, CancellationToken ct)
    {
        var recent = new List<string>();
        await using (var query = AccountSql.Command(db,
            "SELECT TOP (20) content FROM dbo.messages WHERE channel_id=@c AND type=0 AND content IS NOT NULL AND content<>'' ORDER BY id DESC;",
            null, ("c", channelId)))
        await using (var reader = await query.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) recent.Add(reader.GetString(0));
        recent.Reverse();
        var parts = new List<string>();
        foreach (var text in recent)
        {
            var sentence = FirstSentence(text);
            if (sentence.Length > 0) parts.Add(sentence);
        }
        var summary = parts.Count == 0 ? "No messages to summarize yet." : string.Join(" ", parts);
        if (summary.Length > 1900) summary = summary[..1899].TrimEnd() + "\u2026";
        return "Summary: " + summary;
    }

    private static string FirstSentence(string text)
    {
        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length == 0) return "";
        var end = collapsed.IndexOfAny(['.', '!', '?']);
        var sentence = end >= 0 ? collapsed[..(end + 1)] : collapsed;
        return sentence.Length <= 160 ? sentence : sentence[..159].TrimEnd() + "\u2026";
    }
}
