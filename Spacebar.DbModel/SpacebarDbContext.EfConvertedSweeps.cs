// SPDX-License-Identifier: AGPL-3.0-or-later
// EF conversion companion for the background sweep slice. The parent-owned
// Data/SpacebarDbContext.cs cannot be edited, so these DbSets rely on the entities'
// [Table]/[Column]/[PrimaryKey] attributes (convention discovers DbSet properties) instead of a
// new OnModelCreating hook. Every set here maps a table created by
// Database/0035_background_sweeps.sql.
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<MessagePurge> MessagePurges => Set<MessagePurge>();
    public DbSet<AttachmentFileDelete> AttachmentFileDeletes => Set<AttachmentFileDelete>();
    public DbSet<ImageFileDelete> ImageFileDeletes => Set<ImageFileDelete>();
    public DbSet<DiscoveryTerm> DiscoveryTerms => Set<DiscoveryTerm>();
}
