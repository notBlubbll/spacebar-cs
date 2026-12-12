// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Text.RegularExpressions;

namespace Spacebar.Server;

/// <summary>
/// Snowflake layout from pages/reference.mdx#snowflake-format: a 42-bit millisecond
/// timestamp since 2015-01-01T00:00:00Z, a 5-bit worker id, a 5-bit process id and a
/// 12-bit increment.
/// </summary>
internal static class DiscordSnowflake
{
    /// <summary>The Discord epoch, 1420070400000 ms (2015-01-01T00:00:00Z).</summary>
    internal const long Epoch = 1420070400000L;

    internal const int TimestampBits = 42, WorkerBits = 5, ProcessBits = 5, IncrementBits = 12;
    internal const long WorkerMask = 0x3E0000, ProcessMask = 0x1F000, IncrementMask = 0xFFF;

    /// <summary>(snowflake &gt;&gt; 22) + 1420070400000.</summary>
    internal static long TimestampMilliseconds(long snowflake) => (snowflake >> 22) + Epoch;

    internal static DateTimeOffset CreatedAt(long snowflake) =>
        DateTimeOffset.FromUnixTimeMilliseconds(TimestampMilliseconds(snowflake));

    /// <summary>(snowflake &amp; 0x3E0000) &gt;&gt; 17.</summary>
    internal static int WorkerId(long snowflake) => (int)((snowflake & WorkerMask) >> 17);

    /// <summary>(snowflake &amp; 0x1F000) &gt;&gt; 12.</summary>
    internal static int ProcessId(long snowflake) => (int)((snowflake & ProcessMask) >> 12);

    /// <summary>snowflake &amp; 0xFFF.</summary>
    internal static int Increment(long snowflake) => (int)(snowflake & IncrementMask);

    /// <summary>
    /// The inverse of <see cref="TimestampMilliseconds"/>, the documented
    /// "(timestamp_ms - DISCORD_EPOCH) &lt;&lt; 22" pagination helper.
    /// </summary>
    internal static long FromTimestampMilliseconds(long unixMilliseconds) =>
        (unixMilliseconds - Epoch) << 22;

    /// <summary>HTTP and Gateway always carry ids as strings (reference.mdx#id-serialization).</summary>
    internal static string Serialize(long snowflake) => snowflake.ToString(CultureInfo.InvariantCulture);

    internal static bool TryParse(string? value, out long snowflake) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out snowflake) && snowflake >= 0;
}

/// <summary>Constant snowflakes from pages/reference.mdx#magic-snowflakes.</summary>
internal static class DiscordMagicSnowflakes
{
    internal const long DeletedUser = 456226577798135808;
    internal const long OfficialSystemUser = 643945264868098049;
    internal const long CommunityUpdatesSystemUser = 669627189624307712;
    internal const long AutoModSystemUser = 1008776202191634432;
    internal const long ClydeAiBot = 1081004946872352958;
    internal const long DiscordUpdatesSystemUser = 1232523165893132288;

    internal const long PremiumSubscriptionsApplication = 521842831262875670;
    internal const long DiscordDevelopersApplication = 545364944258990091;
    internal const long StickersApplication = 710982414301790216;
    internal const long TicketedEventsApplication = 834488117758001152;
    internal const long CollectiblesApplication = 1096190356233670716;
    internal const long QuestRewardCodesApplication = 1225629272358518784;
    internal const long GuildPowerupsApplication = 1340102344645283891;
    internal const long XboxIntegrationApplication = 622174530214821906;
    internal const long PlayStationIntegrationApplication = 1008890872156405890;
    internal const long PlayStationIntegrationStagingApplication = 984193235868065795;

    internal const long CommunityUpdatesGuild = 667560445975986187;
}

/// <summary>ISO8601 datetime helpers for pages/reference.mdx#iso8601-datetime.</summary>
internal static class DiscordIso8601
{
    /// <summary>UTC with microsecond precision and a numeric offset, as Discord puts it on the wire.</summary>
    internal const string WireFormat = "yyyy-MM-dd'T'HH:mm:ss.ffffff'+00:00'";

    internal static string ToWire(DateTimeOffset value) =>
        value.ToUniversalTime().ToString(WireFormat, CultureInfo.InvariantCulture);

