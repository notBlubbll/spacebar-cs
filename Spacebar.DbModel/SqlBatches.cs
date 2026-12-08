// SPDX-License-Identifier: AGPL-3.0-or-later
// Statements EF Core cannot compose. SqlQuery/FromSql always wrap the user's SQL as a derived
// table (SELECT cols FROM (user sql) AS s), and SQL Server rejects INSERT ... OUTPUT,
// WITH cte, DECLARE, and EXEC inside a derived table. These helpers run the batch as a
// top-level command on the context connection, enlist the open EF transaction, and materialize
// the result set. Identifiers are validated; values are parameters.
using System.ComponentModel.DataAnnotations.Schema;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Reflection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Spacebar.Server;

public readonly record struct SqlColumn(string Name, object? Value, SqlDbType? DbType = null)
{
    internal static SqlParameter Parameter(string parameterName, SqlColumn column)
    {
        var parameter = column.DbType is { } type
            ? new SqlParameter(parameterName, type) { Value = column.Value ?? DBNull.Value }
            : ParameterFor(parameterName, column.Value);
        if (parameter.SqlDbType is SqlDbType.NVarChar or SqlDbType.VarChar or SqlDbType.VarBinary)
            parameter.Size = -1;
        return parameter;
    }

    private static SqlParameter ParameterFor(string parameterName, object? value) => value switch
    {
        null => new SqlParameter(parameterName, SqlDbType.NVarChar) { Value = DBNull.Value },
        string s => new SqlParameter(parameterName, SqlDbType.NVarChar) { Value = s },
        long n => new SqlParameter(parameterName, SqlDbType.BigInt) { Value = n },
        int n => new SqlParameter(parameterName, SqlDbType.Int) { Value = n },
        short n => new SqlParameter(parameterName, SqlDbType.SmallInt) { Value = n },
        byte n => new SqlParameter(parameterName, SqlDbType.TinyInt) { Value = n },
        bool n => new SqlParameter(parameterName, SqlDbType.Bit) { Value = n },
        DateTime n => new SqlParameter(parameterName, SqlDbType.DateTime2) { Value = n },
        Guid n => new SqlParameter(parameterName, SqlDbType.UniqueIdentifier) { Value = n },
        decimal n => new SqlParameter(parameterName, SqlDbType.Decimal) { Value = n },
        double n => new SqlParameter(parameterName, SqlDbType.Float) { Value = n },
        float n => new SqlParameter(parameterName, SqlDbType.Real) { Value = n },
        byte[] n => new SqlParameter(parameterName, SqlDbType.VarBinary) { Value = n },
        _ => throw new ArgumentException($"Unsupported SQL value type {value.GetType().Name}. Pass SqlDbType explicitly."),
    };
}

public enum AppLockMode { Shared, Update, IntentShared, IntentExclusive, Exclusive }

public enum AppLockOwner { Transaction, Session }

public static class SqlBatches
{
    public static Task<List<T>> QueryAsync<T>(this DatabaseFacade database, string sql, params SqlParameter[] parameters) where T : class, new()
        => database.QueryAsync<T>(sql, CancellationToken.None, parameters);

    /// <summary>Top-level batch returning rows mapped onto T (CTE, OUTPUT INSERTED.*, any SELECT EF must not wrap).</summary>
    public static Task<List<T>> QueryAsync<T>(this DatabaseFacade database, string sql, CancellationToken cancellationToken, params SqlParameter[] parameters) where T : class, new()
    {
        if (string.IsNullOrWhiteSpace(sql)) throw new ArgumentException("SQL is required.", nameof(sql));
        return ReadAsync(database, sql, parameters, static reader => SqlMaterializer.Rows<T>(reader), cancellationToken);
    }

    public static Task<List<T>> QueryScalarsAsync<T>(this DatabaseFacade database, string sql, params SqlParameter[] parameters)
        => database.QueryScalarsAsync<T>(sql, CancellationToken.None, parameters);

