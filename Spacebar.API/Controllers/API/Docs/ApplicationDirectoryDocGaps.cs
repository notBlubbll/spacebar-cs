// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord docs: resources/application-directory
// (https://docs.discord.food/resources/application-directory)
//   GET /api/application-directory-static/categories                         (unauthenticated)
//   GET /api/application-directory/applications/{application_id}/embed
//
// RouteHeader blocks on that page and where the host already stood:
//   categories         fixed [] fixture behind a session filter (StubCosmetics)       -> implemented here
//   embed              {application_id,embed,enabled} placeholder (ApplicationsMissing) -> implemented here
//   collections        Community/ApplicationDirectory.cs (directory listing)          -> already served
//   applications/{id}  Community/ApplicationDirectory.cs                             -> already served
//   similar            Community/ApplicationDirectory.cs (upstream's empty page)     -> already served
//   search             Community/ApplicationDirectory.cs (paginated search)          -> already served
//
// The two routes below are registered a second time with Order -1. Endpoint selection prefers the
// lower Order when the route pattern and HTTP method tie, so these handlers win without touching
// the files that own the earlier registrations (this file is the only controller a doc-gap worker
// may edit). The application directory is Discord-curated content: a local instance serves a
// deterministic built-in catalog instead of calling Discord.
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class ApplicationDirectoryDocGapsEndpoints
{
    public static void Map(WebApplication app) => CommunityEndpoints.MapApplicationDirectoryDocGaps(app);
}

public static partial class CommunityEndpoints
{
    // Stable local catalog. IDs are local integers (the docs only promise "the numerical ID
    // associated with the category"). Only en-US names exist; every other locale falls back to
    // them, the same way the client falls back for a missing translation.
    private static readonly (int Id, Dictionary<string, string> Names)[] ApplicationDirectoryCategories =
    [
        (1, new() { ["en-US"] = "Social" }),
        (2, new() { ["en-US"] = "Gaming" }),
        (3, new() { ["en-US"] = "Music" }),
        (4, new() { ["en-US"] = "Entertainment" }),
        (5, new() { ["en-US"] = "Productivity" }),
        (6, new() { ["en-US"] = "Education" }),
        (7, new() { ["en-US"] = "Lifestyle" }),
        (8, new() { ["en-US"] = "Utility" }),
    ];

    internal static void MapApplicationDirectoryDocGaps(WebApplication app)
    {
        var api = app.MapGroup("/api");
        ApplicationDirectoryRouteOverride(api, "GET", "/application-directory-static/categories", ApplicationDirectoryCategoriesRoute, anonymous: true);
        ApplicationDirectoryRouteOverride(api, "GET", "/application-directory/applications/{application_id}/embed", ApplicationDirectoryEmbedRoute);
    }

    // Same pipeline as CommunityEndpoints.Route (session, database, Failure/JsonException/SQL
    // error mapping) plus the endpoint Order override that supersedes an earlier registration.
    private static void ApplicationDirectoryRouteOverride(RouteGroupBuilder api, string method, string path, Func<Request, Task<IResult>> handler, bool anonymous = false)
    {
        var endpoint = api.MapMethods(path, [method], (Func<HttpContext, Task<IResult>>)(async http =>
        {
            var ct = http.RequestAborted;
            try
            {
                var services = http.RequestServices;
                long? user = anonymous ? null : await services.GetRequiredService<SpacebarSessions>().FindUserAsync(http.Request.Headers.Authorization, ct);
                if (!anonymous && user is null) return SpacebarHttp.Unauthenticated(http.Request);
                await using var db = await services.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
                await using var request = new Request(http, db, user ?? 0);
                return await handler(request);
            }
            catch (Failure e) { return Results.Json(new { code = e.Code, message = e.Message }, statusCode: e.Status); }
            catch (GuildError e) { return e.Result; }
            catch (JsonException) { return Results.Json(new { code = 50035, message = "Invalid JSON body" }, statusCode: 400); }
            catch (BadHttpRequestException e) { return Results.Json(new { code = 50035, message = e.Message }, statusCode: e.StatusCode); }
            catch (InvalidDataException) { return Results.Json(new { code = 50035, message = "Invalid form data" }, statusCode: 400); }
            catch (SqlException e) when (e.Number is 1205 or 2601 or 2627) { return Results.Json(new { code = 0, message = "Conflicting community operation; retry" }, statusCode: 409); }
        }));
        if (anonymous) endpoint.WithMetadata(new AllowAnonymousAttribute());
        // 0 is the default; -1 makes this endpoint the winner over the stub registered elsewhere.
        endpoint.Add(builder => ((RouteEndpointBuilder)builder).Order = -1);
    }

    // categories.ts: [{id, name}], localized when the catalog has the requested locale.
    // Query: locale? (default en-US).
    private static Task<IResult> ApplicationDirectoryCategoriesRoute(Request r)
    {
        var locale = r.Query("locale") is { Length: > 0 } requested ? requested : "en-US";
        var categories = ApplicationDirectoryCategories
            .Select(category => new
            {
                id = category.Id,
                name = category.Names.TryGetValue(locale, out var localized) ? localized : category.Names["en-US"],
            })
            .ToArray();
        return Task.FromResult(Results.Json(categories));
    }

    // applications/#application_id/embed: the directory projection of one application with the
    // entry descriptions, plus their localization maps when with_localizations=true.
    // Query: with_localizations? (default false). Unknown or unlisted ids are UNKNOWN_APPLICATION.
    private static async Task<IResult> ApplicationDirectoryEmbedRoute(Request r)
    {
        var (withLocalizations, flagError) = ApplicationDirectoryQueryFlag(r, "with_localizations", false);
        if (flagError is not null) return flagError;
        var id = DirectoryId(r.Param("application_id"));
        var app = await LoadDirectoryApp(r, id) ?? throw new Failure(404, 10002, "Unknown application");
        if (!await IsDirectoryApplication(r, app)) throw new Failure(404, 10002, "Unknown application");
        var result = await ToDirectoryApplication(r, app);
        if (withLocalizations && result["directory_entry"] is Dictionary<string, object?> entry)
        {
            // Only en-US exists locally; the maps keep the documented ?map[string, string] shape.
            entry["short_description_localizations"] = new Dictionary<string, string> { ["en-US"] = entry["short_description"] as string ?? "" };
            entry["detailed_description_localizations"] = new Dictionary<string, string> { ["en-US"] = entry["detailed_description"] as string ?? "" };
        }
        return Results.Json(result, DirectoryJson);
    }

    // Boolean query validator: one value, true/false (or 1/0), like Discord's optional boolean.
    private static (bool Value, IResult? Error) ApplicationDirectoryQueryFlag(Request r, string field, bool fallback)
    {
        if (!r.Http.Request.Query.TryGetValue(field, out var values)) return (fallback, null);
        if (values.Count > 1)
            return (fallback, IntegrationEndpoints.FieldError(r.Http.Request, field, "Must have 1 or fewer values.", "BASE_TYPE_BAD_LENGTH"));
        var text = values.ToString();
        if (bool.TryParse(text, out var parsed)) return (parsed, null);
        return text switch
        {
            "1" => (true, null),
            "0" => (false, null),
            _ => (fallback, IntegrationEndpoints.FieldError(r.Http.Request, field, "Value must be a boolean", "BASE_TYPE_INVALID")),
        };
    }
}
