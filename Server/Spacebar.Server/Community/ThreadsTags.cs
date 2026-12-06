// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    private const string ForumTagSelect = "SELECT id,name,moderated,emoji_id,emoji_name FROM dbo.tags WHERE channel_id=@c ORDER BY id";
    private static async Task<IResult> ReadForumTags(Request r)
    {
        var forum = await ThreadParent(r, forumOnly: true);
        return Results.Json(await r.ThreadGuild.Db.Rows(ForumTagSelect, ("c", forum.Id)));
    }

    private static async Task<IResult> ChangeForumTag(Request r, string operation)
    {
        var channel = await ThreadParent(r, forumOnly: true);
        await r.Require(channel, GuildPerm.Channels);
        long tag = operation == "create" ? r.Next() : r.RouteId("tagId");
        if (operation != "create" && await r.Scalar("SELECT 1 FROM dbo.tags WITH (UPDLOCK,HOLDLOCK) WHERE id=@id AND channel_id=@c", ("@id", tag), ("@c", channel.Id)) == null)
            throw new ChatError(404, 10087, "Unknown tag");
        if (operation == "delete")
        {
            await r.Execute("DELETE FROM dbo.tags WHERE channel_id=@c AND id=@id", ("@c", channel.Id), ("@id", tag));
            // Remove dangling tag IDs from existing threads. Keep string snowflakes and their original order.
            await r.Execute("""
                UPDATE c SET applied_tags=(SELECT CONCAT('[',STRING_AGG(CONVERT(nvarchar(max),CONCAT('"',j.value,'"')),',') WITHIN GROUP(ORDER BY CONVERT(int,j.[key])),']')
                    FROM OPENJSON(c.applied_tags) j WHERE j.value<>@tag)
                FROM dbo.channels c WHERE c.parent_id=@c AND c.guild_id=@g AND c.type IN (10,11,12)
                AND EXISTS (SELECT 1 FROM OPENJSON(c.applied_tags) j WHERE j.value=@tag)
                """, ("@tag", Id(tag)), ("@c", channel.Id), ("@g", channel.Guild));
        }
        else
        {
            var body = await r.Body();
            string? name = Text(body, "name")?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 20) throw Invalid("Invalid forum tag name");
            bool? moderated = body["moderated"] == null ? null : Bool(body, "moderated");
            long? emoji = Text(body, "emoji_id") is string eid ? Snowflake(eid, "emoji_id") : null;
            string? emojiName = Text(body, "emoji_name");
            if (emojiName?.Length > 64 || emojiName != null && emoji.HasValue) throw Invalid("A tag has at most one emoji");
            // EF twin of the emoji probe (SELECT 1 FROM dbo.emojis WHERE id=@id AND available=1);
            // everything touching dbo.tags (no DbSet) and the UPDLOCK guards stays raw.
            // EF twin of the emoji probe (SELECT 1 FROM dbo.emojis WHERE id=@id AND available=1);
            // everything touching dbo.tags (no DbSet) and the UPDLOCK guards stays raw.
            // EF twin of the emoji probe (SELECT 1 FROM dbo.emojis WHERE id=@id AND available=1);
            // everything touching dbo.tags (no DbSet) and the UPDLOCK guards stays raw.
            if (emoji is long emojiId && await EfCommunityReads.Bound(r.Db).Emojis
                .Where(e => e.Id == emojiId && e.Available).Select(e => (long?)e.Id).FirstOrDefaultAsync(r.Ct) == null) throw new ChatError(404, 10014, "Unknown emoji");
            if (operation == "create" && Convert.ToInt32(await r.Scalar("SELECT COUNT(*) FROM dbo.tags WITH (UPDLOCK,HOLDLOCK) WHERE channel_id=@c", ("@c", channel.Id))) >= 20) throw Invalid("Maximum number of forum tags reached");
            string sql = operation == "create" ? "INSERT dbo.tags (id,channel_id,name,moderated,emoji_id,emoji_name) VALUES (@id,@c,@name,COALESCE(@moderated,0),@emoji,@emojiName)" : """
                UPDATE dbo.tags SET name=@name,moderated=COALESCE(@moderated,moderated),
                emoji_id=CASE WHEN @replace=1 THEN @emoji ELSE emoji_id END,emoji_name=CASE WHEN @replace=1 THEN @emojiName ELSE emoji_name END WHERE id=@id AND channel_id=@c
                """;
            await r.Execute(sql, ("@id", tag), ("@c", channel.Id), ("@name", name), ("@moderated", moderated), ("@emoji", emoji), ("@emojiName", emojiName),
                ("@replace", body.ContainsKey("emoji_id") || body.ContainsKey("emoji_name")));
        }
        var result = await GuildEndpoints.ThreadChannel(r.ThreadGuild, channel.Id);
        result["available_tags"] = await r.ThreadGuild.Db.Rows(ForumTagSelect, ("c", channel.Id));
        r.Notify(channel, "CHANNEL_UPDATE", result);
        return Results.Json(result);
    }
}
