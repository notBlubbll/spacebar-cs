// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss e9d908f3 src/util/util/IdentityModeration.ts (assertIdentityNameAllowed).
// The native instance automod settings bag is the same one AdminAutomod reads: slur switches,
// allow list and the identity blocked-term list, plus the default English term list upstream ships.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    // IdentityModeration.ts defaultIdentityBlockedTerms.
    private static readonly string[] DefaultIdentityBlockedTerms =
        ["nigger", "nigga", "faggot", "fag", "kike", "chink", "spic", "wetback", "tranny"];

    private static string StripFormatCharacters(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
            if (Rune.GetUnicodeCategory(rune) != UnicodeCategory.Format) builder.Append(rune.ToString());
        return builder.ToString();
    }

    // IdentityModeration.ts normalizeIdentityName: NFKC, lower case, drop format characters,
    // then fold the leetspeak substitutions.
    private static string NormalizeIdentityName(string value)
    {
        var normalized = StripFormatCharacters(value.Normalize(NormalizationForm.FormKC).ToLowerInvariant());
        var builder = new StringBuilder(normalized.Length);
        foreach (var character in normalized)
            builder.Append(character switch
            {
                '0' => 'o', '1' => 'i', '3' => 'e', '4' => 'a', '5' => 's', '7' => 't', '@' => 'a', '$' => 's',
                _ => character
            });
        return builder.ToString();
    }

    // IdentityModeration.ts identityBlockedTerm: both the plain folded value and the substituted
    // variant are matched against each term, with any run of punctuation/space allowed between
    // letters and non-letter boundaries at the ends.
    private static string? IdentityBlockedTerm(string value, IReadOnlyList<string> terms)
    {
        var variants = new[]
        {
            StripFormatCharacters(value.Normalize(NormalizationForm.FormKC).ToLowerInvariant()),
            NormalizeIdentityName(value)
        };
        foreach (var term in terms.Take(256))
        {
            var normalized = NormalizeIdentityName(term.Trim());
            if (normalized.Length == 0 || normalized.Length > 64 || !normalized.All(char.IsLetterOrDigit)) continue;
            var pattern = string.Join("[\\p{P}\\p{Z}\\s]*", normalized.Select(c => Regex.Escape(c.ToString())));
            var matcher = new Regex($"(?:^|[^\\p{{L}}]){pattern}(?:$|[^\\p{{L}}])", RegexOptions.CultureInvariant);
            if (variants.Any(matcher.IsMatch)) return term;
        }
        return null;
    }

    private static string[] StringArray(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
            : [];

    // Reads the instance automod settings bag (AdminAutomod's storage) for the identity policy.
    private static async Task<(bool Slurs, bool SoftA, string[] Allow, string[] Terms)> IdentityPolicy(
        SqlConnection db, SqlTransaction? tx, CancellationToken ct)
    {
        bool slurs = true, softA = false;
        string[] allow = [], terms = DefaultIdentityBlockedTerms;
        await using var cmd = AccountSql.Command(db, "SELECT settings FROM dbo.instance_automod_config WHERE id=1;", tx);
        if (await cmd.ExecuteScalarAsync(ct) is not string json || json.Length == 0) return (slurs, softA, allow, terms);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.TryGetProperty("slurs", out var slurNode) && slurNode.ValueKind == JsonValueKind.Object)
            {
                if (slurNode.TryGetProperty("enabled", out var enabled) && enabled.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    slurs = enabled.GetBoolean();
                if (slurNode.TryGetProperty("includeSoftA", out var include) && include.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    softA = include.GetBoolean();
            }
            if (root.TryGetProperty("allowList", out var allowNode)) allow = StringArray(allowNode);
            if (root.TryGetProperty("IdentityBlockedTerms", out var termNode) || root.TryGetProperty("identityBlockedTerms", out termNode))
            {
                var configured = StringArray(termNode);
                if (configured.Length > 0) terms = configured;
            }
        }
        catch (JsonException) { }
        return (slurs, softA, allow, terms);
    }

    // IdentityModeration.ts assertIdentityNameAllowed: the slur matcher first, then the name
    // blocklist. The field error is the upstream NAME_NOT_ALLOWED shape.
    private static async Task AssertIdentityNameAllowed(SqlConnection db, SqlTransaction? tx, string? value, string field, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(value)) return;
        var policy = await IdentityPolicy(db, tx, ct);
        if ((policy.Slurs && InstanceAutomod.MatchesSlur(value, policy.Allow, policy.SoftA))
            || IdentityBlockedTerm(value, policy.Terms) is not null)
            throw Field(field, "NAME_NOT_ALLOWED", "Choose a different name. This name is not allowed on this instance.");
    }
}
