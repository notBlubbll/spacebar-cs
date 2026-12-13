// SPDX-License-Identifier: AGPL-3.0-or-later
// Pride Flags System - 85 pride flags shown next to pronouns on profiles
// Ported from discord-oss (github.com/wypiek/discord-oss)

using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static class PrideFlagsEndpoints
{
    public static void MapPrideFlags(this WebApplication app)
    {
        // Public catalog - no auth required
        app.MapGet("/api/auth/pride-badges", GetCatalog);
        
        // User's pride badges - requires auth
        var auth = app.MapGroup("/api/users/@me/pride-badges").AddEndpointFilter(InstanceEndpoints.RequireSession);
        auth.MapGet("", GetUserFlags);
        auth.MapPatch("", UpdateUserFlags);
    }

    /// <summary>
    /// Pride badge catalog from discord-oss - 85 flags with icons, descriptions, and aliases
    /// </summary>
    private static readonly PrideBadge[] Catalog =
    [
        new("rainbow", "8000000000000000001", "Rainbow", "pride_rainbow", "supplemental", ["pride", "lgbt", "lgbtq", "lgbtqia", "gay"]),
        new("original-rainbow", "8000000000000000002", "Original rainbow (eight stripes)", "pride_original_rainbow", "supplemental", ["pride", "lgbt", "gilbert baker"]),
        new("philadelphia", "8000000000000000003", "Philadelphia", "pride_philadelphia", "supplemental", ["pride", "lgbt"]),
        new("progress", "8000000000000000004", "Progress", "pride_progress", "twemoji-flags", ["pride", "lgbt", "lgbtqia"]),
        new("intersex-progress", "8000000000000000005", "Intersex-inclusive Progress", "pride_intersex_progress", "supplemental", ["pride", "lgbt", "lgbtqia"]),
        new("transgender", "8000000000000000006", "Transgender", "pride_transgender", "twemoji-flags", ["trans"]),
        new("bisexual", "8000000000000000007", "Bisexual", "pride_bisexual", "twemoji-flags", []),
        new("pansexual", "8000000000000000008", "Pansexual", "pride_pansexual", "twemoji-flags", []),
        new("lesbian-five", "8000000000000000009", "Lesbian (five stripes)", "pride_lesbian_five", "twemoji-flags", ["wlw"]),
        new("lesbian-seven", "8000000000000000010", "Lesbian (seven stripes)", "pride_lesbian_seven", "supplemental", ["wlw"]),
        new("gay-five", "8000000000000000011", "Gay men (five stripes)", "pride_gay_five", "supplemental", ["gay men", "mlm"]),
        new("gay-seven", "8000000000000000012", "Gay men (seven stripes)", "pride_gay_seven", "twemoji-flags", ["gay men", "mlm"]),
        new("asexual", "8000000000000000013", "Asexual", "pride_asexual", "twemoji-flags", ["ace"]),
        new("aromantic", "8000000000000000014", "Aromantic", "pride_aromantic", "twemoji-flags", ["aro"]),
        new("aroace", "8000000000000000015", "Aroace (sunset)", "pride_aroace", "twemoji-flags", []),
        new("agender", "8000000000000000016", "Agender", "pride_agender", "twemoji-flags", []),
        new("nonbinary", "8000000000000000017", "Nonbinary", "pride_nonbinary", "twemoji-flags", ["non-binary", "non binary", "enby"]),
        new("genderqueer", "8000000000000000018", "Genderqueer", "pride_genderqueer", "twemoji-flags", []),
        new("genderfluid", "8000000000000000019", "Genderfluid", "pride_genderfluid", "twemoji-flags", []),
        new("demiboy", "8000000000000000020", "Demiboy", "pride_demiboy", "twemoji-flags", []),
        new("demigirl", "8000000000000000021", "Demigirl", "pride_demigirl", "twemoji-flags", []),
        new("demigender", "8000000000000000022", "Demigender", "pride_demigender", "twemoji-flags", []),
        new("demisexual", "8000000000000000023", "Demisexual", "pride_demisexual", "twemoji-flags", []),
        new("demiromantic", "8000000000000000024", "Demiromantic", "pride_demiromantic", "twemoji-flags", []),
        new("gray-asexual", "8000000000000000025", "Gray-asexual", "pride_gray_asexual", "supplemental", ["grey-asexual", "graysexual", "greysexual"]),
        new("grayromantic", "8000000000000000026", "Grayromantic", "pride_grayromantic", "supplemental", ["greyromantic"]),
        new("polysexual", "8000000000000000027", "Polysexual", "pride_polysexual", "twemoji-flags", []),
        new("omnisexual", "8000000000000000028", "Omnisexual", "pride_omnisexual", "twemoji-flags", []),
        new("intersex", "8000000000000000029", "Intersex", "pride_intersex", "twemoji-flags", []),
        new("abrosexual", "8000000000000000030", "Abrosexual", "pride_abrosexual", "twemoji-flags", []),
        new("unlabeled", "8000000000000000031", "Unlabeled", "pride_unlabeled", "supplemental", []),
        new("neutrois", "8000000000000000032", "Neutrois", "pride_neutrois", "twemoji-flags", []),
        new("androgyne", "8000000000000000033", "Androgyne", "pride_androgyne", "supplemental", ["androgynous"]),
        new("achillean", "8000000000000000034", "Achillean", "pride_achillean", "twemoji-flags", []),
        new("androsexual", "8000000000000000035", "Androsexual", "pride_androsexual", "twemoji-flags", []),
        new("aspec", "8000000000000000036", "Aspec", "pride_aspec", "twemoji-flags", ["a-spec", "ace spectrum", "aro spectrum"]),
        new("ceres", "8000000000000000037", "Ceres", "pride_ceres", "twemoji-flags", []),
        new("demiflux", "8000000000000000038", "Demiflux", "pride_demiflux", "twemoji-flags", []),
        new("femboy", "8000000000000000039", "Femboy", "pride_femboy", "twemoji-flags", []),
        new("genderflux", "8000000000000000040", "Genderflux", "pride_genderflux", "twemoji-flags", []),
        new("genderqueer-symbol", "8000000000000000041", "Genderqueer (symbol)", "pride_genderqueer_symbol", "twemoji-flags", []),
        new("gynesexual", "8000000000000000042", "Gynesexual", "pride_gynesexual", "twemoji-flags", []),
        new("polyamory-alternative", "8000000000000000044", "Polyamory (alternative)", "pride_polyamory_alternative", "twemoji-flags", ["polyamorous", "poly"]),
        new("polyamory", "8000000000000000045", "Polyamory", "pride_polyamory", "twemoji-flags", ["polyamorous", "poly"]),
        new("queer", "8000000000000000046", "Queer", "pride_queer", "twemoji-flags", []),
        new("sapphic", "8000000000000000047", "Sapphic", "pride_sapphic", "twemoji-flags", []),
        new("straight-ally", "8000000000000000048", "Straight ally", "pride_straight_ally", "twemoji-flags", ["ally"]),
        new("transfeminine", "8000000000000000049", "Transfeminine", "pride_transfeminine", "twemoji-flags", []),
        new("transmasculine", "8000000000000000050", "Transmasculine", "pride_transmasculine", "twemoji-flags", []),
        new("abroromantic", "8000000000000000051", "Abroromantic", "pride_abroromantic", "supplemental", []),
        new("aceflux", "8000000000000000052", "Aceflux", "pride_aceflux", "supplemental", []),
        new("ambiamorous", "8000000000000000053", "Ambiamorous", "pride_ambiamorous", "supplemental", []),
        new("androromantic", "8000000000000000054", "Androromantic", "pride_androromantic", "supplemental", []),
        new("aporagender", "8000000000000000055", "Aporagender", "pride_aporagender", "supplemental", []),
        new("aroflux", "8000000000000000056", "Aroflux", "pride_aroflux", "supplemental", []),
        new("bigender", "8000000000000000057", "Bigender", "pride_bigender", "supplemental", []),
        new("biromantic", "8000000000000000058", "Biromantic", "pride_biromantic", "supplemental", []),
        new("ceteroromantic", "8000000000000000059", "Ceteroromantic", "pride_ceteroromantic", "supplemental", []),
        new("ceterosexual", "8000000000000000060", "Ceterosexual", "pride_ceterosexual", "supplemental", []),
        new("demifluid", "8000000000000000061", "Demifluid", "pride_demifluid", "supplemental", []),
        new("diamoric", "8000000000000000062", "Diamoric", "pride_diamoric", "supplemental", []),
        new("egogender", "8000000000000000063", "Egogender", "pride_egogender", "supplemental", []),
        new("frayromantic", "8000000000000000064", "Frayromantic", "pride_frayromantic", "supplemental", []),
        new("gender-neutral", "8000000000000000065", "Gender neutral", "pride_gender_neutral", "supplemental", []),
        new("gender-questioning", "8000000000000000066", "Gender questioning", "pride_gender_questioning", "supplemental", []),
        new("graygender", "8000000000000000067", "Graygender", "pride_graygender", "supplemental", ["greygender"]),
        new("gyneromantic", "8000000000000000068", "Gyneromantic", "pride_gyneromantic", "supplemental", []),
        new("hijra", "8000000000000000069", "Hijra", "pride_hijra", "supplemental", ["hijara"]),
        new("intergender", "8000000000000000070", "Intergender", "pride_intergender", "supplemental", []),
        new("maverique", "8000000000000000071", "Maverique", "pride_maverique", "supplemental", []),
        new("mogai", "8000000000000000072", "MOGAI", "pride_mogai", "supplemental", []),
        new("multigender", "8000000000000000073", "Multigender", "pride_multigender", "supplemental", []),
        new("multisexual", "8000000000000000074", "Multisexual", "pride_multisexual", "supplemental", []),
        new("neurogender", "8000000000000000075", "Neurogender", "pride_neurogender", "supplemental", []),
        new("omniromantic", "8000000000000000076", "Omniromantic", "pride_omniromantic", "supplemental", []),
        new("pangender", "8000000000000000077", "Pangender", "pride_pangender", "supplemental", []),
        new("panromantic", "8000000000000000078", "Panromantic", "pride_panromantic", "supplemental", []),
        new("polygender", "8000000000000000079", "Polygender", "pride_polygender", "supplemental", []),
        new("polyromantic", "8000000000000000080", "Polyromantic", "pride_polyromantic", "supplemental", []),
        new("pomosexual", "8000000000000000081", "Pomosexual", "pride_pomosexual", "supplemental", []),
        new("transneutral", "8000000000000000082", "Transneutral", "pride_transneutral", "supplemental", []),
        new("trigender", "8000000000000000083", "Trigender", "pride_trigender", "supplemental", []),
        new("two-spirit", "8000000000000000084", "Two-spirit", "pride_two_spirit", "supplemental", ["two spirit", "2s"]),
        new("waria", "8000000000000000085", "Waria", "pride_waria", "supplemental", []),
        new("xenogender", "8000000000000000086", "Xenogender", "pride_xenogender", "supplemental", []),
    ];

    private static readonly HashSet<string> ValidSlugs = new(Catalog.Select(b => b.Slug), StringComparer.Ordinal);

    /// <summary>isPrideBadgeSelection's per-slug check, shared with registration.</summary>
    internal static bool IsCatalogSlug(string slug) => ValidSlugs.Contains(slug);

    private record PrideBadge(string Slug, string Id, string Description, string Icon, string Source, string[] Aliases);

    private static IResult PrideFlagError() => Results.Json(new
    {
        code = 50035,
        message = "Invalid Form Body",
        errors = new { flags = new { _errors = new[] { new { code = "BASE_TYPE_INVALID", message = "Choose flags from the pride badge catalog." } } } },
    }, statusCode: 400);

    /// <summary>
    /// GET /api/auth/pride-badges - Public catalog, no auth required
    /// </summary>
    private static IResult GetCatalog(HttpContext http, InstanceSettings settings)
    {
        http.Response.Headers.CacheControl = "public, max-age=300";
        var cdn = (settings.PublicOrigin ?? "").TrimEnd('/');
        return Results.Json(new
        {
            max_selections = Catalog.Length,
            badges = Catalog.Select(b => new
            {
                slug = b.Slug,
                id = b.Id,
                description = b.Description,
                aliases = b.Aliases,
                icon_url = $"{cdn}/badge-icons/{b.Icon}.png",
                source = b.Source
            })
        }, new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = null });
    }

    /// <summary>
    /// GET /api/users/@me/pride-badges - User's selected flags with full catalog
    /// </summary>
    private static async Task<IResult> GetUserFlags(HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        var userId = ClientCompatibility.UserId(http);
        var flagsJson = await EfProtocolReads.PrideBadges(EfProtocolReads.Context(http), userId, ct);
        var flags = JsonSerializer.Deserialize<string[]>(flagsJson) ?? [];

        var cdn = (settings.PublicOrigin ?? "").TrimEnd('/');
        return Results.Json(new
        {
            flags,
            catalog = Catalog.Select(b => new
            {
                slug = b.Slug,
                id = b.Id,
                description = b.Description,
                icon = b.Icon,
                source = b.Source,
                aliases = b.Aliases
            })
        });
    }

    /// <summary>
    /// PATCH /api/users/@me/pride-badges - Update user's selected flags
    /// </summary>
    private static async Task<IResult> UpdateUserFlags(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarEvents events, CancellationToken ct)
    {
        // users/@me/pride-badges.ts: one FieldErrors entry, "Choose flags from the pride badge catalog."
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("flags", out var flagsElement) || flagsElement.ValueKind != JsonValueKind.Array)
            return PrideFlagError();

        var flags = new List<string>();
        foreach (var item in flagsElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !ValidSlugs.Contains(item.GetString()!))
                return PrideFlagError();
            var slug = item.GetString()!;
            if (!flags.Contains(slug))
                flags.Add(slug);
        }

        if (flags.Count > Catalog.Length)
            return PrideFlagError();

        var userId = ClientCompatibility.UserId(http);
        var flagsJson = JsonSerializer.Serialize(flags);

        var ctx = EfProtocolReads.Context(http);
        await ctx.Users.Where(u => u.Id == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.PrideBadges, flagsJson), ct);

        // Broadcast user update
        events.PublishToUser(userId, "USER_UPDATE", new { id = AccountSql.Id(userId), pride_badges = flags });

        return Results.Json(new
        {
            flags,
            catalog = Catalog.Select(b => new
            {
                slug = b.Slug,
                id = b.Id,
                description = b.Description,
                icon = b.Icon,
                source = b.Source,
                aliases = b.Aliases
            })
        });
    }
}
