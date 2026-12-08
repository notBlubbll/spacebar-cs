// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    private static async Task<IResult> InteractionCallback(Request r, InteractionRegistry registry)
    {
        var i = registry.Claim(r,r.Id("interactionId"),(string)r.Http.Request.RouteValues["interactionToken"]!);
        var body = await r.Body();
        GuildInput.Only(body,"type","data");
        if (!body.TryGetProperty("type",out var t)) throw GuildError.Invalid("type");
        int type = GuildInput.Number(t,"type",1,12);
        if (type == 1 && i.Type != 1 || type is 6 or 7 && i.Type != 3 || i.Type == 1 && type != 1) throw GuildError.Invalid("Invalid response to this interaction type");
        if (type > 7) throw Unsupported("This interaction callback type");
        var c = await InteractionAccess(r,i.User,i.App,i.Channel,i.Guild);
        if (c.Bot != i.Bot) throw GuildError.Denied();
        if (i.Command != null) await InvocableCommand(r,c,i.Command.Value);
        GuildRow? source = null;
        if (i.Message != null) source = await InteractionMessage(r,c,i.Message.Value,true);
        if (i.Type == 3 && (source?["components"] is not JsonElement components || !FindComponent(components,i.Name,i.CommandType).HasValue)) throw GuildError.Invalid("Component was removed or disabled");
        r.Guild.Emit([i.User],"INTERACTION_SUCCESS",new { id=Snow(i.Id), nonce=i.Nonce??"" });
        if (type is 4 or 5 or 7)
        {
            var data = body.TryGetProperty("data",out var d) ? d : JsonSerializer.SerializeToElement(new { });
            await CallbackMessage(r,c,i,type,data,source);
        }
        // Types 1, 2, 3 and 6 only acknowledge. The callback capability is consumed at commit.
        return Results.NoContent();
    }

    private static async Task CallbackMessage(Request r, InteractionContext c, Invocation i, int type, JsonElement data, GuildRow? source)
    {
        GuildInput.Only(data,"content","tts","embeds","allowed_mentions","components","flags","attachments","poll");
        bool edit = type == 7;
        if (edit && source == null) throw GuildError.Invalid("Callback requires a component message");
        bool thread = c.Room.Int("type") is 10 or 11 or 12;
        ulong send = thread ? SendInThreads : Send;
        if ((c.BotBits & send) == 0 || c.Room["thread_metadata"] is JsonElement meta && meta.ValueKind==JsonValueKind.Object &&
            (meta.TryGetProperty("archived",out var a) && a.ValueKind==JsonValueKind.True || meta.TryGetProperty("locked",out var l) && l.ValueKind==JsonValueKind.True)) throw GuildError.Denied();
        if (!await EfApplicationReads.BotRightsUsable(r.Http, c.Bot, r.Ct)) throw GuildError.Denied();
        if (data.TryGetProperty("attachments",out var attachments) && (attachments.ValueKind!=JsonValueKind.Array || attachments.GetArrayLength()!=0) || data.TryGetProperty("poll",out var poll) && poll.ValueKind!=JsonValueKind.Null) throw Unsupported("Interaction callback attachments and polls");
        var messageId = edit ? i.Message!.Value : r.Next();
        var flags = data.TryGetProperty("flags",out var f) ? GuildInput.Number(f,"flags",0,int.MaxValue) : edit ? source!.Int("flags") : 0;
        if ((flags & ~(4|64|4096|32768)) != 0 || edit && ((flags ^ source!.Int("flags")) & 64) != 0) throw GuildError.Invalid("flags");
        if (type==5) flags=(flags & 64)|128;
        bool ephemeral = (flags & 64)!=0;
        var tts = data.TryGetProperty("tts",out var speech) ? GuildInput.Bool(speech,"tts") : edit && source!["tts"] is true;
        if (tts && (c.BotBits & (1UL<<12))==0) throw GuildError.Denied();
        string content = data.TryGetProperty("content",out var text) ? GuildInput.String(text,"content",0,tts ? await r.Setting("limits_message_maxTTSCharacters",160) : await r.Setting("limits_message_maxCharacters",1048576)) : edit ? (string?)source!["content"] ?? "" : "";
        JsonElement ArrayData(string field, int max)
        {
            var value = data.TryGetProperty(field,out var v) ? v : edit && source![field] is JsonElement stored ? stored : EmptyElements;
            if (value.ValueKind!=JsonValueKind.Array || value.GetArrayLength()>max || value.EnumerateArray().Any(item=>item.ValueKind!=JsonValueKind.Object)) throw GuildError.Invalid(field);
            return value;
        }
        var embeds=ArrayData("embeds",await r.Setting("limits_message_maxEmbeds",20));
        var components=ArrayData("components",40);
        if (embeds.GetArrayLength()>0 && (c.BotBits & (1UL<<14))==0) throw GuildError.Denied();
        bool hasAttachment = false;
        if (edit)
        {
            await using var files = EfApplicationReads.Bound(r.Connection, r.Transaction);
            hasAttachment = await files.Attachments.AsNoTracking().AnyAsync(a => a.MessageId == messageId, r.Ct);
        }
        if (type!=5 && string.IsNullOrWhiteSpace(content) && embeds.GetArrayLength()==0 && components.GetArrayLength()==0 && (!edit || !hasAttachment)) throw new GuildError(400,50006,"Cannot send an empty message");
        if (!edit && await r.Setting("limits_absoluteRate_sendMessage_enabled",true))
        {
            // Retained raw: the window is DATEADD(..., SYSUTCDATETIME()), the server clock, not DateTime.UtcNow.
            var count=await r.Db.Scalar("SELECT COUNT_BIG(*) FROM dbo.messages WHERE channel_id=@c AND [timestamp]>DATEADD(millisecond,-@window,SYSUTCDATETIME())",("c",c.Channel),("window",await r.Setting("limits_absoluteRate_sendMessage_window",60000)));
            if (Convert.ToInt64(count)>=await r.Setting("limits_absoluteRate_sendMessage_limit",200)) throw new GuildError(429,0,"Too many messages in this channel");
        }
        var user=await PublicUser(r,i.User);
        var interaction=new { id=Snow(i.Id), name=i.Name, type=i.Type, user };
        var metadata=new { id=Snow(i.Id), type=i.Type, user_id=Snow(i.User), user, name=i.Name, command_type=i.CommandType, authorizing_integration_owners=new Dictionary<string,string>{[i.Guild!=null?"0":"1"]=Snow(i.Guild??i.User)} };
        (string,object?)[] args=[("m",messageId),("bot",c.Bot),("app",c.App),("c",c.Channel),("g",c.Guild),("text",content),("tts",tts),("flags",flags),("components",components.GetRawText()),("embeds",embeds.GetRawText()),
            ("meta",JsonSerializer.Serialize(metadata)),("interaction",JsonSerializer.Serialize(interaction)),("nonce",i.Nonce),("ephemeral",ephemeral)];
        if (edit)
            // Retained raw: edited_timestamp=SYSUTCDATETIME() must be the server clock.
            await r.Db.Write("UPDATE dbo.messages SET content=@text,embeds=@embeds,components=@components,flags=@flags,tts=@tts,edited_timestamp=SYSUTCDATETIME() WHERE id=@m AND channel_id=@c",args);
        else
            await r.Db.Write("""
                INSERT INTO dbo.messages (id,channel_id,guild_id,application_id,author_id,type,content,tts,flags,embeds,components,reactions,nonce,mention_everyone,interaction,interaction_metadata)
                VALUES (@m,@c,@g,@app,@bot,20,@text,@tts,@flags,@embeds,@components,N'[]',@nonce,0,@interaction,@meta);
                IF @ephemeral=0 UPDATE dbo.channels SET last_message_id=IIF(last_message_id>@m,last_message_id,@m),
                    message_count=CASE WHEN type IN (10,11,12) THEN COALESCE(message_count,0)+1 ELSE message_count END WHERE id=@c;
                """,args);
        if (c.Guild is long guild && (!edit || data.TryGetProperty("content",out _) || data.TryGetProperty("allowed_mentions",out _)))
        {
            await MessageMentions(r,messageId,guild,content,data);
            if (ephemeral || (c.BotBits & (1UL<<17))==0)
            {
                await using var silenced = EfApplicationReads.Bound(r.Connection, r.Transaction);
                await silenced.Messages.Where(m => m.Id == messageId).ExecuteUpdateAsync(s => s.SetProperty(m => m.MentionEveryone, false), r.Ct);
            }
        }
        GuildRow row;
        {
            await using var saved = EfApplicationReads.Bound(r.Connection, r.Transaction);
            row = EfApplicationReads.MessageRow(await saved.Messages.AsNoTracking().SingleAsync(m => m.Id == messageId, r.Ct));
        }
        var msg=await ProjectMessage(r,row,row["webhook_id"]!=null ? await ReadHook(r,row.Id("webhook_id")) : null);
        if (!edit) { msg["interaction"]=interaction; msg["interaction_metadata"]=metadata; }
        List<long> dmAudience = [];
        if (!ephemeral && c.Guild == null)
        {
            await using var recipients = EfApplicationReads.Bound(r.Connection, r.Transaction);
            dmAudience = await recipients.Recipients.AsNoTracking().Where(rc => rc.ChannelId == c.Channel && !rc.Closed).Select(rc => rc.UserId).ToListAsync(r.Ct);
        }
        IEnumerable<long> audience = ephemeral ? new[]{c.Actor} : c.Guild is long gid ? await r.Guild.Audience(gid,c.Channel) : dmAudience;
        r.Guild.Emit(audience,edit ? "MESSAGE_UPDATE" : "MESSAGE_CREATE",msg);
    }
}
