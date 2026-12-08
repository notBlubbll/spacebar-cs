using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Spacebar.Import;

internal sealed record Column(string Name, string Type, bool Nullable, int Key)
{
    internal static string Identifier(string name) => Regex.IsMatch(name, @"\A[A-Za-z_][A-Za-z0-9_]*\z") ? name : throw new InvalidDataException("Unsupported identifier: " + name);
    internal string Pg => '"' + Identifier(Name) + '"';
    internal string Target(string table) => table == "sticker_packs" && Name == "coverStickerId" ? "cover_sticker_fk_id" : Regex.Replace(Name, "(?<!^)([A-Z])", "_$1").ToLowerInvariant();
    internal string SqlType => Type switch
    {
        "int2" => "smallint",
        "int4" => "int",
        "int8" => "bigint",
        "bool" => "bit",
        "float8" => "float",
        "timestamp" or "timestamptz" => "datetime2",
        "bytea" => "varbinary",
        "text" or "varchar" or "jsonb" or "_int2" or "_int4" or "_int8" or "_varchar" or "_text" => "nvarchar",
        _ => throw new InvalidDataException($"Unsupported PostgreSQL type {Name}: {Type}.")
    };
    internal Type ClrType => SqlType switch
    {
        "smallint" => typeof(short),
        "int" => typeof(int),
        "bigint" => typeof(long),
        "bit" => typeof(bool),
        "float" => typeof(double),
        "datetime2" => typeof(DateTime),
        "varbinary" => typeof(byte[]),
        _ => typeof(string)
    };

    internal string Projection => Type.StartsWith('_') ? $"array_to_json({Pg})::text" : $"{Pg}::text";
    internal object ConvertField(string? s)
    {
        if (s == null) return DBNull.Value;
        var culture = CultureInfo.InvariantCulture;
        return Type switch
        {
            "int2" => short.Parse(s, culture),
            "int4" => int.Parse(s, culture),
            "int8" => long.Parse(s, culture),
            "bool" => bool.Parse(s),
            "float8" => double.TryParse(s, NumberStyles.Float, culture, out var d) && double.IsFinite(d) ? d : throw new FormatException("Non-finite float."),
            "timestamp" or "timestamptz" => DateTime.ParseExact(Type == "timestamptz" && s.EndsWith("+00", StringComparison.Ordinal) ? s[..^3] : s,
                ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFF"], culture, DateTimeStyles.None),
            "bytea" => s.StartsWith(@"\x", StringComparison.Ordinal) ? Convert.FromHexString(s[2..]) : throw new FormatException("Expected hexadecimal bytea."),
            _ => s
        };
    }
}

internal sealed class Transfer(Scratch scratch, SqlConnection db, SqlTransaction tx)
{
    private SqlCommand Command(string sql) => new(sql, db, tx) { CommandTimeout = 0 };
    private void Exec(string sql) { using var cmd = Command(sql); cmd.ExecuteNonQuery(); }
    private List<string> Names(string sql)
    {
        using var cmd = Command(sql); using var r = cmd.ExecuteReader(); var names = new List<string>();
        while (r.Read()) names.Add(r.GetString(0)); return names;
    }

