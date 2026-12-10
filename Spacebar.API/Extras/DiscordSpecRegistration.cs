// SPDX-License-Identifier: AGPL-3.0-or-later
// Registration hub for routes required by the official discord/discord-api-spec that do not
// belong to an existing Map* family. Each area implements one partial method in its own file.
namespace Spacebar.Server;

public static partial class DiscordSpecRegistration
{
    public static void MapDiscordSpec(this WebApplication app)
    {
        MapLobbies(app);
        MapPartnerSdk(app);
    }

    // Discord Social SDK lobbies (specs/openapi.json: /lobbies/**)
    static partial void MapLobbies(WebApplication app);
    // Partner SDK provisional accounts, tokens and DM moderation metadata
    static partial void MapPartnerSdk(WebApplication app);
}
