// SPDX-License-Identifier: AGPL-3.0-or-later
// Admin store catalogue shape from discord-oss e9d908f3
// src/api/routes/admin/store/index.ts and store/catalog.ts.
//
// Pack, item and builtin-override rows live in dbo.store_packs / store_items / store_hidden_packs
// (Database/0036_store_catalog.sql). GET / returns those rows plus the Orbs builtin category.
// POST/PATCH/DELETE are AdminStoreWrites; sticker POST/PATCH are AdminStickerWrites.
// unverified: custom packs are not merged into the public collectibles catalogue.
using System.Text.Json;

namespace Spacebar.Server;

public static partial class AdminCommerce
{
    // store.ts NAMEPLATE_PALETTES / EFFECT_* / FRAME_*.
    private static readonly string[] Palettes = ["crimson", "berry", "sky", "teal", "forest", "bubble_gum", "violet", "cobalt", "clover", "lemon", "white", "black"];
    private const int EffectWidth = 450;
    private const int EffectHeight = 880;
    private const int FrameInnerWidth = 1200;
    private const int FrameOverflow = 56;

    public static void Map(WebApplication app)
    {
        // Handlers live in AdminStoreWrites.cs and AdminStickerWrites.cs. Do not replace these with 501 stubs.
        MapStoreAndStickers(app);
    }

    private static partial void MapStoreAndStickers(WebApplication app);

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
            SELECT p.id, p.name, p.description, p.cover_sticker_id, p.cover_sticker_fk_id, p.position, p.hidden,
                   s.id, s.name, s.description, s.tags, s.format_type, s.sort_value, s.pack_upload, s.version
            FROM dbo.sticker_packs p
            LEFT JOIN dbo.stickers s ON s.pack_id = p.id
            ORDER BY p.position, p.id, s.sort_value, s.id;
            """, null);
        var packs = new List<Pack>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetInt64(0);
            if (packs.Count == 0 || packs[^1].Id != id)
            {
                var cover = reader.IsDBNull(3) ? null : reader.GetString(3);
                if (cover == null && !reader.IsDBNull(4)) cover = AccountSql.Id(reader.GetInt64(4));
                packs.Add(new Pack(id, reader.GetString(1), reader.IsDBNull(2) ? "" : reader.GetString(2), cover, reader.GetInt32(5), reader.GetBoolean(6)));
            }
            if (!reader.IsDBNull(7))
            {
                var stickerId = AccountSql.Id(reader.GetInt64(7));
                packs[^1].Stickers.Add(new
                {
                    id = stickerId,
                    pack_id = AccountSql.Id(id),
                    name = reader.GetString(8),
                    description = reader.IsDBNull(9) ? "" : reader.GetString(9),
                    tags = reader.IsDBNull(10) ? "" : reader.GetString(10),
                    format_type = reader.GetInt32(11),
                    sort_value = reader.IsDBNull(12) ? 0 : reader.GetInt32(12),
                    uploaded = reader.GetBoolean(13),
                    url = settings.Cdn.TrimEnd('/') + "/stickers/" + stickerId + "?v=" + reader.GetInt64(14).ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
            }
        }
        return Results.Json(new
        {
            packs = packs.Select(pack => new
            {
                id = AccountSql.Id(pack.Id), name = pack.Name, description = pack.Description,
                position = pack.Position, hidden = pack.Hidden, cover_sticker_id = pack.Cover, stickers = pack.Stickers,
            }),
            import_enabled = configuration.GetValue("Spacebar:externalRequests:discordStickerPacks", false),
            limits = new { packs = 500, stickers_per_pack = 200, file_bytes = 4 * 1024 * 1024 },
        });
    }

    private static async Task<IResult> DeleteStickerPack(long packId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var tx = (Microsoft.Data.SqlClient.SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var exists = AccountSql.Command(db, "SELECT 1 FROM dbo.sticker_packs WITH (UPDLOCK, HOLDLOCK) WHERE id=@id;", tx, ("id", packId));
        if (await exists.ExecuteScalarAsync(ct) is null) return Missing("Unknown sticker pack");
        var ids = new List<long>();
        await using (var read = AccountSql.Command(db, "SELECT id FROM dbo.stickers WHERE pack_id=@id;", tx, ("id", packId)))
        await using (var reader = await read.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) ids.Add(reader.GetInt64(0));
        // The cover foreign key points at a sticker, so it has to be cleared before the stickers go.
        await using (var cover = AccountSql.Command(db, "UPDATE dbo.sticker_packs SET cover_sticker_id=NULL, cover_sticker_fk_id=NULL WHERE id=@id;", tx, ("id", packId)))
            await cover.ExecuteNonQueryAsync(ct);
        await using var stickers = AccountSql.Command(db, "DELETE FROM dbo.stickers WHERE pack_id=@id;", tx, ("id", packId));
        await stickers.ExecuteNonQueryAsync(ct);
        await using var pack = AccountSql.Command(db, "DELETE FROM dbo.sticker_packs WHERE id=@id;", tx, ("id", packId));
        await pack.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        await DeleteStickerFiles(http, ids, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteSticker(long packId, long stickerId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var tx = (Microsoft.Data.SqlClient.SqlTransaction)await db.BeginTransactionAsync(ct);
        var idText = AccountSql.Id(stickerId);
        await using (var cover = AccountSql.Command(db, """
            UPDATE dbo.sticker_packs
            SET cover_sticker_id=NULL, cover_sticker_fk_id=NULL
            WHERE cover_sticker_fk_id=@id OR cover_sticker_id=@text;
            """, tx, ("id", stickerId), ("text", idText)))
            await cover.ExecuteNonQueryAsync(ct);
        await using var cmd = AccountSql.Command(db, "DELETE FROM dbo.stickers WHERE id=@id AND pack_id=@pack;", tx, ("id", stickerId), ("pack", packId));
        if (await cmd.ExecuteNonQueryAsync(ct) == 0) return Missing("Unknown sticker");
        await tx.CommitAsync(ct);
        await DeleteStickerFiles(http, [stickerId], ct);
        return Results.NoContent();
    }

    private static Task DeleteStickerFiles(HttpContext http, IReadOnlyList<long> ids, CancellationToken ct) => Task.CompletedTask;

    private sealed class Pack(long id, string name, string description, string? cover, int position, bool hidden)
    {
        internal long Id { get; } = id;
        internal string Name { get; } = name;
        internal string Description { get; } = description;
        internal string? Cover { get; } = cover;
        internal int Position { get; } = position;
        internal bool Hidden { get; } = hidden;
        internal List<object> Stickers { get; } = [];
    }
}
