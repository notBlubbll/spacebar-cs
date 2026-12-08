// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<GuildSpaceSettings> GuildSpaceSettings => Set<GuildSpaceSettings>();
    public DbSet<GuildHomeSettings> GuildHomeSettings => Set<GuildHomeSettings>();
    public DbSet<GuildMemberHomeAction> GuildMemberHomeActions => Set<GuildMemberHomeAction>();
    public DbSet<GuildIncidentActions> GuildIncidentActions => Set<GuildIncidentActions>();

    // The defining declaration and invocation are in the parent-owned SpacebarDbContext.cs
    // (see SpacebarDbContext.ScheduledEvents.cs/StageInstances.cs for the identical pattern):
    // add `partial void OnModelCreatingSpaceHome(ModelBuilder modelBuilder);` next to the other
    // partial declarations and call `OnModelCreatingSpaceHome(modelBuilder);` from OnModelCreating.
    partial void OnModelCreatingSpaceHome(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<GuildSpaceSettings>().HasKey(x => x.GuildId);
        modelBuilder.Entity<GuildSpaceSettings>().Property(x => x.GuildId).ValueGeneratedNever();
        modelBuilder.Entity<GuildSpaceSettings>().Property(x => x.WidgetsJson).HasColumnType("nvarchar(max)");
        modelBuilder.Entity<GuildSpaceSettings>().Property(x => x.CustomBannerHash).HasMaxLength(128);
        // publish_status is a tinyint column (0012_guild_space.sql); SqlDataReader only exposes
        // tinyint via GetByte, so an unconverted int-typed property throws InvalidCastException
        // ("Unable to cast ... Byte to ... Int32") on every read. HasConversion<byte>() keeps the
        // CLR-facing property as int (no ripple changes to SpaceHome.cs) while reading/writing byte.
        modelBuilder.Entity<GuildSpaceSettings>().Property(x => x.PublishStatus).HasColumnType("tinyint").HasConversion<byte>();

        modelBuilder.Entity<GuildHomeSettings>().HasKey(x => x.GuildId);
        modelBuilder.Entity<GuildHomeSettings>().Property(x => x.GuildId).ValueGeneratedNever();
        modelBuilder.Entity<GuildHomeSettings>().Property(x => x.WelcomeMessageJson).HasColumnType("nvarchar(max)");
        modelBuilder.Entity<GuildHomeSettings>().Property(x => x.NewMemberActionsJson).HasColumnType("nvarchar(max)");
        modelBuilder.Entity<GuildHomeSettings>().Property(x => x.ResourceChannelsJson).HasColumnType("nvarchar(max)");

        modelBuilder.Entity<GuildMemberHomeAction>().HasKey(x => new { x.GuildId, x.UserId, x.ChannelId });
        modelBuilder.Entity<GuildMemberHomeAction>().HasIndex(x => x.UserId);

        modelBuilder.Entity<GuildIncidentActions>().HasKey(x => x.GuildId);
        modelBuilder.Entity<GuildIncidentActions>().Property(x => x.GuildId).ValueGeneratedNever();
    }
}
