// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord API docs: resources/discovery (pages/resources/discovery.mdx, discord-userdoccers master).
// The other documented discovery routes already have native handlers (Community/Discovery.cs,
// Guilds/GuildClientRemainder.cs, Guilds/GuildMiscExtra.cs, Guilds/GuildExtras.cs). This file fills
// the three that had no counterpart:
//   GET /discovery/search      Search Published Guilds (unauthenticated)
//   GET /discovery/valid-term  Validate Discovery Search Term
//   GET /discovery/{guild_id}  Get Discovery Slug (unauthenticated)
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class DiscoveryDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api");
        // Literal segments outrank {guild_id:long}, so search/valid-term never hit the slug route.
        Map(api, "GET", "/discovery/search", SearchPublished, anonymous: true);
        Map(api, "GET", "/discovery/valid-term", ValidTerm);
        Map(api, "GET", "/discovery/{guild_id:long}", DiscoverySlug, anonymous: true);
    }

    private static void Map(RouteGroupBuilder api, string method, string path, Func<DocRequest, Task<IResult>> handler, bool anonymous = false)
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
                await using var request = new DocRequest(http, db, user ?? 0);
                return await handler(request);
            }
            catch (GuildError e) { return e.Result; }
            catch (JsonException) { return Results.Json(new { code = 50035, message = "Invalid JSON body" }, statusCode: 400); }
            catch (SqlException e) when (e.Number is 1205 or 2601 or 2627) { return Results.Json(new { code = 0, message = "Conflicting community operation; retry" }, statusCode: 409); }
        }));
        if (anonymous) endpoint.WithMetadata(new Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute());
    }

    private sealed class DocRequest(HttpContext http, SqlConnection db, long user) : IAsyncDisposable
    {
        public HttpContext Http => http;
        public SqlConnection Db => db;
        public long User => user;
        public CancellationToken Ct => http.RequestAborted;
        public string? Query(string name) => http.Request.Query.TryGetValue(name, out var value) ? value.ToString() : null;
        public async Task<object?> Scalar(string sql, params (string, object?)[] args)
        {
            await using var cmd = AccountSql.Command(db, sql, null, args);
            var result = await cmd.ExecuteScalarAsync(Ct);
            return result is DBNull ? null : result;
        }
        public async Task<List<Dictionary<string, object?>>> Rows(string sql, params (string, object?)[] args)
        {
            await using var cmd = AccountSql.Command(db, sql, null, args);
            await using var reader = await cmd.ExecuteReaderAsync(Ct);
            var rows = new List<Dictionary<string, object?>>();
            while (await reader.ReadAsync(Ct)) rows.Add(AccountSql.Row(reader, JsonColumns));
            return rows;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static readonly string[] JsonColumns = ["features", "primary_category"];

    // ---- discoverable guild projection (docs: Discoverable Guild Structure) -------------------------------

    private const string DiscoverableGuild = """
        SELECT g.id,g.name,g.icon,g.description,g.banner,g.splash,g.discovery_splash,g.features,g.vanity_url_code,
          COALESCE(NULLIF(g.preferred_locale,''),'en-US') preferred_locale,COALESCE(g.premium_subscription_count,0) premium_subscription_count,
          COALESCE(g.member_count,1) approximate_member_count,COALESCE(g.presence_count,0) approximate_presence_count,
          CAST(0 AS bit) auto_removed,g.primary_category_id,
          CASE WHEN EXISTS(SELECT 1 FROM OPENJSON(g.features) f WHERE f.value=N'DISCOVERABLE') THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END is_published,
          (SELECT c.id,c.name,c.is_primary,c.icon,JSON_QUERY(c.localizations) localizations FROM dbo.categories c WHERE c.id=g.primary_category_id
           FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) primary_category,
          p.discovery_metadata metadata,p.discovery_category_ids category_ids
        FROM dbo.guilds g LEFT JOIN dbo.guild_misc_profiles p ON p.guild_id=g.id
        """;

    // ---- GET /discovery/search: Search Published Guilds ---------------------------------------------------

    private static async Task<IResult> SearchPublished(DocRequest r)
    {
        // docs: Algolia proxy with the immutable filters approximate_member_count > 200,
        // approximate_presence_count > 0, auto_removed: false and is_published: true.
        // Locally is_published is the DISCOVERABLE feature (same projection as /discoverable-guilds).
        string query = (r.Query("query") ?? "").Trim();
        // discoveryPage(): floor(Number(v)) || fallback, clamped; malformed values never error.
        static int Page(string? raw, int fallback, int min, int max) =>
            Math.Clamp((int.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? (int)Math.Floor((double)n) : 0) is var value && value != 0 ? value : fallback, min, max);
        int limit = Page(r.Query("limit"), 48, 1, 48);
        int offset = Page(r.Query("offset"), 0, 0, 2999);
        string needle = query.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");
        var rows = await r.Rows(DiscoverableGuild + " " + """
            WHERE g.discovery_excluded=0
              AND EXISTS(SELECT 1 FROM OPENJSON(g.features) f WHERE f.value=N'DISCOVERABLE')
              AND COALESCE(g.member_count,0)>200 AND COALESCE(g.presence_count,0)>0
              AND (@needle=N'' OR g.name COLLATE Latin1_General_100_CI_AS LIKE @needle+N'%'
                   OR g.description COLLATE Latin1_General_100_CI_AS LIKE N'%'+@needle+N'%'
                   OR EXISTS(SELECT 1 FROM OPENJSON(CASE WHEN ISJSON(p.discovery_metadata)=1 THEN p.discovery_metadata ELSE N'{}' END,'$.keywords') k
                             WHERE k.value COLLATE Latin1_General_100_CI_AS LIKE N'%'+@needle+N'%'))
            ORDER BY CASE WHEN g.name COLLATE Latin1_General_100_CI_AS=@needle THEN 0 ELSE 1 END,g.discovery_weight DESC,g.member_count DESC,g.id
            OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY
            """, ("needle", needle), ("offset", offset), ("limit", limit));
        await AttachCategories(r, rows);
        foreach (var guild in rows)
        {
            CommunityEndpoints.CompleteDiscovery(guild);
            ApplyMetadata(guild, Take(guild, "metadata"), slugFields: false);
            // created_at and reasons_to_join are documented as slug-only (^2), so a search hit omits them.
            guild.Remove("reasons_to_join");
            guild.Remove("created_at");
            Take(guild, "category_ids");
        }
        return Results.Json(rows);
    }

    // ^3: categories are only included when searching discovery.
    private static async Task AttachCategories(DocRequest r, List<Dictionary<string, object?>> guilds)
    {
        if (guilds.Count == 0) return;
        var ids = guilds.Select(guild => Convert.ToInt64(guild["id"], CultureInfo.InvariantCulture)).ToArray();
        var profiles = (await r.Rows("SELECT guild_id,discovery_category_ids FROM dbo.guild_misc_profiles WHERE guild_id IN (SELECT TRY_CONVERT(bigint,value) FROM OPENJSON(@ids))",
                ("ids", JsonSerializer.Serialize(ids))))
            .ToDictionary(row => Convert.ToInt64(row["guild_id"], CultureInfo.InvariantCulture), row => row["discovery_category_ids"] as string);
        var categories = (await r.Rows("SELECT id,name,is_primary FROM dbo.categories ORDER BY id"))
            .ToDictionary(row => Convert.ToInt32(row["id"], CultureInfo.InvariantCulture),
                row => new JsonObject { ["id"] = Convert.ToInt32(row["id"], CultureInfo.InvariantCulture), ["name"] = row["name"] as string, ["is_primary"] = row["is_primary"] is true });
        foreach (var guild in guilds)
        {
            long guildId = Convert.ToInt64(guild["id"], CultureInfo.InvariantCulture);
            var wanted = new List<int>();
            if (guild["primary_category_id"] is not null) wanted.Add(Convert.ToInt32(guild["primary_category_id"], CultureInfo.InvariantCulture));
            if (profiles.GetValueOrDefault(guildId) is string raw)
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                        foreach (var item in doc.RootElement.EnumerateArray())
                            if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int id) && !wanted.Contains(id)) wanted.Add(id);
                }
                catch (JsonException) { }
            var list = new JsonArray();
            foreach (int id in wanted.Take(5)) if (categories.TryGetValue(id, out var category)) list.Add(category.DeepClone());
            guild["categories"] = list;
        }
    }

    // ---- GET /discovery/{guild_id}: Get Discovery Slug ----------------------------------------------------

    private static async Task<IResult> DiscoverySlug(DocRequest r)
    {
        long guildId = Convert.ToInt64(r.Http.Request.RouteValues["guild_id"], CultureInfo.InvariantCulture);
        // docs: requires the guild to be discoverable and published, or to have CREATOR_STORE_PAGE.
        var guild = (await r.Rows(DiscoverableGuild + " " + """
            WHERE g.id=@g AND (
              (g.discovery_excluded=0 AND EXISTS(SELECT 1 FROM OPENJSON(g.features) f WHERE f.value=N'DISCOVERABLE'))
              OR EXISTS(SELECT 1 FROM OPENJSON(g.features) f WHERE f.value=N'CREATOR_STORE_PAGE'))
            """, ("g", guildId))).SingleOrDefault() ?? throw GuildError.Guild();
        var features = guild["features"] is JsonElement list
            ? list.EnumerateArray().Select(feature => feature.GetString()).ToArray() : [];
        bool discoverable = features.Contains("DISCOVERABLE");
        bool creatorStorePage = features.Contains("CREATOR_STORE_PAGE");
        string slug = Slug(guild["name"] as string ?? "", guildId);
        var response = new Dictionary<string, object?> { ["slug"] = slug };
        if (discoverable)
        {
            CommunityEndpoints.CompleteDiscovery(guild);
            ApplyMetadata(guild, Take(guild, "metadata"), slugFields: true);
            if (Take(guild, "category_ids") is string rawIds)
                try { guild["category_ids"] = JsonNode.Parse(rawIds)?.DeepClone() ?? new JsonArray(); }
                catch (JsonException) { guild["category_ids"] = new JsonArray(); }
            response["guild"] = guild;
        }
        else
        {
            Take(guild, "metadata");
            Take(guild, "category_ids");
        }
        if (creatorStorePage) response["store_page"] = await StorePage(r, guild, guildId, slug);
        return Results.Json(response);
    }

    // {name-slug}-{guild_id}; the role subscription settings example uses the same store_page_slug shape.
    private static string Slug(string name, long guildId)
    {
        var builder = new StringBuilder();
        foreach (var rune in name.Normalize(NormalizationForm.FormKD).EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune)) builder.Append(Rune.ToLowerInvariant(rune));
            else if (builder.Length > 0 && builder[^1] != '-') builder.Append('-');
        }
        string slug = builder.ToString().Trim('-');
        if (slug.Length == 0) slug = "server";
        if (slug.Length > 80) slug = slug[..80].Trim('-');
        return slug + "-" + guildId.ToString(CultureInfo.InvariantCulture);
    }

    // docs: Monetization Store Page Structure. Role subscription data is the guilds-missing stub store.
    private static async Task<object> StorePage(DocRequest r, Dictionary<string, object?> guild, long guildId, string slug)
    {
        JsonObject meta = new();
        if (await r.Scalar("SELECT [value] FROM dbo.config WHERE [key]=@k", ("k", "missing_guilds:" + guildId.ToString(CultureInfo.InvariantCulture) + ":role-subscriptions")) is string raw)
            try { if (JsonNode.Parse(raw) is JsonObject parsed) meta = parsed; } catch (JsonException) { }
        var groupListings = new JsonArray();
        if (meta["group_listings"] is JsonObject groups)
            foreach (var (_, value) in groups) if (value is not null) groupListings.Add(value.DeepClone());
        var settings = new JsonObject
        {
            ["guild_id"] = guildId.ToString(CultureInfo.InvariantCulture),
            ["full_server_gate"] = false,
            ["description"] = null,
            ["server_shop_tab_order"] = 1,
            ["store_page_primary_color"] = null,
            ["store_page_trailer_url"] = null,
            ["store_page_show_subscriber_count"] = false,
            ["store_page_guild_products_default_sort"] = 1,
            ["cover_image_asset"] = null,
            ["store_page_slug"] = slug,
        };
        return new
        {
            guild = new
            {
                id = guildId.ToString(CultureInfo.InvariantCulture),
                name = guild["name"],
                icon_hash = guild["icon"],
                approximate_member_count = guild["approximate_member_count"],
                approximate_presence_count = guild["approximate_presence_count"],
                locked_server = false,
                invite = (object?)null,
            },
            role_subscription = new
            {
                settings,
                group_listings = groupListings,
                trials = Array.Empty<object>(),
                subscriber_count = (int?)null,
                benefit_channels = Array.Empty<object>(),
                benefit_emojis = Array.Empty<object>(),
                purchase_page_invite = (object?)null,
            },
        };
    }

    // ---- GET /discovery/valid-term: Validate Discovery Search Term ----------------------------------------

    private static Task<IResult> ValidTerm(DocRequest r)
    {
        // docs: term is required and the answer is { valid }. The native server has no profanity
        // word list, so validity is a structural check: non-empty, at most 100 characters and
        // containing at least one letter or digit.
        string? raw = r.Query("term");
        if (raw is null) return Task.FromResult<IResult>(GuildError.Invalid("term"));
        string term = raw.Trim();
        bool valid = term.Length is > 0 and <= 100 && term.EnumerateRunes().Any(Rune.IsLetterOrDigit);
        return Task.FromResult(Results.Json(new { valid }));
    }

    // ---- shared helpers -----------------------------------------------------------------------------------

    private static string? Take(Dictionary<string, object?> guild, string key) =>
        guild.Remove(key, out var value) ? value as string : null;

    // keywords is a base discoverable-guild field; reasons_to_join/social_links/about are slug-only (^2).
    private static void ApplyMetadata(Dictionary<string, object?> guild, string? metadata, bool slugFields)
    {
        if (metadata is null) return;
        JsonObject? data = null;
        try { data = JsonNode.Parse(metadata) as JsonObject; } catch (JsonException) { }
        if (data is null) return;
        if (data["keywords"] is JsonArray keywords) guild["keywords"] = keywords.DeepClone();
        if (!slugFields) return;
        if (data["reasons_to_join"] is JsonArray reasons) guild["reasons_to_join"] = reasons.DeepClone();
        if (data.TryGetPropertyValue("social_links", out var socialLinks)) guild["social_links"] = socialLinks?.DeepClone();
        if (data.TryGetPropertyValue("about", out var about)) guild["about"] = about?.DeepClone();
    }
}
