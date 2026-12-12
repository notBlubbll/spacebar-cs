// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-userdoccers pages/topics/rpc.mdx -- https://docs.discord.food/topics/rpc
//
// The page has no <RouteHeader> blocks: it documents the client RPC protocol itself
// (WebSocket, HTTP on 127.0.0.1, IPC and PostMessage transports, the RPC command set and
// its object shapes). Those transports run inside the Discord client, so there is no
// server-side RPC listener to add here -- IPC in particular is a local named pipe.
//
// The only HTTP API endpoints the page references are:
//   GET  /applications/{application.id}/rpc   Get RPC Application (application.mdx, unauthenticated)
//   POST /auth/handoff                       Create Handoff Token (authentication.mdx)
//   POST /auth/handoff/exchange              Exchange Handoff Token (authentication.mdx)
//
// The handoff pair is already served by Accounts/AuthHardening.cs. Get RPC Application is
// registered in Applications/ApplicationsExtra.cs, but through ApplicationEndpoints.Run,
// which rejects anonymous callers with 401 -- application.mdx marks the route
// unauthenticated. This file re-registers that single route with Order -1 (endpoint
// selection prefers the lower Order when pattern and method tie, see EmojiDocGaps) and
// reuses the existing application projection without a session requirement.
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static class RpcDocGapsEndpoints
{
    public static void Map(WebApplication app) => ApplicationEndpoints.MapRpcDocGaps(app);
}

public static partial class ApplicationEndpoints
{
    internal static void MapRpcDocGaps(WebApplication app)
    {
        // Same template as ApplicationsExtra's App + "/rpc"; Order -1 supersedes it.
        app.MapGet("/api/applications/{appId:long}/rpc", (Delegate)RpcDocAppDetail)
            .WithMetadata(new AllowAnonymousAttribute())
            // 0 is the default; -1 makes this endpoint the winner over the earlier registration.
            .Add(builder => ((RouteEndpointBuilder)builder).Order = -1);
    }

    // application.mdx Get RPC Application: partial application object with RPC-related
    // fields, unauthenticated. Mirrors ApplicationsExtra.RpcAppDetail (public projection
    // plus rpc_origins) without the session gate.
    private static async Task<IResult> RpcDocAppDetail(HttpContext http, long appId)
    {
        try
        {
            var ct = http.RequestAborted;
            await using var connection = await http.RequestServices
                .GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
            await using var ef = EfApplicationReads.Bound(connection);
            var app = await ef.Applications.AsNoTracking().FirstOrDefaultAsync(a => a.Id == appId, ct)
                ?? throw UnknownApp();
            var row = EfApplicationReads.AppRow(app);
            ParseColumns(row, "type", "redirect_uris", "install_params", "tags", "integration_types_config");
            var projected = PublicProjection(row);
            projected["rpc_origins"] = Array.Empty<string>();
            return Results.Json(projected);
        }
        catch (GuildError error) { return error.Result; }
    }
}
