// SPDX-License-Identifier: AGPL-3.0-or-later
// EF conversion companion for the store/directory/badges catalog slice.
// Every table this slice reads (applications, application_commands, application_widget_configs,
// application_widget_data, badges, embedded_activities, guilds, invites, members, sticker_packs,
// stickers, users) already has a DbSet in the parent-maintained partial context files, so no new
// DbSet is required here: adding one would map a second entity type to dbo.users/dbo.stickers and
// break model validation without a matching change in SpacebarDbContext.OnModelCreating.
// The one retained raw read in this slice is dbo.users.account_preferences: that column has no
// entity property, so it cannot be projected through a DbSet. See the note in GifsAndBadges.cs.
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    // Deliberately no new DbSets. This partial is the registered home for any future set this
    // slice needs; the converted reads use the existing sets via EfCommunityReads.Bound.
}
