// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<JoinRequest> JoinRequests => Set<JoinRequest>();

    partial void OnModelCreatingJoinRequests(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<JoinRequest>().HasKey(x => x.Id);
        modelBuilder.Entity<JoinRequest>().Property(x => x.Id).ValueGeneratedNever();
        modelBuilder.Entity<JoinRequest>().HasIndex(x => new { x.GuildId, x.UserId }).IsUnique();
    }
}
