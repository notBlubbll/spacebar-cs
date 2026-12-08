// SPDX-License-Identifier: AGPL-3.0-or-later
// EF conversion companion for the Applications + Protocol slice. The parent-owned
// Data/SpacebarDbContext.cs cannot be edited, so these DbSets rely on the entities'
// [Table]/[Column]/[PrimaryKey]/[DatabaseGenerated] attributes (convention discovers DbSet
// properties) instead of a new OnModelCreating hook.
//
// application_command_permissions is Database/0033_application_command_permissions.sql.
// avatar_decorations is Database/0001_schema.sql (no prior DbSet). Every other table this
// slice converts already has a DbSet on an existing partial; those reads use EfApplicationReads
// / EfProtocolReads.Bound and are not re-declared here.
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<ApplicationCommandPermission> ApplicationCommandPermissions => Set<ApplicationCommandPermission>();

    public DbSet<AvatarDecoration> AvatarDecorations => Set<AvatarDecoration>();
}
