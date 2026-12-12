// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/topics/client-distribution.mdx
// (https://docs.discord.food/topics/client-distribution, discord-userdoccers master).
//
// RouteHeader blocks on that page and where they are served now (all six were absent from the
// port: no "/download/{channel}", "/updates/{channel}", "/modules/..." or "/downloads|updates/
// distributions/..." pattern existed anywhere, and --list-routes did not show them):
//   GET /download/{release_channel}                               (deprecated) -> Download
//   GET /updates/{release_channel}                                (deprecated) -> Updates
//   GET /modules/{release_channel}/versions.json                  (deprecated) -> ModuleVersions
//   GET /modules/{release_channel}/{module_name}/{module_version} (deprecated) -> Module
//   GET /downloads/distributions/app/installers/latest                         -> Installer
//   GET /updates/distributions/app/manifests/latest                            -> Manifest
//
// This instance hosts no Discord client binaries, native modules or Brotli-compressed distro
// packages, so the handlers serve the documented shapes from the data the port does have:
// dbo.client_release (name/pub_date/url/notes/enabled keyed by platform - the same table the
// existing GET /api/updates and GET /api/download in InstanceEndpoints.cs read) and the
// documented empty values where empty is a valid answer (native module versions). Redirect
// routes send the caller to the stored release URL instead of a dl.discordapp.net installer
// path, and the manifest's package_sha256 is a stable SHA256 of that URL rather than of a
// package file, because there is no package file here to hash. The deprecated release-channel
// endpoints validate the documented channel enum but otherwise share one release per
// platform: dbo.client_release has no release-channel column, so the channel cannot select a
// different row.
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static class ClientDistributionDocGapsEndpoints
{
    // client-distribution.mdx: Desktop Release Channel values.
    private static readonly string[] DesktopChannels = ["stable", "ptb", "canary", "development"];
    // client-distribution.mdx: Desktop Platform Type values.
    private static readonly string[] Platforms = ["win", "osx", "linux"];
    // client-distribution.mdx: Desktop Architecture Type values.
    private static readonly string[] Architectures = ["x86", "x64", "arm64"];
    // client-distribution.mdx: Desktop Executable Format values (Linux only, default deb).
    private static readonly string[] LinuxFormats = ["deb", "tar.gz", "rpm", "pkg.tar.zst"];

    // "A special release channel of mobile may be used to redirect to the download page of the
    // mobile clients." The page lists Android/iOS stores, so send the caller to Discord's
    // download page rather than inventing an installer path.
    private const string MobileDownloadPage = "https://discord.com/download";

    public static void Map(WebApplication app)
    {
        // Deprecated host-update stack: GET /download/{release_channel}.
        app.MapGet("/api/download/{release_channel}", Download);
        // Deprecated host-update stack: GET /updates/{release_channel}.
        app.MapGet("/api/updates/{release_channel}", Updates);
        // Deprecated native module stack: GET /modules/{release_channel}/versions.json.
        app.MapGet("/api/modules/{release_channel}/versions.json", ModuleVersions);
        // Deprecated native module stack: GET /modules/{release_channel}/{module_name}/{module_version}.
        app.MapGet("/api/modules/{release_channel}/{module_name}/{module_version}", Module);
        // Distributed application stack: GET /downloads/distributions/app/installers/latest.
        app.MapGet("/api/downloads/distributions/app/installers/latest", Installer);
        // Distributed application stack: GET /updates/distributions/app/manifests/latest.
        app.MapGet("/api/updates/distributions/app/manifests/latest", Manifest);
    }

    // ---------------------------------------------------------------- deprecated installer

    // client-distribution.mdx: redirects to the latest application installer for the provided
    // release channel and selected platform. Query params: platform (required), format?
    // (Linux only, default deb). A format cannot select a file here (the stored release URL is a
    // single opaque link), so it is validated against the documented enum and otherwise unused.
    private static async Task<IResult> Download(HttpContext http, SpacebarDatabase database, string release_channel, CancellationToken ct)
    {
        var request = http.Request;
        if (release_channel == "mobile") return Results.Redirect(MobileDownloadPage);
        if (UnknownChannel(request, release_channel) is { } channelError) return channelError;

        if (QueryParam(request, "platform", out var platform) is { } platformError) return platformError;
        if (string.IsNullOrEmpty(platform)) return FieldError(request, "platform", "BASE_TYPE_REQUIRED", "This field is required");
        if (QueryParam(request, "format", out var format) is { } formatError) return formatError;
        if (platform == "linux" && !string.IsNullOrEmpty(format) && !LinuxFormats.Contains(format, StringComparer.Ordinal))
            return FieldError(request, "format", "BASE_TYPE_CHOICES", "Value must be one of " + string.Join(", ", LinuxFormats));

        var release = await LatestRelease(database, platform, ct);
        return release is null ? ClientReleaseNotFound(request) : Results.Redirect(release.Url);
    }

    // ---------------------------------------------------------------- deprecated updates

    // client-distribution.mdx: returns information about the latest application host update.
    // Response: name, pub_date, url? and notes? (the latter two only when auto updates are
    // available for the platform). platform? defaults to osx.
    private static async Task<IResult> Updates(HttpContext http, SpacebarDatabase database, string release_channel, CancellationToken ct)
    {
        var request = http.Request;
        if (UnknownChannel(request, release_channel) is { } channelError) return channelError;
        if (QueryParam(request, "platform", out var platform) is { } platformError) return platformError;
        if (string.IsNullOrEmpty(platform)) platform = "osx";

        var release = await LatestRelease(database, platform, ct);
        if (release is null) return ClientReleaseNotFound(request);
        var response = new Dictionary<string, object?>
        {
            ["name"] = release.Name,
            ["pub_date"] = DateTime.SpecifyKind(release.PubDate, DateTimeKind.Utc),
        };
        if (release.Url.Length > 0) response["url"] = release.Url;
        if (release.Notes is not null) response["notes"] = release.Notes;
        return Results.Json(response);
    }

    // ---------------------------------------------------------------- deprecated modules

    // client-distribution.mdx: a mapping of module names to integer versions. "This endpoint
    // may return an empty object if no native modules are available for the provided
    // parameters" - no native modules are hosted here, so that documented empty answer is the
    // implementation. platform? defaults to osx, host_version? defaults to 0.
    private static IResult ModuleVersions(HttpContext http, string release_channel)
    {
        var request = http.Request;
        if (UnknownChannel(request, release_channel) is { } channelError) return channelError;
        if (QueryParam(request, "platform", out _) is { } platformError) return platformError;
        if (QueryParam(request, "host_version", out _) is { } hostError) return hostError;
        return Results.Json(new Dictionary<string, int>());
    }

    // client-distribution.mdx: redirects to a ZIP archive of the native module if found.
    // Nothing is stored for any module name/version, so every request is the not-found case.
    private static IResult Module(HttpContext http, string release_channel, string module_name, string module_version)
    {
        var request = http.Request;
        if (UnknownChannel(request, release_channel) is { } channelError) return channelError;
        if (QueryParam(request, "platform", out _) is { } platformError) return platformError;
        if (QueryParam(request, "host_version", out _) is { } hostError) return hostError;
        _ = module_name;
        _ = module_version;
        return Results.Json(new { code = 404, message = "Unknown Module", request = SpacebarHttp.RequestLine(request) }, statusCode: 404);
    }

    // ---------------------------------------------------------------- distributed installer

    // client-distribution.mdx: redirects to the latest application installer. channel,
    // platform and arch are all required (no ? in the parameter table). The page marks the
    // endpoint Windows-only; the stored release row decides what actually exists here.
    private static async Task<IResult> Installer(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var request = http.Request;
        if (RequiredChannel(request, out _) is { } channelError) return channelError;
        if (RequiredParam(request, "platform", out var platform) is { } platformError) return platformError;
        if (RequiredParam(request, "arch", out var arch) is { } archError) return archError;
        if (!Architectures.Contains(arch, StringComparer.Ordinal))
            return FieldError(request, "arch", "BASE_TYPE_CHOICES", "Value must be one of " + string.Join(", ", Architectures));

        var release = await LatestRelease(database, platform!, ct);
        return release is null ? ClientReleaseNotFound(request) : Results.Redirect(release.Url);
    }

    // ---------------------------------------------------------------- distributed manifest

    // client-distribution.mdx: the manifest for the latest application updates. channel,
    // platform and arch are required; install_id, platform_version and client_version are
    // accepted but unused (the rehosted updates endpoint is what varies by install_id, and its
    // metadata_version/required_update fields are explicitly not part of the main API version).
    // The response carries the documented full/deltas/modules/required_modules shape.
    private static async Task<IResult> Manifest(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var request = http.Request;
        if (RequiredChannel(request, out _) is { } channelError) return channelError;
        if (RequiredParam(request, "platform", out var platform) is { } platformError) return platformError;
        if (RequiredParam(request, "arch", out var arch) is { } archError) return archError;
        if (!Architectures.Contains(arch, StringComparer.Ordinal))
            return FieldError(request, "arch", "BASE_TYPE_CHOICES", "Value must be one of " + string.Join(", ", Architectures));
        foreach (var optional in new[] { "install_id", "platform_version", "client_version" })
            if (QueryParam(request, optional, out _) is { } optionalError) return optionalError;

        var release = await LatestRelease(database, platform!, ct);
        if (release is null) return ClientReleaseNotFound(request);
        var response = new Dictionary<string, object?>
        {
            ["full"] = new Dictionary<string, object?>
            {
                ["host_version"] = HostVersion(release.Name),
                ["package_sha256"] = Sha256Hex(release.Url),
                ["url"] = release.Url,
            },
            ["deltas"] = Array.Empty<object>(),
            ["modules"] = new Dictionary<string, object>(),
            ["required_modules"] = Array.Empty<string>(),
        };
        return Results.Json(response);
    }

    // ---------------------------------------------------------------- shared helpers

    // Newest enabled release for a platform, exactly like InstanceEndpoints.LatestRelease.
    private static async Task<ClientRelease?> LatestRelease(SpacebarDatabase database, string platform, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var releases = EfProtocolReads.Bound(db);
        return await releases.ClientReleases.AsNoTracking()
            .Where(r => r.Enabled && r.Platform == platform)
            .OrderByDescending(r => r.PubDate).ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync(ct);
    }

    // "host_version array[integer, integer, integer]": parse the stored release name
    // ("0.0.75", "1.0.9015"); a name without three numeric parts degrades to [0, 0, 0].
    private static int[] HostVersion(string name)
    {
        var parts = name.Split('.');
        var version = new int[3];
        for (var i = 0; i < version.Length && i < parts.Length; i++)
            _ = int.TryParse(parts[i], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out version[i]);
        return version;
    }

    // Package files are not hosted, so the manifest digest is taken over the URL the release
    // points at: stable for a given release row and shaped like the documented 64-char hex hash.
    private static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    // One query value: a repeated parameter is an array capped at one value, like the existing
    // /api/updates validation (BASE_TYPE_BAD_LENGTH).
    private static IResult? QueryParam(HttpRequest request, string name, out string? value)
    {
        var values = request.Query[name];
        value = values.Count > 0 ? values[0] : null;
        return values.Count > 1
            ? FieldError(request, name, "BASE_TYPE_BAD_LENGTH", "Must have 1 or fewer values.")
            : null;
    }

    private static IResult? RequiredParam(HttpRequest request, string name, out string? value)
    {
        if (QueryParam(request, name, out value) is { } error) return error;
        if (string.IsNullOrEmpty(value)) return FieldError(request, name, "BASE_TYPE_REQUIRED", "This field is required");
        return null;
    }

    private static IResult? RequiredChannel(HttpRequest request, out string? channel)
    {
        if (RequiredParam(request, "channel", out channel) is { } error) return error;
        return DesktopChannels.Contains(channel, StringComparer.Ordinal)
            ? null
            : FieldError(request, "channel", "BASE_TYPE_CHOICES", "Value must be one of " + string.Join(", ", DesktopChannels));
    }

    private static IResult? UnknownChannel(HttpRequest request, string channel) =>
        DesktopChannels.Contains(channel, StringComparer.Ordinal)
            ? null
            : Results.Json(new { code = 404, message = "Unknown Release Channel", request = SpacebarHttp.RequestLine(request) }, statusCode: 404);

    // Same body as InstanceEndpoints.LatestRelease for a platform with no enabled release.
    private static IResult ClientReleaseNotFound(HttpRequest request) =>
        Results.Json(new { code = 404, message = "ClientRelease could not be found", request = SpacebarHttp.RequestLine(request) }, statusCode: 404);

    // Same body as InstanceEndpoints.FieldError (ErrorHandler -> code 50035 "Invalid Form Body").
    private static IResult FieldError(HttpRequest request, string field, string code, string message) =>
        Results.Json(new
        {
            code = 50035,
            message = "Invalid Form Body",
            errors = new Dictionary<string, object> { [field] = new { _errors = new[] { new { code, message } } } },
            request = SpacebarHttp.RequestLine(request)
        }, statusCode: 400);
}
