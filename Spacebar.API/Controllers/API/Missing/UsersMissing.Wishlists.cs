// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-userdoccers docs PR #563 "Document wishlist"
// (pages/resources/wishlist.mdx, pages/resources/user.mdx wishlist_settings,
// pages/gateway/gateway-events.mdx WISHLIST_ITEM_PURCHASED), consolidated from
// Docs/Pr563DocGaps.cs into Missing/UsersMissing.cs's partial:
//   GET    /wishlists/{wishlist.id}                           Get Wishlist
//   PATCH  /users/@me/wishlists/{wishlist.id}                 Modify Wishlist
//   POST   /users/@me/wishlist/items                          Add Wishlist Item
//   PATCH  /users/@me/wishlists/{wishlist.id}/items/{sku.id}  Reposition Wishlist Item
//   DELETE /users/@me/wishlists/{wishlist.id}/items/{sku.id}  Remove Wishlist Item
//   GET    /wishlist/gift-recommendations                     Get Wishlist Gift Recommendations
//
// A wishlist is one row per user (dbo.wishlists, 0086_wishlists.sql) with an ordered item list
// (dbo.wishlist_items). SKU details, applications and ownership come from the existing store
// catalog (dbo.store_skus), dbo.applications, dbo.entitlements and dbo.user_collectibles.
//
// Compatibility: missing_users_contract.py pins the legacy empty GET shapes of the hub stubs.
// A wishlist that does not exist (or a recommendation call without the required ids) keeps
// answering those shapes, while real rows answer the documented objects.
using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{
    private const string WishlistDocById = "/api/wishlists/{id}";
    private const string WishlistDocMyItems = "/api/users/@me/wishlist/items";
    private const string WishlistDocMyWishlist = "/api/users/@me/wishlists/{id}";
    private const string WishlistDocMyItem = "/api/users/@me/wishlists/{id}/items/{id2}";
    private const string WishlistDocRecommendations = "/api/wishlist/gift-recommendations";

    // Wishlist Recommendation Reason (wishlist.mdx): the numeric values are not documented, so
    // WISHLIST is 0 and RECOMMENDATION is 1 in the order the table lists them.
    private const int WishlistDocReasonWishlist = 0;
    private const int WishlistDocReasonRecommendation = 1;


    // ---- GET /wishlists/{wishlist.id} ----------------------------------------------------------

    private static async Task<IResult> WishlistDocWishlistById(HttpContext http)
    {
        if (!HttpMethods.IsGet(http.Request.Method)) return MissingClientRoutes.MissingShape(http, WishlistDocById);
        var caller = await MissingClientRoutes.User(http);
        if (caller is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!WishlistDocTryRouteId(http, "id", out var id)) return Results.Json(new { });
        await using var db = await WishlistDocOpen(http);
        var wishlist = await WishlistDocLoadWishlist(db, null, id, http.RequestAborted);
        // Pinned legacy shape for a wishlist that does not exist (missing_users_contract.py).
        if (wishlist is null) return Results.Json(new { });
        // A private wishlist is only visible to its owner.
        if (wishlist.Visibility == 0 && wishlist.UserId != caller) return WishlistDocUnknownWishlist();
        return Results.Json(await WishlistDocWishlistJson(db, null, wishlist, http.RequestAborted));
    }

    // ---- /users/@me/wishlist/items -------------------------------------------------------------

    private static async Task<IResult> WishlistDocMyWishlistItems(HttpContext http)
    {
        var caller = await MissingClientRoutes.User(http);
        if (caller is null) return SpacebarHttp.Unauthenticated(http.Request);
        var callerId = caller.Value;
        if (HttpMethods.IsGet(http.Request.Method))
        {
            await using var db = await WishlistDocOpen(http);
            var existing = await WishlistDocLoadWishlistOfUser(db, null, callerId, http.RequestAborted);
            var items = existing is null ? [] : await WishlistDocLoadItems(db, null, existing.Id, http.RequestAborted);
            var owned = existing is null ? [] : await WishlistDocOwnedSkus(db, null, callerId, http.RequestAborted);
            return Results.Json(new { items = items.Select(item => WishlistDocWishlistItemJson(item, owned.Contains(item.SkuId))).ToList() });
        }
        if (!HttpMethods.IsPost(http.Request.Method)) return MissingClientRoutes.MissingShape(http, WishlistDocMyItems);

        var (body, bodyError) = await WishlistDocReadBody(http);
        if (bodyError is not null) return bodyError;
        var skuId = WishlistDocText(body, "sku_id");
        if (string.IsNullOrWhiteSpace(skuId)) return WishlistDocFieldError(http, "sku_id", "BASE_TYPE_REQUIRED", "This field is required");
        if (skuId.Length > 255) return WishlistDocUnknownSku();

        await using var conn = await WishlistDocOpen(http);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(http.RequestAborted);
        if (!await WishlistDocSkuExists(conn, tx, skuId, http.RequestAborted)) return WishlistDocUnknownSku();
        var wishlist = await WishlistDocGetOrCreateWishlist(conn, tx, callerId, http, http.RequestAborted);
        await using (var insert = AccountSql.Command(conn, """
            INSERT INTO dbo.wishlist_items (wishlist_id, sku_id, position)
            SELECT @wishlist, @sku, ISNULL(MAX(position), 0) + 1 FROM dbo.wishlist_items WHERE wishlist_id=@wishlist;
            """, tx, ("wishlist", wishlist.Id), ("sku", skuId)))
            await insert.ExecuteNonQueryAsync(http.RequestAborted);
        await WishlistDocTouch(conn, tx, wishlist.Id, http.RequestAborted);
        var json = await WishlistDocWishlistJson(conn, tx, wishlist, http.RequestAborted);
        await tx.CommitAsync(http.RequestAborted);
        return Results.Json(json);
    }

    // ---- /users/@me/wishlists/{wishlist.id} ----------------------------------------------------

    private static async Task<IResult> WishlistDocMyWishlistById(HttpContext http)
    {
        var caller = await MissingClientRoutes.User(http);
        if (caller is null) return SpacebarHttp.Unauthenticated(http.Request);
        var method = http.Request.Method;
        if (!HttpMethods.IsGet(method) && !HttpMethods.IsPatch(method))
        {
            // The hub stub answered DELETE with 204 and every other method with an empty object.
            if (HttpMethods.IsDelete(method)) return Results.NoContent();
            return MissingClientRoutes.MissingShape(http, WishlistDocMyWishlist);
        }
        if (!WishlistDocTryRouteId(http, "id", out var id)) return WishlistDocLegacyWishlistShape();
        await using var db = await WishlistDocOpen(http);
        var wishlist = await WishlistDocLoadWishlist(db, null, id, http.RequestAborted);
        if (HttpMethods.IsGet(method))
        {
            if (wishlist is null || wishlist.UserId != caller) return WishlistDocLegacyWishlistShape();
            return Results.Json(await WishlistDocWishlistJson(db, null, wishlist, http.RequestAborted));
        }

        // PATCH /users/@me/wishlists/{wishlist.id} -- Modify Wishlist.
        if (wishlist is null || wishlist.UserId != caller) return WishlistDocUnknownWishlist();
        var (body, bodyError) = await WishlistDocReadBody(http);
        if (bodyError is not null) return bodyError;
        int? visibility = null;
        if (body is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("visibility", out var raw))
        {
            if (raw.ValueKind != JsonValueKind.Number || !raw.TryGetInt32(out var value) || value is not (0 or 1))
                return WishlistDocFieldError(http, "visibility", "BASE_TYPE_CHOICES", "Value must be one of (0, 1)");
            visibility = value;
        }

        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(http.RequestAborted);
        await using (var update = AccountSql.Command(db, """
            UPDATE dbo.wishlists SET visibility=ISNULL(@visibility, visibility), updated_at=SYSUTCDATETIME() WHERE id=@id;
            """, tx, ("visibility", visibility), ("id", id)))
            await update.ExecuteNonQueryAsync(http.RequestAborted);
        var updated = await WishlistDocLoadWishlist(db, tx, id, http.RequestAborted);
        var json = await WishlistDocWishlistJson(db, tx, updated!, http.RequestAborted);
        await tx.CommitAsync(http.RequestAborted);
        return Results.Json(json);
    }

    // ---- /users/@me/wishlists/{wishlist.id}/items/{sku.id} -------------------------------------

    private static async Task<IResult> WishlistDocMyWishlistItem(HttpContext http)
    {
        var caller = await MissingClientRoutes.User(http);
        if (caller is null) return SpacebarHttp.Unauthenticated(http.Request);
        var method = http.Request.Method;
        if (!HttpMethods.IsGet(method) && !HttpMethods.IsPatch(method) && !HttpMethods.IsDelete(method))
            return MissingClientRoutes.MissingShape(http, WishlistDocMyItem);
        var skuId = WishlistDocRoute(http, "id2");
        if (!WishlistDocTryRouteId(http, "id", out var id) || string.IsNullOrEmpty(skuId))
            return HttpMethods.IsGet(method) ? Results.Json(new { }) : WishlistDocUnknownWishlist();
        await using var db = await WishlistDocOpen(http);
        var wishlist = await WishlistDocLoadWishlist(db, null, id, http.RequestAborted);
        if (wishlist is null || wishlist.UserId != caller)
            return HttpMethods.IsGet(method) ? Results.Json(new { }) : WishlistDocUnknownWishlist();

        if (HttpMethods.IsGet(method))
        {
            var item = (await WishlistDocLoadItems(db, null, id, http.RequestAborted)).FirstOrDefault(row => row.SkuId == skuId);
            if (item is null) return Results.Json(new { });
            var owned = await WishlistDocOwnedSkus(db, null, caller.Value, http.RequestAborted);
            return Results.Json(WishlistDocWishlistItemJson(item, owned.Contains(skuId)));
        }

        if (HttpMethods.IsPatch(method)) return await WishlistDocReposition(http, db, wishlist, skuId);

        // DELETE -- Remove Wishlist Item; returns the wishlist object.
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(http.RequestAborted);
        await using (var delete = AccountSql.Command(db,
            "DELETE FROM dbo.wishlist_items WHERE wishlist_id=@wishlist AND sku_id=@sku;", tx,
            ("wishlist", id), ("sku", skuId)))
            await delete.ExecuteNonQueryAsync(http.RequestAborted);
        await WishlistDocRenumber(db, tx, id, http.RequestAborted);
        await WishlistDocTouch(db, tx, id, http.RequestAborted);
        var json = await WishlistDocWishlistJson(db, tx, wishlist, http.RequestAborted);
        await tx.CommitAsync(http.RequestAborted);
        return Results.Json(json);
    }

    private static async Task<IResult> WishlistDocReposition(HttpContext http, SqlConnection db, WishlistDocWishlistRow wishlist, string skuId)
    {
        var (body, bodyError) = await WishlistDocReadBody(http);
        if (bodyError is not null) return bodyError;
        string? previous = WishlistDocText(body, "previous_sku_id");
        string? next = WishlistDocText(body, "next_sku_id");
        // Documented: both null answers 204 with no body.
        if (previous is null && next is null) return Results.NoContent();

        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(http.RequestAborted);
        var order = await WishlistDocLockedItemOrder(db, tx, wishlist.Id, http.RequestAborted);
        if (!order.Contains(skuId, StringComparer.Ordinal)) return WishlistDocUnknownSku();
        var remaining = order.Where(item => !string.Equals(item, skuId, StringComparison.Ordinal)).ToList();
        var index = remaining.Count;
        if (next is not null && remaining.IndexOf(next) is var nextIndex && nextIndex >= 0) index = nextIndex;
        else if (previous is not null && remaining.IndexOf(previous) is var previousIndex && previousIndex >= 0) index = previousIndex + 1;
        remaining.Insert(index, skuId);
        for (var position = 0; position < remaining.Count; position++)
        {
            await using var update = AccountSql.Command(db,
                "UPDATE dbo.wishlist_items SET position=@position WHERE wishlist_id=@wishlist AND sku_id=@sku;", tx,
                ("position", position), ("wishlist", wishlist.Id), ("sku", remaining[position]));
            await update.ExecuteNonQueryAsync(http.RequestAborted);
        }
        await WishlistDocTouch(db, tx, wishlist.Id, http.RequestAborted);
        var json = await WishlistDocWishlistJson(db, tx, wishlist, http.RequestAborted);
        await tx.CommitAsync(http.RequestAborted);
        return Results.Json(json);
    }

    // ---- GET /wishlist/gift-recommendations ----------------------------------------------------

    private static async Task<IResult> WishlistDocGiftRecommendations(HttpContext http)
    {
        if (!HttpMethods.IsGet(http.Request.Method)) return MissingClientRoutes.MissingShape(http, WishlistDocRecommendations);
        var caller = await MissingClientRoutes.User(http);
        if (caller is null) return SpacebarHttp.Unauthenticated(http.Request);
        var query = http.Request.Query;
        if (!WishlistDocTryQueryIds(query, "application_ids", out var applicationIds) ||
            !WishlistDocTryQueryIds(query, "user_ids", out var userIds))
            return WishlistDocFieldError(http, "application_ids", "BASE_TYPE_BAD_LENGTH", "Snowflake arrays must contain valid snowflakes");
        // Pinned legacy shape when neither required array is supplied (missing_users_contract.py).
        if (applicationIds.Count == 0 && userIds.Count == 0) return Results.Json(new { recommendations = Array.Empty<object>() });
        if (applicationIds.Count is 0 or > 10)
            return WishlistDocFieldError(http, "application_ids", "BASE_TYPE_BAD_LENGTH", "Must be between 1 and 10 in length");
        if (userIds.Count is 0 or > 5)
            return WishlistDocFieldError(http, "user_ids", "BASE_TYPE_BAD_LENGTH", "Must be between 1 and 5 in length");
        var max = 20;
        if (!string.IsNullOrEmpty(query["max_recommendations"]))
        {
            if (!int.TryParse(query["max_recommendations"], NumberStyles.None, CultureInfo.InvariantCulture, out max) || max is < 1 or > 30)
                return WishlistDocFieldError(http, "max_recommendations", "BASE_TYPE_BAD_LENGTH", "Must be between 1 and 30");
        }
        var localize = true;
        if (!string.IsNullOrEmpty(query["localize"]))
        {
            if (!bool.TryParse(query["localize"], out localize))
                return WishlistDocFieldError(http, "localize", "BASE_TYPE_BOOLEAN", "Value must be a boolean");
        }

        await using var db = await WishlistDocOpen(http);
        var ct = http.RequestAborted;
        // WISHLIST reasons: only public wishlists (or the caller's own) are disclosed.
        var reasons = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        var order = new List<string>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT w.user_id, i.sku_id FROM dbo.wishlists w
            JOIN dbo.wishlist_items i ON i.wishlist_id = w.id
            WHERE w.user_id IN (SELECT CONVERT(bigint, value) FROM OPENJSON(@users))
              AND (w.visibility = 1 OR w.user_id = @caller)
            ORDER BY w.user_id, i.position, i.sku_id;
            """, null, ("users", JsonSerializer.Serialize(userIds)), ("caller", caller)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var user = reader.GetInt64(0).ToString(CultureInfo.InvariantCulture);
                var sku = reader.GetString(1);
                if (!reasons.TryGetValue(sku, out var byUser)) reasons[sku] = byUser = new(StringComparer.Ordinal);
                byUser[user] = WishlistDocReasonWishlist;
                if (!order.Contains(sku, StringComparer.Ordinal)) order.Add(sku);
            }
        }

        // RECOMMENDATION reasons: catalog SKUs of the requested applications the user does not own.
        var catalog = new Dictionary<string, WishlistDocSkuRow>(StringComparer.Ordinal);
        await using (var cmd = AccountSql.Command(db, """
            SELECT id, application_id, type, product_line, name, slug, premium, exclusive, flags, access_type, created_at
            FROM dbo.store_skus
            WHERE application_id IN (SELECT CONVERT(bigint, value) FROM OPENJSON(@apps))
              AND id NOT IN (SELECT sku_id FROM dbo.store_item_deletions)
            ORDER BY application_id, created_at, id;
            """, null, ("apps", JsonSerializer.Serialize(applicationIds))))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var sku = WishlistDocReadSku(reader);
                catalog[sku.Id] = sku;
            }
        }

        var owned = new Dictionary<long, HashSet<string>>();
        foreach (var userId in userIds) owned[userId] = await WishlistDocOwnedSkus(db, null, userId, ct);
        foreach (var sku in catalog.Values)
        {
            foreach (var userId in userIds)
            {
                if (owned[userId].Contains(sku.Id)) continue;
                var key = userId.ToString(CultureInfo.InvariantCulture);
                if (!reasons.TryGetValue(sku.Id, out var byUser)) reasons[sku.Id] = byUser = new(StringComparer.Ordinal);
                if (!byUser.ContainsKey(key)) byUser[key] = WishlistDocReasonRecommendation;
                if (!order.Contains(sku.Id, StringComparer.Ordinal)) order.Add(sku.Id);
            }
        }

        var selected = order.Take(max).ToList();
        var selectedSkus = new List<Dictionary<string, object?>>();
        foreach (var sku in selected)
        {
            if (catalog.TryGetValue(sku, out var row)) { selectedSkus.Add(WishlistDocSkuJson(row)); continue; }
            var loaded = await WishlistDocLoadSku(db, null, sku, ct);
            if (loaded is not null) { catalog[sku] = loaded; selectedSkus.Add(WishlistDocSkuJson(loaded)); }
        }
        return Results.Json(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["skus"] = selectedSkus,
            ["skus_to_user_and_reason"] = selected.ToDictionary(
                sku => sku,
                sku => reasons[sku].ToDictionary(pair => pair.Key, pair => (object?)pair.Value),
                StringComparer.Ordinal),
            ["applications"] = await WishlistDocApplications(db, null,
                selectedSkus.Select(sku => sku["application_id"]).OfType<string>().Select(long.Parse), ct),
            ["user_discounts"] = Array.Empty<object>(),
            ["storefront_pricing"] = WishlistDocEmptyStorefrontPricing(),
        });
    }

    // ---- wishlist object ----------------------------------------------------------------------

    private sealed record WishlistDocWishlistRow(long Id, long UserId, int Visibility, DateTime CreatedAt, DateTime UpdatedAt);

    private sealed record WishlistDocSkuRow(string Id, long? ApplicationId, int Type, int ProductLine, string Name,
        string? Slug, bool Premium, bool Exclusive, long Flags, int AccessType, DateTime? CreatedAt);

    private sealed record WishlistDocWishlistItemRow(string SkuId, int Position, DateTime AddedAt, WishlistDocSkuRow? Sku);

    private static async Task<Dictionary<string, object?>> WishlistDocWishlistJson(SqlConnection db, SqlTransaction? tx,
        WishlistDocWishlistRow wishlist, CancellationToken ct)
    {
        var items = await WishlistDocLoadItems(db, tx, wishlist.Id, ct);
        var owned = await WishlistDocOwnedSkus(db, tx, wishlist.UserId, ct);
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = WishlistDocId(wishlist.Id),
            ["user_id"] = WishlistDocId(wishlist.UserId),
            ["wishlist_items"] = items.Select(item => WishlistDocWishlistItemJson(item, owned.Contains(item.SkuId))).ToList(),
            ["applications"] = await WishlistDocApplications(db, tx,
                items.Select(item => item.Sku?.ApplicationId).OfType<long>(), ct),
            ["storefront_pricing"] = WishlistDocEmptyStorefrontPricing(),
        };
    }

    private static Dictionary<string, object?> WishlistDocWishlistItemJson(WishlistDocWishlistItemRow item, bool owned) =>
        new(StringComparer.Ordinal)
        {
            ["sku_id"] = item.SkuId,
            ["sku_product_line"] = item.Sku?.ProductLine ?? 0,
            ["sku_name"] = item.Sku?.Name ?? item.SkuId,
            ["is_owned"] = owned,
            ["collectibles_item"] = null,
            ["bundle_items"] = null,
            ["sku"] = item.Sku is null ? WishlistDocMinimalSku(item.SkuId) : WishlistDocSkuJson(item.Sku),
        };

    private static Dictionary<string, object?> WishlistDocSkuJson(WishlistDocSkuRow sku) => new(StringComparer.Ordinal)
    {
        ["id"] = sku.Id,
        ["type"] = sku.Type,
        ["application_id"] = sku.ApplicationId is long application ? WishlistDocId(application) : null,
        ["product_line"] = sku.ProductLine,
        ["flags"] = sku.Flags,
        ["name"] = sku.Name,
        ["slug"] = sku.Slug ?? "",
        ["premium"] = sku.Premium,
        ["exclusive"] = sku.Exclusive,
        ["access_type"] = sku.AccessType,
        ["features"] = Array.Empty<int>(),
        ["created_at"] = WishlistDocStamp(sku.CreatedAt),
    };

    private static Dictionary<string, object?> WishlistDocMinimalSku(string skuId) => new(StringComparer.Ordinal)
    {
        ["id"] = skuId,
        ["type"] = 0,
        ["application_id"] = null,
        ["product_line"] = 0,
        ["flags"] = 0,
        ["name"] = skuId,
        ["slug"] = "",
        ["premium"] = false,
        ["exclusive"] = false,
        ["access_type"] = 1,
        ["features"] = Array.Empty<int>(),
        ["created_at"] = null,
    };

    private static Dictionary<string, object?> WishlistDocEmptyStorefrontPricing() => new(StringComparer.Ordinal)
    {
        ["sku_price_map"] = new Dictionary<string, object?>(StringComparer.Ordinal),
        ["pricing_result_id_map"] = new Dictionary<string, object?>(StringComparer.Ordinal),
        ["reward_result_id_map"] = new Dictionary<string, object?>(StringComparer.Ordinal),
    };

    private static async Task<List<Dictionary<string, object?>>> WishlistDocApplications(SqlConnection db, SqlTransaction? tx,
        IEnumerable<long> applicationIds, CancellationToken ct)
    {
        var ids = applicationIds.Distinct().ToArray();
        if (ids.Length == 0) return [];
        var rows = new List<Dictionary<string, object?>>();
        await using var cmd = AccountSql.Command(db, """
            SELECT id, name, description, icon, type, flags, verify_key, hook FROM dbo.applications
            WHERE id IN (SELECT CONVERT(bigint, value) FROM OPENJSON(@ids)) ORDER BY id;
            """, tx, ("ids", JsonSerializer.Serialize(ids)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetInt64(0);
            var flags = reader.IsDBNull(5) ? 0 : reader.GetInt32(5);
            var type = reader.IsDBNull(4) ? null : reader.GetString(4);
            rows.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = WishlistDocId(id),
                ["name"] = reader.IsDBNull(1) ? "" : reader.GetString(1),
                ["description"] = reader.IsDBNull(2) ? "" : reader.GetString(2),
                ["icon"] = reader.IsDBNull(3) ? null : reader.GetString(3),
                ["type"] = int.TryParse(type, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null,
                ["flags"] = flags,
                ["flags_new"] = flags.ToString(CultureInfo.InvariantCulture),
                ["verify_key"] = reader.IsDBNull(6) ? "" : reader.GetString(6),
                ["hook"] = !reader.IsDBNull(7) && reader.GetBoolean(7),
                ["is_verified"] = (flags & (1 << 16)) != 0,
                ["is_discoverable"] = false,
                ["is_monetized"] = false,
                ["storefront_available"] = true,
            });
        }
        return rows;
    }

    // ---- storage ------------------------------------------------------------------------------

    private static async Task<WishlistDocWishlistRow?> WishlistDocLoadWishlist(SqlConnection db, SqlTransaction? tx, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db,
            "SELECT id, user_id, visibility, created_at, updated_at FROM dbo.wishlists WHERE id=@id;", tx, ("id", id));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new WishlistDocWishlistRow(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetDateTime(3), reader.GetDateTime(4));
    }

    private static async Task<WishlistDocWishlistRow?> WishlistDocLoadWishlistOfUser(SqlConnection db, SqlTransaction? tx, long user, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db,
            "SELECT id, user_id, visibility, created_at, updated_at FROM dbo.wishlists WHERE user_id=@user;", tx, ("user", user));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new WishlistDocWishlistRow(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetDateTime(3), reader.GetDateTime(4));
    }

    private static async Task<WishlistDocWishlistRow> WishlistDocGetOrCreateWishlist(SqlConnection db, SqlTransaction tx, long user,
        HttpContext http, CancellationToken ct)
    {
        await using (var read = AccountSql.Command(db,
            "SELECT id, user_id, visibility, created_at, updated_at FROM dbo.wishlists WITH (UPDLOCK, HOLDLOCK) WHERE user_id=@user;",
            tx, ("user", user)))
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
                return new WishlistDocWishlistRow(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetDateTime(3), reader.GetDateTime(4));
        }
        var snowflake = http.RequestServices.GetRequiredService<SpacebarSnowflake>();
        var id = snowflake.Next();
        await using var insert = AccountSql.Command(db,
            "INSERT INTO dbo.wishlists (id, user_id) VALUES (@id, @user);", tx, ("id", id), ("user", user));
        await insert.ExecuteNonQueryAsync(ct);
        return (await WishlistDocLoadWishlist(db, tx, id, ct))!;
    }

    private static async Task<List<WishlistDocWishlistItemRow>> WishlistDocLoadItems(SqlConnection db, SqlTransaction? tx, long wishlist, CancellationToken ct)
    {
        var items = new List<WishlistDocWishlistItemRow>();
        await using var cmd = AccountSql.Command(db, """
            SELECT i.sku_id, i.position, i.added_at,
                   s.id, s.application_id, s.type, s.product_line, s.name, s.slug, s.premium, s.exclusive,
                   s.flags, s.access_type, s.created_at
            FROM dbo.wishlist_items i
            LEFT JOIN dbo.store_skus s ON s.id = i.sku_id
            WHERE i.wishlist_id=@wishlist
            ORDER BY i.position, i.sku_id;
            """, tx, ("wishlist", wishlist));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var sku = reader.IsDBNull(3) ? null : WishlistDocReadSku(reader, 3);
            items.Add(new WishlistDocWishlistItemRow(reader.GetString(0), reader.GetInt32(1), reader.GetDateTime(2), sku));
        }
        return items;
    }

    private static async Task<List<string>> WishlistDocLockedItemOrder(SqlConnection db, SqlTransaction tx, long wishlist, CancellationToken ct)
    {
        var order = new List<string>();
        await using var cmd = AccountSql.Command(db,
            "SELECT sku_id FROM dbo.wishlist_items WITH (UPDLOCK, HOLDLOCK) WHERE wishlist_id=@wishlist ORDER BY position, sku_id;",
            tx, ("wishlist", wishlist));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) order.Add(reader.GetString(0));
        return order;
    }

    private static async Task WishlistDocRenumber(SqlConnection db, SqlTransaction tx, long wishlist, CancellationToken ct)
    {
        var order = await WishlistDocLockedItemOrder(db, tx, wishlist, ct);
        for (var position = 0; position < order.Count; position++)
        {
            await using var update = AccountSql.Command(db,
                "UPDATE dbo.wishlist_items SET position=@position WHERE wishlist_id=@wishlist AND sku_id=@sku;", tx,
                ("position", position), ("wishlist", wishlist), ("sku", order[position]));
            await update.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task WishlistDocTouch(SqlConnection db, SqlTransaction tx, long wishlist, CancellationToken ct)
    {
        await using var update = AccountSql.Command(db,
            "UPDATE dbo.wishlists SET updated_at=SYSUTCDATETIME() WHERE id=@id;", tx, ("id", wishlist));
        await update.ExecuteNonQueryAsync(ct);
    }

    private static async Task<HashSet<string>> WishlistDocOwnedSkus(SqlConnection db, SqlTransaction? tx, long user, CancellationToken ct)
    {
        var owned = new HashSet<string>(StringComparer.Ordinal);
        await using var cmd = AccountSql.Command(db, """
            SELECT sku_id FROM dbo.entitlements WHERE user_id=@user AND deleted=0
            UNION
            SELECT sku_id FROM dbo.user_collectibles WHERE user_id=@user;
            """, tx, ("user", user));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) if (!reader.IsDBNull(0)) owned.Add(reader.GetString(0));
        return owned;
    }

    private static async Task<bool> WishlistDocSkuExists(SqlConnection db, SqlTransaction? tx, string sku, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT 1 FROM dbo.store_skus WHERE id=@id;", tx, ("id", sku));
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<WishlistDocSkuRow?> WishlistDocLoadSku(SqlConnection db, SqlTransaction? tx, string sku, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT id, application_id, type, product_line, name, slug, premium, exclusive, flags, access_type, created_at
            FROM dbo.store_skus WHERE id=@id;
            """, tx, ("id", sku));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? WishlistDocReadSku(reader) : null;
    }

    private static WishlistDocSkuRow WishlistDocReadSku(SqlDataReader reader, int offset = 0) => new(
        reader.GetString(offset),
        reader.IsDBNull(offset + 1) ? null : reader.GetInt64(offset + 1),
        reader.IsDBNull(offset + 2) ? 0 : reader.GetInt32(offset + 2),
        reader.IsDBNull(offset + 3) ? 0 : reader.GetInt32(offset + 3),
        reader.IsDBNull(offset + 4) ? "" : reader.GetString(offset + 4),
        reader.IsDBNull(offset + 5) ? null : reader.GetString(offset + 5),
        !reader.IsDBNull(offset + 6) && reader.GetBoolean(offset + 6),
        !reader.IsDBNull(offset + 7) && reader.GetBoolean(offset + 7),
        reader.IsDBNull(offset + 8) ? 0 : reader.GetInt64(offset + 8),
        reader.IsDBNull(offset + 9) ? 1 : reader.GetInt32(offset + 9),
        reader.IsDBNull(offset + 10) ? null : reader.GetDateTime(offset + 10));

    // ---- request helpers ----------------------------------------------------------------------

    private static async Task<SqlConnection> WishlistDocOpen(HttpContext http) =>
        await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);

    private static string? WishlistDocRoute(HttpContext http, string name) =>
        http.Request.RouteValues.TryGetValue(name, out var value) ? value?.ToString() : null;

    private static bool WishlistDocTryRouteId(HttpContext http, string name, out long id) =>
        long.TryParse(WishlistDocRoute(http, name), NumberStyles.None, CultureInfo.InvariantCulture, out id);

    private static async Task<(JsonElement? Body, IResult? WishlistDocError)> WishlistDocReadBody(HttpContext http)
    {
        if (http.Request.ContentLength is 0 or null && !http.Request.Headers.ContainsKey("Transfer-Encoding"))
            return (null, null);
        try
        {
            using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            return (document.RootElement.Clone(), null);
        }
        catch (JsonException)
        {
            return (null, WishlistDocError(400, 50109, "The request body contains invalid JSON."));
        }
    }

    private static string? WishlistDocText(JsonElement? body, string name)
    {
        if (body is not { ValueKind: JsonValueKind.Object } obj || !obj.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    private static bool WishlistDocTryQueryIds(IQueryCollection query, string key, out List<long> ids)
    {
        ids = [];
        foreach (var raw in query[key])
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var id)) { ids = []; return false; }
                ids.Add(id);
            }
        }
        ids = ids.Distinct().ToList();
        return true;
    }

    private static string WishlistDocId(long id) => id.ToString(CultureInfo.InvariantCulture);

    private static string? WishlistDocStamp(DateTime? at) =>
        at?.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static IResult WishlistDocError(int status, int code, string message) =>
        Results.Json(new { code, message }, statusCode: status);

    private static IResult WishlistDocUnknownWishlist() => WishlistDocError(404, 0, "Unknown Wishlist");

    private static IResult WishlistDocUnknownSku() => WishlistDocError(404, 10027, "Unknown SKU");

    private static IResult WishlistDocLegacyWishlistShape() => Results.Json(new { items = Array.Empty<object>() });

    private static IResult WishlistDocFieldError(HttpContext http, string field, string code, string message) =>
        Results.Json(new
        {
            code = 50035,
            message = "Invalid Form Body",
            errors = new Dictionary<string, object> { [field] = new { _errors = new[] { new { code, message } } } },
            request = SpacebarHttp.RequestLine(http.Request),
        }, statusCode: 400);

    // Registration entry point called from RegisterUsersMissing; the hub already maps these
    // five patterns.
    private static void RegisterWishlistDocs()
    {
        Handle("/api/wishlists/{id}", WishlistDocWishlistById);
        Handle("/api/users/@me/wishlist/items", WishlistDocMyWishlistItems);
        Handle("/api/users/@me/wishlists/{id}", WishlistDocMyWishlistById);
        Handle("/api/users/@me/wishlists/{id}/items/{id2}", WishlistDocMyWishlistItem);
        Handle("/api/wishlist/gift-recommendations", WishlistDocGiftRecommendations);
    }
}
