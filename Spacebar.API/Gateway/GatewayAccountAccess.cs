// SPDX-License-Identifier: AGPL-3.0-or-later
// Read-only accessors into the account module for READY assembly. Kept in the Gateway tree as a new
// partial of the existing type so no other worker's account handler is edited.
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    // SecurityKey.authenticatorTypes: 1 = security key, 2 = TOTP, 3 = SMS MFA.
    internal static Task<List<int>> GatewayAuthenticatorTypes(SqlConnection db, SqlTransaction? tx, long id, CancellationToken ct) =>
        AuthenticatorTypes(db, tx, id, ct);

    // RequiredAction.ts: login.requireVerification comes from configuration/dbo.config through Policy.
    internal static async Task<bool> GatewayRequireVerification(SqlConnection db, IConfiguration configuration, CancellationToken ct)
    {
        var policy = await Policy.Read(db, configuration, ct);
        return policy.Get("login_requireVerification", false);
    }

    // The account_preferences JSON blob (notification_flags, consents, ...).
    internal static Task<Dictionary<string, JsonElement>> GatewayAccountPreferences(SqlConnection db, SqlTransaction? tx, long id, CancellationToken ct) =>
        ReadAccountPreferences(db, tx, id, ct);
}
