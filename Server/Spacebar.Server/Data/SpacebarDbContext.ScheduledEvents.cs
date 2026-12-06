using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<GuildScheduledEvent> GuildScheduledEvents => Set<GuildScheduledEvent>();
    public DbSet<GuildScheduledEventUser> GuildScheduledEventUsers => Set<GuildScheduledEventUser>();

    // The defining declaration and invocation are in the parent-owned SpacebarDbContext.cs.
    partial void OnModelCreatingScheduledEvents(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<GuildScheduledEvent>().HasKey(x => x.Id);
        modelBuilder.Entity<GuildScheduledEvent>().Property(x => x.Id).ValueGeneratedNever();
        modelBuilder.Entity<GuildScheduledEvent>().Property(x => x.Name).HasMaxLength(100);
        modelBuilder.Entity<GuildScheduledEvent>().Property(x => x.Description).HasMaxLength(1000);
        modelBuilder.Entity<GuildScheduledEvent>().Property(x => x.Image).HasMaxLength(255);
        modelBuilder.Entity<GuildScheduledEvent>().Property(x => x.EntityMetadata).HasColumnType("nvarchar(max)");
        modelBuilder.Entity<GuildScheduledEvent>().Property(x => x.RecurrenceRule).HasColumnType("nvarchar(max)");
        modelBuilder.Entity<GuildScheduledEvent>().Property(x => x.Exceptions).HasColumnType("nvarchar(max)");
        modelBuilder.Entity<GuildScheduledEvent>().Property(x => x.ScheduledStartTime).HasColumnType("datetime2(6)");
        modelBuilder.Entity<GuildScheduledEvent>().Property(x => x.ScheduledEndTime).HasColumnType("datetime2(6)");
        modelBuilder.Entity<GuildScheduledEvent>().HasIndex(x => new { x.GuildId, x.Status, x.ScheduledStartTime });
        modelBuilder.Entity<GuildScheduledEvent>().HasIndex(x => new { x.Id, x.GuildId }).IsUnique();

        modelBuilder.Entity<GuildScheduledEventUser>().HasKey(x => x.Id);
        modelBuilder.Entity<GuildScheduledEventUser>().Property(x => x.Id).ValueGeneratedNever();
        modelBuilder.Entity<GuildScheduledEventUser>().HasIndex(x => new { x.GuildScheduledEventId, x.UserId })
            .HasFilter("[guild_scheduled_event_exception_id] IS NULL").IsUnique();
        modelBuilder.Entity<GuildScheduledEventUser>().HasIndex(x => new { x.GuildScheduledEventId, x.UserId, x.GuildScheduledEventExceptionId })
            .HasFilter("[guild_scheduled_event_exception_id] IS NOT NULL").IsUnique();
        modelBuilder.Entity<GuildScheduledEventUser>().HasIndex(x => new { x.GuildScheduledEventId, x.GuildScheduledEventExceptionId, x.Response });
        modelBuilder.Entity<GuildScheduledEventUser>().HasIndex(x => x.UserId);
    }
}
