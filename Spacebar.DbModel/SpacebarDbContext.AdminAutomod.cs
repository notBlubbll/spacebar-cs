using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

// Admin API coverage for SpacebarDbContext: the automod admin / reports admin / IP
// bans surface from Database/0016_admin_automod.sql (Community/AdminAutomod.cs).
// All business logic there is raw SQL (AccountSql.Command); these DbSets exist only
// because every mapped entity needs an explicit key or EF throws model-validation
// errors on EVERY DbContext use, not just admin-automod paths (see the other
// partial files' identical comment for the same reason).
public partial class SpacebarDbContext
{
    public DbSet<Report> Reports => Set<Report>();

    public DbSet<AutomodAppeal> AutomodAppeals => Set<AutomodAppeal>();

    public DbSet<AutomodUserState> AutomodUserStates => Set<AutomodUserState>();

    partial void OnModelCreatingAdminAutomod(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Report>().HasKey(r => r.Id);
        modelBuilder.Entity<AutomodAppeal>().HasKey(a => a.Id);
        modelBuilder.Entity<AutomodUserState>().HasKey(s => s.UserId);

        // Snowflake/foreign bigint keys are supplied by callers; none of these tables
        // is IDENTITY, so EF must never expect DB-generated values for these keys.
        modelBuilder.Entity<Report>().Property(r => r.Id).ValueGeneratedNever();
        modelBuilder.Entity<AutomodAppeal>().Property(a => a.Id).ValueGeneratedNever();
        modelBuilder.Entity<AutomodUserState>().Property(s => s.UserId).ValueGeneratedNever();
    }
}