    /// <summary>First column of each row of a top-level batch (OUTPUT INSERTED.id, SELECT @@ROWCOUNT, applock result).</summary>
    public static Task<List<T>> QueryScalarsAsync<T>(this DatabaseFacade database, string sql, CancellationToken cancellationToken, params SqlParameter[] parameters)
    {
        if (string.IsNullOrWhiteSpace(sql)) throw new ArgumentException("SQL is required.", nameof(sql));
        return ReadAsync(database, sql, parameters, SqlMaterializer.Scalars<T>, cancellationToken);
    }

    /// <summary>INSERT ... OUTPUT INSERTED.*. Columns are identifiers; values are parameters.</summary>
    public static Task<List<T>> InsertOutputAsync<T>(this DatabaseFacade database, string table, IReadOnlyList<SqlColumn> values, CancellationToken cancellationToken = default) where T : class, new()
        => database.InsertOutputAsync<T>(table, values, null, "dbo", cancellationToken);

    /// <summary>INSERT ... OUTPUT INSERTED.col when outputColumns is set, otherwise INSERTED.*.</summary>
    public static Task<List<T>> InsertOutputAsync<T>(
        this DatabaseFacade database,
        string table,
        IReadOnlyList<SqlColumn> values,
        IReadOnlyList<string>? outputColumns,
        string? schema = "dbo",
        CancellationToken cancellationToken = default) where T : class, new()
    {
        if (values is null || values.Count == 0) throw new ArgumentException("INSERT needs at least one column.", nameof(values));
        var parameters = new List<SqlParameter>(values.Count);
        var cols = new List<string>(values.Count);
        var parms = new List<string>(values.Count);
        foreach (var value in values)
        {
            cols.Add(SqlIdent.Quote(value.Name));
            var parameterName = "@p" + parameters.Count;
            parameters.Add(SqlColumn.Parameter(parameterName, value));
            parms.Add(parameterName);
        }
        var output = outputColumns is null || outputColumns.Count == 0
            ? "INSERTED.*"
            : string.Join(", ", outputColumns.Select(column => "INSERTED." + SqlIdent.Quote(column)));
        var sql = $"INSERT INTO {SqlIdent.Quote(schema ?? "dbo", table)} ({string.Join(", ", cols)}) OUTPUT {output} VALUES ({string.Join(", ", parms)});";
        return database.QueryAsync<T>(sql, cancellationToken, parameters.ToArray());
    }

    /// <summary>
    /// UPDATE t WITH (UPDLOCK, HOLDLOCK) SET ... WHERE keys; IF @@ROWCOUNT=0 INSERT ...; SELECT @@ROWCOUNT.
    /// Starts a transaction when the caller has none, so the hint is still held between the update and the insert.
    /// Returns the @@ROWCOUNT of whichever write ran.
    /// </summary>
    public static async Task<int> UpsertAsync(
        this DatabaseFacade database,
        string table,
        IReadOnlyList<SqlColumn> keys,
        IReadOnlyList<SqlColumn> updates,
        string? schema = "dbo",
        CancellationToken cancellationToken = default)
    {
        if (keys is null || keys.Count == 0) throw new ArgumentException("Upsert needs a key.", nameof(keys));
        updates ??= [];
        var parameters = new List<SqlParameter>(keys.Count + updates.Count);
        string Bind(SqlColumn column)
        {
            var parameterName = "@p" + parameters.Count;
            parameters.Add(SqlColumn.Parameter(parameterName, column));
            return parameterName;
        }
        var keyParms = keys.Select(key => (Column: SqlIdent.Quote(key.Name), Parm: Bind(key))).ToArray();
        var setParms = updates.Select(column => (Column: SqlIdent.Quote(column.Name), Parm: Bind(column))).ToArray();
        var setSql = setParms.Length == 0
            ? $"{keyParms[0].Column}={keyParms[0].Column}"
            : string.Join(", ", setParms.Select(column => $"{column.Column}={column.Parm}"));
        var where = string.Join(" AND ", keyParms.Select(key => $"{key.Column}={key.Parm}"));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var insert = new List<(string Column, string Parm)>();
        foreach (var column in keyParms.Select(key => (key.Column, key.Parm)).Concat(setParms.Select(column => (column.Column, column.Parm))))
            if (seen.Add(column.Column)) insert.Add(column);
        var qualified = SqlIdent.Quote(schema ?? "dbo", table);
        // Capture @@ROWCOUNT before IF. IF does not reliably preserve it, so the final SELECT would
        // report 0 after an update that did change a row.
        var sql = $"""
            UPDATE {qualified} WITH ({SqlIdent.HintList("UPDLOCK", "HOLDLOCK")}) SET {setSql} WHERE {where};
            DECLARE @wrote int = @@ROWCOUNT;
            IF @wrote = 0
            BEGIN
                INSERT INTO {qualified} ({string.Join(", ", insert.Select(column => column.Column))})
                VALUES ({string.Join(", ", insert.Select(column => column.Parm))});
                SET @wrote = @@ROWCOUNT;
            END
            SELECT @wrote;
            """;
        var parameterArray = parameters.ToArray();
        if (database.CurrentTransaction is not null)
            return (await database.QueryScalarsAsync<int>(sql, cancellationToken, parameterArray)).Single();
        await using var tx = await database.BeginTransactionAsync(cancellationToken);
        var count = (await database.QueryScalarsAsync<int>(sql, cancellationToken, parameterArray)).Single();
        await tx.CommitAsync(cancellationToken);
        return count;
    }

