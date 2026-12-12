// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for discord-userdoccers PR #628 "Add missing API PTB base URL"
// (https://github.com/discord-userdoccers/discord-userdoccers/pull/628). The PR adds one line to
// the Base URL block of pages/reference.mdx:
//
//   Stable: https://discord.com/api
//   PTB:    https://ptb.discord.com/api
//   Canary: https://canary.discord.com/api
//
// It adds no RouteHeader and no structure: the block names Discord's hosted API hosts, not an
// endpoint or a payload field. This instance exposes exactly one API base URL of its own, in
// three places, all projected from InstanceSettings:
//
//   instance payloads  InstanceEndpoints.cs
//     GET /.well-known/spacebar           { api: Api + "/api/" }
//     GET /.well-known/spacebar/client    { api: { baseUrl, apiVersions }, cdn, gateway, admin? }
//     GET /api/policies/instance/domains  { admin, api, apiEndpoint, cdn, defaultApiVersion, gateway }
//   config             InstanceSettings.cs reads Spacebar:ApiUrl / Spacebar:Api:EndpointPublic
//                      (origin fallback Spacebar:PublicOrigin). There is no PTB variant because a
//                      deployment has one public origin, not one per client release channel.
//   reference          Resources/Assets/openapi.json declares one servers entry for this instance
//                      (ReferenceDocGaps.cs owns the reference.mdx primitive audit).
//
// "ptb" is already a valid release-channel value elsewhere: the identify
// properties.release_channel enum in openapi.json/schemas.json is canary/dev/ptb/stable, and
// ClientDistributionDocGaps.cs validates stable/ptb/canary/development for the download and
// update endpoints. A client reporting release_channel "ptb" is therefore accepted; it still
// talks to this instance's single API origin.
//
// No route is mapped and no payload field is invented: a ptb.discord.com URL is not this
// server's own base, and adding a PTB key to the instance payloads would diverge from the
// upstream shape those endpoints pin. DiscordApiBaseUrls records the documented list for later
// reuse, the same way ReferenceDocGaps records the magic-snowflake and locale tables.
namespace Spacebar.Server;

public static class Pr628DocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // No routes: pages/reference.mdx#base-url documents API hosts, not endpoints.
    }
}

/// <summary>The API base URLs documented at pages/reference.mdx#base-url.</summary>
internal static class DiscordApiBaseUrls
{
    internal const string Stable = "https://discord.com/api";
    internal const string Ptb = "https://ptb.discord.com/api";
    internal const string Canary = "https://canary.discord.com/api";

    /// <summary>The documented host for a client release channel, or null when it has none.</summary>
    internal static string? For(string? releaseChannel) => releaseChannel switch
    {
        "stable" => Stable,
        "ptb" => Ptb,
        "canary" => Canary,
        _ => null,
    };
}