// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;
using System.Text.RegularExpressions;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    private const string MessageFields = "id,channel_id,guild_id,webhook_id,application_id,author_id,type,content,[timestamp],edited_timestamp,tts,mention_everyone,flags,pinned_at,embeds,components,nonce,username,avatar,poll";
    private static async Task<GuildRow> HookMessageRow(Request r, long channel, long id, long hook)
    {
        // EF twin of SELECT MessageFields WHERE id=@m AND webhook_id=@h AND channel_id=@c AND (flags & 64)=0.
        // Bound so a message inserted earlier in this transaction is visible.
        await using var ef = EfApplicationReads.Bound(r.Connection, r.Transaction);
        var row = await ef.Messages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id && m.WebhookId == hook && m.ChannelId == channel && (m.Flags & 64) == 0, r.Ct);
        return row == null ? throw new GuildError(404, 10008, "Unknown Message") : EfApplicationReads.MessageRow(row);
    }

    private static async Task<GuildRow> ProjectMessage(Request r, GuildRow m, GuildRow? hook)
    {
        ParseColumns(m, "embeds", "components", "poll");
        m["pinned"] = m["pinned_at"] != null;
        m["author"] = hook == null ? await PublicUser(r, m["author_id"]) : new { id = hook["id"], username = m["username"] ?? hook["name"], avatar = m["avatar"] ?? hook["avatar"], discriminator = "0000", bot = true, public_flags = 0 };
        m.Remove("author_id");
        m.Remove("username"); m.Remove("avatar");
        var id = m.Id();
        await using var projected = EfApplicationReads.Bound(r.Connection, r.Transaction);
        var mentionIds = await projected.MessageUserMentions.AsNoTracking().Where(x => x.MessageId == id).Select(x => x.UserId).ToListAsync(r.Ct);
        var mentionUsers = mentionIds.Count == 0 ? [] : await projected.Users.AsNoTracking().Where(u => mentionIds.Contains(u.Id))
            .Select(u => new { u.Id, u.Username, u.Discriminator, u.Avatar, u.Bot, u.System, u.Banner, u.AccentColor, u.PublicFlags, u.AvatarDecorationData }).ToListAsync(r.Ct);
        m["mentions"] = mentionUsers.Select(u => EfGuildReads.Row(
            ("id", (object?)u.Id), ("username", (object?)u.Username), ("discriminator", (object?)u.Discriminator), ("avatar", (object?)u.Avatar),
            ("bot", (object?)u.Bot), ("system", (object?)u.System), ("banner", (object?)u.Banner), ("accent_color", (object?)u.AccentColor),
            ("public_flags", (object?)u.PublicFlags), ("avatar_decoration_data", (object?)u.AvatarDecorationData))).ToList();
        m["mention_roles"] = (await projected.MessageRoleMentions.AsNoTracking().Where(x => x.MessageId == id).Select(x => x.RoleId).ToListAsync(r.Ct))
            .Select(role => (object?)EfGuildReads.Cell("role_id", role)).ToArray();
        var files = await projected.Attachments.AsNoTracking().Where(a => a.MessageId == id).OrderBy(a => a.Id)
            .Select(a => new { a.Id, a.Filename, a.Size, a.ContentType, a.Width, a.Height, a.Description, a.Flags, a.Title }).ToListAsync(r.Ct);
        var attachments = files.Select(a => EfGuildReads.Row(
            ("id", (object?)a.Id), ("filename", (object?)a.Filename), ("size", (object?)a.Size), ("content_type", (object?)a.ContentType),
            ("width", (object?)a.Width), ("height", (object?)a.Height), ("description", (object?)a.Description), ("flags", (object?)a.Flags), ("title", (object?)a.Title))).ToList();
        foreach (var file in attachments)
        {
            var url = $"{r.Settings.Cdn}/attachments/{m["channel_id"]}/{file["id"]}/{Uri.EscapeDataString((string)file["filename"]!)}";
            file["url"] = file["proxy_url"] = url;
        }
        m["attachments"] = attachments;
        return m;
    }
    private static async Task<GuildRow> TargetChannel(Request r, GuildRow hook)
    {
        if (hook["channel_id"] == null || hook["guild_id"] == null) throw UnknownHook();
        var channel = await HookChannel(r, hook.Id("channel_id"));
        if (channel["guild_id"] == null || channel.Id("guild_id") != hook.Id("guild_id")) throw UnknownHook();
        if (r.Http.Request.Query.TryGetValue("thread_id", out var requested))
        {
            var thread = await HookChannel(r, GuildInput.Id(requested.ToString(), "thread_id"));
            if (thread.Int("type") is not (10 or 11) || thread["parent_id"] == null || thread.Id("parent_id") != channel.Id() || thread.Id("guild_id") != channel.Id("guild_id")) throw GuildError.Channel();
            channel = thread;
        }
        if (r.Method is "POST" or "PATCH")
        {
            if (channel.Int("type") is not (0 or 5 or 10 or 11)) throw GuildError.Invalid("Channel does not accept webhook messages");
            if (channel["thread_metadata"] is JsonElement { ValueKind: JsonValueKind.Object } meta &&
                (meta.TryGetProperty("locked", out var l) && l.ValueKind == JsonValueKind.True || meta.TryGetProperty("archived", out var a) && a.ValueKind == JsonValueKind.True)) throw GuildError.Denied();
        }
        return channel;
    }

    private static long? RouteMessageId(Request r)
    {
        if (r.Http.Request.RouteValues["messageId"] is not string raw) return null;
        if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0) throw new GuildError(404, 10008, "Unknown Message");
        return id;
    }

    private static Followup? InteractionFollowup(Request r)
    {
        if (Registry == null) return null;
        if (!r.Http.Request.RouteValues.TryGetValue("hookId", out var raw) || !long.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), out var hookId)) return null;
        if (r.Http.Request.RouteValues["hookToken"] is not string token) return null;
        return Registry.Find(hookId, token);
    }

    // A real webhook token is stable across executions, so there is no per-execution response
    // id to remember: @original addresses the latest message this webhook produced in the target
    // channel, which is the message the most recent execute returned to its caller.
    private static async Task<GuildRow> OriginalHookMessageRow(Request r, long channel, long hook)
    {
        await using var ef = EfApplicationReads.Bound(r.Connection, r.Transaction);
        long id = await ef.Messages.AsNoTracking()
            .Where(m => m.WebhookId == hook && m.ChannelId == channel && (m.Flags & 64) == 0)
            .OrderByDescending(m => m.Id).Select(m => (long?)m.Id).FirstOrDefaultAsync(r.Ct)
            ?? throw new GuildError(404, 10008, "Unknown Message");
        return await HookMessageRow(r, channel, id, hook);
    }

    private static async Task<IResult> HookMessage(Request r)
    {
        bool hasMessage = r.Http.Request.RouteValues.ContainsKey("messageId");
        if ((hasMessage || r.Method == "POST") && InteractionFollowup(r) is { } followup) return await InteractionHookMessage(r, followup, hasMessage);
        bool original = hasMessage && r.Http.Request.RouteValues["messageId"] is "@original";
        GuildRow hook;
        // A token that does not belong to this webhook is an unknown resource on the @original
        // path (the sibling token routes keep AccessHook's 50027 Invalid webhook token error).
        try { hook = await AccessHook(r); }
        catch (GuildError) when (original) { throw UnknownHook(); }
        if (hook.Int("type") != 1) throw GuildError.Denied();
        await AssertHookOwnerActive(r, hook);
        var channel = await TargetChannel(r, hook);
        long? message = null;
        GuildRow? existing = null;
        if (hasMessage)
        {
            if (original) { existing = await OriginalHookMessageRow(r, channel.Id(), hook.Id()); message = existing.Id(); }
            else { message = RouteMessageId(r); existing = await EfApplicationReads.HookMessageRow(r.Http, channel.Id(), message.Value, hook.Id(), r.Ct); }
        }
        if (r.Method == "GET") return await MessageResponse(r, await ProjectMessage(r, existing!, hook));
        if (r.Method == "DELETE")
        {
            await UnlinkHookAttachments(r,hook.Id(),message);
            await using var removed = EfApplicationReads.Bound(r.Connection, r.Transaction);
            await removed.Messages.Where(m => m.Id == message && m.WebhookId == hook.Id() && m.ChannelId == channel.Id()).ExecuteDeleteAsync(r.Ct);
            await RepairChannel(r, channel.Id(), 1);
            r.Guild.Emit(await r.Guild.Audience(channel.Id("guild_id"), channel.Id()), "MESSAGE_DELETE", new { id = Snow(message!.Value), channel_id = channel["id"], guild_id = channel["guild_id"] });
            return Results.NoContent();
        }
        JsonElement body;
        IFormFileCollection? files = null;
        if (r.Http.Request.HasFormContentType)
        {
            var form = await r.Http.Request.ReadFormAsync(r.Ct);
            files = form.Files;
            if (form["payload_json"].Count > 1) throw GuildError.Invalid("payload_json");
            body = form["payload_json"].FirstOrDefault() is string json ? JsonSerializer.Deserialize<JsonElement>(json) : JsonSerializer.SerializeToElement(new { });
        }
        else body = await r.Body();
        return await SaveHookMessage(r, hook, channel, existing, body, files, false);
    }
    private static readonly HttpClient AvatarClient = new(new SocketsHttpHandler { AllowAutoRedirect = true, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        { Timeout = TimeSpan.FromSeconds(10) };

    // discord-oss e9d908f3 src/api/util/handlers/Message.ts:571 fetchPublicUrl + handleFile.
    // Returns the stored avatar name (MD5 content id, a_ prefix when animated) or null when the
    // URL is unreachable, is not an image, or exceeds the CDN attachment limit.
    private static async Task<string?> ImportWebhookAvatar(Request r, long hookId, string url)
    {
        try
        {
            using var response = await AvatarClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, r.Ct);
            if (!response.IsSuccessStatusCode) return null;
            var type = response.Content.Headers.ContentType?.MediaType;
            if (type == null || !type.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;
            var policy = await CdnPolicy.Load(r.Http);
            await using var stream = await response.Content.ReadAsStreamAsync(r.Ct);
            var bytes = await MediaStore.ReadBounded(stream, policy.Max, r.Ct);
            if (bytes.Length == 0) return null;
            var info = MediaContent.Detect(bytes);
            if (!info.Mime.StartsWith("image/", StringComparison.Ordinal)) return null;
            string name = CdnImageVariants.Hash(bytes, info.Mime);
            var media = new MediaStore(r.Http.RequestServices.GetRequiredService<IConfiguration>(), r.Http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath);
            await media.Write($"avatars/{hookId}/{name}", info.StripMetadata(bytes), r.Ct);
            return name;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or BadHttpRequestException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<IResult> SaveHookMessage(Request r, GuildRow hook, GuildRow channel, GuildRow? existing, JsonElement body, IFormFileCollection? uploads, bool defaultWait)
    {
        bool wait = !r.Http.Request.Query.ContainsKey("wait") ? defaultWait : r.Http.Request.Query["wait"].ToString() switch { "true" => true, "false" => false, _ => throw GuildError.Invalid("wait") };
        GuildInput.Only(body, "content", "username", "avatar_url", "tts", "embeds", "allowed_mentions", "components", "attachments", "flags", "nonce", "poll");
        bool create = existing == null;
        long channelId = channel.Id(), guildId = channel.Id("guild_id"), id = existing?.Id() ?? r.Next();
        if (create && await r.Setting("limits_absoluteRate_sendMessage_enabled", true))
        {
            int window = await r.Setting("limits_absoluteRate_sendMessage_window", 60000), limit = await r.Setting("limits_absoluteRate_sendMessage_limit", 200);
            // Retained raw: DATEADD(..., SYSUTCDATETIME()) is the server clock.
            long count = Convert.ToInt64(await r.Db.Scalar("SELECT COUNT_BIG(*) FROM dbo.messages WHERE channel_id=@c AND [timestamp]>DATEADD(millisecond,-@window,SYSUTCDATETIME())", ("c", channelId), ("window", window)));
            if (count >= limit) throw new GuildError(429, 0, "Too many messages in this channel");
        }
        string? avatar = (string?)(existing?["avatar"] ?? hook["avatar"]);
        if (body.TryGetProperty("avatar_url", out var avatarUrl) && avatarUrl.ValueKind != JsonValueKind.Null)
        {
            string url = GuildInput.String(avatarUrl,"avatar_url",0,2048);
            // Message.ts:571-584: fetch an http(s) avatar, keep it only when it is an image within
            // the CDN size limit, and silently leave the previous avatar otherwise.
            if (Uri.TryCreate(url,UriKind.Absolute,out var uri) && uri.Scheme is "http" or "https")
                avatar = await ImportWebhookAvatar(r,hook.Id(),url) ?? avatar;
        }
        string? username = body.TryGetProperty("username", out _) ? await HookName(r, body, "username") : (string?)(existing?["username"] ?? hook["name"]);
        bool tts = body.TryGetProperty("tts", out var t) ? GuildInput.Bool(t, "tts") : existing?["tts"] is true;
        var maxContent = tts ? await r.Setting("limits_message_maxTTSCharacters", 160) : await r.Setting("limits_message_maxCharacters", 1048576);
        string content = body.TryGetProperty("content", out var text) ? GuildInput.String(text, "content", 0, maxContent) : (string?)existing?["content"] ?? "";
        string ArrayValue(JsonElement value, string field, int max)
        {
            if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > max || value.EnumerateArray().Any(el => el.ValueKind != JsonValueKind.Object)) throw GuildError.Invalid(field);
            return value.GetRawText();
        }
        string ArrayField(string field, int max)
        {
            if (!body.TryGetProperty(field, out var value)) return (string?)existing?[field] ?? "[]";
            return ArrayValue(value, field, max);
        }
        string embeds = ArrayField("embeds", await r.Setting("limits_message_maxEmbeds", 20));
        // Webhook.ts applyWebhookComponents: components are accepted from application-owned
        // webhooks only, and from other webhooks only when the caller passes with_components=true;
        // interactive components are always refused for non-application webhooks.
        bool hasComponents = body.TryGetProperty("components", out var componentsValue);
        if (hasComponents && hook["application_id"] == null)
        {
            if (r.Http.Request.Query["with_components"].ToString() != "true") hasComponents = false;
            else if (HasInteractiveComponents(componentsValue)) throw new GuildError(400, 50035, "Invalid form body: components (COMPONENT_INTERACTIVE_NOT_ALLOWED)");
        }
        string components = hasComponents ? ArrayValue(componentsValue, "components", 40) : (string?)existing?["components"] ?? "[]";
        int flags = body.TryGetProperty("flags", out var f) ? GuildInput.Number(f, "flags", 0, int.MaxValue) : existing?.Int("flags") ?? 0;
        if ((flags & ~(4 | 4096 | 32768)) != 0) throw GuildError.Invalid("flags");
        string? nonce = body.TryGetProperty("nonce", out var n) ? GuildInput.String(n, "nonce", 0, 64) : existing?["nonce"] as string;
        // IncomingWebhookRequestPartial/IncomingWebhookUpdateRequestPartial both declare poll.
        string? poll = body.TryGetProperty("poll", out var pollValue) && pollValue.ValueKind != JsonValueKind.Null ? BuildPoll(pollValue) : null;
        await using var existingFiles = EfApplicationReads.Bound(r.Connection, r.Transaction);
        var attached = (await existingFiles.Attachments.AsNoTracking().Where(a => a.MessageId == id).Select(a => new { a.Id, a.Filename }).ToListAsync(r.Ct))
            .Select(a => EfGuildReads.Row(("id", (object?)a.Id), ("filename", (object?)a.Filename))).ToList();
        var files = await HookAttachments(r, id, channelId, attached, body, uploads);
        if (string.IsNullOrWhiteSpace(content) && JsonSerializer.Deserialize<JsonElement>(embeds).GetArrayLength() == 0 && JsonSerializer.Deserialize<JsonElement>(components).GetArrayLength() == 0 && poll == null && files.Count == 0)
            throw new GuildError(400, 50006, "Cannot send an empty message");

        var args = new (string, object?)[] { ("id", id), ("h", hook.Id()), ("a", hook["application_id"]), ("c", channelId), ("g", guildId), ("text", content), ("username", username), ("avatar", avatar), ("tts", tts), ("embeds", embeds), ("components", components), ("flags", flags), ("nonce", nonce), ("poll", poll) };
        if (create)
        {
            // Webhook pseudo-user is a public message author only; it owns no session, rights, or login secret.
            await r.Db.Write("""
                IF NOT EXISTS(SELECT 1 FROM dbo.users WITH (UPDLOCK) WHERE id=@h)
                    INSERT INTO dbo.users (id,username,discriminator,avatar,data,fingerprints,created_at,rights,premium,premium_type,verified,desktop,mobile,bot,bio,system,nsfw_allowed,mfa_enabled,disabled,deleted,flags,public_flags,purchased_flags,premium_usage_flags)
                    VALUES (@h,@username,N'0000',@avatar,(SELECT CONVERT(varchar(33),SYSUTCDATETIME(),126)+'Z' AS valid_tokens_since FOR JSON PATH,WITHOUT_ARRAY_WRAPPER),N'[]',SYSUTCDATETIME(),0,0,0,1,0,0,1,N'',0,0,0,0,0,0,0,0,0);
                INSERT INTO dbo.messages (id,channel_id,guild_id,webhook_id,application_id,author_id,username,avatar,type,content,[timestamp],tts,mention_everyone,flags,embeds,components,nonce,poll,reactions)
                VALUES (@id,@c,@g,@h,@a,@h,@username,@avatar,0,@text,SYSUTCDATETIME(),@tts,0,@flags,@embeds,@components,@nonce,@poll,N'[]');
                UPDATE dbo.channels SET last_message_id=CASE WHEN last_message_id>@id THEN last_message_id ELSE @id END,
                    message_count=CASE WHEN type IN (10,11) THEN COALESCE(message_count,0)+1 ELSE message_count END WHERE id=@c;
                """, args);
        }
        else await r.Db.Write("""
            UPDATE dbo.messages SET content=@text,username=@username,avatar=@avatar,tts=@tts,flags=@flags,embeds=@embeds,components=@components,nonce=@nonce,poll=COALESCE(@poll,poll),edited_timestamp=SYSUTCDATETIME()
            WHERE id=@id AND channel_id=@c AND webhook_id=@h
            """, args);
        foreach (var file in files.Where(f => f.Bytes != null))
        {
            await using var stored = EfApplicationReads.Bound(r.Connection, r.Transaction);
            stored.Attachments.Add(new Attachment
            {
                Id = file.Id, MessageId = id, ChannelId = channelId, Filename = file.Name, Size = file.Bytes!.Length,
                ContentType = file.Info.Mime, Width = file.Info.Width, Height = file.Info.Height, Description = file.Description,
            });
            await stored.SaveChangesAsync(r.Ct);
            r.Files.Add(($"attachments/{channelId}/{file.Id}/{file.Name}", file.Info.StripMetadata(file.Bytes)));
        }
        if (create || body.TryGetProperty("content", out _) || body.TryGetProperty("allowed_mentions", out _)) await MessageMentions(r, id, guildId, content, body);
        var result = await ProjectMessage(r, await HookMessageRow(r, channelId, id, hook.Id()), hook);
        r.Guild.Emit(await r.Guild.Audience(guildId, channelId), create ? "MESSAGE_CREATE" : "MESSAGE_UPDATE", result);
        return !create || wait ? await MessageResponse(r,result) : Results.NoContent();
    }

    // Webhook.ts interactive(): a node is interactive when it is a non-link button, a non-default
    // menu action, any select/input/text-display type, or contains one (components/accessory/component,
    // and an overflow menu's groups).
    private static bool HasInteractiveNode(JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object) return false;
        int? type = node.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var n) ? n : null;
        int? style = node.TryGetProperty("style", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var st) ? st : null;
        if ((type == 2 && style is not (5 or 6)) || (type == 26 && style != 3) || type is 3 or 4 or 5 or 6 or 7 or 8) return true;
        if (node.TryGetProperty("components", out var children) && HasInteractiveComponents(children)) return true;
        if (node.TryGetProperty("accessory", out var accessory) && HasInteractiveNode(accessory)) return true;
        if (node.TryGetProperty("component", out var component) && HasInteractiveNode(component)) return true;
        return type == 25 && node.TryGetProperty("groups", out var groups) && groups.ValueKind == JsonValueKind.Array &&
            groups.EnumerateArray().Any(group => group.ValueKind == JsonValueKind.Object &&
                group.TryGetProperty("components", out var nested) && HasInteractiveComponents(nested));
    }

    private static bool HasInteractiveComponents(JsonElement nodes) =>
        nodes.ValueKind == JsonValueKind.Array && nodes.EnumerateArray().Any(HasInteractiveNode);

    private static async Task<IResult> MessageResponse(Request r, GuildRow message)
    {
        if (message["attachments"] is not List<GuildRow> {Count: > 0} attachments) return Results.Json(message);
        var policy = await CdnPolicy.Load(r.Http);
        if (!policy.Signed) return Results.Json(message);
        var response = message.ToDictionary();
        response["attachments"] = attachments.Select(file => {
            var projected = file.ToDictionary();
            projected["url"] = projected["proxy_url"] = policy.Sign(r.Http,(string)file["url"]!);
            return projected;
        }).ToArray();
        return Results.Json(response);
    }

    private static async Task UnlinkHookAttachments(Request r, long hook, long? message)
    {
        await using var linked = EfApplicationReads.Bound(r.Connection, r.Transaction);
        var files = (await linked.Messages.AsNoTracking().Where(m => m.WebhookId == hook && (message == null || m.Id == message))
            .Join(linked.Attachments.AsNoTracking(), m => m.Id, a => a.MessageId, (m, a) => new { a.Id, a.Filename, m.ChannelId, MessageId = m.Id })
            .ToListAsync(r.Ct)).Select(f => EfGuildReads.Row(("id", (object?)f.Id), ("filename", (object?)f.Filename), ("channel_id", (object?)f.ChannelId), ("message_id", (object?)f.MessageId))).ToList();
        foreach (var file in files.Where(f=>f["channel_id"]!=null && MediaStore.Safe(f["filename"] as string)))
        {
            r.DeletedFiles.Add($"attachments/{file["channel_id"]}/{file["id"]}/{file["filename"]}");
            r.DeletedFiles.Add($"attachments/{file["channel_id"]}/{file["message_id"]}/{file["filename"]}");
        }
    }

    private sealed record HookFile(long Id, string Name, byte[]? Bytes, MediaContent Info, string? Description);
    private static async Task<List<HookFile>> HookAttachments(Request r, long message, long channel, List<GuildRow> old, JsonElement body, IFormFileCollection? uploads)
    {
        var result = new List<HookFile>();
        var files = new Dictionary<int, (IFormFile Upload, string? Description)>();
        foreach (var upload in uploads ?? Enumerable.Empty<IFormFile>())
        {
            var match = Regex.Match(upload.Name, @"^files\[(\d{1,2})\]$", RegexOptions.CultureInvariant);
            int index = upload.Name == "file" ? 0 : match.Success ? int.Parse(match.Groups[1].Value) : -1;
            if (index < 0 || !files.TryAdd(index, (upload, null))) throw GuildError.Invalid("file field");
        }
        var kept = new HashSet<long>();
        if (body.TryGetProperty("attachments", out var list))
        {
            if (list.ValueKind != JsonValueKind.Array) throw GuildError.Invalid("attachments");
            foreach (var item in list.EnumerateArray())
            {
                GuildInput.Only(item, "id", "filename", "description");
                if (!item.TryGetProperty("id", out var v) || !long.TryParse(v.ToString(), out long key) || key < 0 || !kept.Add(key)) throw GuildError.Invalid("attachment.id");
                if (key <= int.MaxValue && files.TryGetValue((int)key, out var file)) files[(int)key] = (file.Upload, item.TryGetProperty("description", out var d) ? GuildInput.String(d, "description", 0, 1024) : null);
                else if (old.All(a => a.Id() != key)) throw GuildError.Invalid("Unknown attachment");
            }
        }
        else kept.UnionWith(old.Select(a => a.Id()));
        foreach (var file in old)
            if (kept.Contains(file.Id())) result.Add(new(file.Id(), (string)file["filename"]!, null, default, null));
            else
            {
                await using var dropped = EfApplicationReads.Bound(r.Connection, r.Transaction);
                await dropped.Attachments.Where(a => a.MessageId == message && a.Id == file.Id()).ExecuteDeleteAsync(r.Ct);
                if (MediaStore.Safe((string?)file["filename"])) r.DeletedFiles.Add($"attachments/{channel}/{file.Id()}/{file["filename"]}");
            }
        if (result.Count + files.Count > await r.Setting("limits_message_maxAttachments", 15)) throw GuildError.Invalid("Too many attachments");
        int max = Math.Min(Math.Clamp(await r.Setting("cdn_maxAttachmentSize", 25 * 1024 * 1024), 1, 100 * 1024 * 1024), await r.Setting("limits_message_maxAttachmentSize", 1073741824));
        foreach (var (file, description) in files.Values)
        {
            string name = MediaStore.CleanName(file.FileName);
            if (!MediaStore.Safe(name) || file.Length > max) throw GuildError.Invalid("Invalid attachment name or size");
            await using var stream = file.OpenReadStream();
            var bytes = await MediaStore.ReadBounded(stream, max, r.Ct);
            result.Add(new(r.Next(), name, bytes, MediaContent.Detect(bytes), description));
        }
        return result;
    }

    private static async Task MessageMentions(Request r, long id, long guild, string content, JsonElement body)
    {
        var parse = new HashSet<string>(["users", "roles", "everyone"], StringComparer.Ordinal);
        var explicitIds = new Dictionary<string, HashSet<long>> { ["users"] = [], ["roles"] = [] };
        if (body.TryGetProperty("allowed_mentions", out var allowed))
        {
            GuildInput.Only(allowed, "parse", "users", "roles", "replied_user");
            parse.Clear();
            if (allowed.TryGetProperty("parse", out var items))
            {
                if (items.ValueKind != JsonValueKind.Array) throw GuildError.Invalid("allowed_mentions.parse");
                foreach (var v in items.EnumerateArray())
                    if (v.ValueKind != JsonValueKind.String || v.GetString() is not ("users" or "roles" or "everyone") || !parse.Add(v.GetString()!)) throw GuildError.Invalid("allowed_mentions.parse");
            }
            foreach (var (kind, ids) in explicitIds)
                if (allowed.TryGetProperty(kind, out var values))
                {
                    if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() > 100 || parse.Contains(kind)) throw GuildError.Invalid("allowed_mentions." + kind);
                    foreach (var v in values.EnumerateArray()) ids.Add(GuildInput.Id(v, kind));
                }
        }
        var users = new HashSet<long>(); var roles = new HashSet<long>();
        foreach (Match match in Regex.Matches(content, @"<@([!&]?)([0-9]{1,19})>", RegexOptions.CultureInvariant))
        {
            bool role = match.Groups[1].Value == "&";
            string kind = role ? "roles" : "users";
            if (long.TryParse(match.Groups[2].Value, out long target) && (parse.Contains(kind) || explicitIds[kind].Contains(target))) (role ? roles : users).Add(target);
        }
        await r.Db.Write("""
            DELETE FROM dbo.message_user_mentions WHERE message_id=@m; DELETE FROM dbo.message_role_mentions WHERE message_id=@m;
            INSERT INTO dbo.message_user_mentions (message_id,user_id) SELECT @m,b.id FROM dbo.members b JOIN OPENJSON(@users) WITH (id bigint '$') ids ON ids.id=b.id WHERE b.guild_id=@g;
            INSERT INTO dbo.message_role_mentions (message_id,role_id) SELECT @m,r.id FROM dbo.roles r JOIN OPENJSON(@roles) WITH (id bigint '$') ids ON ids.id=r.id WHERE r.guild_id=@g;
            UPDATE dbo.messages SET mention_everyone=@everyone WHERE id=@m
            """, ("m", id), ("g", guild), ("users", JsonSerializer.Serialize(users)), ("roles", JsonSerializer.Serialize(roles)), ("everyone", parse.Contains("everyone") && Regex.IsMatch(content, @"@(everyone|here)\b")));
    }

    // ---- interaction-token follow-ups and @original --------------------------------------------
    // webhooks/#webhook_id/#webhook_token/{index,messages/#message_id}.ts resolve the token through
    // getInteractionByToken(webhook_id, webhook_token) before falling back to a real webhook row.

    private static async Task<IResult> InteractionHookMessage(Request r, Followup followup, bool hasMessage)
    {
        if (!hasMessage)
        {
            // POST /webhooks/{app}/{token}: execute a follow-up. Upstream refuses until acknowledged.
            if (!followup.Acknowledged) throw new GuildError(404, 10015, "Unknown webhook");
            var (body, uploads) = await InteractionBody(r);
            return await SaveInteractionMessage(r, followup, body, null, uploads, edit: false);
        }
        long? requested = r.Http.Request.RouteValues["messageId"] as string switch
        {
            "@original" => followup.ResponseMessageId,
            string raw when long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 => id,
            _ => null,
        };
        if (requested is not long messageId) throw new GuildError(404, 10008, "Unknown Message");
        var existing = await InteractionMessageRow(r, followup, messageId);
        if (r.Method == "GET") return await MessageResponse(r, await ProjectMessage(r, existing, null));
        if (r.Method == "DELETE")
        {
            await using (var removed = EfApplicationReads.Bound(r.Connection, r.Transaction))
                await removed.Messages.Where(m => m.Id == messageId).ExecuteDeleteAsync(r.Ct);
            await RepairChannel(r, followup.Channel, 1);
            IEnumerable<long> audience = followup.ResponseEphemeral ? [followup.User]
                : followup.Guild is long gid ? await r.Guild.Audience(gid, followup.Channel) : await DmAudience(r, followup.Channel);
            r.Guild.Emit(audience, "MESSAGE_DELETE", new { id = Snow(messageId), channel_id = Snow(followup.Channel), guild_id = followup.Guild is long g ? Snow(g) : null });
            return Results.NoContent();
        }
        var (edited, files) = await InteractionBody(r);
        return await SaveInteractionMessage(r, followup, edited, existing, files, edit: true);
    }

    // Follow-up and @original routes accept JSON or multipart/form-data (payload_json + files[n]),
    // exactly like the callback route.
    private static async Task<(JsonElement Body, IFormFileCollection? Uploads)> InteractionBody(Request r)
    {
        if (!r.Http.Request.HasFormContentType) return (await r.Body(), null);
        var form = await r.Http.Request.ReadFormAsync(r.Ct);
        if (form["payload_json"].Count > 1) throw GuildError.Invalid("payload_json");
        var body = form["payload_json"].FirstOrDefault() is string json
            ? JsonSerializer.Deserialize<JsonElement>(json) : JsonSerializer.SerializeToElement(new { });
        return (body, form.Files);
    }

    private static async Task<GuildRow> InteractionMessageRow(Request r, Followup followup, long id)
    {
        var row = (await r.Db.Rows($"""
            SELECT {MessageFields},CASE WHEN application_id=@a AND JSON_VALUE(interaction_metadata,'$.id')=@i THEN 1 ELSE 0 END AS belongs
            FROM dbo.messages WHERE id=@id AND channel_id=@c
            """, ("id", id), ("c", followup.Channel), ("a", followup.App), ("i", Snow(followup.Id)))).SingleOrDefault()
            ?? throw new GuildError(404, 10008, "Unknown Message");
        bool belongs = row.Int("belongs") == 1;
        row.Remove("belongs");
        // messageBelongsToInteraction, plus the source message an UPDATE_MESSAGE interaction targets.
        if (!belongs && followup.SourceMessageId != id) throw new GuildError(404, 10008, "Unknown Message");
        return row;
    }

    private static async Task<IEnumerable<long>> DmAudience(Request r, long channel)
    {
        await using var ef = EfApplicationReads.Bound(r.Connection, r.Transaction);
        return await ef.Recipients.AsNoTracking().Where(rc => rc.ChannelId == channel && !rc.Closed).Select(rc => rc.UserId).ToListAsync(r.Ct);
    }

    private static async Task<IResult> SaveInteractionMessage(Request r, Followup followup, JsonElement body, GuildRow? existing, IFormFileCollection? uploads, bool edit)
    {
        // Webhook.ts executeWebhook: while a deferred response is loading, the first follow-up fills
        // it in (edits @original) instead of creating another message, and clears the loading state.
        // A poll may fill a deferred response, but (like the callback path) never a plain edit.
        int previousFlags = existing?.Int("flags") ?? 0;
        bool loading = edit && (previousFlags & 128) != 0;
        if (!edit && followup.ResponseLoading && followup.ResponseMessageId is long pending)
            return await SaveInteractionMessage(r, followup, body, await InteractionMessageRow(r, followup, pending), uploads, edit: true);
        GuildInput.Only(body, "content", "tts", "embeds", "allowed_mentions", "components", "flags", "attachments", "poll");
        long channel = followup.Channel, id = existing?.Id() ?? r.Next();
        if (edit && existing!.Id("application_id") != followup.App && followup.SourceMessageId != existing.Id()) throw new GuildError(404, 10008, "Unknown Message");
        if (!edit && await r.Setting("limits_absoluteRate_sendMessage_enabled", true))
        {
            int window = await r.Setting("limits_absoluteRate_sendMessage_window", 60000), limit = await r.Setting("limits_absoluteRate_sendMessage_limit", 200);
            long count = Convert.ToInt64(await r.Db.Scalar("SELECT COUNT_BIG(*) FROM dbo.messages WHERE channel_id=@c AND [timestamp]>DATEADD(millisecond,-@window,SYSUTCDATETIME())", ("c", channel), ("window", window)));
            if (count >= limit) throw new GuildError(429, 0, "Too many messages in this channel");
        }
        int flags = body.TryGetProperty("flags", out var flagValue) ? GuildInput.Number(flagValue, "flags", 0, int.MaxValue) : previousFlags;
        if (edit) flags &= ~128; // clear LOADING once the deferred response is filled in
        if ((flags & ~(4 | 64 | 4096 | 32768)) != 0) throw GuildError.Invalid("flags");
        bool ephemeral = followup.ResponseEphemeral || (flags & 64) != 0;
        bool tts = body.TryGetProperty("tts", out var speech) ? GuildInput.Bool(speech, "tts") : existing?["tts"] is true;
        string content = body.TryGetProperty("content", out var text)
            ? GuildInput.String(text, "content", 0, tts ? await r.Setting("limits_message_maxTTSCharacters", 160) : await r.Setting("limits_message_maxCharacters", 1048576))
            : edit ? (string?)existing!["content"] ?? "" : "";
        string ArrayField(string field, int max)
        {
            if (!body.TryGetProperty(field, out var value)) return (string?)existing?[field] ?? "[]";
            if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > max || value.EnumerateArray().Any(el => el.ValueKind != JsonValueKind.Object)) throw GuildError.Invalid(field);
            return value.GetRawText();
        }
        string embeds = ArrayField("embeds", await r.Setting("limits_message_maxEmbeds", 20));
        string components = ArrayField("components", 40);
        JsonElement? pollSpec = body.TryGetProperty("poll", out var pollValue) && pollValue.ValueKind != JsonValueKind.Null ? pollValue : null;
        if (pollSpec is JsonElement pollInput && ((edit && !loading) || pollInput.ValueKind != JsonValueKind.Object)) throw GuildError.Invalid("poll");
        string? pollJson = pollSpec is JsonElement pollDefinition ? BuildPoll(pollDefinition) : null;
        await using var existingFiles = EfApplicationReads.Bound(r.Connection, r.Transaction);
        var oldFiles = (await existingFiles.Attachments.AsNoTracking().Where(a => a.MessageId == id).Select(a => new { a.Id, a.Filename }).ToListAsync(r.Ct))
            .Select(a => EfGuildReads.Row(("id", (object?)a.Id), ("filename", (object?)a.Filename))).ToList();
        var (uploaded, kept) = await InteractionAttachments(r, id, channel, oldFiles, body, uploads);
        if (string.IsNullOrWhiteSpace(content) && JsonSerializer.Deserialize<JsonElement>(embeds).GetArrayLength() == 0 && JsonSerializer.Deserialize<JsonElement>(components).GetArrayLength() == 0
            && pollJson == null && uploaded.Count == 0 && kept == 0)
            throw new GuildError(400, 50006, "Cannot send an empty message");
        var args = new (string, object?)[] { ("id", id), ("a", followup.App), ("c", channel), ("g", followup.Guild), ("text", content), ("tts", tts), ("embeds", embeds), ("components", components), ("flags", flags), ("poll", pollJson) };
        if (edit)
            await r.Db.Write("UPDATE dbo.messages SET content=@text,embeds=@embeds,components=@components,flags=@flags,tts=@tts,poll=COALESCE(@poll,poll),edited_timestamp=SYSUTCDATETIME() WHERE id=@id AND channel_id=@c", args);
        else
        {
            var metadata = new { id = Snow(followup.Id), type = 0, user_id = Snow(followup.User), original_response_message_id = followup.ResponseMessageId is long original ? Snow(original) : null };
            await r.Db.Write("""
                INSERT INTO dbo.messages (id,channel_id,guild_id,application_id,author_id,type,content,tts,flags,embeds,components,reactions,mention_everyone,interaction_metadata,poll)
                VALUES (@id,@c,@g,@a,@a,20,@text,@tts,@flags,@embeds,@components,N'[]',0,@meta,@poll);
                IF @ephemeral=0 UPDATE dbo.channels SET last_message_id=IIF(last_message_id>@id,last_message_id,@id),
                    message_count=CASE WHEN type IN (10,11,12) THEN COALESCE(message_count,0)+1 ELSE message_count END WHERE id=@c;
                """, [.. args, ("meta", JsonSerializer.Serialize(metadata)), ("ephemeral", ephemeral)]);
        }
        // Store uploaded files exactly like the callback's initial response: attachment rows first,
        // then bytes queued for the media store (published before commit by Run).
        foreach (var file in uploaded)
        {
            await using var stored = EfApplicationReads.Bound(r.Connection, r.Transaction);
            stored.Attachments.Add(new Attachment
            {
                Id = file.Id, MessageId = id, ChannelId = channel, Filename = file.Name, Size = file.Bytes.Length,
                ContentType = file.Info.Mime, Width = file.Info.Width, Height = file.Info.Height, Description = file.Description,
            });
            await stored.SaveChangesAsync(r.Ct);
            r.Files.Add(($"attachments/{channel}/{file.Id}/{file.Name}", file.Info.StripMetadata(file.Bytes)));
        }
        if (followup.Guild is long guild && (!edit || body.TryGetProperty("content", out _) || body.TryGetProperty("allowed_mentions", out _)))
            await MessageMentions(r, id, guild, content, body);
        var saved = (await r.Db.Rows($"SELECT {MessageFields} FROM dbo.messages WHERE id=@id", ("id", id))).Single();
        var message = await ProjectMessage(r, saved, null);
        IEnumerable<long> audience = ephemeral ? [followup.User]
            : followup.Guild is long target ? await r.Guild.Audience(target, channel) : await DmAudience(r, channel);
        r.Guild.Emit(audience, edit ? "MESSAGE_UPDATE" : "MESSAGE_CREATE", message);
        if (edit) Registry?.Loading(followup.Id, false);
        // Upstream returns the message body for interaction follow-ups and edits regardless of wait.
        return await MessageResponse(r, message);
    }

    // Follow-up @original edit semantics for attachments (Message.ts processMessageOptionAttachments):
    // an omitted list keeps every existing row; a present list keeps exactly the referenced rows
    // (upload indices or existing attachment ids, with description edits) and `[]` clears them all.
    // New files come from the same UploadedAttachments parser the callback uses.
    private static async Task<(List<CallbackFile> Uploaded, int Kept)> InteractionAttachments(
        Request r, long message, long channel, List<GuildRow> old, JsonElement body, IFormFileCollection? uploads)
    {
        bool hasSpec = body.TryGetProperty("attachments", out var spec) && spec.ValueKind != JsonValueKind.Null;
        if (hasSpec && (spec.ValueKind != JsonValueKind.Array || spec.GetArrayLength() > 10)) throw GuildError.Invalid("attachments");
        var uploaded = await UploadedAttachments(r, channel, uploads, hasSpec ? spec : null);
        var uploadIndices = new HashSet<int>();
        foreach (var upload in uploads ?? Enumerable.Empty<IFormFile>())
        {
            var match = Regex.Match(upload.Name, @"^files\[(\d{1,2})\]$", RegexOptions.CultureInvariant);
            int index = upload.Name == "file" ? 0 : match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : -1;
            if (index >= 0) uploadIndices.Add(index);
        }
        var oldById = old.ToDictionary(a => a.Id());
        var kept = new HashSet<long>();
        if (hasSpec)
        {
            foreach (var entry in spec.EnumerateArray())
            {
                GuildInput.Only(entry, "id", "filename", "description");
                if (!entry.TryGetProperty("id", out var keyValue)) throw GuildError.Invalid("attachment.id");
                string key = keyValue.ToString();
                if (int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out int index) && uploadIndices.Contains(index)) continue;
                if (!long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out long existingId) || !oldById.ContainsKey(existingId))
                    throw GuildError.Invalid("Unknown attachment");
                if (!kept.Add(existingId)) throw GuildError.Invalid("attachment.id");
                if (entry.TryGetProperty("description", out var description))
                {
                    string? value = description.ValueKind == JsonValueKind.Null ? null : GuildInput.String(description, "description", 0, 1024);
                    await using var ef = EfApplicationReads.Bound(r.Connection, r.Transaction);
                    await ef.Attachments.Where(a => a.Id == existingId && a.MessageId == message)
                        .ExecuteUpdateAsync(s => s.SetProperty(a => a.Description, value), r.Ct);
                }
            }
        }
        else kept.UnionWith(oldById.Keys);
        foreach (var file in oldById.Values.Where(a => !kept.Contains(a.Id())))
        {
            await using var ef = EfApplicationReads.Bound(r.Connection, r.Transaction);
            await ef.Attachments.Where(a => a.Id == file.Id() && a.MessageId == message).ExecuteDeleteAsync(r.Ct);
            if (MediaStore.Safe((string?)file["filename"])) r.DeletedFiles.Add($"attachments/{channel}/{file.Id()}/{file["filename"]}");
        }
        if (kept.Count + uploaded.Count > await r.Setting("limits_message_maxAttachments", 15)) throw GuildError.Invalid("Too many attachments");
        return (uploaded, kept.Count);
    }
}
