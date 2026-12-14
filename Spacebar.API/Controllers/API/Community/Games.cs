// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss e9d908f3 src/api/routes/games/{index,autocomplete,detectable/executables}.ts
// and src/api/util/utility/{detectableGames,games}.ts.
// fixture-backed: the catalog is the committed sample, not Discord's live detectable list.
// Discord's CDN and api.discord.com are contacted only when Spacebar:externalRequests:discordGames is on.
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Spacebar.Server;

public static partial class CommunityEndpoints
{
    // The executables route is anonymous (authentication: "never"). GET /api/games and autocomplete
    // use the default route() auth, so they require a session. The anonymous IP bucket
    // "games/detectable/executables" belongs to Operations (do not edit that project area from here).
    private static void MapGames(RouteGroupBuilder api)
    {
        Route(api, "GET", "/games", ListGames);
        Route(api, "GET", "/games/autocomplete", AutocompleteGames);
        // The desktop client fetches the detectable list without a session during startup.
        Route(api, "GET", "/games/detectable", DetectableGames, anonymous: true);
        Route(api, "GET", "/games/detectable/executables", GameExecutables, anonymous: true);
        // GET and DELETE /api/admin/games already live on AdminCommerce. These two are the rest of
        // discord-oss admin/games (CustomGame create and update). Do not register GET or DELETE again.
        var admin = api.MapGroup("/admin/games").AddEndpointFilter(InstanceEndpoints.RequireSession).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        admin.MapPost("/", (Delegate)CreateCustomGame);
        admin.MapPatch("/{gameId:long}", (Delegate)PatchCustomGame);
        // docs.discord.food game.mdx routes and game claims (Docs/GameDocGaps.cs consolidated here).
        GameDocs.Map(api);
    }

    private static async Task<IResult> ListGames(Request r)
    {
        var wanted = GameIds(r);
        var byId = (await GameCatalog.LoadAsync(r)).ById;
        var cdn = r.Http.RequestServices.GetRequiredService<InstanceSettings>().Cdn.TrimEnd('/');
        return Results.Json(wanted.Where(byId.ContainsKey).Select(id => GameCatalog.ToGame(byId[id], cdn)).ToArray());
    }

