// SPDX-License-Identifier: AGPL-3.0-or-later
// OPENJSON as an EF Core query root.
//   SqlOpenJson.Rows(json) is a composable IQueryable (built-in OPENJSON of key/value/type),
//   so it can be used inside another query's Where without a second round trip.
//   DatabaseFacade.FromOpenJson<T> / OpenJsonBigInts materialize a WITH-shaped projection
//   through SqlQueryRaw. EF composes SqlQuery as a subquery, which is legal for a SELECT
//   and illegal for INSERT/CTE/DECLARE — those live in SqlBatches.
using System.ComponentModel.DataAnnotations.Schema;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Spacebar.Server;

/// <summary>One row of OPENJSON(json) without a WITH schema: key, value, type.</summary>
public sealed class OpenJsonRow
{
    public string Key { get; set; } = "";
    public string? Value { get; set; }
    public byte Type { get; set; }
}

/// <summary>A column of OPENJSON(json) WITH (...). Name and path are validated; the value stays a parameter.</summary>
public readonly record struct OpenJsonColumn(string Name, string SqlType, string Path);

public static class SqlOpenJson
{
    private static readonly Regex SqlType = new(
        "^(bigint|int|smallint|tinyint|bit|float|real|decimal\\(\\d{1,2},\\s*\\d{1,2}\\)|numeric\\(\\d{1,2},\\s*\\d{1,2}\\)|datetime2(\\(\\d\\))?|datetime|date|time(\\(\\d\\))?|uniqueidentifier|nvarchar\\(\\d{1,4}\\)|nvarchar\\(max\\)|varchar\\(\\d{1,4}\\)|varchar\\(max\\)|varbinary\\(\\d{1,4}\\)|varbinary\\(max\\))$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex JsonPath = new(
        "^\\$(?:\\.[A-Za-z_][A-Za-z0-9_]*|\\[\\d+\\])*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Composable OPENJSON(json). Call UseSqlJson on the context first; the options extension maps
    /// this method, so SpacebarDbContext itself is not edited.
    /// </summary>
    public static IQueryable<OpenJsonRow> Rows(string json)
        => throw new InvalidOperationException("OPENJSON is translated to SQL.");

    internal static void Map(ModelBuilder modelBuilder)
    {
        var method = typeof(SqlOpenJson).GetMethod(nameof(Rows), BindingFlags.Public | BindingFlags.Static)!;
        if (modelBuilder.Model.FindDbFunction(method) is not null) return;
        modelBuilder.HasDbFunction(method).HasName("OPENJSON").IsBuiltIn();
        // OPENJSON's result columns are lowercase. Pin them so a case-sensitive database collation matches.
        var entity = modelBuilder.Entity<OpenJsonRow>();
        entity.HasNoKey();
        entity.Property(r => r.Key).HasColumnName("key");
        entity.Property(r => r.Value).HasColumnName("value");
        entity.Property(r => r.Type).HasColumnName("type");
    }

    /// <summary>
    /// SELECT ... FROM OPENJSON({json}) WITH (...) as SqlQueryRaw. Column names are aliased to
    /// T's properties (or ColumnAttribute names).
    /// </summary>
    public static IQueryable<T> FromOpenJson<T>(this DatabaseFacade database, string json, params OpenJsonColumn[] columns)
    {
        if (string.IsNullOrEmpty(json)) throw new ArgumentException("OPENJSON needs a JSON document.", nameof(json));
        if (columns is null || columns.Length == 0) throw new ArgumentException("OPENJSON WITH needs at least one column.", nameof(columns));
        var props = typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        var select = new List<string>(columns.Length);
        var with = new List<string>(columns.Length);
        foreach (var column in columns)
        {
            var name = SqlIdent.Require(column.Name);
            if (!SqlType.IsMatch(column.SqlType.Trim()))
                throw new ArgumentException($"SQL type '{column.SqlType}' is not allowed in OPENJSON WITH.", nameof(columns));
            if (!JsonPath.IsMatch(column.Path))
                throw new ArgumentException($"JSON path '{column.Path}' is not allowed.", nameof(columns));
            var prop = Array.Find(props, p =>
                string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.GetCustomAttribute<ColumnAttribute>()?.Name, name, StringComparison.OrdinalIgnoreCase));
            var alias = prop?.Name ?? name;
            select.Add($"{SqlIdent.Quote(name)} AS {SqlIdent.Quote(alias)}");
            with.Add($"{SqlIdent.Quote(name)} {column.SqlType.Trim()} '{column.Path.Replace("'", "''", StringComparison.Ordinal)}'");
        }
        var sql = $"SELECT {string.Join(", ", select)} FROM OPENJSON({{0}}) WITH ({string.Join(", ", with)})";
        return database.SqlQueryRaw<T>(sql, json);
    }

    /// <summary>OPENJSON of a JSON array of scalars, projected as bigint.</summary>
    public static IQueryable<long> OpenJsonBigInts(this DatabaseFacade database, string json)
    {
        if (string.IsNullOrEmpty(json)) throw new ArgumentException("OPENJSON needs a JSON document.", nameof(json));
        return database.SqlQueryRaw<long>("SELECT CONVERT(bigint, [value]) AS [Value] FROM OPENJSON({0})", json);
    }

    /// <summary>OPENJSON of a JSON array of scalars, projected as nvarchar(max).</summary>
    public static IQueryable<string> OpenJsonStrings(this DatabaseFacade database, string json)
    {
        if (string.IsNullOrEmpty(json)) throw new ArgumentException("OPENJSON needs a JSON document.", nameof(json));
        return database.SqlQueryRaw<string>("SELECT CONVERT(nvarchar(max), [value]) AS [Value] FROM OPENJSON({0})", json);
    }
}