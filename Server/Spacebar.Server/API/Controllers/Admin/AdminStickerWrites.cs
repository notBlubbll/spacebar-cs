// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss 5ca66ac3 admin sticker writes:
//   src/api/routes/admin/sticker-packs/index.ts                  POST /api/admin/sticker-packs
//   src/api/routes/admin/sticker-packs/#pack_id/index.ts         PATCH
//   src/api/routes/admin/sticker-packs/#pack_id/stickers.ts      POST/PATCH
//   src/api/util/utility/StickerPacks.ts                         limits, art, serialization
// Games POST/PATCH already live on Community/Games.cs. These are the sticker writes that were not mounted.
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Spacebar.Server;

public static partial class AdminCommerce
{
    private const int StickerPackLimit = 500;
    private const int StickersPerPack = 200;
    private const int StickerFileBytes = 4 * 1024 * 1024;
    private static readonly Regex StickerDataUri = new(@"^data:([\w.+/-]*);base64,([a-z0-9+/]+={0,2})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LottieOutside = new(@"https?:|^(?://|file:|ftp:)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LottieEmbedded = new(@"^data:image/(?:png|jpeg|gif|webp);base64,[a-z0-9+/]+={0,2}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static async Task<IResult> CreateStickerPack(JsonElement body, SpacebarDatabase database, SpacebarSnowflake snowflakes, InstanceSettings settings, CancellationToken ct)
    {
        if (!StoreObject(body, out var error)) return error!;
        if (!TryStoreString(body, "name", true, false, 1, 100, out var name, out _, out error)) return error!;
        if (!TryStoreString(body, "description", false, false, 0, 500, out var description, out var hasDescription, out error)) return error!;
        if (!TryStoreInt(body, "position", false, false, int.MinValue, int.MaxValue, out var position, out var hasPosition, out error)) return error!;
        if (!TryStoreBool(body, "hidden", false, out var hidden, out var hasHidden, out error)) return error!;
        name = name!.Trim();
        if (name.Length == 0) return StoreFail(400, "A pack needs a name");
        await using var db = await database.OpenAsync(ct);
        await using var tx = (Microsoft.Data.SqlClient.SqlTransaction)await db.BeginTransactionAsync(ct);
        await using (var count = AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.sticker_packs WITH (UPDLOCK, HOLDLOCK);", tx))
            if ((int)(await count.ExecuteScalarAsync(ct))! >= StickerPackLimit)
                return StoreFail(400, "An instance holds up to " + StickerPackLimit.ToString(CultureInfo.InvariantCulture) + " sticker packs");
        var id = snowflakes.Next();
        var text = hasDescription ? description!.Trim() : "";
        await using var insert = AccountSql.Command(db, """
            INSERT dbo.sticker_packs (id, name, description, position, hidden)
            VALUES (@id, @name, @description, @position, @hidden);
            """, tx, ("id", id), ("name", name), ("description", text.Length == 0 ? DBNull.Value : text),
            ("position", hasPosition ? position!.Value : 0), ("hidden", hasHidden && hidden));
        await insert.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Json(await ReadAdminPack(database, id, settings, ct), StoreJson, statusCode: 201);
    }

    private static async Task<IResult> PatchStickerPack(long packId, JsonElement body, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        if (!StoreObject(body, out var error)) return error!;
        if (!TryStoreString(body, "name", false, false, 1, 100, out var name, out var hasName, out error)) return error!;
        if (!TryStoreString(body, "description", false, false, 0, 500, out var description, out var hasDescription, out error)) return error!;
        if (!TryStoreInt(body, "position", false, false, int.MinValue, int.MaxValue, out var position, out var hasPosition, out error)) return error!;
        if (!TryStoreBool(body, "hidden", false, out var hidden, out var hasHidden, out error)) return error!;
        string? cover = null;
        var clearCover = false;
        var hasCover = false;
        if (body.TryGetProperty("cover_sticker_id", out var coverElement))
        {
            hasCover = true;
            if (coverElement.ValueKind == JsonValueKind.Null) clearCover = true;
            else if (coverElement.ValueKind != JsonValueKind.String || !StoreSnowflake(coverElement.GetString(), out _))
                return StoreSchema("cover_sticker_id", "pattern", "must match pattern \"^[0-9]{1,20}$\"");
            else cover = coverElement.GetString();
        }
        if (hasName && name!.Trim().Length == 0) return StoreFail(400, "A pack needs a name");
        await using var db = await database.OpenAsync(ct);
        await using var tx = (Microsoft.Data.SqlClient.SqlTransaction)await db.BeginTransactionAsync(ct);
        await using (var exists = AccountSql.Command(db, "SELECT 1 FROM dbo.sticker_packs WITH (UPDLOCK, HOLDLOCK) WHERE id=@id;", tx, ("id", packId)))
            if (await exists.ExecuteScalarAsync(ct) is null) return Missing("Unknown sticker pack");
        if (hasCover && !clearCover)
        {
            await using var sticker = AccountSql.Command(db, "SELECT 1 FROM dbo.stickers WHERE id=@id AND pack_id=@pack;", tx, ("id", long.Parse(cover!, CultureInfo.InvariantCulture)), ("pack", packId));
            if (await sticker.ExecuteScalarAsync(ct) is null) return StoreFail(400, "The cover has to be a sticker in this pack");
        }
        await using var update = AccountSql.Command(db, """
            UPDATE dbo.sticker_packs
            SET name = CASE WHEN @setName = 1 THEN @name ELSE name END,
                description = CASE WHEN @setDescription = 1 THEN @description ELSE description END,
                position = CASE WHEN @setPosition = 1 THEN @position ELSE position END,
                hidden = CASE WHEN @setHidden = 1 THEN @hidden ELSE hidden END,
                cover_sticker_id = CASE WHEN @setCover = 1 THEN @cover ELSE cover_sticker_id END,
                cover_sticker_fk_id = CASE WHEN @setCover = 1 THEN @coverId ELSE cover_sticker_fk_id END
            WHERE id = @id;
            """, tx,
            ("setName", hasName), ("name", hasName ? name!.Trim() : ""),
            ("setDescription", hasDescription), ("description", (object?)(hasDescription && description!.Trim().Length > 0 ? description.Trim() : null) ?? DBNull.Value),
            ("setPosition", hasPosition), ("position", hasPosition ? position!.Value : 0),
            ("setHidden", hasHidden), ("hidden", hasHidden && hidden),
            ("setCover", hasCover), ("cover", (object?)(clearCover ? null : cover) ?? DBNull.Value),
            ("coverId", (object?)(clearCover || cover == null ? null : long.Parse(cover, CultureInfo.InvariantCulture)) ?? DBNull.Value),
            ("id", packId));
        await update.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Json(await ReadAdminPack(database, packId, settings, ct), StoreJson);
    }

    private static async Task<IResult> CreatePackSticker(long packId, JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, InstanceSettings settings, CancellationToken ct)
    {
        if (!StoreObject(body, out var error)) return error!;
        if (!TryStoreString(body, "name", true, false, 2, 30, out var name, out _, out error)) return error!;
        if (!TryStoreString(body, "description", false, false, 0, 100, out var description, out var hasDescription, out error)) return error!;
        if (!TryStoreString(body, "tags", false, false, 0, 200, out var tags, out var hasTags, out error)) return error!;
        if (!TryStoreString(body, "file_data", true, false, 1, int.MaxValue, out var file, out _, out error)) return error!;
        if (!TryStoreInt(body, "sort_value", false, false, int.MinValue, int.MaxValue, out var sort, out var hasSort, out error)) return error!;
        name = StickerName(name!, out error);
        if (error != null) return error;
        await using var db = await database.OpenAsync(ct);
        await using var tx = (Microsoft.Data.SqlClient.SqlTransaction)await db.BeginTransactionAsync(ct);
        await using (var exists = AccountSql.Command(db, "SELECT 1 FROM dbo.sticker_packs WITH (UPDLOCK, HOLDLOCK) WHERE id=@id;", tx, ("id", packId)))
            if (await exists.ExecuteScalarAsync(ct) is null) return Missing("Unknown sticker pack");
        await using (var count = AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.stickers WITH (UPDLOCK, HOLDLOCK) WHERE pack_id=@id;", tx, ("id", packId)))
            if ((int)(await count.ExecuteScalarAsync(ct))! >= StickersPerPack)
                return StoreFail(400, "A pack holds up to " + StickersPerPack.ToString(CultureInfo.InvariantCulture) + " stickers");
        var id = snowflakes.Next();
        var format = await SaveStickerArt(http, id, file!, ct);
        if (format.Error != null) return format.Error;
        if (!hasSort)
        {
            await using var last = AccountSql.Command(db, "SELECT MAX(sort_value) FROM dbo.stickers WHERE pack_id=@id;", tx, ("id", packId));
            var current = await last.ExecuteScalarAsync(ct);
            var next = current is int value ? Math.Min(value + 1L, int.MaxValue) : 0L;
            sort = (int)next;
            hasSort = true;
        }
        try
        {
            var text = hasDescription ? description!.Trim() : "";
            await using var insert = AccountSql.Command(db, """
                INSERT dbo.stickers (id, name, description, available, tags, pack_id, type, format_type, sort_value, pack_upload, version)
                VALUES (@id, @name, @description, 1, @tags, @pack, 1, @format, @sort, 1, 0);
                """, tx, ("id", id), ("name", name), ("description", text.Length == 0 ? DBNull.Value : text),
                ("tags", hasTags ? tags!.Trim() : ""), ("pack", packId), ("format", format.Format), ("sort", sort!.Value));
            await insert.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await DeleteStickerFiles(http, [id], ct);
            throw;
        }
        return Results.Json(await ReadAdminSticker(database, id, settings, ct), StoreJson, statusCode: 201);
    }

    private static async Task<IResult> PatchPackSticker(long packId, long stickerId, JsonElement body, HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        if (!StoreObject(body, out var error)) return error!;
        if (!TryStoreString(body, "name", false, false, 2, 30, out var name, out var hasName, out error)) return error!;
        if (!TryStoreString(body, "description", false, false, 0, 100, out var description, out var hasDescription, out error)) return error!;
        if (!TryStoreString(body, "tags", false, false, 0, 200, out var tags, out var hasTags, out error)) return error!;
        if (!TryStoreString(body, "file_data", false, false, 1, int.MaxValue, out var file, out var hasFile, out error)) return error!;
        if (!TryStoreInt(body, "sort_value", false, false, int.MinValue, int.MaxValue, out var sort, out var hasSort, out error)) return error!;
        if (!TryStoreString(body, "pack_id", false, false, 1, 20, out var destinationText, out var hasDestination, out error)) return error!;
        if (hasName)
        {
            name = StickerName(name!, out error);
            if (error != null) return error;
        }
        await using var db = await database.OpenAsync(ct);
        await using var tx = (Microsoft.Data.SqlClient.SqlTransaction)await db.BeginTransactionAsync(ct);
        long currentPack;
        await using (var read = AccountSql.Command(db, "SELECT pack_id FROM dbo.stickers WITH (UPDLOCK, HOLDLOCK) WHERE id=@id AND pack_id=@pack;", tx, ("id", stickerId), ("pack", packId)))
        {
            var found = await read.ExecuteScalarAsync(ct);
            if (found is not long pack) return Missing("Unknown sticker");
            currentPack = pack;
        }
        long? destination = null;
        if (hasDestination && !StoreSnowflake(destinationText, out var parsed)) return StoreFail(400, "pack_id must be a sticker pack id");
        else if (hasDestination) destination = long.Parse(destinationText!, CultureInfo.InvariantCulture);
        var moving = destination != null && destination != currentPack;
        if (moving)
        {
            await using var exists = AccountSql.Command(db, "SELECT 1 FROM dbo.sticker_packs WHERE id=@id;", tx, ("id", destination!.Value));
            if (await exists.ExecuteScalarAsync(ct) is null) return StoreFail(404, "The destination pack does not exist");
            await using var count = AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.stickers WITH (UPDLOCK, HOLDLOCK) WHERE pack_id=@id;", tx, ("id", destination.Value));
            if ((int)(await count.ExecuteScalarAsync(ct))! >= StickersPerPack)
                return StoreFail(400, "A pack holds up to " + StickersPerPack.ToString(CultureInfo.InvariantCulture) + " stickers");
            if (!hasSort)
            {
                await using var last = AccountSql.Command(db, "SELECT MAX(sort_value) FROM dbo.stickers WHERE pack_id=@id;", tx, ("id", destination.Value));
                var current = await last.ExecuteScalarAsync(ct);
                sort = current is int value ? (int)Math.Min(value + 1L, int.MaxValue) : 0;
                hasSort = true;
            }
            var textId = AccountSql.Id(stickerId);
            await using var cover = AccountSql.Command(db, """
                UPDATE dbo.sticker_packs
                SET cover_sticker_id=NULL, cover_sticker_fk_id=NULL
                WHERE cover_sticker_fk_id=@id OR cover_sticker_id=@text;
                """, tx, ("id", stickerId), ("text", textId));
            await cover.ExecuteNonQueryAsync(ct);
        }
        int? format = null;
        if (hasFile)
        {
            var saved = await SaveStickerArt(http, stickerId, file!, ct);
            if (saved.Error != null) return saved.Error;
            format = saved.Format;
        }
        var descriptionText = hasDescription ? description!.Trim() : "";
        await using var update = AccountSql.Command(db, """
            UPDATE dbo.stickers
            SET name = CASE WHEN @setName = 1 THEN @name ELSE name END,
                description = CASE WHEN @setDescription = 1 THEN @description ELSE description END,
                tags = CASE WHEN @setTags = 1 THEN @tags ELSE tags END,
                sort_value = CASE WHEN @setSort = 1 THEN @sort ELSE sort_value END,
                pack_id = CASE WHEN @setPack = 1 THEN @pack ELSE pack_id END,
                format_type = CASE WHEN @setFormat = 1 THEN @format ELSE format_type END
            WHERE id = @id;
            """, tx,
            ("setName", hasName), ("name", hasName ? name : ""),
            ("setDescription", hasDescription), ("description", (object?)(hasDescription && descriptionText.Length > 0 ? descriptionText : null) ?? DBNull.Value),
            ("setTags", hasTags), ("tags", hasTags ? tags!.Trim() : ""),
            ("setSort", hasSort), ("sort", hasSort ? sort!.Value : 0),
            ("setPack", moving), ("pack", destination ?? currentPack),
            ("setFormat", format != null), ("format", format ?? 0),
            ("id", stickerId));
        await update.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Json(await ReadAdminSticker(database, stickerId, settings, ct), StoreJson);
    }

    private static string? StickerName(string value, out IResult? error)
    {
        var name = value.Trim();
        error = name.Length < 2 ? StoreFail(400, "A sticker name needs at least 2 characters") : null;
        return error == null ? name : null;
    }

    private readonly record struct StickerArt(int Format, IResult? Error);

    private static async Task<StickerArt> SaveStickerArt(HttpContext http, long id, string dataUri, CancellationToken ct)
    {
        var match = StickerDataUri.Match(dataUri);
        if (!match.Success) return new StickerArt(0, StoreFail(400, "file_data must be a base64 data: URI"));
        byte[] bytes;
        try { bytes = Convert.FromBase64String(match.Groups[2].Value); }
        catch (FormatException) { return new StickerArt(0, StoreFail(400, "file_data must be a base64 data: URI")); }
        if (bytes.Length > StickerFileBytes) return new StickerArt(0, StoreFail(400, "Sticker artwork has to be 4 MiB or smaller"));
        var format = StickerFormat(bytes);
        if (format.Error != null) return new StickerArt(0, format.Error);
        var store = new MediaStore(http.RequestServices.GetRequiredService<IConfiguration>(), http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath);
        await store.Write("stickers/" + AccountSql.Id(id), bytes, ct);
        return new StickerArt(format.Format, null);
    }

    private static StickerArt StickerFormat(byte[] bytes)
    {
        if (bytes.Length > 0 && bytes[0] == (byte)'{')
        {
            var error = Lottie(bytes);
            return error == null ? new StickerArt(3, null) : new StickerArt(0, error);
        }
        var mime = MediaContent.Detect(bytes).Mime;
        var format = mime switch
        {
            "image/png" => 1,
            "image/webp" => 1,
            "image/apng" => 2,
            "image/gif" => 4,
            _ => 0,
        };
        return format == 0 ? new StickerArt(0, StoreFail(400, "Sticker artwork has to be a PNG, APNG, GIF, WebP or Lottie JSON file")) : new StickerArt(format, null);
    }

    private static IResult? Lottie(byte[] bytes)
    {
        JsonElement animation;
        try { animation = JsonDocument.Parse(bytes).RootElement; }
        catch (JsonException) { return StoreFail(400, "Sticker artwork is not a valid Lottie file"); }
        if (animation.ValueKind != JsonValueKind.Object
            || !animation.TryGetProperty("layers", out var layers) || layers.ValueKind != JsonValueKind.Array
            || !animation.TryGetProperty("w", out var width) || width.ValueKind != JsonValueKind.Number || width.GetDouble() < 1
            || !animation.TryGetProperty("h", out var height) || height.ValueKind != JsonValueKind.Number || height.GetDouble() < 1
            || !animation.TryGetProperty("fr", out var rate) || rate.ValueKind != JsonValueKind.Number || rate.GetDouble() <= 0)
            return StoreFail(400, "Sticker artwork is not a valid Lottie file");
        var pending = new Stack<JsonElement>();
        pending.Push(animation);
        while (pending.Count > 0)
        {
            var value = pending.Pop();
            if (value.ValueKind == JsonValueKind.String && LottieOutside.IsMatch(value.GetString() ?? ""))
                return StoreFail(400, "A Lottie sticker can't load anything from another address");
            if (value.ValueKind == JsonValueKind.Object)
                foreach (var property in value.EnumerateObject()) pending.Push(property.Value);
            else if (value.ValueKind == JsonValueKind.Array)
                foreach (var item in value.EnumerateArray()) pending.Push(item);
        }
        if (animation.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            foreach (var asset in assets.EnumerateArray())
            {
                var folder = asset.TryGetProperty("u", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                var image = asset.TryGetProperty("p", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                if (!string.IsNullOrEmpty(folder) || (image != null && !LottieEmbedded.IsMatch(image)))
                    return StoreFail(400, "A Lottie sticker has to embed its images");
            }
        return null;
    }

    private static async Task DeleteStickerFiles(HttpContext http, IEnumerable<long> ids, CancellationToken ct)
    {
        var store = new MediaStore(http.RequestServices.GetRequiredService<IConfiguration>(), http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath);
        foreach (var id in ids)
            try { await store.DeleteAsync("stickers/" + AccountSql.Id(id), ct); }
            catch (BadHttpRequestException) { }
    }

    private static async Task<object> ReadAdminPack(SpacebarDatabase database, long id, InstanceSettings settings, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        string name, description;
        int position;
        bool hidden;
        string? cover;
        await using (var cmd = AccountSql.Command(db, """
            SELECT name, description, position, hidden, cover_sticker_id, cover_sticker_fk_id
            FROM dbo.sticker_packs WHERE id=@id;
            """, null, ("id", id)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return new { };
            name = reader.GetString(0);
            description = reader.IsDBNull(1) ? "" : reader.GetString(1);
            position = reader.GetInt32(2);
            hidden = reader.GetBoolean(3);
            cover = reader.IsDBNull(4) ? null : reader.GetString(4);
            if (cover == null && !reader.IsDBNull(5)) cover = AccountSql.Id(reader.GetInt64(5));
        }
        var stickers = new List<object>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT id, name, description, tags, format_type, sort_value, pack_upload, version
            FROM dbo.stickers WHERE pack_id=@id ORDER BY sort_value, id;
            """, null, ("id", id)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var text = AccountSql.Id(reader.GetInt64(0));
                stickers.Add(new
                {
                    id = text,
                    pack_id = AccountSql.Id(id),
                    name = reader.GetString(1),
                    description = reader.IsDBNull(2) ? "" : reader.GetString(2),
                    tags = reader.IsDBNull(3) ? "" : reader.GetString(3),
                    format_type = reader.GetInt32(4),
                    sort_value = reader.IsDBNull(5) ? 0 : reader.GetInt32(5),
                    uploaded = reader.GetBoolean(6),
                    url = settings.Cdn.TrimEnd('/') + "/stickers/" + text + "?v=" + reader.GetInt64(7).ToString(CultureInfo.InvariantCulture),
                });
            }
        return new
        {
            id = AccountSql.Id(id),
            name,
            description,
            position,
            hidden,
            cover_sticker_id = cover,
            stickers,
        };
    }

    private static async Task<object> ReadAdminSticker(SpacebarDatabase database, long id, InstanceSettings settings, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, """
            SELECT id, pack_id, name, description, tags, format_type, sort_value, pack_upload, version
            FROM dbo.stickers WHERE id=@id;
            """, null, ("id", id));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new { };
        var text = AccountSql.Id(reader.GetInt64(0));
        return new
        {
            id = text,
            pack_id = reader.IsDBNull(1) ? null : AccountSql.Id(reader.GetInt64(1)),
            name = reader.GetString(2),
            description = reader.IsDBNull(3) ? "" : reader.GetString(3),
            tags = reader.IsDBNull(4) ? "" : reader.GetString(4),
            format_type = reader.GetInt32(5),
            sort_value = reader.IsDBNull(6) ? 0 : reader.GetInt32(6),
            uploaded = reader.GetBoolean(7),
            url = settings.Cdn.TrimEnd('/') + "/stickers/" + text + "?v=" + reader.GetInt64(8).ToString(CultureInfo.InvariantCulture),
        };
    }
}