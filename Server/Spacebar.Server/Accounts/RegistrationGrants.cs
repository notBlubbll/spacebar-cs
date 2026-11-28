// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private static async Task<IResult> GenerateRegistrationTokens(HttpContext http, SpacebarDatabase database, IConfiguration config, CancellationToken ct)
    {
        if ((Me(http).Rights & (1L | 1L << 50)) == 0) return Error(403, 50013, "Missing rights.");
        int Number(string name, int fallback, int min, int max)
        {
            if (!http.Request.Query.TryGetValue(name, out var text)) return fallback;
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < min || value > max)
                throw Field(name, "BASE_TYPE_INVALID", $"Expected an integer from {min} to {max}.");
            return value;
        }
        int count = Number("count", 1, 1, 100), length = Number("length", 255, 32, 512);
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db, config, ct);
        var lifetime = policy.Get("security_defaultRegistrationTokenExpiration", 604800000);
        if (lifetime <= 0) throw new InvalidOperationException("Invalid registration-token lifetime.");
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        var grants = new List<string>();
        string origin = (config["Spacebar:PublicOrigin"] ?? "http://localhost:3001").TrimEnd('/');
        for (int i = 0; i < count; i++)
        {
            var grant = RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", length);
            await using var command = AccountSql.Command(db, """
                INSERT dbo.valid_registration_tokens(token,created_at,expires_at) VALUES (@hash,SYSUTCDATETIME(),DATEADD(millisecond,@lifetime,SYSUTCDATETIME()));
                """, tx, ("hash", "sb1:" + TicketHash(grant)), ("lifetime", lifetime));
            await command.ExecuteNonQueryAsync(ct);
            grants.Add(http.Request.Query.ContainsKey("include_url") ? origin + "/register?token=" + grant : grant);
        }
        await tx.CommitAsync(ct);
        return http.Request.Query.ContainsKey("plain") ? Results.Text(string.Join('\n', grants)) : Results.Json(new { tokens = grants });
    }

    private static async Task<bool> ConsumeRegistrationGrant(SqlConnection db, SqlTransaction tx, HttpRequest request, CancellationToken ct)
    {
        var referer = request.Headers.Referer.ToString();
        if (!Uri.TryCreate(referer, UriKind.Absolute, out var uri) || !QueryHelpers.ParseQuery(uri.Query).TryGetValue("token", out var tokens)) return false;
        var token = tokens.ToString();
        if (tokens.Count != 1 || token.Length is 0 or > 850 || !token.All(char.IsAsciiLetterOrDigit)) throw Field("token", "INVALID_TOKEN", "Invalid registration token.");
        await using var cmd = AccountSql.Command(db, "DELETE dbo.valid_registration_tokens WHERE (token=@hash OR token=@raw) AND expires_at>SYSUTCDATETIME();",
            tx, ("hash", "sb1:" + TicketHash(token)), ("raw", token));
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) throw Field("token", "INVALID_TOKEN", "Invalid or expired registration token.");
        return true;
    }
}
