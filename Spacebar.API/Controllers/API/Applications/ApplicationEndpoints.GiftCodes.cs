// SPDX-License-Identifier: AGPL-3.0-or-later
// Entitlement gift-code routes from docs.discord.food pages/resources/entitlement.mdx
// (discord-userdoccers master). Consolidated from Docs/EntitlementDocGaps.cs into the
// ApplicationEndpoints partials that already own the application/entitlement surface.
//
// dbo.store_skus / dbo.entitlements (0073) hold SKUs and grants but there is no gift-code table,
// so the gift-code ledger is process-local, like the billing orders in Missing/BillingMissing.cs.
// Redeeming a code still grants a real dbo.entitlements row through GrantEntitlement.
//
// The canary hub (Extras/MissingClientRoutes.cs) already registers /entitlements/gift-codes/{id}
// and /users/@me/entitlements/gift-codes/{id} for every method. Those templates keep serving
// numeric entitlement ids; the documented gift-code routes use a regex constraint that excludes
// digit-only values, so a code (alphanumeric) reaches these handlers while the legacy id routes
// keep winning for pure snowflakes (same pattern as Extras/AuthExtras.cs).
//
// Gateway: EventProducers.cs documents that upstream dispatches no ENTITLEMENT_*/GIFT_CODE_*
// event, so these handlers publish nothing.
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    private sealed class GiftCode
    {
        public required string Code { get; init; }
        public required string SkuId { get; init; }
        public required long ApplicationId { get; init; }
        public required long UserId { get; init; }
        public int Flags { get; init; }
        public int Uses { get; set; }
        public int MaxUses { get; init; } = 1;
        public bool Redeemed { get; set; }
        public bool Redeeming { get; set; }
        public DateTimeOffset? ExpiresAt { get; init; }
        public string? BatchId { get; init; }
        public string[]? EntitlementBranches { get; init; }
        public int? GiftStyle { get; init; }
        public string? SubscriptionPlanId { get; init; }
    }

    private sealed class GiftCodeBatch
    {
        public required long Id { get; init; }
        public required long ApplicationId { get; init; }
        public required string SkuId { get; init; }
        public required int Amount { get; init; }
        public string? Description { get; init; }
        public string[]? EntitlementBranches { get; init; }
        public DateTimeOffset? EntitlementStartsAt { get; init; }
        public DateTimeOffset? EntitlementEndsAt { get; init; }
        public List<string> Codes { get; } = [];
    }

    private static readonly ConcurrentDictionary<string, GiftCode> GiftCodes = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<long, GiftCodeBatch> GiftCodeBatches = new();
    private static readonly Lock GiftCodeLock = new();

    internal static void MapEntitlementDocGaps(WebApplication app)
    {
        void Map(string method, string path, Func<Request, Task<IResult>> handler) =>
            app.MapMethods(path, [method], (Func<HttpContext, Task<IResult>>)(context => Run(context, handler)));

        // GET/POST /users/@me/entitlements/gift-codes
        Map("GET", "/api/users/@me/entitlements/gift-codes", ListUserGiftCodes);
        Map("POST", "/api/users/@me/entitlements/gift-codes", CreateUserGiftCode);
        // DELETE /users/@me/entitlements/gift-codes/{gift_code.code}: the hub's {id} route keeps
        // answering numeric ids with 204; codes reach the real revoke.
        app.MapDelete("/api/users/@me/entitlements/gift-codes/{code:regex(\\D)}",
            (Func<HttpContext, Task<IResult>>)(context => Run(context, RevokeUserGiftCode)));
        // GET /users/@me/entitlements/gift-codes/{gift_code.code}: the caller's own gift code.
        app.MapGet("/api/users/@me/entitlements/gift-codes/{code:regex(\\D)}",
            (Func<HttpContext, Task<IResult>>)(context => Run(context, GetUserGiftCode)));
        // Digit-only ids never reach the regex route; answer them from the same store instead of {}.
        MissingClientRoutes.Handle("/api/users/@me/entitlements/gift-codes/{id}", context =>
        {
            string id = context.Request.RouteValues["id"]?.ToString() ?? "";
            var sessions = context.RequestServices.GetRequiredService<SpacebarSessions>();
            long? caller = sessions.FindUserAsync(context.Request.Headers.Authorization, context.RequestAborted).GetAwaiter().GetResult();
            if (caller is null) return Task.FromResult<IResult>(SpacebarHttp.Unauthenticated(context.Request));
            if (!HttpMethods.IsGet(context.Request.Method)) return Task.FromResult<IResult>(Results.NoContent());
            lock (GiftCodeLock)
                if (GiftCodes.TryGetValue(id, out var own) && own.UserId == caller)
                    return Task.FromResult<IResult>(Results.Json(GiftCodeJson(own)));
            return Task.FromResult<IResult>(Results.Json(new { }));
        });

        // GET /entitlements/gift-codes/{gift_code.code} is documented as unauthenticated.
        app.MapGet("/api/entitlements/gift-codes/{code:regex(\\D)}", GetGiftCode);
        // POST /entitlements/gift-codes/{gift_code.code}/redeem
        app.MapPost("/api/entitlements/gift-codes/{code:regex(\\D)}/redeem",
            (Func<HttpContext, Task<IResult>>)(context => Run(context, RedeemGiftCode)));

        // /applications/{application.id}/gift-code-batches
        Map("GET", "/api/applications/{appId:long}/gift-code-batches", ListGiftCodeBatches);
        Map("POST", "/api/applications/{appId:long}/gift-code-batches", CreateGiftCodeBatch);
        Map("GET", "/api/applications/{appId:long}/gift-code-batches/{batchId}", GetGiftCodeBatch);
    }

    // ---- gift code objects ---------------------------------------------------------------------

    private static string GiftTimestamp(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static string? GiftTimestamp(DateTimeOffset? at) => at is DateTimeOffset value ? GiftTimestamp(value) : null;

    private static Dictionary<string, object?> GiftCodeJson(GiftCode gift, Dictionary<string, object?>? sku = null,
        bool withSubscriptionPlan = false)
    {
        var json = new Dictionary<string, object?>
        {
            ["code"] = gift.Code,
            ["sku_id"] = gift.SkuId,
            ["application_id"] = AccountSql.Id(gift.ApplicationId),
            ["flags"] = gift.Flags,
            ["uses"] = gift.Uses,
            ["max_uses"] = gift.MaxUses,
            ["redeemed"] = gift.Redeemed,
            ["expires_at"] = GiftTimestamp(gift.ExpiresAt),
            ["user"] = new Dictionary<string, object?> { ["id"] = AccountSql.Id(gift.UserId) },
        };
        if (gift.BatchId is not null) json["batch_id"] = gift.BatchId;
        if (gift.EntitlementBranches is { Length: > 0 } branches) json["entitlement_branches"] = branches;
        if (gift.GiftStyle is int style) json["gift_style"] = style;
        if (gift.SubscriptionPlanId is string plan)
        {
            json["subscription_plan_id"] = plan;
            // There is no subscription-plan catalog table in this tree; the documented plan
            // projection is the id-only partial object.
            if (withSubscriptionPlan) json["subscription_plan"] = new Dictionary<string, object?> { ["id"] = plan };
        }
        if (sku is not null) json["sku"] = sku;
        return json;
    }

    private static Dictionary<string, object?> GiftCodeBatchJson(GiftCodeBatch batch)
    {
        var json = new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(batch.Id),
            ["sku_id"] = batch.SkuId,
            ["amount"] = batch.Amount,
        };
        if (batch.Description is not null) json["description"] = batch.Description;
        if (batch.EntitlementBranches is { Length: > 0 } branches) json["entitlement_branches"] = branches;
        if (GiftTimestamp(batch.EntitlementStartsAt) is string starts) json["entitlement_starts_at"] = starts;
        if (GiftTimestamp(batch.EntitlementEndsAt) is string ends) json["entitlement_ends_at"] = ends;
        return json;
    }

    private static IResult GiftCodeUnknown() => Results.Json(new { code = 10038, message = "Unknown Gift Code" }, statusCode: 404);
    private static GuildError GiftCodeUnknownError() => new(404, 10038, "Unknown Gift Code");
    private static GuildError GiftCodeRedeemedError() => new(400, 10038, "Gift code already redeemed");
    private static GuildError GiftCodeExpiredError() => new(400, 10038, "Gift code expired");

    private static string NewGiftCode()
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        while (true)
        {
            string code = RandomNumberGenerator.GetString(alphabet, 24);
            if (!GiftCodes.ContainsKey(code)) return code;
        }
    }

    private static HashSet<string> GiftCodeQueryIds(HttpRequest request, string name)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (!request.Query.TryGetValue(name, out var values)) return ids;
        foreach (string? value in values)
            foreach (string part in (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                ids.Add(part);
        return ids;
    }

    // ---- user gift codes -----------------------------------------------------------------------

    private static Task<IResult> ListUserGiftCodes(Request r)
    {
        var skuIds = GiftCodeQueryIds(r.Http.Request, "sku_ids");
        string planId = r.Http.Request.Query["subscription_plan_id"].ToString();
        GiftCode[] codes;
        lock (GiftCodeLock)
            codes = GiftCodes.Values.Where(code => code.UserId == r.User).ToArray();
        var rows = codes
            .Where(code => skuIds.Count == 0 || skuIds.Contains(code.SkuId))
            .Where(code => planId.Length == 0 || code.SubscriptionPlanId == planId)
            .OrderBy(code => code.Code, StringComparer.Ordinal)
            .Select(code => GiftCodeJson(code))
            .ToArray();
        return Task.FromResult<IResult>(Results.Json(rows));
    }

    private static async Task<IResult> CreateUserGiftCode(Request r)
    {
        var body = await r.Body();
        GuildInput.Only(body, "sku_id", "subscription_plan_id", "gift_style");
        string skuId = RequiredSku(body);
        string? planId = null;
        if (body.TryGetProperty("subscription_plan_id", out var plan) && plan.ValueKind != JsonValueKind.Null)
            planId = AccountSql.Id(GuildInput.Id(plan, "subscription_plan_id"));
        int? giftStyle = null;
        if (body.TryGetProperty("gift_style", out var style) && style.ValueKind != JsonValueKind.Null)
            giftStyle = GuildInput.Number(style, "gift_style", 1, 12);

        if (await r.Db.Scalar("SELECT application_id FROM dbo.store_skus WHERE id=@sku", ("sku", skuId)) is not long appId)
            throw new GuildError(404, 10027, "Unknown SKU");
        // "Requires an eligible giftable entitlement": an active, unconsumed grant of the SKU.
        if (await r.Db.Scalar(
                "SELECT TOP 1 id FROM dbo.entitlements WHERE user_id=@u AND sku_id=@sku AND deleted=0 AND consumed=0",
                ("u", r.User), ("sku", skuId)) is null)
            throw new GuildError(400, 50035, "You do not own a giftable entitlement for this SKU");

        var gift = new GiftCode
        {
            Code = NewGiftCode(),
            SkuId = skuId,
            ApplicationId = appId,
            UserId = r.User,
            GiftStyle = giftStyle,
            SubscriptionPlanId = planId,
        };
        lock (GiftCodeLock) GiftCodes[gift.Code] = gift;
        return Results.Json(GiftCodeJson(gift));
    }

    private static Task<IResult> GetUserGiftCode(Request r)
    {
        string code = r.Http.Request.RouteValues["code"]?.ToString() ?? string.Empty;
        GiftCode? gift;
        lock (GiftCodeLock) GiftCodes.TryGetValue(code, out gift);
        if (gift is null || gift.UserId != r.User) return Task.FromResult(GiftCodeUnknown());
        return Task.FromResult<IResult>(Results.Json(GiftCodeJson(gift)));
    }

    private static async Task<IResult> RevokeUserGiftCode(Request r)
    {
        string code = r.Http.Request.RouteValues["code"]?.ToString() ?? string.Empty;
        lock (GiftCodeLock)
        {
            if (GiftCodes.TryGetValue(code, out var gift) && gift.UserId == r.User)
                GiftCodes.TryRemove(code, out _);
        }
        // The documented success is 204; keep the hub's permissive answer for unknown codes.
        return Results.NoContent();
    }

    // ---- public gift code lookup / redeem -------------------------------------------------------

    private static async Task<IResult> GetGiftCode(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        string code = http.Request.RouteValues["code"]?.ToString() ?? string.Empty;
        GiftCode? gift;
        lock (GiftCodeLock) GiftCodes.TryGetValue(code, out gift);
        if (gift is null) return GiftCodeUnknown();

        Dictionary<string, object?>? sku = null;
        if (http.Request.Query["with_application"].ToString().Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            await using var db = await database.OpenAsync(ct);
            sku = await GiftCodeSku(db, null, gift, withApplication: true, ct);
        }
        bool withPlan = http.Request.Query["with_subscription_plan"].ToString().Equals("true", StringComparison.OrdinalIgnoreCase);
        return Results.Json(GiftCodeJson(gift, sku, withPlan));
    }

    private static async Task<Dictionary<string, object?>?> GiftCodeSku(SqlConnection db, SqlTransaction? tx,
        GiftCode gift, bool withApplication, CancellationToken ct)
    {
        var sku = new Dictionary<string, object?>();
        await using (var cmd = AccountSql.Command(db,
            "SELECT id, application_id, type, product_line, name, slug, premium, exclusive, flags, access_type FROM dbo.store_skus WHERE id=@id",
            tx, ("id", gift.SkuId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return null;
            sku["id"] = reader.GetString(0);
            sku["application_id"] = reader.IsDBNull(1) ? null : AccountSql.Id(reader.GetInt64(1));
            sku["type"] = reader.GetInt32(2);
            sku["product_line"] = reader.GetInt32(3);
            sku["name"] = reader.GetString(4);
            sku["slug"] = reader.IsDBNull(5) ? null : reader.GetString(5);
            sku["premium"] = reader.GetBoolean(6);
            sku["exclusive"] = reader.GetBoolean(7);
            sku["flags"] = reader.GetInt64(8);
            sku["access_type"] = reader.GetInt32(9);
        }
        if (!withApplication) return sku;

        await using var app = AccountSql.Command(db,
            "SELECT id, name, icon, description, bot_public, bot_require_code_grant, owner_id, verify_key FROM dbo.applications WHERE id=@app",
            tx, ("app", gift.ApplicationId));
        await using var appReader = await app.ExecuteReaderAsync(ct);
        if (await appReader.ReadAsync(ct))
            sku["application"] = new Dictionary<string, object?>
            {
                ["id"] = AccountSql.Id(appReader.GetInt64(0)),
                ["name"] = appReader.GetString(1),
                ["icon"] = appReader.IsDBNull(2) ? null : appReader.GetString(2),
                ["description"] = appReader.GetString(3),
                ["bot_public"] = appReader.GetBoolean(4),
                ["bot_require_code_grant"] = appReader.GetBoolean(5),
                ["owner"] = new Dictionary<string, object?> { ["id"] = AccountSql.Id(appReader.GetInt64(6)) },
                ["verify_key"] = appReader.GetString(7),
            };
        return sku;
    }

    private static async Task<IResult> RedeemGiftCode(Request r)
    {
        string code = r.Http.Request.RouteValues["code"]?.ToString() ?? string.Empty;
        var body = await r.OptionalBody();
        GuildInput.Only(body, "payment_source_id", "channel_id", "gateway_checkout_context");
        if (body.TryGetProperty("payment_source_id", out var source) && source.ValueKind != JsonValueKind.Null)
            GuildInput.String(source, "payment_source_id", 0, 255);
        if (body.TryGetProperty("channel_id", out var channel) && channel.ValueKind != JsonValueKind.Null)
            GuildInput.Id(channel, "channel_id");
        if (body.TryGetProperty("gateway_checkout_context", out var checkout) && checkout.ValueKind is not (JsonValueKind.Null or JsonValueKind.Object))
            throw GuildError.Invalid("gateway_checkout_context");

        GiftCode gift;
        lock (GiftCodeLock)
        {
            if (!GiftCodes.TryGetValue(code, out gift!)) throw GiftCodeUnknownError();
            if (gift.Redeeming || gift.Redeemed || gift.Uses >= gift.MaxUses) throw GiftCodeRedeemedError();
            if (gift.ExpiresAt is { } expires && expires <= DateTimeOffset.UtcNow) throw GiftCodeExpiredError();
            gift.Redeeming = true;
        }
        try
        {
            var product = new Dictionary<string, object?> { ["name"] = gift.SkuId, ["type"] = 0 };
            await using (var sku = AccountSql.Command(r.Connection,
                "SELECT name, type FROM dbo.store_skus WHERE id=@id", r.Transaction, ("id", gift.SkuId)))
            await using (var reader = await sku.ExecuteReaderAsync(r.Ct))
                if (await reader.ReadAsync(r.Ct))
                {
                    product["name"] = reader.GetString(0);
                    product["type"] = reader.GetInt32(1);
                }

            var entitlement = await AccountEndpoints.GrantEntitlement(r.Connection, r.Transaction,
                r.Http.RequestServices.GetRequiredService<SpacebarSnowflake>(), r.User, gift.SkuId, product,
                gift.ApplicationId, 6, r.Ct);
            lock (GiftCodeLock)
            {
                gift.Redeeming = false;
                gift.Redeemed = true;
                gift.Uses++;
            }
            return Results.Json(entitlement);
        }
        catch
        {
            lock (GiftCodeLock) gift.Redeeming = false;
            throw;
        }
    }

    // ---- application gift code batches ----------------------------------------------------------

    // The page requires the application owner (or a member/developer of the owning team).
    private static async Task<GuildRow> AuthorizedGiftBatchApp(Request r, bool write)
    {
        var app = await FindApp(r, r.Id("appId"));
        if (r.OAuth is { } oauth)
        {
            if (oauth.ApplicationId != app.Id()) throw new GuildError(403, 50001, "Missing Access");
            return app;
        }
        if (app.Id("owner_id") == r.User) return app;
        if (app["team_id"] is not null &&
            await r.Db.Scalar("SELECT TOP 1 role FROM dbo.team_members WHERE team_id=@t AND user_id=@u AND membership_state=2",
                ("t", app.Id("team_id")), ("u", r.User)) is string role &&
            (!write || role is "admin" or "developer"))
            return app;
        throw AppDenied();
    }

    private static async Task<IResult> ListGiftCodeBatches(Request r)
    {
        var app = await AuthorizedGiftBatchApp(r, write: false);
        GiftCodeBatch[] batches;
        lock (GiftCodeLock)
            batches = GiftCodeBatches.Values.Where(batch => batch.ApplicationId == app.Id()).OrderBy(batch => batch.Id).ToArray();
        return Results.Json(batches.Select(GiftCodeBatchJson).ToArray());
    }

    private static async Task<IResult> CreateGiftCodeBatch(Request r)
    {
        var app = await AuthorizedGiftBatchApp(r, write: true);
        var body = await r.Body();
        GuildInput.Only(body, "sku_id", "amount", "description", "entitlement_branches",
            "entitlement_starts_at", "entitlement_ends_at");
        string skuId = RequiredSku(body);
        if (!body.TryGetProperty("amount", out var amountValue)) throw GuildError.Invalid("amount");
        int amount = GuildInput.Number(amountValue, "amount", 1, 2500);
        string? description = body.TryGetProperty("description", out var descriptionValue) && descriptionValue.ValueKind != JsonValueKind.Null
            ? GuildInput.String(descriptionValue, "description", 0, 256) : null;
        string[]? branches = null;
        if (body.TryGetProperty("entitlement_branches", out var branchesValue) && branchesValue.ValueKind != JsonValueKind.Null)
        {
            if (branchesValue.ValueKind != JsonValueKind.Array) throw GuildError.Invalid("entitlement_branches");
            branches = branchesValue.EnumerateArray().Select(value => AccountSql.Id(GuildInput.Id(value, "entitlement_branches"))).ToArray();
        }
        DateTimeOffset? startsAt = GiftTimestamp(body, "entitlement_starts_at");
        DateTimeOffset? endsAt = GiftTimestamp(body, "entitlement_ends_at");

        if (await r.Db.Scalar("SELECT application_id FROM dbo.store_skus WHERE id=@sku", ("sku", skuId)) is not long skuApp ||
            skuApp != app.Id())
            throw new GuildError(404, 10027, "Unknown SKU");

        var batch = new GiftCodeBatch
        {
            Id = r.Next(),
            ApplicationId = app.Id(),
            SkuId = skuId,
            Amount = amount,
            Description = description,
            EntitlementBranches = branches,
            EntitlementStartsAt = startsAt,
            EntitlementEndsAt = endsAt,
        };
        lock (GiftCodeLock)
        {
            for (int i = 0; i < amount; i++)
            {
                var gift = new GiftCode
                {
                    Code = NewGiftCode(),
                    SkuId = skuId,
                    ApplicationId = batch.ApplicationId,
                    UserId = r.User,
                    BatchId = AccountSql.Id(batch.Id),
                    EntitlementBranches = branches,
                };
                GiftCodes[gift.Code] = gift;
                batch.Codes.Add(gift.Code);
            }
            GiftCodeBatches[batch.Id] = batch;
        }
        return Results.Json(GiftCodeBatchJson(batch));
    }

    private static DateTimeOffset? GiftTimestamp(JsonElement body, string field)
    {
        if (!body.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String ||
            !DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
            throw GuildError.Invalid(field);
        return at;
    }

    private static async Task<IResult> GetGiftCodeBatch(Request r)
    {
        var app = await AuthorizedGiftBatchApp(r, write: false);
        GiftCodeBatch? batch = null;
        if (long.TryParse(r.Http.Request.RouteValues["batchId"]?.ToString(), NumberStyles.None,
                CultureInfo.InvariantCulture, out long id))
            lock (GiftCodeLock)
                if (GiftCodeBatches.TryGetValue(id, out var found) && found.ApplicationId == app.Id())
                    batch = found;
        if (batch is null) throw new GuildError(404, 10038, "Unknown Gift Code Batch");
        string csv = "code,sku_id\n" + string.Join('\n', batch.Codes.Select(code => code + "," + batch.SkuId));
        return Results.File(Encoding.UTF8.GetBytes(csv), "text/csv", $"gift-code-batch-{batch.Id}.csv");
    }
}
