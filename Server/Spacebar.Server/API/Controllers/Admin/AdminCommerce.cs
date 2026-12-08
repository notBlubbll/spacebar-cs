// SPDX-License-Identifier: AGPL-3.0-or-later
// Admin store catalogue shape from discord-oss e9d908f3
// src/api/routes/admin/store/index.ts and store/catalog.ts.
//
// This port has no dbo.store_packs / store_items / store_hidden_packs and no Collectibles
// catalogue engine (see Admin/AdminSystem.cs collectibles). The reads therefore return the
// upstream envelopes with an empty pack/item list plus the palette and art-size constants
// the admin UI needs (src/api/util/utility/store.ts). Creating or editing packs needs those
// tables; the mutations are not registered here.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Spacebar.Server;

public static class AdminCommerce
{
    // store.ts NAMEPLATE_PALETTES / EFFECT_* / FRAME_*.
    private static readonly string[] Palettes = ["crimson", "berry", "sky", "teal", "forest", "bubble_gum", "violet", "cobalt", "clover", "lemon", "white", "black"];
    private const int EffectWidth = 450;
    private const int EffectHeight = 880;
    private const int FrameInnerWidth = 1200;
    private const int FrameOverflow = 56;

    public static void Map(WebApplication app)
    {
        var store = app.MapGroup("/api/admin/store").AddEndpointFilter(InstanceEndpoints.RequireSession);
        store.MapGet("/", (Delegate)Index).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        store.MapGet("/catalog", (Delegate)Catalog).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ViewUsers));
        // No store_items / store_packs tables exist, so a delete is the same 404 findOneOrFail gives upstream.
        store.MapDelete("/items/{itemId}", () => Missing("Unknown store item")).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        store.MapDelete("/packs/{packId}", () => Missing("Unknown store pack")).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));

        var games = app.MapGroup("/api/admin/games").AddEndpointFilter(InstanceEndpoints.RequireSession);
        games.MapGet("/", (Delegate)ListGames).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        games.MapDelete("/{gameId:long}", (Delegate)DeleteGame).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));

        var packs = app.MapGroup("/api/admin/sticker-packs").AddEndpointFilter(InstanceEndpoints.RequireSession);
        packs.MapGet("/", (Delegate)ListStickerPacks).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        packs.MapDelete("/{packId:long}", (Delegate)DeleteStickerPack).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        packs.MapDelete("/{packId:long}/stickers/{stickerId:long}", (Delegate)DeleteSticker).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
    }

    private static IResult Missing(string message) => Results.Json(new { code = 0, message }, statusCode: 404);

    private static async Task<IResult> ListGames(SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, "SELECT id, name, aliases, icon_hash, cover_image_hash, created_at FROM dbo.custom_games ORDER BY name ASC;", null);
        var games = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            games.Add(new
            {
                id = AccountSql.Id(reader.GetInt64(0)),
                name = reader.GetString(1),
                aliases = JsonSerializer.Deserialize<string[]>(reader.GetString(2)) ?? Array.Empty<string>(),
                icon_hash = reader.IsDBNull(3) ? null : reader.GetString(3),
                cover_image_hash = reader.IsDBNull(4) ? null : reader.GetString(4),
                created_at = reader.GetDateTime(5),
            });
        return Results.Json(games);
    }

    private static async Task<IResult> DeleteGame(long gameId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, "DELETE FROM dbo.custom_games WHERE id=@id;", null, ("id", gameId));
        return await cmd.ExecuteNonQueryAsync(ct) == 0 ? Missing("Unknown game") : Results.NoContent();
    }

    private static async Task<IResult> ListStickerPacks(HttpContext http, SpacebarDatabase database, InstanceSettings settings, IConfiguration configuration, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, """
            SELECT p.id, p.name, p.description, p.cover_sticker_id,
                   s.id, s.name, s.description, s.tags, s.format_type
            FROM dbo.sticker_packs p
            LEFT JOIN dbo.stickers s ON s.pack_id = p.id
            ORDER BY p.id, s.id;
            """, null);
        var packs = new List<Pack>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetInt64(0);
            if (packs.Count == 0 || packs[^1].Id != id)
                packs.Add(new Pack(id, reader.GetString(1), reader.IsDBNull(2) ? "" : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
            if (!reader.IsDBNull(4))
                packs[^1].Stickers.Add(new
                {
                    id = AccountSql.Id(reader.GetInt64(4)),
                    name = reader.GetString(5),
                    description = reader.IsDBNull(6) ? "" : reader.GetString(6),
                    tags = reader.IsDBNull(7) ? "" : reader.GetString(7),
                    format_type = reader.GetInt32(8),
                    url = settings.Cdn.TrimEnd('/') + "/stickers/" + AccountSql.Id(reader.GetInt64(4)),
                });
        }
        return Results.Json(new
        {
            packs = packs.Select(pack => new
            {
                id = AccountSql.Id(pack.Id), name = pack.Name, description = pack.Description,
                position = 0, hidden = false, cover_sticker_id = pack.Cover, stickers = pack.Stickers,
            }),
            import_enabled = configuration.GetValue("Spacebar:externalRequests:discordStickerPacks", false),
            limits = new { packs = 500, stickers_per_pack = 200, file_bytes = 4 * 1024 * 1024 },
        });
    }

    private static async Task<IResult> DeleteStickerPack(long packId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var tx = db.BeginTransaction();
        await using var exists = AccountSql.Command(db, "SELECT 1 FROM dbo.sticker_packs WITH (UPDLOCK, HOLDLOCK) WHERE id=@id;", tx, ("id", packId));
        if (await exists.ExecuteScalarAsync(ct) is null) return Missing("Unknown sticker pack");
        await using var stickers = AccountSql.Command(db, "DELETE FROM dbo.stickers WHERE pack_id=@id;", tx, ("id", packId));
        await stickers.ExecuteNonQueryAsync(ct);
        await using var pack = AccountSql.Command(db, "DELETE FROM dbo.sticker_packs WHERE id=@id;", tx, ("id", packId));
        await pack.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteSticker(long packId, long stickerId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, "DELETE FROM dbo.stickers WHERE id=@id AND pack_id=@pack;", null, ("id", stickerId), ("pack", packId));
        return await cmd.ExecuteNonQueryAsync(ct) == 0 ? Missing("Unknown sticker") : Results.NoContent();
    }

    private sealed class Pack(long id, string name, string description, string? cover)
    {
        internal long Id { get; } = id;
        internal string Name { get; } = name;
        internal string Description { get; } = description;
        internal string? Cover { get; } = cover;
        internal List<object> Stickers { get; } = [];
    }

    private static IResult Index() => Results.Json(new
    {
        packs = Array.Empty<object>(),
        builtin = CommunityEndpoints.BuiltinStorePacks(),
        palettes = Palettes,
        sizes = new
        {
            effect = new { width = EffectWidth, height = EffectHeight },
            frame = new { width = FrameInnerWidth + FrameOverflow * 2, inner_width = FrameInnerWidth },
        },
    });

    // catalog.ts caches the JSON body and answers with its sha256 ETag.
    private static IResult Catalog(HttpContext http)
    {
        var body = JsonSerializer.Serialize(new { items = Array.Empty<object>() });
        var etag = "\"" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(body))).TrimEnd('=').Replace('+', '-').Replace('/', '_') + "\"";
        http.Response.Headers.CacheControl = "private, no-cache";
        http.Response.Headers.ETag = etag;
        return Results.Text(body, "application/json; charset=utf-8");
    }
}
