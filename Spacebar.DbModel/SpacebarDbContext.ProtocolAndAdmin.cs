using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<ConfigEntry> ConfigEntries => Set<ConfigEntry>();

    public DbSet<ConnectedAccount> ConnectedAccounts => Set<ConnectedAccount>();

    public DbSet<StaffRole> StaffRoles => Set<StaffRole>();

    public DbSet<StaffRoleMember> StaffRoleMembers => Set<StaffRoleMember>();

    public DbSet<StaffAuditLog> StaffAuditLogs => Set<StaffAuditLog>();

    public DbSet<StatusComponent> StatusComponents => Set<StatusComponent>();

    public DbSet<StatusIncident> StatusIncidents => Set<StatusIncident>();

    public DbSet<StatusMetric> StatusMetrics => Set<StatusMetric>();

    public DbSet<UserCollectible> UserCollectibles => Set<UserCollectible>();

    public DbSet<UserActivityStat> UserActivityStats => Set<UserActivityStat>();

    public DbSet<FriendInvite> FriendInvites => Set<FriendInvite>();

    partial void OnModelCreatingProtocolAndAdmin(ModelBuilder modelBuilder)
    {
        // Exact primary keys from Database/0001 (config, connected_accounts) and
        // Database/0005+0006 (staff/status/collectibles/friend invites).
        modelBuilder.Entity<ConfigEntry>().HasKey(c => c.Key);
        modelBuilder.Entity<ConnectedAccount>().HasKey(ca => ca.Id);
        modelBuilder.Entity<StaffRole>().HasKey(sr => sr.Id);
        modelBuilder.Entity<StaffRoleMember>().HasKey(srm => new { srm.UserId, srm.RoleId });
        modelBuilder.Entity<StaffAuditLog>().HasKey(sa => sa.Id);
        modelBuilder.Entity<StatusComponent>().HasKey(sc => sc.Id);
        modelBuilder.Entity<StatusIncident>().HasKey(si => si.Id);
        modelBuilder.Entity<StatusMetric>().HasKey(sm => sm.Id);
        modelBuilder.Entity<UserCollectible>().HasKey(uc => new { uc.UserId, uc.SkuId });
        modelBuilder.Entity<UserActivityStat>().HasKey(uas => uas.UserId);
        modelBuilder.Entity<FriendInvite>().HasKey(fi => fi.Code);

        // String keys: pin the real column widths (nvarchar(850)/255/16), otherwise
        // EF would assume nvarchar(450) and compare against the narrower type.
        modelBuilder.Entity<ConfigEntry>().Property(c => c.Key).HasMaxLength(850);
        modelBuilder.Entity<StatusComponent>().Property(sc => sc.Id).HasMaxLength(255);
        modelBuilder.Entity<StatusIncident>().Property(si => si.Id).HasMaxLength(255);
        modelBuilder.Entity<UserCollectible>().Property(uc => uc.SkuId).HasMaxLength(255);
        modelBuilder.Entity<FriendInvite>().Property(fi => fi.Code).HasMaxLength(16);

        // Snowflake/bigint keys are supplied by callers; the tables are not IDENTITY,
        // so EF must never expect DB-generated values for these keys.
        modelBuilder.Entity<ConnectedAccount>().Property(ca => ca.Id).ValueGeneratedNever();
        modelBuilder.Entity<StaffRole>().Property(sr => sr.Id).ValueGeneratedNever();
        modelBuilder.Entity<StaffAuditLog>().Property(sa => sa.Id).ValueGeneratedNever();
        modelBuilder.Entity<StatusMetric>().Property(sm => sm.Id).ValueGeneratedNever();
        modelBuilder.Entity<UserActivityStat>().Property(uas => uas.UserId).ValueGeneratedNever();
    }
}
