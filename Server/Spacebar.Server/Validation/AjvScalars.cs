// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Spacebar.Server;

internal static class AjvScalars
{
    internal static JsonNode? Coerce(JsonElement types, JsonNode? value)
    {
        var kind = value?.GetValueKind() ?? JsonValueKind.Null;
        if (kind is JsonValueKind.Object or JsonValueKind.Array) return value;
        string? actual = kind switch { JsonValueKind.String => "string", JsonValueKind.Number => "number",
            JsonValueKind.Null => "null", _ => "boolean" };
        var text = kind == JsonValueKind.String ? value!.GetValue<string>() : null;
        double number = kind == JsonValueKind.Number ? double.Parse(value!.ToJsonString(), CultureInfo.InvariantCulture) : 0;
        bool Matches(string type) => type == actual || type == "integer" && kind == JsonValueKind.Number && double.IsInteger(number);
        if (types.ValueKind == JsonValueKind.String)
        {
            var type = types.GetString()!;
            return Matches(type) ? value : ConvertTo(type, out var converted) ? converted : value;
        }
        foreach (var type in types.EnumerateArray()) if (Matches(type.GetString()!)) return value;
        foreach (var type in types.EnumerateArray()) if (ConvertTo(type.GetString()!, out var converted)) return converted;
        return value;

        bool ConvertTo(string type, out JsonNode? result)
        {
            result = null;
            switch (type)
            {
                case "string":
                    result = JsonValue.Create(kind switch { JsonValueKind.True => "true", JsonValueKind.False => "false",
                        JsonValueKind.Null => "", _ => CanonicalDecimal(number.ToString("R", CultureInfo.InvariantCulture)) });
                    return true;
                case "integer": case "number":
                    double n = kind == JsonValueKind.True ? 1 : kind == JsonValueKind.Number ? number : 0;
                    if (text != null && (text.Length == 0 || !ParseNumber(text, out n))) return false;
                    if (type == "integer" && !double.IsInteger(n)) return false;
                    result = JsonNode.Parse(CanonicalDecimal(n.ToString("R", CultureInfo.InvariantCulture)));
                    return true;
                case "boolean":
                    if (text == "true" || kind == JsonValueKind.Number && number == 1) result = JsonValue.Create(true);
                    else if (text == "false" || kind == JsonValueKind.Null || kind == JsonValueKind.Number && number == 0) result = JsonValue.Create(false);
                    else return false;
                    return true;
                case "null": return text == "" || kind == JsonValueKind.False || kind == JsonValueKind.Number && number == 0;
                default: return false;
            }
        }
    }

    private static bool ParseNumber(string text, out double result)
    {
        var s = text.Trim();
        result = 0;
        if (s.Length == 0) return true;
        if (s.Length > 2 && s[0] == '0' && char.ToLowerInvariant(s[1]) is 'x' or 'b' or 'o')
        {
            int radix = char.ToLowerInvariant(s[1]) switch { 'x' => 16, 'b' => 2, _ => 8 };
            foreach (char c in s.AsSpan(2))
            {
                int digit = char.IsAsciiDigit(c) ? c - '0' : char.ToLowerInvariant(c) - 'a' + 10;
                if (!char.IsAsciiHexDigit(c) || digit >= radix) return false;
                result = result * radix + digit;
            }
            return double.IsFinite(result);
        }
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out result) && double.IsFinite(result);
    }

    // JSONbig returns BigNumber for numeric lexemes longer than 15 characters. Preserve
    // all their digits (in particular snowflakes); both JS Number and BigNumber use these
    // exponent thresholds when converting to a string.
    internal static string CanonicalDecimal(string raw)
    {
        bool negative = raw[0] == '-';
        var s = raw.AsSpan(negative ? 1 : 0);
        int e = s.IndexOfAny('e', 'E');
        int exponent = 0;
        if (e >= 0)
        {
            if (!int.TryParse(s[(e+1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent) || exponent < -10_000_000) return "0";
            s = s[..e];
        }
        int point = s.IndexOf('.');
        if (point < 0) point = s.Length;
        var digits = s.ToString().Replace(".", "");
        var trimmed = digits.TrimStart('0');
        if (trimmed.Length == 0) return "0";
        point += exponent - (digits.Length - trimmed.Length);
        digits = trimmed.TrimEnd('0');
        string result;
        if (point <= -6 || point > 21)
            result = (digits.Length == 1 ? digits : digits.Insert(1, ".")) + "e" + (point > 0 ? "+" : "") + (point - 1).ToString(CultureInfo.InvariantCulture);
        else if (point <= 0) result = "0." + new string('0', -point) + digits;
        else if (point >= digits.Length) result = digits.PadRight(point, '0');
        else result = digits.Insert(point, ".");
        return negative ? "-" + result : result;
    }
}
