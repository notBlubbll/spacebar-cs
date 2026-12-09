// SPDX-License-Identifier: AGPL-3.0-or-later
// Admin guild resources, ported from discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577
// src/api/routes/admin/guilds/#guild_id/{channels,roles,emojis,invites,soundboard-sounds,stickers}:
//   GET    /api/admin/guilds/{guildId}/channels                       list, in channel order
//   POST   /api/admin/guilds/{guildId}/channels                       create in any server
//   PATCH  /api/admin/guilds/{guildId}/channels/{channelId}           edit in any server
//   GET    /api/admin/guilds/{guildId}/roles                         roles + permission flag catalogue
//   POST   /api/admin/guilds/{guildId}/roles                          create in any server
//   PATCH  /api/admin/guilds/{guildId}/roles/{roleId}                 edit in any server
//   GET    /api/admin/guilds/{guildId}/emojis                        list, with uploaders
//   PATCH  /api/admin/guilds/{guildId}/emojis/{emojiId}               rename
//   DELETE /api/admin/guilds/{guildId}/emojis/{emojiId}                delete + its image
//   GET    /api/admin/guilds/{guildId}/invites                        list, newest first
//   POST   /api/admin/guilds/{guildId}/invites                       create with the caller as inviter
//   DELETE /api/admin/guilds/{guildId}/invites/{code}                 revoke
//   GET    /api/admin/guilds/{guildId}/soundboard-sounds              list, with uploaders
//   PATCH  /api/admin/guilds/{guildId}/soundboard-sounds/{soundId}    rename / volume / emoji
//   DELETE /api/admin/guilds/{guildId}/soundboard-sounds/{soundId}    delete + its audio
//   GET    /api/admin/guilds/{guildId}/stickers                       list, with uploaders
//   PATCH  /api/admin/guilds/{guildId}/stickers/{stickerId}            rename / description / tags
//   DELETE /api/admin/guilds/{guildId}/stickers/{stickerId}            delete + its image
//
// Every route needs MANAGE_GUILDS. Like AdminGuilds.cs these handlers mirror the public
// routes in Guilds/ and Community/ (same tables, events and audit action types) because
// those handlers are private and enforce the caller's own guild permissions.
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static class AdminGuildResources
{
    // Upstream AuditLogEvents values used here (src/schemas/api/guilds/AuditLog.ts).
    private const int ChannelCreate = 10, ChannelUpdate = 11, RoleCreate = 30, RoleUpdate = 31, EmojiUpdate = 61, EmojiDelete = 62,
        InviteCreate = 40, InviteDelete = 42, SoundboardSoundUpdate = 131, SoundboardSoundDelete = 132, StickerUpdate = 91, StickerDelete = 92;

    internal static void Map(RouteGroupBuilder guild)
    {
        guild.MapGet("/channels", ListChannels).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapPost("/channels", CreateChannel).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapPatch("/channels/{channelId:long}", PatchChannel).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapGet("/roles", ListRoles).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapPost("/roles", CreateRole).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapPatch("/roles/{roleId:long}", PatchRole).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapGet("/emojis", ListEmojis).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapPatch("/emojis/{emojiId:long}", PatchEmoji).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapDelete("/emojis/{emojiId:long}", DeleteEmoji).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapGet("/invites", ListInvites).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapPost("/invites", CreateInvite).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapDelete("/invites/{code}", DeleteInvite).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapGet("/soundboard-sounds", ListSounds).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapPatch("/soundboard-sounds/{soundId:long}", PatchSound).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapDelete("/soundboard-sounds/{soundId:long}", DeleteSound).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapGet("/stickers", ListStickers).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapPatch("/stickers/{stickerId:long}", PatchSticker).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapDelete("/stickers/{stickerId:long}", DeleteSticker).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
    }

    private static string Snow(long id) => AdminAccess.Id(id);

    private static string? Q(HttpContext http, string name) => http.Request.Query.TryGetValue(name, out var v) ? v.ToString() : null;

    private static string? Reason(HttpContext http)
    {
        if (!http.Request.Headers.TryGetValue("X-Audit-Log-Reason", out var header)) return null;
        var reason = Uri.UnescapeDataString(header.ToString());
        return reason.Length > 512 ? throw new AdminAccess.Invalid("Audit reason exceeds 512 characters") : reason;
    }

    private static async Task RequireGuild(SqlConnection db, long guildId, CancellationToken ct)
    {
        // Existence probe only: SELECT 1 WHERE id = @g, so Any() matches the scalar contract.
        if (!await EfAdminReads.Read(db, null, ctx => ctx.Guilds.AsNoTracking().AnyAsync(g => g.Id == guildId, ct)))
            throw new AdminAccess.NotFound(10004, "Unknown server");
    }

    private static async Task<T> Setting<T>(HttpContext http, SqlConnection db, string key, T fallback, SqlTransaction? tx = null)
    {
        var section = http.RequestServices.GetRequiredService<IConfiguration>().GetSection("Spacebar:" + key.Replace('_', ':'));
        if (section.Value != null) return section.Get<T>()!;
        var json = await EfAdminReads.Read(db, tx, ctx => ctx.ConfigEntries.AsNoTracking()
            .Where(c => c.Key == key).Select(c => c.Value).FirstOrDefaultAsync(http.RequestAborted));
        return json == null ? fallback : JsonSerializer.Deserialize<T>(json) ?? fallback;
    }

    private static async Task Audit(SqlConnection db, HttpContext http, long guildId, long? target, int action, string? reason, object? changes = null, SqlTransaction? tx = null, CancellationToken ct = default)
    {
        var id = http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next();
        await using var cmd = AccountSql.Command(db, """
            INSERT dbo.audit_logs (id, guild_id, target_id, user_id, action_type, changes, options, reason)
            VALUES (@id, @g, NULL, @u, @action, @changes, CASE WHEN @t IS NULL THEN NULL ELSE JSON_MODIFY('{}', '$._target', @t) END, @reason);
            """, tx, ("id", id), ("g", Snow(guildId)), ("t", target?.ToString(CultureInfo.InvariantCulture)), ("u", ClientCompatibility.UserId(http)),
            ("action", action), ("changes", JsonSerializer.Serialize(changes ?? Array.Empty<object>())), ("reason", reason));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task Publish(HttpContext http, SqlConnection db, long guildId, string name, object payload, CancellationToken ct)
    {
        // No ORDER BY in the original, and the ids are only fan-out targets, so the projection stays unordered.
        var members = await EfAdminReads.Read(db, null, ctx => ctx.Members.AsNoTracking()
            .Where(m => m.GuildId == guildId).Select(m => m.Id).ToListAsync(ct));
        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        foreach (var member in members) events.PublishToUser(member, name, payload);
    }

    private static async Task<Dictionary<long, (string Username, string? GlobalName, string? Discriminator, string? Avatar)>> Users(SqlConnection db, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var result = new Dictionary<long, (string, string?, string?, string?)>();
        if (ids.Count == 0) return result;
        var names = string.Join(',', ids.Select((_, i) => $"@u{i}"));
        await using var cmd = AccountSql.Command(db, $"SELECT id, username, JSON_VALUE(data, '$.global_name'), discriminator, avatar FROM dbo.users WHERE id IN ({names});",
            null, ids.Select((id, i) => ($"u{i}", (object?)id)).ToArray());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result[reader.GetInt64(0)] = (reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4));
        return result;
    }

    private static async Task<HashSet<string>> Features(SqlConnection db, long guildId, CancellationToken ct)
    {
        var features = await EfAdminReads.Read(db, null, ctx => ctx.Guilds.AsNoTracking()
            .Where(g => g.Id == guildId).Select(g => g.Features).FirstOrDefaultAsync(ct));
        return JsonSerializer.Deserialize<HashSet<string>>(features ?? "[]")!;
    }

    private static List<object> Diff(Dictionary<string, object?> before, Dictionary<string, object?> after, IEnumerable<string> keys)
    {
        var changes = new List<object>();
        foreach (var key in keys)
        {
            var old = before.GetValueOrDefault(key); var updated = after.GetValueOrDefault(key);
            if (!Equals(old?.ToString(), updated?.ToString())) changes.Add(new { key, old_value = old, new_value = updated });
        }
        return changes;
    }

    // =========================================================================
    // Channels
    // =========================================================================

    private const int ListLimit = 1000;
    private static readonly int[] ThreadTypes = [10, 11, 12];

    private static async Task<IResult> ListChannels(long guildId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await RequireGuild(db, guildId, ct);
        // Channels in the guild's channel_ordering first, unlisted ones after (position 100000), then by id.
        await using var cmd = AccountSql.Command(db, """
            SELECT TOP (@limit) c.id, c.name, c.topic, c.type, c.parent_id, c.nsfw, c.rate_limit_per_user,
                COALESCE(o.position, 100000) AS position
            FROM dbo.channels c LEFT JOIN dbo.guilds g ON g.id = c.guild_id
            OUTER APPLY (SELECT TOP (1) CONVERT(int, j.[key]) AS position FROM OPENJSON(g.channel_ordering) j WHERE TRY_CONVERT(bigint, j.value) = c.id) o
            WHERE c.guild_id = @g AND c.type NOT IN (10, 11, 12)
            ORDER BY position, c.id;
            """, null, ("g", guildId), ("limit", ListLimit + 1));
        var channels = new List<object>();
        var count = 0;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                count++;
                channels.Add(new
                {
                    id = Snow(reader.GetInt64(0)), name = reader.IsDBNull(1) ? null : reader.GetString(1), topic = reader.IsDBNull(2) ? null : reader.GetString(2),
                    type = reader.GetInt32(3), parent_id = reader.IsDBNull(4) ? null : Snow(reader.GetInt64(4)), nsfw = reader.GetBoolean(5),
                    rate_limit_per_user = reader.IsDBNull(6) ? 0 : reader.GetInt32(6)
                });
            }
        return Results.Json(new { channels, truncated = count > ListLimit });
        });

    private static async Task<IResult> CreateChannel(long guildId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        if (!body.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String) throw new AdminAccess.Invalid("name is required");
        var name = nameProp.GetString()!.Trim();
        int type = body.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.Number && typeProp.TryGetInt32(out var t) ? t : 0;
        await using var db = await database.OpenAsync(ct);
        await RequireGuild(db, guildId, ct);
        var maxName = await Setting(http, db, "limits_channel_maxName", 32);
        var maxTopic = await Setting(http, db, "limits_channel_maxTopic", 1024);
        if (name.Length < 1 || name.Length > maxName) throw new AdminAccess.Invalid($"Enter a channel name between 1 and {maxName} characters");
        var topic = body.TryGetProperty("topic", out var topicProp) && topicProp.ValueKind == JsonValueKind.String ? topicProp.GetString() : null;
        if (topic is { Length: > 0 } && topic.Length > maxTopic) throw new AdminAccess.Invalid($"Topic cannot exceed {maxTopic} characters");
        bool voice = type is 2 or 13; // GUILD_VOICE, GUILD_STAGE_VOICE
        if (!voice && (body.TryGetProperty("bitrate", out _) || body.TryGetProperty("user_limit", out _))) throw new AdminAccess.Invalid("Voice settings require a voice channel");
        if (type == 4 && body.TryGetProperty("parent_id", out _)) throw new AdminAccess.Invalid("A category cannot have a parent");
        var features = await Features(db, guildId, ct);
        if (type == 5 && !features.Contains("NEWS")) throw new AdminAccess.Invalid("Enable the server's NEWS feature to create announcement channels");
        if (type == 13 && !features.Contains("COMMUNITY")) throw new AdminAccess.Invalid("Enable Community to create stage channels");

        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var maxChannels = await Setting(http, db, "limits_guild_maxChannels", 65535, tx);
        await using (var count = AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.channels WITH (UPDLOCK, HOLDLOCK) WHERE guild_id = @g AND type NOT IN (10, 11, 12);", tx, ("g", guildId)))
            if (Convert.ToInt32(await count.ExecuteScalarAsync(ct)) >= maxChannels) throw new AdminAccess.Invalid($"Maximum number of guild channels reached ({maxChannels})");
        long? parent = null;
        if (body.TryGetProperty("parent_id", out var parentProp) && parentProp.ValueKind != JsonValueKind.Null)
        {
            parent = Id(parentProp, "parent_id");
            // Same category probe, bound to the serializable transaction so it sees uncommitted rows.
            if (!await EfAdminReads.Read(db, tx, ctx => ctx.Channels.AsNoTracking().AnyAsync(c => c.Id == parent.Value && c.GuildId == guildId && c.Type == 4, ct)))
                throw new AdminAccess.Invalid("Select a category in this server");
            var maxPerCategory = await Setting(http, db, "limits_guild_maxChannelsInCategory", 50, tx);
            await using (var inCategory = AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.channels WITH (UPDLOCK, HOLDLOCK) WHERE guild_id = @g AND parent_id = @c AND type NOT IN (10, 11, 12);", tx, ("g", guildId), ("c", parent.Value)))
                if (Convert.ToInt32(await inCategory.ExecuteScalarAsync(ct)) >= maxPerCategory) throw new AdminAccess.Invalid($"This category has reached its {maxPerCategory} channel limit");
        }

        // The same insert GuildChannels.InsertChannel performs, with the caller exempt from permission checks.
        long id = http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next();
        await using (var insert = AccountSql.Command(db, "INSERT dbo.channels (id, guild_id, type, created_at, nsfw, flags, permission_overwrites) VALUES (@c, @g, @t, SYSUTCDATETIME(), 0, 0, N'[]');", tx, ("c", id), ("g", guildId), ("t", type)))
            await insert.ExecuteNonQueryAsync(ct);
        var fields = new Dictionary<string, object?> { ["name"] = name };
        if (topic != null) fields["topic"] = topic;
        if (parent.HasValue) fields["parent_id"] = parent.Value;
        foreach (var (key, max) in new[] { ("bitrate", int.MaxValue), ("user_limit", int.MaxValue), ("rate_limit_per_user", 21600), ("nsfw", 1) })
        {
            if (!body.TryGetProperty(key, out var value)) continue;
            if (key == "nsfw") { if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new AdminAccess.Invalid("nsfw must be a boolean"); fields[key] = value.GetBoolean(); }
            else
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number) || number < 0 || number > max) throw new AdminAccess.Invalid($"Invalid {key}");
                fields[key] = number;
            }
        }
        // Same dynamic column set (only the fields the body supplied): one UPDATE, untouched columns stay untouched.
        await EfAdminReads.Update(db, tx, ctx => ctx.Channels.Where(c => c.Id == id && c.GuildId == guildId), s =>
        {
            foreach (var (key, value) in fields) AssignChannel(s, key, value);
        }, ct);
        // Append to the guild's channel ordering (or after the parent category).
        await using (var order = AccountSql.Command(db, "SELECT channel_ordering FROM dbo.guilds WITH (UPDLOCK) WHERE id = @g;", tx, ("g", guildId)))
        {
            var orderJson = (await order.ExecuteScalarAsync(ct) as string) ?? "[]";
            var list = JsonSerializer.Deserialize<List<string>>(orderJson) ?? [];
            int at = 0;
            if (parent.HasValue) { at = list.IndexOf(Snow(parent.Value)) + 1; if (at <= 0) at = 0; }
            list.Insert(Math.Min(at, list.Count), Snow(id));
            var ordering = JsonSerializer.Serialize(list);
            await EfAdminReads.Write(db, tx, ctx => ctx.Guilds.Where(g => g.Id == guildId)
                .ExecuteUpdateAsync(s => s.SetProperty(g => g.ChannelOrdering, ordering), ct));
        }
        await Audit(db, http, guildId, id, ChannelCreate, Reason(http), new[] { new { key = "name", new_value = name } }, tx, ct);
        await tx.CommitAsync(ct);

        var channel = await ReadChannel(db, id, ct) ?? throw new AdminAccess.NotFound(10003, "Unknown Channel");
        await Publish(http, db, guildId, "CHANNEL_CREATE", channel, ct);
        return Results.Json(channel, statusCode: 201);
        });

    private static void AssignChannel(EfAdminReads.Sets<Data.Entities.Channel> sets, string key, object? value)
    {
        switch (key)
        {
            case "name": sets.Set(c => c.Name, (string?)value); break;
            case "type": sets.Set(c => c.Type, (int)value!); break;
            case "topic": sets.Set(c => c.Topic, (string?)value); break;
            case "nsfw": sets.Set(c => c.Nsfw, value is true); break;
            case "bitrate": sets.Set(c => c.Bitrate, (int?)value); break;
            case "user_limit": sets.Set(c => c.UserLimit, (int?)value); break;
            case "rate_limit_per_user": sets.Set(c => c.RateLimitPerUser, (int?)value); break;
            case "parent_id": sets.Set(c => c.ParentId, (long?)value); break;
            case "default_auto_archive_duration": sets.Set(c => c.DefaultAutoArchiveDuration, (int?)value); break;
            case "video_quality_mode": sets.Set(c => c.VideoQualityMode, (int?)value); break;
            case "flags": sets.Set(c => c.Flags, (int)value!); break;
            default: throw new AdminAccess.Invalid($"Unknown field: {key}");
        }
    }

    // ChannelSelect projection: null rate_limit becomes 0, null permission_overwrites becomes [], ids stay snowflake strings.
    private static async Task<object?> ReadChannel(SqlConnection db, long id, CancellationToken ct)
    {
        var row = await EfAdminReads.Read(db, null, ctx => ctx.Channels.AsNoTracking()
            .Where(c => c.Id == id)
            .Select(c => new { c.Id, c.Name, c.Type, c.Topic, c.Nsfw, c.ParentId, c.RateLimitPerUser, c.Bitrate, c.UserLimit, c.PermissionOverwrites })
            .FirstOrDefaultAsync(ct));
        return row is null ? null : new
        {
            id = Snow(row.Id), name = row.Name, type = row.Type, topic = row.Topic, nsfw = row.Nsfw,
            parent_id = row.ParentId is long parent ? Snow(parent) : null, rate_limit_per_user = row.RateLimitPerUser ?? 0,
            bitrate = row.Bitrate, user_limit = row.UserLimit,
            permission_overwrites = row.PermissionOverwrites is null ? JsonSerializer.SerializeToElement(Array.Empty<object>()) : JsonSerializer.Deserialize<JsonElement>(row.PermissionOverwrites)
        };
    }


    private static long Id(JsonElement value, string field) =>
        value.ValueKind is JsonValueKind.Number or JsonValueKind.String && long.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id : throw new AdminAccess.Invalid($"{field} must be an id");

    private static async Task<IResult> PatchChannel(long guildId, long channelId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await RequireGuild(db, guildId, ct);
        var type = await EfAdminReads.Read(db, null, ctx => ctx.Channels.AsNoTracking()
            .Where(c => c.Id == channelId && c.GuildId == guildId).Select(c => (int?)c.Type).FirstOrDefaultAsync(ct))
            ?? throw new AdminAccess.NotFound(10003, "Unknown Channel");
        var fields = new Dictionary<string, object?>();
        var allowed = new[] { "name", "type", "topic", "nsfw", "bitrate", "user_limit", "rate_limit_per_user", "parent_id", "position", "permission_overwrites", "default_auto_archive_duration", "video_quality_mode", "flags" };
        foreach (var property in body.EnumerateObject())
        {
            if (!allowed.Contains(property.Name)) throw new AdminAccess.Invalid($"Unknown field: {property.Name}");
            var v = property.Value;
            switch (property.Name)
            {
                case "name":
                    if (v.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(v.GetString())) throw new AdminAccess.Invalid("Enter a channel name");
                    fields["name"] = v.GetString()!.Trim(); break;
                case "topic": fields["topic"] = v.ValueKind == JsonValueKind.Null ? null : v.GetString(); break;
                case "parent_id":
                    if (type == 4 && v.ValueKind != JsonValueKind.Null) throw new AdminAccess.Invalid("A category cannot have a parent");
                    if (v.ValueKind == JsonValueKind.Null) { fields["parent_id"] = null; break; }
                    var parent = Id(v, "parent_id");
                    if (!await EfAdminReads.Read(db, null, ctx => ctx.Channels.AsNoTracking().AnyAsync(c => c.Id == parent && c.GuildId == guildId && c.Type == 4, ct)))
                        throw new AdminAccess.NotFound(10003, "Unknown Channel");
                    fields["parent_id"] = parent; break;
                case "position": break;
                case "type":
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var newType)) throw new AdminAccess.Invalid("type must be a number");
                    if (newType != type && !(type is 0 or 5 && newType is 0 or 5)) throw new AdminAccess.Invalid("Channel type can't be changed except between text and announcement");
                    fields["type"] = type = newType; break;
                case "nsfw":
                    if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new AdminAccess.Invalid("nsfw must be a boolean");
                    fields["nsfw"] = v.GetBoolean(); break;
                case "permission_overwrites": throw new AdminAccess.Invalid("Permission overwrites are not editable here"); 
                default:
                    int max = property.Name is "rate_limit_per_user" or "default_auto_archive_duration" ? 21600 : property.Name == "video_quality_mode" ? 2 : int.MaxValue;
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var number) || number < 0 || number > max) throw new AdminAccess.Invalid($"Invalid {property.Name}");
                    fields[property.Name] = number; break;
            }
        }
        if (fields.Count == 0) throw new AdminAccess.Invalid("No fields to update");
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        // Same dynamic column set as the create path: one UPDATE, untouched columns stay untouched.
        await EfAdminReads.Update(db, tx, ctx => ctx.Channels.Where(c => c.Id == channelId && c.GuildId == guildId), s =>
        {
            foreach (var (key, value) in fields) AssignChannel(s, key, value);
        }, ct);
        await Audit(db, http, guildId, channelId, ChannelUpdate, Reason(http), fields.Select(p => (object)new { key = p.Key, new_value = p.Value }).ToList(), tx, ct);
        await tx.CommitAsync(ct);
        var channel = await ReadChannel(db, channelId, ct) ?? throw new AdminAccess.NotFound(10003, "Unknown Channel");
        await Publish(http, db, guildId, "CHANNEL_UPDATE", channel, ct);
        return Results.Json(channel);
        });

    // =========================================================================
    // Roles
    // =========================================================================

    // RoleSelect projection: ids become snowflake strings, colors/tags stay JSON elements, null tags stay null.
    private static async Task<List<object>> ReadRoles(SqlConnection db, long? guildId, long? roleId, CancellationToken ct)
    {
        var rows = await EfAdminReads.Read(db, null, ctx => ctx.Roles.AsNoTracking()
            .Where(r => guildId == null || r.GuildId == guildId).Where(r => roleId == null || r.Id == roleId)
            .OrderByDescending(r => r.Position)
            .Select(r => new { r.Id, r.GuildId, r.Name, r.Permissions, r.Color, r.Colors, r.Position, r.Hoist, r.Managed, r.Mentionable, r.Icon, r.UnicodeEmoji, r.Flags, r.Tags })
            .ToListAsync(ct));
        return rows.Select(r => (object)new
        {
            id = Snow(r.Id), guild_id = Snow(r.GuildId), name = r.Name, permissions = r.Permissions, color = r.Color,
            colors = JsonSerializer.Deserialize<JsonElement>(r.Colors), position = r.Position, hoist = r.Hoist, managed = r.Managed,
            mentionable = r.Mentionable, icon = r.Icon, unicode_emoji = r.UnicodeEmoji, flags = r.Flags,
            tags = r.Tags is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(r.Tags)
        }).ToList();
    }

    private static void AssignSound(EfAdminReads.Sets<Data.Entities.SoundboardSound> sets, string key, object? value)
    {
        switch (key)
        {
            case "name": sets.Set(s => s.Name, (string)value!); break;
            case "volume": sets.Set(s => s.Volume, value is double volume ? volume : Convert.ToDouble(value, CultureInfo.InvariantCulture)); break;
            case "emoji_id": sets.Set(s => s.EmojiId, (long?)value); break;
            case "emoji_name": sets.Set(s => s.EmojiName, (string?)value); break;
            default: throw new AdminAccess.Invalid($"Unknown field: {key}");
        }
    }

    private static void AssignSticker(EfAdminReads.Sets<Data.Entities.Sticker> sets, string key, object? value)
    {
        switch (key)
        {
            case "name": sets.Set(s => s.Name, (string)value!); break;
            case "description": sets.Set(s => s.Description, (string?)value); break;
            case "tags": sets.Set(s => s.Tags, (string?)value); break;
            default: throw new AdminAccess.Invalid($"Unknown field: {key}");
        }
    }

    private static void AssignRole(EfAdminReads.Sets<Data.Entities.Role> sets, string key, object? value)
    {
        switch (key)
        {
            case "name": sets.Set(r => r.Name, (string)value!); break;
            case "permissions": sets.Set(r => r.Permissions, (string)value!); break;
            case "color": sets.Set(r => r.Color, (int)value!); break;
            case "colors": sets.Set(r => r.Colors, (string)value!); break;
            case "hoist": sets.Set(r => r.Hoist, value is true); break;
            case "mentionable": sets.Set(r => r.Mentionable, value is true); break;
            case "unicode_emoji": sets.Set(r => r.UnicodeEmoji, (string?)value); break;
            default: throw new AdminAccess.Invalid($"Unknown field: {key}");
        }
    }

    private static async Task<IResult> ListRoles(long guildId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await RequireGuild(db, guildId, ct);
        var roles = await ReadRoles(db, guildId, null, ct);
        // Permissions.FLAGS: the same 54 permission bits GuildPerm (Guilds/ChannelAccess.cs) models.
        var names = new (int Bit, string Name)[]
        {
            (0, "CREATE_INSTANT_INVITE"), (1, "KICK_MEMBERS"), (2, "BAN_MEMBERS"), (3, "ADMINISTRATOR"), (4, "MANAGE_CHANNELS"), (5, "MANAGE_GUILD"), (6, "ADD_REACTIONS"),
            (7, "VIEW_AUDIT_LOG"), (8, "PRIORITY_SPEAKER"), (9, "STREAM"), (10, "VIEW_CHANNEL"), (11, "SEND_MESSAGES"), (12, "SEND_TTS_MESSAGES"), (13, "MANAGE_MESSAGES"),
            (14, "EMBED_LINKS"), (15, "ATTACH_FILES"), (16, "READ_MESSAGE_HISTORY"), (17, "MENTION_EVERYONE"), (18, "USE_EXTERNAL_EMOJIS"), (19, "VIEW_GUILD_INSIGHTS"),
            (20, "CONNECT"), (21, "SPEAK"), (22, "MUTE_MEMBERS"), (23, "DEAFEN_MEMBERS"), (24, "MOVE_MEMBERS"), (25, "USE_VAD"), (26, "CHANGE_NICKNAME"), (27, "MANAGE_NICKNAMES"),
            (28, "MANAGE_ROLES"), (29, "MANAGE_WEBHOOKS"), (30, "MANAGE_GUILD_EXPRESSIONS"), (31, "USE_APPLICATION_COMMANDS"), (32, "REQUEST_TO_SPEAK"), (33, "MANAGE_EVENTS"),
            (34, "MANAGE_THREADS"), (35, "CREATE_PUBLIC_THREADS"), (36, "CREATE_PRIVATE_THREADS"), (37, "USE_EXTERNAL_STICKERS"), (38, "SEND_MESSAGES_IN_THREADS"),
            (39, "USE_EMBEDDED_ACTIVITIES"), (40, "MODERATE_MEMBERS"), (41, "VIEW_CREATOR_MONETIZATION_ANALYTICS"), (42, "USE_SOUNDBOARD"), (43, "CREATE_GUILD_EXPRESSIONS"),
            (44, "CREATE_EVENTS"), (45, "USE_EXTERNAL_SOUNDS"), (46, "SEND_VOICE_MESSAGES"), (47, "SEND_POLLS"), (48, "USE_EXTERNAL_APPS"), (49, "PIN_MESSAGES"),
            (50, "BYPASS_SLOWMODE"), (51, "SUMMON_FIRST_YEEKS"), (52, "SEND_BIRTHDAY"), (53, "VIEW_MONETIZATION_ANALYTICS")
        };
        var permissions = names.Select(n => new { name = n.Name, value = (1UL << n.Bit).ToString(CultureInfo.InvariantCulture) });
        return Results.Json(new { roles, permissions });
        });

    // discord-oss ALL_PERMISSIONS covers bits 0..52 only (src/util/util/Permissions.ts:50-94).
    private const ulong AllowedPermissions = (1UL << 53) - 1;

    private static async Task<IResult> CreateRole(long guildId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        if (!body.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(nameProp.GetString()))
            throw new AdminAccess.Invalid("Enter a role name");
        var name = nameProp.GetString()!.Trim();
        var permissionsText = body.TryGetProperty("permissions", out var p) ? p.ToString() : "0";
        if (!ulong.TryParse(permissionsText, NumberStyles.None, CultureInfo.InvariantCulture, out var permissions) || (permissions & ~AllowedPermissions) != 0)
            throw new AdminAccess.Invalid("Permissions contain unsupported flags");
        var color = body.TryGetProperty("color", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var colorValue) ? colorValue : 0;
        await using var db = await database.OpenAsync(ct);
        await RequireGuild(db, guildId, ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var maxRoles = await Setting(http, db, "limits_guild_maxRoles", 1000, tx);
        await using (var count = AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.roles WITH (UPDLOCK, HOLDLOCK) WHERE guild_id = @g;", tx, ("g", guildId)))
            if (Convert.ToInt32(await count.ExecuteScalarAsync(ct)) >= maxRoles) throw new AdminAccess.Invalid($"Maximum number of guild roles reached ({maxRoles})");
        long id = http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next();
        // Same shift: every role except the @everyone role (id = guild id) moves up one position.
        await EfAdminReads.Write(db, tx, ctx => ctx.Roles.Where(r => r.GuildId == guildId && r.Id != guildId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Position, r => r.Position + 1), ct));
        // Unset nullable columns (icon/unicode_emoji/tags) reach the DB as NULL exactly like the omitted SQL columns.
        await EfAdminReads.Write(db, tx, ctx =>
        {
            ctx.Roles.Add(new Data.Entities.Role
            {
                Id = id, GuildId = guildId, Name = name, Permissions = permissions.ToString(CultureInfo.InvariantCulture),
                Color = color, Colors = JsonSerializer.Serialize(new { primary_color = color }), Position = 1,
                Hoist = body.TryGetProperty("hoist", out var h) && h.ValueKind == JsonValueKind.True, Managed = false,
                Mentionable = body.TryGetProperty("mentionable", out var m) && m.ValueKind == JsonValueKind.True, Flags = 0
            });
            return ctx.SaveChangesAsync(ct);
        });
        await Audit(db, http, guildId, id, RoleCreate, Reason(http), new[] { new { key = "name", new_value = name }, new { key = "permissions", new_value = permissions.ToString(CultureInfo.InvariantCulture) } }, tx, ct);
        await tx.CommitAsync(ct);
        var role = (await ReadRoles(db, null, id, ct)).Single();
        await Publish(http, db, guildId, "GUILD_ROLE_CREATE", new { guild_id = Snow(guildId), role }, ct);
        return Results.Json(role, statusCode: 201);
        });

    private static async Task<IResult> PatchRole(long guildId, long roleId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await RequireGuild(db, guildId, ct);
        var probed = await EfAdminReads.Read(db, null, ctx => ctx.Roles.AsNoTracking()
            .Where(r => r.Id == roleId && r.GuildId == guildId).Select(r => new { r.Managed, r.Color, r.Colors }).FirstOrDefaultAsync(ct))
            ?? throw new AdminAccess.NotFound(10011, "Unknown Role");
        bool managed = probed.Managed; int colorBefore = probed.Color;
        if (managed) throw new AdminAccess.Invalid("Integration-managed roles must be changed through their integration");
        var before = new Dictionary<string, object?> { ["name"] = null, ["color"] = colorBefore };
        var fields = new Dictionary<string, object?>();
        var allowed = new[] { "name", "permissions", "color", "colors", "hoist", "mentionable", "unicode_emoji", "icon" };
        foreach (var property in body.EnumerateObject())
        {
            if (!allowed.Contains(property.Name)) throw new AdminAccess.Invalid($"Unknown field: {property.Name}");
            var v = property.Value;
            switch (property.Name)
            {
                case "name":
                    if (v.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(v.GetString())) throw new AdminAccess.Invalid("Enter a role name");
                    fields["name"] = v.GetString()!.Trim(); break;
                case "permissions":
                    if (!ulong.TryParse(v.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var permissions) || (permissions & ~AllowedPermissions) != 0)
                        throw new AdminAccess.Invalid("Permissions contain unsupported flags");
                    fields["permissions"] = permissions.ToString(CultureInfo.InvariantCulture); break;
                case "color":
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var color) || color < 0 || color > 0xffffff) throw new AdminAccess.Invalid("Invalid color");
                    fields["color"] = color;
                    fields["colors"] = JsonSerializer.Serialize(new { primary_color = color }); break;
                case "colors":
                    if (v.ValueKind != JsonValueKind.Object) throw new AdminAccess.Invalid("colors must be an object");
                    fields["colors"] = v.GetRawText(); break;
                case "hoist": case "mentionable":
                    if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new AdminAccess.Invalid($"{property.Name} must be a boolean");
                    fields[property.Name] = v.GetBoolean(); break;
                case "unicode_emoji": fields["unicode_emoji"] = v.ValueKind == JsonValueKind.Null ? null : v.GetString(); break;
                case "icon": throw new AdminAccess.Invalid("Role icons are not editable here");
            }
        }
        if (fields.Count == 0) throw new AdminAccess.Invalid("No fields to update");
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        // Same dynamic column set (only the fields the body supplied): one UPDATE, untouched columns stay untouched.
        await EfAdminReads.Update(db, tx, ctx => ctx.Roles.Where(r => r.Id == roleId && r.GuildId == guildId), s =>
        {
            foreach (var (key, value) in fields) AssignRole(s, key, value);
        }, ct);
        await Audit(db, http, guildId, roleId, RoleUpdate, Reason(http), fields.Select(p => (object)new { key = p.Key, new_value = p.Key == "color" ? p.Value : p.Value?.ToString() }).ToList(), tx, ct);
        await tx.CommitAsync(ct);
        var role = (await ReadRoles(db, null, roleId, ct)).Single();
        await Publish(http, db, guildId, "GUILD_ROLE_UPDATE", new { guild_id = Snow(guildId), role }, ct);
        return Results.Json(role);
        });

    // =========================================================================
    // Emojis
    // =========================================================================

    // JSON_VALUE(users.data) keeps this list raw.
    private const string EmojiSelect = "SELECT e.id, e.name, e.animated, e.available, e.managed, e.user_id, u.username, JSON_VALUE(u.data, '$.global_name') FROM dbo.emojis e LEFT JOIN dbo.users u ON u.id = e.user_id";

    private static async Task<IResult> ListEmojis(long guildId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await RequireGuild(db, guildId, ct);
        var emojis = new List<object>(); var count = 0;
        await using (var cmd = AccountSql.Command(db, EmojiSelect + " WHERE e.guild_id = @g ORDER BY e.id;", null, ("g", guildId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (count <= ListLimit && await reader.ReadAsync(ct))
            {
                count++;
                if (count > ListLimit) break;
                emojis.Add(new
                {
                    id = Snow(reader.GetInt64(0)), name = reader.GetString(1), animated = reader.GetBoolean(2), available = reader.IsDBNull(3) ? true : reader.GetBoolean(3),
                    managed = reader.GetBoolean(4),
                    uploader = reader.IsDBNull(5) ? null : new { id = Snow(reader.GetInt64(5)), username = reader.IsDBNull(6) ? null : reader.GetString(6), global_name = reader.IsDBNull(7) ? null : reader.GetString(7) }
                });
            }
        return Results.Json(new { truncated = count > ListLimit, emojis });
        });

    private static async Task<IResult> PatchEmoji(long guildId, long emojiId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        if (!body.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String) throw new AdminAccess.Invalid("name is required");
        var name = nameProp.GetString()!.Trim();
        await using var db = await database.OpenAsync(ct);
        await RequireGuild(db, guildId, ct);
        var probed = await EfAdminReads.Read(db, null, ctx => ctx.Emojis.AsNoTracking()
            .Where(e => e.Id == emojiId && e.GuildId == guildId).Select(e => new { e.Name, e.Managed }).FirstOrDefaultAsync(ct))
            ?? throw new AdminAccess.NotFound(10014, "This server has no emoji with that ID");
        if (probed.Managed) throw new AdminAccess.Invalid("This emoji belongs to an integration, so change it there");
        var before = probed.Name;
        if (name.Length is < 1 or > 32 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')) throw new AdminAccess.Invalid("Invalid emoji name");
        await EfAdminReads.Write(db, null, ctx => ctx.Emojis.Where(e => e.Id == emojiId && e.GuildId == guildId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Name, name), ct));
        if (before != name) await Audit(db, http, guildId, emojiId, EmojiUpdate, Reason(http), new[] { new { key = "name", old_value = before, new_value = name } }, ct: ct);
        await PublishEmojis(http, db, guildId, ct);
        return Results.Json(new { id = Snow(emojiId), name });
        });

    private static async Task<IResult> DeleteEmoji(long guildId, long emojiId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await RequireGuild(db, guildId, ct);
        var probed = await EfAdminReads.Read(db, null, ctx => ctx.Emojis.AsNoTracking()
            .Where(e => e.Id == emojiId && e.GuildId == guildId).Select(e => new { e.Name, e.Managed }).FirstOrDefaultAsync(ct))
            ?? throw new AdminAccess.NotFound(10014, "This server has no emoji with that ID");
        if (probed.Managed) throw new AdminAccess.Invalid("This emoji belongs to an integration, so change it there");
        var name = probed.Name;
        await EfAdminReads.Write(db, null, ctx => ctx.Emojis.Where(e => e.Id == emojiId && e.GuildId == guildId).ExecuteDeleteAsync(ct));
        await Audit(db, http, guildId, emojiId, EmojiDelete, Reason(http), new[] { new { key = "name", old_value = name } }, ct: ct);
        // deleteFile('/emojis/{id}'): the same MediaStore path Community/Expressions.cs deletes from.
        new MediaStore(http.RequestServices.GetRequiredService<IConfiguration>(), http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath).Delete("emojis/" + Snow(emojiId));
        await PublishEmojis(http, db, guildId, ct);
        return Results.NoContent();
        });

    private static async Task PublishEmojis(HttpContext http, SqlConnection db, long guildId, CancellationToken ct)
    {
        var rows = await EfAdminReads.Read(db, null, ctx => ctx.Emojis.AsNoTracking()
            .Where(e => e.GuildId == guildId).OrderBy(e => e.Id)
            .Select(e => new { e.Id, e.Name, e.Animated, e.Available, e.Managed, e.RequireColons, e.Roles })
            .ToListAsync(ct));
        var emojis = rows.Select(e => new
        {
            id = Snow(e.Id), name = e.Name, animated = e.Animated, available = e.Available, managed = e.Managed,
            require_colons = e.RequireColons, roles = JsonSerializer.Deserialize<JsonElement>(e.Roles)
        }).ToList();
        await Publish(http, db, guildId, "GUILD_EMOJIS_UPDATE", new { guild_id = Snow(guildId), emojis }, ct);
    }

    // =========================================================================
    // Invites
    // =========================================================================

    private static readonly int[] InviteChannelTypes = [0, 2, 5, 13, 15];

    private const string InviteColumns = "i.code, i.channel_id, c.name, c.type, i.inviter_id, i.uses, i.max_uses, i.max_age, i.temporary, i.vanity_url, i.created_at, i.expires_at";
    private const string InviteFrom = "FROM dbo.invites i LEFT JOIN dbo.channels c ON c.id = i.channel_id";

    // One invite row, kept typed so the cursor (created_at ms + code) and the inviter lookup stay plain.
    private sealed record InviteRow(string Code, long ChannelId, string? ChannelName, int ChannelType, long? InviterId, int Uses, int MaxUses, int MaxAge,
        bool Temporary, bool Vanity, DateTime CreatedAt, DateTime? ExpiresAt)
    {
        internal bool Expired => (ExpiresAt.HasValue && ExpiresAt.Value <= DateTime.UtcNow) || (MaxUses != 0 && Uses >= MaxUses);
    }

    private static InviteRow ReadInvite(SqlDataReader r) => new(r.GetString(0), r.GetInt64(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt32(3),
        r.IsDBNull(4) ? null : r.GetInt64(4), r.GetInt32(5), r.GetInt32(6), r.GetInt32(7), r.GetBoolean(8), !r.IsDBNull(9) && r.GetBoolean(9),
        DateTime.SpecifyKind(r.GetDateTime(10), DateTimeKind.Utc), r.IsDBNull(11) ? null : DateTime.SpecifyKind(r.GetDateTime(11), DateTimeKind.Utc));

    private static object DescribeInvite(InviteRow invite, Dictionary<long, (string Username, string? GlobalName, string? Discriminator, string? Avatar)> inviters) => new
    {
        invite.Code,
        channel = new { id = Snow(invite.ChannelId), name = invite.ChannelName, type = invite.ChannelType },
        inviter = invite.InviterId.HasValue && inviters.TryGetValue(invite.InviterId.Value, out var inviter)
            ? new { id = Snow(invite.InviterId.Value), username = (string?)inviter.Username, global_name = inviter.GlobalName, avatar = inviter.Avatar, discriminator = inviter.Discriminator }
            : invite.InviterId.HasValue ? (object)new { id = Snow(invite.InviterId.Value) } : null,
        uses = invite.Uses, max_uses = invite.MaxUses, max_age = invite.MaxAge, temporary = invite.Temporary,
        vanity = invite.Vanity, created_at = invite.CreatedAt, expires_at = invite.ExpiresAt, expired = invite.Expired
    };

    private static string InviteCursor(InviteRow invite) => new DateTimeOffset(invite.CreatedAt, TimeSpan.Zero).ToUnixTimeMilliseconds() + "." + invite.Code;

    private static async Task<IResult> ListInvites(long guildId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        var limit = AdminAccess.CursorLimit(Q(http, "limit"), 50, 100);
        var after = Q(http, "after");
        long afterMs = 0; string? afterCode = null;
        if (!string.IsNullOrEmpty(after))
        {
            var match = System.Text.RegularExpressions.Regex.Match(after, @"^(\d{1,15})\.([A-Za-z0-9-]{1,64})$");
            if (!match.Success) throw new AdminAccess.Invalid("after must be the next value of a previous page");
            afterMs = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture); afterCode = match.Groups[2].Value;
        }
        await using var db = await database.OpenAsync(ct);
        await RequireGuild(db, guildId, ct);
        var where = "i.guild_id = @g"; var parameters = new List<(string, object?)> { ("g", guildId), ("limit", limit + 1) };
        if (afterCode != null)
        {
            where += " AND (i.created_at < @at OR (i.created_at = @at AND i.code < @code))";
            parameters.Add(("at", DateTimeOffset.FromUnixTimeMilliseconds(afterMs).UtcDateTime)); parameters.Add(("code", afterCode));
        }
        var rows = new List<InviteRow>();
        await using (var cmd = AccountSql.Command(db, "SELECT TOP (@limit) " + InviteColumns + " " + InviteFrom + " WHERE " + where + " ORDER BY i.created_at DESC, i.code DESC;", null, parameters.ToArray()))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) rows.Add(ReadInvite(reader));
        var more = rows.Count > limit;
        var page = more ? rows.Take(limit).ToList() : rows;
        var inviters = await Users(db, page.Where(i => i.InviterId.HasValue).Select(i => i.InviterId!.Value).Distinct().ToArray(), ct);
        var total = await EfAdminReads.Read(db, null, ctx => ctx.Invites.AsNoTracking().LongCountAsync(i => i.GuildId == guildId, ct));
        return Results.Json(new { total, next = more && page.Count > 0 ? InviteCursor(page[^1]) : null, invites = page.Select(i => DescribeInvite(i, inviters)).ToList() });
        });

    private static async Task<IResult> CreateInvite(long guildId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        if (!body.TryGetProperty("channel_id", out var channelProp)) throw new AdminAccess.Invalid("channel_id is required");
        var channelId = Id(channelProp, "channel_id");
        int maxAge = body.TryGetProperty("max_age", out var age) && age.ValueKind == JsonValueKind.Number && age.TryGetInt32(out var a) ? a : 604800;
        int maxUses = body.TryGetProperty("max_uses", out var uses) && uses.ValueKind == JsonValueKind.Number && uses.TryGetInt32(out var u) ? u : 0;
        bool temporary = body.TryGetProperty("temporary", out var temp) && temp.ValueKind == JsonValueKind.True;
        await using var db = await database.OpenAsync(ct);
        await RequireGuild(db, guildId, ct);
        var type = await EfAdminReads.Read(db, null, ctx => ctx.Channels.AsNoTracking()
            .Where(c => c.Id == channelId && c.GuildId == guildId).Select(c => (int?)c.Type).FirstOrDefaultAsync(ct))
            ?? throw new AdminAccess.Invalid("That channel isn't in this server");
        if (!InviteChannelTypes.Contains(type)) throw new AdminAccess.Invalid("Invites can only point at text, voice, announcement, stage or forum channels");

        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        string code;
        do { code = RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", 8); }
        while (await AccountSql.Command(db, "SELECT 1 FROM dbo.invites WITH (UPDLOCK, HOLDLOCK) WHERE code = @code;", tx, ("code", code)).ExecuteScalarAsync(ct) is not null);
        await using (var insert = AccountSql.Command(db, """
            INSERT dbo.invites (code, temporary, uses, max_uses, max_age, created_at, expires_at, guild_id, channel_id, inviter_id, flags, role_ids)
            VALUES (@code, @temp, 0, @max, @age, SYSUTCDATETIME(), CASE WHEN @age = 0 THEN NULL ELSE DATEADD(second, @age, SYSUTCDATETIME()) END, @g, @c, @u, 0, N'[]');
            """, tx, ("code", code), ("temp", temporary), ("max", maxUses), ("age", maxAge), ("g", guildId), ("c", channelId), ("u", ClientCompatibility.UserId(http))))
            await insert.ExecuteNonQueryAsync(ct);
        await Audit(db, http, guildId, null, InviteCreate, Reason(http), new[] { new { key = "code", new_value = code }, new { key = "channel_id", new_value = Snow(channelId) } }, tx, ct);
        await tx.CommitAsync(ct);
        await Publish(http, db, guildId, "INVITE_CREATE", new { code, channel_id = Snow(channelId), guild_id = Snow(guildId) }, ct);

        InviteRow created;
        await using (var row = AccountSql.Command(db, "SELECT TOP (1) " + InviteColumns + " " + InviteFrom + " WHERE i.code = @code;", null, ("code", code)))
        await using (var reader = await row.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            created = ReadInvite(reader);
        }
        return Results.Json(DescribeInvite(created, await Users(db, created.InviterId.HasValue ? [created.InviterId.Value] : [], ct)), statusCode: 201);
        });

    private static async Task<IResult> DeleteInvite(long guildId, string code, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await RequireGuild(db, guildId, ct);
        var probed = await EfAdminReads.Read(db, null, ctx => ctx.Invites.AsNoTracking()
            .Where(i => i.Code == code && i.GuildId == guildId).Select(i => new { i.ChannelId, i.VanityUrl }).FirstOrDefaultAsync(ct))
            ?? throw new AdminAccess.NotFound(10006, "This server has no invite with that code");
        var channelId = probed.ChannelId ?? throw new AdminAccess.NotFound(10006, "This server has no invite with that code");
        if (probed.VanityUrl == true) throw new AdminAccess.Invalid("The vanity link belongs to the server's settings, so its owner changes it there");
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await EfAdminReads.Write(db, tx, ctx => ctx.Invites.Where(i => i.Code == code && i.GuildId == guildId).ExecuteDeleteAsync(ct));
        await Audit(db, http, guildId, null, InviteDelete, Reason(http), new[] { new { key = "code", old_value = code }, new { key = "channel_id", old_value = Snow(channelId) } }, tx, ct);
        await tx.CommitAsync(ct);
        await Publish(http, db, guildId, "INVITE_DELETE", new { channel_id = Snow(channelId), guild_id = Snow(guildId), code }, ct);
        return Results.NoContent();
        });

    // =========================================================================
    // Soundboard sounds
    // =========================================================================

    private const string SoundSelect = "SELECT s.id, s.name, s.volume, s.emoji_id, s.emoji_name, s.available, s.user_id, u.username, JSON_VALUE(u.data, '$.global_name') FROM dbo.soundboard_sounds s LEFT JOIN dbo.users u ON u.id = s.user_id";

    private static object ProjectSound(SqlDataReader reader) => new
    {
        id = Snow(reader.GetInt64(0)), name = reader.GetString(1), volume = reader.GetDouble(2), emoji_id = reader.IsDBNull(3) ? null : Snow(reader.GetInt64(3)),
        emoji_name = reader.IsDBNull(4) ? null : reader.GetString(4), available = reader.IsDBNull(5) ? true : reader.GetBoolean(5),
        url = $"/soundboard-sounds/{Snow(reader.GetInt64(0))}",
        uploader = reader.IsDBNull(6) ? null : new { id = Snow(reader.GetInt64(6)), username = reader.IsDBNull(7) ? null : reader.GetString(7), global_name = reader.IsDBNull(8) ? null : reader.GetString(8) }
    };

    private static async Task<IResult> ListSounds(long guildId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await RequireGuild(db, guildId, ct);
        var sounds = new List<object>(); var count = 0;
        await using (var cmd = AccountSql.Command(db, SoundSelect + " WHERE s.guild_id = @g ORDER BY s.id;", null, ("g", guildId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (count <= ListLimit && await reader.ReadAsync(ct))
            {
                count++;
                if (count > ListLimit) break;
                sounds.Add(ProjectSound(reader));
            }
        return Results.Json(new { truncated = count > ListLimit, sounds });
        });

    private static async Task<IResult> PatchSound(long guildId, long soundId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await RequireGuild(db, guildId, ct);
        var probed = await EfAdminReads.Read(db, null, ctx => ctx.SoundboardSounds.AsNoTracking()
            .Where(s => s.Id == soundId && s.GuildId == guildId).Select(s => new { s.Name, s.Volume, s.EmojiId, s.EmojiName }).FirstOrDefaultAsync(ct))
            ?? throw new AdminAccess.NotFound(0, "This server has no sound with that ID");
        var before = new Dictionary<string, object?> { ["name"] = probed.Name, ["volume"] = probed.Volume, ["emoji_id"] = probed.EmojiId is long emoji ? Snow(emoji) : null, ["emoji_name"] = probed.EmojiName };
        var fields = new Dictionary<string, object?>();
        foreach (var property in body.EnumerateObject())
        {
            var v = property.Value;
            switch (property.Name)
            {
                case "name":
                    if (v.ValueKind != JsonValueKind.String || v.GetString()!.Trim().Length < 2) throw new AdminAccess.Invalid("Sound names need at least two characters");
                    fields["name"] = v.GetString()!.Trim(); break;
                case "volume":
                    if (v.ValueKind == JsonValueKind.Null) fields["volume"] = 1;
                    else if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var volume) && volume is >= 0 and <= 1) fields["volume"] = volume;
                    else throw new AdminAccess.Invalid("volume must be between 0 and 1");
                    break;
                case "emoji_id": case "emoji_name":
                    if (!fields.ContainsKey("emoji_id") && !fields.ContainsKey("emoji_name"))
                    {
                        var emojiId = body.TryGetProperty("emoji_id", out var eid) && eid.ValueKind == JsonValueKind.String && long.TryParse(eid.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : (long?)null;
                        fields["emoji_id"] = emojiId;
                        fields["emoji_name"] = emojiId.HasValue ? null : body.TryGetProperty("emoji_name", out var en) && en.ValueKind == JsonValueKind.String ? en.GetString()!.Trim() is { Length: > 0 } name ? name : null : before["emoji_name"];
                    }
                    break;
                default: throw new AdminAccess.Invalid($"Unknown field: {property.Name}");
            }
        }
        if (fields.Count == 0) throw new AdminAccess.Invalid("No fields to update");
        var after = new Dictionary<string, object?>(before);
        foreach (var f in fields) after[f.Key] = f.Value;
        // Same dynamic column set (name/volume/emoji): one UPDATE, untouched columns stay untouched.
        await EfAdminReads.Update(db, null, ctx => ctx.SoundboardSounds.Where(s => s.Id == soundId && s.GuildId == guildId), s =>
        {
            foreach (var (key, value) in fields) AssignSound(s, key, value);
        }, ct);
        var changes = Diff(before, after, ["name", "volume", "emoji_id", "emoji_name"]);
        if (changes.Count > 0) await Audit(db, http, guildId, soundId, SoundboardSoundUpdate, Reason(http), changes, ct: ct);
        await Publish(http, db, guildId, "GUILD_SOUNDBOARD_SOUND_UPDATE", new { guild_id = Snow(guildId), sound_id = Snow(soundId), name = after["name"], volume = after["volume"], emoji_id = after["emoji_id"], emoji_name = after["emoji_name"] }, ct);
        return Results.Json(new { id = Snow(soundId), name = after["name"], volume = after["volume"], emoji_id = after["emoji_id"], emoji_name = after["emoji_name"] });
        });

    private static async Task<IResult> DeleteSound(long guildId, long soundId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await RequireGuild(db, guildId, ct);
        var probed = await EfAdminReads.Read(db, null, ctx => ctx.SoundboardSounds.AsNoTracking()
            .Where(s => s.Id == soundId && s.GuildId == guildId).Select(s => new { s.Name, s.Volume, s.EmojiId, s.EmojiName }).FirstOrDefaultAsync(ct))
            ?? throw new AdminAccess.NotFound(0, "This server has no sound with that ID");
        Dictionary<string, object?> before = new() { ["name"] = probed.Name, ["volume"] = probed.Volume, ["emoji_id"] = probed.EmojiId is long emoji ? Snow(emoji) : null, ["emoji_name"] = probed.EmojiName };
        await EfAdminReads.Write(db, null, ctx => ctx.SoundboardSounds.Where(s => s.Id == soundId && s.GuildId == guildId).ExecuteDeleteAsync(ct));
        await Audit(db, http, guildId, soundId, SoundboardSoundDelete, Reason(http), before.Select(p => (object)new { key = p.Key, old_value = p.Value }).ToList(), ct: ct);
        new MediaStore(http.RequestServices.GetRequiredService<IConfiguration>(), http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath).Delete("soundboard-sounds/" + Snow(soundId));
        await Publish(http, db, guildId, "GUILD_SOUNDBOARD_SOUND_DELETE", new { guild_id = Snow(guildId), sound_id = Snow(soundId) }, ct);
        return Results.NoContent();
        });

    // =========================================================================
    // Stickers
    // =========================================================================

    private const string StickerSelect = "SELECT s.id, s.name, s.description, s.tags, s.format_type, s.available, s.user_id, u.username, JSON_VALUE(u.data, '$.global_name') FROM dbo.stickers s LEFT JOIN dbo.users u ON u.id = s.user_id";

    private static async Task<IResult> ListStickers(long guildId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await RequireGuild(db, guildId, ct);
        var stickers = new List<object>(); var count = 0;
        await using (var cmd = AccountSql.Command(db, StickerSelect + " WHERE s.guild_id = @g ORDER BY s.id;", null, ("g", guildId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (count <= ListLimit && await reader.ReadAsync(ct))
            {
                count++;
                if (count > ListLimit) break;
                stickers.Add(new
                {
                    id = Snow(reader.GetInt64(0)), name = reader.GetString(1), description = reader.IsDBNull(2) ? null : reader.GetString(2), tags = reader.IsDBNull(3) ? "" : reader.GetString(3),
                    format_type = reader.GetInt32(4), available = reader.IsDBNull(5) ? true : reader.GetBoolean(5),
                    url = $"/stickers/{Snow(reader.GetInt64(0))}.{(reader.GetInt32(4) == 4 ? "gif" : "png")}",
                    uploader = reader.IsDBNull(6) ? null : new { id = Snow(reader.GetInt64(6)), username = reader.IsDBNull(7) ? null : reader.GetString(7), global_name = reader.IsDBNull(8) ? null : reader.GetString(8) }
                });
            }
        return Results.Json(new { truncated = count > ListLimit, stickers });
        });

    private static async Task<IResult> PatchSticker(long guildId, long stickerId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await RequireGuild(db, guildId, ct);
        var probed = await EfAdminReads.Read(db, null, ctx => ctx.Stickers.AsNoTracking()
            .Where(s => s.Id == stickerId && s.GuildId == guildId).Select(s => new { s.Name, s.Description, s.Tags }).FirstOrDefaultAsync(ct))
            ?? throw new AdminAccess.NotFound(10060, "This server has no sticker with that ID");
        Dictionary<string, object?> before = new() { ["name"] = probed.Name, ["description"] = probed.Description, ["tags"] = probed.Tags ?? "" };
        var fields = new Dictionary<string, object?>();
        foreach (var property in body.EnumerateObject())
        {
            var v = property.Value;
            switch (property.Name)
            {
                case "name":
                    if (v.ValueKind != JsonValueKind.String || v.GetString()!.Trim().Length < 2) throw new AdminAccess.Invalid("Sticker names need at least two characters");
                    fields["name"] = v.GetString()!.Trim(); break;
                case "description": fields["description"] = v.ValueKind == JsonValueKind.Null ? null : v.GetString()!.Trim() is { Length: > 0 } d ? d : null; break;
                case "tags":
                    if (v.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(v.GetString())) throw new AdminAccess.Invalid("Give the sticker at least one tag");
                    fields["tags"] = v.GetString()!.Trim(); break;
                default: throw new AdminAccess.Invalid($"Unknown field: {property.Name}");
            }
        }
        if (fields.Count == 0) throw new AdminAccess.Invalid("No fields to update");
        var after = new Dictionary<string, object?>(before);
        foreach (var f in fields) after[f.Key] = f.Value;
        // Same dynamic column set (name/description/tags): one UPDATE, untouched columns stay untouched.
        await EfAdminReads.Update(db, null, ctx => ctx.Stickers.Where(s => s.Id == stickerId && s.GuildId == guildId), s =>
        {
            foreach (var (key, value) in fields) AssignSticker(s, key, value);
        }, ct);
        var changes = Diff(before, after, ["name", "description", "tags"]);
        if (changes.Count > 0) await Audit(db, http, guildId, stickerId, StickerUpdate, Reason(http), changes, ct: ct);
        await PublishStickers(http, db, guildId, ct);
        return Results.Json(new { id = Snow(stickerId), name = after["name"], description = after["description"], tags = after["tags"] });
        });

    private static async Task<IResult> DeleteSticker(long guildId, long stickerId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await RequireGuild(db, guildId, ct);
        var probed = await EfAdminReads.Read(db, null, ctx => ctx.Stickers.AsNoTracking()
            .Where(s => s.Id == stickerId && s.GuildId == guildId).Select(s => new { s.Name, s.Description, s.Tags }).FirstOrDefaultAsync(ct))
            ?? throw new AdminAccess.NotFound(10060, "This server has no sticker with that ID");
        Dictionary<string, object?> before = new() { ["name"] = probed.Name, ["description"] = probed.Description, ["tags"] = probed.Tags ?? "" };
        await EfAdminReads.Write(db, null, ctx => ctx.Stickers.Where(s => s.Id == stickerId && s.GuildId == guildId).ExecuteDeleteAsync(ct));
        await Audit(db, http, guildId, stickerId, StickerDelete, Reason(http), before.Select(p => (object)new { key = p.Key, old_value = p.Value }).ToList(), ct: ct);
        new MediaStore(http.RequestServices.GetRequiredService<IConfiguration>(), http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath).Delete("stickers/" + Snow(stickerId));
        await PublishStickers(http, db, guildId, ct);
        return Results.NoContent();
        });

    private static async Task PublishStickers(HttpContext http, SqlConnection db, long guildId, CancellationToken ct)
    {
        var stickers = new List<object>();
        await using (var cmd = AccountSql.Command(db, StickerSelect + " WHERE s.guild_id = @g ORDER BY s.id;", null, ("g", guildId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                stickers.Add(new
                {
                    id = Snow(reader.GetInt64(0)), name = reader.GetString(1), description = reader.IsDBNull(2) ? null : reader.GetString(2), tags = reader.IsDBNull(3) ? "" : reader.GetString(3),
                    format_type = reader.GetInt32(4), available = reader.IsDBNull(5) ? true : reader.GetBoolean(5)
                });
        await Publish(http, db, guildId, "GUILD_STICKERS_UPDATE", new { guild_id = Snow(guildId), stickers }, ct);
    }
}