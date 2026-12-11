// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data;

namespace Spacebar.Server;

internal static class StubCosmetics
{
    // Literal responses from discord-oss 5ca66ac3. Keep null fields: their presence is part of the protocol.
    internal static void MapStubCosmetics(this WebApplication app)
    {
        var api = app.MapGroup("/api").AddEndpointFilter(InstanceEndpoints.RequireSession);
        void Fixture(string path, string json) => api.MapGet(path, () => Results.Content(json, "application/json"));

        // Quests/promotions are upstream's own empty fixtures, kept verbatim (STORE-S02): discord-oss
        // e9d908f3 src/api/routes/quests.ts answers [] for @me/claimed and a null quest/creative with
        // response_ttl_seconds 86400 for /decision (request_id null, decisions [] for /get-decisions),
        // promotions.ts answers [], and users/@me/outbound-promotions.ts answers [] for /codes
        // (outbound-promotions.ts is a TODO returning []). There is no ad or promotion provider to
        // decision against upstream, so the deterministic local decision is the same null decision for
        // every caller: no quest is issued, no outbound code is minted, and nothing is charged.
        Fixture("/quests/@me", """{"quests":[],"excluded_quests":[],"quest_enrollment_blocked_until":null,"quest_access_suspended_until":null}""");
        Fixture("/quests/@me/claimed", """{"quests":[]}""");
        Fixture("/quests/decision", """{"request_id":null,"quest":null,"creative":null,"ad_identifiers":null,"ad_context":null,"response_ttl_seconds":86400}""");
        Fixture("/quests/get-decisions", """{"request_id":null,"decisions":[]}""");
        Fixture("/promotions", "[]");
        Fixture("/users/@me/outbound-promotions/codes", "[]");
        // /users/@me/entitlements and /guilds/{guild_id}/entitlements read the native
        // dbo.entitlements table in Community/Entitlements.cs.
        Fixture("/users/@me/guilds/premium/subscriptions", "[]");
        Fixture("/users/@me/program-rewards", """{"rewards":[]}""");
        Fixture("/users/@me/survey", """{"survey":null}""");
        Fixture("/users/@me/custom-themes", """{"custom_themes":[]}""");
        Fixture("/users/@me/referrals/eligibility", """{"referrals_remaining":0,"sent_user_ids":[],"refresh_at":null,"recipient_status":{},"has_eligible_friends":false}""");
        Fixture("/guilds/{guildId}/admin-server-eligibility", """{"eligible_for_admin_server":false}""");
        api.MapPost("/users/@me/meaningfully-online", () => Results.NoContent());
        api.MapPatch("/messages/explicit-media", () => Results.NoContent());
        api.MapPatch("/channels/{channelId}/explicit-media", () => Results.NoContent());
        api.MapPost("/gifs/select", () => Results.NoContent());

        // Other fixed empty states identified in the pinned route tree.
        Fixture("/storefront/promotions", """{"promotions":[]}""");
        Fixture("/storefront/products/skus", """{"products":[]}""");
        Fixture("/collectibles-collection-sequenced-offers", """{"collection_id":null,"starts_at":null,"ends_at":null,"promotions":[]}""");
        Fixture("/partner-sdk/storefront-config", """{"storefronts":[],"announcement_modal_config":null}""");
        Fixture("/application-directory-static/categories", "[]");
        Fixture("/family-center/@me", """{"teen_audit_log":null,"linked_users":[],"users":[]}""");
        Fixture("/users/@me/linked-users", """{"linked_users":[],"users":[]}""");
        Fixture("/users/@me/virtual-currency/balance", """{"balance":0}""");
        Fixture("/users/@me/virtual-currency/total-redeemed", """{"total_redeemed":0}""");
        Fixture("/guilds/{guildId}/top-games", """{"top_games":[]}""");
        Fixture("/guilds/{guildId}/config-gates", """{"guild_verification_role_enabled":false,"application_identity_linked_roles_enabled":false}""");
        Fixture("/guilds/{guildId}/roles/{roleId}/connections/configuration", "[]");
        Fixture("/games/{gameId}/announcements", """{"messages":[],"channel_id":null,"guild_id":null}""");
        Fixture("/games/detectable/exclusions", """{"executables":[],"patterns":[]}""");
        Fixture("/content-inventory/users/@me", """{"request_id":null,"entries":[],"unranked_game_entries":[],"expired_at":null,"refresh_stale_inbox_after_ms":null,"wait_ms_until_next_fetch":1800000}""");
        Fixture("/content-inventory/users/{userId}/outbox", """{"entries":[]}""");
        // report-false-positive.ts and sender-report-false-positive.ts are both res.sendStatus(204).
        api.MapPost("/attachments/report-false-positive", () => Results.NoContent());
        api.MapPost("/attachments/sender-report-false-positive", () => Results.NoContent());
        // dismissible-content/arbitrate.ts: the first 100 candidates, deduped, string<=128 or a finite number.
        api.MapPost("/dismissible-content/arbitrate", ArbitrateDismissible);
        Fixture("/users/@me/settings-proto/3", """{"settings":""}""");
        api.MapPatch("/users/@me/settings-proto/3", (JsonElement body) =>
            body.ValueKind == JsonValueKind.Object && body.TryGetProperty("settings", out var s) && s.ValueKind == JsonValueKind.String &&
            (!body.TryGetProperty("required_data_version", out var version) || version.ValueKind == JsonValueKind.Number)
                ? Results.Ok(new { settings = "", out_of_date = false }) : Results.BadRequest(new { code = 50035, message = "Invalid Form Body" }));

        var subscriptions = api.MapGroup("/guilds/{guildId:long}/role-subscriptions").AddEndpointFilter(SubscriptionAccess);
        subscriptions.MapGet("/settings", (string guildId) => new { guild_id = guildId, description = "", benefits = Array.Empty<object>(), cover_image_asset = (string?)null, is_monetization_enabled = false, full_server_gate = false });
        subscriptions.MapGet("/group-listings", () => Array.Empty<object>());
        subscriptions.MapGet("/trials", () => Array.Empty<object>());

        app.MapMethods("/api/connections/{name}/callback/session-handoff", ["GET", "POST"], () => (IResult)new GuildError(404, 10020, "Unknown session"));
        app.MapGet("/api/incidents/unresolved.json", (SpacebarDbContext db, InstanceSettings cfg, CancellationToken ct) => Status(db, cfg, StatusFeed.Incidents, ct));
        app.MapGet("/api/scheduled-maintenances/active.json", (SpacebarDbContext db, InstanceSettings cfg, CancellationToken ct) => Status(db, cfg, StatusFeed.ActiveMaintenance, ct));
        app.MapGet("/api/scheduled-maintenances/upcoming.json", (SpacebarDbContext db, InstanceSettings cfg, CancellationToken ct) => Status(db, cfg, StatusFeed.UpcomingMaintenance, ct));
        // Statuspage-shaped aliases: tls-terminator.mjs rewrites status.discord.com/api/v2/* onto /api/*.
        app.MapGet("/api/incidents.json", (SpacebarDbContext db, InstanceSettings cfg, CancellationToken ct) => Status(db, cfg, StatusFeed.AllIncidents, ct));
        app.MapGet("/api/components.json", (SpacebarDbContext db, InstanceSettings cfg, CancellationToken ct) => Status(db, cfg, StatusFeed.Components, ct));
        app.MapGet("/api/summary.json", (SpacebarDbContext db, InstanceSettings cfg, CancellationToken ct) => Status(db, cfg, StatusFeed.Summary, ct));
        app.MapGet("/api/status.json", (SpacebarDbContext db, InstanceSettings cfg, CancellationToken ct) => Status(db, cfg, StatusFeed.StatusOnly, ct));
        // routes_toplevel/error-reporting-proxy/web.ts: authentication never, empty 200. The IP bucket is ErrorProxy.
        app.MapPost("/error-reporting-proxy/web", () => Results.StatusCode(200));
    }

