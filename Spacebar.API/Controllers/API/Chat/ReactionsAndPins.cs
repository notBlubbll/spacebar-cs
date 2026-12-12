using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    // fb69198a src/api/routes/channels/#channel_id/messages/#message_id/reactions.ts.
    // Writers already hold an update lock on the channel; JSON read/modify/write is atomic.
    private static async Task<JsonArray> Reactions(Request r, Channel ch, SpacebarDbContext ctx)
    {
        // Same-connection EF probe (Bound() in writers, scoped context in pure GETs): a NULL
        // reactions column falls back to Unknown Message exactly like the raw probe.
        var stored = await EfChatReads.ReactionsJson(ctx,r.Ct,ch.Id,r.MessageId) ?? throw MissingMessage();
        return JsonNode.Parse(stored)!.AsArray();
    }
    private static JsonObject Emoji(Request r)
    {
        var raw = r.Route("emoji")!; // Kestrel has already URL-decoded the route value.
        if (raw.Length is 0 or > 128) throw Invalid("Invalid emoji");
        var parts = raw.Split(':');
        if (parts.Length > 2 || parts[0].Length == 0) throw Invalid("Invalid emoji");
        return new JsonObject { ["name"]=parts[0],["id"]=parts.Length == 2 ? Id(Snowflake(parts[1],"emoji id")) : null };
    }
    private static JsonObject? FindReaction(JsonArray reactions,JsonObject emoji) => reactions.OfType<JsonObject>().FirstOrDefault(x =>
        emoji["id"] != null ? x["emoji"]?["id"]?.ToString() == emoji["id"]!.ToString() :
        x["emoji"]?["id"] == null && x["emoji"]?["name"]?.ToString() == emoji["name"]?.ToString());
    private static ChatError UnknownReaction() => new(404,10014,"Unknown reaction");
    // reactions.ts getType: the numeric type segment/query wins (1 = burst), otherwise ?burst=true.
    private static bool ReactionBurst(Request r, string? routeType)
    {
        if (routeType != null)
            return int.TryParse(routeType, NumberStyles.Integer, CultureInfo.InvariantCulture, out var segment) && segment == 1;
        return (int.TryParse(r.Query("type"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var query) && query == 1)
            || r.Query("burst") == "true";
    }
    // reactions.ts usersOf: burst reactors live in burst_user_ids, normal ones in user_ids.
    private static JsonArray ReactionUsers(JsonObject reaction, bool burst)
    {
        var key = burst ? "burst_user_ids" : "user_ids";
        if (reaction[key] is JsonArray existing) return existing;
        var created = new JsonArray();
        reaction[key] = created;
        return created;
    }
    private static void Recount(JsonObject reaction) =>
        reaction["count"] = ArrayField(reaction,"user_ids").Count + ArrayField(reaction,"burst_user_ids").Count;
    // BurstColors.getBurstColors: the deterministic fallback palette (FNV-1a of the emoji key),
    // used when the emoji art cannot be read. The image-palette branch needs the external brand
    // assets and an image decoder, which this server does not have.
    private static JsonArray BurstColors(JsonObject emoji)
    {
        string code = string.Join("-", (emoji["name"]?.ToString() ?? "").EnumerateRunes().Select(x => x.Value.ToString("x")));
        var key = emoji["id"]?.ToString() is string id ? "id:" + id : "unicode:" + code;
        uint hash = 2166136261;
        foreach (var rune in key.EnumerateRunes()) hash = unchecked((hash ^ (uint)rune.Value) * 16777619);
        string[][] palettes = [["#f9c23c","#f28c28"],["#ed6a9a","#9b72cf"],["#5ac8a8","#50a7e5"],["#a38bea","#638be6"]];
        return new JsonArray(palettes[(int)(hash % 4)].Select(c => (JsonNode?)JsonValue.Create(c)).ToArray());
    }
    private static async Task<IResult> ListReactions(Request r)
    {
        var ch = await r.GetChannel();
        // Upstream answers an empty list when the emoji has no reaction (the message itself
        // still has to exist, which Reactions() enforces with Unknown Message).
        var reaction = FindReaction(await Reactions(r,ch,EfChatReads.Context(r.Services)),Emoji(r));
        if (reaction == null) return Results.Json(Array.Empty<object>());
        var burst = ReactionBurst(r, null);
        // reactions.ts usersOf: ?limit is clamped (Math.min(Math.max(Number(x) || 25, 1), 100)).
        var limit = r.ClampNumber("limit",25,1,100);
        var after = QueryId(r,"after") ?? 0;
        // reactions.ts usersOf: ?type=1 (or ?burst=true) lists the burst reactors.
        var users = await r.Rows($"""
            SELECT TOP (@limit) {UserFields} FROM dbo.users u WHERE u.id>@after AND u.id IN
              (SELECT id FROM OPENJSON(@ids) WITH (id bigint '$')) ORDER BY u.id
            """,ReadUser,("@limit",limit),("@after",after),("@ids",ArrayField(reaction,burst ? "burst_user_ids" : "user_ids").ToJsonString()));
        return Results.Json(users);
    }
    // The official /reactions/{emoji_name}/@me pair is a literal path; the {target} template
    // below already accepts "@me", but the spec route is registered explicitly so the wire
    // surface matches exactly. Both funnel into the same writer.
    private static Task<IResult> ChangeReaction(Request r) => ChangeReaction(r, null);
    private static Task<IResult> ChangeSelfReaction(Request r) => ChangeReaction(r, "@me");
    private static async Task<IResult> ChangeReaction(Request r, string? explicitTarget)
    {
        var ch = await r.GetChannel();
        var putting = r.Method == "PUT";
        var target = explicitTarget ?? r.Route("target");
        // The /:emoji/:type/:user_id delete names the type in the path; every other route uses
        // ?type= or ?burst=true (reactions.ts getType).
        var burst = ReactionBurst(r, r.Route("burst"));
        if (putting)
        {
            if (target != "@me") throw Invalid("Only @me may add a reaction");
            await r.Right(RightReact);
            await r.Require(ch,History);
        }
        else if (target != "@me") await r.Require(ch,Manage);
        await using var ef = EfChatReads.Bound(r.Db);
        var reactions = await Reactions(r,ch,ef);
        var data = EventIds(ch,r.MessageId);
        string name;
        if (r.Route("emoji") == null)
        {
            reactions.Clear();
            name = "MESSAGE_REACTION_REMOVE_ALL";
        }
        else
        {
            var emoji = Emoji(r);
            var reaction = FindReaction(reactions,emoji);
            if (putting)
            {
                if (reaction == null) await r.Require(ch,1UL<<6);
                if (emoji["id"] != null)
                {
                    var custom = await EfChatReads.CustomEmoji(ef,r.Ct,Snowflake(emoji["id"]!.ToString(),"emoji id"),availableOnly: false) ?? throw UnknownReaction();
                    if (reaction == null && ch.Guild != custom.Guild) await r.Require(ch,ExternalEmoji);
                    emoji["name"] = custom.Name;
                    emoji["animated"] = custom.Animated;
                }
                if (reaction == null)
                {
                    reaction = new JsonObject { ["emoji"]=emoji.DeepClone(),["user_ids"]=new JsonArray(),
                        ["burst_user_ids"]=new JsonArray(),["burst_colors"]=new JsonArray() };
                    reactions.Add(reaction);
                }
                var users = ReactionUsers(reaction, burst);
                if (users.Any(u => u?.ToString() == Id(r.User))) return Results.NoContent();
                users.Add(Id(r.User));
                if (burst && ArrayField(reaction,"burst_colors").Count == 0) reaction["burst_colors"] = BurstColors(emoji);
                Recount(reaction);
                name = "MESSAGE_REACTION_ADD";
                // Upstream add payload: type/burst markers, burst colors and the message author.
                data["type"] = burst ? 1 : 0;
                data["burst"] = burst;
                data["burst_colors"] = burst ? (reaction["burst_colors"]?.DeepClone() ?? new JsonArray()) : new JsonArray();
                data["message_author_id"] = Id(await EfChatReads.MessageAuthorById(ef,r.Ct,r.MessageId) ?? 0);
                data["user_id"] = Id(r.User);
                if (await Member(r,ch,r.User) is {} member) data["member"] = member;
            }
            else
            {
                if (reaction == null) throw UnknownReaction();
                if (target == null)
                {
                    reactions.Remove(reaction);
                    name = "MESSAGE_REACTION_REMOVE_EMOJI";
                }
                else
                {
                    var uid = target == "@me" ? r.User : Snowflake(target,"user_id");
                    var users = ReactionUsers(reaction, burst);
                    var user = users.FirstOrDefault(u => u?.ToString() == Id(uid)) ?? throw UnknownReaction();
                    users.Remove(user);
                    Recount(reaction);
                    if (ArrayField(reaction,"user_ids").Count == 0 && ArrayField(reaction,"burst_user_ids").Count == 0)
                        reactions.Remove(reaction);
                    name = "MESSAGE_REACTION_REMOVE";
                    data["type"] = burst ? 1 : 0;
                    data["burst"] = burst;
                    data["user_id"] = Id(uid);
                }
            }
            data["emoji"] = reaction?["emoji"]?.DeepClone() ?? emoji;
        }
        await r.Execute("UPDATE dbo.messages SET reactions=@reactions WHERE id=@m AND channel_id=@c",
            ("@reactions",reactions.ToJsonString()),("@m",r.MessageId),("@c",ch.Id));
        r.Notify(ch,name,data);
        return Results.NoContent();
    }

    // Both the legacy /pins and new /messages/pins route use messages.pinned_at.
    // fb69198a src/api/routes/channels/#channel_id/{pins.ts,messages/pins/index.ts}.
    private static async Task<IResult> ListPins(Request r)
    {
        var ch = await r.GetChannel();
        await r.Require(ch,History);
        bool paged = r.Http.Request.Path.Value?.Contains("/messages/pins",StringComparison.OrdinalIgnoreCase) == true;
        // messages/pins/index.ts: limit defaults to 50 and is clamped to 1..50; an unparseable
        // before is ignored (NaN), a real instant is an exclusive pinned_at upper bound.
        int? take = null;
        DateTime? before = null;
        if (paged)
        {
            // Number(limit) || 50, then clamp into 1..50. Zero and non-numeric are the default, not 422.
            int limit = 50;
            if (r.Query("limit") is string raw && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed != 0)
                limit = Math.Clamp(parsed, 1, 50);
            if (r.Query("before") is string instant && DateTime.TryParse(instant, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsedAt))
                before = parsedAt;
            take = limit + 1;
        }
        var ids = await EfChatReads.PinnedIds(EfChatReads.Context(r.Services),r.Ct,ch.Id,take,before);
        bool hasMore = take != null && ids.Count >= take;
        if (hasMore) ids = ids.Take(take!.Value - 1).ToList();
        var messages = await ForViewer(r,await LoadMessages(r,ids,[ch.Id]));
        // message.mdx documents the Message Pin Object message without the reactions key.
        foreach (var message in messages) message.Remove("reactions");
        if (paged)
            return Results.Json(new { items=messages.Select(m => new { message=m,pinned_at=m["pinned_at"] }),has_more=hasMore });
        return Results.Json(messages);
    }
    private static async Task<IResult> ChangePin(Request r)
    {
        var ch = await r.GetChannel();
        // Upstream checks MANAGE_MESSAGES only for guild messages; anyone who can view a DM may pin.
        if (ch.Guild != null) await r.Require(ch,Manage);
        var target = r.MessageId;
        var m = await OneMessage(r,ch.Id,target,false);
        var pin = r.Method == "PUT";
        if (Bool(m,"pinned") == pin) return Results.NoContent();
        var maxPins = r.Policy.Number("limits_channel_maxPins",500);
        await using var ef = EfChatReads.Bound(r.Db);
        if (pin && await EfChatReads.PinCount(ef,r.Ct,ch.Id) >= maxPins)
            throw new ChatError(400,30003,$"Maximum number of pins reached ({maxPins})");
        var now = DateTime.UtcNow;
        await r.Execute("""
            UPDATE dbo.messages SET pinned_at=@at WHERE id=@m AND channel_id=@c;
            UPDATE dbo.channels SET last_pin_timestamp=(SELECT MAX(pinned_at) FROM dbo.messages WHERE channel_id=@c) WHERE id=@c;
            """,("@at",pin ? now : (DateTime?)null),("@m",target),("@c",ch.Id));
        r.Notify(ch,"MESSAGE_UPDATE",await OneMessage(r,ch.Id,target,false),true);
        var data = EventIds(ch);
        // Plain channel read on the request's own connection. The timestamp is an ISO string, like Utc().
        DateTime? pinned;
        await using (var pins = EfChatReads.Bound(r.Db))
            pinned = await EfChatReads.LastPinTimestamp(pins, r.Ct, ch.Id);
        data["last_pin_timestamp"] = pinned is DateTime at ? DateTime.SpecifyKind(at, DateTimeKind.Utc).ToString("O") : null;
        r.Notify(ch,"CHANNEL_PINS_UPDATE",data);
        if (pin)
        {
            var id = r.Next();
            var reference = EventIds(ch,target);
            await r.Execute("""
                INSERT dbo.messages(id,channel_id,guild_id,author_id,[timestamp],type,flags,message_reference,message_reference_id,
                    embeds,reactions,message_snapshots,mention_everyone,tts)
                VALUES(@m,@c,@g,@u,@at,6,0,@ref,@target,N'[]',N'[]',N'[]',0,0);
                UPDATE dbo.channels SET last_message_id=@m,
                    message_count=CASE WHEN type IN (10,11,12) THEN ISNULL(message_count,0)+1 ELSE message_count END,
                    total_message_sent=CASE WHEN type IN (10,11,12) THEN ISNULL(total_message_sent,0)+1 ELSE total_message_sent END WHERE id=@c;
                """,("@m",id),("@c",ch.Id),("@g",ch.Guild),("@u",r.User),("@at",now),("@ref",reference.ToJsonString()),("@target",target));
            r.Notify(ch,"MESSAGE_CREATE",await OneMessage(r,ch.Id,id,false),true);
        }
        return Results.NoContent();
    }
}
