// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss 5ca66ac3 admin store writes:
//   src/api/routes/admin/store/packs/index.ts                         POST /api/admin/store/packs
//   src/api/routes/admin/store/packs/#pack_id/index.ts                PATCH/DELETE
//   src/api/routes/admin/store/packs/#pack_id/items.ts                POST .../items
//   src/api/routes/admin/store/items/#item_id.ts                      PATCH/DELETE
//   src/api/routes/admin/store/builtin/#sku_id.ts                     PATCH .../builtin/:sku
//   src/api/util/utility/store.ts                                     art, serialization, selection cleanup
// Schema failures are the route() AJV body (400 / 50035). Handler failures are HTTPError, whose
// code is the HTTP status. Deleting an item clears avatar_decoration_data, collectibles.nameplate
// and any profile_collectibles entry whose sku_id is the deleted item (store.ts clearStoreSelections).
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AdminCommerce
{
    private static partial void MapStoreAndStickers(WebApplication app)
    {
        var store = app.MapGroup("/api/admin/store").AddEndpointFilter(InstanceEndpoints.RequireSession);
        store.MapGet("/", (Delegate)StoreIndex).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        store.MapGet("/catalog", (Delegate)StoreCatalog).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ViewUsers));
        store.MapPost("/packs", (Delegate)CreateStorePack).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        store.MapPatch("/packs/{packId}", (Delegate)PatchStorePack).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        store.MapPost("/packs/{packId}/items", (Delegate)CreateStoreItem).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        store.MapPatch("/items/{itemId}", (Delegate)PatchStoreItem).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        store.MapPatch("/builtin/{skuId}", (Delegate)PatchBuiltinPack).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        store.MapDelete("/items/{itemId}", (Delegate)DeleteStoreItem).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        store.MapDelete("/packs/{packId}", (Delegate)DeleteStorePack).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));

        var games = app.MapGroup("/api/admin/games").AddEndpointFilter(InstanceEndpoints.RequireSession);
        games.MapGet("/", (Delegate)ListGames).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        games.MapDelete("/{gameId:long}", (Delegate)DeleteGame).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));

        var packs = app.MapGroup("/api/admin/sticker-packs").AddEndpointFilter(InstanceEndpoints.RequireSession);
        packs.MapGet("/", (Delegate)ListStickerPacks).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        packs.MapPost("/", (Delegate)CreateStickerPack).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        packs.MapPatch("/{packId:long}", (Delegate)PatchStickerPack).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        packs.MapDelete("/{packId:long}", (Delegate)DeleteStickerPack).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        packs.MapPost("/{packId:long}/stickers", (Delegate)CreatePackSticker).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        packs.MapPatch("/{packId:long}/stickers/{stickerId:long}", (Delegate)PatchPackSticker).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        packs.MapDelete("/{packId:long}/stickers/{stickerId:long}", (Delegate)DeleteSticker).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
    }

    private static readonly JsonSerializerOptions StoreJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.Never };
    private static readonly Regex StoreDataUri = new(@"^data:([\w.+/-]+);base64,(.+)$", RegexOptions.Singleline | RegexOptions.CultureInvariant);
    private static readonly string[] FrameSlots = ["front_top", "front_bottom", "back_top", "back_bottom"];
    private static readonly string[] ArtFields = ["image", "static", "motion", "effect", "thumbnail", "reduced", "front_top", "front_bottom", "back_top", "back_bottom"];
    private static readonly HashSet<string> StaticMimes = new(StringComparer.OrdinalIgnoreCase) { "image/png", "image/jpeg", "image/webp", "image/avif", "image/svg+xml", "image/svg" };
    private static readonly HashSet<string> AnimatedMimes = new(StringComparer.OrdinalIgnoreCase) { "image/apng", "image/gif", "image/gifv" };
    private static readonly HashSet<string> UploadMimes = new(StringComparer.OrdinalIgnoreCase) { "image/png", "image/jpeg", "image/webp", "image/avif", "image/svg+xml", "image/svg", "image/apng", "image/gif", "image/gifv", "video/webm", "video/mp4" };

    private static async Task<IResult> StoreIndex(HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var (packs, items, hidden) = await LoadStore(db, null, ct);
        var grouped = items.GroupBy(item => item.PackId).ToDictionary(group => group.Key, group => group.OrderBy(item => item.Position).ThenBy(item => item.Created).ThenBy(item => AccountSql.Id(item.Id).Length).ThenBy(item => AccountSql.Id(item.Id), StringComparer.Ordinal).ToList());
        var builtin = CommunityEndpoints.BuiltinStorePacks().Cast<Dictionary<string, object?>>().Select(row => new Dictionary<string, object?>(row)).ToArray();
        foreach (var row in builtin)
        {
            var sku = row["sku_id"] as string;
            if (sku == null || !hidden.TryGetValue(sku, out var over)) continue;
            row["hidden"] = over.Hidden;
            row["customized"] = over.Metadata.Count > 0;
            if (over.Metadata.TryGetPropertyValue("name", out var name)) row["name"] = name?.GetValue<string>();
            if (over.Metadata.TryGetPropertyValue("summary", out var summary)) row["summary"] = summary?.GetValue<string>();
            if (over.Metadata.TryGetPropertyValue("position", out var position) && position != null) row["position"] = position.GetValue<int>();
            if (over.Metadata.TryGetPropertyValue("banner_hash", out var banner) && banner?.GetValue<string>() is string bannerHash)
                row["banner"] = BuiltinArt(settings, sku, "banner", bannerHash);
            if (over.Metadata.TryGetPropertyValue("logo_hash", out var logo) && logo?.GetValue<string>() is string logoHash)
                row["logo"] = BuiltinArt(settings, sku, "logo", logoHash);
        }
        return Results.Json(new
        {
            packs = packs.OrderBy(pack => pack.Position).ThenBy(pack => pack.Created).ThenBy(pack => AccountSql.Id(pack.Id).Length).ThenBy(pack => AccountSql.Id(pack.Id), StringComparer.Ordinal).Select(pack => SerializePack(pack, grouped.GetValueOrDefault(pack.Id))),
            builtin,
            palettes = Palettes,
            sizes = new
            {
                effect = new { width = EffectWidth, height = EffectHeight },
                frame = new { width = FrameInnerWidth + FrameOverflow * 2, inner_width = FrameInnerWidth },
            },
        }, StoreJson);
    }

    // catalog.ts: one row per collectible SKU. The Orbs fixture has no counted items, so a fresh
    // database still answers {"items":[]} and only complete custom items are added.
    private static async Task<IResult> StoreCatalog(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var (packs, items, _) = await LoadStore(db, null, ct);
        var names = packs.ToDictionary(pack => pack.Id, pack => pack.Name);
        var catalog = new List<object>();
        foreach (var item in items.OrderBy(row => AccountSql.Id(row.Id), StringComparer.Ordinal))
        {
            if (!Complete(item) || !names.TryGetValue(item.PackId, out var pack)) continue;
            catalog.Add(new { sku_id = AccountSql.Id(item.Id), name = item.Name, type = item.Type, asset = CatalogAsset(item), pack });
        }
        var body = JsonSerializer.Serialize(new { items = catalog });
        var etag = "\"" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(body))).TrimEnd('=').Replace('+', '-').Replace('/', '_') + "\"";
        http.Response.Headers.CacheControl = "private, no-cache";
        http.Response.Headers.ETag = etag;
        return Results.Text(body, "application/json; charset=utf-8");
    }

    private static async Task<IResult> CreateStorePack(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        if (!StoreObject(body, out var error)) return error!;
        if (!TryStoreString(body, "name", true, false, 1, 100, out var name, out _, out error)) return error!;
        if (!TryStoreString(body, "summary", false, false, 0, 500, out var summary, out var hasSummary, out error)) return error!;
        if (!TryStoreInt(body, "position", false, false, int.MinValue, int.MaxValue, out var position, out var hasPosition, out error)) return error!;
        if (!TryStoreString(body, "banner_data", false, false, 0, int.MaxValue, out var bannerData, out var hasBanner, out error)) return error!;
        if (!TryStoreString(body, "logo_data", false, false, 0, int.MaxValue, out var logoData, out var hasLogo, out error)) return error!;
        name = name!.Trim();
        if (name.Length == 0) return StoreFail(400, "A pack needs a name");
        var id = snowflakes.Next();
        string? banner = null, logo = null;
        if (hasBanner)
        {
            var uploaded = await UploadArt(http, id + "/banner", bannerData!, "banner_data", ct);
            if (uploaded.Error != null) return uploaded.Error;
            banner = uploaded.Hash;
        }
        if (hasLogo)
        {
            var uploaded = await UploadArt(http, id + "/logo", logoData!, "logo_data", ct);
            if (uploaded.Error != null)
            {
                if (banner != null) await DeleteArt(http, id + "/banner", ct);
                return uploaded.Error;
            }
            logo = uploaded.Hash;
        }
        await using var db = await database.OpenAsync(ct);
        DateTime created;
        try
        {
            await using var cmd = AccountSql.Command(db, """
                INSERT dbo.store_packs (id, name, summary, banner_hash, logo_hash, position)
                OUTPUT inserted.created_at
                VALUES (@id, @name, @summary, @banner, @logo, @position);
                """, null, ("id", id), ("name", name), ("summary", hasSummary ? summary!.Trim() : ""),
                ("banner", (object?)banner ?? DBNull.Value), ("logo", (object?)logo ?? DBNull.Value), ("position", hasPosition ? position!.Value : 0));
            created = (DateTime)(await cmd.ExecuteScalarAsync(ct))!;
        }
        catch
        {
            if (banner != null) await DeleteArt(http, id + "/banner", ct);
            if (logo != null) await DeleteArt(http, id + "/logo", ct);
            throw;
        }
        var pack = new PackRow(id, name, hasSummary ? summary!.Trim() : "", banner, logo, hasPosition ? position!.Value : 0, created);
        return Results.Json(SerializePack(pack, null), StoreJson, statusCode: 201);
    }

    private static async Task<IResult> PatchStorePack(string packId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!StoreSnowflake(packId, out var id)) return StoreFail(404, "Unknown store pack");
        if (!StoreObject(body, out var error)) return error!;
        if (!TryStoreString(body, "name", false, false, 1, 100, out var name, out var hasName, out error)) return error!;
        if (!TryStoreString(body, "summary", false, false, 0, 500, out var summary, out var hasSummary, out error)) return error!;
        if (!TryStoreInt(body, "position", false, false, int.MinValue, int.MaxValue, out var position, out var hasPosition, out error)) return error!;
        if (!TryStoreString(body, "banner_data", false, true, 0, int.MaxValue, out var bannerData, out var hasBanner, out error)) return error!;
        if (!TryStoreString(body, "logo_data", false, true, 0, int.MaxValue, out var logoData, out var hasLogo, out error)) return error!;
        if (hasName && name!.Trim().Length == 0) return StoreFail(400, "A pack needs a name");
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        var (packs, items, _) = await LoadStore(db, tx, ct, id);
        var pack = packs.SingleOrDefault();
        if (pack == null) return StoreFail(404, "Unknown store pack");
        if (hasName) pack.Name = name!.Trim();
        if (hasSummary) pack.Summary = summary!.Trim();
        if (hasPosition) pack.Position = position!.Value;
        foreach (var slot in new[] { "banner", "logo" })
        {
            var present = slot == "banner" ? hasBanner : hasLogo;
            if (!present) continue;
            var data = slot == "banner" ? bannerData : logoData;
            var path = pack.Id + "/" + slot;
            if (data == null)
            {
                await DeleteArt(http, path, ct);
                if (slot == "banner") pack.Banner = null;
                else pack.Logo = null;
            }
            else
            {
                var uploaded = await UploadArt(http, path, data, slot + "_data", ct);
                if (uploaded.Error != null) return uploaded.Error;
                if (slot == "banner") pack.Banner = uploaded.Hash;
                else pack.Logo = uploaded.Hash;
            }
        }
        await using var update = AccountSql.Command(db, """
            UPDATE dbo.store_packs
            SET name=@name, summary=@summary, position=@position, banner_hash=@banner, logo_hash=@logo
            WHERE id=@id;
            """, tx, ("name", pack.Name), ("summary", pack.Summary), ("position", pack.Position),
            ("banner", (object?)pack.Banner ?? DBNull.Value), ("logo", (object?)pack.Logo ?? DBNull.Value), ("id", pack.Id));
        await update.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Json(SerializePack(pack, items.Where(item => item.PackId == pack.Id).OrderBy(item => item.Position).ThenBy(item => item.Created).ThenBy(item => AccountSql.Id(item.Id), StringComparer.Ordinal)), StoreJson);
    }

    private static async Task<IResult> CreateStoreItem(string packId, JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        if (!StoreSnowflake(packId, out var pack)) return StoreFail(404, "Unknown store pack");
        if (!StoreObject(body, out var error)) return error!;
        if (!TryStoreInt(body, "type", true, false, int.MinValue, int.MaxValue, out var type, out _, out error)) return error!;
        if (type is not (0 or 1 or 2 or 3)) return StoreSchema("type", "enum", "must be equal to one of the allowed values");
        if (!TryStoreString(body, "name", true, false, 1, 100, out var name, out _, out error)) return error!;
        if (!TryStoreString(body, "summary", false, false, 0, 500, out var summary, out var hasSummary, out error)) return error!;
        if (!TryStoreString(body, "label", false, false, 0, 500, out var label, out var hasLabel, out error)) return error!;
        if (!TryStoreInt(body, "position", false, false, int.MinValue, int.MaxValue, out var position, out var hasPosition, out error)) return error!;
        if (!TryItemSettings(body, out var settings, out error)) return error!;
        if (!TryArt(body, out var art, out error)) return error!;
        name = name!.Trim();
        if (name.Length == 0) return StoreFail(400, "An item needs a name");
        await using var db = await database.OpenAsync(ct);
        await using (var exists = AccountSql.Command(db, "SELECT 1 FROM dbo.store_packs WHERE id=@id;", null, ("id", pack)))
            if (await exists.ExecuteScalarAsync(ct) is null) return StoreFail(404, "Unknown store pack");
        var item = new ItemRow(snowflakes.Next(), pack, type!.Value, name, hasSummary ? summary!.Trim() : "", hasLabel ? label!.Trim() : "", new JsonObject(), hasPosition ? position!.Value : 0, DateTime.UtcNow);
        if (ApplySettings(item.Data, settings) is { } settingsError) return settingsError;
        if (await ApplyArt(http, item, art, ct) is { } artError)
        {
            await DeleteItemArt(http, item, ct);
            return artError;
        }
        if (!Complete(item))
        {
            await DeleteItemArt(http, item, ct);
            return StoreFail(400, "This item is missing its main art, see the art field for what each type needs");
        }
        try
        {
            await using var cmd = AccountSql.Command(db, """
                INSERT dbo.store_items (id, pack_id, type, name, summary, label, data, position)
                OUTPUT inserted.created_at
                VALUES (@id, @pack, @type, @name, @summary, @label, @data, @position);
                """, null, ("id", item.Id), ("pack", item.PackId), ("type", item.Type), ("name", item.Name),
                ("summary", item.Summary), ("label", item.Label), ("data", item.Data.ToJsonString()), ("position", item.Position));
            item.Created = (DateTime)(await cmd.ExecuteScalarAsync(ct))!;
        }
        catch
        {
            await DeleteItemArt(http, item, ct);
            throw;
        }
        return Results.Json(SerializeItem(item), StoreJson, statusCode: 201);
    }

    private static async Task<IResult> PatchStoreItem(string itemId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!StoreSnowflake(itemId, out var id)) return StoreFail(404, "Unknown store item");
        if (!StoreObject(body, out var error)) return error!;
        if (!TryStoreString(body, "pack_id", false, false, 1, 20, out var packText, out var hasPack, out error)) return error!;
        if (!TryStoreString(body, "name", false, false, 1, 100, out var name, out var hasName, out error)) return error!;
        if (!TryStoreString(body, "summary", false, false, 0, 500, out var summary, out var hasSummary, out error)) return error!;
        if (!TryStoreString(body, "label", false, false, 0, 500, out var label, out var hasLabel, out error)) return error!;
        if (!TryStoreInt(body, "position", false, false, int.MinValue, int.MaxValue, out var position, out var hasPosition, out error)) return error!;
        if (!TryItemSettings(body, out var settings, out error)) return error!;
        if (!TryArt(body, out var art, out error)) return error!;
        if (hasName && name!.Trim().Length == 0) return StoreFail(400, "An item needs a name");
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        var item = (await LoadStore(db, tx, ct, itemId: id)).Items.SingleOrDefault();
        if (item == null) return StoreFail(404, "Unknown store item");
        if (hasPack && packText != AccountSql.Id(item.PackId))
        {
            if (!StoreSnowflake(packText, out var destination)) return StoreFail(400, "pack_id must be a valid custom pack id");
            await using var exists = AccountSql.Command(db, "SELECT 1 FROM dbo.store_packs WHERE id=@id;", tx, ("id", destination));
            if (await exists.ExecuteScalarAsync(ct) is null) return StoreFail(404, "The destination custom pack does not exist");
            item.PackId = destination;
        }
        if (hasName) item.Name = name!.Trim();
        if (hasSummary) item.Summary = summary!.Trim();
        if (hasLabel) item.Label = label!.Trim();
        if (hasPosition) item.Position = position!.Value;
        if (ApplySettings(item.Data, settings) is { } settingsError) return settingsError;
        if (RemovesMainArt(item, art)) return StoreFail(400, "That would remove the item's main art; upload a replacement instead");
        if (await ApplyArt(http, item, art, ct) is { } artError) return artError;
        await using var update = AccountSql.Command(db, """
            UPDATE dbo.store_items
            SET pack_id=@pack, name=@name, summary=@summary, label=@label, data=@data, position=@position
            WHERE id=@id;
            """, tx, ("pack", item.PackId), ("name", item.Name), ("summary", item.Summary), ("label", item.Label),
            ("data", item.Data.ToJsonString()), ("position", item.Position), ("id", item.Id));
        await update.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Json(SerializeItem(item), StoreJson);
    }

    private static async Task<IResult> DeleteStoreItem(string itemId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!StoreSnowflake(itemId, out var id)) return StoreFail(404, "Unknown store item");
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        var item = (await LoadStore(db, tx, ct, itemId: id)).Items.SingleOrDefault();
        if (item == null) return StoreFail(404, "Unknown store item");
        await ClearSelections(db, tx, [item.Id], ct);
        await using var delete = AccountSql.Command(db, "DELETE FROM dbo.store_items WHERE id=@id;", tx, ("id", id));
        await delete.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        await DeleteItemArt(http, item, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteStorePack(string packId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!StoreSnowflake(packId, out var id)) return StoreFail(404, "Unknown store pack");
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        var (packs, items, _) = await LoadStore(db, tx, ct, id);
        var pack = packs.SingleOrDefault();
        if (pack == null) return StoreFail(404, "Unknown store pack");
        var owned = items.Where(item => item.PackId == id).ToList();
        await ClearSelections(db, tx, owned.Select(item => item.Id).ToList(), ct);
        await using var delete = AccountSql.Command(db, "DELETE FROM dbo.store_packs WHERE id=@id;", tx, ("id", id));
        await delete.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        await DeleteArt(http, pack.Id + "/banner", ct);
        await DeleteArt(http, pack.Id + "/logo", ct);
        foreach (var item in owned) await DeleteItemArt(http, item, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> PatchBuiltinPack(string skuId, JsonElement body, HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        if (!StoreSnowflake(skuId, out var sku)) return StoreFail(404, "Unknown pack");
        var skuText = AccountSql.Id(sku);
        var known = CommunityEndpoints.BuiltinStorePacks().Cast<Dictionary<string, object?>>().FirstOrDefault(row => Equals(row["sku_id"], skuText));
        if (known == null) return StoreFail(404, "Unknown pack");
        if (!StoreObject(body, out var error)) return error!;
        if (!TryStoreBool(body, "hidden", false, out var hiddenValue, out var hasHidden, out error)) return error!;
        if (!TryStoreString(body, "name", false, true, 1, 100, out var name, out var hasName, out error)) return error!;
        if (!TryStoreString(body, "summary", false, true, 0, 500, out var summary, out var hasSummary, out error)) return error!;
        if (!TryStoreInt(body, "position", false, true, int.MinValue, int.MaxValue, out var position, out var hasPosition, out error)) return error!;
        if (!TryStoreString(body, "banner_data", false, true, 0, int.MaxValue, out var bannerData, out var hasBanner, out error)) return error!;
        if (!TryStoreString(body, "logo_data", false, true, 0, int.MaxValue, out var logoData, out var hasLogo, out error)) return error!;
        if (!TryStoreBool(body, "reset", false, out var reset, out var hasReset, out error)) return error!;
        if (hasName && name != null && name.Trim().Length == 0) return StoreFail(400, "A pack needs a name");
        await using var db = await database.OpenAsync(ct);
        JsonObject metadata;
        var hidden = false;
        await using (var read = AccountSql.Command(db, "SELECT hidden, customization FROM dbo.store_hidden_packs WHERE sku_id=@id;", null, ("id", sku)))
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                hidden = reader.GetBoolean(0);
                metadata = ParseObject(reader.GetString(1));
            }
            else metadata = new JsonObject();
        }
        if (hasHidden) hidden = hiddenValue;
        if (hasReset && reset) metadata = new JsonObject();
        if (hasName)
        {
            if (name == null) metadata.Remove("name");
            else metadata["name"] = name.Trim();
        }
        if (hasSummary)
        {
            if (summary == null) metadata.Remove("summary");
            else metadata["summary"] = summary.Trim();
        }
        if (hasPosition)
        {
            if (position == null) metadata.Remove("position");
            else metadata["position"] = position.Value;
        }
        if (hasReset && reset)
        {
            await DeleteArt(http, "builtin/" + skuText + "/banner", ct);
            await DeleteArt(http, "builtin/" + skuText + "/logo", ct);
        }
        foreach (var slot in new[] { "banner", "logo" })
        {
            var present = slot == "banner" ? hasBanner : hasLogo;
            if (!present) continue;
            var data = slot == "banner" ? bannerData : logoData;
            var path = "builtin/" + skuText + "/" + slot;
            if (data == null)
            {
                await DeleteArt(http, path, ct);
                metadata.Remove(slot + "_hash");
            }
            else
            {
                var uploaded = await UploadArt(http, path, data, slot + "_data", ct);
                if (uploaded.Error != null) return uploaded.Error;
                metadata[slot + "_hash"] = uploaded.Hash;
            }
        }
        if (hidden || metadata.Count > 0)
        {
            await using var upsert = AccountSql.Command(db, """
                MERGE dbo.store_hidden_packs AS target
                USING (SELECT @id AS sku_id) AS source ON target.sku_id = source.sku_id
                WHEN MATCHED THEN UPDATE SET hidden=@hidden, customization=@data
                WHEN NOT MATCHED THEN INSERT (sku_id, hidden, customization) VALUES (@id, @hidden, @data);
                """, null, ("id", sku), ("hidden", hidden), ("data", metadata.ToJsonString()));
            await upsert.ExecuteNonQueryAsync(ct);
        }
        else
        {
            await using var delete = AccountSql.Command(db, "DELETE FROM dbo.store_hidden_packs WHERE sku_id=@id;", null, ("id", sku));
            await delete.ExecuteNonQueryAsync(ct);
        }
        string? Meta(string key) => JsonHas(metadata, key, out var node) && node != null ? node.GetValue<string>() : null;
        var bannerHash = Meta("banner_hash");
        var logoHash = Meta("logo_hash");
        return Results.Json(new
        {
            sku_id = skuText,
            hidden,
            name = Meta("name") ?? known["name"],
            summary = Meta("summary") ?? known["summary"],
            position = JsonHas(metadata, "position", out var stored) && stored != null ? stored.GetValue<int>() : known["position"],
            banner = bannerHash == null ? known["banner"] : BuiltinArt(settings, skuText, "banner", bannerHash),
            logo = logoHash == null ? known["logo"] : BuiltinArt(settings, skuText, "logo", logoHash),
            customized = metadata.Count > 0,
        }, StoreJson);
    }

    private sealed class PackRow(long id, string name, string summary, string? banner, string? logo, int position, DateTime created)
    {
        internal long Id { get; } = id;
        internal string Name { get; set; } = name;
        internal string Summary { get; set; } = summary;
        internal string? Banner { get; set; } = banner;
        internal string? Logo { get; set; } = logo;
        internal int Position { get; set; } = position;
        internal DateTime Created { get; } = created;
    }

    private sealed class ItemRow(long id, long packId, int type, string name, string summary, string label, JsonObject data, int position, DateTime created)
    {
        internal long Id { get; } = id;
        internal long PackId { get; set; } = packId;
        internal int Type { get; } = type;
        internal string Name { get; set; } = name;
        internal string Summary { get; set; } = summary;
        internal string Label { get; set; } = label;
        internal JsonObject Data { get; } = data;
        internal int Position { get; set; } = position;
        internal DateTime Created { get; set; } = created;
    }

    private sealed class HiddenRow(bool hidden, JsonObject metadata)
    {
        internal bool Hidden { get; } = hidden;
        internal JsonObject Metadata { get; } = metadata;
    }

    private static async Task<(List<PackRow> Packs, List<ItemRow> Items, Dictionary<string, HiddenRow> Hidden)> LoadStore(SqlConnection db, SqlTransaction? tx, CancellationToken ct, long? packId = null, long? itemId = null)
    {
        var packs = new List<PackRow>();
        var packSql = "SELECT id, name, summary, banner_hash, logo_hash, position, created_at FROM dbo.store_packs"
            + (tx == null ? "" : " WITH (UPDLOCK, HOLDLOCK)")
            + (packId == null ? "" : " WHERE id=@id");
        await using (var cmd = AccountSql.Command(db, packSql + ";", tx, ("id", packId ?? 0L)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                packs.Add(new PackRow(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetInt32(5), reader.GetDateTime(6)));
        var items = new List<ItemRow>();
        var itemSql = "SELECT id, pack_id, type, name, summary, label, data, position, created_at FROM dbo.store_items"
            + (tx == null ? "" : " WITH (UPDLOCK, HOLDLOCK)")
            + (itemId == null ? "" : " WHERE id=@item");
        await using (var cmd = AccountSql.Command(db, itemSql + ";", tx, ("item", itemId ?? 0L)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                items.Add(new ItemRow(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), ParseObject(reader.GetString(6)), reader.GetInt32(7), reader.GetDateTime(8)));
        var hidden = new Dictionary<string, HiddenRow>(StringComparer.Ordinal);
        if (packId == null && itemId == null)
        {
            await using var cmd = AccountSql.Command(db, "SELECT sku_id, hidden, customization FROM dbo.store_hidden_packs;", tx);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                hidden[AccountSql.Id(reader.GetInt64(0))] = new HiddenRow(reader.GetBoolean(1), ParseObject(reader.GetString(2)));
        }
        return (packs, items, hidden);
    }

    private static bool JsonHas(JsonObject obj, string key, out JsonNode? node)
    {
        if (!obj.ContainsKey(key)) { node = null; return false; }
        node = obj[key];
        return true;
    }

    private static JsonObject ParseObject(string json)
    {
        try { return JsonNode.Parse(json) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { return new JsonObject(); }
    }

    private static object SerializePack(PackRow pack, IEnumerable<ItemRow>? items) => new Dictionary<string, object?>
    {
        ["id"] = AccountSql.Id(pack.Id),
        ["name"] = pack.Name,
        ["summary"] = pack.Summary,
        ["position"] = pack.Position,
        ["banner"] = pack.Banner == null ? null : "/media/v1/collectibles-shop/" + pack.Id.ToString(CultureInfo.InvariantCulture) + "/banner?v=" + pack.Banner,
        ["logo"] = pack.Logo == null ? null : "/media/v1/collectibles-shop/" + pack.Id.ToString(CultureInfo.InvariantCulture) + "/logo?v=" + pack.Logo,
        ["created_at"] = Iso(pack.Created),
        ["items"] = (items ?? []).Select(SerializeItem).ToArray(),
    };

    private static Dictionary<string, object?> SerializeItem(ItemRow item)
    {
        var art = new Dictionary<string, object?>();
        switch (item.Type)
        {
            case 0:
                art["image"] = Preview(item, "animated") ?? Preview(item, "static");
                break;
            case 2:
                art["static"] = Preview(item, "static");
                art["motion"] = Preview(item, "video") ?? Preview(item, "animated");
                break;
            case 1:
                art["effect"] = Preview(item, "effect");
                art["thumbnail"] = Preview(item, "thumbnail");
                art["reduced"] = Preview(item, "reduced");
                break;
            case 3:
                foreach (var slot in FrameSlots)
                {
                    var layer = Layers(item.Data).FirstOrDefault(row => SlotOf(row) == slot);
                    art[slot] = layer == null ? null : Preview(item, "layer:" + layer["id"]?.GetValue<string>());
                }
                break;
        }
        int? Number(string name) => JsonHas(item.Data, name, out var node) && node != null ? node.GetValue<int>() : null;
        return new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(item.Id),
            ["pack_id"] = AccountSql.Id(item.PackId),
            ["type"] = item.Type,
            ["name"] = item.Name,
            ["summary"] = item.Summary,
            ["label"] = item.Label,
            ["palette"] = JsonHas(item.Data, "palette", out var palette) && palette != null ? palette.GetValue<string>() : null,
            ["duration"] = Number("duration"),
            ["loop"] = JsonHas(item.Data, "loop", out var loop) && loop != null ? loop.GetValue<bool>() : true,
            ["overflow_top"] = Number("overflow_top"),
            ["overflow_bottom"] = Number("overflow_bottom"),
            ["position"] = item.Position,
            ["art"] = art,
            ["complete"] = Complete(item),
        };
    }

    private static string? Preview(ItemRow item, string? slot)
    {
        if (slot == null) return null;
        var hash = Assets(item.Data)[slot]?.GetValue<string>();
        if (hash == null) return null;
        var path = slot.StartsWith("layer:", StringComparison.Ordinal) ? item.Id.ToString(CultureInfo.InvariantCulture) + "/" + slot["layer:".Length..] + "/static" : item.Id.ToString(CultureInfo.InvariantCulture) + "/" + slot;
        return "/media/v1/collectibles-shop/" + path + "?v=" + hash;
    }

    private static string? CatalogAsset(ItemRow item)
    {
        var assets = Assets(item.Data);
        switch (item.Type)
        {
            case 0:
                var animated = assets["animated"]?.GetValue<string>();
                var hash = (animated ?? assets["static"]?.GetValue<string>());
                if (hash == null) return null;
                if (hash.StartsWith("a_", StringComparison.Ordinal)) hash = hash[2..];
                return animated != null ? "a_" + hash : hash;
            case 2:
                return "nameplates/custom/" + AccountSql.Id(item.Id) + "/";
            default:
                return null;
        }
    }

    private static bool Complete(ItemRow item)
    {
        var assets = Assets(item.Data);
        switch (item.Type)
        {
            case 0: return assets["animated"] != null || assets["static"] != null;
            case 2: return assets["static"] != null;
            case 1: return assets["effect"] != null;
            case 3: return Layers(item.Data).Any(layer => layer?["id"]?.GetValue<string>() is string id && assets["layer:" + id] != null);
            default: return false;
        }
    }

    private static JsonObject Assets(JsonObject data)
    {
        if (data["assets"] is JsonObject assets) return assets;
        assets = new JsonObject();
        data["assets"] = assets;
        return assets;
    }

    private static IEnumerable<JsonObject> Layers(JsonObject data) =>
        data["layers"] is JsonArray layers ? layers.OfType<JsonObject>() : [];

    private static string? SlotOf(JsonObject layer)
    {
        var order = layer["order"]?.GetValue<string>();
        var anchor = layer["anchor"]?.GetValue<string>();
        return order == null || anchor == null ? null : order + "_" + anchor;
    }

    private static string Iso(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static string? BuiltinArt(InstanceSettings settings, string sku, string slot, string hash) =>
        settings.Cdn.TrimEnd('/') + "/media/v1/collectibles-shop/builtin/" + sku + "/" + slot + "?v=" + hash;

    private static async Task ClearSelections(SqlConnection db, SqlTransaction tx, IReadOnlyList<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return;
        var json = JsonSerializer.Serialize(ids.Select(AccountSql.Id));
        await using (var insert = AccountSql.Command(db, """
            INSERT dbo.store_item_deletions (sku_id)
            SELECT value FROM OPENJSON(@ids)
            WHERE NOT EXISTS (SELECT 1 FROM dbo.store_item_deletions d WHERE d.sku_id = value);
            """, tx, ("ids", json)))
            await insert.ExecuteNonQueryAsync(ct);
        foreach (var table in new[] { "users", "members" })
        {
            // JSON_VALUE throws 13609 on a non-object, so only rows ISJSON accepts as objects are touched.
            // profile_collectibles is an array; entries for a deleted sku are removed and the rest keep their order.
            await using var decorations = AccountSql.Command(db, $"""
                UPDATE dbo.{table}
                SET avatar_decoration_data = NULL
                WHERE ISJSON(avatar_decoration_data, OBJECT) = 1
                  AND JSON_VALUE(avatar_decoration_data, '$.sku_id') IN (SELECT value FROM OPENJSON(@ids));
                """, tx, ("ids", json));
            await decorations.ExecuteNonQueryAsync(ct);
            await using var nameplates = AccountSql.Command(db, $"""
                UPDATE dbo.{table}
                SET collectibles = JSON_MODIFY(collectibles, '$.nameplate', NULL)
                WHERE ISJSON(collectibles, OBJECT) = 1
                  AND JSON_VALUE(collectibles, '$.nameplate.sku_id') IN (SELECT value FROM OPENJSON(@ids));
                """, tx, ("ids", json));
            await nameplates.ExecuteNonQueryAsync(ct);
            // The array is filtered per row. OPENJSON of the column and of the id list cannot share
            // a statement, and an aggregate over OPENJSON cannot sit in the UPDATE's FROM.
            var gone = JsonSerializer.Deserialize<string[]>(json)!.ToHashSet(StringComparer.Ordinal);
            var rows = new List<(long Key, string Json)>();
            await using (var read = AccountSql.Command(db, $"""
                SELECT {(table == "members" ? "[index]" : "id")}, profile_collectibles FROM dbo.{table}
                WHERE ISJSON(profile_collectibles, ARRAY) = 1;
                """, tx))
            {
                await using var reader = await read.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) rows.Add((Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture), reader.GetString(1)));
            }
            foreach (var (key, stored) in rows)
            {
                if (JsonNode.Parse(stored) is not JsonArray entries) continue;
                var kept = new JsonArray();
                var hit = false;
                foreach (var entry in entries.ToArray())
                {
                    string? sku = null;
                    if (entry is JsonObject obj && obj["sku_id"] is JsonValue value) value.TryGetValue<string>(out sku);
                    if (sku != null && gone.Contains(sku)) { hit = true; continue; }
                    kept.Add(entry?.DeepClone());
                }
                if (!hit) continue;
                await using var write = AccountSql.Command(db, $"""
                    UPDATE dbo.{table} SET profile_collectibles = @json WHERE {(table == "members" ? "[index]" : "id")} = @key;
                    """, tx, ("json", kept.ToJsonString()), ("key", key));
                await write.ExecuteNonQueryAsync(ct);
            }
        }
    }

    private static async Task DeleteItemArt(HttpContext http, ItemRow item, CancellationToken ct)
    {
        foreach (var slot in Assets(item.Data).Select(pair => pair.Key).ToArray())
            await DeleteArt(http, ArtPath(item.Id, slot), ct);
    }

    private static string ArtPath(long id, string slot) =>
        slot.StartsWith("layer:", StringComparison.Ordinal) ? id.ToString(CultureInfo.InvariantCulture) + "/" + slot["layer:".Length..] + "/static" : id.ToString(CultureInfo.InvariantCulture) + "/" + slot;

    private readonly record struct ItemSettings(bool HasPalette, string? Palette, bool HasDuration, int? Duration, bool HasLoop, bool Loop, bool HasTop, int? Top, bool HasBottom, int? Bottom);

    private static bool TryItemSettings(JsonElement body, out ItemSettings settings, out IResult? error)
    {
        settings = default;
        error = null;
        if (!TryStoreString(body, "palette", false, false, 0, 32, out var palette, out var hasPalette, out error)) return false;
        if (!TryStoreInt(body, "duration", false, false, 100, 60000, out var duration, out var hasDuration, out error)) return false;
        if (!TryStoreBool(body, "loop", false, out var loop, out var hasLoop, out error)) return false;
        if (!TryStoreInt(body, "overflow_top", false, false, 0, 2000, out var top, out var hasTop, out error)) return false;
        if (!TryStoreInt(body, "overflow_bottom", false, false, 0, 2000, out var bottom, out var hasBottom, out error)) return false;
        settings = new ItemSettings(hasPalette, palette, hasDuration, duration, hasLoop, loop, hasTop, top, hasBottom, bottom);
        return true;
    }

    private static IResult? ApplySettings(JsonObject data, ItemSettings settings)
    {
        if (settings.HasPalette)
        {
            if (settings.Palette == null || !Palettes.Contains(settings.Palette))
                return StoreFail(400, "palette must be one of " + string.Join(", ", Palettes));
            data["palette"] = settings.Palette;
        }
        if (settings.HasDuration) data["duration"] = settings.Duration!.Value;
        if (settings.HasLoop) data["loop"] = settings.Loop;
        if (settings.HasTop) data["overflow_top"] = settings.Top!.Value;
        if (settings.HasBottom) data["overflow_bottom"] = settings.Bottom!.Value;
        return null;
    }

    private static bool TryArt(JsonElement body, out Dictionary<string, string?> art, out IResult? error)
    {
        art = new Dictionary<string, string?>();
        error = null;
        if (!body.TryGetProperty("art", out var value)) return true;
        if (value.ValueKind != JsonValueKind.Object) { error = StoreSchema("art", "type", "must be object"); return false; }
        foreach (var name in ArtFields)
        {
            if (!value.TryGetProperty(name, out var slot)) continue;
            if (slot.ValueKind == JsonValueKind.Null) { art[name] = null; continue; }
            if (slot.ValueKind != JsonValueKind.String) { error = StoreSchema("art." + name, "type", "must be string"); return false; }
            art[name] = slot.GetString();
        }
        return true;
    }

    private static bool RemovesMainArt(ItemRow item, Dictionary<string, string?> art)
    {
        string[] main = item.Type switch { 0 => ["image"], 1 => ["effect"], 2 => ["static"], _ => [] };
        var removed = main.Any(slot => art.TryGetValue(slot, out var data) && data == null);
        var frameLeft = item.Type != 3 || FrameSlots.Any(slot =>
            art.TryGetValue(slot, out var data) ? !string.IsNullOrEmpty(data) : Layers(item.Data).Any(layer => SlotOf(layer) == slot));
        return removed || !frameLeft;
    }

    private static async Task<IResult?> ApplyArt(HttpContext http, ItemRow item, Dictionary<string, string?> art, CancellationToken ct)
    {
        switch (item.Type)
        {
            case 0:
                if (art.TryGetValue("image", out var image))
                {
                    var animated = image != null && LooksAnimated(image);
                    if (await SetSlot(http, item, animated ? "animated" : "static", image, "image", ct) is { } first) return first;
                    if (await SetSlot(http, item, animated ? "static" : "animated", null, "image", ct) is { } second) return second;
                }
                break;
            case 2:
                if (art.TryGetValue("static", out var still))
                {
                    if (still != null && LooksAnimated(still)) return StoreFail(400, "The nameplate's still image can't be animated, upload the animation as its motion");
                    if (await SetSlot(http, item, "static", still, "static", ct) is { } stillError) return stillError;
                }
                if (art.TryGetValue("motion", out var motion))
                {
                    var video = motion != null && motion.StartsWith("data:video/", StringComparison.Ordinal);
                    if (await SetSlot(http, item, video ? "video" : "animated", motion, "motion", ct) is { } motionError) return motionError;
                    if (await SetSlot(http, item, video ? "animated" : "video", null, "motion", ct) is { } clearError) return clearError;
                }
                break;
            case 1:
                if (art.ContainsKey("effect") && await SetSlot(http, item, "effect", art["effect"], "effect", ct) is { } effectError) return effectError;
                if (art.ContainsKey("thumbnail") && await SetSlot(http, item, "thumbnail", art["thumbnail"], "thumbnail", ct) is { } thumbError) return thumbError;
                if (art.ContainsKey("reduced") && await SetSlot(http, item, "reduced", art["reduced"], "reduced", ct) is { } reducedError) return reducedError;
                break;
            case 3:
                var replacements = new List<(string Slot, string Id, string Hash)>();
                try
                {
                    foreach (var slot in FrameSlots)
                    {
                        if (!art.TryGetValue(slot, out var data) || string.IsNullOrEmpty(data)) continue;
                        var layerId = http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next();
                        var path = item.Id.ToString(CultureInfo.InvariantCulture) + "/" + layerId.ToString(CultureInfo.InvariantCulture) + "/static";
                        var uploaded = await UploadArt(http, path, data, slot, ct);
                        if (uploaded.Error != null)
                        {
                            foreach (var previous in replacements)
                                await DeleteArt(http, item.Id.ToString(CultureInfo.InvariantCulture) + "/" + previous.Id + "/static", ct);
                            return uploaded.Error;
                        }
                        replacements.Add((slot, AccountSql.Id(layerId), uploaded.Hash!));
                    }
                }
                catch
                {
                    foreach (var replacement in replacements) await DeleteArt(http, item.Id.ToString(CultureInfo.InvariantCulture) + "/" + replacement.Id + "/static", ct);
                    throw;
                }
                foreach (var slot in FrameSlots)
                {
                    if (!art.ContainsKey(slot)) continue;
                    var parts = slot.Split('_');
                    var layers = item.Data["layers"] as JsonArray ?? new JsonArray();
                    item.Data["layers"] = layers;
                    for (var index = layers.Count - 1; index >= 0; index--)
                    {
                        if (layers[index] is JsonObject existing && existing["order"]?.GetValue<string>() == parts[0] && existing["anchor"]?.GetValue<string>() == parts[1])
                        {
                            var oldId = existing["id"]?.GetValue<string>();
                            if (oldId != null)
                            {
                                Assets(item.Data).Remove("layer:" + oldId);
                                await DeleteArt(http, item.Id.ToString(CultureInfo.InvariantCulture) + "/" + oldId + "/static", ct);
                            }
                            layers.RemoveAt(index);
                        }
                    }
                    var replacement = replacements.FirstOrDefault(row => row.Slot == slot);
                    if (replacement.Id == null) continue;
                    layers.Add(new JsonObject { ["id"] = replacement.Id, ["order"] = parts[0], ["anchor"] = parts[1] });
                    Assets(item.Data)["layer:" + replacement.Id] = replacement.Hash;
                }
                break;
        }
        return null;
    }

    private static async Task<IResult?> SetSlot(HttpContext http, ItemRow item, string slot, string? data, string field, CancellationToken ct)
    {
        var assets = Assets(item.Data);
        var path = ArtPath(item.Id, slot);
        if (data == null)
        {
            if (assets[slot] != null) await DeleteArt(http, path, ct);
            assets.Remove(slot);
            return null;
        }
        var uploaded = await UploadArt(http, path, data, field, ct);
        if (uploaded.Error != null) return uploaded.Error;
        assets[slot] = uploaded.Hash;
        return null;
    }

    private static bool LooksAnimated(string dataUri)
    {
        if (dataUri.StartsWith("data:image/apng;", StringComparison.OrdinalIgnoreCase)
            || dataUri.StartsWith("data:image/gif;", StringComparison.OrdinalIgnoreCase)
            || dataUri.StartsWith("data:image/gifv;", StringComparison.OrdinalIgnoreCase)) return true;
        if (!dataUri.StartsWith("data:image/png;", StringComparison.OrdinalIgnoreCase) || !TryBytes(dataUri, out var bytes)) return false;
        return MediaContent.Detect(bytes).Animated;
    }

    private readonly record struct Uploaded(string? Hash, IResult? Error);

    private static async Task<Uploaded> UploadArt(HttpContext http, string path, string dataUri, string field, CancellationToken ct)
    {
        if (!TryBytes(dataUri, out var bytes)) return new Uploaded(null, StoreFail(400, field + " must be a data: URI"));
        var policy = await CdnPolicy.Load(http);
        if (bytes.Length == 0 || bytes.Length > policy.Max) return new Uploaded(null, StoreFail(400, field + ": the CDN refused the file"));
        var mime = MediaContent.Detect(bytes).Mime;
        var parts = path.Split('/');
        var animatedRoute = parts.Length == 2 && parts[1] == "animated";
        var staticRoute = parts.Length == 2 && parts[1] == "static";
        if (animatedRoute && !AnimatedMimes.Contains(mime)) return new Uploaded(null, StoreFail(400, field + ": Invalid file type"));
        if (staticRoute && !StaticMimes.Contains(mime)) return new Uploaded(null, StoreFail(400, field + ": Invalid file type"));
        if (!animatedRoute && !staticRoute && !UploadMimes.Contains(mime)) return new Uploaded(null, StoreFail(400, field + ": Invalid file type"));
        var hash = Convert.ToHexStringLower(MD5.HashData(bytes));
        if (animatedRoute) hash = "a_" + hash;
        var store = new MediaStore(http.RequestServices.GetRequiredService<IConfiguration>(), http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath);
        await store.Write("collectibles-shop/" + path, bytes, ct);
        return new Uploaded(hash, null);
    }

    private static bool TryBytes(string dataUri, out byte[] bytes)
    {
        bytes = [];
        var match = StoreDataUri.Match(dataUri);
        if (!match.Success) return false;
        try { bytes = Convert.FromBase64String(match.Groups[2].Value); }
        catch (FormatException) { return false; }
        return true;
    }

    private static async Task DeleteArt(HttpContext http, string path, CancellationToken ct)
    {
        var store = new MediaStore(http.RequestServices.GetRequiredService<IConfiguration>(), http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath);
        try { await store.DeleteAsync("collectibles-shop/" + path, ct); }
        catch (BadHttpRequestException) { }
    }

    private static IResult StoreFail(int status, string message) => Results.Json(new { code = status, message }, statusCode: status);

    private static IResult StoreSchema(string field, string code, string message) => Results.Json(new
    {
        code = 50035,
        message = "Invalid Form Body",
        errors = new Dictionary<string, object> { [field] = new { _errors = new[] { new { code, message } } } },
    }, statusCode: 400);

    private static bool StoreObject(JsonElement body, out IResult? error)
    {
        error = body.ValueKind == JsonValueKind.Object ? null : StoreFail(400, "Invalid Form Body");
        return error == null;
    }

    private static bool StoreSnowflake(string? text, out long id) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0 && text!.Length <= 20 && AccountSql.Id(id) == text;

    private static bool TryStoreString(JsonElement body, string name, bool required, bool nullable, int min, int max, out string? value, out bool present, out IResult? error)
    {
        value = null;
        present = false;
        error = null;
        if (!body.TryGetProperty(name, out var element))
        {
            if (required) error = StoreSchema(name, "required", "must have required property '" + name + "'");
            return error == null;
        }
        present = true;
        if (element.ValueKind == JsonValueKind.Null)
        {
            if (!nullable) error = StoreSchema(name, "type", "must be string");
            return error == null;
        }
        if (element.ValueKind != JsonValueKind.String) { error = StoreSchema(name, "type", "must be string"); return false; }
        value = element.GetString() ?? "";
        if (value.Length < min) { error = StoreSchema(name, "BASE_TYPE_MIN_LENGTH", "Must be " + min.ToString(CultureInfo.InvariantCulture) + " or more in length."); return false; }
        if (value.Length > max) { error = StoreSchema(name, "BASE_TYPE_MAX_LENGTH", "Must be " + max.ToString(CultureInfo.InvariantCulture) + " or fewer in length."); return false; }
        return true;
    }

    private static bool TryStoreInt(JsonElement body, string name, bool required, bool nullable, int min, int max, out int? value, out bool present, out IResult? error)
    {
        value = null;
        present = false;
        error = null;
        if (!body.TryGetProperty(name, out var element))
        {
            if (required) error = StoreSchema(name, "required", "must have required property '" + name + "'");
            return error == null;
        }
        present = true;
        if (element.ValueKind == JsonValueKind.Null)
        {
            if (!nullable) error = StoreSchema(name, "type", "must be integer");
            return error == null;
        }
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var number))
        {
            if (element.ValueKind == JsonValueKind.Number && element.TryGetDecimal(out var wide))
            {
                if (wide < min) error = StoreSchema(name, "minimum", "must be >= " + min.ToString(CultureInfo.InvariantCulture));
                else if (wide > max) error = StoreSchema(name, "maximum", "must be <= " + max.ToString(CultureInfo.InvariantCulture));
                else error = StoreSchema(name, "type", "must be integer");
            }
            else error = StoreSchema(name, "type", "must be integer");
            return false;
        }
        if (number < min) { error = StoreSchema(name, "minimum", "must be >= " + min.ToString(CultureInfo.InvariantCulture)); return false; }
        if (number > max) { error = StoreSchema(name, "maximum", "must be <= " + max.ToString(CultureInfo.InvariantCulture)); return false; }
        value = number;
        return true;
    }

    private static bool TryStoreBool(JsonElement body, string name, bool required, out bool value, out bool present, out IResult? error)
    {
        value = false;
        present = false;
        error = null;
        if (!body.TryGetProperty(name, out var element))
        {
            if (required) error = StoreSchema(name, "required", "must have required property '" + name + "'");
            return error == null;
        }
        present = true;
        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) { error = StoreSchema(name, "type", "must be boolean"); return false; }
        value = element.GetBoolean();
        return true;
    }
}