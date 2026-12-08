// SPDX-License-Identifier: AGPL-3.0-or-later
// Shared connection binding for the Admin/Security/Integrations/Previews EF conversions.
// The admin layer opens SqlTransaction objects (Begin/Commit) rather than ambient
// TransactionScopes, so a pending transaction must be handed to EF via UseTransaction
// to observe uncommitted connection-local state; with transaction null the context
// attaches implicitly. contextOwnsConnection:false keeps disposal from closing the
// caller-owned connection, so no second connection is ever opened inside the transaction.
using System.Data.Common;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Spacebar.Server.Data;

namespace Spacebar.Server;

internal static class EfAdminReads
{
    internal static SpacebarDbContext Bound(DbConnection connection, SqlTransaction? transaction = null)
    {
        var ctx = new SpacebarDbContext(new DbContextOptionsBuilder<SpacebarDbContext>()
            .UseSqlServer(connection, contextOwnsConnection: false).UseSqlJson().Options);
        if (transaction is not null) ctx.Database.UseTransaction(transaction);
        return ctx;
    }

    // Opens a bound context, runs one query, and disposes the context before the caller
    // touches the same connection again.
    internal static async Task<T> Read<T>(DbConnection connection, SqlTransaction? transaction, Func<SpacebarDbContext, Task<T>> query)
    {
        await using var ctx = Bound(connection, transaction);
        return await query(ctx);
    }

    internal static async Task<int> Write(DbConnection connection, SqlTransaction? transaction, Func<SpacebarDbContext, Task<int>> query)
    {
        await using var ctx = Bound(connection, transaction);
        return await query(ctx);
    }

    // One ExecuteUpdate for a runtime column set. Only the properties passed to Set are written,
    // so unmentioned columns stay untouched exactly like a dynamic "SET [k] = @k".
    internal sealed class Sets<T>
    {
        internal readonly List<(LambdaExpression Property, object? Value, Type Type)> Items = [];
        internal void Set<TProp>(Expression<Func<T, TProp>> property, TProp value) => Items.Add((property, value, typeof(TProp)));
    }

    internal static async Task<int> Update<T>(DbConnection connection, SqlTransaction? transaction, Func<SpacebarDbContext, IQueryable<T>> query, Action<Sets<T>> assign, CancellationToken ct)
    {
        var sets = new Sets<T>();
        assign(sets);
        if (sets.Items.Count == 0) return 0;
        await using var ctx = Bound(connection, transaction);
        var method = typeof(SetPropertyCalls<T>).GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .Single(m => m.Name == nameof(SetPropertyCalls<T>.SetProperty) && m.IsGenericMethodDefinition
                && m.GetParameters() is { Length: 2 } parameters && parameters[1].ParameterType.IsGenericParameter);
        var parameter = Expression.Parameter(typeof(SetPropertyCalls<T>), "s");
        Expression body = parameter;
        foreach (var (property, value, type) in sets.Items)
            // SetProperty takes Func<T,TProp>, not Expression<Func<T,TProp>>; quoting the lambda makes the
            // runtime call fail with "Expression of type Expression<Func<...>> cannot be used for parameter".
            body = Expression.Call(body, method.MakeGenericMethod(type), property, Expression.Constant(value, type));
        var lambda = Expression.Lambda<Func<SetPropertyCalls<T>, SetPropertyCalls<T>>>(body, parameter);
        return await query(ctx).ExecuteUpdateAsync(lambda, ct);
    }
}
