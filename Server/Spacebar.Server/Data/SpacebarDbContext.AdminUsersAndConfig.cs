// SPDX-License-Identifier: AGPL-3.0-or-later
// DbSets + model configuration for Database/0017_admin_users_config.sql
// (Community/AdminUsersAndConfig.cs: users-admin violations/badge-overrides/pride-badges/
// staff-roles/widgets/invites/customization-audit, instance invites CRUD, experiments and
// settings). Experiments and settings reuse the existing dbo.config key/value table
// (already entity-mapped as ConfigEntry in SpacebarDbContext.ProtocolAndAdmin.cs; see
// EfProtocolReads.cs's note that dbo.config also stays raw SQL for JSON_MODIFY writes),
// so this file only adds the two genuinely new tables.
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<UserViolation> UserViolations => Set<UserViolation>();

    public DbSet<InstanceInvite> InstanceInvites => Set<InstanceInvite>();

    public DbSet<InstanceInviteUser> InstanceInviteUsers => Set<InstanceInviteUser>();

    partial void OnModelCreatingAdminUsersAndConfig(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<UserViolation>().HasKey(x => x.Id);
        modelBuilder.Entity<UserViolation>().Property(x => x.Id).ValueGeneratedNever();

        modelBuilder.Entity<InstanceInvite>().HasKey(x => x.Code);
        modelBuilder.Entity<InstanceInvite>().Property(x => x.Code).HasMaxLength(32);

        modelBuilder.Entity<InstanceInviteUser>().HasKey(x => x.UserId);
        modelBuilder.Entity<InstanceInviteUser>().Property(x => x.UserId).ValueGeneratedNever();
    }
}
