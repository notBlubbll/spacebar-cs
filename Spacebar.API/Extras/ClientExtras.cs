// SPDX-License-Identifier: AGPL-3.0-or-later
// MISC CLIENT surface harvested from meowcord and checked against discord-oss e9d908f3.
// Every method+path in this family is already registered by an existing controller, so this
// partial must not add a second registration (route_coverage flags duplicates). The map below
// is the audit trail from the depth pass; behavior fixes live beside the owning handler.
namespace Spacebar.Server;

public static partial class ExtrasRegistration
{
    static partial void MapClientExtras(WebApplication app)
    {
        // gifs/providers, gifs/suggest, gifs/trending-search
        //   -> Community/GifsAndBadges.cs (MapGifsAndBadges)
        // gifs/search, gifs/trending, gifs/trending-gifs
        //   -> Integrations/IntegrationEndpoints.cs + Integrations/KlipyGifs.cs
        // gifs/select
        //   -> API/StubCosmetics.cs
        // games/autocomplete
        //   -> Community/Games.cs (MapGames)
        // games/detectable/exclusions
        //   -> API/StubCosmetics.cs
        // gateway/bot, beaker
        //   -> API/InstanceEndpoints.cs
        // attachments/refresh-urls
        //   -> Media/AttachmentIndex.cs
        // attachments/{report-false-positive,sender-report-false-positive}
        //   -> API/StubCosmetics.cs
        // guild-recommendations
        //   -> Community/Discovery.cs (MapDiscovery)
        // hub-waitlist/signup
        //   -> API/ClientCompatibility.cs
        // family-center/@me, content-inventory/users/{@me,#user_id/outbox}, incidents/unresolved.json
        //   -> API/StubCosmetics.cs
        _ = app;
    }
}