    private Dictionary<string, Column[]> Schema()
    {
        const string query = """
            SELECT r.relname, a.attname, t.typname, NOT a.attnotnull, COALESCE(array_position(i.indkey::smallint[], a.attnum)+1, 0)
            FROM pg_catalog.pg_class r JOIN pg_namespace n ON n.oid=r.relnamespace
            JOIN pg_attribute a ON a.attrelid=r.oid AND a.attnum>0 AND NOT a.attisdropped
            JOIN pg_type t ON t.oid=a.atttypid LEFT JOIN pg_index i ON i.indrelid=r.oid AND i.indisprimary
            WHERE n.nspname='public' AND r.relkind='r' ORDER BY r.relname, a.attnum;
            """;
        var schema = scratch.Query(query).Select(s => s.Split('|')).GroupBy(p => Column.Identifier(p[0])).ToDictionary(
            g => g.Key, g => g.Select(p => new Column(Column.Identifier(p[1]), p[2], p[3] == "t", int.Parse(p[4]))).ToArray());
        var tables = Names("SELECT t.name FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id WHERE s.name=N'dbo' AND t.name<>N'spacebar_schema_migrations'");
        Scratch.SameNames("pinned dbo tables", tables, schema.Keys);
        foreach (var (table, columns) in schema)
        {
            using var cmd = Command("""
                SELECT c.name, ty.name, c.is_nullable, COALESCE(ic.key_ordinal,0), c.max_length, c.scale
                FROM sys.columns c JOIN sys.types ty ON ty.user_type_id=c.user_type_id
                LEFT JOIN sys.indexes i ON i.object_id=c.object_id AND i.is_primary_key=1
                LEFT JOIN sys.index_columns ic ON ic.object_id=c.object_id AND ic.index_id=i.index_id AND ic.column_id=c.column_id
                WHERE c.object_id=OBJECT_ID(@table,'U')
                """);
            cmd.Parameters.Add("@table", SqlDbType.NVarChar, 256).Value = "dbo." + table;
            using var r = cmd.ExecuteReader(); var names = new List<string>();
            while (r.Read())
            {
                string name = r.GetString(0); names.Add(name);
                var col = columns.SingleOrDefault(c => c.Target(table) == name) ?? throw new InvalidDataException($"Missing source column for dbo.{table}.{name}.");
                string targetType = r.GetString(1);
                if (col.SqlType != targetType || col.Nullable != r.GetBoolean(2) || col.Key != Convert.ToInt32(r.GetValue(3)) ||
                    (targetType == "datetime2" && r.GetByte(5) != 6) || (col.Type.StartsWith('_') || col.Type == "jsonb" || col.Type == "bytea") && r.GetInt16(4) != -1)
                    throw new InvalidDataException($"Schema mismatch for public.{table}.{col.Name} ({col.Type}, nullable={col.Nullable}, PK position={col.Key}) -> dbo.{table}.{name} ({targetType}).");
            }
            Scratch.SameNames($"columns of {table}", names, columns.Select(c => c.Target(table)));
            if (!columns.Any(c => c.Key > 0)) throw new InvalidDataException("No verifiable primary key: " + table);
        }
        return schema;
    }

    internal void Run()
    {
        var schema = Schema();
        // This database was just created by this process. Only the native baseline's source-ledger seed is replaced.
        foreach (string table in schema.Keys.Where(t => t != "migrations"))
        {
            using var count = Command($"SELECT COUNT_BIG(*) FROM dbo.[{table}]");
            if ((long)count.ExecuteScalar()! != 0) throw new InvalidDataException("Target not empty: " + table);
        }
        Exec("DELETE FROM dbo.migrations;");
        var fks = Names("SELECT QUOTENAME(OBJECT_SCHEMA_NAME(parent_object_id))+'.'+QUOTENAME(OBJECT_NAME(parent_object_id))+'|'+QUOTENAME(name) FROM sys.foreign_keys");
        foreach (string fk in fks) { var p = fk.Split('|'); Exec($"ALTER TABLE {p[0]} NOCHECK CONSTRAINT {p[1]}"); }

        foreach (var (table, cols) in schema) Load(table, cols);
        foreach (string fk in fks) { var p = fk.Split('|'); Exec($"ALTER TABLE {p[0]} WITH CHECK CHECK CONSTRAINT {p[1]}"); }
        Exec("IF EXISTS (SELECT 1 FROM sys.foreign_keys WHERE is_disabled=1 OR is_not_trusted=1) OR EXISTS (SELECT 1 FROM sys.check_constraints WHERE is_disabled=1 OR is_not_trusted=1) THROW 51000,'Unverified constraints after load',1;");
        SetSequences();
        long total = 0;
        foreach (var (table, cols) in schema)
        {
            long rows = Verify(table, cols); total += rows; Console.WriteLine($"Verified dbo.{table}: {rows:N0} rows, {cols.Length} columns.");
        }
        Console.WriteLine($"Verified {total:N0} rows in {schema.Count} tables and rechecked {fks.Count} foreign keys.");
    }

    private IEnumerable<object[]> Rows(string table, Column[] cols, bool ordered)
    {
        var keys = cols.Where(c => c.Key > 0).OrderBy(c => c.Key);
        string order = ordered ? " ORDER BY " + string.Join(",", keys.Select(c => c.SqlType == "nvarchar" ? $"convert_to({c.Pg},'UTF8')" : c.Pg)) : "";
        string sql = $"SELECT json_build_array({string.Join(",", cols.Select(c => c.Projection))})::text FROM public.\"{table}\"{order};";
        long row = 0;
        foreach (string line in scratch.Query(sql))
        {
            row++; using var record = JsonDocument.Parse(line);
            var result = new object[cols.Length];
            for (int i = 0; i < cols.Length; i++)
            {
                try { result[i] = cols[i].ConvertField(record.RootElement[i].GetString()); }
                catch (Exception e) when (e is FormatException or OverflowException)
                {
                    throw new InvalidDataException($"{table}.{cols[i].Name}, source row {row}: {cols[i].Type} is outside its SQL Server representation.");
                }
            }
            yield return result;
        }
    }