    public static Task<int> AcquireAppLockAsync(this DatabaseFacade database, string resource, CancellationToken cancellationToken = default)
        => database.AcquireAppLockAsync(resource, AppLockMode.Exclusive, AppLockOwner.Transaction, 10_000, cancellationToken);

    /// <summary>
    /// sys.sp_getapplock. Returns the procedure's code (&gt;= 0 acquired, -1 timeout, -2 canceled, -3 deadlock).
    /// AppLockOwner.Transaction requires an open EF transaction and is released when that transaction ends.
    /// AppLockOwner.Session keeps the context connection open until ReleaseAppLockAsync (or dispose).
    /// </summary>
    public static async Task<int> AcquireAppLockAsync(
        this DatabaseFacade database,
        string resource,
        AppLockMode mode,
        AppLockOwner owner = AppLockOwner.Transaction,
        int timeoutMilliseconds = 10_000,
        CancellationToken cancellationToken = default)
    {
        RequireResource(resource);
        if (timeoutMilliseconds < -1) throw new ArgumentOutOfRangeException(nameof(timeoutMilliseconds));
        if (owner == AppLockOwner.Transaction && database.CurrentTransaction is null)
            throw new InvalidOperationException("sp_getapplock LockOwner 'Transaction' requires Database.BeginTransactionAsync, or use AppLockOwner.Session.");
        // A session lock dies with the connection. Hold one extra OpenConnection so the balanced
        // open/close inside the reader does not return this connection to the pool.
        if (owner == AppLockOwner.Session) await database.OpenConnectionAsync(cancellationToken);
        try
        {
            var code = (await database.QueryScalarsAsync<int>(AppLockSql("sys.sp_getapplock", timeout: true), cancellationToken, AppLockParameters(resource, mode, owner, timeoutMilliseconds))).Single();
            if (owner == AppLockOwner.Session && code < 0) await database.CloseConnectionAsync();
            return code;
        }
        catch
        {
            if (owner == AppLockOwner.Session) await database.CloseConnectionAsync();
            throw;
        }
    }

    /// <summary>sys.sp_releaseapplock. Returns 0 on success. Releases the extra session connection hold.</summary>
    public static async Task<int> ReleaseAppLockAsync(
        this DatabaseFacade database,
        string resource,
        AppLockOwner owner = AppLockOwner.Session,
        CancellationToken cancellationToken = default)
    {
        RequireResource(resource);
        if (owner == AppLockOwner.Transaction && database.CurrentTransaction is null)
            throw new InvalidOperationException("sp_releaseapplock LockOwner 'Transaction' requires an open EF transaction.");
        try
        {
            return (await database.QueryScalarsAsync<int>(AppLockSql("sys.sp_releaseapplock", timeout: false), cancellationToken, AppLockParameters(resource, mode: null, owner, timeout: null))).Single();
        }
        finally
        {
            if (owner == AppLockOwner.Session) await database.CloseConnectionAsync();
        }
    }