    // games/detectable.ts: the merged catalog (custom games first, then the fixture-backed or live
    // Discord list) with the remaining cache lifetime as a public max-age. Unlike the applications
    // twin this never calls Discord directly; externalRequests.discordGames decides the source.
    private static async Task<IResult> DetectableGames(Request r)
    {
        // The documented route is authenticated even though the catalog itself is public data.
        // The route is mounted anonymous, so resolve the session from the header directly.
        if (r.User == 0 && await r.Http.RequestServices.GetRequiredService<SpacebarSessions>()
                .FindUserAsync(r.Http.Request.Headers.Authorization, r.Http.RequestAborted) is null)
            return SpacebarHttp.Unauthenticated(r.Http.Request);
        var index = await GameCatalog.LoadAsync(r);
        var remaining = Math.Max(0, (int)((index.Expires - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 1000));
        r.Http.Response.Headers.CacheControl = $"public, max-age={remaining}, s-maxage={remaining}, immutable";
        return Results.Json(index.Games.Select(game => game.CatalogEntry()).ToArray());
    }

    private static async Task<IResult> AutocompleteGames(Request r)
    {
        var query = r.Query("q");
        var games = await GameCatalog.SearchAsync(r, query == null ? "" : query.Length > 100 ? query[..100] : query);
        return Results.Json(games.Select(game => new Dictionary<string, object?>
        {
            ["id"] = game.Id, ["name"] = game.Name, ["icon"] = game.IconHash,
            ["platform_availability"] = GameCatalog.PlatformAvailability(game),
        }).ToArray());
    }

    private static async Task<IResult> GameExecutables(Request r)
    {
        var os = r.Query("os");
        if (os is not ("darwin" or "win32" or "linux"))
            throw Invalid("os must be darwin, win32 or linux");
        var list = await GameCatalog.ExecutablesAsync(r, os);
        var http = r.Http;
        http.Response.Headers.CacheControl = "public, max-age=3600";
        http.Response.Headers.ETag = list.Etag;
        http.Response.Headers.Vary = "Accept-Encoding";
        if (http.Request.Headers.IfNoneMatch.ToString() == list.Etag) return Results.StatusCode(304);
        // /\bgzip\b/.test(accept-encoding): a word match, not a substring (so "xgzip" does not count).
        var gzip = System.Text.RegularExpressions.Regex.IsMatch(http.Request.Headers.AcceptEncoding.ToString(), @"\bgzip\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (gzip) http.Response.Headers.ContentEncoding = "gzip";
        return Results.Bytes(gzip ? list.Gzip : list.Body, "application/json");
    }

    // game_ids may arrive as one comma-separated value or as repeated query values; keep the first 100.
    private static List<string> GameIds(Request r)
    {
        var ids = new List<string>();
        if (r.Http.Request.Query.TryGetValue("game_ids", out var values))
            foreach (var value in values)
                if (value != null)
                    foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (ids.Count == 100) return ids;
                        ids.Add(part);
                    }
        return ids;
    }

    // discord-oss admin/games index.ts POST and #game_id.ts PATCH. HTTPError's code is the HTTP status,
    // so these answers use code 400 (not 50035). Art is stored like ApplicationMedia.Image: app-icons/{id}/{hash}.
    private static IResult GameError(int status, int code, string message) => Results.Json(new { code, message }, statusCode: status);

    private static async Task<IResult> CreateCustomGame(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
            return GameError(400, 400, "A game needs a name");
        var name = nameEl.GetString()!.Trim();
        if (name.Length == 0) return GameError(400, 400, "A game needs a name");
        if (name.Length > 100) return GameError(400, 400, "name must be at most 100 characters");
        if (!TryAliases(body, out var aliases, out var aliasError)) return aliasError!;
        var id = snowflakes.Next();
        var icon = await GameArt(http, id, body, "icon_data", ct);
        if (icon.Error != null) return icon.Error;
        var cover = await GameArt(http, id, body, "cover_data", ct);
        if (cover.Error != null) return cover.Error;
        await using var db = await database.OpenAsync(ct);
        DateTime created;
        await using (var cmd = AccountSql.Command(db, """
            INSERT dbo.custom_games (id, name, aliases, icon_hash, cover_image_hash, created_by)
            OUTPUT inserted.created_at
            VALUES (@id, @name, @aliases, @icon, @cover, @by);
            """, null, ("id", id), ("name", name), ("aliases", JsonSerializer.Serialize(aliases)),
            ("icon", (object?)icon.Hash ?? DBNull.Value), ("cover", (object?)cover.Hash ?? DBNull.Value), ("by", ClientCompatibility.UserId(http))))
            created = (DateTime)(await cmd.ExecuteScalarAsync(ct))!;
        return Results.Json(new
        {
            id = AccountSql.Id(id), name, aliases, icon_hash = icon.Hash, cover_image_hash = cover.Hash, created_at = created,
        }, statusCode: 201);
    }

    private static async Task<IResult> PatchCustomGame(long gameId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object) return GameError(400, 400, "Invalid Form Body");
        await using var db = await database.OpenAsync(ct);
        string? name = null, aliasesJson = null;
        var setName = false;
        var setAliases = false;
        if (body.TryGetProperty("name", out var nameEl))
        {
            if (nameEl.ValueKind != JsonValueKind.String) return GameError(400, 400, "A game needs a name");
            name = nameEl.GetString()!.Trim();
            if (name.Length == 0) return GameError(400, 400, "A game needs a name");
            if (name.Length > 100) return GameError(400, 400, "name must be at most 100 characters");
            setName = true;
        }
        if (body.TryGetProperty("aliases", out _))
        {
            if (!TryAliases(body, out var aliases, out var aliasError)) return aliasError!;
            aliasesJson = JsonSerializer.Serialize(aliases);
            setAliases = true;
        }
        string? icon = null, cover = null;
        var setIcon = body.TryGetProperty("icon_data", out _);
        var setCover = body.TryGetProperty("cover_data", out _);
        if (setIcon)
        {
            var art = await GameArt(http, gameId, body, "icon_data", ct);
            if (art.Error != null) return art.Error;
            icon = art.Hash;
        }
        if (setCover)
        {
            var art = await GameArt(http, gameId, body, "cover_data", ct);
            if (art.Error != null) return art.Error;
            cover = art.Hash;
        }
        await using var tx = (Microsoft.Data.SqlClient.SqlTransaction)await db.BeginTransactionAsync(ct);
        string? currentName, currentAliases, currentIcon, currentCover;
        DateTime created;
        await using (var read = AccountSql.Command(db, "SELECT name, aliases, icon_hash, cover_image_hash, created_at FROM dbo.custom_games WITH (UPDLOCK, HOLDLOCK) WHERE id=@id;", tx, ("id", gameId)))
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return GameError(404, 404, "CustomGame could not be found");
            currentName = reader.GetString(0);
            currentAliases = reader.GetString(1);
            currentIcon = reader.IsDBNull(2) ? null : reader.GetString(2);
            currentCover = reader.IsDBNull(3) ? null : reader.GetString(3);
            created = reader.GetDateTime(4);
        }
        if (setName || setAliases || setIcon || setCover)
        {
            await using var update = AccountSql.Command(db, """
                UPDATE dbo.custom_games
                SET name = CASE WHEN @setName = 1 THEN @name ELSE name END,
                    aliases = CASE WHEN @setAliases = 1 THEN @aliases ELSE aliases END,
                    icon_hash = CASE WHEN @setIcon = 1 THEN @icon ELSE icon_hash END,
                    cover_image_hash = CASE WHEN @setCover = 1 THEN @cover ELSE cover_image_hash END
                WHERE id = @id;
                """, tx, ("setName", setName), ("name", (object?)name ?? DBNull.Value), ("setAliases", setAliases), ("aliases", (object?)aliasesJson ?? DBNull.Value),
                ("setIcon", setIcon), ("icon", (object?)icon ?? DBNull.Value), ("setCover", setCover), ("cover", (object?)cover ?? DBNull.Value), ("id", gameId));
            await update.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        var aliasesOut = JsonSerializer.Deserialize<string[]>(setAliases ? aliasesJson! : currentAliases) ?? [];
        return Results.Json(new
        {
            id = AccountSql.Id(gameId),
            name = setName ? name : currentName,
            aliases = aliasesOut,
            icon_hash = setIcon ? icon : currentIcon,
            cover_image_hash = setCover ? cover : currentCover,
            created_at = created,
        });
    }

