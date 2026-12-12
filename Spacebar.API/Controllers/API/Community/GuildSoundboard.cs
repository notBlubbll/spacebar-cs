// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord-OSS soundboard: per-guild custom sounds and the static default list.
// Ported from discord-oss src/api/routes/guilds/#guild_id/soundboard-sounds.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class CommunityEndpoints
{
    private const int MaxSoundsPerGuild = 48, MaxSoundBytes = 512 * 1024;
    // Permissions.FLAGS bits PlaySound needs that GuildPerm (Guilds/ChannelAccess.cs) doesn't already expose
    // (fb69198a src/util/util/Permissions.ts: SPEAK=21, USE_SOUNDBOARD=42, USE_EXTERNAL_SOUNDS=45).
    private const ulong Speak = 1UL << 21, UseSoundboard = 1UL << 42, UseExternalSounds = 1UL << 45;
    // CREATE_GUILD_EXPRESSIONS (43) short-circuits the soundboard manage check without MFA; the
    // MANAGE_EMOJIS_AND_STICKERS (30) fallback goes through Permissions.hasWithMfa.
    private const long CreateExpressions = 1L << 43;

    private static void MapSoundboard(RouteGroupBuilder api)
    {
        const string guild = "/guilds/{guild_id:long}/soundboard-sounds";
        Route(api, "GET", guild, ListSounds);
        Route(api, "GET", guild + "/{sound_id:long}", GetSound);
        Route(api, "POST", guild, CreateSound);
        Route(api, "PATCH", guild + "/{sound_id:long}", UpdateSound);
        Route(api, "DELETE", guild + "/{sound_id:long}", DeleteSound);
        // The official discord-api-spec marks GET /soundboard-default-sounds BotToken/OAuth2;
        // the catalog is not public data like /gateway or /sticker-packs.
        Route(api, "GET", "/soundboard-default-sounds", DefaultSounds);
        Route(api, "POST", "/channels/{channel_id:long}/send-soundboard-sound", PlaySound);
        Route(api, "GET", "/soundboard-sounds/{sound_id:long}/guild/{guild_id:long}", SoundGuild);
    }

    // Typed catalog backs both the /soundboard-default-sounds listing and PlaySound's lookup by sound_id.
    private sealed record StandardSound(string Name, long SoundId, string EmojiName);

    private static readonly StandardSound[] StandardSounds =
    [
        new("quack", 1, "\U0001F986"),
        new("airhorn", 2, "\U0001F50A"),
        new("cricket", 3, "\U0001F997"),
        new("golf clap", 4, "\u26F3"),
        new("sad horn", 5, "\U0001F3BA"),
        new("ba dum tss", 7, "\U0001F941"),
    ];

    // Soundboard Sound Object (pages/resources/soundboard.mdx): sound_id, name, volume,
    // emoji_id, emoji_name, available. Default sounds have no source guild and no uploader;
    // user_id is Gateway-only per the page, so the REST projection omits it.
    private static readonly object[] DefaultSoundboardSounds = StandardSounds.Select(s => new Dictionary<string, object?>
    {
        ["sound_id"] = Id(s.SoundId), ["name"] = s.Name, ["volume"] = 1, ["emoji_id"] = null,
        ["emoji_name"] = s.EmojiName, ["available"] = true
    }).ToArray();

    private const string SoundFields = "SELECT s.id,s.name,s.volume,s.emoji_id,s.emoji_name,s.guild_id,s.available,s.user_id," +
        "(" + PartialUserJson + " FROM dbo.users u WHERE u.id=s.user_id FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) [user] FROM dbo.soundboard_sounds s";

    // Documented read projection: sound_id (not the internal id), no user_id (Gateway-only), and
    // the uploader only attached when the caller may read it.
    private const string SoundReadFields = """
        SELECT s.id sound_id,s.name,s.volume,s.emoji_id,s.emoji_name,s.guild_id,s.available,
          (SELECT CONVERT(varchar(20),u.id) id,u.username,u.discriminator,u.avatar,u.bot,u.[system],u.banner,u.accent_color,u.public_flags,
                  JSON_QUERY(u.avatar_decoration_data) avatar_decoration_data
           FROM dbo.users u WHERE u.id=s.user_id FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) [user]
        FROM dbo.soundboard_sounds s
        """;

    private static void Shape(Dictionary<string, object?> sound, bool includeUser)
    {
        if (!includeUser || sound["user"] is null) sound.Remove("user");
    }

    private static async Task<IResult> DefaultSounds(Request _) => Results.Json(DefaultSoundboardSounds);

    private static async Task<bool> InGuild(Request r, long guild) => await r.HasGuild(guild, r.User, 0);

    private static bool OwnsSound(Request r, Dictionary<string, object?> sound) =>
        sound["user_id"] is string user && user == Id(r.User);

    private static async Task<Dictionary<string, object?>?> SoundRow(Request r, long guild, long id) =>
        (await r.Rows(SoundFields + " WHERE s.guild_id=@g AND s.id=@id", ("g", guild), ("id", id))).SingleOrDefault();

    // pages/resources/soundboard.mdx: the user field is included on guild reads only when the
    // caller holds CREATE_GUILD_EXPRESSIONS (43) or MANAGE_GUILD_EXPRESSIONS (30).
    private static async Task<bool> CanReadUploader(Request r, long guild)
    {
        var authority = await ChannelAccess.GuildAsync(new GuildStore(r.Db, r.Tx, r.Ct), r.User, guild) ?? throw Forbidden();
        return (authority.Bits & ((ulong)CreateExpressions | (ulong)ManageExpressions)) != 0;
    }

    private static async Task<IResult> ListSounds(Request r)
    {
        if (!await InGuild(r, r.Guild)) throw Forbidden();
        bool includeUser = await CanReadUploader(r, r.Guild);
        var rows = await r.Rows(SoundReadFields + " WHERE s.guild_id=@g ORDER BY s.id", ("g", r.Guild));
        foreach (var row in rows) Shape(row, includeUser);
        return Results.Json(new { items = rows });
    }

    private static async Task<IResult> GetSound(Request r)
    {
        if (!await InGuild(r, r.Guild)) throw Forbidden();
        bool includeUser = await CanReadUploader(r, r.Guild);
        long soundId = r.Key("sound_id");
        var sound = (await r.Rows(SoundReadFields + " WHERE s.guild_id=@g AND s.id=@id", ("g", r.Guild), ("id", soundId))).SingleOrDefault()
            ?? throw Missing(0, "Soundboard Sound");
        Shape(sound, includeUser);
        return Results.Json(sound);
    }

    private static (string? Name, double? Volume, long? EmojiId, string? EmojiName) SoundFieldsOf(JsonElement body, bool create, string? previous)
    {
        string? name = body.TryGetProperty("name", out _) ? Text(body, "name", 32, 2, create) ?? previous : previous;
        if (create && name == null) throw Invalid("name is required");
        if (name != null && name.Any(char.IsControl)) throw Invalid("Invalid name");
        double? volume = null;
        if (body.TryGetProperty("volume", out var v) && v.ValueKind != JsonValueKind.Null)
        {
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var vol) || vol is < 0 or > 1) throw Invalid("volume must be between 0 and 1");
            volume = vol;
        }
        long? emojiId = null;
        string? emojiName = null;
        if (body.TryGetProperty("emoji_id", out var eid) && eid.ValueKind is not JsonValueKind.Null)
        {
            if (eid.ValueKind != JsonValueKind.String || eid.GetString() is not string raw || !long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                throw Invalid("emoji_id must be a decimal snowflake");
            emojiId = parsed;
        }
        else if (body.TryGetProperty("emoji_name", out var en) && en.ValueKind is not JsonValueKind.Null)
            emojiName = en.ValueKind == JsonValueKind.String && en.GetString() is string text && text.Length <= 32 ? text : throw Invalid("Invalid emoji_name");
        return (name, volume, emojiId, emojiName);
    }

    private static async Task<IResult> CreateSound(Request r)
    {
        long guild = r.Guild;
        await r.Begin();
        if (!await InGuild(r, guild)) throw Forbidden();
        // discord-oss soundboard-sounds.ts:14-16 canManage(req): CREATE_GUILD_EXPRESSIONS, else
        // MANAGE_EMOJIS_AND_STICKERS through hasWithMfa.
        if (!await r.HasGuild(guild, r.User, CreateExpressions))
        {
            if (!await r.HasGuild(guild, r.User, ManageExpressions)) throw Forbidden();
            await GuildMfa.RequireAsync(new GuildStore(r.Db, r.Tx, r.Ct), guild, r.User, (ulong)ManageExpressions, r.Ct);
        }
        if (LongValue2(await r.Scalar("SELECT COUNT_BIG(*) FROM dbo.soundboard_sounds WITH (UPDLOCK,HOLDLOCK) WHERE guild_id=@g", ("g", guild))) >= MaxSoundsPerGuild)
            throw new Failure(400, 0, $"Maximum number of soundboard sounds reached ({MaxSoundsPerGuild})");
        var body = await r.Body(true);
        var (name, volume, emojiId, emojiName) = SoundFieldsOf(body, true, null);
        byte[] audio = DecodeSound(body, MaxSoundBytes);
        long id = r.Next();
        // Single-statement INSERT over the shared connection inside the serializable transaction;
        // created_at keeps the raw path's UTC stamp semantics (SYSUTCDATETIME equivalent).
        await using (var ctx = EfCommunityReads.Bound(r.Db, r.Tx))
        {
            ctx.SoundboardSounds.Add(new Data.Entities.SoundboardSound
            {
                Id=id,GuildId=guild,Name=name!,UserId=r.User,Volume=volume ?? 1,EmojiId=emojiId,
                EmojiName=emojiId != null ? null : emojiName,Available=true,CreatedAt=DateTime.UtcNow
            });
            await ctx.SaveChangesAsync(r.Ct);
        }
        var store = ExpressionStore(r);
        await store.Write("soundboard-sounds/" + Id(id), audio, r.Ct);
        var sound = await SoundRow(r, guild, id) ?? throw new Failure(500, 0, "Soundboard sound not persisted");
        await r.Commit();
        await r.Publish(guild, "GUILD_SOUNDBOARD_SOUND_CREATE", sound);
        return Results.Json(sound, statusCode: 201);
    }

    private static async Task<IResult> UpdateSound(Request r)
    {
        long guild = r.Guild;
        long id = r.Key("sound_id");
        await r.Begin();
        var old = await SoundRow(r, guild, id) ?? throw Missing(0, "Soundboard Sound");
        // canManage(req, sound): CREATE_GUILD_EXPRESSIONS for the owner's own sound, else
        // MANAGE_EMOJIS_AND_STICKERS + MFA (soundboard-sounds.ts:14-16).
        if (!(await r.HasGuild(guild, r.User, CreateExpressions) && OwnsSound(r, old)))
        {
            if (!await r.HasGuild(guild, r.User, ManageExpressions)) throw Forbidden();
            await GuildMfa.RequireAsync(new GuildStore(r.Db, r.Tx, r.Ct), guild, r.User, (ulong)ManageExpressions, r.Ct);
        }
        var body = await r.Body();
        var (name, volume, emojiId, emojiName) = SoundFieldsOf(body, false, (string?)old["name"]);
        // Single-statement UPDATEs over the shared connection. The emoji branch writes both emoji
        // columns (clearing the other); the name-only branch leaves them untouched, matching the two raw forms.
        double vol = volume ?? Convert.ToDouble(old["volume"], CultureInfo.InvariantCulture);
        await using (var upd = EfCommunityReads.Bound(r.Db, r.Tx))
        {
            if (body.TryGetProperty("emoji_id", out _) || body.TryGetProperty("emoji_name", out _))
            {
                long? ei = emojiId;
                string? en = emojiId != null ? null : emojiName;
                await upd.SoundboardSounds.Where(s => s.GuildId == guild && s.Id == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Name, name!)
                        .SetProperty(x => x.Volume, vol)
                        .SetProperty(x => x.EmojiId, ei)
                        .SetProperty(x => x.EmojiName, en), r.Ct);
            }
            else
                await upd.SoundboardSounds.Where(s => s.GuildId == guild && s.Id == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Name, name!).SetProperty(x => x.Volume, vol), r.Ct);
        }
        var sound = await SoundRow(r, guild, id) ?? throw new Failure(500, 0, "Soundboard sound not persisted");
        await r.Commit();
        await r.Publish(guild, "GUILD_SOUNDBOARD_SOUND_UPDATE", sound);
        return Results.Json(sound);
    }

    private static async Task<IResult> DeleteSound(Request r)
    {
        long guild = r.Guild;
        long id = r.Key("sound_id");
        await r.Begin();
        var old = await SoundRow(r, guild, id) ?? throw Missing(0, "Soundboard Sound");
        // Same canManage(req, sound) branch as PATCH (soundboard-sounds.ts:14-16).
        if (!(await r.HasGuild(guild, r.User, CreateExpressions) && OwnsSound(r, old)))
        {
            if (!await r.HasGuild(guild, r.User, ManageExpressions)) throw Forbidden();
            await GuildMfa.RequireAsync(new GuildStore(r.Db, r.Tx, r.Ct), guild, r.User, (ulong)ManageExpressions, r.Ct);
        }
        // Single-statement DELETE over the shared connection inside the serializable transaction.
        await using (var del = EfCommunityReads.Bound(r.Db, r.Tx))
            await del.SoundboardSounds.Where(s => s.GuildId == guild && s.Id == id).ExecuteDeleteAsync(r.Ct);
        await r.Commit();
        var store = ExpressionStore(r);
        store.Delete("soundboard-sounds/" + Id(id));
        await r.Publish(guild, "GUILD_SOUNDBOARD_SOUND_DELETE", new { guild_id = Id(guild), sound_id = Id(id) });
        return Results.NoContent();
    }

    private static byte[] DecodeSound(JsonElement body, int max)
    {
        if (!body.TryGetProperty("sound", out var s) || s.ValueKind != JsonValueKind.String || s.GetString() is not string data)
            throw Invalid("sound is required");
        int comma = data.IndexOf(',');
        if (!data.StartsWith("data:audio/", StringComparison.OrdinalIgnoreCase) || comma < 0 || comma > 64 ||
            !data[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
            throw Invalid("sound must be a base64 audio data URI");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(data[(comma + 1)..]); }
        catch (FormatException) { throw Invalid("Invalid base64 audio"); }
        if (bytes.Length > max) throw Invalid($"sound cannot be larger than {max / 1024} KB");
        return bytes;
    }

    private static long? LongValue2(object? value) => value is null ? null : Convert.ToInt64(value);

    // Ported from discord-oss src/api/routes/channels/#channel_id/send-soundboard-sound.ts (pinned 5ca66ac3).
    // Upstream also calls the in-memory trackSoundboardPlay(channel.guild_id, sound_id) helper here; there is
    // no play_count column (or any other durable counter) anywhere upstream or in dbo.soundboard_sounds, so
    // per this port's scope we stay stateless beyond the event dispatch rather than fake that counter in memory.
    private static async Task<IResult> PlaySound(Request r)
    {
        long channelId = r.Key("channel_id");
        var body = await r.Body();
        long soundId = ParseId(Text(body, "sound_id", 20, 1, true), "sound_id");

        var store = new GuildStore(r.Db, r.Tx, r.Ct);
        var memo = new ChannelAccess.LoopCache();
        var channelRow = await ChannelAccess.ProbeAsync(store, channelId, memo);
        if (channelRow == null) throw GuildError.Channel();
        long? guildId = channelRow["guild_id"] == null ? null : channelRow.Id("guild_id");

        // route() resolves permission before the handler body runs: VIEW_CHANNEL missing -> MISSING_ACCESS,
        // SPEAK/USE_SOUNDBOARD missing -> MISSING_PERMISSIONS (Route.ts: `permission: ["SPEAK","USE_SOUNDBOARD"]`).
        ulong bits = await ChannelAccess.BitsAsync(store, r.User, channelId, memo);
        if ((bits & GuildPerm.View) == 0) throw GuildError.NotMember();
        if ((bits & (Speak | UseSoundboard)) != (Speak | UseSoundboard)) throw GuildError.Denied();

        // EF twin of SELECT deaf,mute,self_deaf,suppress FROM dbo.voice_states WHERE user_id=@u AND channel_id=@c.
        // PlaySound runs outside a transaction, so Bound attaches to the request connection with no enlistment.
        var voice = await EfCommunityReads.Bound(r.Db).VoiceStates.AsNoTracking()
            .Where(v => v.UserId == r.User && v.ChannelId == channelId)
            .Select(v => new { v.Deaf, v.Mute, v.SelfDeaf, v.Suppress })
            .FirstOrDefaultAsync(r.Ct);
        if (voice == null) throw new Failure(400, 0, "You must be connected to this voice channel to play a sound");
        // Upstream's own check omits self_mute: being self-muted does not block playing a sound.
        if (voice.Deaf || voice.SelfDeaf || voice.Mute || voice.Suppress)
            throw new Failure(400, 0, "You cannot play sounds while muted or deafened");

        var standard = StandardSounds.FirstOrDefault(s => s.SoundId == soundId);
        // EF twin of SELECT id,guild_id,volume,emoji_id,emoji_name,available FROM dbo.soundboard_sounds WHERE id=@id.
        // The projected GuildRow keeps GuildStore's string snowflakes so the consumers below stay unchanged.
        GuildRow? custom = null;
        if (standard == null)
        {
            var sound = await EfCommunityReads.Bound(r.Db).SoundboardSounds.AsNoTracking()
                .Where(s => s.Id == soundId)
                .Select(s => new { s.Id, s.GuildId, s.Volume, s.EmojiId, s.EmojiName, s.Available })
                .FirstOrDefaultAsync(r.Ct);
            if (sound != null) custom = EfGuildReads.Row(
                ("id", (object?)sound.Id), ("guild_id", (object?)sound.GuildId), ("volume", (object?)sound.Volume),
                ("emoji_id", (object?)sound.EmojiId), ("emoji_name", (object?)sound.EmojiName), ("available", (object?)sound.Available));
        }
        // Upstream's literal handler never re-checks `available` (nothing in this pinned commit ever sets it
        // false, so this is a no-op against any reachable upstream state); we still gate on it defensively
        // since the column exists for exactly this purpose and the task's contract requires rejecting it.
        if (standard == null && (custom == null || !Convert.ToBoolean(custom["available"]))) throw Missing(0, "Soundboard Sound");

        long? soundGuildId = custom?.Id("guild_id");
        double volume = custom != null ? Convert.ToDouble(custom["volume"], CultureInfo.InvariantCulture) : 1;
        long? emojiId = custom != null && custom["emoji_id"] is string e ? ParseId(e, "emoji_id") : null;
        string? emojiName = custom != null ? custom["emoji_name"] as string : standard!.EmojiName;

        // Cross-guild reference (never true for a default sound, since custom is null): the destination
        // channel's guild needs USE_EXTERNAL_SOUNDS (skipped entirely for a DM/call destination), and the
        // actor must separately be a member of the sound's own source guild regardless of destination.
        if (custom != null && soundGuildId != guildId)
        {
            if (guildId != null && (bits & UseExternalSounds) == 0) throw GuildError.Denied();
            // EF twin of SELECT 1 FROM dbo.members WHERE id=@u AND guild_id=@g (existence only).
            if (!await EfCommunityReads.Bound(r.Db).Members.AsNoTracking().AnyAsync(m => m.Id == r.User && m.GuildId == soundGuildId, r.Ct)) throw GuildError.NotMember();
        }

        // Field order matches upstream's emitEvent data literal exactly. guild_id/source_guild_id are
        // omitted (not null) for a DM destination / a default sound, mirroring JS undefined-key omission.
        var payload = new Dictionary<string, object?> { ["channel_id"] = Id(channelId) };
        if (guildId != null) payload["guild_id"] = Id(guildId.Value);
        payload["user_id"] = Id(r.User);
        payload["sound_id"] = Id(soundId);
        payload["sound_volume"] = volume;
        if (custom != null) payload["source_guild_id"] = Id(soundGuildId!.Value);
        payload["emoji"] = emojiId != null || emojiName != null ? new { id = emojiId != null ? Id(emojiId.Value) : null, name = emojiName } : null;
        payload["animation_type"] = null;
        payload["animation_id"] = null;

        foreach (long recipient in await SoundboardAudience(r, channelId, guildId, memo))
            r.Events.PublishToUser(recipient, "VOICE_CHANNEL_EFFECT_SEND", payload);
        return Results.NoContent();
    }

    // Same ChannelAccess.LoopCache + per-member BitsAsync sweep as GatewayVoice.VoiceAudience/StageVoice's
    // audience (View-permission-filtered guild members, or DM/group-DM recipients when guild is null).
    private static async Task<List<long>> SoundboardAudience(Request r, long channel, long? guild, ChannelAccess.LoopCache memo)
    {
        // EF twins of SELECT user_id id FROM dbo.recipients / SELECT id FROM dbo.members. Neither statement
        // has an ORDER BY, so the audience order stays unspecified exactly as the raw scans left it.
        // Bound shares the request connection (PlaySound holds no transaction).
        await using var ctx = EfCommunityReads.Bound(r.Db, r.Tx);
        List<long> ids = guild == null
            ? await ctx.Recipients.AsNoTracking().Where(x => x.ChannelId == channel).Select(x => x.UserId).ToListAsync(r.Ct)
            : await ctx.Members.AsNoTracking().Where(x => x.GuildId == guild).Select(x => x.Id).ToListAsync(r.Ct);
        var store = new GuildStore(r.Db, r.Tx, r.Ct);
        var allowed = new List<long>(ids.Count);
        foreach (long id in ids)
            if ((await ChannelAccess.BitsAsync(store, id, channel, memo) & GuildPerm.View) != 0) allowed.Add(id);
        return allowed;
    }

    // Ported from discord-oss src/api/routes/soundboard-sounds/#sound_id/guild/#guild_id.ts (pinned 5ca66ac3).
    // This is a DISCOVERABLE-GUILD PROJECTION, not a sound-metadata lookup: it resolves the (sound_id,guild_id)
    // pair to that guild's public discovery card, the same shape Expressions.cs's StickerGuild returns.
    // Unlike StickerGuild, upstream's own handler throws 404 "Unknown Guild" on any mismatch or non-discoverable
    // guild instead of answering 200 with a bare JSON null, and it calls toDiscoverableGuild() with no
    // argument (so, unlike the /discoverable-guilds listing, it never honors guild_discovery_showAllGuilds).
    private static async Task<IResult> SoundGuild(Request r)
    {
        long sound = r.Key("sound_id"), guildId = r.Key("guild_id");
        // Get Soundboard Sound Guild: the guild must be discoverable, not auto-removed and allow
        // guild expression discoverability; the sound and guild must reference each other.
        var guild = (await r.Rows(DiscoveryFields + """
             JOIN dbo.soundboard_sounds s ON s.guild_id=g.id
             WHERE s.id=@id AND g.id=@g AND g.discovery_excluded=0
               AND EXISTS(SELECT 1 FROM OPENJSON(g.features) f WHERE f.value=N'DISCOVERABLE')
            """, ("id", sound), ("g", guildId))).SingleOrDefault();
        if (guild == null) throw Missing(0, "Guild");
        // discovery_metadata.emoji_discoverability_enabled defaults to true (Guilds/GuildMiscExtra.cs).
        if (await r.Scalar("SELECT discovery_metadata FROM dbo.guild_misc_profiles WHERE guild_id=@g", ("g", guildId)) is string metadata)
        {
            try
            {
                using var document = JsonDocument.Parse(metadata);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("emoji_discoverability_enabled", out var enabled) &&
                    enabled.ValueKind == JsonValueKind.False) throw Missing(0, "Guild");
            }
            catch (JsonException) { }
        }
        CompleteDiscovery(guild);
        return Results.Json(guild);
    }
}
