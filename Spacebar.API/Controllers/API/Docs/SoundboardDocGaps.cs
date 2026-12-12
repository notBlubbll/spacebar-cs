// SPDX-License-Identifier: AGPL-3.0-or-later
// Documented-shape completion for pages/resources/soundboard.mdx
// (https://docs.discord.food/resources/soundboard, discord-userdoccers master).
//
// Every RouteHeader on that page is already served by the native server
// (Spacebar.API/Controllers/API/Community/GuildSoundboard.cs):
//   GET    /soundboard-default-sounds                       DefaultSounds
//   GET    /guilds/{guild.id}/soundboard-sounds             ListSounds
//   GET    /guilds/{guild.id}/soundboard-sounds/{sound.id}  GetSound
//   POST   /guilds/{guild.id}/soundboard-sounds             CreateSound
//   PATCH  /guilds/{guild.id}/soundboard-sounds/{sound.id}  UpdateSound
//   DELETE /guilds/{guild.id}/soundboard-sounds/{sound.id}  DeleteSound
//   GET    /soundboard-sounds/{sound.id}/guild/{guild.id}   SoundGuild
//   POST   /channels/{channel.id}/send-soundboard-sound     PlaySound
//
// The read routes returned the internal row columns (id instead of the documented sound_id, plus
// user_id which the page marks as Gateway-only), always attached the uploader even without
// CREATE_EXPRESSIONS/MANAGE_EXPRESSIONS, and the sound/guild lookup skipped the guild expression
// discoverability gate. The handlers below re-map those reads with Order = -1 so the documented
// shape wins without touching the shared controller (concurrent work owns those files). Write
// routes stay with the shared controller; their user field is documented for create/update.
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;

namespace Spacebar.Server;

public static class SoundboardDocGapsEndpoints
{
    // Permissions.CREATE_GUILD_EXPRESSIONS (43) and MANAGE_GUILD_EXPRESSIONS (30): the page says
    // the user field is included on the guild reads when either is held.
    private const ulong CreateExpressions = 1UL << 43, ManageExpressions = 1UL << 30;

    public static void Map(WebApplication app)
    {
        Override(app, "GET", "/api/soundboard-default-sounds", ListDefaultSounds);
        Override(app, "GET", "/api/guilds/{guild_id:long}/soundboard-sounds", ListSounds);
        Override(app, "GET", "/api/guilds/{guild_id:long}/soundboard-sounds/{sound_id:long}", GetSound);
        Override(app, "GET", "/api/soundboard-sounds/{sound_id:long}/guild/{guild_id:long}", SoundGuild);
    }

    // Duplicate templates are otherwise an AmbiguousMatchException; the lowest Order wins.
    private static void Override(WebApplication app, string method, string pattern, Func<HttpContext, Task<IResult>> handler) =>
        app.MapMethods(pattern, [method], (Delegate)Guarded(handler)).Add(builder =>
        {
            if (builder is RouteEndpointBuilder endpoint) endpoint.Order = -1;
        });

    // The explicit delegate type keeps MapMethods on the IResult overload; the guard mirrors the
    // shared Route wrapper's GuildError handling (Community/CommunityEndpoints.cs).
    private static Func<HttpContext, Task<IResult>> Guarded(Func<HttpContext, Task<IResult>> handler) => async http =>
    {
        try { return await handler(http); }
        catch (GuildError error) { return error.Result; }
    };

    private static async Task<long?> Session(HttpContext http) =>
        await http.RequestServices.GetRequiredService<SpacebarSessions>()
            .FindUserAsync(http.Request.Headers.Authorization.ToString(), http.RequestAborted);

    // Soundboard Sound Object (pages/resources/soundboard.mdx#soundboard-sound-object):
    // sound_id, name, volume, emoji_id, emoji_name, guild_id?, available, user?. Row key
    // conversion in GuildStore.Rows stringifies the *_id snowflakes and parses the user JSON.
    private const string SoundFields = """
        SELECT s.id sound_id,s.name,s.volume,s.emoji_id,s.emoji_name,s.guild_id,s.available,
          (SELECT CONVERT(varchar(20),u.id) id,u.username,u.discriminator,u.avatar,u.bot,u.[system],u.banner,u.accent_color,u.public_flags,
                  JSON_QUERY(u.avatar_decoration_data) avatar_decoration_data
           FROM dbo.users u WHERE u.id=s.user_id FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) [user]
        FROM dbo.soundboard_sounds s
        """;

    // Mirrors the default catalog in Community/GuildSoundboard.cs: the shared list is private to
    // that controller, so this documented projection carries its own copy of the six defaults.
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

    private static IResult MissingPermissions() =>
        Results.Json(new { code = 50013, message = "Missing Permissions" }, statusCode: 403);

    private static IResult Missing(int code, string resource) =>
        Results.Json(new { code, message = "Unknown " + resource }, statusCode: 404);

    // Default sounds have no source guild and no uploader; user_id is Gateway-only per the page.
    private static async Task<IResult> ListDefaultSounds(HttpContext http)
    {
        if (await Session(http) is null) return SpacebarHttp.Unauthenticated(http.Request);
        return Results.Json(StandardSounds.Select(s => new Dictionary<string, object?>
        {
            ["sound_id"] = s.SoundId.ToString(CultureInfo.InvariantCulture),
            ["name"] = s.Name,
            ["volume"] = 1,
            ["emoji_id"] = null,
            ["emoji_name"] = s.EmojiName,
            ["available"] = true,
        }));
    }

