using System.Text.Json.Nodes;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    // fb69198a src/api/routes/channels/#channel_id/messages/#message_id/reactions.ts.
    // Writers already hold an update lock on the channel; JSON read/modify/write is atomic.
    private static async Task<JsonArray> Reactions(Request r, Channel ch)
    {
        var stored = await r.Scalar($"SELECT m.reactions FROM dbo.messages m WHERE m.channel_id=@c AND m.id=@m AND {VisibleMessage}",
            ("@c",ch.Id),("@m",r.MessageId)) as string ?? throw MissingMessage();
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
    private static async Task<IResult> ListReactions(Request r)
    {
        var ch = await r.GetChannel();
        var reaction = FindReaction(await Reactions(r,ch),Emoji(r)) ?? throw UnknownReaction();
        var limit = r.Number("limit",25,1,100);
        var after = QueryId(r,"after") ?? 0;
        var users = await r.Rows($"""
            SELECT TOP (@limit) {UserFields} FROM dbo.users u WHERE u.id>@after AND u.id IN
              (SELECT id FROM OPENJSON(@ids) WITH (id bigint '$')) ORDER BY u.id
            """,ReadUser,("@limit",limit),("@after",after),("@ids",ArrayField(reaction,"user_ids").ToJsonString()));
        return Results.Json(users);
    }
    private static async Task<IResult> ChangeReaction(Request r)
    {
        var ch = await r.GetChannel();
        var putting = r.Method == "PUT";
        var target = r.Route("target");
        if (putting)
        {
            if (target != "@me") throw Invalid("Only @me may add a reaction");
            await r.Right(RightReact);
            await r.Require(ch,History);
        }
        else if (target != "@me") await r.Require(ch,Manage);
        var reactions = await Reactions(r,ch);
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
                    var custom = (await r.Rows("SELECT name,animated,guild_id FROM dbo.emojis WHERE id=@id", row =>
                        new { Name=row.GetString(0),Animated=row.GetBoolean(1),Guild=Long(row,2) },("@id",Snowflake(emoji["id"]!.ToString(),"emoji id")))).SingleOrDefault() ?? throw UnknownReaction();
                    if (reaction == null && ch.Guild != custom.Guild) await r.Require(ch,ExternalEmoji);
                    emoji["name"] = custom.Name;
                    emoji["animated"] = custom.Animated;
                }
                if (reaction == null)
                {
                    reaction = new JsonObject { ["emoji"]=emoji.DeepClone(),["user_ids"]=new JsonArray() };
                    reactions.Add(reaction);
                }
                var users = reaction["user_ids"]!.AsArray();
                if (users.Any(u => u?.ToString() == Id(r.User))) return Results.NoContent();
                users.Add(Id(r.User));
                reaction["count"] = users.Count;
                name = "MESSAGE_REACTION_ADD";
                data["type"] = 0;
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
                    var users = reaction["user_ids"]!.AsArray();
                    var user = users.FirstOrDefault(u => u?.ToString() == Id(uid)) ?? throw UnknownReaction();
                    users.Remove(user);
                    reaction["count"] = users.Count;
                    if (users.Count == 0) reactions.Remove(reaction);
                    name = "MESSAGE_REACTION_REMOVE";
                    data["type"] = 0;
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
        var ids = await r.Rows($"SELECT m.id FROM dbo.messages m WHERE channel_id=@c AND pinned_at IS NOT NULL AND {VisibleMessage} ORDER BY pinned_at DESC,id DESC",
            row => row.GetInt64(0),("@c",ch.Id));
        var messages = await ForViewer(r,await LoadMessages(r,ids,[ch.Id]));
        if (r.Http.Request.Path.Value?.Contains("/messages/pins",StringComparison.OrdinalIgnoreCase) == true)
            return Results.Json(new { items=messages.Select(m => new { message=m,pinned_at=m["pinned_at"] }),has_more=false });
        return Results.Json(messages);
    }
    private static async Task<IResult> ChangePin(Request r)
    {
        var ch = await r.GetChannel();
        await r.Require(ch,Pin);
        var target = r.MessageId;
        var m = await OneMessage(r,ch.Id,target,false);
        var pin = r.Method == "PUT";
        if (Bool(m,"pinned") == pin) return Results.NoContent();
        var maxPins = r.Policy.Number("limits_channel_maxPins",500);
        if (pin && Convert.ToInt32(await r.Scalar("SELECT COUNT(*) FROM dbo.messages WHERE channel_id=@c AND pinned_at IS NOT NULL",("@c",ch.Id))) >= maxPins)
            throw new ChatError(400,30003,$"Maximum number of pins reached ({maxPins})");
        var now = DateTime.UtcNow;
        await r.Execute("""
            UPDATE dbo.messages SET pinned_at=@at WHERE id=@m AND channel_id=@c;
            UPDATE dbo.channels SET last_pin_timestamp=(SELECT MAX(pinned_at) FROM dbo.messages WHERE channel_id=@c) WHERE id=@c;
            """,("@at",pin ? now : (DateTime?)null),("@m",target),("@c",ch.Id));
        r.Notify(ch,"MESSAGE_UPDATE",await OneMessage(r,ch.Id,target,false),true);
        var data = EventIds(ch);
        var last = await r.Rows("SELECT last_pin_timestamp FROM dbo.channels WHERE id=@c",row => Utc(row,0),("@c",ch.Id));
        data["last_pin_timestamp"] = last.Single();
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