    internal static string ToWire(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value.ToString(WireFormat, CultureInfo.InvariantCulture),
        DateTimeKind.Local => value.ToUniversalTime().ToString(WireFormat, CultureInfo.InvariantCulture),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString(WireFormat, CultureInfo.InvariantCulture),
    };

    internal static bool TryParse(string? text, out DateTimeOffset value) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out value);
}

/// <summary>Boolean query strings from pages/reference.mdx#boolean-query-strings.</summary>
internal static class DiscordQueryBoolean
{
    /// <summary>True/true/1 are true; False/false/0 are false.</summary>
    internal static bool TryParse(string? value, out bool parsed)
    {
        switch (value?.ToLowerInvariant())
        {
            case "true" or "1": parsed = true; return true;
            case "false" or "0": parsed = false; return true;
            default: parsed = false; return false;
        }
    }
}

/// <summary>CDN formatting helpers for pages/reference.mdx#cdn-formatting.</summary>
internal static class DiscordCdn
{
    internal const string BaseUrl = "https://cdn.discordapp.com/";
    internal const string MediaProxyBaseUrl = "https://media.discordapp.net/";

    internal const int MinimumSize = 16, MaximumSize = 4096;

    /// <summary>Accepted in addition to every power of two (reference.mdx#cdn-parameters).</summary>
    private static readonly int[] ExtraSizes =
        [20, 22, 24, 28, 40, 44, 48, 56, 60, 80, 96, 100, 160, 240, 300, 320, 480, 600, 640, 1280, 1536, 3072];

    internal static bool IsValidSize(int size) =>
        size is >= MinimumSize and <= MaximumSize && ((size & (size - 1)) == 0 || ExtraSizes.Contains(size));

    internal enum ImageQuality { Lossless, High, Low }

    /// <summary>lossless/high/low; high is the default (reference.mdx#image-quality).</summary>
    internal static bool TryParseQuality(string? value, out ImageQuality quality)
    {
        switch (value)
        {
            case "lossless": quality = ImageQuality.Lossless; return true;
            case "high": quality = ImageQuality.High; return true;
            case "low": quality = ImageQuality.Low; return true;
            default: quality = ImageQuality.High; return false;
        }
    }

    /// <summary>The CDN only accepts true/false, never 1/0 (reference.mdx#cdn-parameters).</summary>
    internal static bool TryParseBoolean(string? value, out bool parsed)
    {
        switch (value)
        {
            case "true": parsed = true; return true;
            case "false": parsed = false; return true;
            default: parsed = false; return false;
        }
    }

    /// <summary>Migrated user: (user_id &gt;&gt; 22) % 6 (reference.mdx#cdn-endpoints footnote 1).</summary>
    internal static int MigratedDefaultAvatar(long userId) => (int)(((ulong)userId >> 22) % 6);

    /// <summary>Non-migrated user: discriminator % 5.</summary>
    internal static int LegacyDefaultAvatar(int discriminator) => discriminator % 5;

    /// <summary>Team: team_id % 5.</summary>
    internal static int TeamDefaultAvatar(long teamId) => (int)((ulong)teamId % 5);

    /// <summary>Animated content hashes start with a_ (reference.mdx#cdn-formatting).</summary>
    internal const string AnimatedHashPrefix = "a_";

    internal static bool IsAnimatedHash(string hash) =>
        hash.StartsWith(AnimatedHashPrefix, StringComparison.Ordinal);

    internal static string Hash(bool animated, string contentHash) =>
        (animated ? AnimatedHashPrefix : "") + contentHash;
}

