// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/resources/guild-template.mdx
// (https://docs.discord.food/resources/guild-template, discord-userdoccers master).
//
// All seven RouteHeaders on the page are already served by
// Controllers/API/Guilds/GuildTemplates.cs (mapped from GuildEndpoints.MapGuilds):
//   GET    /guilds/templates/{template.code}      UseTemplate (read)
//   POST   /guilds/templates/{template.code}      UseTemplate (instantiate)
//   GET    /guilds/{guild.id}/templates           ListTemplates
//   POST   /guilds/{guild.id}/templates           ChangeTemplate (create)
//   PUT    /guilds/{guild.id}/templates/{code}    ChangeTemplate (sync)
//   PATCH  /guilds/{guild.id}/templates/{code}    ChangeTemplate (modify)
//   DELETE /guilds/{guild.id}/templates/{code}    ChangeTemplate (delete)
//
// The remaining documented difference is that GET /guilds/templates/{code} is
// unauthenticated: the RouteHeader carries `unauthenticated`, the official OpenAPI
// security is [{}, BotToken], and OperationRoutes already rate-limits it as an
// anonymous bucket. The shared Map() helper always resolves a session first, so an
// anonymous caller currently gets 401. The middleware below answers only anonymous GETs
// of that exact route and leaves every other request to the existing endpoint, so no
// route is registered twice.
using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static class GuildTemplateDocGapsEndpoints
{
    private const string TemplatePath = "/api/guilds/templates";
    private const string TemplateFields = "SELECT id,code,name,description,usage_count,creator_id,created_at,updated_at,source_guild_id,serialized_source_guild AS snapshot FROM dbo.templates";
    private static readonly HttpClient DiscordTemplates = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 1_048_576 };

    public static void Map(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            if (HttpMethods.IsGet(context.Request.Method)
                && string.IsNullOrEmpty(context.Request.Headers.Authorization)
                && context.Request.Path.StartsWithSegments(TemplatePath, out var remainder)
                && remainder.Value?.Trim('/') is { Length: > 0 } code
                && !code.Contains('/'))
            {
                await GetTemplate(context, code);
                return;
            }
            await next(context);
        });
    }

    private static GuildError UnknownTemplate() => new(404, 10057, "Unknown guild template");

    private static async Task GetTemplate(HttpContext http, string code)
    {
        var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
        await using var db = await database.OpenAsync(http.RequestAborted);
        var store = new GuildStore(db, null, http.RequestAborted);
        try
        {
            await Results.Json(await ResolveTemplate(http, store, code)).ExecuteAsync(http);
        }
        catch (GuildError error) { await error.Result.ExecuteAsync(http); }
        catch (JsonException) { await GuildError.Invalid("JSON").Result.ExecuteAsync(http); }
    }

    // Same resolution order as GuildTemplates.ResolveTemplate: local code first, then the
    // discord: provider and the external: raw template (instance settings gate each one).
    private static async Task<JsonElement> ResolveTemplate(HttpContext http, GuildStore db, string code)
    {
        if (!await Setting(http, db, "templates_enabled", true)) throw GuildError.Denied();
        if (code.StartsWith("discord:", StringComparison.Ordinal))
        {
            if (!await Setting(http, db, "templates_allowDiscordTemplates", true)) throw GuildError.Denied();
            string key = code[8..];
            if (key.Length is < 1 or > 128 || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))) throw UnknownTemplate();
            try
            {
                using var response = await DiscordTemplates.GetAsync("https://discord.com/api/v9/guilds/templates/" + key, http.RequestAborted);
                if (response.StatusCode == HttpStatusCode.NotFound) throw UnknownTemplate();
                if (!response.IsSuccessStatusCode) throw new GuildError(502, 0, "Template provider unavailable");
                return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(http.RequestAborted));
            }
            catch (HttpRequestException) { throw new GuildError(502, 0, "Template provider unavailable"); }
            catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested) { throw new GuildError(502, 0, "Template provider timed out"); }
        }
        if (code.StartsWith("external:", StringComparison.Ordinal))
        {
            if (!await Setting(http, db, "templates_allowRaws", true)) throw GuildError.Denied();
            // Upstream returns the literal text of the raw template, not a fetched URL.
            return JsonSerializer.SerializeToElement(code[9..]);
        }
        var row = (await db.Rows(TemplateFields + " WHERE code=@code", ("code", code))).SingleOrDefault() ?? throw UnknownTemplate();
        return await ProjectTemplate(http, row);
    }

    // Mirrors GuildTemplates.TemplateProjection: drop the internal id, expose the snapshot,
    // hydrate the creator as a partial user object. is_dirty stays null on this anonymous
    // path: it is documented as a nullable boolean and the canonical dirty check needs the
    // source guild's live serialization, which the existing authenticated route computes.
    private static async Task<JsonElement> ProjectTemplate(HttpContext http, GuildRow row)
    {
        row["serialized_source_guild"] = JsonSerializer.Deserialize<JsonElement>((string)row["snapshot"]!);
        row.Remove("snapshot");
        row.Remove("id");
        row["creator"] = row["creator_id"] is string creator
            ? await EfAccountReads.User(http, Convert.ToInt64(creator, CultureInfo.InvariantCulture), false, http.RequestAborted)
            : null;
        row["is_dirty"] = null;
        return JsonSerializer.SerializeToElement(row);
    }

    private static async Task<T> Setting<T>(HttpContext http, GuildStore db, string key, T fallback)
    {
        var section = http.RequestServices.GetRequiredService<IConfiguration>().GetSection("Spacebar:" + key.Replace('_', ':'));
        if (section.Exists()) return section.Get<T>()!;
        string? json;
        await using (var context = GuildEfWrites.Bound(db))
            json = await context.ConfigEntries.AsNoTracking().Where(entry => entry.Key == key).Select(entry => entry.Value).FirstOrDefaultAsync(http.RequestAborted);
        return json == null ? fallback : JsonSerializer.Deserialize<T>(json) ?? fallback;
    }
}
