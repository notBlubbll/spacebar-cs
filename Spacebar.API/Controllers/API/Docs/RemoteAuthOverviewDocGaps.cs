// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/remote-authentication/overview.mdx
// (https://docs.discord.food/remote-authentication/overview, discord-userdoccers master).
//
// The overview page documents no routes or payloads of its own - it is the prose
// introduction to remote authentication ("effortless transfer of credentials from one
// device to another") and links out to the desktop and mobile pages. Every step of the
// flow it describes is already served by Controllers/API/Accounts/RemoteAuth.cs
// (mapped from Program.cs via MapRemoteAuth / MapRemoteAuthGateway):
//
//   desktop connects to the remote auth Gateway, key exchange
//       -> WS /remote-auth: hello, init (SPKI public key), nonce proof, then
//          pending_remote_init with the fingerprint the QR code carries
//   mobile scans the QR code and sends a request to initialize
//       -> POST /users/@me/remote-auth (fingerprint) returns handshake_token and
//          pushes REMOTE_AUTH_PENDING_TICKET to the desktop socket
//   desktop receives the mobile client's user information
//       -> pending_ticket with the RSA-OAEP encrypted id:discriminator:avatar:username
//   user accepts or denies on the mobile client
//       -> POST /users/@me/remote-auth/finish -> pending_login (ticket)
//       -> POST /users/@me/remote-auth/cancel -> cancel frame
//   if accepted, the desktop client receives the user's authorization token
//       -> POST /users/@me/remote-auth/login exchanges the ticket for an
//          RSA-OAEP encrypted session token (encrypted_token)
//
// The QR URL itself (https://discord.com/ra/<fingerprint>) is rendered by the client;
// there is no server route behind it to map. The in-memory, single-process relay that
// carries the pairing between the socket and the REST calls is a documented deployment
// limitation of RemoteAuth.cs, not a missing overview behavior.
namespace Spacebar.Server;

public static class RemoteAuthOverviewDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // No gaps to fill: the overview page documents no routes, and the flow it
        // describes is implemented end to end by Accounts/RemoteAuth.cs.
    }
}
