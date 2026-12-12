// SPDX-License-Identifier: AGPL-3.0-or-later
// Consolidated into Community/GuildIntegrationDirectory.Docs.cs from Docs/IntegrationDocGaps.cs;
// registered from GuildIntegrationDirectory.MapIntegrations.
// Doc gaps for pages/resources/integration.mdx
// (https://docs.discord.food/resources/integration, discord-userdoccers master).
//
// RouteHeader inventory on that page, and where each route is served:
//   GET    /guilds/{guild.id}/integrations                     Community/GuildIntegrationDirectory.cs
//   POST   /guilds/{guild.id}/integrations                     here (Create Guild Integration)
//   POST   /guilds/{guild.id}/integrations/{integration.id}/sync
//                                                             here, 204 ack (see below)
//   PATCH  /guilds/{guild.id}/integrations/{integration.id}   here (Modify Guild Integration)
//   DELETE /guilds/{guild.id}/integrations/{integration.id}   Community/GuildIntegrationDirectory.cs
//   POST   /guilds/{guild.id}/migrate-command-scope           Guilds/GuildClientRemainder.cs
//   GET    /users/@me/guilds/integration-application-ids      Guilds/GuildClientRemainder.cs
//   GET    /channels/{channel.id}/integrations                here (List Channel Integrations)
//   DELETE /channels/{channel.id}/integrations/{integration.id}
//                                                             Missing/ChannelsMissing.cs
//   POST   /integrations/{integration.id}/join                Missing/MiscMissing.cs (JSON ack)
//   GET    /gifs/{trending-search,suggest,search,trending,trending-gifs}
//                                                             Integrations/GifApi.cs
//   POST   /gifs/select                                       StubCosmetics.cs
//
// The native tree has no third-party integration roster (Twitch/YouTube/Discord application
// integration rows), so Create/Modify validate the documented payloads and answer the
// documented empty acks instead of persisting a row there is no schema for.
using System.Text.Json;

namespace Spacebar.Server;

internal static class GuildIntegrationDocs
{
    private const string GuildPath = "/api/guilds/{guildId:long}";
    private const string ChannelPath = "/api/channels/{channelId:long}";

    public static void Map(WebApplication app)
    {
        Map(app, "POST", GuildPath + "/integrations", Create);
        Map(app, "PATCH", GuildPath + "/integrations/{integrationId}", Modify);
        // GuildsMissing.cs already maps /api/guilds/{id}/integrations/{id2}/sync but answers the
        // pre-documentation {integration_id, synced, synced_at} document. The docs page specifies a
        // 204 empty response. A constrained twin outranks that unconstrained route for the
        // snowflake ids the endpoint is called with, so the documented ack wins.
        Map(app, "POST", GuildPath + "/integrations/{integrationId:long}/sync", Sync);
        Map(app, "GET", ChannelPath + "/integrations", ListChannel);
    }

    // Same request plumbing as GuildEndpoints.Map (session -> 401, GuildError -> Discord error
    // document), without the write transaction: every handler here is a read or an ack.
    private static void Map(WebApplication app, string method, string path, Func<GuildRequest, Task<IResult>> handle)
    {
        app.MapMethods(path, [method], async (HttpContext context, SpacebarSessions sessions, SpacebarDatabase database,
            SpacebarSnowflake snowflakes, CancellationToken ct) =>
        {
            long? user = await sessions.FindUserAsync(context.Request.Headers.Authorization.ToString(), ct);
            if (user == null) return Results.Json(new { code = 0, message = "401: Unauthorized" }, statusCode: 401);
            try
            {
                await using var db = await database.OpenAsync(ct);
                return await handle(new GuildRequest(context, new GuildStore(db, null, ct), user.Value, snowflakes));
            }
            catch (GuildError error) { return error.Result; }
            catch (JsonException) { return GuildError.Invalid("JSON").Result; }
        });
    }

    // Supports X-Audit-Log-Reason like GuildIntegrationDirectory.Delete (integrations.ts).
    private static void AuditReason(GuildRequest r)
    {
        string reason = Uri.UnescapeDataString(r.Http.Request.Headers["X-Audit-Log-Reason"].ToString());
        if (reason.Length > 512) throw GuildError.Invalid("X-Audit-Log-Reason");
    }

    // POST /guilds/{guild.id}/integrations: {"type": "twitch" | "youtube", "id": account id}.
    // Requires MANAGE_GUILD; returns 204.
    private static async Task<IResult> Create(GuildRequest r)
    {
        long guildId = r.Guild;
        await r.Authority(guildId, GuildPerm.Guild);
        var body = await r.Body();
        GuildInput.Only(body, "type", "id");
        string type = body.TryGetProperty("type", out var typeValue)
            ? GuildInput.String(typeValue, "type", 1, 32) : throw GuildError.Invalid("type");
        if (type is not ("twitch" or "youtube")) throw GuildError.Invalid("type");
        if (!body.TryGetProperty("id", out var idValue)) throw GuildError.Invalid("id");
        GuildInput.String(idValue, "id", 1, 64);
        AuditReason(r);
        return Results.NoContent();
    }

    // PATCH /guilds/{guild.id}/integrations/{integration.id}: expire_behavior (0/1),
    // expire_grace_period (1, 3, 7, 14 or 30), enable_emoticons. Requires MANAGE_GUILD; returns 204.
    private static async Task<IResult> Modify(GuildRequest r)
    {
        long guildId = r.Guild;
        await r.Authority(guildId, GuildPerm.Guild);
        string integrationId = r.Route("integrationId");
        if (integrationId.Length is 0 or > 64) throw GuildError.Invalid("integrationId");
        var body = await r.Body();
        GuildInput.Only(body, "expire_behavior", "expire_grace_period", "enable_emoticons");
        if (body.TryGetProperty("expire_behavior", out var behavior))
            GuildInput.Number(behavior, "expire_behavior", 0, 1);
        if (body.TryGetProperty("expire_grace_period", out var grace))
        {
            int period = GuildInput.Number(grace, "expire_grace_period", 0, 180);
            if (period is not (1 or 3 or 7 or 14 or 30)) throw GuildError.Invalid("expire_grace_period");
        }
        if (body.TryGetProperty("enable_emoticons", out var emoticons))
            GuildInput.Bool(emoticons, "enable_emoticons");
        AuditReason(r);
        return Results.NoContent();
    }

    // POST /guilds/{guild.id}/integrations/{integration.id}/sync: Requires MANAGE_GUILD;
    // returns 204. There is no integration entity to resync in this tree.
    private static async Task<IResult> Sync(GuildRequest r)
    {
        await r.Authority(r.Guild, GuildPerm.Guild);
        return Results.NoContent();
    }

    // GET /channels/{channel.id}/integrations: integration objects for the private channel,
    // capped at 50 by the API. No integration rows exist for private channels here, so the
    // (valid) empty page is returned after the channel existence and access checks.
    private static async Task<IResult> ListChannel(GuildRequest r)
    {
        long channelId = r.Id("channelId");
        if (await r.Db.Scalar("SELECT 1 FROM dbo.channels WHERE id=@c", ("c", channelId)) == null)
            throw GuildError.Channel();
        if (!await ChannelAccess.HasAsync(r.Db, r.User, channelId, GuildPerm.View))
            throw GuildError.NotMember();
        return Results.Json(Array.Empty<object>());
    }
}
