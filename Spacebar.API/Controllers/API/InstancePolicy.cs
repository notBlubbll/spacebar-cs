using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

internal static class InstancePolicy
{
    public static void MapInstancePolicy(this WebApplication app)
    {
        var config = app.Services.GetRequiredService<InstanceSettings>().PublicSettings;
        // GET /api/policies/instance/limits answers from a fresh parse of the embedded template with
        // the live dbo.config limits rows layered over configuration, so a dashboard write is visible
        // on the very next response -- no startup snapshot, no restart (Config.get() on every read,
        // src/api/routes_toplevel/policies/instance/limits.ts).
        app.MapGet("/api/policies/instance/limits", async (SpacebarDatabase database, IConfiguration configuration, CancellationToken ct) =>
        {
            var limits = Template();
            var layered = await LayeredLimitsAsync(database, configuration, ct);
            ApplyConfiguredLimits(limits, layered.GetSection("Spacebar:Limits"), tolerant: true);
            return Results.Json(limits);
        });
        var limits = Template();
        ApplyConfiguredLimits(limits, config.GetSection("Spacebar:Limits"), tolerant: false);
        app.MapGet("/api/policies/instance/config", () => new
        {
            limits_user_maxGuilds = limits["user"]!["maxGuilds"], limits_user_maxBio = limits["user"]!["maxBio"],
            limits_guild_maxEmojis = limits["guild"]!["maxEmojis"], limits_guild_maxRoles = limits["guild"]!["maxRoles"],
            limits_message_maxCharacters = limits["message"]!["maxCharacters"], limits_message_maxAttachmentSize = limits["message"]!["maxAttachmentSize"],
            limits_message_maxEmbedDownloadSize = limits["message"]!["maxEmbedDownloadSize"], limits_channel_maxWebhooks = limits["channel"]!["maxWebhooks"],
            register_dateOfBirth_required = config.GetValue("Spacebar:Register:DateOfBirth:Required", true),
            register_password_required = config.GetValue("Spacebar:Register:Password:Required", false), register_disabled = config.GetValue("Spacebar:Register:Disabled", false),
            register_requireInvite = config.GetValue("Spacebar:Register:RequireInvite", false), register_allowNewRegistration = config.GetValue("Spacebar:Register:AllowNewRegistration", true),
            register_allowMultipleAccounts = config.GetValue("Spacebar:Register:AllowMultipleAccounts", true),
            guild_autoJoin_canLeave = config.GetValue("Spacebar:Guild:AutoJoin:CanLeave", true), guild_autoJoin_guilds_x = config.GetSection("Spacebar:Guild:AutoJoin:Guilds").Get<string[]>() ?? [],
            register_email_required = config.GetValue("Spacebar:Register:Email:Required", false),
            can_recover_account = !string.IsNullOrEmpty(config["Spacebar:Email:Provider"]) && !string.IsNullOrEmpty(config["Spacebar:General:FrontPage"])
        });
        app.MapPost("/api/stop", Stop).AddEndpointFilter(InstanceEndpoints.RequireSession);
    }

    internal static JsonObject Template()
    {
        using var stream = typeof(InstancePolicy).Assembly.GetManifestResourceStream("Spacebar.Server.API.Resources.Assets.limits.json")
            ?? throw new InvalidDataException("Missing instance limits.");
        return JsonNode.Parse(stream)!.AsObject();
    }

    // The template's values are the defaults; a limits_* row overrides the configuration section it
    // maps to. Keys with no counterpart in the template are ignored here rather than fatal: the
    // limits response is a public contract, and a family that is not published yet cannot be served.
    internal static async Task<IConfigurationRoot> LayeredLimitsAsync(SpacebarDatabase database, IConfiguration configuration, CancellationToken ct)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        await using var db = await database.OpenAsync(ct);
        // LIKE N'limits[_]%' keeps the underscore literal (a character class), matching the raw predicate.
        await using var config = EfProtocolReads.Bound(db);
        var rows = await config.ConfigEntries.AsNoTracking().Where(c => c.Value != null && EF.Functions.Like(c.Key, "limits[_]%")).Select(c => new { c.Key, c.Value }).ToListAsync(ct);
        foreach (var row in rows)
        {
            using var parsed = JsonDocument.Parse(row.Value!);
            if (parsed.RootElement.ValueKind == JsonValueKind.Null) continue;
            UpstreamConfiguration.Flatten(values, "Spacebar:" + row.Key.Replace('_', ':'), parsed.RootElement);
        }
        // Later providers win, so the database layer takes precedence over configuration.
        return new ConfigurationBuilder().AddConfiguration(configuration).AddInMemoryCollection(values).Build();
    }

    private static void ApplyConfiguredLimits(JsonObject target, IConfigurationSection section, bool tolerant)
    {
        foreach (var child in section.GetChildren())
        {
            var name = target.Select(p => p.Key).FirstOrDefault(k => k.Equals(child.Key, StringComparison.OrdinalIgnoreCase));
            if (name is null)
            {
                if (tolerant) continue;
                throw new InvalidOperationException($"Unrecognized limit: {child.Path}");
            }
            if (target[name] is JsonObject nested) ApplyConfiguredLimits(nested, child, tolerant);
            else if (target[name]!.GetValueKind() is JsonValueKind.True or JsonValueKind.False) target[name] = child.Get<bool>();
            else target[name] = child.Get<int>();
        }
    }

    private static async Task<IResult> Stop(HttpContext http, SpacebarDatabase database, IHostApplicationLifetime lifetime, CancellationToken ct)
    {
        var rights = await EfProtocolReads.Rights(EfProtocolReads.Context(http), ClientCompatibility.UserId(http), ct);
        if ((rights & 1) == 0)
            return Results.Json(new { code = 50013, message = "Missing Permissions", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 403);
        http.Response.OnCompleted(() => { lifetime.StopApplication(); return Task.CompletedTask; });
        return Results.Text("OK");
    }
}