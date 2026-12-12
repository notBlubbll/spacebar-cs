// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for discord-userdoccers PR #571 "Document guild prune v2"
// (https://github.com/discord-userdoccers/discord-userdoccers/pull/571).
//
// The PR touches two pages:
//   * pages/resources/guild.mdx
//       - GET /guilds/{guild.id}/prune is marked deprecated in favour of v2;
//       - GET /guilds/{guild.id}/prune/v2 is documented: requires BOTH MANAGE_GUILD and
//         KICK_MEMBERS, returns a 204 empty response, and asynchronously fires the
//         Guild Prune Update Gateway event for the current user. Query params are
//         days? (integer, 1-30, default 7) and include_roles? (array[snowflake]).
//   * pages/gateway/gateway-events.mdx
//       - Guild Prune Update: { guild_id, prune: { prune_count, is_preview, is_finished,
//         include_roles, days } }.
//
// Host inventory when this file was written (verified against the route table):
//   GET  /api/guilds/{guild_id}/prune      -> CommunityEndpoints.MapModeration (Moderation.cs)
//   POST /api/guilds/{guild_id}/prune      -> same
//   GET  /api/guilds/{guild_id}/prune/v2   -> CommunityEndpoints.MapGuildModerationExtra
//                                            (GuildMiscExtra.cs) - 204 response, days clamp,
//                                            include_roles, GUILD_PRUNE_UPDATE publish; but it
//                                            only checked KICK_MEMBERS.
//   GUILD_PRUNE_UPDATE dispatch           -> GuildAudience fan-out + the publish above.
//
// The only documented behaviour that was missing is the MANAGE_GUILD half of the v2
// permission check, so this file re-registers the same template with Order = -1 (the
// documented pattern for doc-gap overrides): it validates MANAGE_GUILD | KICK_MEMBERS and
// then delegates to the existing preview handler. Nothing else is duplicated.
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class Pr571DocGapsEndpoints
{
    public static void Map(WebApplication app) => CommunityEndpoints.MapPruneV2DocGap(app);
}

public static partial class CommunityEndpoints
{
    // docs: GET /guilds/{guild.id}/prune/v2 "Requires both the MANAGE_GUILD and KICK_MEMBERS
    // permissions. Returns a 204 empty response. Asynchronously fires Guild Prune Update
    // Gateway event for the current user."
    internal static void MapPruneV2DocGap(WebApplication app)
    {
        var api = app.MapGroup("/api");
        var endpoint = api.MapMethods("/guilds/{guild_id:long}/prune/v2", [HttpMethods.Get],
            (Func<HttpContext, Task<IResult>>)(async http =>
            {
                var ct = http.RequestAborted;
                try
                {
                    var services = http.RequestServices;
                    long? user = await services.GetRequiredService<SpacebarSessions>()
                        .FindUserAsync(http.Request.Headers.Authorization, ct);
                    if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
                    await using var db = await services.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
                    await using var request = new Request(http, db, user.Value);
                    await request.GuildPermission(request.Guild, ManageGuild | Kick);
                    return await PreviewPrune(request);
                }
                catch (Failure e) { return Results.Json(new { code = e.Code, message = e.Message }, statusCode: e.Status); }
                catch (GuildError e) { return e.Result; }
                catch (JsonException) { return Results.Json(new { code = 50035, message = "Invalid JSON body" }, statusCode: 400); }
                catch (BadHttpRequestException e) { return Results.Json(new { code = 50035, message = e.Message }, statusCode: e.StatusCode); }
                catch (InvalidDataException) { return Results.Json(new { code = 50035, message = "Invalid form data" }, statusCode: 400); }
                catch (SqlException e) when (e.Number is 1205 or 2601 or 2627) { return Results.Json(new { code = 0, message = "Conflicting community operation; retry" }, statusCode: 409); }
            }));
        // Lower Order wins endpoint selection over the KICK_MEMBERS-only registration in
        // GuildMiscExtra.cs without editing that file.
        endpoint.Add(builder => ((RouteEndpointBuilder)builder).Order = -1);
    }
}
