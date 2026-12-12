// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/topics/experiments.mdx
// (https://docs.discord.food/topics/experiments) as changed by discord-userdoccers PR #647,
// "Document the app-launch flag and missing Apex surfaces".
//
// PR #647 only extends two documentation tables; it adds no routes and no fields:
//   * Apex Experiment Flags: 1 << 4 = IS_APP_LAUNCH ("Experiment assignment is included in
//     the app-launch snapshot").
//   * Apex Experiment Surface: 6 AV_WORKER, 7 SEO, 8 MARKETING, 9 DESIGN_DOCS,
//     10 APP_LAUNCH, 11 CAP (1 API, 2 APP, 3 DEVELOPER_PORTAL, 4 ADMIN_PANEL and
//     5 ADS_BUDGET_AB were already documented).
//
// Both documented routes are already served elsewhere:
//   GET /apex/experiments           Community/AdminUsersAndConfig.cs (GetApexExperiments,
//                                   shared with the gateway READY apex_experiments field)
//   GET /apex/experiments/metadata  Extras/MissingClientRoutes.cs dispatch ->
//                                   Missing/ConjureMissing.cs (ApexExperimentsMetadata)
//
// No route is re-mapped here, for three reasons:
//   * surface: GET /apex/experiments accepts and ignores surface, which is exactly what
//     upstream discord-oss e9d908f3 does -- getApexExperiments(userId) never reads it
//     (src/util/util/ApexExperiments.ts) and src/api/routes/apex/experiments.ts only forwards
//     req.user_id. Extending the enum with 6..11 therefore needs no server change; the
//     assignment catalog has no per-experiment surface tag to filter on.
//   * IS_APP_LAUNCH: the flag belongs to an experiment definition. This port models
//     experiments as name -> variant grants in dbo.config (experiments_global/users/guilds/
//     rollouts) and has no definition rows carrying flags; assignments only emit
//     USE_AS_ELIGIBILITY (1 << 3) for guild experiments, and upstream never sets 1 << 4.
//   * GET /apex/experiments/metadata: the documented body is { experiments: [metadata] },
//     but the port answers with the apex assignment shape (ApexExperimentsMetadata reuses
//     getApexExperiments), pinned by Test/Spacebar.Server/contracts/missing_conjure_contract.py
//     (it asserts the assignments key). That shape gap predates PR #647, which changes no
//     metadata structure field, and is already recorded in ExperimentsDocGaps.cs; changing
//     it here would break the contract, which is outside this file's ownership.
namespace Spacebar.Server;

public static class Pr647DocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // No gaps to fill: PR #647 documents enum values only, and both apex routes are mapped.
    }
}
