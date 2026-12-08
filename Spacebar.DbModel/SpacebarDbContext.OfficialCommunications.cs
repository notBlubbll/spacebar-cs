// SPDX-License-Identifier: AGPL-3.0-or-later
// EF conversion companion for Admin/OfficialCommunications.cs.
// dbo.announcements, dbo.announcement_deliveries and dbo.announcement_messages
// (Database/0023_official_delivery.sql) had no DbSet. Keys and store-generated
// created_at live on the entities ([Key]/[PrimaryKey]/[DatabaseGenerated]) because
// the parent-owned SpacebarDbContext.OnModelCreating cannot gain a new hook.
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<Announcement> Announcements => Set<Announcement>();

    public DbSet<AnnouncementDelivery> AnnouncementDeliveries => Set<AnnouncementDelivery>();

    public DbSet<AnnouncementMessage> AnnouncementMessages => Set<AnnouncementMessage>();
}
