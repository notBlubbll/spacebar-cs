// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Spacebar.Server;

/// <summary>
/// Docs-gap hook for <c>pages/resources/webhook.mdx</c>
/// (https://docs.discord.food/resources/webhook), consolidated from
/// <c>Docs/WebhookDocGaps.cs</c>.
/// </summary>
/// <remarks>
/// Every documented webhook route is already served by
/// <c>ApplicationEndpoints.MapApplications</c> in
/// <c>Controllers/API/Applications/ApplicationEndpoints.cs</c> except the service
/// validation route:
/// <list type="bullet">
/// <item><c>GET/PATCH/DELETE /webhooks/{id}</c>, <c>GET/PATCH/DELETE /webhooks/{id}/{token}</c>,
/// <c>POST /webhooks/{id}/{token}</c>, <c>GET/PATCH/DELETE /webhooks/{id}/{token}/messages/{id}</c>,
/// <c>GET/POST /channels/{id}/webhooks</c> and <c>GET /guilds/{id}/webhooks</c> are mapped there;</item>
/// <item><c>POST /webhooks/{id}/{token}/github</c> is <c>GithubMessage</c>
/// (<c>GithubWebhooks.cs</c>) and <c>POST /webhooks/{id}/{token}/slack</c> is
/// <c>MapSlackWebhooks</c> (<c>Webhooks.cs</c>);</item>
/// <item><c>GET /webhooks/{id}/{token}/{webhook_service}</c> ("Get Service Webhook",
/// "Validates a given webhook and service") had no handler at all, so this partial adds it.
/// A supported service (<c>github</c> or <c>slack</c>) with a valid token answers
/// <c>200 OK</c>; an unknown service answers the documented webhook 404 (10015), a bad
/// token keeps the shared 400 (50027) "Invalid webhook token provided" error, and a
/// non-INCOMING webhook or an unavailable owner is refused exactly like the two service
/// POST adapters.</item>
/// </list>
/// </remarks>
public static partial class ApplicationEndpoints
{
    private static readonly string[] WebhookServices = ["github", "slack"];

    private static async Task<IResult> ServiceHook(Request r)
    {
        string? service = r.Http.Request.RouteValues["service"] as string;
        // The documented service set is finite: github and slack. Anything else is not a
        // webhook resource, which is the 404 the webhook family reports for unknown ids.
        if (service == null || !WebhookServices.Contains(service, StringComparer.Ordinal)) throw UnknownHook();
        var hook = await AccessHook(r);
        if (hook.Int("type") != 1) throw GuildError.Denied();
        await AssertHookOwnerActive(r, hook);
        return Results.Ok();
    }

    public static void MapWebhookDocs(this WebApplication app) =>
        app.MapMethods(TokenHook + "/{service}", ["GET"],
            (Func<HttpContext, Task<IResult>>)(context => Run(context, ServiceHook)));
}
