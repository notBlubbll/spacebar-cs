// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/topics/reports.mdx
// (https://docs.discord.food/topics/reports, discord-userdoccers master).
//
// Already served elsewhere:
//   GET    /reporting/menu/{type}                             Controllers/API/ReportEndpoints.cs
//   POST   /reporting/{type}                                 Controllers/API/ReportEndpoints.cs
//   GET    /report/options                                   Missing/SafetyMissing.cs
//   POST   /reports                                          Missing/SafetyMissing.cs
//   POST   /reports/channels/{channel.id}/messages/{message.id} Missing/SafetyMissing.cs
//   POST   /reporting/review                                 Missing/SafetyMissing.cs
//   GET    /reporting/unauthenticated/experiment              Missing/SafetyMissing.cs
//   GET    /reporting/unauthenticated/capabilities            Missing/SafetyMissing.cs
//   POST   /reporting/unauthenticated/{type}/code             Missing/SafetyMissing.cs
//   POST   /reporting/unauthenticated/{type}/verify           Missing/SafetyMissing.cs
//   GET    /reporting/unauthenticated/menu/{type}             Missing/SafetyMissing.cs
//   POST   /reporting/unauthenticated/{type}                  Missing/SafetyMissing.cs
//
// The V1 "dirt" API was the only documented part with no route at all, so this file maps:
//   GET  /report - the report reason catalog ({reason, label, description})
//   POST /report - create a report for a message (channel_id + message_id) or user (user_id)
// POST /report reuses ReportIntake.Create, so the target is resolved, a reported message is
// snapshotted with its surrounding context, and the row lands in dbo.reports for the admin
// queue exactly like a V3 menu submission.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace Spacebar.Server;

public static class ReportsDocGapsEndpoints
{
    // GET /report returns these and POST /report accepts the identifier. The documented
    // example pins reason 2 to "Spam or Phishing Links"; the rest is the legacy client set.
    private static readonly (int Reason, string Label, string Description)[] Reasons =
    [
        (1, "Illegal Content", "Content that may violate the law."),
        (2, "Spam or Phishing Links", "Fake links, invites to a server via bot, malicious links or attachments."),
        (3, "Harassment", "Targeted abuse, threats, or bullying."),
        (4, "Self Harm", "Content that encourages or depicts self-harm."),
        (5, "NSFW Content", "Sexually explicit or otherwise not safe for work content.")
    ];

    public static void Map(WebApplication app)
    {
        var report = app.MapGroup("/api/report").AddEndpointFilter(InstanceEndpoints.RequireSession);

        report.MapGet("", (HttpRequest request) =>
        {
            var query = request.Query;
            var userId = QueryId(query, "user_id");
            var messageId = QueryId(query, "message_id");
            var channelId = QueryId(query, "channel_id");
            if (userId is null && (messageId is null || channelId is null))
                return Invalid("Either channel_id and message_id, or user_id must be provided.");
            return Results.Json(Reasons.Select(reason => new { reason = reason.Reason, label = reason.Label, description = reason.Description }));
        });

        report.MapPost("", async (JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes,
            IConfiguration configuration, CancellationToken ct) =>
        {
            if (body.ValueKind != JsonValueKind.Object) return Invalid("Expected a JSON object.");

            long? messageId = BodyId(body, "message_id");
            long? channelId = BodyId(body, "channel_id");
            long? userId = BodyId(body, "user_id");
            string type;
            var normalized = new JsonObject();
            if (messageId is long message && channelId is long channel)
            {
                type = "message";
                normalized["message_id"] = AccountSql.Id(message);
                normalized["channel_id"] = AccountSql.Id(channel);
            }
            else if (userId is long user)
            {
                type = "user";
                normalized["user_id"] = AccountSql.Id(user);
            }
            else return Invalid("Either channel_id and message_id, or user_id must be provided.");

            // The stored reason is the label of the breadcrumb path, like a V3 submission.
            int reason = body.TryGetProperty("reason", out var value) && value.TryGetInt32(out var id) ? id : 0;
            normalized["breadcrumbs"] = new JsonArray(1, Reasons.Any(x => x.Reason == reason) ? reason : 6);
            return await ReportIntake.Create(http, type, Menu(), JsonSerializer.SerializeToElement(normalized),
                database, snowflakes, configuration, ct);
        });
    }

    // Minimal menu so ReportIntake's pathLabels can turn [1, reason] into the reason label.
    private static JsonElement Menu()
    {
        var children = new JsonArray();
        foreach (var (reason, label, _) in Reasons) children.Add(new JsonArray(label, reason));
        children.Add(new JsonArray("Other", 6));
        return JsonSerializer.SerializeToElement(new JsonObject
        {
            ["root_node_id"] = 1,
            ["nodes"] = new JsonObject { ["1"] = new JsonObject { ["children"] = children } }
        });
    }

    private static long? QueryId(IQueryCollection query, string name) =>
        query.TryGetValue(name, out var value) && long.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    private static long? BodyId(JsonElement body, string name)
    {
        if (!body.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString();
        return text is not null && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    private static IResult Invalid(string message) =>
        Results.Json(new { code = 50035, message = "Invalid Form Body", errors = new { target = new { _errors = new[] { new { code = "BASE_TYPE_REQUIRED", message } } } } }, statusCode: 400);
}
