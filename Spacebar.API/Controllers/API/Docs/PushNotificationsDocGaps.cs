// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord API docs: https://docs.discord.food/topics/push-notifications
// (discord-userdoccers pages/topics/push-notifications.mdx)
//
// RouteHeader blocks on that page and where they are served:
//   POST   /api/users/@me/devices              Accounts/WebPushDevices.cs Register (204)
//   DELETE /api/users/@me/devices              Accounts/WebPushDevices.cs Unregister (204)
//   GET    /api/users/@me/devices/sync-token   Accounts/WebPushDevices.cs SyncToken (200 {token})
//   PUT    /api/users/@me/devices/sync         Accounts/WebPushDevices.cs Sync (200 {invalid_push_sync_tokens})
//
// The rest of the page is reference material for client rendering, not server behavior:
// the FCM/APNs payload structures, push notification types, notification types/tracking
// types, Android notification channels/groups and the PushKit VOIP payload are composed and
// consumed on the device. This server's only push transport is Web Push
// (Community/PushDispatcher.cs), which encrypts its own payload per subscription.
namespace Spacebar.Server;

/// <summary>
/// Docs-gap hook for <c>pages/topics/push-notifications.mdx</c>
/// (https://docs.discord.food/topics/push-notifications).
/// </summary>
/// <remarks>
/// All four documented routes are already implemented by <c>WebPushDevices.MapWebPushDevices</c>
/// in <c>Controllers/API/Accounts/WebPushDevices.cs</c>:
/// <list type="bullet">
/// <item>Register/Unregister validate <c>provider</c> (max 32) and <c>token</c> (max 4096),
/// read <c>voip_provider</c>/<c>voip_token</c>, keep the newest 20 devices and answer
/// <c>204</c>; malformed bodies get <c>400 {code:50035}</c>, missing auth <c>401</c>;</item>
/// <item>the sync token is an HMAC over <c>{user}.{issued}</c> and <c>PUT /sync</c> exchanges a
/// device token for the accounts behind each sync token, answering the documented
/// <c>invalid_push_sync_tokens</c> array;</item>
/// <item><c>bypass_server_throttling_supported</c> and <c>bundle_id</c> are accepted and
/// ignored, exactly as in discord-oss <c>devices.ts</c> (declared in PushDeviceSchema,
/// never read by the handler).</item>
/// </list>
/// The page also notes that clients attach their push token to Modify Current User and Reset
/// Password. <c>PATCH /users/@me</c> already accepts <c>push_provider</c>/<c>push_token</c>/
/// <c>push_voip_provider</c>/<c>push_voip_token</c> and discards them
/// (<c>UserEndpoints.cs</c> PatchSelf), and <c>POST /auth/reset</c> ignores unknown body
/// fields; discord-oss <c>UserModifySchema</c> declares the same fields and no handler uses
/// them either, so this hook intentionally maps no additional routes rather than adding
/// side effects to endpoints owned by other slices.
/// </remarks>
public static class PushNotificationsDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // Nothing to map: the documented routes are registered by
        // WebPushDevices.MapWebPushDevices (WebPushDevices.cs). The capability probe
        // GET /users/@me/devices/web-push lives there too but is not part of this page.
    }
}