    private static async Task<IResult> WithGuildRead(HttpContext http, Func<GuildStore, bool, Task<IResult>> handler)
    {
        long? user = await Session(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var ct = http.RequestAborted;
        long guild = GuildInput.Id((string?)http.Request.RouteValues["guild_id"], "guild_id");
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        var store = new GuildStore(db, null, ct);
        // The shared handler gates guild reads with GuildPermission(guild, 0): non-members get 403.
        var authority = await ChannelAccess.GuildAsync(store, user.Value, guild);
        if (authority is null) return MissingPermissions();
        return await handler(store, (authority.Bits & (CreateExpressions | ManageExpressions)) != 0);
    }

    private static void Shape(Dictionary<string, object?> sound, bool includeUser)
    {
        if (!includeUser || sound["user"] is null) sound.Remove("user");
    }

    // List Guild Soundboard Sounds: { items: [soundboard sound] }, user only with the manage bits.
    private static Task<IResult> ListSounds(HttpContext http) => WithGuildRead(http, async (store, includeUser) =>
    {
        long guild = GuildInput.Id((string?)http.Request.RouteValues["guild_id"], "guild_id");
        var rows = await store.Rows(SoundFields + " WHERE s.guild_id=@g ORDER BY s.id", ("g", guild));
        foreach (var row in rows) Shape(row, includeUser);
        return Results.Json(new { items = rows });
    });

    private static Task<IResult> GetSound(HttpContext http) => WithGuildRead(http, async (store, includeUser) =>
    {
        long guild = GuildInput.Id((string?)http.Request.RouteValues["guild_id"], "guild_id");
        long sound = GuildInput.Id((string?)http.Request.RouteValues["sound_id"], "sound_id");
        var row = (await store.Rows(SoundFields + " WHERE s.guild_id=@g AND s.id=@id", ("g", guild), ("id", sound))).SingleOrDefault();
        if (row is null) return Missing(0, "Soundboard Sound");
        Shape(row, includeUser);
        return Results.Json(row);
    });

    // Discoverable guild projection shared with GET /discoverable-guilds (Community/Discovery.cs).
    private const string DiscoveryFields = """
        SELECT g.id,g.name,g.icon,g.description,g.banner,g.splash,g.discovery_splash,g.features,NULL vanity_url_code,
          COALESCE(NULLIF(g.preferred_locale,''),'en') preferred_locale,COALESCE(g.premium_subscription_count,0) premium_subscription_count,
          COALESCE(g.member_count,1) approximate_member_count,COALESCE(g.presence_count,0) approximate_presence_count,
          CAST(0 AS bit) auto_removed,g.primary_category_id,CASE WHEN EXISTS(SELECT 1 FROM OPENJSON(g.features) f WHERE f.value=N'DISCOVERABLE') THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END is_published,
          (SELECT c.id,c.name,c.is_primary,c.icon,JSON_QUERY(c.localizations) localizations FROM dbo.categories c WHERE c.id=g.primary_category_id
           FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) primary_category FROM dbo.guilds g
        """;

    // Get Soundboard Sound Guild: the guild must be discoverable, not auto-removed (this server
    // never auto-removes, Community/Discovery.cs projects auto_removed as 0) and allow guild
    // expression discoverability. The sound and guild must also reference each other; any
    // mismatch is 404 Unknown Guild, matching the shared handler.
    private static async Task<IResult> SoundGuild(HttpContext http)
    {
        if (await Session(http) is null) return SpacebarHttp.Unauthenticated(http.Request);
        var ct = http.RequestAborted;
        long sound = GuildInput.Id((string?)http.Request.RouteValues["sound_id"], "sound_id");
        long guild = GuildInput.Id((string?)http.Request.RouteValues["guild_id"], "guild_id");
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        var store = new GuildStore(db, null, ct);
        var row = (await store.Rows(DiscoveryFields + """
             JOIN dbo.soundboard_sounds s ON s.guild_id=g.id
             WHERE s.id=@id AND g.id=@g AND g.discovery_excluded=0
               AND EXISTS(SELECT 1 FROM OPENJSON(g.features) f WHERE f.value=N'DISCOVERABLE')
            """, ("id", sound), ("g", guild))).SingleOrDefault();
        if (row is null) return Missing(0, "Guild");
        // discovery_metadata.emoji_discoverability_enabled defaults to true (Guilds/GuildMiscExtra.cs).
        if (await store.Scalar("SELECT discovery_metadata FROM dbo.guild_misc_profiles WHERE guild_id=@g", ("g", guild)) is string metadata)
        {
            try
            {
                using var document = JsonDocument.Parse(metadata);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("emoji_discoverability_enabled", out var enabled) &&
                    enabled.ValueKind == JsonValueKind.False) return Missing(0, "Guild");
            }
            catch (JsonException) { }
        }
        CommunityEndpoints.CompleteDiscovery(row);
        return Results.Json(row);
    }
}
