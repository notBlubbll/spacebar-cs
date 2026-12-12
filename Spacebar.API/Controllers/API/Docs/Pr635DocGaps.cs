// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for discord-userdoccers PR #635 "Update application types"
// (https://github.com/discord-userdoccers/discord-userdoccers/pull/635), which rewrites the
// Application Type table in pages/resources/application.mdx:
//   4 CREATOR_MONETIZATION -> 4 GUILD_ROLE_SUBSCRIPTIONS
//   6 NON_GAME_DETECTABLE  added
// 1 DEPRECATED_GAME, 2 MUSIC (struck out) and 3 TICKETED_EVENTS / 5 GAME are unchanged.
//
// Where this tree uses the enum:
//   * dbo.applications.type is a JSON scalar (Spacebar.DbModel/Sql/0001_schema.sql:40; the
//     ck_applications_type check only enforces ISJSON). FindApp projects it verbatim and the
//     documented example application carries "type": null, so ordinary applications keep it
//     null instead of a made-up default.
//   * POST /applications documents type? as an integer and says only
//     GUILD_ROLE_SUBSCRIPTIONS is supported. ApplicationEndpoints.CreateApp now validates the
//     value against this enum and stores it as the JSON number the column expects.
//   * GET /guilds/{guild.id}/applications documents type? as a filter. The handler in
//     Docs/ApplicationDocGaps.cs now rejects values outside the documented enum instead of
//     accepting any non-negative integer.
//   * Community/Games.cs' detectable game application is type 5 GAME (discord-oss
//     Application.ts GAME_APPLICATION_TYPE). The non-game detectable list serves Detectable
//     Application objects, which have no type field.
//   * The footnote (types 3 and 4 are limited applications that cannot use most regular
//     application APIs) has no server check in upstream discord-oss e9d908f3 either - its
//     Application entity stores type as untyped jsonb - so this batch does not invent one.
namespace Spacebar.Server;

public static class Pr635DocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // No routes to map: the PR changes an enum table only, and the two routes that consume
        // it (Create Application, List Guild Applications) are already registered.
    }
}

/// <summary>Application Type (pages/resources/application.mdx#application-type).</summary>
internal enum ApplicationType
{
    DeprecatedGame = 1,
    Music = 2, // struck out in the docs; kept so legacy rows can still be read
    TicketedEvents = 3,
    GuildRoleSubscriptions = 4,
    Game = 5,
    NonGameDetectable = 6,
}

internal static class ApplicationTypes
{
    /// <summary>A value the current docs still list (2 is struck out).</summary>
    internal static bool IsDocumented(int value) => value is 1 or 3 or 4 or 5 or 6;

    /// <summary>A listed value or the removed MUSIC type, accepted when reading/filtering rows.</summary>
    internal static bool IsKnown(int value) => value is >= 1 and <= 6;

    /// <summary>Create Application: the docs say only GUILD_ROLE_SUBSCRIPTIONS is supported.</summary>
    internal static bool CanCreate(int value) => value == (int)ApplicationType.GuildRoleSubscriptions;
}
