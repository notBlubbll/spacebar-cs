// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    private static async Task<IResult> ResetClientSecret(Request r)
    {
        var app = await AuthorizedApp(r, true);
        var body = await r.OptionalBody();
        GuildInput.Only(body, "code");
        await CheckMfa(r, body);
        string secret = OAuth2Routes.RandomToken(24);
        await using var secrets = EfApplicationReads.Bound(r.Connection, r.Transaction);
        await secrets.Applications.Where(a => a.Id == app.Id()).ExecuteUpdateAsync(s => s.SetProperty(a => a.ClientSecretHash, OAuth2Routes.Hash(secret)), r.Ct);
        r.Http.Response.Headers.CacheControl = "no-store";
        return Results.Json(new { secret });
    }
}
