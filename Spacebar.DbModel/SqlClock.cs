// SPDX-License-Identifier: AGPL-3.0-or-later
// SYSUTCDATETIME() as a translatable call. DateTime.UtcNow becomes a client parameter and can
// disagree with the server clock the admin suspended-user filter compares against.
using System.Reflection;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static class SqlClock
{
    public static DateTime SysUtcDateTime()
        => throw new InvalidOperationException("SYSUTCDATETIME is translated to SQL.");

    internal static void Map(ModelBuilder modelBuilder)
    {
        var method = typeof(SqlClock).GetMethod(nameof(SysUtcDateTime), BindingFlags.Public | BindingFlags.Static)!;
        if (modelBuilder.Model.FindDbFunction(method) is not null) return;
        modelBuilder.HasDbFunction(method).HasName("SYSUTCDATETIME").IsBuiltIn();
    }
}
