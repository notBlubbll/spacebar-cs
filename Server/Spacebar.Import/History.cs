using System.Text.RegularExpressions;

namespace Spacebar.Import;

internal static class History
{
    private static string Resource(string name)
    {
        using var stream = typeof(History).Assembly.GetManifestResourceStream("Spacebar.Import." + name) ?? throw new InvalidOperationException(name);
        using var reader = new StreamReader(stream); return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    private static readonly string[] Pinned = Resource("PinnedHistory.tsv").TrimEnd().Split('\n');
    private const int March = 47, April = 52;

    private static int Detect(Scratch scratch)
    {
        var rows = scratch.Query("SELECT timestamp::text || chr(9) || name FROM public.migrations ORDER BY timestamp, name COLLATE \"C\";").ToArray();
        var expected = Pinned.Take(rows.Length).Order(StringComparer.Ordinal).ToArray();
        if (!rows.Order(StringComparer.Ordinal).SequenceEqual(expected, StringComparer.Ordinal))
            Scratch.SameNames("migration ledger (duplicates, unknown migrations or missing entries are unsupported)", expected, rows);
        if (rows.Length != March && rows.Length != April && rows.Length != Pinned.Length)
            throw new InvalidDataException($"Unrecognized migration ledger ({rows.Length} rows, last: {rows.LastOrDefault()}). Expected March ({March}), April ({April}), or fb69198a ({Pinned.Length}).");
        return rows.Length;
    }

    internal static void Prepare(Scratch scratch, bool allowLegacy)
    {
        int count = Detect(scratch);
        Catalog.Verify(scratch, count == March ? "march" : count == April ? "april" : "current");
        if (count == Pinned.Length) { Console.WriteLine($"Pinned fb69198a ledger: {count} migrations."); return; }
        string version = count == March ? "March f5ecdd7f" : "April 07bdc337";
        Console.WriteLine($"{version} ledger: {count} migrations; {Pinned.Length - count} pending.");
        if (!allowLegacy) throw new InvalidDataException("Legacy input requires --upgrade-legacy to run the pinned upstream migrations on a disposable copy. See README.md for rejected conversions.");

        string sql = Resource("Legacy.sql");
        string first = Pinned[count].Split('\t')[1];
        int start = sql.IndexOf("-- migration " + first + "\n", StringComparison.Ordinal);
        if (start < 0) throw new InvalidDataException("Missing pinned migration: " + first);
        sql = sql[start..];
        CheckConversions(scratch, sql, count == March);
        var before = Counts(scratch);
        scratch.Query("BEGIN;\n" + sql + "\nCOMMIT;").Count();
        if (Detect(scratch) != Pinned.Length) throw new InvalidDataException("Incomplete upgraded ledger.");
        Catalog.Verify(scratch, "current");
        var after = Counts(scratch);
        foreach (var (table, rows) in before)
        {
            long expected = table == "migrations" ? rows + Pinned.Length - count : rows;
            if (!after.TryGetValue(table, out long now) || now != expected)
                throw new InvalidDataException($"Upstream upgrade changed row count for {table}: expected {expected}, got {now}.");
        }
        Console.WriteLine($"Scratch upgrade completed; checked original row counts for {before.Count} tables.");
    }

    private static Dictionary<string, long> Counts(Scratch scratch)
    {
        var tables = scratch.Query("SELECT tablename FROM pg_catalog.pg_tables WHERE schemaname='public'").ToArray();
        string query = string.Join(" UNION ALL ", tables.Select(t => $"SELECT '{Column.Identifier(t)}', count(*) FROM public.\"{t}\""));
        return scratch.Query(query + ";").Select(s => s.Split('|')).ToDictionary(p => p[0], p => long.Parse(p[1]));
    }

    private static void CheckConversions(Scratch scratch, string sql, bool march)
    {
        var checks = new List<string>();
        void Check(string table, string col, string reason, string predicate)
        {
            checks.Add($"SELECT '{table}.{col}: {reason}', count(*) FROM public.\"{table}\" WHERE {predicate} HAVING count(*) > 0");
        }
        foreach (var name in new[] { "url", "proxy_url" }) Check("attachments", name, "would be dropped", name + " IS NOT NULL");
        Check("security_settings", "allowed_algorithms", "upstream drops and recreates the column", "true");
        Check("read_states", "last_message_id", "upstream would replace the stored value with NULL", "last_message_id IN ('null','undefined') OR last_message_id ~ 'fake'");

        // These matches are against our embedded, pinned SQL, never archive text. Include helper-generated casts.
        var cast = new Regex("ALTER TABLE \"?(\\w+)\"? ALTER COLUMN \"?(\\w+)\"? TYPE (int[248]|jsonb|varchar)(\\[\\])? USING", RegexOptions.IgnoreCase);
        foreach (var spec in cast.Matches(sql).Select(m => (table: m.Groups[1].Value, col: m.Groups[2].Value, type: m.Groups[3].Value, array: m.Groups[4].Success)).Distinct())
        {
            var (table, col, type, array) = spec;
            if (march && (table, col) == ("embed_cache", "embeds")) continue; // The pending April migration introduces it as NULL.
            string c = "\"" + col + "\"::text";
            if (array)
            {
                // Upstream strips quotes/brackets globally before splitting CSV. Require that this has the same elements as the source.
                string normalized = $"string_to_array(translate({c}, '\"[]', ''), ',')";
                string mismatch = $"CASE WHEN {c} IS JSON ARRAY THEN ARRAY(SELECT jsonb_array_elements_text(({c})::jsonb)) IS DISTINCT FROM {normalized} ELSE {c} ~ '[\"\\[\\]]' END";
                Check(table, col, "quoted/bracketed array would lose or change elements", $"{c} IS NOT NULL AND ({mismatch})");
                if (type.StartsWith("int")) Check(table, col, $"array element is not a canonical in-range {type}", $"EXISTS (SELECT 1 FROM unnest({normalized}) x WHERE x !~ '^(0|-?[1-9][0-9]*)$' OR NOT pg_input_is_valid(x,'{type}'))");
            }
            else if (type == "jsonb") Check(table, col, "unrepresentable jsonb or duplicate object keys", $"{c} IS NOT NULL AND (NOT ({c} IS JSON WITH UNIQUE KEYS) OR NOT pg_input_is_valid({c},'jsonb'))");
            else if (type.StartsWith("int")) Check(table, col, $"identifier is not a canonical in-range {type}", $"{c} !~ '^(0|-?[1-9][0-9]*)$' OR NOT pg_input_is_valid({c},'{type}')");
        }
        var failures = scratch.Query(string.Join(" UNION ALL\n", checks) + ";").ToArray();
        if (failures.Length != 0) throw new InvalidDataException("Lossy legacy upgrade refused (field: reason | affected rows):\n" + string.Join('\n', failures));
        Console.WriteLine("Legacy preflight passed: numeric identifiers retain their spelling, JSON has unique keys, and array splitting preserves elements. JSONB normalizes lexical JSON formatting.");
    }
}
