// SPDX-License-Identifier: AGPL-3.0-or-later
// Table hints are not expressible in LINQ. FROM (SELECT * FROM t WITH (UPDLOCK, HOLDLOCK)) is
// legal SQL Server and EF composes Where/Select on top of it. The hint applies to the base
// scan; the lock is held until the caller's transaction ends. Call WithHints on the DbSet
// before other operators — a later source is no longer the mapped table.
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static class SqlTableHints
{
    /// <summary>SELECT * FROM mapped_table WITH (hints), then compose with LINQ.</summary>
    public static IQueryable<T> WithHints<T>(this DbSet<T> set, params string[] hints) where T : class
    {
        var table = set.EntityType.GetTableName()
            ?? throw new InvalidOperationException($"{typeof(T).Name} is not mapped to a table.");
        return set.FromTable(table, set.EntityType.GetSchema(), hints);
    }

    /// <summary>
    /// Same as WithHints but the table name is chosen by the caller.
    /// The name is validated and bracket-quoted. The table must have the columns T maps.
    /// </summary>
    public static IQueryable<T> FromTable<T>(this DbSet<T> set, string table, string? schema = null, params string[] hints) where T : class
    {
        var qualified = SqlIdent.Quote(schema ?? set.EntityType.GetSchema() ?? "dbo", table);
        var hint = hints is { Length: > 0 } ? " WITH (" + SqlIdent.HintList(hints) + ")" : "";
        // Identifiers and hints are validated above. FromSql cannot take a pre-quoted identifier.
#pragma warning disable EF1002
        return set.FromSqlRaw($"SELECT * FROM {qualified}{hint}");
#pragma warning restore EF1002
    }
}