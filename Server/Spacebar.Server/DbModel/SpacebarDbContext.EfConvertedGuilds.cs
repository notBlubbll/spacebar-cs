// SPDX-License-Identifier: AGPL-3.0-or-later
// EF conversion companion for Server/Spacebar.Server/Guilds.
// Every table the converted Guilds statements touch (guilds, channels, members, roles, member_roles,
// users, bans, recipients, tags, voice_states, relationships, applications, embedded_activities,
// join_requests, guild_onboarding, guild_onboarding_responses, thread_members, config) already has a
// DbSet on another partial. A second entity mapped to one of those tables would fail model
// validation, and this slice cannot edit SpacebarDbContext.OnModelCreating, so no new DbSet is
// declared here. Columns that are not on those entities (dbo.guilds.theme, dynamic dbo.{table}
// names) stay raw SQL in the Guilds handlers.
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    // Deliberately no new DbSets. Converted Guilds reads and writes use the existing sets
    // through GuildEfWrites.Bound, which shares the request SqlConnection and SqlTransaction.
}
