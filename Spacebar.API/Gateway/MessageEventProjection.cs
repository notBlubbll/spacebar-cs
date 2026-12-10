// SPDX-License-Identifier: AGPL-3.0-or-later
// Bridge for non-chat handlers (Gateway/Community) that must publish the same full message JSON
// Chat sends on the wire. Declaring the ChatEndpoints partial here keeps the chat projection in
// its own files while sharing the private OneMessage/ForViewer helpers across the partial class.
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    internal static async Task<JsonObject> GatewayMessage(HttpContext http, SqlConnection db, long user, long channel, long id)
    {
        var request = new Request(http, db, user);
        return await ForViewer(request, await OneMessage(request, channel, id), user);
    }
}
