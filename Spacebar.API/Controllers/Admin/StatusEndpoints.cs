// SPDX-License-Identifier: AGPL-3.0-or-later
// Status Page System - Uptime tracking, incident management, metrics
// Ported from discord-oss (github.com/wypiek/discord-oss)

using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static class StatusEndpoints
{
    public static void MapStatus(this WebApplication app)
    {
        // Public status endpoints (no auth). /status, /status/history and /status/uptime are the same
        // document (routes_toplevel/status.ts); the page picks its view from the URL.
        // /status/history.atom is the Atom payload from statusPage.ts statusAtomFeed.
        PublicSitePages.Map(app);
        // statusMetrics.ts recordApiResponseTime. Registered here so the host pipeline is unchanged.
        // The database and snowflake services are singletons, so they are resolved once here at startup.
        StatusMetrics.Initialize(app.Services);
        app.Use(StatusMetrics.Observe);
        app.MapGet("/status", StatusPage);
        app.MapGet("/status/history", StatusPage);
        app.MapGet("/status/uptime", StatusPage);
        app.MapGet("/status/history.atom", HistoryAtom);
        app.MapGet("/api/status/summary.json", GetStatusSummary);
        app.MapGet("/api/status/metrics.json", GetStatusMetrics);
        app.MapGet("/api/status/incidents.json", GetIncidentHistory);
        
        // Admin endpoints (require auth + manage rights)
        var admin = app.MapGroup("/api/admin/status").AddEndpointFilter(InstanceEndpoints.RequireSession).AddEndpointFilter(RequireManageStatus);
        
        // Components
        admin.MapGet("/components", ListComponents);
        admin.MapPost("/components", CreateComponent);
        admin.MapGet("/components/{componentId}", GetComponent);
        admin.MapPatch("/components/{componentId}", UpdateComponent);
        admin.MapDelete("/components/{componentId}", DeleteComponent);
        
        // Incidents
        admin.MapGet("/incidents", ListIncidents);
        admin.MapPost("/incidents", CreateIncident);
        admin.MapGet("/incidents/{incidentId}", GetIncident);
        admin.MapPatch("/incidents/{incidentId}", UpdateIncident);
        admin.MapDelete("/incidents/{incidentId}", DeleteIncident);
        admin.MapPost("/incidents/{incidentId}/updates", AddIncidentUpdate);
    }

    // Rights flags: AdminAccess (discord-oss src/util/util/Rights.ts numbering). The former
    // local constant `1L << 46` matched no upstream right and no seeded staff role; the
    // seeded Admin role carries MANAGE_STAFF as bit 55.
    // Upstream gates every admin/status/* route on OPERATOR alone
    // (route({ right: "OPERATOR", spacebarOnly: true })); this surface follows that.
    private static async ValueTask<object?> RequireManageStatus(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        var access = await AdminAccess.Of(db, ClientCompatibility.UserId(http), http.RequestAborted);

        if (!access.IsOperator)
            return Results.Json(new { code = 50013, message = "Missing Permissions" }, statusCode: 403);

        return await next(context);
    }

    /// <summary>
    /// Component status values
    /// </summary>
    private static readonly string[] ValidStatuses = ["operational", "degraded_performance", "partial_outage", "major_outage", "under_maintenance"];
    
    /// <summary>
    /// Incident impact levels
    /// </summary>
    private static readonly string[] ValidImpacts = ["none", "minor", "major", "critical", "maintenance"];
    
    /// <summary>
    /// Incident states
    /// </summary>
    private static readonly string[] ValidStates = ["investigating", "identified", "monitoring", "resolved", "scheduled", "in_progress", "verifying", "completed"];
    private static readonly string[] ResolvedStates = ["resolved", "completed"];

    /// <summary>
    /// Impact severity for indicator calculation
    /// </summary>
    private static readonly Dictionary<string, int> ImpactSeverity = new()
    {
        ["none"] = 0,
        ["maintenance"] = 1,
        ["minor"] = 2,
        ["major"] = 3,
        ["critical"] = 4
    };

    private static readonly Dictionary<string, string> StatusIndicator = new()
    {
        ["operational"] = "none",
        ["under_maintenance"] = "maintenance",
        ["degraded_performance"] = "minor",
        ["partial_outage"] = "major",
        ["major_outage"] = "critical"
    };

    private static readonly Dictionary<string, string> IndicatorDescriptions = new()
    {
        ["none"] = "All Systems Operational",
        ["maintenance"] = "Service Under Maintenance",
        ["minor"] = "Minor Service Outage",
        ["major"] = "Partial System Outage",
        ["critical"] = "Major Service Outage"
    };

    /// <summary>
    /// GET /status - HTML status page
    /// </summary>
    private static IResult StatusPage(HttpContext http, InstanceSettings settings)
    {
        http.Response.Headers.CacheControl = "no-cache";
        var name = AdminPublishing.EscapeMarkup(settings.Name);
        var logo = $"<span class=\"brand-lockup\"><span class=\"brand-name\">{name}</span></span>";
        var html = StatusDocument.Replace("__INSTANCE_NAME__", name, StringComparison.Ordinal).Replace("__INSTANCE_LOGO__", logo, StringComparison.Ordinal);
        return Results.Content(html, "text/html; charset=utf-8");
    }

    private static string StatusDocument { get; } = ReadStatusDocument();

    private static string ReadStatusDocument()
    {
        using var stream = typeof(StatusEndpoints).Assembly.GetManifestResourceStream("Spacebar.Server.API.Resources.Assets.status-index.html")
            ?? throw new InvalidDataException("Missing embedded asset status-index.html");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// GET /api/status/summary.json - Public status summary (statuspage.io compatible)
    /// </summary>
    private static async Task<IResult> GetStatusSummary(HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        
        // position ASC, id ASC — the same order the raw list used.
        var componentRows = await EfAdminReads.Read(db, null, ctx => ctx.StatusComponents.AsNoTracking()
            .OrderBy(c => c.Position).ThenBy(c => c.Id)
            .Select(c => new { c.Id, c.Name, c.Description, c.Status, c.Position, c.GroupId, c.UpdatedAt })
            .ToListAsync(ct));
        var components = componentRows.Select(c => new Dictionary<string, object?>
        {
            ["id"] = c.Id, ["name"] = c.Name, ["description"] = c.Description, ["status"] = c.Status,
            ["position"] = c.Position, ["group_id"] = c.GroupId, ["updated_at"] = c.UpdatedAt
        }).ToList();

        // status NOT IN ('resolved', 'completed'), newest first.
        var openRows = await EfAdminReads.Read(db, null, ctx => ctx.StatusIncidents.AsNoTracking()
            .Where(i => i.Status != "resolved" && i.Status != "completed").OrderByDescending(i => i.CreatedAt).ToListAsync(ct));
        var openIncidents = openRows.Select(IncidentRow).ToList();

        // statusPage.ts HISTORY_DAYS: the start of the UTC day, 14 days back (15 calendar days including today).
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var since = DateTimeOffset.FromUnixTimeMilliseconds(nowMs / StatusDayMs * StatusDayMs - 14 * StatusDayMs).UtcDateTime;
        var recentRows = await EfAdminReads.Read(db, null, ctx => ctx.StatusIncidents.AsNoTracking()
            .Where(i => (i.Status == "resolved" || i.Status == "completed") && i.CreatedAt > since)
            .OrderByDescending(i => i.CreatedAt).Take(100).ToListAsync(ct));
        var recentIncidents = recentRows.Select(IncidentRow).ToList();

        var quarterSince = DateTime.UtcNow.AddDays(-90);
        var quarterRows = await EfAdminReads.Read(db, null, ctx => ctx.StatusIncidents.AsNoTracking()
            .Where(i => (i.Status == "resolved" || i.Status == "completed") && i.ResolvedAt != null && i.ResolvedAt > quarterSince)
            .ToListAsync(ct));
        var uptimeIncidents = openIncidents.Concat(quarterRows.Select(IncidentRow)).ToList();

        // Calculate overall indicator
        var indicator = "none";
        var incidents = openIncidents.Where(i => (string)i["impact"]! != "maintenance").ToList();
        var maintenances = openIncidents.Where(i => (string)i["impact"]! == "maintenance").ToList();
        
        foreach (var incident in openIncidents)
        {
            var impact = (string)incident["impact"]!;
            // Upcoming maintenance should not colour the page until it starts.
            if (impact == "maintenance" && (string?)incident["status"] == "scheduled") continue;
            if (ImpactSeverity.TryGetValue(impact, out var severity) && 
                ImpactSeverity.TryGetValue(indicator, out var current) && 
                severity > current)
            {
                indicator = impact == "maintenance" ? "maintenance" : impact;
            }
        }
        foreach (var component in components)
        {
            var status = (string)component["status"]!;
            if (StatusIndicator.TryGetValue(status, out var statusInd) &&
                ImpactSeverity.TryGetValue(statusInd, out var severity) &&
                ImpactSeverity.TryGetValue(indicator, out var current) &&
                severity > current)
            {
                indicator = statusInd;
            }
        }

        var updatedAt = components.Select(c => (DateTime)c["updated_at"]!)
            .Concat(openIncidents.Select(i => (DateTime)i["updated_at"]!))
            .Concat(recentIncidents.Select(i => (DateTime)i["updated_at"]!))
            .DefaultIfEmpty(DateTime.UnixEpoch)
            .Max();

        // statusPage.ts page.url is general.frontPage; JSON.stringify drops the key when it is null.
        var page = new Dictionary<string, object?> { ["id"] = settings.Id, ["name"] = settings.Name, ["updated_at"] = updatedAt };
        if (settings.Get("FrontPage") is string front) page["url"] = front;
        http.Response.Headers.CacheControl = "public, max-age=30";
        return Results.Json(new
        {
            page,
            status = new
            {
                indicator,
                description = IndicatorDescriptions.GetValueOrDefault(indicator, "Unknown")
            },
            components = RollUp(components.Select(c => WithUptime(c, uptimeIncidents)).ToList()),
            incidents = incidents.Select(i => SerializeIncident(i, components)),
            scheduled_maintenances = maintenances.Select(i => SerializeIncident(i, components)),
            history = recentIncidents.Select(i => SerializeIncident(i, components))
        }, StatusJson);
    }

    /// <summary>
    /// GET /api/status/metrics.json — statusMetrics.ts getStatusMetrics.
    /// Samples are the 5-minute API latency buckets in dbo.api_response_metrics, including the
    /// bucket still open in this process, not the per-component rows in dbo.status_metrics.
    /// </summary>
    private static async Task<IResult> GetStatusMetrics(HttpContext http, SpacebarDatabase database, string? period, CancellationToken ct)
    {
        StatusMetrics.Bind(http);
        var name = string.IsNullOrEmpty(period) ? "day" : period;
        if (name is not ("day" or "week" or "month"))
            // HTTPError(message, 400): ErrorHandler keeps the HTTP status as code and appends the request line.
            return Results.Json(new { code = 400, message = "period must be day, week or month", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 400);
        http.Response.Headers.CacheControl = "public, max-age=60";
        var chart = await StatusMetrics.LoadAsync(database, name, ct);
        return Results.Json(new Dictionary<string, object?>
        {
            ["period"] = chart.Period,
            ["interval_ms"] = chart.IntervalMs,
            ["average_ms"] = chart.AverageMs,
            ["points"] = chart.Points.Select(point => new Dictionary<string, object?> { ["at"] = point.At, ["ms"] = point.Ms }).ToArray(),
        });
    }

    /// <summary>
    /// GET /api/status/incidents.json - Incident history
    /// </summary>
    // statusPage.ts HISTORY_PAGE_MONTHS = 3. Page 0 is the current quarter-window of months.
    private static (DateTime From, DateTime To) HistoryWindow(int page, DateTime now)
    {
        var month = now.Year * 12 + (now.Month - 1) - page * 3;
        static DateTime Start(int m) => new(m / 12, m % 12 + 1, 1, 0, 0, 0, DateTimeKind.Utc);
        return (Start(month - 2), Start(month + 1));
    }

    private static string Iso(DateTime value) =>
        DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);

    // statuspage.io shapes carry JS Dates: switch toISOString (UTC, three fractional digits) for every
    // DateTime in the summary and history bodies without changing the admin handlers.
    private sealed class IsoDateTimeConverter : System.Text.Json.Serialization.JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetDateTime();
        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) => writer.WriteStringValue(Iso(value));
    }
    private static readonly JsonSerializerOptions StatusJson = new() { Converters = { new IsoDateTimeConverter() } };

    private static async Task<IResult> GetIncidentHistory(HttpContext http, SpacebarDatabase database, int? page, CancellationToken ct)
    {
        if (page is < 0 or > 400)
            return Results.Json(new { code = 400, message = "page must be an integer from 0 to 400", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 400);
        var pageNum = page ?? 0;
        var (from, to) = HistoryWindow(pageNum, DateTime.UtcNow);

        await using var db = await database.OpenAsync(ct);
        // Resolved or completed inside the window, newest first, capped at 500.
        var window = await EfAdminReads.Read(db, null, ctx => ctx.StatusIncidents.AsNoTracking()
            .Where(i => (i.Status == "resolved" || i.Status == "completed") && i.CreatedAt >= from && i.CreatedAt < to)
            .OrderByDescending(i => i.CreatedAt).Take(500).ToListAsync(ct));
        var componentRows = await EfAdminReads.Read(db, null, ctx => ctx.StatusComponents.AsNoTracking()
            .OrderBy(c => c.Position).ThenBy(c => c.Id).ToListAsync(ct));
        var components = componentRows.Select(ComponentRow).ToList();
        var incidents = window.Select(i => SerializeIncident(IncidentRow(i), components)).ToList();

        var older = await EfAdminReads.Read(db, null, ctx => ctx.StatusIncidents
            .CountAsync(i => (i.Status == "resolved" || i.Status == "completed") && i.CreatedAt < from, ct));

        http.Response.Headers.CacheControl = "public, max-age=60";
        return Results.Json(new Dictionary<string, object?>
        {
            ["page"] = pageNum,
            ["from"] = Iso(from),
            ["to"] = Iso(to),
            ["has_newer"] = pageNum > 0,
            ["has_older"] = older > 0,
            ["incidents"] = incidents,
        }, StatusJson);
    }

    /// <summary>GET /status/history.atom — statusPage.ts statusAtomFeed, the 50 newest incidents.</summary>
    private static async Task<IResult> HistoryAtom(HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        // status.ts: `${req.protocol}://${req.get("host")}` - the request origin, not the configured one.
        var origin = $"{http.Request.Scheme}://{http.Request.Host}";
        // The 50 most recently updated incidents, newest update first.
        var feedRows = await EfAdminReads.Read(db, null, ctx => ctx.StatusIncidents.AsNoTracking()
            .OrderByDescending(i => i.UpdatedAt).Take(50)
            .Select(i => new { i.Id, i.Name, i.Updates, i.CreatedAt, i.UpdatedAt }).ToListAsync(ct));
        var entries = new System.Text.StringBuilder();
        DateTime updated = feedRows.Count > 0 ? feedRows[0].UpdatedAt : DateTime.UnixEpoch;
        foreach (var row in feedRows)
        {
            var id = row.Id;
            var body = new System.Text.StringBuilder();
            try
            {
                using var updates = JsonDocument.Parse(row.Updates);
                if (updates.RootElement.ValueKind == JsonValueKind.Array)
                    foreach (var update in updates.RootElement.EnumerateArray())
                    {
                        var state = update.TryGetProperty("status", out var s) ? s.GetString() ?? "" : "";
                        var when = update.TryGetProperty("created_at", out var w) ? w.ToString() : "";
                        var text = update.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
                        body.Append("<p><strong>").Append(AdminPublishing.EscapeMarkup(state)).Append("</strong> (")
                            .Append(AdminPublishing.EscapeMarkup(when)).Append("): ").Append(AdminPublishing.EscapeMarkup(text)).Append("</p>");
                    }
            }
            catch (JsonException) { }
            var link = origin + "/status/history#" + id;
            entries.Append("<entry><id>").Append(AdminPublishing.EscapeMarkup(link)).Append("</id><title>")
                .Append(AdminPublishing.EscapeMarkup(row.Name)).Append("</title><updated>").Append(Iso(row.UpdatedAt))
                .Append("</updated><published>").Append(Iso(row.CreatedAt)).Append("</published><link href=\"")
                .Append(AdminPublishing.EscapeMarkup(link)).Append("\"/><content type=\"html\">")
                .Append(AdminPublishing.EscapeMarkup(body.ToString())).Append("</content></entry>");
        }
        var name = AdminPublishing.EscapeMarkup(settings.Name);
        var feed = $"""<?xml version="1.0" encoding="UTF-8"?><feed xmlns="http://www.w3.org/2005/Atom"><id>{AdminPublishing.EscapeMarkup(origin + "/status")}</id><title>{name} Status</title><updated>{Iso(updated)}</updated><link href="{AdminPublishing.EscapeMarkup(origin + "/status")}"/><link rel="self" href="{AdminPublishing.EscapeMarkup(origin + "/status/history.atom")}"/>{entries}</feed>""";
        http.Response.Headers.CacheControl = "public, max-age=60";
        return Results.Text(feed, "application/atom+xml; charset=utf-8");
    }

    // Admin endpoints

    /// <summary>
    /// GET /api/admin/status/components - List all components
    /// </summary>
    private static async Task<IResult> ListComponents(SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var componentRows = await EfAdminReads.Read(db, null, ctx => ctx.StatusComponents.AsNoTracking()
            .OrderBy(c => c.Position).ThenBy(c => c.Id)
            .Select(c => new { c.Id, c.Name, c.Description, c.Status, c.Position, c.GroupId, c.UpdatedAt })
            .ToListAsync(ct));
        // admin/status/components/index.ts answers the bare serializeComponent array.
        var components = componentRows.Select(c => ComponentView(new Dictionary<string, object?>
        {
            ["id"] = c.Id, ["name"] = c.Name, ["description"] = c.Description, ["status"] = c.Status,
            ["position"] = c.Position, ["group_id"] = c.GroupId, ["updated_at"] = c.UpdatedAt
        })).ToList();

        return Results.Json(components);
    }

    /// <summary>
    /// POST /api/admin/status/components - Create a component
    /// </summary>
    private static async Task<IResult> CreateComponent(JsonElement body, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return Results.BadRequest(new { code = 50035, message = "Invalid Form Body" });

        if (!body.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String)
            return Results.BadRequest(new { code = 50035, message = "name is required" });
        var name = nameProp.GetString()!.Trim();
        if (name.Length == 0)
            return Results.BadRequest(new { code = 50035, message = "name is required" });

        var id = body.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
            ? idProp.GetString()!
            : snowflakes.Next().ToString();

        var description = body.TryGetProperty("description", out var descProp) && descProp.ValueKind == JsonValueKind.String
            ? (string.IsNullOrWhiteSpace(descProp.GetString()) ? null : descProp.GetString()!.Trim())
            : null;

        var status = "operational";
        if (body.TryGetProperty("status", out var statusProp) && statusProp.ValueKind == JsonValueKind.String)
        {
            var s = statusProp.GetString()!;
            if (!ValidStatuses.Contains(s))
                return Results.BadRequest(new { code = 50035, message = $"Invalid status: {s}" });
            status = s;
        }

        var requestedGroup = body.TryGetProperty("group_id", out var groupProp) && groupProp.ValueKind == JsonValueKind.String
            ? groupProp.GetString()
            : null;

        await using var db = await database.OpenAsync(ct);
        var (groupId, groupError) = await ValidateGroup(db, null, requestedGroup, ct);
        if (groupError is not null) return Results.BadRequest(new { code = 50035, message = groupError });

        var position = body.TryGetProperty("position", out var posProp) && posProp.ValueKind == JsonValueKind.Number
            ? posProp.GetInt32()
            : await EfAdminReads.Read(db, null, ctx => ctx.StatusComponents.AsNoTracking()
                .OrderByDescending(c => c.Position).Select(c => (int?)c.Position).FirstOrDefaultAsync(ct)) + 1 ?? 0;

        // updated_at is omitted so the column default (SYSUTCDATETIME()) applies, exactly like the raw INSERT.
        await EfAdminReads.Write(db, null, ctx =>
        {
            ctx.StatusComponents.Add(new Data.Entities.StatusComponent { Id = id, Name = name, Description = description, Status = status, Position = position, GroupId = groupId });
            return ctx.SaveChangesAsync(ct);
        });

        return Results.Json(new { id, name, description, status, position, group_id = groupId, updated_at = DateTime.UtcNow }, statusCode: 201);
    }

    /// <summary>
    /// GET /api/admin/status/components/{componentId} - Get a component
    /// </summary>
    private static async Task<IResult> GetComponent(string componentId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var component = await EfAdminReads.Read(db, null, ctx => ctx.StatusComponents.AsNoTracking()
            .Where(c => c.Id == componentId)
            .Select(c => new { c.Id, c.Name, c.Description, c.Status, c.Position, c.GroupId, c.UpdatedAt })
            .FirstOrDefaultAsync(ct));
        if (component is null)
            return Results.NotFound(new { code = 10050, message = "Unknown Component" });

        return Results.Json(new
        {
            id = component.Id,
            name = component.Name,
            description = component.Description,
            status = component.Status,
            position = component.Position,
            group_id = component.GroupId,
            updated_at = component.UpdatedAt
        });
    }

    /// <summary>
    /// PATCH /api/admin/status/components/{componentId} - Update a component
    /// </summary>
    private static async Task<IResult> UpdateComponent(string componentId, JsonElement body, SpacebarDatabase database, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return Results.BadRequest(new { code = 50035, message = "Invalid Form Body" });

        var updates = new List<string> { "updated_at = GETUTCDATE()" };
        var parameters = new List<(string, object?)> { ("id", componentId) };

        if (body.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
        {
            updates.Add("name = @name");
            parameters.Add(("name", name.GetString()!.Trim()));
        }
        if (body.TryGetProperty("description", out var desc))
        {
            updates.Add("description = @desc");
            parameters.Add(("desc", desc.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(desc.GetString()) ? desc.GetString()!.Trim() : null));
        }
        if (body.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String)
        {
            var s = status.GetString()!;
            if (!ValidStatuses.Contains(s))
                return Results.BadRequest(new { code = 50035, message = $"Invalid status: {s}" });
            updates.Add("status = @status");
            parameters.Add(("status", s));
        }
        if (body.TryGetProperty("position", out var pos) && pos.ValueKind == JsonValueKind.Number)
        {
            updates.Add("position = @pos");
            parameters.Add(("pos", pos.GetInt32()));
        }
        await using var db = await database.OpenAsync(ct);
        if (body.TryGetProperty("group_id", out var group))
        {
            var (groupId, groupError) = await ValidateGroup(db, componentId, group.ValueKind == JsonValueKind.String ? group.GetString() : null, ct);
            if (groupError is not null) return Results.BadRequest(new { code = 50035, message = groupError });
            updates.Add("group_id = @group");
            parameters.Add(("group", groupId));
        }

        await using var cmd = AccountSql.Command(db,
            $"UPDATE dbo.status_components SET {string.Join(", ", updates)} WHERE id = @id;",
            null, parameters.ToArray());
        
        var affected = await cmd.ExecuteNonQueryAsync(ct);
        if (affected == 0)
            return Results.NotFound(new { code = 10050, message = "Unknown Component" });

        return await GetComponent(componentId, database, ct);
    }

    /// <summary>
    /// DELETE /api/admin/status/components/{componentId} - Delete a component
    /// </summary>
    private static async Task<IResult> DeleteComponent(string componentId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        // admin/status/components/#component_id/index.ts DELETE: take the id out of every incident,
        // un-group its children, then delete the row.
        if (!await EfAdminReads.Read(db, null, ctx => ctx.StatusComponents.AnyAsync(c => c.Id == componentId, ct)))
            return Results.NotFound(new { code = 10050, message = "Unknown Component" });
        var incidents = await EfAdminReads.Read(db, null, ctx =>
            ctx.StatusIncidents.Where(i => i.ComponentIds.Contains(componentId)).ToListAsync(ct));
        await EfAdminReads.Write(db, null, async ctx =>
        {
            foreach (var incident in incidents)
            {
                var ids = JsonSerializer.Deserialize<List<string>>(incident.ComponentIds) ?? [];
                incident.ComponentIds = JsonSerializer.Serialize(ids.Where(id => id != componentId));
            }
            await ctx.StatusComponents.Where(c => c.GroupId == componentId)
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.GroupId, (string?)null), ct);
            await ctx.StatusComponents.Where(c => c.Id == componentId).ExecuteDeleteAsync(ct);
            return await ctx.SaveChangesAsync(ct);
        });

        return Results.NoContent();
    }

    /// <summary>
    /// GET /api/admin/status/incidents - List all incidents
    /// </summary>
    private static async Task<IResult> ListIncidents(SpacebarDatabase database, bool? open, int? limit, int? offset, CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 50, 1, 100);
        var skip = Math.Max(offset ?? 0, 0);

        await using var db = await database.OpenAsync(ct);
        // Same optional filter: open excludes resolved/completed, closed keeps only those, newest first.
        var rows = await EfAdminReads.Read(db, null, ctx => ctx.StatusIncidents.AsNoTracking()
            .Where(i => open == null || (open == true ? i.Status != "resolved" && i.Status != "completed" : i.Status == "resolved" || i.Status == "completed"))
            .OrderByDescending(i => i.CreatedAt).Skip(skip).Take(take).ToListAsync(ct));
        var total = await EfAdminReads.Read(db, null, ctx => ctx.StatusIncidents.CountAsync(
            i => open == null || (open == true ? i.Status != "resolved" && i.Status != "completed" : i.Status == "resolved" || i.Status == "completed"), ct));
        var components = (await EfAdminReads.Read(db, null, ctx => ctx.StatusComponents.AsNoTracking()
            .OrderBy(c => c.Position).ThenBy(c => c.Id).ToListAsync(ct))).Select(ComponentRow).ToList();
        var incidents = rows.Select(i => SerializeIncident(IncidentRow(i), components)).ToList();

        return Results.Json(new { total, incidents });
    }

    /// <summary>
    /// POST /api/admin/status/incidents - Create an incident
    /// </summary>
    private static async Task<IResult> CreateIncident(JsonElement body, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return Results.BadRequest(new { code = 50035, message = "Invalid Form Body" });

        if (!body.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String)
            return Results.BadRequest(new { code = 50035, message = "name is required" });
        var name = nameProp.GetString()!;

        var id = snowflakes.Next().ToString();

        var impact = "none";
        if (body.TryGetProperty("impact", out var impactProp) && impactProp.ValueKind == JsonValueKind.String)
        {
            var i = impactProp.GetString()!;
            if (!ValidImpacts.Contains(i))
                return Results.BadRequest(new { code = 50035, message = $"Invalid impact: {i}" });
            impact = i;
        }

        var status = "investigating";
        if (body.TryGetProperty("status", out var statusProp) && statusProp.ValueKind == JsonValueKind.String)
        {
            var s = statusProp.GetString()!;
            if (!ValidStates.Contains(s))
                return Results.BadRequest(new { code = 50035, message = $"Invalid status: {s}" });
            status = s;
        }

        // AdminStatusIncidentCreateSchema.body (the older native name "message" is still accepted).
        var initialMessage = body.TryGetProperty("body", out var bodyProp) && bodyProp.ValueKind == JsonValueKind.String ? bodyProp.GetString()
            : body.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String ? msgProp.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(initialMessage))
            return Results.BadRequest(new { code = 50035, message = "body is required" });
        initialMessage = initialMessage.Trim();

        var requestedComponents = new List<string>();
        if (body.TryGetProperty("component_ids", out var compProp) && compProp.ValueKind == JsonValueKind.Array)
            foreach (var item in compProp.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String) requestedComponents.Add(item.GetString()!);

        DateTime? scheduledFor = null, scheduledUntil = null;
        if (body.TryGetProperty("scheduled_for", out var schFor) && schFor.ValueKind == JsonValueKind.String)
            scheduledFor = DateTime.Parse(schFor.GetString()!);
        if (body.TryGetProperty("scheduled_until", out var schUntil) && schUntil.ValueKind == JsonValueKind.String)
            scheduledUntil = DateTime.Parse(schUntil.GetString()!);

        var now = DateTime.UtcNow;
        await using var db = await database.OpenAsync(ct);
        var components = (await EfAdminReads.Read(db, null, ctx => ctx.StatusComponents.AsNoTracking()
            .OrderBy(c => c.Position).ThenBy(c => c.Id).ToListAsync(ct))).Select(ComponentRow).ToList();
        // admin/status/incidents/index.ts POST: unknown component ids are dropped, not refused.
        var componentIds = requestedComponents.Where(id => components.Any(c => (string)c["id"]! == id)).Distinct().ToList();

        var updates = new List<object>
        {
            new { id = snowflakes.Next().ToString(), status, body = initialMessage, created_at = now.ToString("O") }
        };

        // created_at/updated_at are omitted so the column defaults (SYSUTCDATETIME()) apply, exactly like the raw INSERT.
        await EfAdminReads.Write(db, null, ctx =>
        {
            ctx.StatusIncidents.Add(new Data.Entities.StatusIncident
            {
                Id = id, Name = name, Impact = impact, Status = status, Updates = JsonSerializer.Serialize(updates),
                ComponentIds = JsonSerializer.Serialize(componentIds), ScheduledFor = scheduledFor, ScheduledUntil = scheduledUntil,
                ResolvedAt = ResolvedStates.Contains(status) ? now : null
            });
            return ctx.SaveChangesAsync(ct);
        });

        // Scheduled maintenance leaves components alone until it actually starts.
        var componentStatus = body.TryGetProperty("component_status", out var csProp) && csProp.ValueKind == JsonValueKind.String
            ? csProp.GetString()
            : impact == "maintenance" && status == "in_progress" ? "under_maintenance" : null;
        if (componentStatus is not null && !ResolvedStates.Contains(status))
            await SetComponentsStatus(db, componentIds, componentStatus, ct);

        var stored = await EfAdminReads.Read(db, null, ctx => ctx.StatusIncidents.AsNoTracking().FirstAsync(i => i.Id == id, ct));
        return Results.Json(SerializeIncident(IncidentRow(stored), components), statusCode: 201);
    }

    /// <summary>
    /// GET /api/admin/status/incidents/{incidentId} - Get an incident
    /// </summary>
    private static async Task<IResult> GetIncident(string incidentId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var incident = await EfAdminReads.Read(db, null, ctx => ctx.StatusIncidents.AsNoTracking().FirstOrDefaultAsync(i => i.Id == incidentId, ct));
        if (incident is null)
            return Results.NotFound(new { code = 10051, message = "Unknown Incident" });

        var components = (await EfAdminReads.Read(db, null, ctx => ctx.StatusComponents.AsNoTracking()
            .OrderBy(c => c.Position).ThenBy(c => c.Id).ToListAsync(ct))).Select(ComponentRow).ToList();
        return Results.Json(SerializeIncident(IncidentRow(incident), components));
    }

    /// <summary>
    /// PATCH /api/admin/status/incidents/{incidentId} - Update an incident
    /// </summary>
    private static async Task<IResult> UpdateIncident(string incidentId, JsonElement body, SpacebarDatabase database, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return Results.BadRequest(new { code = 50035, message = "Invalid Form Body" });

        var updates = new List<string> { "updated_at = GETUTCDATE()" };
        var parameters = new List<(string, object?)> { ("id", incidentId) };

        if (body.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
        {
            updates.Add("name = @name");
            parameters.Add(("name", name.GetString()!));
        }
        if (body.TryGetProperty("impact", out var impact) && impact.ValueKind == JsonValueKind.String)
        {
            var i = impact.GetString()!;
            if (!ValidImpacts.Contains(i))
                return Results.BadRequest(new { code = 50035, message = $"Invalid impact: {i}" });
            updates.Add("impact = @impact");
            parameters.Add(("impact", i));
        }
        if (body.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String)
        {
            var s = status.GetString()!;
            if (!ValidStates.Contains(s))
                return Results.BadRequest(new { code = 50035, message = $"Invalid status: {s}" });
            updates.Add("status = @status");
            parameters.Add(("status", s));
            
            if (ResolvedStates.Contains(s))
            {
                updates.Add("resolved_at = GETUTCDATE()");
            }
        }
        if (body.TryGetProperty("component_ids", out var comps) && comps.ValueKind == JsonValueKind.Array)
        {
            var componentIds = new List<string>();
            foreach (var item in comps.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                    componentIds.Add(item.GetString()!);
            }
            updates.Add("component_ids = @components");
            parameters.Add(("components", JsonSerializer.Serialize(componentIds)));
        }

        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db,
            $"UPDATE dbo.status_incidents SET {string.Join(", ", updates)} WHERE id = @id;",
            null, parameters.ToArray());
        
        var affected = await cmd.ExecuteNonQueryAsync(ct);
        if (affected == 0)
            return Results.NotFound(new { code = 10051, message = "Unknown Incident" });

        // The upstream PATCH cannot change status, but when this native extension resolves an
        // incident it must still release the components.
        if (body.TryGetProperty("status", out var resolvedStatus) && resolvedStatus.ValueKind == JsonValueKind.String && ResolvedStates.Contains(resolvedStatus.GetString()!))
        {
            var incident = await EfAdminReads.Read(db, null, ctx => ctx.StatusIncidents.AsNoTracking().FirstAsync(i => i.Id == incidentId, ct));
            await ReleaseComponents(db, incident, ct);
        }

        return await GetIncident(incidentId, database, ct);
    }

    /// <summary>
    /// DELETE /api/admin/status/incidents/{incidentId} - Delete an incident
    /// </summary>
    private static async Task<IResult> DeleteIncident(string incidentId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var incident = await EfAdminReads.Read(db, null, ctx => ctx.StatusIncidents.AsNoTracking().FirstOrDefaultAsync(i => i.Id == incidentId, ct));
        if (incident is null)
            return Results.NotFound(new { code = 10051, message = "Unknown Incident" });
        await EfAdminReads.Write(db, null, ctx => ctx.StatusIncidents.Where(i => i.Id == incidentId).ExecuteDeleteAsync(ct));
        // admin/status/incidents/#incident_id/index.ts DELETE releases the affected components.
        await ReleaseComponents(db, incident, ct);

        return Results.NoContent();
    }

    /// <summary>
    /// POST /api/admin/status/incidents/{incidentId}/updates - Add an update to an incident
    /// </summary>
    private static async Task<IResult> AddIncidentUpdate(string incidentId, JsonElement body, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return Results.BadRequest(new { code = 50035, message = "Invalid Form Body" });

        if (!body.TryGetProperty("body", out var bodyProp) || bodyProp.ValueKind != JsonValueKind.String)
            return Results.BadRequest(new { code = 50035, message = "body is required" });
        var message = bodyProp.GetString()!;

        var status = "investigating";
        if (body.TryGetProperty("status", out var statusProp) && statusProp.ValueKind == JsonValueKind.String)
        {
            var s = statusProp.GetString()!;
            if (!ValidStates.Contains(s))
                return Results.BadRequest(new { code = 50035, message = $"Invalid status: {s}" });
            status = s;
        }

        await using var db = await database.OpenAsync(ct);
        var incident = await EfAdminReads.Read(db, null, ctx => ctx.StatusIncidents.FirstOrDefaultAsync(i => i.Id == incidentId, ct));
        if (incident is null)
            return Results.NotFound(new { code = 10051, message = "Unknown Incident" });

        // admin/status/incidents/#incident_id/updates.ts: append to the timeline, move the incident to
        // the posted status, stamp/clear resolved_at on the transition, and release components.
        var wasResolved = ResolvedStates.Contains(incident.Status);
        var now = DateTime.UtcNow;
        var updates = JsonSerializer.Deserialize<List<Dictionary<string, object>>>(incident.Updates) ?? [];
        updates.Add(new Dictionary<string, object>
        {
            ["id"] = snowflakes.Next().ToString(),
            ["status"] = status,
            ["body"] = message.Trim(),
            ["created_at"] = now.ToString("O")
        });
        incident.Updates = JsonSerializer.Serialize(updates);
        incident.Status = status;
        incident.UpdatedAt = now;
        var isResolved = ResolvedStates.Contains(status);
        if (isResolved && !wasResolved) incident.ResolvedAt = now;
        if (!isResolved) incident.ResolvedAt = null;
        await EfAdminReads.Write(db, null, ctx => ctx.SaveChangesAsync(ct));

        if (isResolved) await ReleaseComponents(db, incident, ct);
        else if (incident.Impact == "maintenance" && status == "in_progress")
            await SetComponentsStatus(db, JsonSerializer.Deserialize<List<string>>(incident.ComponentIds) ?? [], "under_maintenance", ct);

        var components = (await EfAdminReads.Read(db, null, ctx => ctx.StatusComponents.AsNoTracking()
            .OrderBy(c => c.Position).ThenBy(c => c.Id).ToListAsync(ct))).Select(ComponentRow).ToList();
        return Results.Json(SerializeIncident(IncidentRow(incident), components));
    }

    // statusPage.ts validateComponentGroup. Returns the accepted group id, or an error message.
    private static async Task<(string? GroupId, string? Error)> ValidateGroup(System.Data.Common.DbConnection db, string? componentId, string? groupId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(groupId)) return (null, null);
        if (groupId == componentId) return (null, "A component can't be its own group");
        var group = await EfAdminReads.Read(db, null, ctx => ctx.StatusComponents.AsNoTracking()
            .Where(c => c.Id == groupId).Select(c => new { c.Id, c.GroupId }).FirstOrDefaultAsync(ct));
        if (group is null) return (null, "That group doesn't exist");
        if (group.GroupId is not null) return (null, "Groups can't be nested: that component is already in a group");
        if (componentId is not null && await EfAdminReads.Read(db, null, ctx => ctx.StatusComponents.AnyAsync(c => c.GroupId == componentId, ct)))
            return (null, "This component is a group. Move its components out before putting it in another group");
        return (group.Id, null);
    }

    // statusPage.ts setComponentsStatus.
    private static async Task SetComponentsStatus(System.Data.Common.DbConnection db, IReadOnlyList<string> ids, string status, CancellationToken ct)
    {
        if (ids.Count == 0) return;
        var idList = ids.ToList();
        var now = DateTime.UtcNow;
        await EfAdminReads.Write(db, null, ctx => ctx.StatusComponents.Where(c => idList.Contains(c.Id))
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.Status, status).SetProperty(c => c.UpdatedAt, now), ct));
    }

    // statusPage.ts releaseComponents: once an incident closes, put its components back to operational
    // unless another open incident still covers them.
    private static async Task ReleaseComponents(System.Data.Common.DbConnection db, Data.Entities.StatusIncident incident, CancellationToken ct)
    {
        var ids = JsonSerializer.Deserialize<List<string>>(incident.ComponentIds) ?? [];
        if (ids.Count == 0) return;
        var openRows = await EfAdminReads.Read(db, null, ctx => ctx.StatusIncidents.AsNoTracking()
            .Where(i => i.Status != "resolved" && i.Status != "completed" && i.Id != incident.Id)
            .Select(i => i.ComponentIds).ToListAsync(ct));
        var busy = new HashSet<string>(openRows.SelectMany(json => JsonSerializer.Deserialize<List<string>>(json) ?? []));
        await SetComponentsStatus(db, ids.Where(id => !busy.Contains(id)).ToList(), "operational", ct);
    }

    // Same cell set and key order as the reader projection: updates and component_ids deserialize, null timestamps stay null.
    private static Dictionary<string, object?> IncidentRow(Data.Entities.StatusIncident i) => new()
    {
        ["id"] = i.Id, ["name"] = i.Name, ["impact"] = i.Impact, ["status"] = i.Status,
        ["updates"] = JsonSerializer.Deserialize<object>(i.Updates),
        ["component_ids"] = JsonSerializer.Deserialize<string[]>(i.ComponentIds),
        ["scheduled_for"] = i.ScheduledFor, ["scheduled_until"] = i.ScheduledUntil,
        ["created_at"] = i.CreatedAt, ["updated_at"] = i.UpdatedAt, ["resolved_at"] = i.ResolvedAt
    };

    private static Dictionary<string, object?> ReadIncident(SqlDataReader reader) => new()
    {
        ["id"] = reader.GetString(0),
        ["name"] = reader.GetString(1),
        ["impact"] = reader.GetString(2),
        ["status"] = reader.GetString(3),
        ["updates"] = JsonSerializer.Deserialize<object>(reader.GetString(4)),
        ["component_ids"] = JsonSerializer.Deserialize<string[]>(reader.GetString(5)),
        ["scheduled_for"] = reader.IsDBNull(6) ? null : reader.GetDateTime(6),
        ["scheduled_until"] = reader.IsDBNull(7) ? null : reader.GetDateTime(7),
        ["created_at"] = reader.GetDateTime(8),
        ["updated_at"] = reader.GetDateTime(9),
        ["resolved_at"] = reader.IsDBNull(10) ? null : reader.GetDateTime(10)
    };

    // statusPage.ts serializeIncident: the affected components as full component objects and the
    // timeline newest update first (the status page reads incident_updates[0] as the latest).
    private static object SerializeIncident(Dictionary<string, object?> incident, IReadOnlyList<Dictionary<string, object?>> components)
    {
        var ids = incident["component_ids"] as string[] ?? [];
        return new
        {
            id = incident["id"],
            name = incident["name"],
            status = incident["status"],
            impact = incident["impact"],
            created_at = incident["created_at"],
            updated_at = incident["updated_at"],
            resolved_at = incident["resolved_at"],
            scheduled_for = incident["scheduled_for"],
            scheduled_until = incident["scheduled_until"],
            components = components.Where(c => ids.Contains((string)c["id"]!)).Select(ComponentView).ToArray(),
            incident_updates = SortedUpdates(incident["updates"])
        };
    }

    private static object ComponentView(Dictionary<string, object?> component) => new
    {
        id = component["id"], name = component["name"], description = component["description"],
        status = component["status"], position = component["position"], group_id = component["group_id"],
        updated_at = component["updated_at"]
    };

    private static object? SortedUpdates(object? updates)
    {
        if (updates is not JsonElement { ValueKind: JsonValueKind.Array } array) return updates;
        return array.EnumerateArray()
            .OrderByDescending(update => update.TryGetProperty("created_at", out var at) ? at.GetString() ?? "" : "")
            .Select(update => JsonSerializer.Deserialize<object>(update.GetRawText()))
            .ToArray();
    }

    private static Dictionary<string, object?> ComponentRow(Data.Entities.StatusComponent c) => new()
    {
        ["id"] = c.Id, ["name"] = c.Name, ["description"] = c.Description, ["status"] = c.Status,
        ["position"] = c.Position, ["group_id"] = c.GroupId, ["updated_at"] = c.UpdatedAt
    };

    private const long StatusDayMs = 24L * 60 * 60 * 1000;

    // statusPage.ts componentUptime. Slug ids (the seeded "api" row) are not snowflakes; they count for the whole window.
    private static Dictionary<string, object?> WithUptime(Dictionary<string, object?> component, List<Dictionary<string, object?>> incidents)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var today = now / StatusDayMs * StatusDayMs;
        var first = today - 89 * StatusDayMs;
        var id = (string)component["id"]!;
        long created = 0;
        if (id.Length > 0 && id.All(char.IsAsciiDigit) && long.TryParse(id, out var snowflake))
            created = (snowflake >> 22) + 1420070400000L;
        var tracked = Math.Max(first, created);
        var days = new Dictionary<string, object?>[90];
        for (var i = 0; i < 90; i++)
        {
            var start = first + i * StatusDayMs;
            days[i] = new Dictionary<string, object?>
            {
                ["date"] = DateTimeOffset.FromUnixTimeMilliseconds(start).UtcDateTime.ToString("yyyy-MM-dd"),
                ["indicator"] = start + StatusDayMs <= created ? null : "none",
            };
        }
        double downtime = 0;
        foreach (var incident in incidents)
        {
            if ((string?)incident["impact"] == "maintenance") continue;
            var ids = incident["component_ids"] as string[];
            if (ids == null || !ids.Contains(id)) continue;
            var start = Math.Max(Unix(incident["created_at"]), tracked);
            var resolved = incident["resolved_at"] is DateTime done ? Unix(done) : now;
            var end = Math.Min(resolved, now);
            if (end <= start) continue;
            var impact = (string?)incident["impact"] ?? "none";
            downtime += (end - start) * (impact == "critical" ? 1 : impact == "major" ? 0.3 : 0);
            for (var day = start / StatusDayMs * StatusDayMs; day < end; day += StatusDayMs)
            {
                var index = (int)((day - first) / StatusDayMs);
                if (index < 0 || index >= days.Length) continue;
                var current = days[index]["indicator"] as string;
                if (current != null && ImpactSeverity.GetValueOrDefault(impact) > ImpactSeverity.GetValueOrDefault(current))
                    days[index]["indicator"] = impact;
            }
        }
        var live = StatusIndicator.GetValueOrDefault((string)component["status"]!, "none");
        var last = days[^1]["indicator"] as string ?? "none";
        if (live != "maintenance" && ImpactSeverity.GetValueOrDefault(live) > ImpactSeverity.GetValueOrDefault(last))
            days[^1]["indicator"] = live;
        var span = now - tracked;
        var uptime = span > 0 ? Math.Max(0, Math.Round((1 - downtime / span) * 10000) / 100) : 100;
        return new Dictionary<string, object?>
        {
            ["id"] = id, ["name"] = component["name"], ["description"] = component["description"], ["status"] = component["status"],
            ["position"] = component["position"], ["group_id"] = component["group_id"], ["updated_at"] = component["updated_at"],
            ["uptime"] = uptime, ["uptime_days"] = days,
        };
    }

    // statusPage.ts rollUpGroups. A group takes the worst status and the mean uptime of its children.
    private static object[] RollUp(List<Dictionary<string, object?>> components)
    {
        var byId = components.ToDictionary(c => (string)c["id"]!);
        var children = components.Where(c => c["group_id"] is string group && byId.TryGetValue(group, out var parent) && parent["group_id"] is null)
            .GroupBy(c => (string)c["group_id"]!).ToDictionary(g => g.Key, g => g.ToList());
        return components.Where(c => c["group_id"] is not string group || !children.TryGetValue(group, out var members) || !members.Contains(c))
            .Select(c =>
            {
                if (children.TryGetValue((string)c["id"]!, out var members) && members.Count > 0)
                {
                    var days = (Dictionary<string, object?>[])c["uptime_days"]!;
                    var rolled = new Dictionary<string, object?>[days.Length];
                    for (var i = 0; i < days.Length; i++)
                    {
                        var worst = "none";
                        var any = false;
                        foreach (var member in members)
                        {
                            var indicator = ((Dictionary<string, object?>[])member["uptime_days"]!)[i]["indicator"] as string;
                            if (indicator == null) continue;
                            any = true;
                            if (ImpactSeverity.GetValueOrDefault(indicator) > ImpactSeverity.GetValueOrDefault(worst)) worst = indicator;
                        }
                        rolled[i] = new Dictionary<string, object?> { ["date"] = days[i]["date"], ["indicator"] = any ? worst : null };
                    }
                    var status = members.Select(m => (string)m["status"]!).Append((string)c["status"]!).OrderByDescending(s => ImpactSeverity.GetValueOrDefault(StatusIndicator.GetValueOrDefault(s, "none"))).First();
                    return (object)new Dictionary<string, object?>
                    {
                        ["id"] = c["id"], ["name"] = c["name"], ["description"] = c["description"], ["status"] = status,
                        ["position"] = c["position"], ["group_id"] = null, ["updated_at"] = c["updated_at"],
                        ["uptime"] = Math.Round(members.Average(m => (double)m["uptime"]!) * 100) / 100,
                        ["uptime_days"] = rolled, ["group"] = true, ["components"] = members,
                    };
                }
                var row = new Dictionary<string, object?>(c) { ["group_id"] = null, ["group"] = false, ["components"] = Array.Empty<object>() };
                return row;
            }).ToArray();
    }

    private static long Unix(object? value) => value is DateTime time
        ? new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)).ToUnixTimeMilliseconds() : 0;
}
