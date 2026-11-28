// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar guild API port; upstream copyright (C) 2023 Spacebar and Spacebar Contributors.
using System.Globalization;
using System.Text;
using System.Text.Json;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    private static void MapChannels(WebApplication app)
    {
        Map(app, "GET", GuildPath + "/channels", async r => { await r.Authority(r.Guild); return Results.Json(await VisibleChannels(r, r.Guild)); });
        Map(app, "POST", GuildPath + "/channels", CreateChannel);
        Map(app, "PATCH", GuildPath + "/channels", ReorderChannels);
        Map(app, "GET", ChannelPath, async r => { long id = r.Id("channelId"); await RequireChannel(r, id); return Results.Json(await ChannelRow(r, id)); });
        Map(app, "PATCH", ChannelPath, EditChannel);
        Map(app, "DELETE", ChannelPath, DeleteChannel);
        Map(app, "PUT", ChannelPath + "/permissions/{overwriteId:long}", ChangeOverwrite);
        Map(app, "DELETE", ChannelPath + "/permissions/{overwriteId:long}", ChangeOverwrite);
    }

    private const string ChannelSelect = """
        SELECT c.id,c.guild_id,c.parent_id,c.name,c.type,c.icon,c.owner_id,c.last_message_id,c.last_pin_timestamp,c.topic,c.nsfw,
            c.flags,c.bitrate,c.user_limit,c.rate_limit_per_user,c.default_thread_rate_limit_per_user,c.permission_overwrites,
            c.default_auto_archive_duration,c.video_quality_mode,c.thread_metadata,c.applied_tags,c.member_count,c.message_count,c.total_message_sent,c.status,
            ISNULL(o.position,-1) AS position FROM dbo.channels c LEFT JOIN dbo.guilds g ON g.id=c.guild_id
        OUTER APPLY (SELECT TOP (1) CONVERT(int,j.[key]) AS position FROM OPENJSON(g.channel_ordering) j WHERE TRY_CONVERT(bigint,j.value)=c.id) o
        """;

    private static async Task<GuildRow> ChannelRow(GuildRequest r, long channelId) =>
        (await r.Db.Rows(ChannelSelect + " WHERE c.id=@c", ("c", channelId))).FirstOrDefault() ?? throw GuildError.Channel();

    private static async Task<List<GuildRow>> VisibleChannels(GuildRequest r, long gid)
    {
        var channels = await r.Db.Rows(ChannelSelect + " WHERE c.guild_id=@g ORDER BY position,c.id", ("g", gid));
        var visible = new List<GuildRow>();
        foreach (var channel in channels)
            if ((await ChannelAccess.BitsAsync(r.Db, r.User, channel.Id()) & GuildPerm.View) != 0) visible.Add(channel);
        return visible;
    }

    private static async Task<ulong> RequireChannel(GuildRequest r, long id, ulong perm = 0)
    {
        ulong bits = await ChannelAccess.BitsAsync(r.Db, r.User, id);
        if ((bits & GuildPerm.View) == 0) throw GuildError.Channel();
        if ((bits & perm) != perm) throw GuildError.Denied();
        return bits;
    }

    private static async Task<List<string>> ChannelOrder(GuildRequest r, long gid)
    {
        var json = await r.Db.Scalar("SELECT channel_ordering FROM dbo.guilds WITH (UPDLOCK) WHERE id=@g", ("g", gid)) as string ?? throw GuildError.Guild();
        return JsonSerializer.Deserialize<JsonElement>(json).EnumerateArray().Select(x => Snow(Id(x, "channel_ordering"))).ToList();
    }

    private static Task SaveOrder(GuildRequest r, long gid, List<string> order) =>
        r.Db.Write("UPDATE dbo.guilds SET channel_ordering=@json WHERE id=@g", ("g", gid), ("json", JsonSerializer.Serialize(order)));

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
        int type = body.TryGetProperty("type", out var t) ? Number(t, "type", 0, 16) : 0;
        if (type is not (0 or 2 or 4 or 5 or 13 or 15 or 16)) throw GuildError.Invalid("type");
        await r.Db.Write("INSERT dbo.channels(id,guild_id,type,created_at,nsfw,flags,permission_overwrites) VALUES (@c,@g,@t,SYSUTCDATETIME(),0,0,N'[]')", ("c", id), ("g", gid), ("t", type));
        var fields = await ChannelFields(r, gid, id, type, body, bits, creating: true);
        await r.Db.Update("channels", fields, "id=@c AND guild_id=@g", ("g", gid), ("c", id));
        int at = body.TryGetProperty("position", out var pos) ? Number(pos, "position", 0, int.MaxValue) :
            fields.TryGetValue("parent_id", out var parent) && parent is long parentId ? order.IndexOf(Snow(parentId)) + 1 : 0;
        order.Insert(Math.Min(at, order.Count), Snow(id));
        await SaveOrder(r, gid, order);
    }

    private static async Task<Dictionary<string, object?>> ChannelFields(GuildRequest r, long gid, long id, int type, JsonElement body, ulong bits, bool creating)
    {
        Only(body, "name", "type", "topic", "nsfw", "bitrate", "user_limit", "rate_limit_per_user", "default_thread_rate_limit_per_user", "parent_id",
            "position", "permission_overwrites", "default_auto_archive_duration", "video_quality_mode", "flags");
        var fields = new Dictionary<string, object?>();
        if (body.TryGetProperty("type", out var typeValue))
        {
            int requested = Number(typeValue, "type", 0, 16);
            if (!creating && requested != type && !(type is 0 or 5 && requested is 0 or 5)) throw GuildError.Invalid("type");
            fields["type"] = type = requested;
        }
        var featuresJson = (string?)await r.Db.Scalar("SELECT features FROM dbo.guilds WHERE id=@g", ("g", gid));
        var features = JsonSerializer.Deserialize<HashSet<string>>(featuresJson ?? "[]")!;
        if (creating && !body.TryGetProperty("name", out _) && !features.Contains("ALLOW_UNNAMED_CHANNELS")) throw GuildError.Invalid("name");
        foreach (var prop in body.EnumerateObject())
        {
            var v = prop.Value;
            switch (prop.Name)
            {
                case "position": Number(v, prop.Name, 0, int.MaxValue); break;
                case "type": break;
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
                case "parent_id":
                    if (type == 4 && v.ValueKind != JsonValueKind.Null) throw GuildError.Invalid("parent_id");
                    long? parent = v.ValueKind == JsonValueKind.Null ? null : Id(v, prop.Name);
                    if (parent != null)
                    {
                        await ValidateParent(r, gid, parent.Value);
                        if (creating && !body.TryGetProperty("permission_overwrites", out _))
                            fields["permission_overwrites"] = JsonSerializer.Serialize(await StoredAcl(r, parent.Value));
                    }
                    fields[prop.Name] = parent; break;
                case "nsfw": fields[prop.Name] = Bool(v, prop.Name); break;
                case "topic": fields[prop.Name] = v.ValueKind == JsonValueKind.Null ? null : String(v, prop.Name, 0, await Setting(r, "limits_channel_maxTopic", 1024)); break;
                default:
                    int max = prop.Name switch { "rate_limit_per_user" or "default_thread_rate_limit_per_user" => 21600, "video_quality_mode" => 2, _ => int.MaxValue };
                    fields[prop.Name] = Number(v, prop.Name, 0, max); break;
            }
        }
        return fields;
    }

    private static async Task ValidateParent(GuildRequest r, long gid, long parent)
    {
        if (await r.Db.Scalar("SELECT 1 FROM dbo.channels WHERE id=@p AND guild_id=@g AND type=4", ("p", parent), ("g", gid)) == null) throw GuildError.Invalid("parent_id");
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
            if (channel.Int("type") != 3) throw GuildError.Denied();
            Only(body, "name", "icon");
            var dmFields = new Dictionary<string, object?>();
            if (body.TryGetProperty("name", out var n)) dmFields["name"] = String(n, "name", 1, 100);
            if (body.TryGetProperty("icon", out var icon)) dmFields["icon"] = icon.ValueKind == JsonValueKind.Null ? null : throw GuildError.Invalid("icon upload");
            await r.Db.Update("channels", dmFields, "id=@c", ("c", id));
            var data = await ChannelRow(r, id);
            r.Emit(await Recipients(r, id), "CHANNEL_UPDATE", data);
            return Results.Json(data);
        }
        if ((bits & GuildPerm.Channels) == 0 || channel.Int("type") is 10 or 11 or 12) throw GuildError.Denied();
        long gid = channel.Id("guild_id");
        var before = await r.Audience(gid, id);
        var fields = await ChannelFields(r, gid, id, channel.Int("type"), body, bits, false);
        await r.Db.Update("channels", fields, "id=@c AND guild_id=@g", ("g", gid), ("c", id));
        if (body.TryGetProperty("position", out var pos))
        {
            var order = await ChannelOrder(r, gid);
            order.Remove(Snow(id));
            order.Insert(Math.Min(pos.GetInt32(), order.Count), Snow(id));
            await SaveOrder(r, gid, order);
        }
        return Results.Json(await EmitChannel(r, gid, id, "CHANNEL_UPDATE", before));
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

    private static async Task<List<long>> Recipients(GuildRequest r, long cid) =>
        (await r.Db.Rows("SELECT user_id FROM dbo.recipients WHERE channel_id=@c", ("c", cid))).Select(x => x.Id("user_id")).ToList();

    private static async Task<IResult> DeleteChannel(GuildRequest r)
    {
        long id = r.Id("channelId");
        var bits = await RequireChannel(r, id);
        var channel = await ChannelRow(r, id);
        int type = channel.Int("type");
        if (channel["guild_id"] == null)
        {
            if (type == 1) await r.Db.Write("UPDATE dbo.recipients SET closed=1 WHERE channel_id=@c AND user_id=@u", ("c", id), ("u", r.User));
            else
            {
                await r.Db.Write("DELETE FROM dbo.recipients WHERE channel_id=@c AND user_id=@u", ("c", id), ("u", r.User));
                var remaining = await Recipients(r, id);
                if (remaining.Count == 0) await r.Db.Write("DELETE FROM dbo.channels WHERE id=@c", ("c", id));
                else
                {
                    if (channel["owner_id"] != null && channel.Id("owner_id") == r.User)
                    {
                        await r.Db.Write("UPDATE dbo.channels SET owner_id=@owner WHERE id=@c", ("owner", remaining.Min()), ("c", id));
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
        var children = await r.Db.Rows("SELECT id,type FROM dbo.channels WHERE parent_id=@c AND guild_id=@g", ("c", id), ("g", gid));
        foreach (var child in children)
        {
            long childId = child.Id();
            if (child.Int("type") is 10 or 11 or 12)
            {
                r.Emit(await r.Audience(gid, childId), "THREAD_DELETE", new { id = Snow(childId), guild_id = Snow(gid), parent_id = Snow(id), type = child.Int("type") });
                await r.Db.Write("DELETE FROM dbo.channels WHERE id=@c", ("c", childId));
                order.Remove(Snow(childId));
            }
            else
            {
                await r.Db.Write("UPDATE dbo.channels SET parent_id=NULL WHERE id=@c", ("c", childId));
                await EmitChannel(r, gid, childId, "CHANNEL_UPDATE");
            }
        }
        await r.Db.Write("""
            UPDATE dbo.guilds SET afk_channel_id=NULLIF(afk_channel_id,@c),system_channel_id=NULLIF(system_channel_id,@c),
            rules_channel_id=NULLIF(rules_channel_id,@c),public_updates_channel_id=NULLIF(public_updates_channel_id,@c),widget_channel_id=NULLIF(widget_channel_id,@c) WHERE id=@g;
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
                        await r.Db.Write("UPDATE dbo.channels SET permission_overwrites=@acl WHERE id=@c", ("c", id), ("acl", JsonSerializer.Serialize(acl)));
                    }
                    position ??= order.IndexOf(Snow(parent.Value)) + 1;
                }
                await r.Db.Write("UPDATE dbo.channels SET parent_id=@p WHERE id=@c", ("p", parent), ("c", id));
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
        string? json = await r.Db.Scalar("SELECT permission_overwrites FROM dbo.channels WHERE id=@c", ("c", id)) as string;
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
        var acl = old.Where(x => x.Id != Snow(target)).ToList();
        if (HttpMethods.IsPut(r.Http.Request.Method))
        {
            var entry = GuildOverwrite.Parse(await r.Body(), Snow(target));
            await ValidateAclTarget(r, gid, entry);
            acl.Add(entry);
        }
        ValidateAclChange(old, acl, bits);
        var before = await r.Audience(gid, id);
        await r.Db.Write("UPDATE dbo.channels SET permission_overwrites=@acl WHERE id=@c", ("c", id), ("acl", JsonSerializer.Serialize(acl)));
        await EmitChannel(r, gid, id, "CHANNEL_UPDATE", before);
        return Results.NoContent();
    }
}
