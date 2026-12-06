// SPDX-License-Identifier: AGPL-3.0-or-later
// Status Page System - Uptime tracking, incident management, metrics
// Ported from discord-oss (github.com/wypiek/discord-oss)

using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class StatusEndpoints
{
    public static void MapStatus(this WebApplication app)
    {
        // Public status endpoints (no auth)
        app.MapGet("/status", StatusPage);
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
    private static IResult StatusPage(InstanceSettings settings) =>
        Results.Redirect($"{settings.PublicOrigin}/api/status/summary.json");

    /// <summary>
    /// GET /api/status/summary.json - Public status summary (statuspage.io compatible)
    /// </summary>
    private static async Task<IResult> GetStatusSummary(SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        
        // Get components
        await using var componentsCmd = db.CreateCommand();
        componentsCmd.CommandText = "SELECT id, name, description, status, position, group_id, updated_at FROM dbo.status_components ORDER BY position ASC, id ASC;";
        
        var components = new List<Dictionary<string, object?>>();
        await using (var reader = await componentsCmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                components.Add(new Dictionary<string, object?>
                {
                    ["id"] = reader.GetString(0),
                    ["name"] = reader.GetString(1),
                    ["description"] = reader.IsDBNull(2) ? null : reader.GetString(2),
                    ["status"] = reader.GetString(3),
                    ["position"] = reader.GetInt32(4),
                    ["group_id"] = reader.IsDBNull(5) ? null : reader.GetString(5),
                    ["updated_at"] = reader.GetDateTime(6)
                });
            }
        }

        // Get open incidents
        await using var incidentsCmd = db.CreateCommand();
        incidentsCmd.CommandText = """
            SELECT id, name, impact, status, updates, component_ids, scheduled_for, scheduled_until, created_at, updated_at, resolved_at
            FROM dbo.status_incidents 
            WHERE status NOT IN ('resolved', 'completed')
            ORDER BY created_at DESC;
            """;
        
        var openIncidents = new List<Dictionary<string, object?>>();
        await using (var reader = await incidentsCmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                openIncidents.Add(ReadIncident(reader));
            }
        }

        // Get recent resolved incidents (last 15 days)
        await using var recentCmd = db.CreateCommand();
        recentCmd.CommandText = """
            SELECT id, name, impact, status, updates, component_ids, scheduled_for, scheduled_until, created_at, updated_at, resolved_at
            FROM dbo.status_incidents 
            WHERE status IN ('resolved', 'completed') AND created_at > DATEADD(day, -15, GETUTCDATE())
            ORDER BY created_at DESC;
            """;
        
        var recentIncidents = new List<Dictionary<string, object?>>();
        await using (var reader = await recentCmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                recentIncidents.Add(ReadIncident(reader));
            }
        }

        // Calculate overall indicator
        var indicator = "none";
        var incidents = openIncidents.Where(i => (string)i["impact"]! != "maintenance").ToList();
        var maintenances = openIncidents.Where(i => (string)i["impact"]! == "maintenance").ToList();
        
        foreach (var incident in openIncidents)
        {
            var impact = (string)incident["impact"]!;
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
            .DefaultIfEmpty(DateTime.MinValue)
            .Max();

        return Results.Json(new
        {
            page = new
            {
                id = settings.Id,
                name = settings.Name,
                url = settings.PublicOrigin,
                updated_at = updatedAt
            },
            status = new
            {
                indicator,
                description = IndicatorDescriptions.GetValueOrDefault(indicator, "Unknown")
            },
            components = components.Select(c => new
            {
                id = c["id"],
                name = c["name"],
                description = c["description"],
                status = c["status"],
                position = c["position"],
                group_id = c["group_id"],
                updated_at = c["updated_at"],
                uptime = 100.0 // Simplified - real implementation would calculate from incidents
            }),
            incidents = incidents.Select(SerializeIncident),
            scheduled_maintenances = maintenances.Select(SerializeIncident),
            history = recentIncidents.Select(SerializeIncident)
        });
    }

    /// <summary>
    /// GET /api/status/metrics.json - Status metrics
    /// </summary>
    private static async Task<IResult> GetStatusMetrics(SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        
        // Get component uptimes (simplified - 100% if operational)
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT c.id, c.name, c.status,
                   (SELECT COUNT(*) FROM dbo.status_incidents i 
                    WHERE i.component_ids LIKE '%' + c.id + '%' 
                    AND i.status NOT IN ('resolved', 'completed')) as open_incidents
            FROM dbo.status_components c
            ORDER BY c.position;
            """;

        var metrics = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var status = reader.GetString(2);
            metrics.Add(new
            {
                component_id = reader.GetString(0),
                component_name = reader.GetString(1),
                status,
                uptime_percentage = status == "operational" ? 100.0 : 95.0,
                open_incidents = reader.GetInt32(3)
            });
        }

        return Results.Json(new { metrics, generated_at = DateTime.UtcNow });
    }

    /// <summary>
    /// GET /api/status/incidents.json - Incident history
    /// </summary>
    private static async Task<IResult> GetIncidentHistory(SpacebarDatabase database, int? page, CancellationToken ct)
    {
        var pageNum = Math.Max(0, page ?? 0);
        var pageSize = 50;
        
        await using var db = await database.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT id, name, impact, status, updates, component_ids, scheduled_for, scheduled_until, created_at, updated_at, resolved_at
            FROM dbo.status_incidents 
            WHERE status IN ('resolved', 'completed')
            ORDER BY created_at DESC
            OFFSET @offset ROWS FETCH NEXT @take ROWS ONLY;
            """;
        cmd.Parameters.Add("@offset", SqlDbType.Int).Value = pageNum * pageSize;
        cmd.Parameters.Add("@take", SqlDbType.Int).Value = pageSize;

        var incidents = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            incidents.Add(SerializeIncident(ReadIncident(reader)));
        }

        // Check if there are older incidents
        await using var countCmd = db.CreateCommand();
        countCmd.CommandText = "SELECT COUNT(*) FROM dbo.status_incidents WHERE status IN ('resolved', 'completed');";
        var total = (int)await countCmd.ExecuteScalarAsync(ct);

        return Results.Json(new
        {
            page = pageNum,
            has_newer = pageNum > 0,
            has_older = (pageNum + 1) * pageSize < total,
            incidents
        });
    }

    // Admin endpoints

    /// <summary>
    /// GET /api/admin/status/components - List all components
    /// </summary>
    private static async Task<IResult> ListComponents(SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id, name, description, status, position, group_id, updated_at FROM dbo.status_components ORDER BY position ASC, id ASC;";
        
        var components = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            components.Add(new
            {
                id = reader.GetString(0),
                name = reader.GetString(1),
                description = reader.IsDBNull(2) ? null : reader.GetString(2),
                status = reader.GetString(3),
                position = reader.GetInt32(4),
                group_id = reader.IsDBNull(5) ? null : reader.GetString(5),
                updated_at = reader.GetDateTime(6)
            });
        }

        return Results.Json(new { components });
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
        var name = nameProp.GetString()!;

        var id = body.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
            ? idProp.GetString()!
            : snowflakes.Next().ToString();

        var description = body.TryGetProperty("description", out var descProp) && descProp.ValueKind == JsonValueKind.String
            ? descProp.GetString()
            : null;

        var status = "operational";
        if (body.TryGetProperty("status", out var statusProp) && statusProp.ValueKind == JsonValueKind.String)
        {
            var s = statusProp.GetString()!;
            if (!ValidStatuses.Contains(s))
                return Results.BadRequest(new { code = 50035, message = $"Invalid status: {s}" });
            status = s;
        }

        var position = body.TryGetProperty("position", out var posProp) && posProp.ValueKind == JsonValueKind.Number
            ? posProp.GetInt32()
            : 0;

        var groupId = body.TryGetProperty("group_id", out var groupProp) && groupProp.ValueKind == JsonValueKind.String
            ? groupProp.GetString()
            : null;

        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, """
            INSERT INTO dbo.status_components (id, name, description, status, position, group_id)
            VALUES (@id, @name, @desc, @status, @pos, @group);
            """, null, 
            ("id", id), ("name", name), ("desc", (object?)description ?? DBNull.Value),
            ("status", status), ("pos", position), ("group", (object?)groupId ?? DBNull.Value));
        await cmd.ExecuteNonQueryAsync(ct);

        return Results.Json(new { id, name, description, status, position, group_id = groupId, updated_at = DateTime.UtcNow }, statusCode: 201);
    }

    /// <summary>
    /// GET /api/admin/status/components/{componentId} - Get a component
    /// </summary>
    private static async Task<IResult> GetComponent(string componentId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, 
            "SELECT id, name, description, status, position, group_id, updated_at FROM dbo.status_components WHERE id = @id;",
            null, ("id", componentId));
        
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return Results.NotFound(new { code = 10050, message = "Unknown Component" });

        return Results.Json(new
        {
            id = reader.GetString(0),
            name = reader.GetString(1),
            description = reader.IsDBNull(2) ? null : reader.GetString(2),
            status = reader.GetString(3),
            position = reader.GetInt32(4),
            group_id = reader.IsDBNull(5) ? null : reader.GetString(5),
            updated_at = reader.GetDateTime(6)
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
            parameters.Add(("name", name.GetString()!));
        }
        if (body.TryGetProperty("description", out var desc))
        {
            updates.Add("description = @desc");
            parameters.Add(("desc", desc.ValueKind == JsonValueKind.String ? desc.GetString() : null));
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
        if (body.TryGetProperty("group_id", out var group))
        {
            updates.Add("group_id = @group");
            parameters.Add(("group", group.ValueKind == JsonValueKind.String ? group.GetString() : null));
        }

        await using var db = await database.OpenAsync(ct);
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
        await using var cmd = AccountSql.Command(db, "DELETE FROM dbo.status_components WHERE id = @id;", null, ("id", componentId));
        
        var affected = await cmd.ExecuteNonQueryAsync(ct);
        if (affected == 0)
            return Results.NotFound(new { code = 10050, message = "Unknown Component" });

        return Results.NoContent();
    }

    /// <summary>
    /// GET /api/admin/status/incidents - List all incidents
    /// </summary>
    private static async Task<IResult> ListIncidents(SpacebarDatabase database, bool? open, int? limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 50, 1, 100);
        
        await using var db = await database.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        
        var whereClause = open switch
        {
            true => "WHERE status NOT IN ('resolved', 'completed')",
            false => "WHERE status IN ('resolved', 'completed')",
            _ => ""
        };
        
        cmd.CommandText = $"""
            SELECT TOP (@take) id, name, impact, status, updates, component_ids, scheduled_for, scheduled_until, created_at, updated_at, resolved_at
            FROM dbo.status_incidents {whereClause}
            ORDER BY created_at DESC;
            """;
        cmd.Parameters.Add("@take", SqlDbType.Int).Value = take;

        var incidents = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            incidents.Add(SerializeIncident(ReadIncident(reader)));
        }

        return Results.Json(new { incidents });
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

        var componentIds = new List<string>();
        if (body.TryGetProperty("component_ids", out var compProp) && compProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in compProp.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                    componentIds.Add(item.GetString()!);
            }
        }

        // Initial update
        var updates = new List<object>();
        var initialMessage = body.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String
            ? msgProp.GetString()!
            : "We are investigating this issue.";
        
        updates.Add(new
        {
            id = snowflakes.Next().ToString(),
            status,
            body = initialMessage,
            created_at = DateTime.UtcNow.ToString("O")
        });

        DateTime? scheduledFor = null, scheduledUntil = null;
        if (impact == "maintenance")
        {
            if (body.TryGetProperty("scheduled_for", out var schFor) && schFor.ValueKind == JsonValueKind.String)
                scheduledFor = DateTime.Parse(schFor.GetString()!);
            if (body.TryGetProperty("scheduled_until", out var schUntil) && schUntil.ValueKind == JsonValueKind.String)
                scheduledUntil = DateTime.Parse(schUntil.GetString()!);
        }

        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, """
            INSERT INTO dbo.status_incidents (id, name, impact, status, updates, component_ids, scheduled_for, scheduled_until)
            VALUES (@id, @name, @impact, @status, @updates, @components, @schedFor, @schedUntil);
            """, null,
            ("id", id), ("name", name), ("impact", impact), ("status", status),
            ("updates", JsonSerializer.Serialize(updates)),
            ("components", JsonSerializer.Serialize(componentIds)),
            ("schedFor", (object?)scheduledFor ?? DBNull.Value),
            ("schedUntil", (object?)scheduledUntil ?? DBNull.Value));
        await cmd.ExecuteNonQueryAsync(ct);

        // Update component statuses if needed
        if (componentIds.Count > 0 && impact != "none")
        {
            var componentStatus = impact switch
            {
                "minor" => "degraded_performance",
                "major" => "partial_outage",
                "critical" => "major_outage",
                "maintenance" => "under_maintenance",
                _ => "operational"
            };
            
            var idList = string.Join(",", componentIds.Select((_, i) => $"@c{i}"));
            await using var updateCmd = db.CreateCommand();
            updateCmd.CommandText = $"UPDATE dbo.status_components SET status = @status, updated_at = GETUTCDATE() WHERE id IN ({idList});";
            updateCmd.Parameters.Add("@status", SqlDbType.NVarChar).Value = componentStatus;
            for (int i = 0; i < componentIds.Count; i++)
                updateCmd.Parameters.Add($"@c{i}", SqlDbType.NVarChar).Value = componentIds[i];
            await updateCmd.ExecuteNonQueryAsync(ct);
        }

        return Results.Json(new
        {
            id,
            name,
            impact,
            status,
            updates,
            component_ids = componentIds,
            scheduled_for = scheduledFor,
            scheduled_until = scheduledUntil,
            created_at = DateTime.UtcNow,
            updated_at = DateTime.UtcNow
        }, statusCode: 201);
    }

    /// <summary>
    /// GET /api/admin/status/incidents/{incidentId} - Get an incident
    /// </summary>
    private static async Task<IResult> GetIncident(string incidentId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, """
            SELECT id, name, impact, status, updates, component_ids, scheduled_for, scheduled_until, created_at, updated_at, resolved_at
            FROM dbo.status_incidents WHERE id = @id;
            """, null, ("id", incidentId));
        
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return Results.NotFound(new { code = 10051, message = "Unknown Incident" });

        return Results.Json(SerializeIncident(ReadIncident(reader)));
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

        return await GetIncident(incidentId, database, ct);
    }

    /// <summary>
    /// DELETE /api/admin/status/incidents/{incidentId} - Delete an incident
    /// </summary>
    private static async Task<IResult> DeleteIncident(string incidentId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, "DELETE FROM dbo.status_incidents WHERE id = @id;", null, ("id", incidentId));
        
        var affected = await cmd.ExecuteNonQueryAsync(ct);
        if (affected == 0)
            return Results.NotFound(new { code = 10051, message = "Unknown Incident" });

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
        
        // Get current updates
        await using var getCmd = AccountSql.Command(db, 
            "SELECT updates FROM dbo.status_incidents WHERE id = @id;", null, ("id", incidentId));
        var updatesJson = await getCmd.ExecuteScalarAsync(ct) as string;
        if (updatesJson is null)
            return Results.NotFound(new { code = 10051, message = "Unknown Incident" });

        var updates = JsonSerializer.Deserialize<List<Dictionary<string, object>>>(updatesJson) ?? [];
        var newUpdate = new Dictionary<string, object>
        {
            ["id"] = snowflakes.Next().ToString(),
            ["status"] = status,
            ["body"] = message,
            ["created_at"] = DateTime.UtcNow.ToString("O")
        };
        updates.Insert(0, newUpdate);

        // Update incident
        var resolvedAt = ResolvedStates.Contains(status) ? ", resolved_at = GETUTCDATE()" : "";
        await using var updateCmd = AccountSql.Command(db, $"""
            UPDATE dbo.status_incidents 
            SET updates = @updates, status = @status, updated_at = GETUTCDATE() {resolvedAt}
            WHERE id = @id;
            """, null, ("updates", JsonSerializer.Serialize(updates)), ("status", status), ("id", incidentId));
        await updateCmd.ExecuteNonQueryAsync(ct);

        return Results.Json(newUpdate, statusCode: 201);
    }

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

    private static object SerializeIncident(Dictionary<string, object?> incident) => new
    {
        id = incident["id"],
        name = incident["name"],
        impact = incident["impact"],
        status = incident["status"],
        incident_updates = incident["updates"],
        component_ids = incident["component_ids"],
        scheduled_for = incident["scheduled_for"],
        scheduled_until = incident["scheduled_until"],
        created_at = incident["created_at"],
        updated_at = incident["updated_at"],
        resolved_at = incident["resolved_at"]
    };
}
