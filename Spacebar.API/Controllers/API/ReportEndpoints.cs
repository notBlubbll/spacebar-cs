using System.Globalization;
using System.Text.Json;

namespace Spacebar.Server;

internal static class ReportEndpoints
{
    // Pinned src/schemas/api/reports/ReportMenu.ts order is part of GET /api/reporting.
    private static readonly Dictionary<string, string[]> Fields = new()
    {
        ["guild"] = ["guild_id"], ["guild_discovery"] = ["guild_id"], ["guild_directory_entry"] = ["guild_id", "channel_id"],
        ["guild_scheduled_event"] = ["guild_id", "guild_scheduled_event_id"], ["message"] = ["channel_id", "message_id"],
        ["stage_channel"] = ["channel_id", "guild_id", "stage_instance_id"], ["first_dm"] = ["channel_id", "message_id"],
        ["user"] = [], ["application"] = ["application_id"], ["widget"] = ["user_id", "widget_id"]
    };

    public static void MapReports(this WebApplication app)
    {
        var reports = app.MapGroup("/api/reporting").AddEndpointFilter(InstanceEndpoints.RequireSession);
        reports.MapGet("", () => Fields.Keys.ToArray());
        foreach (var (type, required) in Fields)
        {
            using var stream = typeof(ReportEndpoints).Assembly.GetManifestResourceStream($"Spacebar.Server.API.Resources.Assets.Reporting.{type}.json")
                ?? throw new InvalidDataException($"Missing report menu: {type}");
            var menu = JsonSerializer.Deserialize<JsonElement>(stream);
            reports.MapGet($"/menu/{type}", () => menu);
            reports.MapPost($"/{type}", async (JsonElement body, HttpRequest request, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, IConfiguration configuration, CancellationToken ct) =>
                Validate(type, required, menu, body, request) ?? await ReportIntake.Create(http, type, menu, body, database, snowflakes, configuration, ct));
        }
    }

    // Returns the error result for an invalid submission, or null when the report may be created.
    private static IResult? Validate(string type, string[] required, JsonElement menu, JsonElement body, HttpRequest request)
    {
        IResult Invalid(string field, string code, string message) => Results.BadRequest(new
        {
            code = 50035, message = "Invalid Form Body", request = SpacebarHttp.RequestLine(request),
            errors = new Dictionary<string, object> { [field] = new { _errors = new[] { new { code, message } } } }
        });

        if (body.ValueKind != JsonValueKind.Object) return Invalid("", "type", "must be object");
        foreach (var field in new[] { "name", "version", "variant", "language" })
            if (!body.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.String)
                return Invalid(field, "MISSING_FIELD", $"Missing required field {field}.");
        if (body.GetProperty("name").GetString() != type) return Invalid("name", "INVALID_REPORT_TYPE", $"Expected report type {type} but got {body.GetProperty("name").GetString()}");
        foreach (var field in new[] { "version", "variant" })
            if (body.GetProperty(field).GetString() != menu.GetProperty(field).GetString())
                return Invalid(field, $"INVALID_REPORT_MENU_{field.ToUpperInvariant()}", $"Expected report menu {field} {menu.GetProperty(field)}.");
        var nodes = menu.GetProperty("nodes");
        if (!body.TryGetProperty("breadcrumbs", out var crumbs) || crumbs.ValueKind != JsonValueKind.Array)
            return Invalid("breadcrumbs", "INVALID_REPORT_MENU_BREADCRUMBS", "Invalid report menu breadcrumbs.");
        var current = nodes.GetProperty(menu.GetProperty("root_node_id").GetInt32().ToString(CultureInfo.InvariantCulture));
        var first = true;
        foreach (var item in crumbs.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var id) || !nodes.TryGetProperty(id.ToString(CultureInfo.InvariantCulture), out var child))
                return Invalid("breadcrumbs", "INVALID_REPORT_MENU_BREADCRUMBS", "Invalid report menu breadcrumbs.");
            if (first) { first = false; continue; }
            if (!current.TryGetProperty("children", out var children) || children.ValueKind != JsonValueKind.Array ||
                !children.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.Array && x.GetArrayLength() > 1 && x[1].ValueKind == JsonValueKind.Number && x[1].GetInt32() == id))
                return Invalid("breadcrumbs", "INVALID_REPORT_MENU_BREADCRUMBS_PATH", "Invalid report menu breadcrumbs path.");
            current = child;
        }
        foreach (var field in required)
            if (!body.TryGetProperty(field, out _)) return Invalid(field, "MISSING_FIELD", $"Missing required field {field}.");
        // reporting/index.ts: a user report needs user_id OR reported_user_id, and only then is user_id demanded.
        if (type == "user" && !body.TryGetProperty("user_id", out _) && !body.TryGetProperty("reported_user_id", out _))
            return Invalid("user_id", "MISSING_FIELD", "Missing required field user_id.");
        return null;
    }
}
