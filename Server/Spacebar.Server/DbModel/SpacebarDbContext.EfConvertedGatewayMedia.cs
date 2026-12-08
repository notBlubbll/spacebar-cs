// SPDX-License-Identifier: AGPL-3.0-or-later
// EF conversion companion for the Gateway + Media slice. The parent-owned
// Data/SpacebarDbContext.cs cannot be edited, so this DbSet relies on Changelog's
// [Table]/[Column]/[Key] attributes (convention discovers DbSet properties) instead of a
// new OnModelCreating hook. dbo.custom_games and dbo.avatar_decorations already have DbSets
// from the Accounts/Chat and Applications/Protocol slices, so they are not re-declared here.
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<Changelog> Changelogs => Set<Changelog>();
}
