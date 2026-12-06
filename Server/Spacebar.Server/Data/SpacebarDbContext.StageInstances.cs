// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<StageInstance> StageInstances => Set<StageInstance>();

    partial void OnModelCreatingStageInstances(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<StageInstance>().HasKey(s => s.Id);
        modelBuilder.Entity<StageInstance>().Property(s => s.Id).ValueGeneratedNever();
        modelBuilder.Entity<StageInstance>().HasIndex(s => s.ChannelId).IsUnique();
    }
}
