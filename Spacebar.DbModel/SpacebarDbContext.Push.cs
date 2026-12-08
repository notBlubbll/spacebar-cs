using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<PushDevice> PushDevices => Set<PushDevice>();

    // The defining declaration (`partial void OnModelCreatingPush(ModelBuilder);`) and its call from
    // OnModelCreating live in the parent-maintained SpacebarDbContext.cs, same as every other
    // per-area partial (see OnModelCreatingScheduledEvents for the pattern). WebPushDevices.cs and
    // PushDispatcher.cs (this slice's endpoints and background dispatcher) still read/write
    // dbo.push_devices through raw SQL, never LINQ -- this DbSet/hook exists so any future EF-based
    // consumer gets the same validated model everyone else does.
    partial void OnModelCreatingPush(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PushDevice>().HasKey(x => x.Id);
        modelBuilder.Entity<PushDevice>().Property(x => x.Id).ValueGeneratedNever();
        modelBuilder.Entity<PushDevice>().Property(x => x.SessionId).HasMaxLength(850);
        modelBuilder.Entity<PushDevice>().Property(x => x.Provider).HasMaxLength(32);
        modelBuilder.Entity<PushDevice>().Property(x => x.VoipProvider).HasMaxLength(32);
        modelBuilder.Entity<PushDevice>().Property(x => x.Token).HasColumnType("nvarchar(max)");
        modelBuilder.Entity<PushDevice>().Property(x => x.Keys).HasColumnType("nvarchar(max)");
        modelBuilder.Entity<PushDevice>().Property(x => x.VoipToken).HasColumnType("nvarchar(max)");
        modelBuilder.Entity<PushDevice>().HasIndex(x => x.UserId);
    }
}
