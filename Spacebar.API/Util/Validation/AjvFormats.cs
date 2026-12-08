// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Json.Schema;

namespace Spacebar.Server;

internal static partial class AjvFormats
{
    // These are the four formats reachable from the pinned request schemas. Do not use
    // MailAddress here: it accepts display names and single-label domains unlike Ajv.
    internal static FormatRegistry Registry()
    {
        var registry = new FormatRegistry();
        registry.Register(StringFormat("email", text => Email().IsMatch(text)));
        registry.Register(StringFormat("byte", text => Base64().IsMatch(text)));
        registry.Register(StringFormat("date-time", IsDateTime));
        registry.Register(new PredicateFormat("float", _ => true));
        return registry;
    }

    private static PredicateFormat StringFormat(string name, Func<string, bool> test) =>
        new(name, e => e.ValueKind != JsonValueKind.String || test(e.GetString()!));

    [GeneratedRegex(@"\A[A-Za-z0-9!#$%&'*+/=?^_`{|}~-]+(?:\.[A-Za-z0-9!#$%&'*+/=?^_`{|}~-]+)*@(?:[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?\.)+[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?\z", RegexOptions.NonBacktracking)]
    private static partial Regex Email();

    [GeneratedRegex(@"^(?:[A-Za-z0-9+/]{4})*(?:[A-Za-z0-9+/]{2}==|[A-Za-z0-9+/]{3}=)?$", RegexOptions.Multiline | RegexOptions.NonBacktracking)]
    private static partial Regex Base64();

    [GeneratedRegex(@"\A(?<y>[0-9]{4})-(?<m>[0-9]{2})-(?<d>[0-9]{2})[Tt\s](?<h>[0-9]{2}):(?<min>[0-9]{2}):(?<s>[0-9]{2})(?:\.[0-9]+)?(?:[Zz]|(?<sign>[+-])(?<zh>[0-9]{2})(?::?(?<zm>[0-9]{2}))?)\z", RegexOptions.NonBacktracking)]
    private static partial Regex Timestamp();

    private static bool IsDateTime(string text)
    {
        var match = Timestamp().Match(text);
        if (!match.Success) return false;
        int N(string group) => match.Groups[group].Success ? int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) : 0;
        int y = N("y"), m = N("m"), d = N("d"), h = N("h"), min = N("min"), s = N("s");
        if (m is < 1 or > 12 || d < 1 || d > DateTime.DaysInMonth(y == 0 ? 400 : y, m) || N("zh") > 23 || N("zm") > 59) return false;
        if (h <= 23 && min <= 59 && s < 60) return true;
        int sign = match.Groups["sign"].Value == "-" ? -1 : 1;
        int utcMin = min - sign * N("zm"), utcHour = h - sign * N("zh") - (utcMin < 0 ? 1 : 0);
        return s == 60 && utcHour is 23 or -1 && utcMin is 59 or -1;
    }
}
