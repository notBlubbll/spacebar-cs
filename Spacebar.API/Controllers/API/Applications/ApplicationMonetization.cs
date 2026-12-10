// SPDX-License-Identifier: AGPL-3.0-or-later
// Application monetization reads backed by the native SKU/entitlement tables
// (Spacebar.DbModel/Sql/0073_store_skus_entitlements.sql).
//
// discord-oss returns [] from both handlers (applications/#application_id/entitlements.ts and
// skus.ts), so an application with no grants still answers []. Rows appear once the collectible
// grant handlers persist a SKU/entitlement; provider-backed purchases stay blocked.
namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    private static async Task<IResult> ApplicationEntitlements(Request r)
    {
        // The pinned handler ignores the id; a malformed one is the same [] as an unknown one.
        if (!long.TryParse(r.Http.Request.RouteValues["appId"]?.ToString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var appId) || appId <= 0)
            return Results.Json(Array.Empty<object>());
        // The pinned handler destructures exclude_consumed but never applies it (TODO); the
        // native listing honours it now that there are rows to filter.
        var excludeConsumed = r.Http.Request.Query["exclude_consumed"].ToString() == "true";
        await using var cmd = AccountSql.Command(r.Connection,
            $"""
            SELECT id, sku_id, application_id, user_id, guild_id, type, deleted, consumed, gift_code_flags, starts_at, ends_at
            FROM dbo.entitlements
            WHERE deleted=0 AND application_id=@app{(excludeConsumed ? " AND consumed=0" : "")}
            ORDER BY created_at DESC, id DESC;
            """, r.Transaction, ("app", appId));
        await using var reader = await cmd.ExecuteReaderAsync(r.Ct);
        var rows = new List<Dictionary<string, object?>>();
        while (await reader.ReadAsync(r.Ct)) rows.Add(AccountEndpoints.ReadEntitlement(reader));
        return Results.Json(rows);
    }

    private static async Task<IResult> ApplicationSkus(Request r)
    {
        if (!long.TryParse(r.Http.Request.RouteValues["appId"]?.ToString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var appId) || appId <= 0)
            return Results.Json(Array.Empty<object>());
        await using var cmd = AccountSql.Command(r.Connection,
            """
            SELECT id, CONVERT(varchar(20), application_id) application_id, type, product_line, name, slug,
                   premium, exclusive, flags, access_type, CONVERT(varchar(33), created_at, 126) created_at
            FROM dbo.store_skus WHERE application_id=@app ORDER BY created_at, id;
            """, r.Transaction, ("app", appId));
        await using var reader = await cmd.ExecuteReaderAsync(r.Ct);
        var rows = new List<Dictionary<string, object?>>();
        while (await reader.ReadAsync(r.Ct)) rows.Add(AccountSql.Row(reader));
        return Results.Json(rows);
    }
}
