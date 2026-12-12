// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/topics/experiments.mdx
// (https://docs.discord.food/topics/experiments, discord-userdoccers master).
//
// Every RouteHeader on that page except the PR #586 SEO slug route is served elsewhere in
// this port, so this file maps no routes; it records the verification against the runtime
// route table (dotnet Spacebar.Server.dll --list-routes):
//   GET    /experiments
//   POST   /auth/fingerprint
//   GET    /apex/experiments
//   GET    /apex/seo-experiments/seo_url_slug/{key}  (added by docs PR #586; not served here)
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
// Documented behavior that this port does not fully implement (reported as skipped):
//   * GET /experiments ignores with_guild_experiments and platform; guild_experiments is
//     always an empty array instead of being present only when requested.
//   * Fingerprint generation is not rate limited (docs: 3 valid fingerprints per 2
//     minutes per IP).
//   * GET /apex/experiments validates surface against the client-facing surfaces (APP,
//     DEVELOPER_PORTAL, SEO, MARKETING) but returns the same catalog for every surface, and
//     never returns the installation field for a missing or invalid X-Installation-ID.
//   * GET /apex/seo-experiments/seo_url_slug/{key} has no local SEO experiment catalog to
//     assign, so it stays unmapped.
//   * GET /apex/experiments/metadata answers the apex assignment shape instead of the
//     documented { experiments: [metadata] } catalog.
namespace Spacebar.Server;

public static class ExperimentsDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // No gaps to fill here: the documented routes are mapped by the controllers above,
        // except the PR #586 SEO slug route noted in the header.
    }
}
