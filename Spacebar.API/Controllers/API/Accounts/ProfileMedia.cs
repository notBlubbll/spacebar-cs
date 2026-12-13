// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using System.Globalization;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private sealed record ProfileImage(string Category, string Hash, byte[] Bytes);
    private static async Task<ProfileImage> DecodeProfileImage(HttpContext http, string field, JsonElement value)
    {
        var invalid = Field(field, "IMAGE_INVALID", "Expected a base64-encoded PNG, JPEG, GIF or WebP image.");
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not string uri) throw invalid;
        var comma = uri.IndexOf(',');
        if (comma is <= 0 or > 64 || !uri.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) || !uri[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) throw invalid;
        var policy = await CdnPolicy.Load(http);
        int maximum = policy.Max;
        if (uri.Length - comma - 1 > (maximum + 2L) / 3 * 4) throw Field(field, "IMAGE_TOO_LARGE", "Image exceeds the instance upload limit.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(uri[(comma + 1)..]); } catch (FormatException) { throw invalid; }
        if (bytes.Length == 0 || bytes.Length > maximum) throw invalid;
        var info = MediaContent.Detect(bytes);
        var declared = uri[5..(comma - 7)];
        if (!info.Mime.StartsWith("image/", StringComparison.Ordinal) || !(string.Equals(declared, info.Mime, StringComparison.OrdinalIgnoreCase) || declared == "image/png" && info.Mime == "image/apng")) throw invalid;
        string hash = (info.Animated ? "a_" : "") + Convert.ToHexStringLower(MD5.HashData(bytes)); // Upstream CDN content identifier only.
        try { return new(field == "avatar" ? "avatars" : "banners", hash, info.StripMetadata(bytes)); }
        catch (BadHttpRequestException) { throw invalid; }
    }

    private static async Task<string?> DecorationData(SqlConnection db, SqlTransaction tx, IServiceProvider? services, long user, long sku, CancellationToken ct)
    {
        await using (var cmd = AccountSql.Command(db, """
            SELECT asset,CASE WHEN approved=1 AND (uploader_id=@u OR EXISTS (SELECT 1 FROM OPENJSON(allowed_user_ids) WHERE TRY_CONVERT(bigint,[value])=@u)
              OR EXISTS (SELECT 1 FROM dbo.members m CROSS APPLY OPENJSON(allowed_guild_ids) a WHERE m.id=@u AND m.guild_id=TRY_CONVERT(bigint,a.value))
              OR EXISTS (SELECT 1 FROM dbo.members m JOIN dbo.member_roles mr ON mr.[index]=m.[index] CROSS APPLY OPENJSON(allowed_role_ids) a WHERE m.id=@u AND mr.role_id=TRY_CONVERT(bigint,a.value))) THEN 1 ELSE 0 END
            FROM dbo.avatar_decorations WHERE id=@sku;
            """, tx, ("u", user), ("sku", sku)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                if (reader.GetInt32(1) != 1) throw Field("avatar_decoration_sku_id", "40018", "You do not have access to this avatar decoration.");
                return JsonSerializer.Serialize(new { asset = reader.GetString(0), sku_id = AccountSql.Id(sku), expires_at = (string?)null });
            }
        }
        // Shop decorations are mirrored products, not avatar_decorations rows: require ownership and
        // reuse the product's own asset.
        if (services is null || CommunityEndpoints.MirroredProduct(services, sku.ToString(CultureInfo.InvariantCulture)) is not { } product
            || product.GetValueOrDefault("type") is not 0) return null;
        await using (var owned = AccountSql.Command(db, """
            SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.user_collectibles WHERE user_id=@u AND sku_id=@sku)
                OR EXISTS (SELECT 1 FROM dbo.entitlements WHERE user_id=@u AND sku_id=@sku AND deleted=0) THEN 1 ELSE 0 END;
            """, tx, ("u", user), ("sku", sku.ToString(CultureInfo.InvariantCulture))))
            if (Convert.ToInt32(await owned.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) != 1)
                throw Field("avatar_decoration_sku_id", "40018", "You do not have access to this avatar decoration.");
        if ((product.GetValueOrDefault("items") as object[])?.FirstOrDefault() is not Dictionary<string, object?> item
            || item.GetValueOrDefault("asset") is not string asset) return null;
        // users.avatar_decoration_id has an FK to avatar_decorations, so materialize the mirrored
        // decoration once; it then also answers the approved/access branch above on later saves.
        await using (var materialize = AccountSql.Command(db, """
            INSERT INTO dbo.avatar_decorations (id, asset, approved, uploader_id, [public], allowed_user_ids, allowed_guild_ids, allowed_role_ids)
            SELECT @sku, @asset, 1, NULL, 1, '[]', '[]', '[]'
            WHERE NOT EXISTS (SELECT 1 FROM dbo.avatar_decorations WITH (UPDLOCK,HOLDLOCK) WHERE id=@sku);
            """, tx, ("sku", sku), ("asset", asset)))
            await materialize.ExecuteNonQueryAsync(ct);
        return JsonSerializer.Serialize(new { asset, sku_id = AccountSql.Id(sku), expires_at = (string?)null });
    }

    private static async Task<string?> DisplayStyle(SqlConnection db, SqlTransaction tx, long user, Dictionary<string,JsonElement> fields, CancellationToken ct)
    {
        // Plain read on the caller's connection and transaction.
        string? stored;
        await using (var ef = EfAccountReads.Bound(db, tx))
            stored = await EfAccountReads.DisplayNameStyles(ef, user, ct);
        var style = stored is string json ? JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(json) ?? [] : [];
        foreach (var (name,value) in fields)
        {
            if (value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var reset) && reset == 0) { style.Clear(); continue; }
            bool valid = name == "colors" ? value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= 16 && value.EnumerateArray().All(v => Color(v, out _)) :
                value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n > 0;
            if (!valid) throw Field("display_name_" + name, "BASE_TYPE_INVALID", "Invalid display name style.");
            style[name] = value;
        }
        return style.Count == 0 ? null : JsonSerializer.Serialize(style);
    }
}
