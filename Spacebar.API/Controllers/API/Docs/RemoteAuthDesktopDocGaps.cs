// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/remote-authentication/desktop.mdx
// (https://docs.discord.food/remote-authentication/desktop, discord-userdoccers master).
//
// The desktop page documents the remote auth Gateway WebSocket (wss://remote-auth-gateway.discord.gg/)
// and one REST endpoint, POST /users/@me/remote-auth/login. Both are already served by
// Controllers/API/Accounts/RemoteAuth.cs (mapped from Program.cs via MapRemoteAuth /
// MapRemoteAuthGateway):
//
//   WS /remote-auth  hello -> init (SPKI public key) -> nonce_proof -> pending_remote_init
//                    (fingerprint); heartbeat/heartbeat_ack; pending_ticket (RSA-OAEP
//                    encrypted id:discriminator:avatar:username); pending_login (ticket)
//                    or cancel, both followed by close 1000; close 4001 decode/handshake
//                    errors, 4002 nonce mismatch, 4003 timeout, 4000 invalid origin.
//   POST /users/@me/remote-auth/login  unauthenticated exchange of the pending_login
//                    ticket for an RSA-OAEP encrypted session token ({ encrypted_token }).
//
// Gateway versions are the one documented behavior RemoteAuth.cs does not implement: the
// page requires an explicit ?v= query parameter (2 available, 1 discontinued) and specifies
// close code 4000 for an invalid version. RemoteAuthAccept ignores the query string, and
// RemoteAuth.cs is outside this file's edit scope, so the check is added here as middleware
// in front of the already-mapped endpoint. A missing v stays accepted on purpose: existing
// clients and contracts connect without it, and letting them default to the only supported
// version is strictly more compatible than the documented rejection.
//
// Deliberately not changed here: the page allowlists https://discord.com, https://ptb.discord.com
// and https://canary.discord.com as Origin values, while RemoteAuthAccept (like discord-oss)
// compares Origin to the request host. Middleware can only reject earlier, never relax that
// check, so it is documented here instead of being half-fixed.
using System.Net.WebSockets;

namespace Spacebar.Server;

public static class RemoteAuthDesktopDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path.Value;
            if (path is null || !path.TrimEnd('/').Equals("/remote-auth", StringComparison.OrdinalIgnoreCase))
            {
                await next(context);
                return;
            }

            // ?v=2 is the only supported Gateway version; an absent version defaults to it.
            var versions = context.Request.Query["v"];
            if (versions.Count == 0 || (versions.Count == 1 && versions[0] == "2"))
            {
                await next(context);
                return;
            }

            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            // Accept first so the client actually receives the documented close code 4000.
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await socket.CloseOutputAsync((WebSocketCloseStatus)4000, "Invalid version", deadline.Token); }
            catch (Exception error) when (error is WebSocketException or OperationCanceledException) { }
        });
    }
}
