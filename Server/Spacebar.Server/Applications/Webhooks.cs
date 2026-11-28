// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    private const ulong ManageHooks = 1UL << 29;
    private const string HookFields = "id,type,name,avatar,token,guild_id,channel_id,user_id,application_id,source_guild_id,source_channel_id";
    private static GuildError UnknownHook() => new(404, 10015, "Unknown webhook");

    private static async Task<bool> CanManageHook(Request r, long channel) =>
        (await ChannelAccess.BitsAsync(r.Db, r.User, channel) & (ManageHooks | GuildPerm.View)) == (ManageHooks | GuildPerm.View);
    private static async Task<GuildRow> HookChannel(Request r, long channel) =>
        (await r.Db.Rows("SELECT id,guild_id,type,parent_id,thread_metadata FROM dbo.channels WHERE id=@c", ("c", channel))).SingleOrDefault() ?? throw GuildError.Channel();
    private static async Task<string> HookName(Request r, JsonElement obj, string key)
    {
        var text = Name(obj, key, 80);
        var length = text.Count(c => !char.IsWhiteSpace(c));
        var max = await r.Setting("limits_user_maxUsername", 32);
        if (length < 2 || length > max) throw GuildError.Invalid(key);
        string[] defaultContains = ["discord", "clyde", "spacebar", "steam", "community", "support", "ticket"];
        string[] defaultEquals = ["everyone", "here"];
        async Task<string[]> Words(string setting, string[] fallback)
        {
            var items = await r.Db.Rows("SELECT [value] FROM dbo.config WHERE LEFT([key],LEN(@prefix))=@prefix", ("prefix", setting + "_"));
            return await r.Setting(setting, items.Count == 0 ? fallback : items.Select(i => JsonSerializer.Deserialize<string>((string)i["value"]!)!).ToArray());
        }
        if ((await Words("user_blockedContains", defaultContains)).Any(s => text.Contains(s, StringComparison.OrdinalIgnoreCase)) ||
            (await Words("user_blockedEquals", defaultEquals)).Contains(text, StringComparer.OrdinalIgnoreCase)) throw GuildError.Invalid(key);
        return text;
    }
    private static async Task<GuildRow> ReadHook(Request r, long id)
    {
        string hint = r.Method == "GET" ? "" : " WITH (UPDLOCK)";
        return (await r.Db.Rows($"SELECT {HookFields} FROM dbo.webhooks{hint} WHERE id=@id", ("id", id))).SingleOrDefault() ?? throw UnknownHook();
    }
    private static async Task<GuildRow> AccessHook(Request r)
    {
        var hook = await ReadHook(r, r.Id("hookId"));
        if (r.Http.Request.RouteValues["hookToken"] is string token)
        {
            if (hook["token"] is not string {Length: > 0} stored || token.Length > 256 || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(stored), Encoding.UTF8.GetBytes(token)))
                throw new GuildError(400, 50027, "Invalid webhook token provided");
        }
        else if (hook["guild_id"] != null)
        {
            var auth = await ChannelAccess.GuildAsync(r.Db, r.User, hook.Id("guild_id"));
            if (auth == null || (auth.Bits & ManageHooks) == 0 || hook["channel_id"] == null || !await CanManageHook(r, hook.Id("channel_id"))) throw UnknownHook();
        }
        else if (hook["user_id"] == null || hook.Id("user_id") != r.User) throw UnknownHook();
        return hook;
    }
    private static async Task<GuildRow> ProjectHook(Request r, GuildRow hook)
    {
        r.Http.Response.Headers.CacheControl = "no-store";
        hook["user"] = await PublicUser(r, hook["user_id"]);
        if (hook["source_guild_id"] != null) hook["source_guild"] = (await r.Db.Rows("SELECT id,name,icon FROM dbo.guilds WHERE id=@g", ("g", hook["source_guild_id"]))).SingleOrDefault();
        if (hook["source_channel_id"] != null) hook["source_channel"] = (await r.Db.Rows("SELECT id,name FROM dbo.channels WHERE id=@c", ("c", hook["source_channel_id"]))).SingleOrDefault();
        if (hook["token"] is string token) hook["url"] = $"{r.Settings.Api}/webhooks/{hook.Id()}/{Uri.EscapeDataString(token)}";
        return hook;
    }
    private static async Task AnnounceHook(Request r, long? guild, long channel)
    {
        if (guild != null) r.Guild.Emit(await r.Guild.Audience(guild.Value, channel), "WEBHOOKS_UPDATE", new { channel_id = Snow(channel), guild_id = Snow(guild.Value) });
    }
    private static async Task<IResult> ChannelHooks(Request r)
    {
        long channel = r.Id("channelId");
        var ch = await HookChannel(r, channel);
        if (!await CanManageHook(r, channel)) throw GuildError.Denied();
        if (r.Method == "GET")
        {
            var hooks = await r.Db.Rows("SELECT " + HookFields + " FROM dbo.webhooks WHERE channel_id=@c ORDER BY id", ("c", channel));
            foreach (var hook in hooks) await ProjectHook(r, hook);
            return Results.Json(hooks);
        }
        if (ch["guild_id"] == null || ch.Int("type") is not (0 or 5 or 15 or 16)) throw GuildError.Invalid("Webhooks require a guild text, announcement, forum or media channel");
        int max = await r.Setting("limits_channel_maxWebhooks", 100);
        if (max > 0 && Convert.ToInt64(await r.Db.Scalar("SELECT COUNT_BIG(*) FROM dbo.webhooks WHERE channel_id=@c", ("c", channel))) >= max) throw new GuildError(400, 30007, "Maximum number of webhooks reached");
        var body = await r.Body();
        GuildInput.Only(body, "name", "avatar");
        var name = await HookName(r, body, "name");
        long id = r.Next();
        var avatar = body.TryGetProperty("avatar", out var picture) ? await Image(r, "avatars", id, picture) : null;
        long guild = ch.Id("guild_id");
        string token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(24));
        await r.Db.Write("""
            INSERT INTO dbo.webhooks (id,type,name,avatar,guild_id,channel_id,user_id,application_id,token)
            VALUES (@id,1,@name,@avatar,@g,@c,@u,(SELECT id FROM dbo.applications WHERE bot_user_id=@u),@token)
            """, ("id", id), ("name", name), ("avatar", avatar), ("g", guild), ("c", channel), ("u", r.User), ("token", token));
        await AnnounceHook(r, guild, channel);
        return Results.Json(await ProjectHook(r, await ReadHook(r, id)));
    }
    private static async Task<IResult> GuildHooks(Request r)
    {
        long guild = r.Id("guildId");
        await r.Guild.Authority(guild, ManageHooks);
        var found = await r.Db.Rows("SELECT " + HookFields + " FROM dbo.webhooks WHERE guild_id=@g ORDER BY id", ("g", guild));
        var visible = new List<GuildRow>();
        foreach (var hook in found)
            if (hook["channel_id"] != null && await CanManageHook(r, hook.Id("channel_id"))) visible.Add(await ProjectHook(r, hook));
        return Results.Json(visible);
    }
    private static async Task<IResult> Hook(Request r)
    {
        var hook = await AccessHook(r);
        if (r.Method == "GET") return Results.Json(await ProjectHook(r, hook));
        long channel = hook.Id("channel_id");
        long? guild = hook["guild_id"] == null ? null : hook.Id("guild_id");
        if (r.Method == "DELETE")
        {
            await UnlinkHookAttachments(r,hook.Id(),null);
            var affected = await r.Db.Rows("SELECT id,channel_id,guild_id FROM dbo.messages WHERE webhook_id=@id ORDER BY channel_id,id", ("id", hook.Id()));
            await r.Db.Write("DELETE FROM dbo.messages WHERE webhook_id=@id; DELETE FROM dbo.webhooks WHERE id=@id", ("id", hook.Id()));
            foreach (var group in affected.Where(m => m["guild_id"] != null && m["channel_id"] != null).GroupBy(m => (guild: m.Id("guild_id"), channel: m.Id("channel_id"))))
            {
                await RepairChannel(r, group.Key.channel, group.Count());
                var audience = await r.Guild.Audience(group.Key.guild, group.Key.channel);
                foreach (var batch in group.Chunk(100)) r.Guild.Emit(audience, "MESSAGE_DELETE_BULK", new { channel_id = Snow(group.Key.channel), guild_id = Snow(group.Key.guild), ids = batch.Select(x => x["id"]).ToArray() });
            }
            await AnnounceHook(r, guild, channel);
            return Results.NoContent();
        }
        var body = await r.Body();
        GuildInput.Only(body, "name", "avatar", "channel_id");
        var fields = new Dictionary<string, object?>();
        if (body.TryGetProperty("name", out _)) fields["name"] = await HookName(r, body, "name");
        if (body.TryGetProperty("avatar", out var image)) fields["avatar"] = await Image(r, "avatars", hook.Id(), image);
        if (body.TryGetProperty("channel_id", out var target))
        {
            if (r.Http.Request.RouteValues.ContainsKey("hookToken")) throw GuildError.Invalid("Cannot self-move webhook between channels");
            var next = await HookChannel(r, GuildInput.Id(target, "channel_id"));
            if (guild == null || next["guild_id"] == null || next.Id("guild_id") != guild || next.Int("type") is not (0 or 5 or 15 or 16) || !await CanManageHook(r, next.Id())) throw GuildError.Denied();
            if (next.Id() != channel)
            {
                int max = await r.Setting("limits_channel_maxWebhooks", 100);
                if (max > 0 && Convert.ToInt64(await r.Db.Scalar("SELECT COUNT_BIG(*) FROM dbo.webhooks WHERE channel_id=@c", ("c", next.Id()))) >= max) throw new GuildError(400, 30007, "Maximum number of webhooks reached");
                await AnnounceHook(r, guild, next.Id());
            }
            fields["channel_id"] = next.Id();
        }
        if (fields.Count == 0) throw GuildError.Invalid("Empty webhook update");
        await r.Db.Update("webhooks", fields, "id=@id", ("id", hook.Id()));
        await AnnounceHook(r, guild, channel);
        return r.Http.Request.RouteValues.ContainsKey("hookToken") ? Results.NoContent() : Results.Json(await ProjectHook(r, await ReadHook(r, hook.Id())));
    }

    private static Task RepairChannel(Request r, long channel, int removed) => r.Db.Write("""
        UPDATE c SET last_message_id=(SELECT MAX(m.id) FROM dbo.messages m WHERE m.channel_id=c.id AND (m.flags & 64)=0),
            message_count=CASE WHEN type IN (10,11,12) AND message_count IS NOT NULL THEN IIF(message_count>@n,message_count-@n,0) ELSE message_count END
        FROM dbo.channels c WHERE c.id=@c
        """, ("c", channel), ("n", removed));
}
