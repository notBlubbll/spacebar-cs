// SPDX-License-Identifier: AGPL-3.0-or-later
// DbSets + model configuration for this slice's new tables (Database/0020_accounts_apps_extra.sql).
// All of this slice's actual reads/writes go through raw SQL (EmailPhoneVerification.cs,
// NotificationPrefs.cs, DataHarvest.cs, ApplicationsExtra.cs) -- same rationale as
// SpacebarDbContext.Push.cs: these DbSets/hooks exist so any future EF-based consumer gets the same
// validated model everyone else does, and so model validation does not fail on an un-keyed entity.
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<EmailChange> EmailChanges => Set<EmailChange>();
    public DbSet<PhoneVerification> PhoneVerifications => Set<PhoneVerification>();
    public DbSet<HarvestJob> HarvestJobs => Set<HarvestJob>();
    public DbSet<NotificationCenterItem> NotificationCenterItems => Set<NotificationCenterItem>();
    public DbSet<ApplicationWidgetConfig> ApplicationWidgetConfigs => Set<ApplicationWidgetConfig>();
    public DbSet<ApplicationWidgetData> ApplicationWidgetDataRows => Set<ApplicationWidgetData>();
    public DbSet<ApplicationActivityConfig> ApplicationActivityConfigs => Set<ApplicationActivityConfig>();

    // The defining declaration (`partial void OnModelCreatingAccountsAppsExtra(ModelBuilder);`) and its
    // call from OnModelCreating live in the parent-maintained SpacebarDbContext.cs (same two-line wiring
    // as every other per-area partial -- see OnModelCreatingPush/OnModelCreatingJoinRequests for the
    // pattern this mirrors).
    partial void OnModelCreatingAccountsAppsExtra(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<EmailChange>().HasKey(x => x.UserId);
        modelBuilder.Entity<EmailChange>().Property(x => x.UserId).ValueGeneratedNever();
        modelBuilder.Entity<EmailChange>().Property(x => x.CodeHash).HasMaxLength(32).IsFixedLength();

        modelBuilder.Entity<PhoneVerification>().HasKey(x => x.Phone);
        modelBuilder.Entity<PhoneVerification>().Property(x => x.Phone).HasMaxLength(32).ValueGeneratedNever();
        modelBuilder.Entity<PhoneVerification>().Property(x => x.CodeHash).HasMaxLength(32).IsFixedLength();

        modelBuilder.Entity<HarvestJob>().HasKey(x => x.Id);
        modelBuilder.Entity<HarvestJob>().Property(x => x.Id).ValueGeneratedNever();
        modelBuilder.Entity<HarvestJob>().Property(x => x.Status).HasMaxLength(16);
        modelBuilder.Entity<HarvestJob>().Property(x => x.Backends).HasColumnType("nvarchar(max)");
        modelBuilder.Entity<HarvestJob>().Property(x => x.FileKey).HasMaxLength(300);
        modelBuilder.Entity<HarvestJob>().HasIndex(x => x.UserId);

        modelBuilder.Entity<NotificationCenterItem>().HasKey(x => x.Id);
        modelBuilder.Entity<NotificationCenterItem>().Property(x => x.Id).ValueGeneratedNever();
        modelBuilder.Entity<NotificationCenterItem>().Property(x => x.Type).HasMaxLength(64);
        modelBuilder.Entity<NotificationCenterItem>().Property(x => x.Body).HasColumnType("nvarchar(max)");
        modelBuilder.Entity<NotificationCenterItem>().HasIndex(x => x.UserId);

        modelBuilder.Entity<ApplicationWidgetConfig>().HasKey(x => x.ApplicationId);
        modelBuilder.Entity<ApplicationWidgetConfig>().Property(x => x.ApplicationId).ValueGeneratedNever();
        modelBuilder.Entity<ApplicationWidgetConfig>().Property(x => x.Surfaces).HasColumnType("nvarchar(max)");
        modelBuilder.Entity<ApplicationWidgetConfig>().Property(x => x.Assets).HasColumnType("nvarchar(max)");

        modelBuilder.Entity<ApplicationWidgetData>().HasKey(x => new { x.ApplicationId, x.UserId });
        modelBuilder.Entity<ApplicationWidgetData>().Property(x => x.ApplicationId).ValueGeneratedNever();
        modelBuilder.Entity<ApplicationWidgetData>().Property(x => x.Username).HasMaxLength(256);
        modelBuilder.Entity<ApplicationWidgetData>().Property(x => x.Data).HasColumnType("nvarchar(max)");

        modelBuilder.Entity<ApplicationActivityConfig>().HasKey(x => x.ApplicationId);
        modelBuilder.Entity<ApplicationActivityConfig>().Property(x => x.ApplicationId).ValueGeneratedNever();
        modelBuilder.Entity<ApplicationActivityConfig>().Property(x => x.SupportedPlatforms).HasColumnType("nvarchar(max)");
        modelBuilder.Entity<ApplicationActivityConfig>().Property(x => x.ActivityPreviewVideoAssetId).HasMaxLength(300);
    }
}