    private static bool TryAliases(JsonElement body, out string[] aliases, out IResult? error)
    {
        aliases = [];
        error = null;
        if (!body.TryGetProperty("aliases", out var value) || value.ValueKind == JsonValueKind.Null) return true;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 20)
        {
            error = GameError(400, 400, "Invalid aliases");
            return false;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) { error = GameError(400, 400, "Invalid aliases"); return false; }
            var text = item.GetString()!.Trim();
            if (text.Length == 0) continue;
            if (text.Length > 100) { error = GameError(400, 400, "Invalid aliases"); return false; }
            if (seen.Add(text)) list.Add(text);
        }
        aliases = list.ToArray();
        return true;
    }

    // handleFile: a data URI stores new art and returns its hash; null removes it; leaving the property out is the caller's job.
    private static async Task<(string? Hash, IResult? Error)> GameArt(HttpContext http, long id, JsonElement body, string field, CancellationToken ct)
    {
        if (!body.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null) return (null, null);
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not string uri || !uri.StartsWith("data:", StringComparison.Ordinal))
            return (null, GameError(400, 400, field + " must be a data: URI image"));
        var comma = uri.IndexOf(',');
        if (comma is < 10 or > 64 || !uri.StartsWith("data:image/", StringComparison.Ordinal) || !uri[..comma].EndsWith(";base64", StringComparison.Ordinal))
            return (null, GameError(400, 400, field + " must be a data: URI image"));
        byte[] bytes;
        try { bytes = Convert.FromBase64String(uri[(comma + 1)..]); }
        catch (FormatException) { return (null, GameError(400, 400, field + " must be a data: URI image")); }
        var policy = await CdnPolicy.Load(http);
        var info = MediaContent.Detect(bytes);
        if (bytes.Length == 0 || bytes.Length > policy.Max || !info.Mime.StartsWith("image/", StringComparison.Ordinal))
            return (null, GameError(400, 400, field + " must be a data: URI image"));
        var hash = (info.Animated ? "a_" : "") + Convert.ToHexStringLower(MD5.HashData(bytes));
        var store = new MediaStore(http.RequestServices.GetRequiredService<IConfiguration>(), http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath);
        await store.Write($"app-icons/{id.ToString(CultureInfo.InvariantCulture)}/{hash}", info.StripMetadata(bytes), ct);
        return (hash, null);
    }

    /// <summary>discord-oss detectableGameApplication, used when GET /applications/public is given a game id.</summary>
    internal static async Task<Dictionary<string, object?>?> GameAsPublicApplication(HttpContext http, string id, CancellationToken ct)
    {
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        await using var request = new Request(http, db, 0);
        var index = await GameCatalog.LoadAsync(request);
        return index.ById.TryGetValue(id, out var game) ? GameCatalog.AsPublicApplication(game) : null;
    }

    /// <summary>
    /// Detectable game catalog, nested so it can use the private request type. fixture-backed sample
    /// plus admin custom games (dbo.custom_games, when that table exists). The remote discord.com list
    /// is merged only while Spacebar:externalRequests:discordGames is on. Members the handlers call are
    /// internal: a private nested member is not visible to its enclosing type.
    /// </summary>
    private static class GameCatalog
    {
        private const long TtlMs = 6 * 3_600_000;
        private static readonly Dictionary<string, string[]> ExecutableOses = new() { ["darwin"] = ["darwin"], ["win32"] = ["win32"], ["linux"] = ["linux", "win32"] };
        private static readonly Dictionary<string, int> PlatformIds = new() { ["win32"] = 0, ["linux"] = 6, ["darwin"] = 7 };
        private static readonly Dictionary<string, string> DistributorPlatforms = new()
        {
            ["steam"] = "desktop", ["epic"] = "desktop", ["battlenet"] = "desktop", ["uplay"] = "desktop",
            ["google_play"] = "mobile", ["app_store"] = "mobile", ["apple"] = "mobile",
            ["xbox"] = "console", ["playstation"] = "console", ["nintendo"] = "console",
        };
        private static readonly string[] PlatformOrder = ["desktop", "mobile", "console"];

        // fixture-backed: a two-game sample with the fields gamePlatformAvailability and toGame read.
        // Not Discord's catalog. Shipped so the routes answer when the external-requests switch is off.
        private const string FixtureJson = """
            [
              {"id":"900000000000000001","name":"Fixture Desktop","aliases":["Fixture"],"icon_hash":null,"cover_image_hash":null,"themes":[],"overlay":false,"hook":false,"executables":[{"name":"fixture.exe","os":"win32"}],"third_party_skus":[{"distributor":"steam"}]},
              {"id":"900000000000000002","name":"Fixture Mobile","aliases":[],"icon_hash":null,"cover_image_hash":null,"themes":[],"overlay":false,"hook":false,"executables":[{"name":"fixture.app","os":"ios"}],"third_party_skus":[{"distributor":"app_store"},{"distributor":"xbox"}]}
            ]
            """;

        private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
            { Timeout = TimeSpan.FromSeconds(20) };
        private static readonly SemaphoreSlim Gate = new(1, 1);
        private static GameIndex? remote;
        private static List<DetectableGame>? custom;
        private static Merged? merged;
        // minimalDetectables() (cdn.discordapp.com/detectables/{games,non-games}-v1.json) is what
        // GET /detectables/*.json would serve. That route is owned by Media/CdnAssetRoutes.cs, which this
        // batch must not edit. The fetch stays behind ExternalRequestPolicy.DiscordGames and is not called.

        internal readonly record struct DetectableGame(string Id, string Name, string[] Aliases, string? IconHash, string? CoverImageHash, string[] Themes, bool Overlay, bool OverlayWarn, bool OverlayCompatibilityHook, int OverlayMethods, bool Hook, JsonElement[] Executables, JsonElement[] Skus, JsonElement? Classification, JsonElement Raw)
        {
            // GET /games/detectable serves the raw catalog entry. Rows parsed from Discord or the
            // fixture keep their original JSON; a custom game (dbo.custom_games) has none, so it
            // takes customGameToDetectable()'s shape instead.
            internal object CatalogEntry() => Raw.ValueKind == JsonValueKind.Object ? Raw : new Dictionary<string, object?>
            {
                ["id"] = Id, ["name"] = Name, ["aliases"] = Aliases, ["executables"] = Array.Empty<object>(),
                ["icon_hash"] = IconHash, ["cover_image_hash"] = CoverImageHash, ["themes"] = Array.Empty<object>(),
                ["third_party_skus"] = Array.Empty<object>(), ["overlay"] = false, ["hook"] = false,
            };
        }

        internal sealed class GameIndex(DetectableGame[] games, long expires)
        {
            internal DetectableGame[] Games { get; } = games;
            internal Dictionary<string, DetectableGame> ById { get; } = games.ToDictionary(game => game.Id);
            internal long Expires { get; } = expires;
            internal Dictionary<string, ExecutableList> Lists { get; } = new();
        }

        private sealed record Merged(GameIndex Remote, List<DetectableGame> Custom, GameIndex Index);
        internal sealed record ExecutableList(string Etag, byte[] Body, byte[] Gzip);

        internal static async Task<GameIndex> LoadAsync(Request r)
        {
            var loaded = await LoadRemoteAsync(r);
            var local = await LoadCustomAsync(r);
            if (merged is not { } hit || !ReferenceEquals(hit.Remote, loaded) || !ReferenceEquals(hit.Custom, local))
                merged = hit = new Merged(loaded, local, new GameIndex([.. local, .. loaded.Games], loaded.Expires));
            return hit.Index;
        }

        private static string? customStamp;
        private static async Task<List<DetectableGame>> LoadCustomAsync(Request r)
        {
            List<DetectableGame> games;
            try
            {
                // dbo.custom_games (Database/0030_providers.sql). Re-read each call so admin POST/PATCH/DELETE
                // show up without a process restart; the previous list is reused when the rows did not change.
                if (await r.Scalar("SELECT OBJECT_ID(N'dbo.custom_games', N'U')") == null) games = [];
                else
                {
                    var rows = await r.Rows("SELECT id,name,aliases,icon_hash,cover_image_hash FROM dbo.custom_games ORDER BY name ASC");
                    games = rows.Select(row => new DetectableGame(
                        Convert.ToString(row["id"], CultureInfo.InvariantCulture) ?? "",
                        Convert.ToString(row["name"], CultureInfo.InvariantCulture) ?? "",
                        Aliases(row.TryGetValue("aliases", out var aliases) ? aliases : null),
                        row.TryGetValue("icon_hash", out var icon) ? icon as string : null,
                        row.TryGetValue("cover_image_hash", out var cover) ? cover as string : null,
                        [], false, false, false, 0, false, [], [], null, default)).ToList();
                }
            }
            catch (Microsoft.Data.SqlClient.SqlException) { games = []; }
            var stamp = string.Join("|", games.Select(game => string.Join("	", game.Id, game.Name, string.Join(",", game.Aliases), game.IconHash, game.CoverImageHash)));
            if (custom != null && customStamp == stamp) return custom;
            customStamp = stamp;
            return custom = games;
        }

        private static async Task<GameIndex> LoadRemoteAsync(Request r)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (remote is { } cached && cached.Expires > now) return cached;
            await Gate.WaitAsync(r.Ct);
            try
            {
                now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (remote is { } again && again.Expires > now) return again;
                var games = await FetchRemoteAsync(r);
                var ttl = games.Length > 0 ? TtlMs : 60_000;
                return remote = new GameIndex(games, now + ttl);
            }
            finally { Gate.Release(); }
        }

        private static async Task<DetectableGame[]> FetchRemoteAsync(Request r)
        {
            if (!ExternalRequestPolicy.Load(r.Http).DiscordGames) return Parse(FixtureJson);
            try
            {
                var text = await Http.GetStringAsync("https://discord.com/api/v10/games/detectable", r.Ct);
                var parsed = Parse(text);
                if (parsed.Length > 0 && parsed.All(game => game.Id.Length > 0 && game.Name.Length > 0)) return parsed;
            }
            catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException) { }
            return Parse(FixtureJson);
        }

        internal static async Task<DetectableGame[]> SearchAsync(Request r, string query, int limit = 10)
        {
            var q = query.Trim().ToLowerInvariant();
            if (q.Length == 0) return [];
            var scored = new List<(DetectableGame Game, int Score)>();
            foreach (var game in (await LoadAsync(r)).Games)
            {
                var names = new[] { game.Name }.Concat(game.Aliases).Select(name => name.ToLowerInvariant());
                var score = names.Any(name => name == q) ? 0 : names.Any(name => name.StartsWith(q, StringComparison.Ordinal)) ? 1 : names.Any(name => name.Contains(q, StringComparison.Ordinal)) ? 2 : -1;
                if (score >= 0) scored.Add((game, score));
            }
            return scored.OrderBy(item => item.Score).ThenBy(item => item.Game.Name.Length).Take(limit).Select(item => item.Game).ToArray();
        }

        internal static async Task<ExecutableList> ExecutablesAsync(Request r, string platform)
        {
            var loaded = await LoadAsync(r);
            if (!loaded.Lists.TryGetValue(platform, out var list))
            {
                var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Compact(loaded.Games, platform)));
                list = new ExecutableList("\"" + Convert.ToBase64String(SHA1.HashData(body)).TrimEnd('=').Replace('+', '-').Replace('/', '_') + "\"", body, Gzip(body));
                loaded.Lists[platform] = list;
            }
            return list;
        }

        // discord-oss games.ts gamePlatformAvailability: executable OS and third_party_skus[].distributor
        // fold onto desktop / mobile / console, returned in that order.
        internal static string[] PlatformAvailability(DetectableGame game)
        {
            var platforms = new HashSet<string>();
            foreach (var executable in game.Executables)
            {
                if (executable.ValueKind != JsonValueKind.Object || !executable.TryGetProperty("os", out var os) || os.ValueKind != JsonValueKind.String) continue;
                var name = os.GetString();
                if (name != null && PlatformIds.ContainsKey(name)) platforms.Add("desktop");
                if (name is "android" or "ios") platforms.Add("mobile");
            }
            foreach (var sku in game.Skus)
            {
                if (sku.ValueKind != JsonValueKind.Object || !sku.TryGetProperty("distributor", out var distributor) || distributor.ValueKind != JsonValueKind.String) continue;
                if (distributor.GetString() is string name && DistributorPlatforms.TryGetValue(name, out var platform)) platforms.Add(platform);
            }
            return PlatformOrder.Where(platforms.Contains).ToArray();
        }

        internal static Dictionary<string, object?> ToGame(DetectableGame game, string? cdn = null)
        {
            var media = new Dictionary<string, object?>();
            void Art(string key, string? hash)
            {
                if (string.IsNullOrEmpty(hash) || string.IsNullOrEmpty(cdn)) return;
                media[key] = new Dictionary<string, object?> { ["type"] = "url", ["value"] = cdn.TrimEnd('/') + "/app-icons/" + game.Id + "/" + hash + ".png?size=1024" };
            }
            Art("icon", game.IconHash);
            Art("cover", game.CoverImageHash);
            var row = new Dictionary<string, object?>
            {
                ["id"] = game.Id, ["name"] = game.Name, ["description"] = "", ["aliases"] = game.Aliases,
                ["executables"] = game.Executables, ["overlay"] = game.Overlay, ["overlay_warn"] = game.OverlayWarn,
                ["overlay_compatibility_hook"] = game.OverlayCompatibilityHook, ["overlay_methods"] = game.OverlayMethods,
                ["hook"] = game.Hook, ["third_party_skus"] = Array.Empty<object>(), ["themes"] = game.Themes,
                ["genres"] = Array.Empty<object>(),
                ["platforms"] = game.Executables.Select(executable => executable.ValueKind == JsonValueKind.Object && executable.TryGetProperty("os", out var os) && os.ValueKind == JsonValueKind.String && PlatformIds.TryGetValue(os.GetString() ?? "", out var id) ? (int?)id : null).Where(id => id != null).Select(id => id!.Value).Distinct().ToArray(),
                ["platform_availability"] = PlatformAvailability(game),
                ["websites"] = Array.Empty<object>(), ["companies"] = Array.Empty<object>(), ["linked_applications"] = Array.Empty<object>(),
                // icon/cover are omitted when the hash is absent: JSON.stringify drops undefined.
                ["media"] = media,
                ["game_flags"] = 0,
                // No review/OpenCritic/Steam provider is configured on this instance.
                ["first_release_date"] = null, ["steam_release_status"] = null, ["reviews"] = null, ["opencritic_url"] = null,
            };
            if (game.Classification is JsonElement classification) row["content_classification"] = classification;
            return row;
        }

        // Application.ts detectableGameApplication. cover_image and content_classification are omitted when absent.
        // platform_availability is not part of this object; it belongs on GET /api/games and autocomplete.
        internal static Dictionary<string, object?> AsPublicApplication(DetectableGame game)
        {
            var row = new Dictionary<string, object?>
            {
                ["id"] = game.Id, ["name"] = game.Name, ["icon"] = game.IconHash, ["description"] = "", ["summary"] = "",
                ["type"] = 5, ["flags"] = 0, ["hook"] = game.Hook, ["aliases"] = game.Aliases, ["executables"] = game.Executables,
                ["third_party_skus"] = game.Skus, ["overlay"] = game.Overlay, ["overlay_warn"] = game.OverlayWarn,
                ["overlay_compatibility_hook"] = game.OverlayCompatibilityHook, ["overlay_methods"] = game.OverlayMethods,
                ["themes"] = game.Themes, ["verify_key"] = "", ["tags"] = Array.Empty<string>(),
                ["integration_types_config"] = new Dictionary<string, object?>(),
                ["is_monetized"] = false, ["is_verified"] = false, ["is_discoverable"] = false, ["storefront_available"] = false,
            };
            if (game.CoverImageHash != null) row["cover_image"] = game.CoverImageHash;
            if (game.Classification is JsonElement classification) row["content_classification"] = classification;
            return row;
        }

        private static object[] Compact(DetectableGame[] games, string platform)
        {
            var oses = ExecutableOses[platform];
            return games.Select(game =>
            {
                var executables = game.Executables.Select(entry =>
                {
                    if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String) return null;
                    if (entry.TryGetProperty("is_launcher", out var launcher) && launcher.ValueKind == JsonValueKind.True) return null;
                    if (entry.TryGetProperty("os", out var os) && os.ValueKind == JsonValueKind.String && !oses.Contains(os.GetString())) return null;
                    var arguments = entry.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.String ? args.GetString() : null;
                    return (object)(string.IsNullOrEmpty(arguments)
                        ? new Dictionary<string, object?> { ["name"] = name.GetString() }
                        : new Dictionary<string, object?> { ["name"] = name.GetString(), ["arguments"] = arguments });
                }).Where(entry => entry != null).ToArray();
                var row = new Dictionary<string, object?> { ["id"] = game.Id, ["name"] = game.Name };
                if (game.Aliases.Length > 0) row["aliases"] = game.Aliases;
                if (executables.Length > 0) row["executables"] = executables;
                return (object)row;
            }).ToArray();
        }

        private static DetectableGame[] Parse(string json)
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return [];
            return document.RootElement.EnumerateArray().Select(element =>
            {
                var raw = element.Clone();
                string Text(string name) => raw.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
                bool Flag(string name, bool fallback) => raw.TryGetProperty(name, out var value) ? value.ValueKind == JsonValueKind.True : fallback;
                return new DetectableGame(Text("id"), Text("name"), Aliases(raw, "aliases"),
                    NullableText(raw, "icon_hash"), NullableText(raw, "cover_image_hash"),
                    Aliases(raw, "themes"), Flag("overlay", false), Flag("overlay_warn", false), Flag("overlay_compatibility_hook", false),
                    raw.TryGetProperty("overlay_methods", out var methods) && methods.ValueKind == JsonValueKind.Number && methods.TryGetInt32(out var count) ? count : 0,
                    Flag("hook", true), ArrayOf(raw, "executables"), ArrayOf(raw, "third_party_skus"),
                    raw.TryGetProperty("content_classification", out var classification) ? classification : null, raw);
            }).Where(game => game.Id.Length > 0 && game.Name.Length > 0).ToArray();
        }

        private static string? NullableText(JsonElement raw, string name) => raw.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        private static string[] Aliases(object? value) => value is JsonElement element ? Aliases(element) : value is string text ? Aliases(JsonDocument.Parse(text).RootElement) : [];
        private static string[] Aliases(JsonElement raw, string name) => raw.TryGetProperty(name, out var value) ? Aliases(value) : [];
        private static string[] Aliases(JsonElement value) => value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!.Trim()).Where(item => item.Length > 0).Distinct().ToArray() : [];
        private static JsonElement[] ArrayOf(JsonElement raw, string name) => raw.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Select(item => item.Clone()).ToArray() : [];

        private static byte[] Gzip(byte[] body)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true)) gzip.Write(body);
            return output.ToArray();
        }
    }
}
