// SPDX-License-Identifier: AGPL-3.0-or-later
// EF conversion companion for the Accounts + Chat slice. Every table those files already
// read (users, relationships, harvest_jobs, email_changes, phone_verifications, members,
// channels, messages, recipients, voice_states, saved_messages, scheduled_messages, ...)
// already has a DbSet in a parent-maintained partial, so adding another would map a second
// entity type to the same table and break model validation. The one new set is
// dbo.custom_games: nothing else maps it, and its key/lengths live on CustomGame itself
// ([Key]/[MaxLength]/[DatabaseGenerated]) because the parent OnModelCreating cannot gain a
// new hook. The converted reads use the existing sets via EfAccountReads.Bound /
// EfChatReads.Bound.
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<CustomGame> CustomGames => Set<CustomGame>();
}
