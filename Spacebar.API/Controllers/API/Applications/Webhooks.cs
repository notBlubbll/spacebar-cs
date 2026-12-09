// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    private const ulong ManageHooks = 1UL << 29;
    private const string HookFields = "id,type,name,avatar,token,guild_id,channel_id,user_id,application_id,source_guild_id,source_channel_id";
    private static GuildError UnknownHook() => new(404, 10015, "Unknown webhook");

    private static async Task<bool> CanManageHook(Request r, long channel) =>
        (await ChannelAccess.BitsAsync(r.Db, r.User, channel) & (ManageHooks | GuildPerm.View)) == (ManageHooks | GuildPerm.View);
    // discord-oss webhooks/#webhook_id assertCanManageWebhook asserts MFA for MANAGE_WEBHOOKS.
    private static Task AssertManageHookMfa(Request r, long guild) =>
        GuildMfa.RequireAsync(new GuildStore(r.Connection, r.Transaction, r.Ct), guild, r.User, ManageHooks, r.Ct);
    private static Task<GuildRow> HookChannel(Request r, long channel) =>
        EfApplicationReads.HookChannelRow(r.Http, channel, r.Ct);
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
            // LEFT([key], LEN(@prefix))=@prefix is a character prefix, not LIKE: underscores in the setting name stay literal.
            await using var config = EfApplicationReads.Bound(r.Connection, r.Transaction);
            var prefix = setting + "_";
            var items = await config.ConfigEntries.AsNoTracking().Where(c => c.Key.Substring(0, prefix.Length) == prefix).Select(c => c.Value).ToListAsync(r.Ct);
            return await r.Setting(setting, items.Count == 0 ? fallback : items.Select(i => JsonSerializer.Deserialize<string>(i!)!).ToArray());
        }
        if ((await Words("user_blockedContains", defaultContains)).Any(s => text.Contains(s, StringComparison.OrdinalIgnoreCase)) ||
            (await Words("user_blockedEquals", defaultEquals)).Contains(text, StringComparer.OrdinalIgnoreCase)) throw GuildError.Invalid(key);
        return text;
    }
    private static async Task<GuildRow> ReadHook(Request r, long id)
    {
        // GET has no prior in-request write to observe, so it reads through EF; the
        // non-GET UPDLOCK read stays raw to keep the lock-until-commit semantics.
        if (r.Method == "GET") return await EfApplicationReads.HookRow(r.Http, id, r.Ct) ?? throw UnknownHook();
        return (await r.Db.Rows($"SELECT {HookFields} FROM dbo.webhooks WITH (UPDLOCK) WHERE id=@id", ("id", id))).SingleOrDefault() ?? throw UnknownHook();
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
            await AssertManageHookMfa(r, hook.Id("guild_id"));
        }
        else if (hook["user_id"] == null || hook.Id("user_id") != r.User) throw UnknownHook();
        return hook;
    }
    private static async Task<GuildRow> ProjectHook(Request r, GuildRow hook)
    {
        r.Http.Response.Headers.CacheControl = "no-store";
        hook["user"] = await PublicUser(r, hook["user_id"]);
        await using var sources = EfApplicationReads.Bound(r.Connection, r.Transaction);
        if (hook["source_guild_id"] != null)
        {
            long guildId = hook.Id("source_guild_id");
            var guild = await sources.Guilds.AsNoTracking().Where(g => g.Id == guildId).Select(g => new { g.Id, g.Name, g.Icon }).FirstOrDefaultAsync(r.Ct);
            hook["source_guild"] = guild == null ? null : EfGuildReads.Row(("id", (object?)guild.Id), ("name", (object?)guild.Name), ("icon", (object?)guild.Icon));
        }
        if (hook["source_channel_id"] != null)
        {
            long channelId = hook.Id("source_channel_id");
            var channel = await sources.Channels.AsNoTracking().Where(c => c.Id == channelId).Select(c => new { c.Id, c.Name }).FirstOrDefaultAsync(r.Ct);
            hook["source_channel"] = channel == null ? null : EfGuildReads.Row(("id", (object?)channel.Id), ("name", (object?)channel.Name));
        }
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
        if (ch["guild_id"] != null) await AssertManageHookMfa(r, ch.Id("guild_id"));
        if (r.Method == "GET")
        {
            var hooks = await EfApplicationReads.HooksByChannel(r.Http, channel, r.Ct);
            foreach (var hook in hooks) await ProjectHook(r, hook);
            return Results.Json(hooks);
        }
        if (ch["guild_id"] == null || ch.Int("type") is not (0 or 5 or 15 or 16)) throw GuildError.Invalid("Webhooks require a guild text, announcement, forum or media channel");
        int max = await r.Setting("limits_channel_maxWebhooks", 100);
        if (max > 0 && await EfApplicationReads.HookChannelCount(r.Http, channel, r.Ct) >= max) throw new GuildError(400, 30007, "Maximum number of webhooks reached");
        var body = await r.Body();
        GuildInput.Only(body, "name", "avatar");
        var name = await HookName(r, body, "name");
        long id = r.Next();
        var avatar = body.TryGetProperty("avatar", out var picture) ? await Image(r, "avatars", id, picture) : null;
        long guild = ch.Id("guild_id");
        string token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(24));
        // EF twin of the webhook INSERT. The application_id scalar subquery errors when more than one
        // application owns the bot (bot_user_id is unique, so SingleOrDefault matches that contract) and
        // stores NULL when the user has no application.
        await using var created = EfApplicationReads.Bound(r.Connection, r.Transaction);
        long? applicationId = await created.Applications.Where(a => a.BotUserId == r.User).Select(a => (long?)a.Id).SingleOrDefaultAsync(r.Ct);
        created.Webhooks.Add(new Webhook
        {
            Id = id, Type = 1, Name = name, Avatar = avatar, GuildId = guild, ChannelId = channel,
            UserId = r.User, ApplicationId = applicationId, Token = token,
        });
        await created.SaveChangesAsync(r.Ct);
        await AnnounceHook(r, guild, channel);
        return Results.Json(await ProjectHook(r, await ReadHook(r, id)));
    }
    private static async Task<IResult> GuildHooks(Request r)
    {
        long guild = r.Id("guildId");
        await r.Guild.Authority(guild, ManageHooks);
        await r.Guild.RequireMfa(guild, ManageHooks);
        var found = await EfApplicationReads.HooksByGuild(r.Http, guild, r.Ct);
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
            var affected = await EfApplicationReads.AffectedHookMessages(r.Http, hook.Id(), r.Ct);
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
                if (max > 0 && await EfApplicationReads.HookChannelCount(r.Http, next.Id(), r.Ct) >= max) throw new GuildError(400, 30007, "Maximum number of webhooks reached");
                await AnnounceHook(r, guild, next.Id());
            }
            fields["channel_id"] = next.Id();
        }
        if (fields.Count == 0) throw GuildError.Invalid("Empty webhook update");
        await r.Db.Update("webhooks", fields, "id=@id", ("id", hook.Id()));
        await AnnounceHook(r, guild, channel);
        // Both webhook routes (with and without token) answer 200 with the webhook JSON.
        return Results.Json(await ProjectHook(r, await ReadHook(r, hook.Id())));
    }

    // webhooks/util assertWebhookOwnerActive: a webhook whose owning user was disabled or deleted
    // cannot be executed. The owning user is hook.user_id, not the pseudo-user that authored the
    // messages (which is the webhook itself).
    private static async Task AssertHookOwnerActive(Request r, GuildRow hook)
    {
        if (hook["user_id"] == null) return;
        var owner = await r.Db.Rows("SELECT disabled,deleted FROM dbo.users WHERE id=@id", ("id", hook["user_id"]));
        if (owner.Count == 0 || owner[0]["disabled"] is true || owner[0]["deleted"] is true)
            throw new GuildError(403, 0, "Webhook owner account unavailable");
    }

    private static async Task RepairChannel(Request r, long channel, int removed)
    {
        // EF twin of the channel repair UPDATE: last_message_id is MAX(id) of non-ephemeral messages
        // (NULL when none remain); message_count only moves for thread types and only when it was non-null.
        await using var ef = EfApplicationReads.Bound(r.Connection, r.Transaction);
        await ef.Channels.Where(c => c.Id == channel).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.LastMessageId, c => ef.Messages.Where(m => m.ChannelId == c.Id && (m.Flags & 64) == 0).Max(m => (long?)m.Id))
            .SetProperty(c => c.MessageCount, c => (c.Type == 10 || c.Type == 11 || c.Type == 12) && c.MessageCount != null
                ? (c.MessageCount > removed ? c.MessageCount - removed : 0) : c.MessageCount), r.Ct);
    }

    // Slack-compatible incoming webhook adapter: discord-oss 5ca66ac3
    // src/api/routes/webhooks/#webhook_id/#webhook_token/slack.ts. Reuses the exact
    // Run/TokenHook plumbing MapApplications wires for /github, so this route needs no
    // change to that method or to Program.cs beyond the one reported Map* call below.
    private static readonly Dictionary<string, int> SlackColors = new(StringComparer.Ordinal)
    { ["good"] = 0x2eb886, ["warning"] = 0xdaa038, ["danger"] = 0xa30200 };

    public static void MapSlackWebhooks(this WebApplication app) =>
        app.MapMethods(TokenHook + "/slack", ["POST"], (Func<HttpContext, Task<IResult>>)(context => Run(context, SlackMessage)));

    private static string? SlackText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        text = Regex.Replace(text, "<!(?:channel|everyone)>", "@everyone");
        text = Regex.Replace(text, "<!here>", "@here");
        text = Regex.Replace(text, @"<((?:https?|mailto):[^|>]+)\|([^>]+)>", "[$2]($1)");
        text = Regex.Replace(text, @"<((?:https?|mailto):[^>]+)>", "$1");
        return text.Replace("&lt;", "<").Replace("&gt;", ">").Replace("&amp;", "&");
    }

    private static Dictionary<string, object?> SlackEmbed(JsonElement a)
    {
        if (a.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("attachments");
        string? Str(JsonElement obj, string key) => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        string? colorRaw = Str(a, "color");
        int? color = colorRaw == null ? null
            : SlackColors.TryGetValue(colorRaw, out var named) ? named
            : int.TryParse(colorRaw.TrimStart('#'), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex) ? hex : null;
        double? ts = null;
        if (a.TryGetProperty("ts", out var tsProp))
        {
            if (tsProp.ValueKind == JsonValueKind.Number && tsProp.TryGetDouble(out var n)) ts = n;
            else if (tsProp.ValueKind == JsonValueKind.String && double.TryParse(tsProp.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n2)) ts = n2;
        }
        string description = string.Join("\n", new[] { SlackText(Str(a, "pretext")), SlackText(Str(a, "text")) }.Where(s => !string.IsNullOrEmpty(s)));
        var embed = new Dictionary<string, object?> { ["type"] = "rich" };
        if (Str(a, "title") is string title) embed["title"] = SlackText(title);
        if (Str(a, "title_link") is string link) embed["url"] = link;
        if (!string.IsNullOrEmpty(description)) embed["description"] = description;
        if (color != null) embed["color"] = color;
        if (Str(a, "author_name") is string authorName) embed["author"] = new { name = authorName, url = Str(a, "author_link"), icon_url = Str(a, "author_icon") };
        if (a.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Array && fields.GetArrayLength() > 0)
            embed["fields"] = fields.EnumerateArray().Select(f => new
            {
                name = SlackText(Str(f, "title")) is { Length: > 0 } n ? n : "\u200b",
                value = SlackText(Str(f, "value")) is { Length: > 0 } v ? v : "\u200b",
                inline = f.ValueKind == JsonValueKind.Object && f.TryGetProperty("short", out var s) && s.ValueKind == JsonValueKind.True,
            }).ToArray();
        if (Str(a, "image_url") is string img) embed["image"] = new { url = img };
        if (Str(a, "thumb_url") is string thumb) embed["thumbnail"] = new { url = thumb };
        if (Str(a, "footer") is string footer) embed["footer"] = new { text = footer, icon_url = Str(a, "footer_icon") };
        if (ts is >= -62135596800 and < 253402300800) embed["timestamp"] = DateTimeOffset.FromUnixTimeMilliseconds((long)(ts.Value * 1000)).UtcDateTime;
        return embed;
    }

    private static async Task<IResult> SlackMessage(Request r)
    {
        var hook = await AccessHook(r);
        if (hook.Int("type") != 1) throw GuildError.Denied();
        await AssertHookOwnerActive(r, hook);
        var channel = await TargetChannel(r, hook);
        JsonElement raw;
        if (r.Http.Request.HasFormContentType)
        {
            var form = await r.Http.Request.ReadFormAsync(r.Ct);
            if (form.TryGetValue("payload", out var values) && values.Count == 1 && values[0] is string json)
            {
                try { raw = JsonSerializer.Deserialize<JsonElement>(json); }
                catch (JsonException) { throw new GuildError(400, 50035, "Invalid Slack payload"); }
            }
            else throw new GuildError(400, 50035, "Invalid Slack payload");
        }
        else
        {
            raw = await r.Body();
            if (raw.ValueKind == JsonValueKind.Object && raw.TryGetProperty("payload", out var encoded) && encoded.ValueKind == JsonValueKind.String)
            {
                try { raw = JsonSerializer.Deserialize<JsonElement>(encoded.GetString()!); }
                catch (JsonException) { throw new GuildError(400, 50035, "Invalid Slack payload"); }
            }
        }
        if (raw.ValueKind != JsonValueKind.Object) throw new GuildError(400, 50035, "Invalid Slack payload");

        var payload = new Dictionary<string, object?>();
        if (raw.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String && SlackText(textProp.GetString()) is { Length: > 0 } content)
            payload["content"] = content;
        if (raw.TryGetProperty("username", out var userProp) && userProp.ValueKind == JsonValueKind.String && userProp.GetString() is { Length: > 0 } username)
            payload["username"] = username;
        if (raw.TryGetProperty("icon_url", out var iconProp) && iconProp.ValueKind == JsonValueKind.String && iconProp.GetString() is { Length: > 0 } icon)
            payload["avatar_url"] = icon;
        if (raw.TryGetProperty("attachments", out var attachments) && attachments.ValueKind == JsonValueKind.Array && attachments.GetArrayLength() > 0)
            payload["embeds"] = attachments.EnumerateArray().Take(10).Select(SlackEmbed).ToArray();
        var body = JsonSerializer.SerializeToElement(payload);
        return await SaveHookMessage(r, hook, channel, null, body, null, false);
    }
}