/// <summary>Timestamp styles from pages/reference.mdx#timestamp-styles.</summary>
internal static class DiscordTimestampStyle
{
    /// <summary>
    /// Renders a &lt;t:TIMESTAMP:STYLE&gt; timestamp. The timestamp is seconds since the
    /// Unix epoch and is displayed in the viewer's timezone and locale; f is the default.
    /// </summary>
    internal static string Render(long unixSeconds, char style = 'f', CultureInfo? culture = null,
        TimeZoneInfo? timeZone = null, DateTimeOffset? now = null)
    {
        culture ??= CultureInfo.InvariantCulture;
        var at = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(unixSeconds), timeZone ?? TimeZoneInfo.Local);
        return style switch
        {
            't' => at.ToString("t", culture),
            'T' => at.ToString("T", culture),
            'd' => at.ToString("d", culture),
            'D' => at.ToString("D", culture),
            'f' => LongDateWithoutWeekday(at, culture) + " at " + at.ToString("t", culture),
            'F' => at.ToString("D", culture) + " at " + at.ToString("t", culture),
            's' => at.ToString("d", culture) + ", " + at.ToString("t", culture),
            'S' => at.ToString("d", culture) + ", " + at.ToString("T", culture),
            'R' => Relative(at, now ?? DateTimeOffset.UtcNow),
            _ => throw new ArgumentOutOfRangeException(nameof(style), style, "Unknown timestamp style."),
        };
    }

    private static string LongDateWithoutWeekday(DateTimeOffset at, CultureInfo culture)
    {
        string pattern = culture.DateTimeFormat.LongDatePattern
            .Replace("dddd, ", "", StringComparison.Ordinal)
            .Replace(", dddd", "", StringComparison.Ordinal)
            .Replace("dddd", "", StringComparison.Ordinal)
            .Trim(' ', ',');
        return at.ToString(pattern, culture);
    }

    private static string Relative(DateTimeOffset at, DateTimeOffset now)
    {
        TimeSpan delta = at - now;
        TimeSpan span = delta.Duration();
        (double value, string unit) = span.TotalSeconds switch
        {
            < 60 => (span.TotalSeconds, "second"),
            < 60 * 60 => (span.TotalMinutes, "minute"),
            < 24 * 60 * 60 => (span.TotalHours, "hour"),
            < 30 * 24 * 60 * 60 => (span.TotalDays, "day"),
            < 365 * 24 * 60 * 60 => (span.TotalDays / 30, "month"),
            _ => (span.TotalDays / 365, "year"),
        };
        int rounded = Math.Max(1, (int)Math.Round(value));
        string text = rounded.ToString(CultureInfo.InvariantCulture) + " " + unit + (rounded == 1 ? "" : "s");
        return delta > TimeSpan.Zero ? "in " + text : text + " ago";
    }
}

/// <summary>The locale table and resolution order from pages/reference.mdx#locales.</summary>
internal static class DiscordLocales
{
    internal const string Default = "en-US";

    internal static readonly IReadOnlyList<(string Locale, string Language, string Native)> All =
    [
        ("ar", "Arabic", "العربية"),
        ("bg", "Bulgarian", "български"),
        ("cs", "Czech", "Čeština"),
        ("da", "Danish", "Dansk"),
        ("de", "German", "Deutsch"),
        ("el", "Greek", "Ελληνικά"),
        ("en-GB", "English, UK", "English, UK"),
        ("en-US", "English, US", "English, US"),
        ("es-ES", "Spanish, Spain", "Español"),
        ("es-419", "Spanish, LATAM", "Español de América Latina"),
        ("fi", "Finnish", "Suomi"),
        ("fr", "French", "Français"),
        ("hi", "Hindi", "हिन्दी"),
        ("hr", "Croatian", "Hrvatski"),
        ("hu", "Hungarian", "Magyar"),
        ("id", "Indonesian", "Bahasa Indonesia"),
        ("it", "Italian", "Italiano"),
        ("ja", "Japanese", "日本語"),
        ("ko", "Korean", "한국어"),
        ("lt", "Lithuanian", "Lietuviškai"),
        ("nl", "Dutch", "Nederlands"),
        ("no", "Norwegian", "Norsk"),
        ("pl", "Polish", "Polski"),
        ("pt-BR", "Portuguese, Brazil", "Português do Brasil"),
        ("ro", "Romanian", "Română"),
        ("ru", "Russian", "Pусский"),
        ("sv-SE", "Swedish", "Svenska"),
        ("th", "Thai", "ไทย"),
        ("tr", "Turkish", "Türkçe"),
        ("uk", "Ukrainian", "Українська"),
        ("vi", "Vietnamese", "Tiếng Việt"),
        ("zh-CN", "Chinese, China", "中文"),
        ("zh-TW", "Chinese, Taiwan", "繁體中文"),
    ];

