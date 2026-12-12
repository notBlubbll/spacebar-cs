// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/topics/experiments.mdx
// (https://docs.discord.food/topics/experiments, discord-userdoccers master).
//
// Every RouteHeader on that page is already served elsewhere in this port, so this file
// maps no routes; it records the verification against the runtime route table
// (dotnet Spacebar.Server.dll --list-routes):
//   GET    /experiments
//   POST   /auth/fingerprint
//   GET    /apex/experiments
//   GET    /apex/experiments/metadata
//
// Implementations:
//   * GET /experiments: Controllers/API/InstanceEndpoints.cs (Experiments). Optional auth:
//     a signed-in caller gets getUserExperiments and no fingerprint; an anonymous caller
//     echoes X-Fingerprint or gets a fresh {snowflake}.{base64url(20 bytes)}.
//   * POST /auth/fingerprint: Controllers/API/Accounts/AccountEndpoints.cs (deprecated).
//   * GET /apex/experiments: Controllers/API/Community/AdminUsersAndConfig.cs
//     (GetApexExperiments; shared with the gateway Ready payload).
//   * GET /apex/experiments/metadata: Extras/MissingClientRoutes.cs dispatch with
//     Missing/ConjureMissing.cs (ApexExperimentsMetadata).
//
// Documented behavior that this file deliberately does not change, because it lives in
// shared controllers this docs-gap file must not edit (reported as skipped):
//   * GET /experiments ignores with_guild_experiments and platform; guild_experiments is
//     always an empty array instead of being present only when requested.
//   * Fingerprint generation is not rate limited (docs: 3 valid fingerprints per 2
//     minutes per IP).
//   * GET /apex/experiments ignores surface and never returns the installation field for
//     a missing or invalid X-Installation-ID.
//   * GET /apex/experiments/metadata answers the apex assignment shape instead of the
//     documented { experiments: [metadata] } catalog.
namespace Spacebar.Server;

public static class ExperimentsDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // No gaps to fill: all documented routes are mapped by the controllers above.
    }
}
