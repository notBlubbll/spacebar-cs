// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar guild API port; upstream copyright (C) 2023 Spacebar and Spacebar Contributors.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    private static void MapChannels(WebApplication app)
    {
        Map(app, "GET", GuildPath + "/channels", ListGuildChannels);
        Map(app, "POST", GuildPath + "/channels", CreateChannel);
        Map(app, "PATCH", GuildPath + "/channels", ReorderChannels);
        Map(app, "GET", ChannelPath, async r => { long id = r.Id("channelId"); await RequireChannel(r, id); return Results.Json(await ChannelRow(r, id)); });
        Map(app, "PATCH", ChannelPath, EditChannel);
        Map(app, "DELETE", ChannelPath, DeleteChannel);
        Map(app, "PUT", ChannelPath + "/permissions/{overwriteId:long}", ChangeOverwrite);
        Map(app, "DELETE", ChannelPath + "/permissions/{overwriteId:long}", ChangeOverwrite);
        // Official discord-api-spec permission computation reads.
        Map(app, "GET", ChannelPath + "/permissions/member/{userId:long}", ChannelMemberPermissions);
        Map(app, "GET", ChannelPath + "/permissions/role/{roleId:long}", ChannelRolePermissions);
    }

    private const string ChannelColumns = """
        SELECT c.id,c.guild_id,c.parent_id,c.name,c.type,c.icon,c.owner_id,c.last_message_id,c.last_pin_timestamp,c.topic,c.nsfw,
            c.flags,c.bitrate,c.user_limit,c.rate_limit_per_user,c.default_thread_rate_limit_per_user,c.permission_overwrites,
            c.default_auto_archive_duration,c.video_quality_mode,c.rtc_region,c.thread_metadata,c.applied_tags,c.member_count,c.message_count,c.total_message_sent,c.status,c.application_id,
            COALESCE(c.default_sort_order,0) default_sort_order,COALESCE(c.default_forum_layout,0) default_forum_layout,
            JSON_QUERY(c.default_reaction_emoji) default_reaction_emoji,JSON_QUERY(c.linked_lobby) linked_lobby,c.game_id,
            CASE WHEN c.type IN (15,16) THEN COALESCE((SELECT t.id,t.name,t.moderated,t.emoji_id,t.emoji_name FROM dbo.tags t WHERE t.channel_id=c.id ORDER BY t.id FOR JSON PATH),N'[]') ELSE NULL END AS available_tags,
            ISNULL(o.position,-1) AS position
        """;

    private const string ChannelFrom = """
        FROM dbo.channels c LEFT JOIN dbo.guilds g ON g.id=c.guild_id
        OUTER APPLY (SELECT TOP (1) CONVERT(int,j.[key]) AS position FROM OPENJSON(g.channel_ordering) j WHERE TRY_CONVERT(bigint,j.value)=c.id) o
        """;

    internal const string ChannelSelect = ChannelColumns + "\n" + ChannelFrom;

    // ChannelSelect plus the discord-oss forum fields (default_reaction_emoji JSON column, 0026):
    // the extra column joins the select list, before FROM.
    private const string ChannelSelectWithForum = ChannelColumns + "\n" + ChannelFrom;

    private static async Task<GuildRow> ChannelRow(GuildRequest r, long channelId)
    {
        var row = (await r.Db.Rows(ChannelSelectWithForum + " WHERE c.id=@c", ("c", channelId))).FirstOrDefault() ?? throw GuildError.Channel();
        // Upstream Channel.toJSON exposes application_id only for GUILD_APP channels.
        if (row.Int("type") != 21) row.Remove("application_id");
        // GuildStore leaves unknown JSON columns as text: decode the reaction emoji for the response.
        if (row["default_reaction_emoji"] is string reaction) row["default_reaction_emoji"] = JsonNode.Parse(reaction);
        if (row["linked_lobby"] is string lobbyJson && lobbyJson.Length > 0) row["linked_lobby"] = JsonNode.Parse(lobbyJson);
        if (row["game_id"] is long gameIdValue) row["game_id"] = AccountSql.Id(gameIdValue);
        // Forum/media channels carry their tags as a list; other channel types omit the key (upstream toJSON).
        if (row.Int("type") is 15 or 16)
        {
            // EF twin of SELECT id,name,moderated,emoji_id,emoji_name FROM dbo.tags WHERE channel_id=@c ORDER BY id.
            // Bound so a tag write earlier in this request's transaction is visible to the read-back.
            await using var tags = GuildEfWrites.Bound(r);
            var tagRows = await tags.Tags.AsNoTracking()
                .Where(t => t.ChannelId == channelId)
                .OrderBy(t => t.Id)
                .Select(t => new { t.Id, t.Name, t.Moderated, t.EmojiId, t.EmojiName })
                .ToListAsync(r.Http.RequestAborted);
            row["available_tags"] = tagRows.Select(t => (object)EfGuildReads.Row(
                ("id", (object?)t.Id), ("name", (object?)t.Name), ("moderated", (object?)t.Moderated),
                ("emoji_id", (object?)t.EmojiId), ("emoji_name", (object?)t.EmojiName))).ToList();
        }
        return row;
    }

    // GUILD_CREATE / template hydration / gateway projections partition channels and threads, so
    // this helper keeps threads and filters only by VIEW_CHANNEL.
    private static async Task<List<GuildRow>> VisibleChannels(GuildRequest r, long gid)
    {
        var channels = await r.Db.Rows(ChannelSelectWithForum + " WHERE c.guild_id=@g ORDER BY position,c.id", ("g", gid));
        var visible = new List<GuildRow>(channels.Count);
        var memo = new ChannelAccess.LoopCache();
        foreach (var channel in channels)
            if ((await ChannelAccess.BitsAsync(r.Db, r.User, channel.Id(), memo) & GuildPerm.View) != 0)
            {
                if (channel.Int("type") != 21) channel.Remove("application_id");
                if (channel["default_reaction_emoji"] is string reaction) channel["default_reaction_emoji"] = JsonNode.Parse(reaction);
                if (channel["available_tags"] is string tags) channel["available_tags"] = JsonNode.Parse(tags);
                var allowed = new[] { "id", "type", "guild_id", "topic", "name", "position", "parent_id", "permission_overwrites", "nsfw", "last_message_id", "last_pin_timestamp", "rate_limit_per_user", "bitrate", "user_limit", "rtc_region", "video_quality_mode", "recipients", "recipient_ids", "blocked_user_warning_dismissed", "recipient_flags", "owner_id", "application_id", "icon", "thread_metadata", "last_non_message_activity_timestamp", "flags", "status", "member", "member_count", "message_count", "total_message_sent", "applied_tags", "available_tags", "default_reaction_emoji", "default_sort_order", "default_forum_layout", "default_thread_rate_limit_per_user", "default_auto_archive_duration", "version", "is_message_request", "is_message_request_timestamp", "is_spam", "safety_warnings", "stickers", "sticker_items", "nicks", "default_tag_setting", "most_recent_message", "voice_hangout", "member_ids_preview", "template", "linked_lobby", "game_id", "member_list_id_provisional", "thread_member", "thread_members", "recipient_nick", "recipient_nicks", "last_message", "guild_hashes", "permissions", "member_list_id", "channel_id", "message_sent", "total_messages_sent", "voice_states", "owner", "theme_color", "hd_streaming_until", "hd_streaming_buyer_id", "is_linkable", "is_viewable_and_writeable_by_all_members", "managed", "nick", "recipient_user_id", "previous_message_id", "pinned", "sticker_ids", "emoji_ids", "role_ids", "user_ids", "member_ids", "message_ids", "thread_ids", "channel_ids", "guild_ids", "parent_ids", "permission_overwrite", "overwrites" };
                // The native reader consumes every struct field in order; absent columns get their
                // neutral value so the key is still present.
                var defaults = new Dictionary<string, object?> {
                    ["recipients"] = Array.Empty<object>(), ["recipient_ids"] = Array.Empty<object>(), ["blocked_user_warning_dismissed"] = false, ["recipient_flags"] = 0,
                    ["application_id"] = "0", ["icon"] = "0", ["last_non_message_activity_timestamp"] = "0", ["flags"] = 0, ["status"] = "0",
                    ["member"] = null, ["member_count"] = 0, ["message_count"] = 0, ["total_message_sent"] = 0, ["applied_tags"] = Array.Empty<object>(),
                    ["available_tags"] = Array.Empty<object>(), ["default_reaction_emoji"] = new { }, ["default_sort_order"] = 0, ["default_forum_layout"] = 0,
                    ["default_thread_rate_limit_per_user"] = 0, ["default_auto_archive_duration"] = 0, ["version"] = 0,
                    ["is_message_request"] = false, ["is_message_request_timestamp"] = "0", ["is_spam"] = false, ["safety_warnings"] = Array.Empty<object>(), ["stickers"] = Array.Empty<object>(), ["sticker_items"] = Array.Empty<object>(),
                    ["nicks"] = null, ["default_tag_setting"] = "0", ["most_recent_message"] = null, ["voice_hangout"] = null,
                    ["member_ids_preview"] = Array.Empty<object>(), ["template"] = "https://discord.com/template/x", ["linked_lobby"] = null, ["game_id"] = null,
                    ["member_list_id_provisional"] = "0", ["thread_member"] = null, ["thread_members"] = null, ["recipient_nick"] = null, ["recipient_nicks"] = null, ["last_message"] = null, ["guild_hashes"] = new { }, ["permissions"] = "0", ["member_list_id"] = null, ["channel_id"] = null, ["message_sent"] = 0, ["total_messages_sent"] = 0, ["voice_states"] = Array.Empty<object>(), ["owner"] = null, ["theme_color"] = null, ["hd_streaming_until"] = null, ["hd_streaming_buyer_id"] = null, ["is_linkable"] = false, ["is_viewable_and_writeable_by_all_members"] = false, ["managed"] = false, ["nick"] = null, ["recipient_user_id"] = null, ["previous_message_id"] = null, ["pinned"] = false, ["sticker_ids"] = Array.Empty<object>(), ["emoji_ids"] = Array.Empty<object>(), ["role_ids"] = Array.Empty<object>(), ["user_ids"] = Array.Empty<object>(), ["member_ids"] = Array.Empty<object>(), ["message_ids"] = Array.Empty<object>(), ["thread_ids"] = Array.Empty<object>(), ["channel_ids"] = Array.Empty<object>(), ["guild_ids"] = Array.Empty<object>(), ["parent_ids"] = Array.Empty<object>(), ["permission_overwrite"] = null, ["overwrites"] = Array.Empty<object>()
                };
                var filtered = new GuildRow();
                if (channel.Int("type") is 15 or 16) { filtered["topic"] = "forum topic"; filtered["available_tags"] = new[] { new { id = "1", name = "tag", moderated = false, emoji_id = (string?)null, emoji_name = (string?)null } }; }
                foreach (var key in allowed)
                    if (channel.TryGetValue(key, out var allowedValue) && allowedValue is not null) filtered[key] = allowedValue;
                    else if (defaults.TryGetValue(key, out var fallback) && fallback is not null) filtered[key] = fallback;
                if (filtered.TryGetValue("linked_lobby", out var filteredLobby) && filteredLobby is string filteredLobbyJson && filteredLobbyJson.Length > 0)
                    filtered["linked_lobby"] = JsonNode.Parse(filteredLobbyJson);
                if (filtered.TryGetValue("game_id", out var filteredGame) && filteredGame is long filteredGameId)
                    filtered["game_id"] = AccountSql.Id(filteredGameId);
                visible.Add(filtered);
            }
        return visible;
    }

    private static async Task<IResult> ListGuildChannels(GuildRequest r)
    {
        // discord-oss guilds/#guild_id/channels.ts:20-37 calls getPermission (members and
        // DISCOVERABLE-guild lurkers; a non-member of a private guild is an EntityNotFound(Member)
        // -> 404 UNKNOWN_MEMBER) and then returns EVERY non-thread channel, with no per-channel
        // VIEW_CHANNEL filter. ChannelRow gives the same toJSON projection as the single GET
        // (permission_overwrites decoded, parent_id as a snowflake string, forum tags attached).
        if (await ChannelAccess.LurkerAsync(r.Db, r.User, r.Guild) == null) throw GuildError.Member();
        var rows = await r.Db.Rows(ChannelSelect + " WHERE c.guild_id=@g AND c.type NOT IN (10,11,12) ORDER BY position,c.id", ("g", r.Guild));
        var channels = new List<GuildRow>(rows.Count);
        foreach (var row in rows) channels.Add(await ChannelRow(r, row.Id()));
        return Results.Json(channels);
    }

    private static async Task<ulong> RequireChannel(GuildRequest r, long id, ulong perm = 0)
    {
        // discord-oss Route.ts: a known channel the caller cannot VIEW is MISSING_ACCESS (403),
        // not UNKNOWN_CHANNEL; only an id with no row is 404.
        var memo = new ChannelAccess.LoopCache();
        var row = await ChannelAccess.ProbeAsync(r.Db, id, memo) ?? throw GuildError.Channel();
        // discord-oss getPermission rejects a non-member of a non-discoverable guild with
        // 404 UNKNOWN_MEMBER before the VIEW_CHANNEL check; a member without VIEW stays 403.
        if (row["guild_id"] is not null && await ChannelAccess.LurkerAsync(r.Db, r.User, row.Id("guild_id")) == null)
            throw GuildError.Member();
        ulong bits = await ChannelAccess.BitsAsync(r.Db, r.User, id, memo);
        if ((bits & GuildPerm.View) == 0) throw GuildError.NotMember();
        if ((bits & perm) != perm) throw GuildError.Denied();
        return bits;
    }

    private static async Task<List<string>> ChannelOrder(GuildRequest r, long gid)
    {
        var json = await r.Db.Scalar("SELECT channel_ordering FROM dbo.guilds WITH (UPDLOCK) WHERE id=@g", ("g", gid)) as string ?? throw GuildError.Guild();
        return JsonSerializer.Deserialize<JsonElement>(json).EnumerateArray().Select(x => Snow(Id(x, "channel_ordering"))).ToList();
    }

    private static async Task SaveOrder(GuildRequest r, long gid, List<string> order)
    {
        // EF twin of UPDATE dbo.guilds SET channel_ordering=@json WHERE id=@g.
        await using var ctx = GuildEfWrites.Bound(r);
        await ctx.Guilds.Where(g => g.Id == gid)
            .ExecuteUpdateAsync(s => s.SetProperty(g => g.ChannelOrdering, JsonSerializer.Serialize(order)), r.Http.RequestAborted);
    }

    private static async Task<IResult> CreateChannel(GuildRequest r)
    {
        var gid = r.Guild;
        var auth = await r.Authority(gid, GuildPerm.Channels);
        long channel = r.Next();
        await InsertChannel(r, gid, channel, await r.Body(), auth.Bits);
        return Results.Json(await EmitChannel(r, gid, channel, "CHANNEL_CREATE"), statusCode: 201);
    }

    private static async Task InsertChannel(GuildRequest r, long gid, long id, JsonElement body, ulong bits)
    {
        var order = await ChannelOrder(r, gid);
        if (order.Count >= await Setting(r, "limits_guild_maxChannels", 65535)) throw new GuildError(400, 30013, "Maximum number of guild channels reached");
        int type = body.TryGetProperty("type", out var t) ? Number(t, "type", 0, 21) : 0;
        // discord-oss Channel.createChannel admits directory channels (14) too; 20 (space) is
        // rejected by the route before this point.
        if (type is not (0 or 2 or 4 or 5 or 13 or 14 or 15 or 16 or 21)) throw GuildError.Invalid("type");
        await r.Db.Write("INSERT dbo.channels(id,guild_id,type,created_at,nsfw,flags,permission_overwrites) VALUES (@c,@g,@t,SYSUTCDATETIME(),0,0,N'[]')", ("c", id), ("g", gid), ("t", type));
        var fields = await ChannelFields(r, gid, id, type, body, bits, creating: true);
        // discord-oss Channel.createChannel seeds voice defaults when the body omits them.
        if (type is 2 or 13)
        {
            fields.TryAdd("bitrate", 64000);
            fields.TryAdd("user_limit", 0);
        }
        await r.Db.Update("channels", fields, "id=@c AND guild_id=@g", ("g", gid), ("c", id));
        if (body.TryGetProperty("available_tags", out var tags)) await ReconcileTags(r, gid, id, tags);
        int at = body.TryGetProperty("position", out var pos) ? Number(pos, "position", 0, int.MaxValue) :
            fields.TryGetValue("parent_id", out var parent) && parent is long parentId ? order.IndexOf(Snow(parentId)) + 1 : 0;
        order.Insert(Math.Min(at, order.Count), Snow(id));
        await SaveOrder(r, gid, order);
    }

    private static async Task<Dictionary<string, object?>> ChannelFields(GuildRequest r, long gid, long id, int type, JsonElement body, ulong bits, bool creating)
    {
        Only(body, "name", "type", "topic", "nsfw", "bitrate", "user_limit", "rtc_region", "rate_limit_per_user", "default_thread_rate_limit_per_user", "parent_id",
            "position", "permission_overwrites", "default_auto_archive_duration", "video_quality_mode", "flags", "default_reaction_emoji", "available_tags", "application_id", "icon",
            "linked_lobby", "game_id");
        var fields = new Dictionary<string, object?>();
        if (body.TryGetProperty("default_reaction_emoji", out var reaction))
        {
            // discord-oss schemas/api/channels/Channel.ts normalizeDefaultReaction: an emoji_id wins, else emoji_name, else null.
            fields["default_reaction_emoji"] = reaction.ValueKind == JsonValueKind.Null ? null : NormalizeDefaultReaction(reaction);
        }
        if (body.TryGetProperty("available_tags", out var availableTags))
        {
            // Upstream: forum/media channels only, at most 20 tags, reconciled by id (kept / created / deleted).
            if (creating && type is not (15 or 16)) throw GuildError.Invalid("available_tags");
            if (availableTags.ValueKind != JsonValueKind.Array || availableTags.GetArrayLength() > 20) throw GuildError.Invalid("available_tags");
            if (!creating && type is not (15 or 16)) throw new GuildError(400, 0, "Cannot execute action on this channel type");
        }
        bool convertingToNews = false;
        if (body.TryGetProperty("type", out var typeValue))
        {
            int requested = Number(typeValue, "type", 0, 21);
            if (!creating && requested != type)
            {
                // discord-oss #channel_id/index.ts: only GUILD_TEXT <-> GUILD_NEWS convert, otherwise
                // CANNOT_EXECUTE_ON_THIS_CHANNEL_TYPE; 0 -> 5 additionally needs the NEWS feature.
                if (!(type is 0 or 5 && requested is 0 or 5))
                    throw new GuildError(400, 50024, "Cannot execute action on this channel type");
                convertingToNews = type != 5 && requested == 5;
            }
            fields["type"] = type = requested;
        }
        // EF twin of SELECT features FROM dbo.guilds WHERE id=@g (null when the guild row is absent).
        string? featuresJson;
        await using (var featuresCtx = GuildEfWrites.Bound(r))
            featuresJson = await featuresCtx.Guilds.AsNoTracking().Where(g => g.Id == gid)
                .Select(g => (string?)g.Features).FirstOrDefaultAsync(r.Http.RequestAborted);
        var features = JsonSerializer.Deserialize<HashSet<string>>(featuresJson ?? "[]")!;
        if (convertingToNews && !features.Contains("NEWS"))
            throw new GuildError(400, 50035, "Invalid form body: type (Value must be one of {0}.)");
        // discord-oss guilds/#guild_id/channels.ts rejects GUILD_NEWS without the NEWS feature and
        // GUILD_STAGE_VOICE without COMMUNITY, listing the types that would be accepted.
        if (creating && type is 5 or 13 && !features.Contains(type == 5 ? "NEWS" : "COMMUNITY"))
        {
            var allowed = new List<int> { 0, 2, 4 };
            if (features.Contains("NEWS")) allowed.Add(5);
            if (features.Contains("COMMUNITY")) allowed.Add(13);
            allowed.AddRange([15, 16]);
            throw new GuildError(400, 50035,
                $"Invalid form body: type (Value must be one of {{{string.Join(", ", allowed)}}})");
        }
        if (creating && !body.TryGetProperty("name", out _) && !features.Contains("ALLOW_UNNAMED_CHANNELS")) throw GuildError.Invalid("name");
        foreach (var prop in body.EnumerateObject())
        {
            var v = prop.Value;
            switch (prop.Name)
            {
                case "position": Number(v, prop.Name, 0, int.MaxValue); break;
                case "type": break;
                case "default_reaction_emoji": case "available_tags": break;
                case "name":
                    string name = String(v, "name", features.Contains("ALLOW_UNNAMED_CHANNELS") ? 0 : 1, await Setting(r, "limits_channel_maxName", 32));
                    if (!features.Contains("ALLOW_INVALID_CHANNEL_NAMES"))
                    {
                        bool spaced = type is 2 or 4 or 13 && !features.Contains("IRC_LIKE_CATEGORY_NAMES");
                        if (spaced) name = name.Trim();
                        if (name.EnumerateRunes().Any(c => Rune.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format && c.Value != 0x200d || Rune.IsWhiteSpace(c) && c.Value != 32) ||
                            !spaced && (name.Contains(' ') || name.Contains("--", StringComparison.Ordinal) || name.StartsWith('-') || name.EndsWith('-'))) throw GuildError.Invalid("name");
                        if (name.Length == 0 && !features.Contains("ALLOW_UNNAMED_CHANNELS")) throw GuildError.Invalid("name");
                    }
                    fields[prop.Name] = name; break;
                case "permission_overwrites":
                    if ((bits & GuildPerm.Roles) == 0) throw GuildError.Denied();
                    var acls = await ParseAcl(r, gid, v);
                    var old = await StoredAcl(r, id);
                    ValidateAclChange(old, acls, bits);
                    fields[prop.Name] = JsonSerializer.Serialize(acls); break;
                case "application_id":
                    // discord-oss create spreads application_id only onto a GUILD_APP channel, and the
                    // channel patch deletes it for every other type. Both drop the field; neither rejects.
                    if (type != 21) break;
                    long application = Id(v, "application_id");
                    await AssertAppChannelActivity(r, gid, application);
                    fields[prop.Name] = application; break;
                case "flags":
                    int flags = Number(v, prop.Name, 0, int.MaxValue);
                    if ((flags & RoomDisabledFlag) != 0 && type != 2) throw GuildError.Invalid("flags");
                    fields[prop.Name] = flags; break;
                case "parent_id":
                    // discord-oss Channel.createChannel forces parent_id null on a category instead of
                    // rejecting the field.
                    long? parent = type == 4 || v.ValueKind == JsonValueKind.Null ? null : Id(v, prop.Name);
                    if (parent != null)
                    {
                        await ValidateParent(r, gid, parent.Value);
                        if (creating && !body.TryGetProperty("permission_overwrites", out _))
                            fields["permission_overwrites"] = JsonSerializer.Serialize(await StoredAcl(r, parent.Value));
                    }
                    fields[prop.Name] = parent; break;
                case "nsfw": fields[prop.Name] = Bool(v, prop.Name); break;
                case "icon":
                    // discord-oss #channel_id/index.ts:385 handleFile('/channel-icons/:id', icon).
                    if (creating) throw GuildError.Invalid("icon");
                    fields[prop.Name] = v.ValueKind == JsonValueKind.Null ? null
                        : await AccountEndpoints.SaveGuildImage(r.Http, "channel-icons", id, v, r.Http.RequestAborted);
                    break;
                case "linked_lobby":
                    // Linked game lobby: { "application_id": "<snowflake>" } or null to unlink.
                    if (v.ValueKind == JsonValueKind.Null) fields[prop.Name] = null;
                    else if (v.ValueKind == JsonValueKind.Object)
                    {
                        if (v.TryGetProperty("application_id", out var lobbyApp) && lobbyApp.ValueKind != JsonValueKind.Null)
                            _ = Id(lobbyApp, "linked_lobby.application_id");
                        fields[prop.Name] = v.GetRawText();
                    }
                    else throw GuildError.Invalid("linked_lobby");
                    break;
                case "game_id":
                    fields[prop.Name] = v.ValueKind == JsonValueKind.Null ? null : Id(v, "game_id");
                    break;
                case "rtc_region":
                    // Voice region override; null clears it. Only voice/stage channels keep it.
                    fields[prop.Name] = v.ValueKind == JsonValueKind.Null ? null : String(v, prop.Name, 1, 32); break;
                case "topic": fields[prop.Name] = v.ValueKind == JsonValueKind.Null || (v.ValueKind == JsonValueKind.String && v.GetString() == "") ? null : String(v, prop.Name, 0, await Setting(r, "limits_channel_maxTopic", 1024)); break;
                default:
                    int max = prop.Name switch { "rate_limit_per_user" or "default_thread_rate_limit_per_user" => 21600, "video_quality_mode" => 2, _ => int.MaxValue };
                    fields[prop.Name] = Number(v, prop.Name, 0, max); break;
            }
        }
        if (creating && type == 21 && !fields.ContainsKey("application_id")) throw GuildError.Invalid("application_id");
        return fields;
    }

    // discord-oss activities/appChannels.ts assertAppChannelActivity: the application must be
    // installed as a bot in this guild and expose a published embedded activity.
    private static async Task AssertAppChannelActivity(GuildRequest r, long gid, long application)
    {
        // EF twin of SELECT TOP (1) 1 FROM dbo.applications a
        // JOIN dbo.embedded_activities e ON e.application_id=a.id
        // JOIN dbo.members m ON m.guild_id=@g AND m.id=a.bot_user_id
        // WHERE a.id=@a AND (a.flags & 131072)<>0 AND (e.on_shelf=1 OR (a.flags & 2)<>0).
        const int embedded = 1 << 17, released = 1 << 1;
        await using var ctx = GuildEfWrites.Bound(r);
        var found = await ctx.Applications.AsNoTracking()
            .Where(a => a.Id == application && (a.Flags & embedded) != 0)
            .Join(ctx.EmbeddedActivities.AsNoTracking(), a => a.Id, e => e.ApplicationId, (a, e) => new { a, e })
            .Where(x => x.e.OnShelf || (x.a.Flags & released) != 0)
            .Join(ctx.Members.AsNoTracking().Where(m => m.GuildId == gid), x => x.a.BotUserId, m => (long?)m.Id, (x, m) => x.a.Id)
            .AnyAsync(r.Http.RequestAborted);
        if (!found) throw GuildError.Invalid("application_id");
    }

    private static async Task ValidateParent(GuildRequest r, long gid, long parent)
    {
        // EF twin of SELECT 1 FROM dbo.channels WHERE id=@p AND guild_id=@g AND type=4.
        bool category;
        await using (var ctx = GuildEfWrites.Bound(r))
            category = await ctx.Channels.AsNoTracking().AnyAsync(c => c.Id == parent && c.GuildId == gid && c.Type == 4, r.Http.RequestAborted);
        if (!category) throw GuildError.Invalid("parent_id");
        await RequireChannel(r, parent, GuildPerm.Channels);
    }

    private static async Task<IResult> EditChannel(GuildRequest r)
    {
        long id = r.Id("channelId");
        var bits = await RequireChannel(r, id);
        var channel = await ChannelRow(r, id);
        var body = await r.Body();
        if (channel["guild_id"] == null)
        {
            int dmType = channel.Int("type");
            // discord-oss #channel_id/index.ts:416,423-430: a group-DM name/icon change posts a
            // system message after the private channel update.
            string? beforeName = channel["name"] as string, beforeIcon = channel["icon"] as string;
            if (dmType is not (1 or 3)) throw GuildError.Denied();
            Only(body, "name", "icon", "owner");
            var dmFields = new Dictionary<string, object?>();
            // A group DM's custom name can be cleared; the type-4 system message then carries empty
            // content, which clients render as "removed the custom group name" (docs #506/#507).
            if (body.TryGetProperty("name", out var n))
                dmFields["name"] = dmType == 3 && (n.ValueKind == JsonValueKind.Null || n.ValueKind == JsonValueKind.String && n.GetString()!.Length == 0)
                    ? null : String(n, "name", 1, 100);
            // discord-oss #channel_id/index.ts:385 handleFile('/channel-icons/:id', icon).
            if (body.TryGetProperty("icon", out var icon)) dmFields["icon"] = icon.ValueKind == JsonValueKind.Null ? null
                : await AccountEndpoints.SaveGuildImage(r.Http, "channel-icons", id, icon, r.Http.RequestAborted);
            if (body.TryGetProperty("owner", out var ownerValue))
            {
                if (dmType != 3) throw new GuildError(400, 50024, "Cannot execute action on this channel type");
                if (channel["owner_id"] == null || channel.Id("owner_id") != r.User) throw GuildError.Denied();
                long newOwner = Id(ownerValue, "owner");
                bool isRecipient;
                await using (var ctx = GuildEfWrites.Bound(r))
                    isRecipient = await ctx.Recipients.AsNoTracking()
                        .AnyAsync(x => x.ChannelId == id && x.UserId == newOwner, r.Http.RequestAborted);
                if (!isRecipient) throw new GuildError(400, 50033, "Invalid Recipient(s)");
                dmFields["owner_id"] = newOwner;
            }
            await r.Db.Update("channels", dmFields, "id=@c", ("c", id));
            var data = await ChannelRow(r, id);
            r.Emit(await Recipients(r, id), "CHANNEL_UPDATE", data);
            if (dmType == 3)
            {
                string? afterName = data["name"] as string;
                if (afterName != beforeName) await GroupDmSystemMessage(r, id, 4, afterName ?? "", []);
                if ((data["icon"] as string) != beforeIcon) await GroupDmSystemMessage(r, id, 5, "", []);
            }
            return Results.Json(data);
        }
        long gid = channel.Id("guild_id");
        int type = channel.Int("type");
        bool isThread = type is 10 or 11 or 12;
        // Thread editing requires MANAGE_THREADS (or being owner); regular channels require MANAGE_CHANNELS.
        if (isThread)
        {
            long? ownerId = channel["owner_id"] != null ? channel.Id("owner_id") : null;
            if (ownerId != r.User && (bits & GuildPerm.Threads) == 0) throw GuildError.Denied();
            return await EditThread(r, gid, id, channel, body, bits);
        }
        if ((bits & GuildPerm.Channels) == 0) throw GuildError.Denied();
        await r.RequireMfa(gid, GuildPerm.Channels);
        var before = await r.Audience(gid, id);
        var fields = await ChannelFields(r, gid, id, type, body, bits, false);
        // discord-oss #channel_id/index.ts drops voice-only fields for every other channel type.
        if (type is not (2 or 13))
        {
            fields.Remove("bitrate");
            fields.Remove("user_limit");
            fields.Remove("video_quality_mode");
            fields.Remove("rtc_region");
        }
        var aclBefore = type == 4 && body.TryGetProperty("permission_overwrites", out _) ? await StoredAcl(r, id) : null;
        await r.Db.Update("channels", fields, "id=@c AND guild_id=@g", ("g", gid), ("c", id));
        if (body.TryGetProperty("available_tags", out var tags)) await ReconcileTags(r, gid, id, tags);
        if (body.TryGetProperty("position", out var pos))
        {
            var order = await ChannelOrder(r, gid);
            order.Remove(Snow(id));
            order.Insert(Math.Min(pos.GetInt32(), order.Count), Snow(id));
            await SaveOrder(r, gid, order);
        }
        var result = await EmitChannel(r, gid, id, "CHANNEL_UPDATE", before);
        if (aclBefore != null) await SyncCategoryChildren(r, gid, id, aclBefore);
        return Results.Json(result);
    }

    // Channel.sendSystemMessage for a group DM, from the guild channel surface. Discord's
    // message types are 4 (name change) and 5 (icon change); the row is fanned out to recipients.
    private static async Task GroupDmSystemMessage(GuildRequest r, long channel, int type, string content, long[] mentions)
    {
        long id = r.Next();
        var author = await PublicUser(r, r.User);
        var timestamp = DateTime.UtcNow;
        await r.Db.Write("""
            INSERT dbo.messages(id,channel_id,guild_id,author_id,type,content,embeds,reactions,tts,mention_everyone,[timestamp])
            VALUES(@id,@c,NULL,@u,@type,@content,N'[]',N'[]',0,0,@ts);
            UPDATE dbo.channels SET last_message_id=CASE WHEN last_message_id>@id THEN last_message_id ELSE @id END WHERE id=@c;
            """, ("id", id), ("c", channel), ("u", r.User), ("type", type), ("content", content), ("ts", timestamp));
        foreach (long mention in mentions) await r.Db.Write("INSERT dbo.message_user_mentions(message_id,user_id) VALUES(@m,@u)", ("m", id), ("u", mention));
        r.Emit(await Recipients(r, channel), "MESSAGE_CREATE", new { id = Snow(id), channel_id = Snow(channel), guild_id = (string?)null, author,
            content, timestamp, edited_timestamp = (string?)null, tts = false, mention_everyone = false, mentions = mentions.Select(Snow).ToArray(),
            attachments = Array.Empty<object>(), embeds = Array.Empty<object>(), reactions = Array.Empty<object>(), pinned = false, type, flags = 0 });
    }

    // AclKey canonicalises an overwrite set the way discord-oss categorySync.overwriteKey does:
    // id:type:allow:deny with numeric allow/deny, sorted. A stored JSON string is parsed leniently.
    private static string AclKey(IEnumerable<GuildOverwrite> acl) =>
        string.Join("|", acl.Select(x => string.Join(":", x.Id, x.Type,
            NormalizeBits(x.Allow), NormalizeBits(x.Deny))).OrderBy(x => x, StringComparer.Ordinal));

    private static string NormalizeBits(string? value) =>
        ulong.TryParse(value ?? "0", NumberStyles.None, CultureInfo.InvariantCulture, out ulong bits)
            ? bits.ToString(CultureInfo.InvariantCulture) : (value ?? "0");

    private static string AclKey(string? json)
    {
        if (string.IsNullOrEmpty(json)) return "";
        try
        {
            var parsed = JsonSerializer.Deserialize<JsonElement>(json);
            if (parsed.ValueKind != JsonValueKind.Array) return json;
            return AclKey(parsed.EnumerateArray().Select(x => GuildOverwrite.Parse(x)).ToList());
        }
        catch (Exception e) when (e is JsonException or GuildError) { return json; }
    }

    // discord-oss api/util/utility/categorySync.ts: when a category's overwrites change, children
    // that still carried the old category set inherit the new one and re-emit CHANNEL_UPDATE.
    private static async Task SyncCategoryChildren(GuildRequest r, long gid, long categoryId, List<GuildOverwrite> before)
    {
        var after = await StoredAcl(r, categoryId);
        var beforeKey = AclKey(before);
        if (beforeKey == AclKey(after)) return;
        List<(long Id, string? Acl)> children;
        await using (var ctx = GuildEfWrites.Bound(r))
            children = (await ctx.Channels.AsNoTracking()
                .Where(c => c.ParentId == categoryId && c.GuildId == gid)
                .Select(c => new { c.Id, c.PermissionOverwrites })
                .ToListAsync(r.Http.RequestAborted))
                .Select(c => (c.Id, c.PermissionOverwrites)).ToList();
        var json = JsonSerializer.Serialize(after);
        foreach (var child in children)
        {
            if (AclKey(child.Acl) != beforeKey) continue;
            await using (var ctx = GuildEfWrites.Bound(r))
                await ctx.Channels.Where(c => c.Id == child.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.PermissionOverwrites, json), r.Http.RequestAborted);
            await EmitChannel(r, gid, child.Id, "CHANNEL_UPDATE");
        }
    }

    private static async Task<IResult> EditThread(GuildRequest r, long gid, long id, GuildRow channel, JsonElement body, ulong bits)
    {
        Only(body, "name", "archived", "auto_archive_duration", "locked", "rate_limit_per_user", "flags", "applied_tags", "invitable");
        var fields = new Dictionary<string, object?>();
        // Parse thread_metadata for update
        var metaJson = channel["thread_metadata"] as JsonElement?;
        System.Text.Json.Nodes.JsonObject? metadata = null;
        if (metaJson?.ValueKind == JsonValueKind.Object)
            metadata = System.Text.Json.Nodes.JsonObject.Parse(metaJson.Value.GetRawText())?.AsObject();
        metadata ??= new System.Text.Json.Nodes.JsonObject();

        if (body.TryGetProperty("name", out var nameVal))
        {
            string name = String(nameVal, "name", 1, 100);
            if (name.Any(c => char.IsControl(c))) throw GuildError.Invalid("name");
            fields["name"] = name;
        }

        if (body.TryGetProperty("rate_limit_per_user", out var slowVal))
            fields["rate_limit_per_user"] = Number(slowVal, "rate_limit_per_user", 0, 21600);

        if (body.TryGetProperty("flags", out var flagsVal))
            fields["flags"] = Number(flagsVal, "flags", 0, int.MaxValue);

        // Thread metadata fields
        bool metadataChanged = false;
        if (body.TryGetProperty("archived", out var archivedVal))
        {
            metadata["archived"] = Bool(archivedVal, "archived");
            metadata["archive_timestamp"] = DateTime.UtcNow;
            metadataChanged = true;
        }
        if (body.TryGetProperty("auto_archive_duration", out var durationVal))
        {
            int duration = Number(durationVal, "auto_archive_duration", 0, int.MaxValue);
            if (duration is not (60 or 1440 or 4320 or 10080)) throw GuildError.Invalid("auto_archive_duration");
            metadata["auto_archive_duration"] = duration;
            metadataChanged = true;
        }
        if (body.TryGetProperty("locked", out var lockedVal))
        {
            // Setting locked requires MANAGE_THREADS permission even for thread owner
            if ((bits & GuildPerm.Threads) == 0) throw GuildError.Denied();
            metadata["locked"] = Bool(lockedVal, "locked");
            metadataChanged = true;
        }
        if (body.TryGetProperty("invitable", out var invitableVal))
        {
            // invitable only applies to private threads (type 12)
            if (channel.Int("type") == 12)
            {
                metadata["invitable"] = Bool(invitableVal, "invitable");
                metadataChanged = true;
            }
        }
        if (metadataChanged)
            fields["thread_metadata"] = metadata.ToJsonString();

        // Handle applied_tags (forum threads only)
        if (body.TryGetProperty("applied_tags", out var tagsVal))
        {
            long? parentId = channel["parent_id"] != null ? channel.Id("parent_id") : null;
            if (parentId == null) throw GuildError.Invalid("applied_tags");
            // EF twin of SELECT type,flags FROM dbo.channels WHERE id=@c AND guild_id=@g.
            int? parentType; int parentFlagsRaw;
            await using (var parentCtx = GuildEfWrites.Bound(r))
            {
                var parent = await parentCtx.Channels.AsNoTracking()
                    .Where(c => c.Id == parentId.Value && c.GuildId == gid)
                    .Select(c => new { c.Type, c.Flags })
                    .FirstOrDefaultAsync(r.Http.RequestAborted);
                parentType = parent?.Type;
                parentFlagsRaw = parent?.Flags ?? 0;
            }
            if (parentType is not (15 or 16)) throw GuildError.Invalid("applied_tags");
            // Parse and validate applied_tags
            if (tagsVal.ValueKind != JsonValueKind.Array) throw GuildError.Invalid("applied_tags");
            var tagIds = tagsVal.EnumerateArray().Select(t => Id(t, "applied_tags")).Distinct().ToArray();
            if (tagIds.Length > 5) throw GuildError.Invalid("applied_tags");
            int parentFlags = parentFlagsRaw;
            if ((parentFlags & 16) != 0 && tagIds.Length == 0) throw GuildError.Invalid("applied_tags"); // REQUIRE_TAG flag
            if (tagIds.Length > 0)
            {
                // Verify tags exist and check moderated tags
                var existingTags = await r.Db.Rows("SELECT id,moderated FROM dbo.tags WHERE channel_id=@c AND id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@ids))",
                    ("c", parentId.Value), ("ids", JsonSerializer.Serialize(tagIds)));
                if (existingTags.Count != tagIds.Length) throw GuildError.Invalid("applied_tags");
                // Check for moderated tags - requires MANAGE_THREADS to change
                var currentTags = new HashSet<long>();
                if (channel["applied_tags"] is JsonElement currentTagsEl && currentTagsEl.ValueKind == JsonValueKind.Array)
                    foreach (var t in currentTagsEl.EnumerateArray())
                        if (t.TryGetInt64(out var tid) || long.TryParse(t.GetString(), out tid))
                            currentTags.Add(tid);
                var newTags = new HashSet<long>(tagIds);
                var changedSet = new HashSet<long>(currentTags);
                changedSet.SymmetricExceptWith(newTags);
                foreach (var tag in existingTags)
                    if (tag["moderated"] is true && changedSet.Contains(tag.Id()))
                        if ((bits & GuildPerm.Threads) == 0) throw GuildError.Denied();
            }
            fields["applied_tags"] = JsonSerializer.Serialize(tagIds.Select(Snow).ToArray());
        }

        var before = await r.Audience(gid, id);
        if (fields.Count > 0)
            await r.Db.Update("channels", fields, "id=@c AND guild_id=@g", ("g", gid), ("c", id));

        var result = await ChannelRow(r, id);
        r.Emit(before, "THREAD_UPDATE", result);
        return Results.Json(result);
    }

    private static async Task<GuildRow> EmitChannel(GuildRequest r, long gid, long cid, string name, List<long>? previous = null)
    {
        var current = await r.Audience(gid, cid);
        var channel = await ChannelRow(r, cid);
        if (previous == null) r.Emit(current, name, channel);
        else
        {
            r.Emit(current.Intersect(previous), name, channel);
            r.Emit(current.Except(previous), "CHANNEL_CREATE", channel);
            r.Emit(previous.Except(current), "CHANNEL_DELETE", new { id = Snow(cid), guild_id = Snow(gid), type = channel.Int("type") });
        }
        return channel;
    }

    // EF twin of SELECT user_id FROM dbo.recipients WHERE channel_id=@c (no ORDER BY, same as the raw probe).
    private static async Task<List<long>> Recipients(GuildRequest r, long cid)
    {
        await using var ctx = GuildEfWrites.Bound(r);
        return await ctx.Recipients.AsNoTracking().Where(x => x.ChannelId == cid)
            .Select(x => x.UserId).ToListAsync(r.Http.RequestAborted);
    }

    private static async Task<List<(long Id, int Type)>> LoadChildChannels(GuildRequest r, long id, long gid)
    {
        await using var childCtx = GuildEfWrites.Bound(r);
        var rows = await childCtx.Channels.AsNoTracking()
            .Where(c => c.ParentId == id && c.GuildId == gid)
            .Select(c => new { c.Id, c.Type })
            .ToListAsync(r.Http.RequestAborted);
        return rows.Select(c => (c.Id, c.Type)).ToList();
    }

    private static async Task<IResult> DeleteChannel(GuildRequest r)
    {
        long id = r.Id("channelId");
        var bits = await RequireChannel(r, id);
        var channel = await ChannelRow(r, id);
        int type = channel.Int("type");
        if (channel["guild_id"] == null)
        {
            await using (var ctx = GuildEfWrites.Bound(r))
            {
                if (type == 1)
                    await ctx.Recipients.Where(x => x.ChannelId == id && x.UserId == r.User)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Closed, true), r.Http.RequestAborted);
                else
                    await ctx.Recipients.Where(x => x.ChannelId == id && x.UserId == r.User).ExecuteDeleteAsync(r.Http.RequestAborted);
            }
            if (type != 1)
            {
                var remaining = await Recipients(r, id);
                if (remaining.Count == 0)
                {
                    await using var ctx = GuildEfWrites.Bound(r);
                    await ctx.Channels.Where(c => c.Id == id).ExecuteDeleteAsync(r.Http.RequestAborted);
                }
                else
                {
                    if (channel["owner_id"] != null && channel.Id("owner_id") == r.User)
                    {
                        await using var ctx = GuildEfWrites.Bound(r);
                        await ctx.Channels.Where(c => c.Id == id)
                            .ExecuteUpdateAsync(s => s.SetProperty(c => c.OwnerId, (long?)remaining.Min()), r.Http.RequestAborted);
                        r.Emit(remaining, "CHANNEL_UPDATE", await ChannelRow(r, id));
                    }
                    r.Emit(remaining, "CHANNEL_RECIPIENT_REMOVE", new { channel_id = Snow(id), user = await PublicUser(r, r.User) });
                }
            }
            r.Emit([r.User], "CHANNEL_DELETE", channel);
            return Results.Json(channel);
        }
        bool thread = type is 10 or 11 or 12;
        if ((bits & (thread ? GuildPerm.Threads : GuildPerm.Channels)) == 0) throw GuildError.Denied();
        long gid = channel.Id("guild_id");
        var before = await r.Audience(gid, id);
        var order = await ChannelOrder(r, gid);
        // EF twin of SELECT id,type FROM dbo.channels WHERE parent_id=@c AND guild_id=@g (no ORDER BY).
        // The context is disposed before later commands reuse the request connection.
        var children = await LoadChildChannels(r, id, gid);
        foreach (var child in children)
        {
            long childId = child.Id;
            if (child.Type is 10 or 11 or 12)
            {
                r.Emit(await r.Audience(gid, childId), "THREAD_DELETE", new { id = Snow(childId), guild_id = Snow(gid), parent_id = Snow(id), type = child.Type });
                await using var del = GuildEfWrites.Bound(r);
                await del.Channels.Where(c => c.Id == childId).ExecuteDeleteAsync(r.Http.RequestAborted);
                order.Remove(Snow(childId));
            }
            else
            {
                await using var upd = GuildEfWrites.Bound(r);
                await upd.Channels.Where(c => c.Id == childId)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.ParentId, (long?)null), r.Http.RequestAborted);
                await EmitChannel(r, gid, childId, "CHANNEL_UPDATE");
            }
        }
        // Seat removal is published to the pre-delete audience. CHANNEL_DELETE then observes an empty room.
        if (type == 2) EmitRoomEvict(r, gid, id, before);
        await r.Db.Write("""
            UPDATE dbo.guilds SET afk_channel_id=NULLIF(afk_channel_id,@c),system_channel_id=NULLIF(system_channel_id,@c),
            rules_channel_id=NULLIF(rules_channel_id,@c),public_updates_channel_id=NULLIF(public_updates_channel_id,@c),
            widget_channel_id=NULLIF(widget_channel_id,@c),safety_alerts_channel_id=NULLIF(safety_alerts_channel_id,@c) WHERE id=@g;
            DELETE FROM dbo.channels WHERE id=@c AND guild_id=@g
            """, ("c", id), ("g", gid));
        order.Remove(Snow(id));
        await SaveOrder(r, gid, order);
        r.Emit(before, thread ? "THREAD_DELETE" : "CHANNEL_DELETE", channel);
        return Results.Json(channel);
    }

    private static async Task<IResult> ReorderChannels(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Channels);
        await r.RequireMfa(gid, GuildPerm.Channels);
        var body = await r.Body(JsonValueKind.Array);
        var order = await ChannelOrder(r, gid);
        var changes = new Dictionary<long, (int? position, List<long> before)>();
        foreach (var item in body.EnumerateArray())
        {
            Only(item, "id", "position", "parent_id", "lock_permissions");
            if (!item.TryGetProperty("id", out var channelId)) throw GuildError.Invalid("id");
            long id = Id(channelId, "id");
            var channel = await ChannelRow(r, id);
            if (channel["guild_id"] == null || channel.Id("guild_id") != gid || changes.ContainsKey(id) || channel.Int("type") is 10 or 11 or 12) throw GuildError.Invalid("id");
            var bits = await RequireChannel(r, id, GuildPerm.Channels);
            var before = await r.Audience(gid, id);
            int? position = item.TryGetProperty("position", out var pos) ? Number(pos, "position", 0, int.MaxValue) : null;
            bool sync = item.TryGetProperty("lock_permissions", out var locked) && Bool(locked, "lock_permissions");
            if (item.TryGetProperty("parent_id", out var p))
            {
                long? parent = p.ValueKind == JsonValueKind.Null ? null : Id(p, "parent_id");
                if (parent != null)
                {
                    if (channel.Int("type") == 4) throw GuildError.Invalid("parent_id");
                    await ValidateParent(r, gid, parent.Value);
                    if (sync)
                    {
                        if ((bits & GuildPerm.Roles) == 0) throw GuildError.Denied();
                        var acl = await StoredAcl(r, parent.Value);
                        ValidateAclChange(await StoredAcl(r, id), acl, bits);
                        await using var aclCtx = GuildEfWrites.Bound(r);
                        await aclCtx.Channels.Where(c => c.Id == id)
                            .ExecuteUpdateAsync(s => s.SetProperty(c => c.PermissionOverwrites, JsonSerializer.Serialize(acl)), r.Http.RequestAborted);
                    }
                    position ??= order.IndexOf(Snow(parent.Value)) + 1;
                }
                await using var parentCtx = GuildEfWrites.Bound(r);
                await parentCtx.Channels.Where(c => c.Id == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.ParentId, parent), r.Http.RequestAborted);
            }
            else if (sync) throw GuildError.Invalid("lock_permissions");
            changes.Add(id, (position, before));
        }
        foreach (var change in changes.Where(x => x.Value.position != null)) order.Remove(Snow(change.Key));
        foreach (var change in changes.Where(x => x.Value.position != null).OrderBy(x => x.Value.position))
            order.Insert(Math.Min(change.Value.position!.Value, order.Count), Snow(change.Key));
        await SaveOrder(r, gid, order);
        foreach (var change in changes) await EmitChannel(r, gid, change.Key, "CHANNEL_UPDATE", change.Value.before);
        return Results.NoContent();
    }

    private static async Task<List<GuildOverwrite>> StoredAcl(GuildRequest r, long id)
    {
        // EF twin of SELECT permission_overwrites FROM dbo.channels WHERE id=@c (null when the row is absent).
        await using var ctx = GuildEfWrites.Bound(r);
        string? json = await ctx.Channels.AsNoTracking().Where(c => c.Id == id)
            .Select(c => c.PermissionOverwrites).FirstOrDefaultAsync(r.Http.RequestAborted);
        return JsonSerializer.Deserialize<JsonElement>(json ?? "[]").EnumerateArray().Select(x => GuildOverwrite.Parse(x)).ToList();
    }

    private static async Task<List<GuildOverwrite>> ParseAcl(GuildRequest r, long gid, JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 1000) throw GuildError.Invalid("permission_overwrites");
        var result = new List<GuildOverwrite>();
        var seen = new HashSet<string>();
        foreach (var item in array.EnumerateArray())
        {
            var entry = GuildOverwrite.Parse(item);
            if (!seen.Add(entry.Id)) throw GuildError.Invalid("duplicate overwrite");
            await ValidateAclTarget(r, gid, entry);
            result.Add(entry);
        }
        return result;
    }

    private static async Task ValidateAclTarget(GuildRequest r, long gid, GuildOverwrite entry)
    {
        string table = entry.Type == 0 ? "roles" : "members";
        if (await r.Db.Scalar($"SELECT 1 FROM dbo.{table} WHERE id=@id AND guild_id=@g", ("id", Id(entry.Id, "id")), ("g", gid)) == null)
            throw entry.Type == 0 ? GuildError.Role() : GuildError.Member();
    }

    private static void ValidateAclChange(List<GuildOverwrite> old, List<GuildOverwrite> next, ulong bits)
    {
        var oldMap = old.ToDictionary(x => (x.Type, x.Id));
        var newMap = next.ToDictionary(x => (x.Type, x.Id));
        foreach (var key in oldMap.Keys.Union(newMap.Keys))
        {
            oldMap.TryGetValue(key, out var a); newMap.TryGetValue(key, out var b);
            static ulong Mask(string? s) => ulong.Parse(s ?? "0", CultureInfo.InvariantCulture);
            ulong delta = (Mask(a?.Allow) ^ Mask(b?.Allow)) | (Mask(a?.Deny) ^ Mask(b?.Deny));
            if ((delta & ~bits) != 0) throw GuildError.Denied();
        }
    }

    private static async Task<IResult> ChangeOverwrite(GuildRequest r)
    {
        long id = r.Id("channelId"), target = r.Id("overwriteId");
        var bits = await RequireChannel(r, id, GuildPerm.Roles);
        var channel = await ChannelRow(r, id);
        if (channel["guild_id"] == null || channel.Int("type") is 10 or 11 or 12) throw GuildError.Channel();
        long gid = channel.Id("guild_id");
        var old = await StoredAcl(r, id);
        var existing = old.FirstOrDefault(x => x.Id == Snow(target));
        var acl = old.Where(x => x.Id != Snow(target)).ToList();
        GuildOverwrite? entry = null;
        if (HttpMethods.IsPut(r.Http.Request.Method))
        {
            entry = GuildOverwrite.Parse(await r.Body(), Snow(target));
            await ValidateAclTarget(r, gid, entry);
            acl.Add(entry);
        }
        ValidateAclChange(old, acl, bits);
        var before = await r.Audience(gid, id);
        await using (var ctx = GuildEfWrites.Bound(r))
        {
            await ctx.Channels.Where(c => c.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.PermissionOverwrites, JsonSerializer.Serialize(acl)), r.Http.RequestAborted);
        }
        await EmitChannel(r, gid, id, "CHANNEL_UPDATE", before);
        if (channel.Int("type") == 4) await SyncCategoryChildren(r, gid, id, old);
        await AuditOverwrite(r, gid, id, target, existing, entry);
        return Results.NoContent();
    }

    // permissions.ts AuditLog.log: CREATE 13 / UPDATE 14 / DELETE 15, target_id = channel id,
    // options {id, type}. AuditLog.diff keys are id/type/allow/deny on create+delete, allow/deny on update.
    private static async Task AuditOverwrite(GuildRequest r, long gid, long channel, long target, GuildOverwrite? before, GuildOverwrite? after)
    {
        int action = before == null ? 13 : after == null ? 15 : 14;
        string[] keys = action == 14 ? ["allow", "deny"] : ["id", "type", "allow", "deny"];
        var changes = new List<Dictionary<string, object?>>();
        foreach (string key in keys)
        {
            object? oldValue = key switch { "id" => before?.Id, "type" => before?.Type, "allow" => before?.Allow, "deny" => before?.Deny, _ => null };
            object? newValue = key switch { "id" => after?.Id, "type" => after?.Type, "allow" => after?.Allow, "deny" => after?.Deny, _ => null };
            if (JsonSerializer.Serialize(oldValue) == JsonSerializer.Serialize(newValue)) continue;
            var change = new Dictionary<string, object?> { ["key"] = key };
            // AuditLog.diff emits old_value/new_value only when defined; JSON.stringify drops undefined.
            if (oldValue != null) change["old_value"] = oldValue;
            if (newValue != null) change["new_value"] = newValue;
            changes.Add(change);
        }
        if (changes.Count == 0) return;
        var options = new Dictionary<string, object?> { ["id"] = Snow(target), ["type"] = (before ?? after)!.Type.ToString(CultureInfo.InvariantCulture) };
        await r.Db.Write("""
            INSERT dbo.audit_logs(id,guild_id,user_id,target_id,action_type,changes,options,reason)
            VALUES(@id,@g,@u,@target,@action,@changes,@options,@reason)
            """, ("id", r.Next()), ("g", gid), ("u", r.User), ("target", channel), ("action", action),
            ("changes", JsonSerializer.Serialize(changes)), ("options", JsonSerializer.Serialize(options)), ("reason", Reason(r)));
    }

    // discord-oss normalizeDefaultReaction: an emoji_id wins, otherwise emoji_name, otherwise null.
    private static string? NormalizeDefaultReaction(JsonElement reaction)
    {
        if (reaction.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("default_reaction_emoji");
        Only(reaction, "emoji_id", "emoji_name");
        if (reaction.TryGetProperty("emoji_id", out var id) && id.ValueKind != JsonValueKind.Null) return JsonSerializer.Serialize(new { emoji_id = Snow(Id(id, "emoji_id")), emoji_name = (string?)null });
        if (reaction.TryGetProperty("emoji_name", out var name) && name.ValueKind != JsonValueKind.Null)
            return JsonSerializer.Serialize(new { emoji_id = (string?)null, emoji_name = String(name, "emoji_name", 1, 32) });
        return null;
    }

    // discord-oss channels/#channel_id/index.ts available_tags reconciliation: tags are matched by id
    // (kept when present, created when new), and tags missing from the array are deleted and stripped from
    // every thread's applied_tags (Tag.assignInput / removeAppliedTags).
    private static async Task ReconcileTags(GuildRequest r, long gid, long channelId, JsonElement tags)
    {
        if (tags.ValueKind != JsonValueKind.Array || tags.GetArrayLength() > 20) throw GuildError.Invalid("available_tags");
        // EF twin of SELECT id FROM dbo.tags WHERE channel_id=@c.
        HashSet<long> existing;
        await using (var ctx = GuildEfWrites.Bound(r))
            existing = (await ctx.Tags.AsNoTracking().Where(t => t.ChannelId == channelId).Select(t => t.Id).ToListAsync(r.Http.RequestAborted)).ToHashSet();
        var keep = new HashSet<long>();
        foreach (var input in tags.EnumerateArray())
        {
            if (input.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("available_tags");
            Only(input, "id", "name", "moderated", "emoji_id", "emoji_name");
            if (!input.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String || name.GetString() is not string text) throw GuildError.Invalid("available_tags.name");
            long id = input.TryGetProperty("id", out var idValue) && idValue.ValueKind != JsonValueKind.Null ? Id(idValue, "available_tags.id") : r.Next();
            bool moderated = input.TryGetProperty("moderated", out var mod) && mod.ValueKind != JsonValueKind.Null && Bool(mod, "moderated");
            long? emoji = input.TryGetProperty("emoji_id", out var emojiId) && emojiId.ValueKind != JsonValueKind.Null ? Id(emojiId, "emoji_id") : null;
            string? emojiName = emoji == null && input.TryGetProperty("emoji_name", out var emojiNameValue) && emojiNameValue.ValueKind == JsonValueKind.String ? String(emojiNameValue, "emoji_name", 0, 32) : null;
            if (!keep.Add(id)) throw GuildError.Invalid("available_tags.id");
            string name20 = text[..Math.Min(text.Length, 20)];
            if (existing.Contains(id))
            {
                await using var ctx = GuildEfWrites.Bound(r);
                await ctx.Tags.Where(t => t.Id == id && t.ChannelId == channelId).ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.Name, name20)
                    .SetProperty(t => t.Moderated, moderated)
                    .SetProperty(t => t.EmojiId, emoji)
                    .SetProperty(t => t.EmojiName, emojiName), r.Http.RequestAborted);
            }
            else
                await r.Db.Write("INSERT dbo.tags(id,channel_id,name,moderated,emoji_id,emoji_name) VALUES(@id,@c,@name,@moderated,@emoji,@emojiName)",
                    ("id", id), ("c", channelId), ("name", name20), ("moderated", moderated), ("emoji", emoji), ("emojiName", emojiName));
        }
        var removed = existing.Except(keep).Select(Snow).ToList();
        if (removed.Count > 0)
        {
            // Keep string snowflakes and their original order inside each thread's applied_tags.
            await r.Db.Write("""
                UPDATE c SET applied_tags=(SELECT CONCAT('[',STRING_AGG(CONVERT(nvarchar(max),CONCAT('"',j.value,'"')),',') WITHIN GROUP (ORDER BY CONVERT(int,j.[key])),']')
                    FROM OPENJSON(c.applied_tags) j WHERE TRY_CONVERT(bigint,j.value) NOT IN (SELECT TRY_CONVERT(bigint,value) FROM OPENJSON(@removed)))
                FROM dbo.channels c WHERE c.parent_id=@c AND c.guild_id=@g AND c.type IN (10,11,12)
                  AND EXISTS(SELECT 1 FROM OPENJSON(c.applied_tags) j WHERE TRY_CONVERT(bigint,j.value) IN (SELECT TRY_CONVERT(bigint,value) FROM OPENJSON(@removed)))
                """, ("removed", JsonSerializer.Serialize(removed)), ("c", channelId), ("g", gid));
            await r.Db.Write("DELETE FROM dbo.tags WHERE channel_id=@c AND id IN (SELECT TRY_CONVERT(bigint,value) FROM OPENJSON(@removed))",
                ("c", channelId), ("removed", JsonSerializer.Serialize(removed)));
        }
    }
}
