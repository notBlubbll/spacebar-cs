// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss 5ca66ac3 src/cdn/routes/badge-icons.ts and src/cdn/routes/avatars.ts (wumpus fallback),
// with the tier art names from src/util/util/{ActivityBadges,BadgeCatalog,VoidBadge}.ts.
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace Spacebar.Server;

/// <summary>
/// Static badge art and the nitro tier redirect. Upstream keeps badge art on disk under the repository
/// assets folder; here the same tree is read from <c>Spacebar:Cdn:AssetsPath</c> (default
/// <c>&lt;contentRoot&gt;/assets</c>), so deployments and contracts can provide it without a rebuild.
/// </summary>
internal static class BadgeArt
{
    internal static string Root(HttpContext ctx) =>
        (ctx.RequestServices.GetRequiredService<IConfiguration>()["Spacebar:Cdn:AssetsPath"]
         ?? Path.Combine(ctx.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath, "assets"));

    private static byte[]? Read(string path)
    {
        try { return File.ReadAllBytes(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DirectoryNotFoundException or ArgumentException) { return null; }
    }

    // VoidBadge.ts VOID_BADGE_TIERS.
    private static readonly HashSet<string> VoidTiers = new(StringComparer.Ordinal) {
        "eclipse", "stardust", "meteorite", "comet", "pulsar", "quasar", "aurora", "nebula", "nova", "supernova"
    };

    // VoidBadge.ts voidBadgeArtFile: ^the_void_([a-z]+)\.(png|svg)$ with a known tier, under assets/public.
    internal static (byte[] Data, string Mime)? Void(HttpContext ctx, string file)
    {
        var match = Regex.Match(file, "^the_void_([a-z]+)\\.(png|svg)$", RegexOptions.CultureInvariant);
        if (!match.Success || !VoidTiers.Contains(match.Groups[1].Value)) return null;
        string extension = match.Groups[2].Value;
        var data = Read(Path.Combine(Root(ctx), "public", "badges", "void", match.Groups[1].Value + "." + extension));
        return data == null ? null : (data, extension == "svg" ? "image/svg+xml" : "image/png");
    }

    // badge-icons.ts: assets/badge-icons/<id>.png first, then the same stem as .svg.
    internal static (byte[] Data, string Mime)? Bundled(HttpContext ctx, string file)
    {
        string root = Path.Combine(Root(ctx), "badge-icons");
        string name = Path.GetFileName(file);
        if (Read(Path.Combine(root, name)) is { } png) return (png, "image/png");
        if (Read(Path.Combine(root, Path.GetFileNameWithoutExtension(name) + ".svg")) is { } svg) return (svg, "image/svg+xml");
        return null;
    }

    // ActivityBadges.ts NITRO_TIER_ICONS: tier key -> icon name.
    private static readonly Dictionary<string, string> NitroIcons = new(StringComparer.Ordinal) {
        ["starter"] = "2ba85e8026a8614b640c2837bcdfe21b",
        ["bronze"] = "premium_tenure_1_month_v2",
        ["silver"] = "premium_tenure_3_month_v2",
        ["gold"] = "premium_tenure_6_month_v2",
        ["platinum"] = "premium_tenure_12_month_v2",
        ["diamond"] = "premium_tenure_24_month_v2",
        ["emerald"] = "premium_tenure_36_month_v2",
        ["ruby"] = "premium_tenure_60_month_v2",
        ["opal"] = "premium_tenure_72_month_v2",
    };

    // ActivityBadges.ts TIERED_PROFILE_KEYS: icon prefix -> tiered badge id.
    private static readonly Dictionary<string, int> ProfilePrefixes = new(StringComparer.Ordinal) {
        ["account_age"] = 18, ["streaming"] = 19, ["game_time"] = 20, ["game_variety"] = 21,
    };

    // BadgeCatalog.ts TIERED_BADGES * raster * names.
    private static readonly Dictionary<int, Dictionary<string, string>> Rasters = new() {
        [1] = new(StringComparer.Ordinal) {
            ["starter"] = "835f1fbfc62861a12021328aeb953e68b205383e57c477a754eecef9237fbaa6.png",
            ["bronze"] = "05bee0b1bb4a1f9bfd4209f5d3a790b8cc02cecde73256eba3ecea751f1767f9.png",
            ["silver"] = "ce00ed106a8f38879901531c00788820327ae1c33fa5a5838d61628f02583765.png",
            ["gold"] = "6ecb8ab48a8abb284c3392dd956f8809fefca5f78c00e672454c16292051d576.png",
            ["platinum"] = "8506db9c753ce9205cccbfcc17c1a60d2ad517eec52dc6d4ae3bb5eec5233db6.png",
            ["diamond"] = "4f8a09a0cb53da23542326685cd8786e989e654362edf844bfeb970f3da1aa00.png",
            ["emerald"] = "397d0f42ea7745d64690105c939008f0b53c02d4d8b4bee1447c525d459db93f.png",
            ["ruby"] = "615b989f8ef87e4f13521e9a78a23d2687ac9bba8a3a496d6c645002df94869b.png",
            ["opal"] = "0ea657f714e23f68c889d023035f9ea16ddf59acef5800ab95f041505aa7158d.png",
        },
        [18] = new(StringComparer.Ordinal) {
            ["one_year"] = "8da9339b9d405f0194947e607c839b1bd43436211e5bf07fe7f4ce005578e9e4.png",
            ["two_years"] = "f12847ebadd9022c3d67e5b31b5f3608e1ff48a222528fb6059e0fd310fc71b7.png",
            ["three_years"] = "dccc28b53d39406e65e76541d6b940b23a9d31ef418100d77d6eb30c4adb9098.png",
            ["four_years"] = "7c0a10981060861722c0216fd6c01a9fd8b10accbd3d6a04dcde275896e82e8b.png",
            ["five_years"] = "52c374af536a4621a65503b4350f7459e3d00f3ed4e3b941c3902c0d9af45f4a.png",
            ["six_years"] = "4a3f89677b6a5dbcface45d639af5621a9e44a5258b961acc90701b97bb00cba.png",
            ["seven_years"] = "7c5a1b1ce27181145c7e37bf6ad323353c14e8db201cfa3cb336292ad9a5d03d.png",
            ["eight_years"] = "53b3a2b4307df9dfc05a4c9da977baa4a6fd822f5a3d24843f949d1c93398322.png",
            ["nine_years"] = "d30993594816cc6035041941291dc7a5862e55676ce85eef91f89fd0c59f2931.png",
            ["ten_years"] = "1930d04a8a1d0aba6f97b19b7e7b87158ab154ebffd5468d6ada66671285968b.png",
        },
        [19] = new(StringComparer.Ordinal) {
            ["newcomer"] = "571a6f607289dfc034d5735ea020bb53f29e9d53dcc54ee852f9f070538ff73a.png",
            ["fledgling"] = "3e1ec0a72ca812e53ecd53d55c18c2d9765cc89eee08b1e74f7e0bdbfe2e96a2.png",
            ["breakout"] = "443707ffced738635bb0ee5c054544c67ec9dfab63b03e661bc1295d5399cac7.png",
            ["standout"] = "522de4edcb75e0544633b9ccb55c58d672c4a2fa70a81231bd42bb56cd6555bd.png",
            ["trendsetter"] = "9482ad3a1104986a4cce2979291c733eca0707f6218ddfb6ff36e32e3fd709e9.png",
            ["headliner"] = "2cf2a4ab39800a963efdb900b823dc8ccb23464434f3e11d329851ae566cac22.png",
            ["star"] = "20e0b4ff7fc63681efe95082a69f9bfe7259f1485fa6fa6cebaf709336f42b90.png",
            ["sensation"] = "7ceb7fc55dba1fd4c4c5a9acd8345e3b74bca789bf8503445f3bf89109ae47a4.png",
            ["visionary"] = "5fbabf24366e08c5f7a56219d7d39f29c41034b5bd091573600f07a904af0035.png",
            ["phenomenon"] = "dd20ac476f0bb7ea9a553abc699c0d6b9854a3f802187e3bf9bf2e45c37a766a.png",
        },
        [20] = new(StringComparer.Ordinal) {
            ["casual"] = "c2844b37da74241525c1001c2ae5dd2719beb0095af8f88dcb35a37ceb0e1892.png",
            ["recreational"] = "157b789531c602542070e680c410d74275e796b6c45cd717292f6d2a59593972.png",
            ["dedicated"] = "d6ab0696aae97fca8e6b2b88d4117f09f9ea895d4f0cebee770564369ff06873.png",
            ["committed"] = "cc1edd8d955872cd9fbd9bafec80c973287817560d0895587686e3e1671a698e.png",
            ["serious"] = "4039caeef586467d50939f3154f87828645d6f1bd699b8f0c1da686b02cefe68.png",
            ["devoted"] = "3d39b6cef7f00fe9e2d51f229034650b900481823af05d09e6537e912de30301.png",
            ["seasoned"] = "46512ce94203c84d7919904acfbd07fc5a8316010a610b8fd6a1cc937e5ac75e.png",
            ["ironclad"] = "9bff716e6bae2ef42dc959bac05a0dfc480bf89484c111ed7fb4aa0332cb22d8.png",
            ["unshakeable"] = "1f51d59934543176d8b585c4e5a62d77ca3677c6e26ae4da74b1b639f9091b5e.png",
            ["eternal"] = "8a62ba720addf7584d3e7f82170104e6a2b35aea4aba5ffc7260cfd706f40c37.png",
        },
        [21] = new(StringComparer.Ordinal) {
            ["sampler"] = "cbd75cae9bca1c49b35eb0d9c189af4c8604b4f69a1de17ae550db9f03cbd371.png",
            ["dabbler"] = "c9fe2cefaf224c0fb73a5fe11476987930809fa307069deb8bbb2f0b99bac545.png",
            ["enthusiast"] = "e016406cec55df228f6e4e7ee9ec5ac10cf0ccd5037c5926da5c26c44e32d374.png",
            ["ranger"] = "7265bc6f9ff0a47962dafe01b6f9c8f75927392aaf48d48c3619d123d2b584f5.png",
            ["explorer"] = "ffd4938d41c57d27fec0f253a54756c40add56f761c5b1471b531d838e8669db.png",
            ["adventurer"] = "dcfdce8dfc254b6e8fa9cfba5dcd918f027e27554c3aa2403fe01eb319cf2194.png",
            ["voyager"] = "183d6521c3696b0b42f73dd9c319307490982a5dffdc34a923b760d82b20916a.png",
            ["maverick"] = "84d4695cdcbb350ad5385c06e87caf06835872135625a8bff6bac300af858412.png",
            ["polymath"] = "1d8d9e3254727d1a1c01b194f2d01ade4525dc8b85c39b877af09768eaf031be.png",
            ["universalist"] = "4731855cd51c1d45fd14dc088b80815ea0562a353b48db369092019fbcb44ec7.png",
        },
    };

    private static string? Raster(int badge, string tier) =>
        Rasters.TryGetValue(badge, out var tiers) && tiers.TryGetValue(tier, out var raster) ? raster : null;

    /// <summary>ActivityBadges.ts nitroTierArt: the content-assets raster for a tier icon, or null.</summary>
    internal static string? Nitro(HttpContext ctx, string file)
    {
        if (!file.EndsWith(".png", StringComparison.Ordinal)) return null;
        string icon = file[..^4];
        foreach (var (tier, name) in NitroIcons)
            if (name == icon) return Raster(1, tier);
        foreach (var (prefix, badge) in ProfilePrefixes)
            if (icon.StartsWith(prefix + "_", StringComparison.Ordinal)) return Raster(badge, icon[(prefix.Length + 1)..]);
        return null;
    }
}
