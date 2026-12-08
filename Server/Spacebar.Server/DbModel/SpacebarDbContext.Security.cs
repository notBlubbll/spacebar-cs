using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

// Security-area coverage for SpacebarDbContext: E2EE (DAVE protocol), instance
// automod and raid-protection tables from Database/0004_e2ee_security.sql, plus
// dbo.badges from Database/0001_schema.sql.
public partial class SpacebarDbContext
{
    public DbSet<Badge> Badges => Set<Badge>();

    public DbSet<E2eeIdentity> E2eeIdentities => Set<E2eeIdentity>();

    public DbSet<E2eeDevice> E2eeDevices => Set<E2eeDevice>();

    public DbSet<E2eeBackup> E2eeBackups => Set<E2eeBackup>();

    public DbSet<E2eeRecovery> E2eeRecoveries => Set<E2eeRecovery>();

    public DbSet<E2eeBackupKey> E2eeBackupKeys => Set<E2eeBackupKey>();

    public DbSet<FormerRecipient> FormerRecipients => Set<FormerRecipient>();

    public DbSet<InstanceAutomodConfig> InstanceAutomodConfigs => Set<InstanceAutomodConfig>();

    public DbSet<InstanceAutomodLog> InstanceAutomodLogs => Set<InstanceAutomodLog>();

    public DbSet<AutomodStrike> AutomodStrikes => Set<AutomodStrike>();

    public DbSet<RaidIncident> RaidIncidents => Set<RaidIncident>();

    public DbSet<RaidEvent> RaidEvents => Set<RaidEvent>();

    public DbSet<GuildRaidState> GuildRaidStates => Set<GuildRaidState>();

    partial void OnModelCreatingSecurity(ModelBuilder modelBuilder)
    {
        // Exact primary keys from Database/*.sql: single-column bigint PKs owned by
        // the row's natural id (snowflake or foreign user/guild id), one nvarchar(32)
        // device id, one nvarchar(850) badge id and the int config-table id backed by
        // its DEFAULT (1). Unique/composite indexes in the schema are deliberately
        // not modeled as keys (matches the core tables).
        modelBuilder.Entity<Badge>().HasKey(b => b.Id);
        modelBuilder.Entity<E2eeIdentity>().HasKey(k => k.UserId);
        modelBuilder.Entity<E2eeDevice>().HasKey(d => d.Id);
        modelBuilder.Entity<E2eeBackup>().HasKey(b => b.UserId);
        modelBuilder.Entity<E2eeRecovery>().HasKey(r => r.UserId);
        modelBuilder.Entity<E2eeBackupKey>().HasKey(k => k.Id);
        modelBuilder.Entity<FormerRecipient>().HasKey(f => f.Id);
        modelBuilder.Entity<InstanceAutomodConfig>().HasKey(c => c.Id);
        modelBuilder.Entity<InstanceAutomodLog>().HasKey(l => l.Id);
        modelBuilder.Entity<AutomodStrike>().HasKey(s => s.Id);
        modelBuilder.Entity<RaidIncident>().HasKey(i => i.Id);
        modelBuilder.Entity<RaidEvent>().HasKey(e => e.Id);
        modelBuilder.Entity<GuildRaidState>().HasKey(s => s.GuildId);

        // String keys: pin the real column widths, otherwise EF would assume
        // nvarchar(450) for keys and compare against the narrower type.
        modelBuilder.Entity<Badge>().Property(b => b.Id).HasMaxLength(850);
        modelBuilder.Entity<E2eeDevice>().Property(d => d.Id).HasMaxLength(32);

        // Snowflake/foreign bigint keys are supplied by callers; none of these tables
        // is IDENTITY, so EF must never expect DB-generated values for these keys.
        modelBuilder.Entity<E2eeIdentity>().Property(k => k.UserId).ValueGeneratedNever();
        modelBuilder.Entity<E2eeBackup>().Property(b => b.UserId).ValueGeneratedNever();
        modelBuilder.Entity<E2eeRecovery>().Property(r => r.UserId).ValueGeneratedNever();
        modelBuilder.Entity<E2eeBackupKey>().Property(k => k.Id).ValueGeneratedNever();
        modelBuilder.Entity<FormerRecipient>().Property(f => f.Id).ValueGeneratedNever();
        modelBuilder.Entity<InstanceAutomodLog>().Property(l => l.Id).ValueGeneratedNever();
        modelBuilder.Entity<AutomodStrike>().Property(s => s.Id).ValueGeneratedNever();
        modelBuilder.Entity<RaidIncident>().Property(i => i.Id).ValueGeneratedNever();
        modelBuilder.Entity<RaidEvent>().Property(e => e.Id).ValueGeneratedNever();
        modelBuilder.Entity<GuildRaidState>().Property(s => s.GuildId).ValueGeneratedNever();

        // instance_automod_config.[id] is filled by the DEFAULT (1) in 0004, mirroring
        // the members.[index] treatment (non-IDENTITY key with a store-side default).
        modelBuilder.Entity<InstanceAutomodConfig>().Property(c => c.Id)
            .ValueGeneratedOnAdd()
            .HasDefaultValueSql("1");
    }
}