    private static string AppLockSql(string procedure, bool timeout)
    {
        // Named arguments, so order does not matter. Release has no mode or timeout.
        var modeArg = timeout ? ", @LockMode = @mode, @LockTimeout = @timeout" : "";
        return $"""
            DECLARE @result int;
            EXEC @result = {procedure} @Resource = @resource, @LockOwner = @owner, @DbPrincipal = N'public'{modeArg};
            SELECT @result;
            """;
    }

    private static SqlParameter[] AppLockParameters(string resource, AppLockMode? mode, AppLockOwner owner, int? timeout)
    {
        var parameters = new List<SqlParameter>
        {
            new("@resource", SqlDbType.NVarChar, 255) { Value = resource },
            new("@owner", SqlDbType.NVarChar, 32) { Value = owner.ToString() },
        };
        if (mode is { } lockMode) parameters.Add(new SqlParameter("@mode", SqlDbType.NVarChar, 32) { Value = lockMode.ToString() });
        if (timeout is { } milliseconds) parameters.Add(new SqlParameter("@timeout", SqlDbType.Int) { Value = milliseconds });
        return parameters.ToArray();
    }

    private static void RequireResource(string resource)
    {
        if (string.IsNullOrWhiteSpace(resource) || resource.Length > 255)
            throw new ArgumentException("sp_getapplock resource must be 1..255 characters.", nameof(resource));
    }

    private static async Task<T> ReadAsync<T>(DatabaseFacade database, string sql, SqlParameter[] parameters, Func<DbDataReader, T> map, CancellationToken cancellationToken)
    {
        await database.OpenConnectionAsync(cancellationToken);
        try
        {
            var connection = database.GetDbConnection();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Transaction = database.CurrentTransaction?.GetDbTransaction();
            if (parameters is not null)
                foreach (var parameter in parameters)
                    command.Parameters.Add(parameter);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            return map(reader);
        }
        finally
        {
            await database.CloseConnectionAsync();
        }
    }
}

internal static class SqlMaterializer
{
    public static List<T> Rows<T>(DbDataReader reader) where T : class, new()
    {
        var map = new Dictionary<string, PropertyInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanWrite || property.GetIndexParameters().Length != 0) continue;
            map[property.GetCustomAttribute<ColumnAttribute>()?.Name ?? property.Name] = property;
            map.TryAdd(property.Name, property);
        }
        var bound = new List<(int Ordinal, PropertyInfo Property)>();
        for (var i = 0; i < reader.FieldCount; i++)
            if (map.TryGetValue(reader.GetName(i), out var property))
                bound.Add((i, property));
        var rows = new List<T>();
        while (reader.Read())
        {
            var row = new T();
            foreach (var (ordinal, property) in bound)
                property.SetValue(row, reader.IsDBNull(ordinal) ? null : Change(reader.GetValue(ordinal), property.PropertyType));
            rows.Add(row);
        }
        return rows;
    }

    public static List<T> Scalars<T>(DbDataReader reader)
    {
        var rows = new List<T>();
        while (reader.Read())
        {
            if (reader.IsDBNull(0))
            {
                var underlying = Nullable.GetUnderlyingType(typeof(T));
                if (underlying is null && typeof(T).IsValueType)
                    throw new InvalidOperationException($"NULL where {typeof(T).Name} was expected.");
                rows.Add(default!);
                continue;
            }
            rows.Add((T)Change(reader.GetValue(0), typeof(T))!);
        }
        return rows;
    }

    private static object? Change(object value, Type target)
    {
        var underlying = Nullable.GetUnderlyingType(target) ?? target;
        if (underlying.IsInstanceOfType(value)) return value;
        if (underlying.IsEnum) return Enum.ToObject(underlying, value);
        if (value is byte[] bytes && underlying == typeof(byte[])) return bytes;
        return Convert.ChangeType(value, underlying, CultureInfo.InvariantCulture);
    }
}