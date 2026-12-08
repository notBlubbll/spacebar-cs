// SPDX-License-Identifier: AGPL-3.0-or-later
// Bracket-quoting for identifiers that are interpolated into SQL (table hints, OPENJSON WITH,
// INSERT/UPDATE builders, CTE names). Values never go through here; they stay parameters.
using System.Text.RegularExpressions;

namespace Spacebar.Server;

public static class SqlIdent
{
    private static readonly Regex Name = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HashSet<string> Hints = new(StringComparer.OrdinalIgnoreCase)
    {
        "UPDLOCK", "HOLDLOCK", "ROWLOCK", "PAGLOCK", "TABLOCK", "TABLOCKX", "XLOCK",
        "NOLOCK", "READPAST", "NOWAIT", "READCOMMITTED", "READCOMMITTEDLOCK",
        "REPEATABLEREAD", "SERIALIZABLE",
    };

    /// <summary>Accepts a single unquoted SQL identifier. Rejects dots, spaces, and quoting — pass schema and name separately.</summary>
    public static string Require(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 128 || !Name.IsMatch(name))
            throw new ArgumentException($"Not a SQL identifier: '{name}'.", nameof(name));
        return name;
    }

    public static string Quote(string name) => "[" + Require(name).Replace("]", "]]", StringComparison.Ordinal) + "]";

    public static string Quote(string? schema, string name)
        => string.IsNullOrEmpty(schema) ? Quote(name) : Quote(schema) + "." + Quote(name);

    /// <summary>Whitelisted table-hint list, uppercased, de-duplicated, safe to embed after WITH.</summary>
    public static string HintList(params string[] hints)
    {
        if (hints is null || hints.Length == 0)
            throw new ArgumentException("At least one table hint is required.", nameof(hints));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parts = new List<string>(hints.Length);
        foreach (var hint in hints)
        {
            if (string.IsNullOrWhiteSpace(hint) || !Hints.Contains(hint))
                throw new ArgumentException($"Table hint '{hint}' is not allowed.", nameof(hints));
            if (seen.Add(hint)) parts.Add(hint.ToUpperInvariant());
        }
        return string.Join(", ", parts);
    }
}