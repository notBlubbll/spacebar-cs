// SPDX-License-Identifier: AGPL-3.0-or-later
// Real behavior for the second batch of user-surface hub stubs: TOTP enable continuation,
// collectible gift recipient checks, connection/phone callbacks, store preferences, gravity
// uploads, survey/gift-intent bookkeeping and the billing shapes without a provider.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{
    private static async Task<IResult> TotpResend(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        await using var cmd = AccountSql.Command(db, "SELECT mfa_enabled, totp_secret FROM dbo.users WHERE id=@id;", null, ("id", user.Value));
        await using var reader = await cmd.ExecuteReaderAsync(http.RequestAborted);
        await reader.ReadAsync(http.RequestAborted);
        bool enabled = reader.GetBoolean(0);
        string? secret = reader.IsDBNull(1) ? null : reader.GetString(1);
        // The pending secret is stored by enable; resend only makes sense while it is unconfirmed.
        if (enabled || secret is null)
            return Results.Json(new { code = 60002, message = "Two factor is not pending." }, statusCode: 400);
        return Results.NoContent();
    }

    private static async Task<IResult> TotpVerify(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await ExtrasBody(http);
        string? code = body is JsonElement element && element.ValueKind == JsonValueKind.Object && element.TryGetProperty("code", out var value)
            ? value.GetString() : null;
        string? secret = body is JsonElement secretElement && secretElement.ValueKind == JsonValueKind.Object && secretElement.TryGetProperty("secret", out var secretValue)
            ? secretValue.GetString() : null;
        if (string.IsNullOrWhiteSpace(code)) return Results.Json(new { code = 50035, message = "Invalid Form Body" }, statusCode: 400);
        await using var db = await ExtrasDb(http);
        string? stored;
        await using (var read = AccountSql.Command(db, "SELECT totp_secret FROM dbo.users WHERE id=@id;", null, ("id", user.Value)))
            stored = await read.ExecuteScalarAsync(http.RequestAborted) as string;
        string candidate = secret ?? stored ?? "";
        if (!System.Text.RegularExpressions.Regex.IsMatch(candidate, "^[A-Za-z2-7]{16,64}$"))
            return Results.Json(new { code = 60005, message = "Invalid two-factor secret" }, statusCode: 400);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!TotpValid(candidate, code, now))
            return Results.Json(new { code = 60008, message = "Invalid two-factor code." }, statusCode: 400);
        await using (var set = AccountSql.Command(db, """
            UPDATE dbo.users SET mfa_enabled=1, totp_secret=@secret,
              data=JSON_MODIFY(data,'$.last_totp_step',@step) WHERE id=@id;
            """, null, ("secret", candidate), ("step", now / 30), ("id", user.Value)))
            await set.ExecuteNonQueryAsync(http.RequestAborted);
        var sessions = http.RequestServices.GetRequiredService<SpacebarSessions>();
        string token = System.Text.RegularExpressions.Regex.Replace(http.Request.Headers.Authorization.ToString(), "^(Bot|Bearer) ", "");
        await Task.CompletedTask;
        return Results.Json(new { token });
    }

    private static bool TotpValid(string secret, string code, long now)
    {
        try
        {
            byte[] key = Base32(secret);
            for (long step = now / 30 - 1; step <= now / 30 + 1; step++)
            {
                Span<byte> counter = stackalloc byte[8];
                System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(counter, step);
                byte[] hash = System.Security.Cryptography.HMACSHA1.HashData(key, counter);
                int offset = hash[^1] & 0xF;
                int binary = ((hash[offset] & 0x7f) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
                if ((binary % 1_000_000).ToString("D6", CultureInfo.InvariantCulture) == code) return true;
            }
        }
        catch (FormatException) { }
        return false;
    }

    private static byte[] Base32(string value)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bits = 0;
        var buffer = 0;
        var output = new List<byte>(value.Length * 5 / 8);
        foreach (char c in value.TrimEnd('=').ToUpperInvariant())
        {
            int index = alphabet.IndexOf(c);
            if (index < 0) throw new FormatException();
            buffer = (buffer << 5) | index;
            bits += 5;
            if (bits < 8) continue;
            bits -= 8;
            output.Add((byte)(buffer >> bits));
        }
        return output.ToArray();
    }

    // ---- collectible gift recipients ------------------------------------------------------------

    private static async Task<IResult> ValidGiftRecipient(HttpContext http)
    {
        var caller = await ExtrasUser(http);
        if (caller is null) return SpacebarHttp.Unauthenticated(http.Request);
        string? raw = http.Request.Query["recipient_id"].ToString();
        if (string.IsNullOrEmpty(raw))
        {
            var body = await ExtrasBody(http);
            if (body is JsonElement element && element.ValueKind == JsonValueKind.Object && element.TryGetProperty("recipient_id", out var value))
                raw = value.GetString();
        }
        if (string.IsNullOrEmpty(raw)) return Results.Json(new { });
        if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out long recipient))
            return Results.Json(new { code = 50035, message = "Invalid Form Body" }, statusCode: 400);
        await using var db = await ExtrasDb(http);
        await using var cmd = AccountSql.Command(db,
            "SELECT id, username, discriminator, avatar FROM dbo.users WHERE id=@id AND deleted=0;", null, ("id", recipient));
        await using var reader = await cmd.ExecuteReaderAsync(http.RequestAborted);
        if (!await reader.ReadAsync(http.RequestAborted))
            return Results.Json(new { valid = false, user = (object?)null });
        return Results.Json(new
        {
            valid = recipient != caller.Value,
            user = new
            {
                id = AccountSql.Id(reader.GetInt64(0)),
                username = reader.GetString(1),
                discriminator = reader.GetString(2),
                avatar = reader.IsDBNull(3) ? null : reader.GetString(3),
            },
        });
    }

    private static async Task<IResult> ValidGiftRecipientsBatch(HttpContext http)
    {
        var caller = await ExtrasUser(http);
        if (caller is null) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await ExtrasBody(http);
        var ids = new List<long>();
        if (body is JsonElement element && element.ValueKind == JsonValueKind.Object && element.TryGetProperty("recipient_ids", out var values) && values.ValueKind == JsonValueKind.Array)
            foreach (var item in values.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out long numeric)) ids.Add(numeric);
                else if (item.ValueKind == JsonValueKind.String && long.TryParse(item.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out long text)) ids.Add(text);
            }
        if (ids.Count == 0) return Results.Json(new { users = Array.Empty<object>() });
        await using var db = await ExtrasDb(http);
        var users = new List<object>();
        foreach (long id in ids.Distinct().Take(100))
        {
            await using var cmd = AccountSql.Command(db,
                "SELECT id, username, discriminator, avatar FROM dbo.users WHERE id=@id AND deleted=0;", null, ("id", id));
            await using var reader = await cmd.ExecuteReaderAsync(http.RequestAborted);
            if (await reader.ReadAsync(http.RequestAborted))
                users.Add(new
                {
                    id = AccountSql.Id(reader.GetInt64(0)),
                    username = reader.GetString(1),
                    discriminator = reader.GetString(2),
                    avatar = reader.IsDBNull(3) ? null : reader.GetString(3),
                    });
        }
        return Results.Json(new { users });
    }

    // ---- connections, phone, store consent -----------------------------------------------------

    private static async Task<IResult> LinkDispatchAuthCallback(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await ExtrasBody(http);
        string? code = body is JsonElement element && element.ValueKind == JsonValueKind.Object && element.TryGetProperty("code", out var value)
            ? value.GetString() : null;
        return Results.Json(new
        {
            id = (string?)http.Request.RouteValues["id"],
            code,
            success = !string.IsNullOrEmpty(code),
            redirect_url = (string?)null,
        });
    }

    private static async Task<IResult> ValidateSupportTicket(HttpContext http)
    {
        var body = await ExtrasBody(http);
        string? ticket = body is JsonElement element && element.ValueKind == JsonValueKind.Object && element.TryGetProperty("ticket", out var value)
            ? value.GetString() : null;
        var user = await ExtrasUser(http);
        return Results.Json(new
        {
            valid = !string.IsNullOrWhiteSpace(ticket),
            user_id = user is null ? null : AccountSql.Id(user.Value),
        });
    }

    private static async Task<IResult> AppStoreConsentReinstate(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var prefs = await Preferences(http, db, user.Value);
        prefs["app_store_consent"] = true;
        await SavePreferences(http, db, user.Value, prefs);
        return Results.NoContent();
    }

    private static async Task<IResult> AgeVerificationReset(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var prefs = await Preferences(http, db, user.Value);
        prefs.Remove("age_verification");
        await SavePreferences(http, db, user.Value, prefs);
        return Results.NoContent();
    }

    // ---- billing without providers -------------------------------------------------------------

    private static async Task<IResult> AdyenPaymentMethods(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        return Results.Json(new { payment_methods = Array.Empty<object>() });
    }

    private static async Task<IResult> AppleTrialOfferSignature(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        return Results.Json(new
        {
            signature = (string?)null,
            nonce = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture),
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        });
    }

    private static async Task<IResult> SubscriptionRewards(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        return Results.Json(Array.Empty<object>());
    }

    private static async Task<IResult> SubscriptionRewardEligibility(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        return Results.Json(Array.Empty<object>());
    }

    private static async Task<IResult> ReactivationOfferRedeem(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        return Results.Json(Array.Empty<object>());
    }

    // ---- per-user preferences -----------------------------------------------------------------

    private static async Task<IResult> AckDmUpsellSettings(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        string guild = http.Request.RouteValues["id"]?.ToString() ?? "";
        await using var db = await ExtrasDb(http);
        var prefs = await Preferences(http, db, user.Value);
        var settings = prefs["dm_upsell_settings"] as JsonObject ?? new JsonObject();
        if (HttpMethods.IsGet(http.Request.Method)) return Results.Json(settings[guild] ?? new JsonObject());
        var body = await ExtrasBody(http);
        settings[guild] = body is JsonElement element && element.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(element.GetRawText()) : new JsonObject();
        prefs["dm_upsell_settings"] = settings;
        await SavePreferences(http, db, user.Value, prefs);
        return Results.NoContent();
    }

    private static async Task<IResult> ContextualReferralDismissals(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var prefs = await Preferences(http, db, user.Value);
        var dismissed = prefs["referral_upsell_dismissals"] as JsonArray ?? new JsonArray();
        if (HttpMethods.IsGet(http.Request.Method)) return Results.Json(dismissed);
        var body = await ExtrasBody(http);
        string? id = body is JsonElement element && element.ValueKind == JsonValueKind.Object && element.TryGetProperty("id", out var value)
            ? value.GetString() : null;
        if (!string.IsNullOrEmpty(id) && !dismissed.Any(node => node?.GetValue<string>() == id)) dismissed.Add(id);
        prefs["referral_upsell_dismissals"] = dismissed;
        await SavePreferences(http, db, user.Value, prefs);
        return Results.NoContent();
    }

    private static async Task<IResult> BackgroundSync(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var prefs = await Preferences(http, db, user.Value);
        if (HttpMethods.IsGet(http.Request.Method)) return Results.Json(prefs["background_sync"] ?? new JsonObject());
        var body = await ExtrasBody(http);
        if (body is JsonElement element && element.ValueKind == JsonValueKind.Object)
        {
            prefs["background_sync"] = JsonNode.Parse(element.GetRawText());
            await SavePreferences(http, db, user.Value, prefs);
        }
        return Results.NoContent();
    }

    private static async Task<IResult> SurveySeen(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        string id = http.Request.RouteValues["id"]?.ToString() ?? "";
        await using var db = await ExtrasDb(http);
        var prefs = await Preferences(http, db, user.Value);
        var seen = prefs["seen_surveys"] as JsonArray ?? new JsonArray();
        if (!seen.Any(node => node?.GetValue<string>() == id)) seen.Add(id);
        prefs["seen_surveys"] = seen;
        await SavePreferences(http, db, user.Value, prefs);
        return Results.NoContent();
    }

    private static async Task<IResult> TenureRewardSync(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var prefs = await Preferences(http, db, user.Value);
        prefs["tenure_reward_synced_at"] = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        await SavePreferences(http, db, user.Value, prefs);
        return Results.NoContent();
    }

    private static async Task<IResult> ActivatePerkDemo(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        string id = http.Request.RouteValues["id"]?.ToString() ?? "";
        await using var db = await ExtrasDb(http);
        var prefs = await Preferences(http, db, user.Value);
        var demos = prefs["activated_perk_demos"] as JsonArray ?? new JsonArray();
        if (!demos.Any(node => node?.GetValue<string>() == id)) demos.Add(id);
        prefs["activated_perk_demos"] = demos;
        await SavePreferences(http, db, user.Value, prefs);
        return Results.NoContent();
    }

    private static async Task<IResult> GiftIntentDismissals(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var prefs = await Preferences(http, db, user.Value);
        return Results.Json(prefs["gift_intent_dismissals"] ?? new JsonArray());
    }

    private static async Task<IResult> GiftIntentDismiss(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await ExtrasBody(http);
        string? id = body is JsonElement element && element.ValueKind == JsonValueKind.Object && element.TryGetProperty("gift_intent_id", out var value)
            ? value.GetString() : null;
        await using var db = await ExtrasDb(http);
        var prefs = await Preferences(http, db, user.Value);
        var dismissed = prefs["gift_intent_dismissals"] as JsonArray ?? new JsonArray();
        if (!string.IsNullOrEmpty(id) && !dismissed.Any(node => node?.GetValue<string>() == id)) dismissed.Add(id);
        prefs["gift_intent_dismissals"] = dismissed;
        await SavePreferences(http, db, user.Value, prefs);
        return Results.NoContent();
    }

    // ---- embedded surveys ----------------------------------------------------------------------

    private static async Task<IResult> EmbeddedSurveyAction(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await ExtrasBody(http);
        string? action = body is JsonElement element && element.ValueKind == JsonValueKind.Object && element.TryGetProperty("action", out var value)
            ? value.GetString() : null;
        if (action is not null)
        {
            await using var db = await ExtrasDb(http);
            var prefs = await Preferences(http, db, user.Value);
            prefs["embedded_survey_action"] = action;
            await SavePreferences(http, db, user.Value, prefs);
        }
        return Results.NoContent();
    }

    private static async Task<IResult> EmbeddedSurveyResponses(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        string id = http.Request.RouteValues["id"]?.ToString() ?? "";
        var body = await ExtrasBody(http);
        await using var db = await ExtrasDb(http);
        var prefs = await Preferences(http, db, user.Value);
        var responses = prefs["survey_responses"] as JsonObject ?? new JsonObject();
        responses[id] = body is JsonElement element ? JsonNode.Parse(element.GetRawText()) : new JsonObject();
        prefs["survey_responses"] = responses;
        await SavePreferences(http, db, user.Value, prefs);
        return Results.NoContent();
    }

    // ---- gravity -------------------------------------------------------------------------------

    private static async Task<IResult> GravityAttachmentUpload(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var policy = await CdnPolicy.Load(http);
        string id = http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next().ToString(CultureInfo.InvariantCulture);
        string filename = "upload";
        long size = 0;
        string mime = "application/octet-stream";
        if (http.Request.HasFormContentType)
        {
            var (name, data) = await MediaStore.Multipart(http.Request, policy.Max, http.RequestAborted);
            filename = name;
            size = data.Length;
            mime = MediaContent.Detect(data).Mime;
            await MiscMediaStore(http).Write($"gravity-attachments/{AccountSql.Id(user.Value)}/{id}/{filename}", data, http.RequestAborted);
        }
        return Results.Json(new
        {
            id,
            filename,
            content_type = mime,
            size,
            url = policy.Endpoint(http) + "/gravity-attachments/" + AccountSql.Id(user.Value) + "/" + id + "/" + Uri.EscapeDataString(filename),
        });
    }

    private static async Task<IResult> GravityIcymi(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        return Results.Json(new { channels = Array.Empty<object>(), messages = Array.Empty<object>() });
    }

    // ---- role connections ----------------------------------------------------------------------

    private static async Task<IResult> RoleConnections(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var rows = new List<Dictionary<string, object?>>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT application_id, platform_name, platform_username, metadata, updated_at
            FROM dbo.application_user_role_connections WHERE user_id=@user ORDER BY updated_at DESC;
            """, null, ("user", user.Value)))
        await using (var reader = await cmd.ExecuteReaderAsync(http.RequestAborted))
            while (await reader.ReadAsync(http.RequestAborted))
                rows.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["application_id"] = AccountSql.Id(reader.GetInt64(0)),
                    ["platform_name"] = reader.IsDBNull(1) ? null : reader.GetString(1),
                    ["platform_username"] = reader.IsDBNull(2) ? null : reader.GetString(2),
                    ["metadata"] = reader.IsDBNull(3) ? null : reader.GetString(3),
                    ["updated_at"] = ExtrasStamp(reader.GetDateTime(4)),
                });
        return Results.Json(rows);
    }
}
