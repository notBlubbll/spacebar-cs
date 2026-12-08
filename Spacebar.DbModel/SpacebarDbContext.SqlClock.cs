// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    partial void OnModelCreatingSqlClock(ModelBuilder modelBuilder) => SqlClock.Map(modelBuilder);
}