    private static readonly Dictionary<string, string> Canonical =
        All.ToDictionary(entry => entry.Locale.ToLowerInvariant(), entry => entry.Locale, StringComparer.Ordinal);

    /// <summary>Canonical locale for a tag, or null when it is unsupported.</summary>
    internal static string? Normalize(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        string value = tag.Split(',', ';')[0].Trim().Replace('_', '-');
        if (value.Length == 0 || value == "*") return null;
        if (value.Equals("en", StringComparison.OrdinalIgnoreCase)) value = "en-US";
        if (Canonical.TryGetValue(value.ToLowerInvariant(), out var exact)) return exact;
        // HTTP language ranges are prefixes: fr-CA selects fr, de-AT selects de, pt selects pt-BR.
        string primary = value.Split('-')[0].ToLowerInvariant();
        string? match = All.Select(entry => entry.Locale)
            .FirstOrDefault(locale => locale.Equals(primary, StringComparison.OrdinalIgnoreCase) ||
                                      locale.StartsWith(primary + "-", StringComparison.OrdinalIgnoreCase));
        return match;
    }

    /// <summary>X-Discord-Locale, then Accept-Language, then the user settings locale.</summary>
    internal static string Resolve(string? xDiscordLocale, string? acceptLanguage, string? userSettingsLocale) =>
        Normalize(xDiscordLocale) ?? FromAcceptLanguage(acceptLanguage) ?? Normalize(userSettingsLocale) ?? Default;

    internal static string? FromAcceptLanguage(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        return header.Split(',')
            .Select((part, index) =>
            {
                string[] pieces = part.Split(';');
                double weight = 1;
                foreach (string parameter in pieces.Skip(1))
                    if (parameter.Trim().StartsWith("q=", StringComparison.OrdinalIgnoreCase) &&
                        double.TryParse(parameter.Trim()[2..], NumberStyles.Float, CultureInfo.InvariantCulture, out double q))
                        weight = q;
                return (Tag: pieces[0].Trim(), Weight: weight, Index: index);
            })
            .Where(entry => entry.Weight > 0)
            .OrderByDescending(entry => entry.Weight)
            .ThenBy(entry => entry.Index)
            .Select(entry => Normalize(entry.Tag))
            .FirstOrDefault(locale => locale is not null);
    }
}

/// <summary>File type values from pages/reference.mdx#file-types.</summary>
internal static class DiscordFileType
{
    /// <summary>^(image|video|audio|\.[\w\-.]+)$, with ECMAScript \w (ASCII) as in the docs.</summary>
    internal static readonly Regex Pattern =
        new(@"^(image|video|audio|\.[\w\-\.]+)$", RegexOptions.CultureInvariant | RegexOptions.ECMAScript);

    internal static bool IsValid(string? value) => value is not null && Pattern.IsMatch(value);

    /// <summary>Today's keyword expansions; the docs note they are subject to change.</summary>
    internal static readonly IReadOnlyDictionary<string, string[]> KeywordExtensions =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["image"] = [".png", ".gif", ".jpg", ".jpeg", ".jfif", ".webp", ".avif"],
            ["video"] = [".mp4", ".mov", ".qt", ".webm"],
            ["audio"] = [".mp3", ".m4a", ".wav", ".ogg", ".opus", ".flac"],
        };

    /// <summary>True when a filter value (group keyword or extension) admits the file name.</summary>
    internal static bool Matches(string filter, string fileName)
    {
        if (!IsValid(filter)) return false;
        string extension = Path.GetExtension(fileName);
        return filter.StartsWith('.')
            ? string.Equals(filter, extension, StringComparison.OrdinalIgnoreCase)
            : KeywordExtensions.TryGetValue(filter, out var extensions) &&
              extensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>The API base URLs documented at pages/reference.mdx#base-url.</summary>
internal static class DiscordApiBaseUrls
{
    internal const string Stable = "https://discord.com/api";
    internal const string Ptb = "https://ptb.discord.com/api";
    internal const string Canary = "https://canary.discord.com/api";

    /// <summary>The documented host for a client release channel, or null when it has none.</summary>
    internal static string? For(string? releaseChannel) => releaseChannel switch
    {
        "stable" => Stable,
        "ptb" => Ptb,
        "canary" => Canary,
        _ => null,
    };
}
