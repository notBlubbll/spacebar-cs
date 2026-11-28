using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Spacebar.Server;

internal static class InstancePolicy
{
    public static void MapInstancePolicy(this WebApplication app)
    {
        using var stream = typeof(InstancePolicy).Assembly.GetManifestResourceStream("Spacebar.Server.Protocol.Assets.limits.json")
            ?? throw new InvalidDataException("Missing instance limits.");
        var limits = JsonNode.Parse(stream)!.AsObject();
        var config = app.Services.GetRequiredService<InstanceSettings>().PublicSettings;
        ApplyConfiguredLimits(limits, config.GetSection("Spacebar:Limits"));
        app.MapGet("/api/policies/instance/limits", () => limits);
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

    private static void ApplyConfiguredLimits(JsonObject target, IConfigurationSection section)
    {
        foreach (var child in section.GetChildren())
        {
            var name = target.Select(p => p.Key).FirstOrDefault(k => k.Equals(child.Key, StringComparison.OrdinalIgnoreCase));
            if (name is null) throw new InvalidOperationException($"Unrecognized limit: {child.Path}");
            if (target[name] is JsonObject nested) ApplyConfiguredLimits(nested, child);
            else if (target[name]!.GetValueKind() is JsonValueKind.True or JsonValueKind.False) target[name] = child.Get<bool>();
            else target[name] = child.Get<int>();
        }
    }

    private static async Task<IResult> Stop(HttpContext http, SpacebarDatabase database, IHostApplicationLifetime lifetime, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT rights FROM dbo.users WHERE id = @id";
        cmd.Parameters.Add("@id", SqlDbType.BigInt).Value = ClientCompatibility.UserId(http);
        if ((Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)) & 1) == 0)
            return Results.Json(new { code = 50013, message = "Missing Permissions", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 403);
        http.Response.OnCompleted(() => { lifetime.StopApplication(); return Task.CompletedTask; });
        return Results.Text("OK");
    }
}
