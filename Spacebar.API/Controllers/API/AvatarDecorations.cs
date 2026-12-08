using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static class AvatarDecorations
{
    private static readonly string[] AccessLists = ["allowed_user_ids", "allowed_guild_ids", "allowed_role_ids"];
    private const string Projection = """
        SELECT d.id, d.approved, d.[public], u.id, u.username, u.discriminator, u.avatar,
               u.bot, u.[system], u.banner, u.accent_color, u.public_flags
        FROM dbo.avatar_decorations d JOIN dbo.users u ON u.id = d.uploader_id
        """;

    public static void MapAvatarDecorations(this WebApplication app)
    {
        var catalog = app.MapGroup("/_spacebar/api/v1/avatar_decorations").AddEndpointFilter(InstanceEndpoints.RequireSession);
        catalog.MapGet("", List);
        catalog.MapPatch("/{id:long}", Update);
        
        // Shop system (all free) - collectibles
        var shop = app.MapGroup("/api").AddEndpointFilter(InstanceEndpoints.RequireSession);
        shop.MapGet("/collectibles-shop", GetShop);
        shop.MapPost("/collectibles-shop/purchase", PurchaseCollectible);
        shop.MapGet("/users/@me/collectibles", GetUserCollectibles);
    }

    private static object PublicEntry(SqlDataReader row, bool available) => new
    {
        id = AccountSql.Id(row.GetInt64(0)), approved = row.GetBoolean(1), @public = row.GetBoolean(2), available,
        uploader = new
        {
            id = AccountSql.Id(row.GetInt64(3)), username = row.GetString(4), discriminator = row.GetString(5),
            avatar = row.IsDBNull(6) ? null : row.GetString(6), avatar_decoration_data = (object?)null,
            bot = row.GetBoolean(7), system = row.GetBoolean(8), banner = row.IsDBNull(9) ? null : row.GetString(9),
            accent_color = row.IsDBNull(10) ? (int?)null : row.GetInt32(10), public_flags = row.GetValue(11)
        }
    };

    private static async Task<IResult> List(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, Projection + "\n" + """
            WHERE d.approved = 1 AND (d.[public] = 1 OR d.uploader_id = @user
                OR EXISTS (SELECT 1 FROM OPENJSON(d.allowed_user_ids) a WHERE TRY_CONVERT(bigint, a.value) = @user)
                OR EXISTS (SELECT 1 FROM OPENJSON(d.allowed_guild_ids) a JOIN dbo.members m ON m.guild_id = TRY_CONVERT(bigint, a.value) WHERE m.id = @user)
                OR EXISTS (SELECT 1 FROM OPENJSON(d.allowed_role_ids) a JOIN dbo.member_roles mr ON mr.role_id = TRY_CONVERT(bigint, a.value)
                           JOIN dbo.members m ON m.[index] = mr.[index] WHERE m.id = @user))
            ORDER BY d.id DESC;
            """, null, ("user", ClientCompatibility.UserId(http)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var entries = new List<object>();
        while (await reader.ReadAsync(ct)) entries.Add(PublicEntry(reader, true));
        return Results.Ok(entries);
    }

    private static async Task<IResult> Update(long id, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        IResult Invalid() => Results.BadRequest(new { code = 50035, message = "Invalid Form Body", request = SpacebarHttp.RequestLine(http.Request) });
        if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Any(p => p.Name != "public" && !AccessLists.Contains(p.Name))) return Invalid();
        bool? visibility = null;
        if (body.TryGetProperty("public", out var visible))
        {
            if (visible.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return Invalid();
            visibility = visible.GetBoolean();
        }
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var select = AccountSql.Command(db, "SELECT uploader_id, allowed_user_ids, allowed_guild_ids, allowed_role_ids FROM dbo.avatar_decorations WITH (UPDLOCK, HOLDLOCK) WHERE id = @id", tx, ("id", id));
        var lists = new string[AccessLists.Length];
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return Results.NotFound(new { code = 404, message = "AvatarDecoration could not be found", request = SpacebarHttp.RequestLine(http.Request) });
            if (reader.IsDBNull(0) || reader.GetInt64(0) != ClientCompatibility.UserId(http))
                return Results.Json(new { code = 0, message = "You do not have permission to update this avatar decoration", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 403);
            for (var i = 0; i < lists.Length; i++)
            {
                lists[i] = reader.GetString(i + 1);
                if (!body.TryGetProperty(AccessLists[i], out var change)) continue;
                if (change.ValueKind != JsonValueKind.Object || change.EnumerateObject().Any(p => p.Name is not ("add" or "remove"))) return Invalid();
                var existing = JsonSerializer.Deserialize<List<JsonElement>>(lists[i])!;
                foreach (var operation in new[] { "add", "remove" })
                {
                    if (!change.TryGetProperty(operation, out var items)) continue;
                    if (items.ValueKind != JsonValueKind.Array) return Invalid();
                    var ids = new HashSet<long>();
                    foreach (var item in items.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String || !long.TryParse(item.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0) return Invalid();
                        if (operation == "add") existing.Add(JsonSerializer.SerializeToElement(n));
                        else ids.Add(n);
                    }
                    if (operation == "remove") existing.RemoveAll(e => long.TryParse(e.ToString(), out var n) && ids.Contains(n));
                }
                lists[i] = JsonSerializer.Serialize(existing);
            }
        }
        await using var update = AccountSql.Command(db, """
            UPDATE dbo.avatar_decorations SET [public] = COALESCE(@visible,[public]),
                allowed_user_ids = @users, allowed_guild_ids = @guilds, allowed_role_ids = @roles WHERE id = @id;
            """, tx, ("users", lists[0]), ("guilds", lists[1]), ("roles", lists[2]), ("id", id));
        update.Parameters.Add("@visible", SqlDbType.Bit).Value = (object?)visibility ?? DBNull.Value;
        await update.ExecuteNonQueryAsync(ct);
        await using var lookup = AccountSql.Command(db, Projection + " WHERE d.id = @id", tx, ("id", id));
        object entry;
        await using (var reader = await lookup.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            entry = PublicEntry(reader, reader.GetBoolean(2));
        }
        await tx.CommitAsync(ct);
        return Results.Ok(entry);
    }

    // ==================== Shop System (All Free) ====================

    /// <summary>
    /// Collectible item types from discord-oss
    /// </summary>
    private static readonly string[] CollectibleTypes = ["avatar_decoration", "profile_effect", "nameplate", "frame"];

    /// <summary>
    /// Sample shop items - in production these would come from database/config
    /// All items are FREE (Spacebar philosophy)
    /// </summary>
    private static readonly ShopCategory[] ShopCategories =
    [
        new("decorations", "Avatar Decorations", "Customize your avatar with animated decorations", [
            new("deco_sparkle", "Sparkle", "avatar_decoration", "Sparkly animation around your avatar", "sparkle_deco"),
            new("deco_hearts", "Hearts", "avatar_decoration", "Floating hearts around your avatar", "hearts_deco"),
            new("deco_fire", "Fire", "avatar_decoration", "Flames around your avatar", "fire_deco"),
            new("deco_rainbow", "Rainbow", "avatar_decoration", "Rainbow aura around your avatar", "rainbow_deco"),
            new("deco_stars", "Stars", "avatar_decoration", "Twinkling stars around your avatar", "stars_deco")
        ]),
        new("effects", "Profile Effects", "Add visual effects to your profile", [
            new("effect_galaxy", "Galaxy", "profile_effect", "Galaxy background effect", "galaxy_effect"),
            new("effect_aurora", "Aurora", "profile_effect", "Aurora borealis effect", "aurora_effect"),
            new("effect_rain", "Rain", "profile_effect", "Gentle rain effect", "rain_effect"),
            new("effect_snow", "Snow", "profile_effect", "Falling snow effect", "snow_effect"),
            new("effect_leaves", "Leaves", "profile_effect", "Autumn leaves effect", "leaves_effect")
        ]),
        new("nameplates", "Nameplates", "Special nameplate styles", [
            new("nameplate_gold", "Gold", "nameplate", "Golden nameplate style", "gold_nameplate"),
            new("nameplate_silver", "Silver", "nameplate", "Silver nameplate style", "silver_nameplate"),
            new("nameplate_neon", "Neon", "nameplate", "Neon glow nameplate", "neon_nameplate"),
            new("nameplate_gradient", "Gradient", "nameplate", "Gradient nameplate", "gradient_nameplate")
        ]),
        new("frames", "Profile Frames", "Decorative frames for your profile", [
            new("frame_ornate", "Ornate", "frame", "Ornate decorative frame", "ornate_frame"),
            new("frame_minimal", "Minimal", "frame", "Clean minimal frame", "minimal_frame"),
            new("frame_cosmic", "Cosmic", "frame", "Space-themed frame", "cosmic_frame"),
            new("frame_nature", "Nature", "frame", "Nature-themed frame", "nature_frame")
        ])
    ];

    private record ShopCategory(string Id, string Name, string Description, ShopItem[] Items);
    private record ShopItem(string SkuId, string Name, string Type, string Description, string Asset);

    /// <summary>
    /// GET /api/collectibles-shop - Browse the shop (all items are free)
    /// </summary>
    private static async Task<IResult> GetShop(HttpContext http, SpacebarDatabase database, InstanceSettings settings, string? tab, CancellationToken ct)
    {
        var userId = ClientCompatibility.UserId(http);
        var cdn = (settings.Cdn ?? "").TrimEnd('/');
        
        // Get user's owned items
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, 
            "SELECT sku_id FROM dbo.user_collectibles WHERE user_id = @userId;", 
            null, ("userId", userId));
        
        var owned = new HashSet<string>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                owned.Add(reader.GetString(0));
        }

        // Filter by tab if specified
        var categories = string.IsNullOrEmpty(tab) 
            ? ShopCategories 
            : ShopCategories.Where(c => c.Id == tab).ToArray();

        return Results.Json(new
        {
            shop_blocks = categories.Select(cat => new
            {
                id = cat.Id,
                name = cat.Name,
                description = cat.Description,
                items = cat.Items.Select(item => new
                {
                    sku_id = item.SkuId,
                    name = item.Name,
                    type = item.Type,
                    description = item.Description,
                    asset = item.Asset,
                    asset_url = $"{cdn}/collectibles/{item.Asset}.png",
                    price = 0, // Everything is free!
                    owned = owned.Contains(item.SkuId)
                })
            }),
            categories = ShopCategories.Select(c => new { id = c.Id, name = c.Name })
        });
    }

    /// <summary>
    /// POST /api/collectibles-shop/purchase - Purchase a collectible (always succeeds - everything is free!)
    /// </summary>
    private static async Task<IResult> PurchaseCollectible(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarEvents events, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return Results.BadRequest(new { code = 50035, message = "Invalid Form Body" });

        if (!body.TryGetProperty("sku_id", out var skuProp) || skuProp.ValueKind != JsonValueKind.String)
            return Results.BadRequest(new { code = 50035, message = "sku_id is required" });
        
        var skuId = skuProp.GetString()!;
        
        // Find the item in shop
        ShopItem? item = null;
        foreach (var category in ShopCategories)
        {
            item = category.Items.FirstOrDefault(i => i.SkuId == skuId);
            if (item != null) break;
        }
        
        if (item == null)
            return Results.NotFound(new { code = 10060, message = "Unknown SKU" });

        var userId = ClientCompatibility.UserId(http);
        
        await using var db = await database.OpenAsync(ct);
        
        // Check if already owned
        await using var checkCmd = AccountSql.Command(db,
            "SELECT 1 FROM dbo.user_collectibles WHERE user_id = @userId AND sku_id = @skuId;",
            null, ("userId", userId), ("skuId", skuId));
        
        if (await checkCmd.ExecuteScalarAsync(ct) is not null)
        {
            // Already owned - return success anyway
            return Results.Json(new
            {
                success = true,
                sku_id = skuId,
                already_owned = true
            });
        }

        // Grant the item (FREE!)
        await using var insertCmd = AccountSql.Command(db,
            "INSERT INTO dbo.user_collectibles (user_id, sku_id, item_type) VALUES (@userId, @skuId, @type);",
            null, ("userId", userId), ("skuId", skuId), ("type", item.Type));
        await insertCmd.ExecuteNonQueryAsync(ct);

        // Update user's collectibles JSON if applicable
        if (item.Type == "avatar_decoration")
        {
            // Could update user's collectibles column here if needed
        }

        events.PublishToUser(userId, "USER_COLLECTIBLES_UPDATE", new { sku_id = skuId, type = item.Type });

        return Results.Json(new
        {
            success = true,
            sku_id = skuId,
            item = new
            {
                name = item.Name,
                type = item.Type,
                description = item.Description
            }
        });
    }

    /// <summary>
    /// GET /api/users/@me/collectibles - Get user's owned collectibles
    /// </summary>
    private static async Task<IResult> GetUserCollectibles(HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        var userId = ClientCompatibility.UserId(http);
        var cdn = (settings.Cdn ?? "").TrimEnd('/');
        
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db,
            "SELECT sku_id, item_type, purchased_at FROM dbo.user_collectibles WHERE user_id = @userId ORDER BY purchased_at DESC;",
            null, ("userId", userId));
        
        var collectibles = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var skuId = reader.GetString(0);
            var itemType = reader.GetString(1);
            var purchasedAt = reader.GetDateTime(2);
            
            // Find item details from shop
            ShopItem? item = null;
            foreach (var category in ShopCategories)
            {
                item = category.Items.FirstOrDefault(i => i.SkuId == skuId);
                if (item != null) break;
            }

            collectibles.Add(new
            {
                sku_id = skuId,
                type = itemType,
                name = item?.Name ?? skuId,
                description = item?.Description,
                asset = item?.Asset,
                asset_url = item != null ? $"{cdn}/collectibles/{item.Asset}.png" : null,
                purchased_at = purchasedAt
            });
        }

        return Results.Json(new { collectibles });
    }
}
