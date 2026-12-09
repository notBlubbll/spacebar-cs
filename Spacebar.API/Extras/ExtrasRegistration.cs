// SPDX-License-Identifier: AGPL-3.0-or-later
// Registration hub for route families harvested from meowcord and the remaining discord-oss
// gaps. Each area implements exactly one partial method in its own file, so independent port
// batches never edit a shared file: declare the method here once and call it below.
//
// Authenticity gate: a meowcord feature is only harvested when it also exists on real Discord
// (documented API or discord-oss e9d908f3). meowcord-only surface (federation, remote badges,
// cross-instance discovery) is deliberately absent — see .opencode-findings/COOKBOOK.md.
namespace Spacebar.Server;

public static partial class ExtrasRegistration
{
    public static void MapExtras(this WebApplication app)
    {
        MapActivitiesExtras(app);
        MapAuthExtras(app);
        MapChannelExtras(app);
        MapGuildExtras2(app);
        MapClientExtras(app);
    }

    // meowcord activities/**, application-directory-static/**, applications/*/disclosures|entitlements
    static partial void MapActivitiesExtras(WebApplication app);
    // meowcord auth/{cap,captcha,fingerprint,location-metadata,instance-invite,passwordless,mfa/#type,verify/view-backup-codes-challenge,appeal}
    static partial void MapAuthExtras(WebApplication app);
    // meowcord channels/#channel_id/{e2ee,explicit-media,followers,follower-stats,greet,permissions,purge,tags,post-data,preload-messages} + recipients batch-reject
    static partial void MapChannelExtras(WebApplication app);
    // meowcord guilds/#guild_id/{new-member-*,powerups,prune,regions,requests/*,resource-channels,role-subscriptions,top-games,theme,config-gates,discovery-requirements,incident-actions,entitlements}
    static partial void MapGuildExtras2(WebApplication app);
    // meowcord gifs/**, games/autocomplete|detectable/exclusions, hub-waitlist, family-center, content-inventory, beaker, gateway/bot, attachments extras
    static partial void MapClientExtras(WebApplication app);
}
