// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<PrivateCall> PrivateCalls => Set<PrivateCall>();

    // The defining declaration (`partial void OnModelCreatingCalls(ModelBuilder);`) and its call from
    // OnModelCreating are owned by the parent-maintained SpacebarDbContext.cs, same as every other
    // per-area partial (see OnModelCreatingStageInstances for the pattern already wired there, and
    // SpacebarDbContext.Push.cs for another hook still pending wiring). Until that two-line addition
    // lands there, this method compiles but is never invoked -- Chat/Calls.cs talks to dbo.private_calls
    // entirely over raw SQL (UPDLOCK/HOLDLOCK read-modify-write of the ringing JSON column), so nothing
    // at runtime depends on this DbSet either; it exists so a future EF-based consumer gets the same
    // validated model everyone else does.
    partial void OnModelCreatingCalls(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PrivateCall>().HasKey(x => x.Id);
        modelBuilder.Entity<PrivateCall>().Property(x => x.Id).ValueGeneratedNever();
    }
}
