// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<GuildOnboarding> GuildOnboardings => Set<GuildOnboarding>();
    public DbSet<GuildOnboardingResponse> GuildOnboardingResponses => Set<GuildOnboardingResponse>();

    // The defining declaration (`partial void OnModelCreatingOnboarding(ModelBuilder);`) and its
    // call from OnModelCreating are owned by the parent-maintained SpacebarDbContext.cs, same as
    // every other per-area partial (see OnModelCreatingScheduledEvents/OnModelCreatingPush for the
    // pattern). Until that two-line wiring lands there, this method compiles but is never invoked:
    // Guilds/Onboarding.cs reads/writes dbo.guild_onboarding(_responses) entirely through raw SQL
    // (GuildStore), never LINQ, so nothing at runtime depends on this hook. Model validity (the
    // part that actually matters on every DbContext use) comes from [PrimaryKey]/[DatabaseGenerated]
    // data annotations directly on GuildOnboarding/GuildOnboardingResponse (Data/Entities/GuildOnboarding.cs),
    // not from this Fluent API hook -- so leaving it unwired is safe.
    partial void OnModelCreatingOnboarding(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<GuildOnboarding>().Property(x => x.Prompts).HasColumnType("nvarchar(max)");
        modelBuilder.Entity<GuildOnboarding>().Property(x => x.DefaultChannelIds).HasColumnType("nvarchar(max)");
        modelBuilder.Entity<GuildOnboardingResponse>().Property(x => x.Responses).HasColumnType("nvarchar(max)");
        modelBuilder.Entity<GuildOnboardingResponse>().Property(x => x.PromptsSeen).HasColumnType("nvarchar(max)");
        modelBuilder.Entity<GuildOnboardingResponse>().Property(x => x.ResponsesSeen).HasColumnType("nvarchar(max)");
        modelBuilder.Entity<GuildOnboardingResponse>().HasIndex(x => x.UserId);
    }
}
