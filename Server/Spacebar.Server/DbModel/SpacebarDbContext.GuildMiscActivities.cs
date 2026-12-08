// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<GuildMiscProfile> GuildMiscProfiles => Set<GuildMiscProfile>();
    public DbSet<EmbeddedActivity> EmbeddedActivities => Set<EmbeddedActivity>();
    public DbSet<ActivityInstance> ActivityInstances => Set<ActivityInstance>();
    public DbSet<ActivityInstanceParticipant> ActivityInstanceParticipants => Set<ActivityInstanceParticipant>();

    // The defining declaration and invocation are in the parent-owned SpacebarDbContext.cs
    // (same wiring convention as every other per-area hook there).
    partial void OnModelCreatingGuildMiscActivities(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<GuildMiscProfile>().HasKey(x => x.GuildId);
        modelBuilder.Entity<GuildMiscProfile>().Property(x => x.GuildId).ValueGeneratedNever();

        modelBuilder.Entity<EmbeddedActivity>().HasKey(x => x.ApplicationId);
        modelBuilder.Entity<EmbeddedActivity>().Property(x => x.ApplicationId).ValueGeneratedNever();

        modelBuilder.Entity<ActivityInstance>().HasKey(x => x.Id);
        modelBuilder.Entity<ActivityInstance>().Property(x => x.Id).ValueGeneratedNever();
        modelBuilder.Entity<ActivityInstance>().HasIndex(x => new { x.ApplicationId, x.ChannelId }).IsUnique();

        modelBuilder.Entity<ActivityInstanceParticipant>().HasKey(x => x.Id);
        modelBuilder.Entity<ActivityInstanceParticipant>().Property(x => x.Id).ValueGeneratedNever();
        modelBuilder.Entity<ActivityInstanceParticipant>().HasIndex(x => new { x.InstanceId, x.UserId }).IsUnique();
    }
}
