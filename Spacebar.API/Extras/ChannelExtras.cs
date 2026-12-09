// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Spacebar.Server;

public static partial class ExtrasRegistration
{
    // meowcord channel extras (all of them also exist in discord-oss e9d908f3):
    //   channels/#channel_id/{e2ee,explicit-media,blocked-user-warning-dismissal,followers,
    //     follower-stats,greet,permissions/#overwrite_id,purge,tags,tags/#tag_id,post-data}
    //   channels/preload-messages, channels/recipients/@me/batch-reject,
    //   e2ee/{embeds,keys/query,soundmoji}
    //
    // Every method+path in this family is already registered by its owning module, so this
    // partial adds no second registration (a duplicate route is a regression):
    //   e2ee, e2ee/embeds, e2ee/keys/query, e2ee/soundmoji -> Util/Security/E2eeEndpoints.cs (MapE2ee)
    //   followers, follower-stats, greet, purge, preload-messages -> Controllers/API/Chat (MapChat)
    //   blocked-user-warning-dismissal, batch-reject -> Chat/DmHelpers.cs (MapDmHelpers)
    //   permissions/#overwrite_id -> Guilds/GuildChannels.cs (MapGuildChannels)
    //   tags, tags/#tag_id, post-data -> Community/Threads.cs (MapThreadRoutes)
    // channel_extras_contract.py asserts the behavior of each family.
    static partial void MapChannelExtras(WebApplication app) { }
}
