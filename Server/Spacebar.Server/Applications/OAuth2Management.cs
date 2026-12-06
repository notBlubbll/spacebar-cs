// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;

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
        await r.Db.Write("UPDATE dbo.applications SET client_secret_hash=@hash WHERE id=@id", ("hash", OAuth2Routes.Hash(secret)), ("id", app.Id()));
        r.Http.Response.Headers.CacheControl = "no-store";
        return Results.Json(new { secret });
    }
}
