// SPDX-License-Identifier: AGPL-3.0-or-later
// Transient SpacebarDbContext over a sweep worker's already-open SqlConnection, the same shape as
// Chat/EfChatReads.Bound: queue reads/writes share the connection the worker opened for its raw
// locking/existence checks, and disposing the context does not close the caller-owned connection.
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data;

namespace Spacebar.Server;

internal static class EfSweepReads
{
    internal static SpacebarDbContext Bound(DbConnection connection) =>
        new(new DbContextOptionsBuilder<SpacebarDbContext>()
            .UseSqlServer(connection, contextOwnsConnection: false).UseSqlJson().Options);
}
