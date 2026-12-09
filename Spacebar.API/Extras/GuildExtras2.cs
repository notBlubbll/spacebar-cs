// SPDX-License-Identifier: AGPL-3.0-or-later
// Meowcord guild-extras harvest: new-member-*, powerups, prune, regions, requests/*,
// resource-channels, role-subscriptions, roles/*/member-ids|members|member-counts,
// top-games, theme, config-gates, discovery-requirements, incident-actions,
// admin-server-eligibility, entitlements and shield.svg.
//
// Every method+path in this family is already registered by earlier ports (SpaceHome.cs,
// JoinRequests.cs, GuildRoles.cs, GuildMiscExtra.cs, GuildThemes.cs, Moderation.cs,
// Discovery.cs, StubCosmetics.cs, VoiceEndpoint.cs and GuildExtras.cs). Registering any of
// them again would create an ambiguous duplicate route, so this partial hook is intentionally
// empty; guild_extras_contract.py is the depth-audit coverage for the family.
namespace Spacebar.Server;

public static partial class ExtrasRegistration
{
    static partial void MapGuildExtras2(WebApplication app)
    {
    }
}
