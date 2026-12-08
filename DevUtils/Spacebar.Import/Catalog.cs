namespace Spacebar.Import;

internal static class Catalog
{
    // Include the exact underlying PG type (e.g. _int8 vs _varchar), typmod, nullability, ordered PK
    // and default; checking only the mapped SQL type would allow unrelated PG shapes to look alike.
    internal const string Query = """
        SELECT r.relname||'.'||a.attname,t.typname,a.atttypmod,a.attnotnull,
               COALESCE(array_position(i.indkey::smallint[],a.attnum)+1,0),
               COALESCE(pg_get_expr(d.adbin,d.adrelid),'')
        FROM pg_class r JOIN pg_namespace n ON n.oid=r.relnamespace
        JOIN pg_attribute a ON a.attrelid=r.oid AND a.attnum>0 AND NOT a.attisdropped
        JOIN pg_type t ON t.oid=a.atttypid LEFT JOIN pg_index i ON i.indrelid=r.oid AND i.indisprimary
        LEFT JOIN pg_attrdef d ON d.adrelid=a.attrelid AND d.adnum=a.attnum
        WHERE n.nspname='public' AND r.relkind='r' ORDER BY r.relname COLLATE "C", a.attname COLLATE "C";
        """;

    internal static void Verify(Scratch scratch, string version)
    {
        using var stream = typeof(Catalog).Assembly.GetManifestResourceStream("Spacebar.Import." + version + ".catalog") ?? throw new InvalidDataException("Missing reference catalog: " + version);
        using var reader = new StreamReader(stream);
        var expected = reader.ReadToEnd().ReplaceLineEndings("\n").TrimEnd().Split('\n');
        Scratch.SameNames(version + " PostgreSQL columns (table.column|type|typmod|not-null|PK ordinal|default)", expected, scratch.Query(Query).ToArray());
    }
}
