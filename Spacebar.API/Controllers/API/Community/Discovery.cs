// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Spacebar.Server;

public static partial class CommunityEndpoints
{
    private static void MapDiscovery(RouteGroupBuilder api)
    {
        Route(api,"GET","/discovery/categories",Categories);
        Route(api,"GET","/discoverable-guilds",r => Discover(r,false));
        Route(api,"GET","/guild-recommendations",r => Discover(r,true));
        Route(api,"GET","/guilds/{guild_id:long}/discovery-requirements",DiscoveryRequirements);
        // rigel guilds/mod.rs {guild_id}/discovery application lifecycle; the application itself
        // is stored in the same guild_misc_profiles.discovery_metadata document as
        // /guilds/{guild_id}/discovery-metadata (Guilds/GuildMiscExtra.cs).
        Route(api,"GET","/guilds/{guild_id:long}/discovery",GetDiscoveryApplication);
        Route(api,"POST","/guilds/{guild_id:long}/discovery",ApplyDiscovery);
        Route(api,"PATCH","/guilds/{guild_id:long}/discovery",EditDiscoveryApplication);
        Route(api,"DELETE","/guilds/{guild_id:long}/discovery",WithdrawDiscoveryApplication);
        // Doc-gap routes for pages/resources/discovery.mdx. Literal segments outrank {guild_id:long},
        // so search/valid-term never hit the slug route.
        Route(api,"GET","/discovery/search",SearchPublished,anonymous:true);
        Route(api,"GET","/discovery/valid-term",ValidTerm);
        // Rigel discovery.rs browse/join/preview routes; /discovery/guilds shares the
        // /discoverable-guilds document and filters (category is an alias of categories).
        Route(api,"GET","/discovery/guilds",r => Discover(r,false));
        Route(api,"GET","/discovery/guilds/{guild_id:long}/channels/{channel_id:long}",DiscoveryChannel);
        Route(api,"POST","/discovery/guilds/{guild_id:long}/join",JoinDiscoveryGuild);
        Route(api,"GET","/discovery/{guild_id:long}",DiscoverySlug,anonymous:true);
    }
    private const string Discoverable = "(@all=1 OR EXISTS(SELECT 1 FROM OPENJSON(g.features) f WHERE f.value=N'DISCOVERABLE'))";
    private const string DiscoveryFields = """
        SELECT g.id,g.name,g.icon,g.description,g.banner,g.splash,g.discovery_splash,g.features,NULL vanity_url_code,
          COALESCE(NULLIF(g.preferred_locale,''),'en') preferred_locale,COALESCE(g.premium_subscription_count,0) premium_subscription_count,
          COALESCE(g.member_count,1) approximate_member_count,COALESCE(g.presence_count,0) approximate_presence_count,
          CAST(0 AS bit) auto_removed,g.primary_category_id,CASE WHEN EXISTS(SELECT 1 FROM OPENJSON(g.features) f WHERE f.value=N'DISCOVERABLE') THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END is_published,
          (SELECT c.id,c.name,c.is_primary,c.icon,JSON_QUERY(c.localizations) localizations FROM dbo.categories c WHERE c.id=g.primary_category_id
           FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) primary_category FROM dbo.guilds g
        """;
    internal static void CompleteDiscovery(Dictionary<string,object?> guild)
    {
        guild["created_at"]=DateTimeOffset.FromUnixTimeMilliseconds((ParseId(guild["id"] as string,"id")>>22)+1420070400000L);
        guild["keywords"]=Array.Empty<string>();
        guild["reasons_to_join"]=Array.Empty<object>();
        // toDiscoverableGuild: primary_category_id is the category's id only when the category resolves, else 0.
        if (guild["primary_category"]==null) { guild.Remove("primary_category"); guild["primary_category_id"]=0; }
    }
    private static async Task<IResult> Categories(Request r)
    {
        string locale = r.Query("locale") ?? "en_US";
        bool primary = r.Query("primary_only")?.ToLowerInvariant() switch { null or "false" or "0" => false, "true" or "1" => true, _ => throw Invalid("Invalid primary_only") };
        var rows = await r.Rows("SELECT id,name,localizations,is_primary FROM dbo.categories WHERE @primary=0 OR is_primary=1 ORDER BY id",("primary",primary));
        foreach (var row in rows)
        {
            if (row["localizations"] is JsonElement names && names.ValueKind==JsonValueKind.Object && names.TryGetProperty(locale,out var localized) && localized.ValueKind==JsonValueKind.String) row["name"]=localized.GetString();
            row.Remove("localizations");
        }
        return Results.Json(rows);
    }