    private void Load(string table, Column[] cols)
    {
        foreach (var c in cols.Where(c => c.Type.StartsWith('_')))
        {
            // JSON arrays have no PostgreSQL lower bound. Do not silently discard nonstandard bounds or rank.
            string bad = scratch.Query($"SELECT count(*) FROM public.\"{table}\" WHERE array_ndims({c.Pg})<>1 OR array_lower({c.Pg},1)<>1;").Single();
            if (bad != "0") throw new InvalidDataException($"{table}.{c.Name}: {bad} non-one-based or multidimensional arrays.");
        }
        using var data = new DataTable(); using var bulk = new SqlBulkCopy(db, SqlBulkCopyOptions.KeepNulls | SqlBulkCopyOptions.CheckConstraints, tx)
        {
            DestinationTableName = $"dbo.[{table}]",
            BulkCopyTimeout = 0
        };
        foreach (var c in cols) { string name = c.Target(table); data.Columns.Add(name, c.ClrType); bulk.ColumnMappings.Add(name, name); }
        long written = 0;
        void Flush()
        {
            if (data.Rows.Count == 0) return;
            try { bulk.WriteToServer(data); }
            catch (Exception e) { throw new InvalidDataException($"dbo.{table}, rows {written + 1}–{written + data.Rows.Count}: {e.Message}", e); }
            written += data.Rows.Count; data.Clear();
        }
        foreach (var row in Rows(table, cols, false)) { data.Rows.Add(row); if (data.Rows.Count >= 512) Flush(); }
        Flush();
    }

    private long Verify(string table, Column[] cols)
    {
        string select = string.Join(",", cols.Select(c => "[" + c.Target(table) + "]"));
        string order = string.Join(",", cols.Where(c => c.Key > 0).OrderBy(c => c.Key).Select(c => c.SqlType == "nvarchar"
            ? $"CONVERT(varbinary(max), CONVERT(varchar(max), [{c.Target(table)}] COLLATE Latin1_General_100_BIN2_UTF8))" : "[" + c.Target(table) + "]"));
        using var cmd = Command($"SELECT {select} FROM dbo.[{table}] ORDER BY {order}"); using var reader = cmd.ExecuteReader();
        long rows = 0;
        foreach (var expected in Rows(table, cols, true))
        {
            rows++;
            if (!reader.Read()) throw new InvalidDataException($"dbo.{table}: missing row {rows}.");
            for (int i = 0; i < cols.Length; i++)
            {
                object actual = reader.GetValue(i);
                bool same = expected[i] switch
                {
                    byte[] bytes => actual is byte[] other && bytes.AsSpan().SequenceEqual(other),
                    double number => actual is double other && BitConverter.DoubleToInt64Bits(number) == BitConverter.DoubleToInt64Bits(other),
                    _ => expected[i].Equals(actual)
                };
                if (!same) throw new InvalidDataException($"dbo.{table}.{cols[i].Target(table)} mismatch at primary-key ordered row {rows}; no output will be published.");
            }
        }
        if (reader.Read()) throw new InvalidDataException($"dbo.{table}: unexpected extra row {rows + 1}.");
        return rows;
    }

    private void SetSequences()
    {
        var info = scratch.Query("SELECT sequencename, increment_by, cycle, min_value, start_value, max_value, cache_size FROM pg_sequences WHERE schemaname='public';").Select(s => s.Split('|')).ToArray();
        Scratch.SameNames("sequences", Names("SELECT name FROM sys.sequences WHERE schema_id=SCHEMA_ID('dbo')"), info.Select(s => s[0]));
        foreach (var spec in info)
        {
            string seq = Column.Identifier(spec[0]);
            string max = seq == "categories_id_seq" ? "32767" : "2147483647";
            if (spec[1] != "1" || spec[2] != "f" || spec[3] != "1" || spec[4] != "1" || spec[5] != max || spec[6] != "1")
                throw new InvalidDataException($"Customized sequence {seq} (increment, cycle, minimum, start, maximum or cache).");
            string next = scratch.Query($"SELECT last_value::numeric + CASE WHEN is_called THEN 1 ELSE 0 END FROM public.\"{seq}\";").Single();
            if (!long.TryParse(next, CultureInfo.InvariantCulture, out long value)) throw new InvalidDataException($"Sequence {seq} exhausted.");
            try { Exec($"ALTER SEQUENCE dbo.[{seq}] RESTART WITH {value.ToString(CultureInfo.InvariantCulture)}"); }
            catch (SqlException e) { throw new InvalidDataException($"Next value {next} of {seq} cannot be represented: {e.Message}", e); }
        }
    }
}
