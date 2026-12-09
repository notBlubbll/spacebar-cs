// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json.Nodes;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    private static async Task ThreadSystemMessage(Request r, Channel channel, int type, string text, JsonObject reference)
    {
        long id = r.Next();
        await r.Execute("""
            INSERT dbo.messages(id,channel_id,guild_id,author_id,type,content,embeds,reactions,tts,mention_everyone,message_reference,message_reference_id)
            VALUES (@id,@c,@g,@u,@type,@text,N'[]',N'[]',0,0,@ref,@origin);
            UPDATE dbo.channels SET last_message_id=CASE WHEN last_message_id>@id THEN last_message_id ELSE @id END,
              total_message_sent=CASE WHEN type IN (10,11,12) THEN ISNULL(total_message_sent,0)+1 ELSE total_message_sent END,
              message_count=CASE WHEN type IN (10,11,12) THEN ISNULL(message_count,0)+1 ELSE message_count END WHERE id=@c
            """, ("@id", id), ("@c", channel.Id), ("@g", channel.Guild), ("@u", r.User), ("@type", type), ("@text", text),
            ("@ref", reference.ToJsonString()), ("@origin", reference["message_id"]?.ToString()));
        r.Notify(channel, "MESSAGE_CREATE", await OneMessage(r, channel.Id, id), true);
    }

    private static async Task<JsonObject> ForumStarter(Request r, Channel parent, Channel thread, JsonObject message)
    {
        await r.Right(RightSend);
        await r.Require(parent, Send);
        CheckMessageFeatures(message, false);
        var content = (Text(message, "content") ?? "").Trim();
        var embeds = Embeds(r, message);
        var stickers = StickerIds(message);
        var flags = Flags(message);
        bool attachments = ArrayField(message, "attachments").Count != 0 || r.Uploads.Count != 0;
        if (attachments) await r.Require(parent, 1UL << 15);
        ValidateContent(r, content, embeds.Count > 0 || stickers.Count > 0 || attachments);
        if (message["activity"] != null || message["application_id"] != null) throw Unsupported("Application activity on a forum starter");
        long id = thread.Id;
        await r.Execute("""
            INSERT dbo.messages(id,channel_id,guild_id,author_id,member_id,type,content,embeds,reactions,flags,tts,mention_everyone)
            VALUES (@id,@id,@g,@u,@u,0,@text,@embeds,N'[]',@flags,0,0);
            UPDATE dbo.channels SET last_message_id=@id, total_message_sent=1,message_count=1 WHERE id=@id;
            UPDATE dbo.members SET last_message_id=@id WHERE guild_id=@g AND id=@u
            """, ("@id", id), ("@g", thread.Guild), ("@u", r.User), ("@text", content), ("@embeds", embeds.ToJsonString()), ("@flags", flags));
        if (stickers.Count > 0) await SetStickers(r, id, stickers);
        if (attachments) await ForumAttachments(r, parent, thread, message);
        await SaveMentions(r, thread, id, r.User, content, null, message["allowed_mentions"] as JsonObject, true);
        await SaveReadState(r, parent.Id, r.User, id);
        var saved = await OneMessage(r, id, id);
        if (await Member(r, thread, r.User) is {} member) saved["member"] = member;
        r.Notify(thread, "MESSAGE_CREATE", saved, true);
        return saved;
    }

    private static async Task ForumAttachments(Request r, Channel parent, Channel thread, JsonObject message)
    {
        // Cloud slots for a new forum post are created against its parent before the thread ID exists.
        // Files are copied into the new message's CDN directory just like a normal chat attachment.
        var descriptions = ArrayField(message, "attachments");
        var cloudNames = new HashSet<string>(StringComparer.Ordinal);
        var nonCloud = new JsonArray();
        int max = r.Policy.Number("limits_message_maxAttachments", 15);
        if (descriptions.Count > max || r.Uploads.Count > max) throw Invalid("Too many attachments");
        foreach (var entry in descriptions)
        {
            var item = entry as JsonObject ?? throw Invalid("Expected attachment object");
            if (Text(item, "uploaded_filename") is not string name) { nonCloud.Add(item.DeepClone()); continue; }
            var parts = name.Split('/');
            if (!cloudNames.Add(name) || parts.Length != 4 || parts[0] != Id(parent.Id) || !parts.All(MediaStore.Safe)) throw Invalid("Invalid forum upload path");
            var slot = (await r.Rows("""
                SELECT user_filename,size,content_type,width,height FROM dbo.cloud_attachments WITH (UPDLOCK,HOLDLOCK)
                WHERE upload_filename=@name AND channel_id=@c AND user_id=@u AND size IS NOT NULL
                """, row => new { Name = Str(row, 0), Size = row.GetInt32(1), Mime = Str(row, 2), Width = (int?)Long(row, 3), Height = (int?)Long(row, 4) },
                ("@name", name), ("@c", parent.Id), ("@u", r.User))).SingleOrDefault();
            if (slot == null || slot.Name != parts[3]) throw Invalid("Unknown or incomplete uploaded file");
            await using var src = r.Store.Open("attachments/" + name) ?? throw Invalid("Upload data is missing");
            var bytes = await MediaStore.ReadBounded(src, r.FileLimit, r.Ct);
            await InsertBlob(r, thread, thread.Id, parts[3], bytes, slot.Size, slot.Mime, slot.Width, slot.Height, item);
        }
        if (cloudNames.Count + r.Uploads.Count > max) throw Invalid("Too many attachments");
        message["attachments"] = nonCloud;
        await AttachFiles(r, thread, thread.Id, message, null);
    }
}