    private static async Task<IResult> Discover(Request r,bool recommendations)
    {
        bool showAll = await r.Setting("guild_discovery_showAllGuilds",false);
        // discoveryPage(): floor(Number(v)) || fallback, clamped (limit 1..48, offset 0..10000) -- never an error.
        static int Page(string? raw, int fallback, int min, int max) =>
            Math.Clamp((int.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) ? (int)Math.Floor((double)n) : 0) is var value && value != 0 ? value : fallback, min, max);
        int limit = Page(r.Query("limit"),await r.Setting("guild_discovery_limit",24),1,48);
        int offset = recommendations ? 0 : Page(r.Query("offset"),await r.Setting("guild_discovery_offset",0),0,10000);
        bool hideJoined = !recommendations && await r.Setting("guild_discovery_hideJoinedGuilds",true);
        // discoveryCategories(): split on commas, keep every non-negative integer id (duplicates collapse).
        var categories = new List<int>();
        // /discovery/guilds (rigel) names the filter "category"; /discoverable-guilds uses "categories".
        foreach (var part in string.Join(',', new[] { r.Query("categories"), r.Query("category") }.Where(value => !string.IsNullOrEmpty(value))).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (int.TryParse(part, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var category) && category >= 0 && !categories.Contains(category)) categories.Add(category);
        string categoryIds = System.Text.Json.JsonSerializer.Serialize(categories);
        var rows = await r.Rows(DiscoveryFields + " WHERE g.discovery_excluded=0 AND " + Discoverable + """
             AND (@categories=0 OR g.primary_category_id IN (SELECT value FROM OPENJSON(@ids)))
             AND (@hide=0 OR NOT EXISTS(SELECT 1 FROM dbo.members m WHERE m.guild_id=g.id AND m.id=@u))
             ORDER BY g.discovery_weight DESC,g.member_count DESC,g.id OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY
            """,("all",showAll),("hide",hideJoined),("categories",categories.Count),("ids",categoryIds),("u",r.User),("offset",offset),("limit",limit));
        foreach (var guild in rows) CompleteDiscovery(guild);
        // discord-oss handlers/Discovery.ts searchLocalDiscovery: `total` is the COUNT(*) over the same
        // filter before OFFSET/FETCH, not the size of the returned page.
        long total = Convert.ToInt64(await r.Scalar("SELECT COUNT_BIG(*) FROM dbo.guilds g WHERE g.discovery_excluded=0 AND " + Discoverable + """
             AND (@categories=0 OR g.primary_category_id IN (SELECT value FROM OPENJSON(@ids)))
             AND (@hide=0 OR NOT EXISTS(SELECT 1 FROM dbo.members m WHERE m.guild_id=g.id AND m.id=@u))
            """,("all",showAll),("hide",hideJoined),("categories",categories.Count),("ids",categoryIds),("u",r.User)));
        if (recommendations) return Results.Json(new { recommended_guilds=rows,load_id="server_recs/"+Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) });
        return Results.Json(new { total,guilds=rows,offset,limit });
    }

    // ---- /discovery/guilds/{guild_id}/channels/{channel_id}: preview a discovery channel ------
    private static async Task<IResult> DiscoveryChannel(Request r)
    {
        long guild = r.Guild, channel = r.Key("channel_id");
        // Only listed guilds are previewable: not excluded and carrying DISCOVERABLE.
        if (await r.Scalar("SELECT 1 FROM dbo.guilds g WHERE g.id=@g AND g.discovery_excluded=0 AND " + Discoverable,
                ("g", guild), ("all", false)) is null) throw GuildError.Guild();
        // The channel must belong to that guild; the shared channel projection keeps the document identical.
        var row = (await r.Rows(GuildEndpoints.ChannelSelect + " WHERE c.id=@c AND c.guild_id=@g", ("c", channel), ("g", guild))).FirstOrDefault()
            ?? throw GuildError.Channel();
        return Results.Json(row);
    }

    // ---- POST /discovery/guilds/{guild_id}/join: join from the discovery browser ---------------
    private static async Task<IResult> JoinDiscoveryGuild(Request r)
    {
        long guild = r.Guild;
        await r.Begin();
        if (await r.Scalar("SELECT 1 FROM dbo.guilds g WHERE g.id=@g AND g.discovery_excluded=0 AND " + Discoverable,
                ("g", guild), ("all", false)) is null) throw GuildError.Guild();
        // Idempotent: an existing membership is not an error and emits nothing.
        if (await r.Scalar("SELECT 1 FROM dbo.members WITH (UPDLOCK,HOLDLOCK) WHERE guild_id=@g AND id=@u", ("g", guild), ("u", r.User)) != null)
        {
            await r.Commit();
            return Results.NoContent();
        }
        if (await r.Scalar("SELECT 1 FROM dbo.bans WHERE guild_id=@g AND user_id=@u", ("g", guild), ("u", r.User)) != null)
            throw new Failure(403, 40007, "The user is banned from this guild");
        if (Convert.ToInt64(await r.Scalar("SELECT COUNT(*) FROM dbo.members WHERE id=@u", ("u", r.User))) >= await r.Setting("limits_user_maxGuilds", 1048576))
            throw new Failure(403, 30001, "Maximum number of guilds reached");
        if (await r.Scalar("SELECT 1 FROM dbo.guilds WITH (UPDLOCK) WHERE id=@g AND member_count>=max_members", ("g", guild)) != null)
            throw new Failure(403, 30019, "Maximum number of guild members reached");
        var join = new GuildRequest(r.Http, new GuildStore(r.Db, r.Tx, r.Ct), r.User, r.Http.RequestServices.GetRequiredService<SpacebarSnowflake>());
        // join_source_type 3 is discovery (GuildInsightsReports.JoinSources). This inserts the member
        // row and queues GUILD_MEMBER_ADD/GUILD_CREATE exactly like the invite join path.
        await GuildEndpoints.JoinByInvite(join, guild, null, null, 3);
        await r.Commit();
        foreach (var (recipient, name, data) in join.Events) r.Events.PublishToUser(recipient, name, data);
        return Results.NoContent();
    }

    private static async Task<IResult> DiscoveryRequirements(Request r)
    {
        // discord-oss discovery-requirements.ts uses route({}) -- authentication only, no guild
        // permission or membership probe -- and returns the document straight from the path id.
        // Upstream permits discovery regardless of age, membership count or engagement.
        return Results.Json(new { guild_id=Id(r.Guild),safe_environment=true,healthy=true,health_score_pending=false,size=true,nsfw_properties=new {},
            @protected=true,sufficient=true,sufficient_without_grace_period=true,valid_rules_channel=true,retention_healthy=true,engagement_healthy=true,age=true,
            minimum_age=0,minimum_size=0,health_score=new { avg_nonnew_participators=0,avg_nonnew_communicators=0,num_intentful_joiners=0,perc_ret_w1_intentful=0 } });
    }

    // ---- Discovery page doc gaps (pages/resources/discovery.mdx) -----------------------------
    // The other documented discovery routes already have native handlers (this file,
    // Guilds/GuildClientRemainder.cs, Guilds/GuildMiscExtra.cs, Guilds/GuildExtras.cs); these
    // three had no counterpart:
    //   GET /discovery/search      Search Published Guilds (unauthenticated)
    //   GET /discovery/valid-term  Validate Discovery Search Term
    //   GET /discovery/{guild_id}  Get Discovery Slug (unauthenticated)

    // ---- discoverable guild projection (docs: Discoverable Guild Structure) -----------------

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

    // ---- GET /discovery/search: Search Published Guilds --------------------------------------

    private static async Task<IResult> SearchPublished(Request r)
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
            CompleteDiscovery(guild);
            ApplyMetadata(guild, Take(guild, "metadata"), slugFields: false);
            // created_at and reasons_to_join are documented as slug-only (^2), so a search hit omits them.
            guild.Remove("reasons_to_join");
            guild.Remove("created_at");
            Take(guild, "category_ids");
        }
        return Results.Json(rows);
    }

    // ^3: categories are only included when searching discovery.
    private static async Task AttachCategories(Request r, List<Dictionary<string, object?>> guilds)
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

    // ---- GET /discovery/{guild_id}: Get Discovery Slug ---------------------------------------

    private static async Task<IResult> DiscoverySlug(Request r)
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
            CompleteDiscovery(guild);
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
    private static async Task<object> StorePage(Request r, Dictionary<string, object?> guild, long guildId, string slug)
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

    // ---- GET /discovery/valid-term: Validate Discovery Search Term ---------------------------

    private static Task<IResult> ValidTerm(Request r)
    {
        // docs: term is required and the answer is { valid }. The native server has no profanity
        // word list, so validity is a structural check: non-empty, at most 100 characters and
        // containing at least one letter or digit.
        string? rawTerm = r.Query("term");
        if (rawTerm is null) return Task.FromResult<IResult>(GuildError.Invalid("term"));
        string term = rawTerm.Trim();
        bool valid = term.Length is > 0 and <= 100 && term.EnumerateRunes().Any(Rune.IsLetterOrDigit);
        return Task.FromResult(Results.Json(new { valid }));
    }

    // ---- shared helpers ----------------------------------------------------------------------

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

    // ---- guild discovery application (rigel discovery_service.rs) ---------------------------
    // Native has no discovery_applications table: the application lives in the same
    // guild_misc_profiles.discovery_metadata JSON document as the Discord-shaped
    // /guilds/{id}/discovery-metadata fields, under "application". Publishing is the
    // DISCOVERABLE guild feature, exactly what the discovery listing reads.

    private const string DiscoveryApplicationKey = "application";

    private static async Task<(Dictionary<string, object?> Guild, JsonObject Metadata)> DiscoveryProfile(Request r)
    {
        var guild = (await r.Rows("""
            SELECT g.id,g.name,g.icon,g.nsfw,g.features,g.verification_level,p.discovery_metadata metadata
            FROM dbo.guilds g LEFT JOIN dbo.guild_misc_profiles p ON p.guild_id=g.id WHERE g.id=@g
            """, ("g", r.Guild))).SingleOrDefault() ?? throw Missing(10004, "Guild");
        JsonObject metadata;
        try { metadata = JsonNode.Parse((string?)guild["metadata"] ?? "{}") as JsonObject ?? new JsonObject(); }
        catch (JsonException) { metadata = new JsonObject(); }
        return (guild, metadata);
    }

    private static JsonObject? DiscoveryApplication(JsonObject metadata) =>
        metadata[DiscoveryApplicationKey] as JsonObject;

    private static string Iso(long millis) =>
        DateTimeOffset.FromUnixTimeMilliseconds(millis).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static long NowMillis() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static JsonObject DiscoveryApplicationResponse(long guild, JsonObject app) => new()
    {
        ["guild_id"] = Id(guild),
        ["status"] = app["status"]?.GetValue<string>() ?? "pending",
        ["description"] = app["description"]?.GetValue<string>() ?? "",
        ["category_type"] = app["category_type"]?.GetValue<int>() ?? 0,
        ["primary_language"] = app["primary_language"]?.GetValue<string>() ?? "en-US",
        ["custom_tags"] = app["custom_tags"]?.DeepClone() ?? new JsonArray(),
        ["applied_at"] = app["applied_at"]?.GetValue<string>(),
        ["reviewed_at"] = app["reviewed_at"]?.GetValue<string>(),
        ["review_reason"] = app["review_reason"]?.GetValue<string>(),
        ["removed_at"] = app["removed_at"]?.GetValue<string>(),
        ["removal_reason"] = app["removal_reason"]?.GetValue<string>(),
    };

    private static Task SaveDiscoveryMetadata(Request r, JsonObject metadata) => r.Execute("""
        IF NOT EXISTS(SELECT 1 FROM dbo.guild_misc_profiles WITH (UPDLOCK,HOLDLOCK) WHERE guild_id=@g)
          INSERT dbo.guild_misc_profiles(guild_id) VALUES(@g);
        UPDATE dbo.guild_misc_profiles SET discovery_metadata=@data WHERE guild_id=@g;
        """, ("g", r.Guild), ("data", metadata.ToJsonString()));

    private static async Task<bool> DiscoveryEnabled(Request r) => await r.Setting("guild_discovery_enabled", true);

    // The published flag is the DISCOVERABLE feature the listing queries read; applying also
    // raises the verification level to Low like rigel's apply handler.
    private static async Task<bool> SetDiscoverable(Request r, bool enabled)
    {
        var row = (await r.Rows("SELECT features,verification_level FROM dbo.guilds WITH (UPDLOCK,HOLDLOCK) WHERE id=@g", ("g", r.Guild))).Single();
        var features = row["features"] is JsonElement list && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(x => x.GetString()!).ToList() : [];
        bool changed = enabled ? !features.Contains("DISCOVERABLE") : features.Remove("DISCOVERABLE");
        if (!changed) return false;
        if (enabled) features.Add("DISCOVERABLE");
        int level = Math.Max(Convert.ToInt32(row["verification_level"], CultureInfo.InvariantCulture), enabled ? 1 : 0);
        await r.Execute("UPDATE dbo.guilds SET features=@f, verification_level=@v WHERE id=@g",
            ("f", JsonSerializer.Serialize(features)), ("v", level), ("g", r.Guild));
        return true;
    }

    private static async Task PublishGuildUpdate(Request r)
    {
        var row = (await r.Rows("SELECT features,verification_level FROM dbo.guilds WHERE id=@g", ("g", r.Guild))).Single();
        r.Events.PublishToGuild(r.Guild, "GUILD_UPDATE", new { id = Id(r.Guild), features = row["features"], verification_level = row["verification_level"] });
    }

    private static string DiscoveryDescription(JsonElement body)
    {
        string description = Text(body, "description", 300, 10, true)!.Trim();
        if (description.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))) throw Invalid("description");
        return description;
    }

    private static int DiscoveryCategory(JsonElement body)
    {
        if (!body.TryGetProperty("category_type", out var value) || value.ValueKind == JsonValueKind.Null) throw Invalid("category_type");
        return Number(body, "category_type", 0, 0, 8);
    }

    private static string DiscoveryLanguage(JsonElement body)
    {
        if (!body.TryGetProperty("primary_language", out var value) || value.ValueKind == JsonValueKind.Null) return "en-US";
        string text = GuildInput.String(value, "primary_language", 0, 16).Trim();
        if (text.Length == 0) return "en-US";
        var parts = text.Replace('_', '-').Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 1 or > 3 || parts[0].Length != 2 || !parts[0].All(char.IsAsciiLetter) ||
            parts.Skip(1).Any(part => part.Length is < 2 or > 8 || !part.All(char.IsAsciiLetterOrDigit))) throw Invalid("primary_language");
        return parts[0].ToLowerInvariant() + (parts.Length > 1 ? "-" + string.Join('-', parts.Skip(1).Select(part => part.Length == 2 ? part.ToUpperInvariant() : part)) : "");
    }

    private static JsonArray DiscoveryTags(JsonElement body)
    {
        var tags = new JsonArray();
        if (!body.TryGetProperty("custom_tags", out var value) || value.ValueKind == JsonValueKind.Null) return tags;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 10) throw Invalid("custom_tags");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) throw Invalid("custom_tags");
            string tag = item.GetString()!.Trim().ToLowerInvariant();
            if (tag.Length is < 2 or > 30 || !char.IsLetterOrDigit(tag[0]) ||
                !tag.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '+' or '&')) throw Invalid("custom_tags");
            if (seen.Add(tag)) tags.Add(tag);
        }
        return tags;
    }

    private static Failure DiscoveryAlreadyApplied() => new(400, 50035, "This community already has an active discovery application.");
    private static Failure DiscoveryAlreadyReviewed() => new(400, 50035, "This discovery application has already been reviewed and cannot be edited.");

    // GET /guilds/{id}/discovery: DiscoveryStatusResponse. MANAGE_GUILD.
    private static async Task<IResult> GetDiscoveryApplication(Request r)
    {
        var (_, metadata) = await DiscoveryProfile(r);
        await r.GuildPermission(r.Guild, ManageGuild);
        var app = DiscoveryApplication(metadata);
        int min = await r.Setting("guild_discovery_minMemberCount", 1);
        long members = Convert.ToInt64(await r.Scalar("SELECT COUNT(*) FROM dbo.members WHERE guild_id=@g", ("g", r.Guild)), CultureInfo.InvariantCulture);
        return Results.Json(new
        {
            application = app == null ? null : DiscoveryApplicationResponse(r.Guild, app),
            eligible = await DiscoveryEnabled(r) && members >= min,
            min_member_count = min
        });
    }

    // POST /guilds/{id}/discovery: apply (or re-apply after a rejection when auto-approval is off).
    private static async Task<IResult> ApplyDiscovery(Request r)
    {
        if (!await DiscoveryEnabled(r)) throw Invalid("Discovery is disabled on this instance");
        var body = await r.Body();
        GuildInput.Only(body, "description", "category_type", "primary_language", "custom_tags");
        string description = DiscoveryDescription(body);
        int category = DiscoveryCategory(body);
        string language = DiscoveryLanguage(body);
        var tags = DiscoveryTags(body);
        await r.Begin();
        var (guild, metadata) = await DiscoveryProfile(r);
        await r.GuildPermission(r.Guild, ManageGuild);
        if (guild["nsfw"] is true) throw Invalid("NSFW communities cannot apply for discovery");
        int min = await r.Setting("guild_discovery_minMemberCount", 1);
        long members = Convert.ToInt64(await r.Scalar("SELECT COUNT(*) FROM dbo.members WHERE guild_id=@g", ("g", r.Guild)), CultureInfo.InvariantCulture);
        if (members < min) throw Invalid($"This community needs at least {min} members to apply for discovery.");
        bool autoApprove = await r.Setting("guild_discovery_autoApprove", true);
        var existing = DiscoveryApplication(metadata);
        switch ((string?)existing?["status"])
        {
            case "approved": throw DiscoveryAlreadyApplied();
            case "pending" when !autoApprove: throw DiscoveryAlreadyApplied();
            case "removed": throw Forbidden();
            case "rejected": autoApprove = false; break;
        }
        long now = NowMillis();
        var app = new JsonObject
        {
            ["status"] = autoApprove ? "approved" : "pending",
            ["description"] = description,
            ["category_type"] = category,
            ["primary_language"] = language,
            ["custom_tags"] = tags,
            ["applied_at"] = Iso(now),
            ["reviewed_at"] = autoApprove ? Iso(now) : null,
            ["review_reason"] = null,
            ["removed_at"] = null,
            ["removal_reason"] = null,
        };
        metadata[DiscoveryApplicationKey] = app;
        await SaveDiscoveryMetadata(r, metadata);
        bool published = autoApprove && await SetDiscoverable(r, true);
        await r.Commit();
        if (published) await PublishGuildUpdate(r);
        return Results.Json(DiscoveryApplicationResponse(r.Guild, app));
    }

    // PATCH /guilds/{id}/discovery: edit a pending/approved application.
    private static async Task<IResult> EditDiscoveryApplication(Request r)
    {
        if (!await DiscoveryEnabled(r)) throw Invalid("Discovery is disabled on this instance");
        await r.Begin();
        var (_, metadata) = await DiscoveryProfile(r);
        await r.GuildPermission(r.Guild, ManageGuild);
        var body = await r.Body();
        GuildInput.Only(body, "description", "category_type", "primary_language", "custom_tags");
        var app = DiscoveryApplication(metadata) ?? throw new Failure(404, 0, "Discovery application not found.");
        if ((string?)app["status"] is "rejected" or "removed") throw DiscoveryAlreadyReviewed();
        if (body.TryGetProperty("description", out _)) app["description"] = DiscoveryDescription(body);
        if (body.TryGetProperty("category_type", out _)) app["category_type"] = DiscoveryCategory(body);
        if (body.TryGetProperty("primary_language", out _)) app["primary_language"] = DiscoveryLanguage(body);
        if (body.TryGetProperty("custom_tags", out _)) app["custom_tags"] = DiscoveryTags(body);
        metadata[DiscoveryApplicationKey] = app;
        await SaveDiscoveryMetadata(r, metadata);
        await r.Commit();
        return Results.Json(DiscoveryApplicationResponse(r.Guild, app));
    }

    // DELETE /guilds/{id}/discovery: withdraw; also unpublishes the guild.
    private static async Task<IResult> WithdrawDiscoveryApplication(Request r)
    {
        if (!await DiscoveryEnabled(r)) throw Invalid("Discovery is disabled on this instance");
        await r.Begin();
        var (_, metadata) = await DiscoveryProfile(r);
        await r.GuildPermission(r.Guild, ManageGuild);
        var app = DiscoveryApplication(metadata) ?? throw new Failure(404, 0, "Discovery application not found.");
        if ((string?)app["status"] is "rejected" or "removed") throw DiscoveryAlreadyReviewed();
        metadata.Remove(DiscoveryApplicationKey);
        await SaveDiscoveryMetadata(r, metadata);
        bool changed = await SetDiscoverable(r, false);
        await r.Commit();
        if (changed) await PublishGuildUpdate(r);
        return Results.NoContent();
    }

}
