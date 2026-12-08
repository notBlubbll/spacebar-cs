// SPDX-License-Identifier: AGPL-3.0-or-later
// DbSets + model configuration for Database/0018_auth_remainder.sql (the "Auth hardening" /
// "Username availability" / RemoteAuth parity slice). Accounts/RemoteAuth.cs, AuthHardening.cs and
// UsernameAvailability.cs do all of their actual reads/writes through raw SQL (AccountSql.Command),
// matching the rest of Accounts/* (e.g. BackupCode/PhoneVerification are mapped the same way without
// their owning feature code ever using EF for them). These DbSets exist so the tables participate in
// the shared model at all - every DbSet-backed entity needs an explicit HasKey, or EF throws on
// EVERY DbContext use, not just these two tables' own paths.
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<PasswordlessChallenge> PasswordlessChallenges => Set<PasswordlessChallenge>();
    public DbSet<AccountAppeal> AccountAppeals => Set<AccountAppeal>();
    // No InstanceInvite DbSet here: dbo.instance_invites / the InstanceInvite entity are already
    // owned by the concurrently-developed admin-API slice (Data/Entities/InstanceInvite.cs,
    // Data/SpacebarDbContext.AdminUsersAndConfig.cs, Database/0017_admin_users_config.sql).
    // GET /auth/instance-invite (Accounts/AuthHardening.cs) reads that table directly via raw SQL
    // and tolerates it not existing yet (SqlException 208) rather than redefining it here.

    partial void OnModelCreatingAuthRemainder(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PasswordlessChallenge>().HasKey(x => x.TicketHash);
        modelBuilder.Entity<PasswordlessChallenge>().Property(x => x.TicketHash).HasMaxLength(64).ValueGeneratedNever();

        modelBuilder.Entity<AccountAppeal>().HasKey(x => x.Id);
        modelBuilder.Entity<AccountAppeal>().Property(x => x.Id).ValueGeneratedNever();
        modelBuilder.Entity<AccountAppeal>().HasIndex(x => x.UserId).IsUnique();
    }
}
