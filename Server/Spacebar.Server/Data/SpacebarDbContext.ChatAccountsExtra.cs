// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<MentionDismissal> MentionDismissals => Set<MentionDismissal>();

    // The defining declaration (`partial void OnModelCreatingChatAccountsExtra(ModelBuilder);`) and its
    // call from OnModelCreating live in the parent-maintained SpacebarDbContext.cs, same as every other
    // per-area partial (see OnModelCreatingJoinRequests for the precedent). Chat/MentionsInbox.cs and
    // Accounts/MentionsInbox.cs still read/write dbo.mention_dismissals through raw SQL -- this DbSet/hook
    // exists so EF's model build succeeds (every DbSet-backed entity needs an explicit HasKey or EF throws
    // on every DbContext use, not just this slice's) and so any future EF-based consumer gets the same
    // validated model everyone else does.
    partial void OnModelCreatingChatAccountsExtra(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<MentionDismissal>().HasKey(x => new { x.UserId, x.MessageId });
    }
}
