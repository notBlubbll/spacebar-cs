// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using System.Text.Json;

namespace Spacebar.Server;

public static partial class CommunityEndpoints
{
    private static void MapDiscovery(RouteGroupBuilder api)
    {
        Route(api,"GET","/discovery/categories",Categories);
        Route(api,"GET","/discoverable-guilds",r => Discover(r,false));
        Route(api,"GET","/guild-recommendations",r => Discover(r,true));
        Route(api,"GET","/guilds/{guild_id:long}/discovery-requirements",DiscoveryRequirements);
    }
    private const string Discoverable = "(@all=1 OR EXISTS(SELECT 1 FROM OPENJSON(g.features) f WHERE f.value=N'DISCOVERABLE'))";
    private const string DiscoveryFields = """
        SELECT g.id,g.name,g.icon,g.description,g.banner,g.splash,g.discovery_splash,g.features,NULL vanity_url_code,
          COALESCE(NULLIF(g.preferred_locale,''),'en') preferred_locale,COALESCE(g.premium_subscription_count,0) premium_subscription_count,
          COALESCE(g.member_count,1) approximate_member_count,COALESCE(g.presence_count,0) approximate_presence_count,
          CAST(0 AS bit) auto_removed,g.primary_category_id,CAST(0 AS bit) is_published,
          (SELECT c.id,c.name,c.is_primary,c.icon,JSON_QUERY(c.localizations) localizations FROM dbo.categories c WHERE c.id=g.primary_category_id
           FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) primary_category FROM dbo.guilds g
        """;
    internal static void CompleteDiscovery(Dictionary<string,object?> guild)
    {
        guild["created_at"]=DateTimeOffset.FromUnixTimeMilliseconds((ParseId(guild["id"] as string,"id")>>22)+1420070400000L);
        guild["keywords"]=Array.Empty<string>();
        guild["reasons_to_join"]=Array.Empty<object>();
        if (guild["primary_category"]==null) guild.Remove("primary_category");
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
        int limit = r.QueryInt("limit",await r.Setting("guild_discovery_limit",24),0,1000);
        int offset = recommendations ? 0 : r.QueryInt("offset",await r.Setting("guild_discovery_offset",0),0,int.MaxValue);
        bool hideJoined = !recommendations && await r.Setting("guild_discovery_hideJoinedGuilds",true);
        int? category = r.Query("categories") == null ? null : r.QueryInt("categories",0,0,short.MaxValue);
        var rows = limit==0 ? [] : await r.Rows(DiscoveryFields + " WHERE g.discovery_excluded=0 AND " + Discoverable + """
             AND (@category IS NULL OR g.primary_category_id=@category)
             AND (@hide=0 OR NOT EXISTS(SELECT 1 FROM dbo.members m WHERE m.guild_id=g.id AND m.id=@u))
             ORDER BY g.discovery_weight DESC,g.member_count DESC,g.id OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY
            """,("all",showAll),("hide",hideJoined),("category",category),("u",r.User),("offset",offset),("limit",limit));
        foreach (var guild in rows) CompleteDiscovery(guild);
        // discord-oss handlers/Discovery.ts searchLocalDiscovery: `total` is the COUNT(*) over the same
        // filter before OFFSET/FETCH, not the size of the returned page.
        long total = Convert.ToInt64(await r.Scalar("SELECT COUNT_BIG(*) FROM dbo.guilds g WHERE g.discovery_excluded=0 AND " + Discoverable + """
             AND (@category IS NULL OR g.primary_category_id=@category)
             AND (@hide=0 OR NOT EXISTS(SELECT 1 FROM dbo.members m WHERE m.guild_id=g.id AND m.id=@u))
            """,("all",showAll),("hide",hideJoined),("category",category),("u",r.User)));
        if (recommendations) return Results.Json(new { recommended_guilds=rows,load_id="server_recs/"+Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) });
        return Results.Json(new { total,guilds=rows,offset,limit });
    }

    private static async Task<IResult> DiscoveryRequirements(Request r)
    {
        await r.GuildPermission(r.Guild,0);
        // Upstream permits discovery regardless of age, membership count or engagement.
        return Results.Json(new { guild_id=Id(r.Guild),safe_environment=true,healthy=true,health_score_pending=false,size=true,nsfw_properties=new {},
            @protected=true,sufficient=true,sufficient_without_grace_period=true,valid_rules_channel=true,retention_healthy=true,engagement_healthy=true,age=true,
            minimum_age=0,minimum_size=0,health_score=new { avg_nonnew_participators=0,avg_nonnew_communicators=0,num_intentful_joiners=0,perc_ret_w1_intentful=0 } });
    }
}