    private static IResult ArbitrateDismissible(JsonElement body)
    {
        var chosen = new List<object>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("candidates", out var candidates) && candidates.ValueKind == JsonValueKind.Array)
        {
            var taken = 0;
            foreach (var candidate in candidates.EnumerateArray())
            {
                if (taken++ == 100) break;
                if (candidate.ValueKind != JsonValueKind.Object || !candidate.TryGetProperty("content", out var content)) continue;
                string? key = null;
                object? value = null;
                if (content.ValueKind == JsonValueKind.String && content.GetString() is { Length: <= 128 } text)
                {
                    key = "s:" + text;
                    value = text;
                }
                else if (content.ValueKind == JsonValueKind.Number && content.TryGetDouble(out var number) && double.IsFinite(number))
                {
                    key = "n:" + number.ToString("R", CultureInfo.InvariantCulture);
                    value = content.TryGetInt64(out var whole) && whole == number ? whole : number;
                }
                if (key != null && seen.Add(key)) chosen.Add(new { content = value });
            }
        }
        return Results.Json(new { candidates = chosen });
    }

    private static async ValueTask<object?> SubscriptionAccess(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var http = invocation.HttpContext;
        long guild = long.Parse((string)http.Request.RouteValues["guildId"]!, CultureInfo.InvariantCulture);
        var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
        await using var connection = await database.OpenAsync(http.RequestAborted);
        var store = new GuildStore(connection, null, http.RequestAborted);
        var exists = await store.Scalar("SELECT CASE WHEN EXISTS(SELECT 1 FROM OPENJSON(g.features) WHERE value='DISCOVERABLE') OR EXISTS(SELECT 1 FROM dbo.members m WHERE m.guild_id=g.id AND m.id=@u) THEN 1 ELSE 0 END FROM dbo.guilds g WHERE g.id=@g", ("g", guild), ("u", ClientCompatibility.UserId(http)));
        if (exists == null) return GuildError.Guild();
        if ((int)exists == 0) return GuildError.Member();
        return await next(invocation);
    }

    private static string? Iso(DateTime? date) => date?.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    // incidents/unresolved.json, scheduled-maintenances/{active,upcoming}.json all project the
    // status summary, each keeping one slice: open non-maintenance incidents, maintenance that has
    // started, and maintenance still scheduled.
    private enum StatusFeed { Incidents, AllIncidents, ActiveMaintenance, UpcomingMaintenance, Components, Summary, StatusOnly }

    private static async Task<IResult> Status(SpacebarDbContext db, InstanceSettings cfg, StatusFeed feed, CancellationToken ct)
    {
        var components = await db.StatusComponents.AsNoTracking().OrderBy(c => c.Position).ThenBy(c => c.Id).ToListAsync(ct);
        var open = await db.StatusIncidents.AsNoTracking().Where(i => i.Status != "resolved" && i.Status != "completed").OrderByDescending(i => i.CreatedAt).ToListAsync(ct);
        var cutoff = DateTime.UtcNow.Date.AddDays(-14);
        var recent = await db.StatusIncidents.AsNoTracking().Where(i => (i.Status == "resolved" || i.Status == "completed") && i.CreatedAt > cutoff)
            .OrderByDescending(i => i.CreatedAt).Take(100).Select(i => i.UpdatedAt).ToListAsync(ct);
        var updated = recent.Concat(open.Select(i => i.UpdatedAt)).Concat(components.Select(c => c.UpdatedAt)).DefaultIfEmpty(DateTime.UnixEpoch).Max();
        // statusPage.ts page.url is general.frontPage; JSON.stringify drops the key when it is null.
        var page = new Dictionary<string, object?> { ["id"] = cfg.Id, ["name"] = cfg.Name, ["updated_at"] = Iso(updated) };
        if (cfg.Get("FrontPage") is string front) page["url"] = front;
        var all = open.Select(i =>
        {
            var ids = JsonSerializer.Deserialize<HashSet<string>>(i.ComponentIds) ?? [];
            return new { id = i.Id, name = i.Name, status = i.Status, impact = i.Impact, created_at = Iso(i.CreatedAt), updated_at = Iso(i.UpdatedAt),
                resolved_at = Iso(i.ResolvedAt), scheduled_for = Iso(i.ScheduledFor), scheduled_until = Iso(i.ScheduledUntil),
                components = components.Where(c => ids.Contains(c.Id)).Select(c => new { id = c.Id, name = c.Name, description = c.Description, status = c.Status, position = c.Position, group_id = c.GroupId, updated_at = Iso(c.UpdatedAt) }),
                incident_updates = (JsonSerializer.Deserialize<JsonElement[]>(i.Updates) ?? []).OrderByDescending(u => u.GetProperty("created_at").GetString(), StringComparer.Ordinal) };
        }).ToList();
        var entries = feed switch
        {
            StatusFeed.Incidents or StatusFeed.Summary => all.Where(i => i.impact != "maintenance"),
            StatusFeed.AllIncidents => all.AsEnumerable(),
            StatusFeed.ActiveMaintenance => all.Where(i => i.impact == "maintenance" && i.status != "scheduled"),
            _ => all.Where(i => i.impact == "maintenance" && i.status == "scheduled"),
        };
        var maintenances = all.Where(i => i.impact == "maintenance");
        var indicator = all.Any(i => i.impact == "maintenance" && i.status != "scheduled") ? "maintenance"
            : all.Any(i => i.impact != "maintenance") ? "minor" : "none";
        var status = new { indicator, description = indicator switch { "maintenance" => "Service Under Maintenance", "minor" => "Partial System Outage", _ => "All Systems Operational" } };
        var projectedComponents = components.Select(c => new { id = c.Id, name = c.Name, description = c.Description, status = c.Status, position = c.Position, group_id = c.GroupId, updated_at = Iso(c.UpdatedAt) });
        return feed switch
        {
            StatusFeed.Components => Results.Json(new Dictionary<string, object> { ["page"] = page, ["components"] = projectedComponents }),
            StatusFeed.Summary => Results.Json(new Dictionary<string, object> { ["page"] = page, ["components"] = projectedComponents, ["incidents"] = entries, ["scheduled_maintenances"] = maintenances, ["status"] = status }),
            StatusFeed.StatusOnly => Results.Json(new Dictionary<string, object> { ["page"] = page, ["status"] = status }),
            StatusFeed.Incidents or StatusFeed.AllIncidents => Results.Json(new Dictionary<string, object> { ["page"] = page, ["incidents"] = entries }),
            _ => Results.Json(new Dictionary<string, object> { ["page"] = page, ["scheduled_maintenances"] = entries }),
        };
    }
}
