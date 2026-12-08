using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<Application> Applications => Set<Application>();

    public DbSet<Team> Teams => Set<Team>();

    public DbSet<TeamMember> TeamMembers => Set<TeamMember>();

    public DbSet<ApplicationCommand> ApplicationCommands => Set<ApplicationCommand>();

    partial void OnModelCreatingApplications(ModelBuilder modelBuilder)
    {
        // Exact primary keys from Database/0001_schema.sql. None of these tables has a
        // composite PK or a string key: dbo.team_members keys on a single-column bigint
        // [id], like applications, teams and application_commands.
        modelBuilder.Entity<Application>().HasKey(a => a.Id);
        modelBuilder.Entity<Team>().HasKey(t => t.Id);
        modelBuilder.Entity<TeamMember>().HasKey(tm => tm.Id);
        modelBuilder.Entity<ApplicationCommand>().HasKey(ac => ac.Id);

        // Snowflake ids are supplied by callers; the tables are not IDENTITY, so EF
        // must never expect DB-generated values for these keys.
        modelBuilder.Entity<Application>().Property(a => a.Id).ValueGeneratedNever();
        modelBuilder.Entity<Team>().Property(t => t.Id).ValueGeneratedNever();
        modelBuilder.Entity<TeamMember>().Property(tm => tm.Id).ValueGeneratedNever();
        modelBuilder.Entity<ApplicationCommand>().Property(ac => ac.Id).ValueGeneratedNever();
    }
}
