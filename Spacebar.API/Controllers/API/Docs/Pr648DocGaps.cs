// SPDX-License-Identifier: AGPL-3.0-or-later
// Documented-shape completion for discord-userdoccers PR #648 "Document Typing Indicator Style":
//   pages/gateway/gateway-events.mdx#typing-start  -> optional top-level typing_indicator_style
//   pages/resources/user.mdx#typing-indicator-style-object
//
// The user object and PATCH /users/@me already handle typing_indicator_style (Accounts/UserEndpoints.cs,
// column users.typing_indicator_style), but Chat/MessageWrites.cs dispatched TYPING_START with only
// channel_id/guild_id/user_id/timestamp/member. The route below is re-registered at Order -1, runs the
// original Typing handler unchanged, and then adds the typing user's stored style object to the queued
// TYPING_START data before ChatEndpoints.Run flushes the event. No shared controller is edited.
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Routing;

namespace Spacebar.Server;

public static class Pr648DocGapsEndpoints
{
    public static void Map(WebApplication app) => ChatEndpoints.MapTypingIndicatorStyle(app);
}

public static partial class ChatEndpoints
{
    internal static void MapTypingIndicatorStyle(WebApplication app) =>
        // Duplicate templates are otherwise an AmbiguousMatchException; the lowest Order wins.
        app.MapMethods("/api/channels/{channelId}/typing", ["POST"],
                (Func<HttpContext, Task<IResult>>)(http => Run(http, TypingWithStyle)))
            .Add(builder =>
            {
                if (builder is RouteEndpointBuilder endpoint) endpoint.Order = -1;
            });

    private static async Task<IResult> TypingWithStyle(Request r)
    {
        int before = r.EventCount;
        var result = await Typing(r);
        // Typing queues exactly one TYPING_START unless the slowmode cooldown answered early.
        if (r.EventCount != before + 1) return result;
        if (await r.Scalar("SELECT typing_indicator_style FROM dbo.users WHERE id=@u", ("@u", r.User)) is not string stored
            || string.IsNullOrEmpty(stored)) return result;
        try { r.UpdateLastEvent("TYPING_START", data => data["typing_indicator_style"] = JsonNode.Parse(stored)); }
        catch (JsonException) { }
        return result;
    }

    // Same partial type as ChatEndpoints.cs/MessageWrites.cs, so the queued event list stays private.
    private sealed partial class Request
    {
        public int EventCount => events.Count;

        public void UpdateLastEvent(string name, Action<JsonObject> update)
        {
            if (events.Count == 0) return;
            var entry = events[^1];
            if (entry.Name == name && entry.Data is JsonObject data) update(data);
        }
    }
}
