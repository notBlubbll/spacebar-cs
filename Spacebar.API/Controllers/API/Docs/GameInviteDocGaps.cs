// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/resources/game-invite.mdx
// (https://docs.discord.food/resources/game-invite, discord-userdoccers master).
//
// RouteHeaders on that page and where this file stands:
//   POST   /game-invite/@me                         Create Game Invite (supportsOAuth2)
//   DELETE /game-invite/@me/{game_invite.invite_id} Delete Game Invite
//   DELETE /game-invite/@me                         Delete Game Invites
//
// Extras/MissingClientRoutes.cs already registers the two patterns for every method and
// Missing/ApplicationsMissing.cs answers them with an invented {id, game_id, inviter_id,
// status, created_at} body and no gateway events. This file registers the documented handlers
// a second time with endpoint Order -1 (the same override as ApplicationDirectoryDocGaps.cs):
// when the route pattern and HTTP method tie, the lower Order wins, so these handlers take
// over without editing the hub or any other controller.
//
// Shapes follow the page: the Game Invite object (invite_id, created_at, ttl, inviter_id,
// recipient_id, platform_type, launch_parameters, optional installed/joinable, fallback_url,
// application_asset, application_name); POST answers {invite_id}; both DELETEs answer 204.
// Gateway events: GAME_INVITE_CREATE (recipient), GAME_INVITE_DELETE {invite_id} and
// GAME_INVITE_DELETE_MANY {invite_ids} (affected users).
//
// Invites live in a process-local table (like the game-organization invites in
// Missing/PartnerMissing.cs): there is no game_invite table and a migration is outside this
// file's scope. Entries expire after created_at + ttl and are pruned lazily; READY caps the
// received list at 100 (gateway-events.mdx), so the oldest received invite is dropped past
// that. The documented Xbox application lock is Discord's integration detail and is not
// enforced; platform_type is "xbox", the only documented producer, because this port has no
// per-user connection roster to read it from.
using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;

namespace Spacebar.Server;

public static class GameInviteDocGapsEndpoints
{
    private const int DefaultTtl = 900, MinTtl = 300, MaxTtl = 86400;
    private const int MaxLaunchParameters = 8192, MinApplicationName = 2, MaxApplicationName = 128;
    private const int MaxReceived = 100; // gateway-events.mdx READY: game_invites (max 100)
    private const string XboxPlatform = "xbox"; // the documented producer of game invites

    private static readonly ConcurrentDictionary<long, GameInvite> Invites = new();

    private sealed record GameInvite(long InviteId, DateTimeOffset CreatedAt, int Ttl, long InviterId,
        long RecipientId, string PlatformType, string LaunchParameters, string? FallbackUrl,
        string ApplicationAsset, string ApplicationName)
    {
        internal bool IsExpired(DateTimeOffset now) => now >= CreatedAt.AddSeconds(Ttl);
    }

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api").AddEndpointFilter(RequireSessionOrOAuth2);
        Override(api.MapPost("/game-invite/@me", CreateGameInvite));
        Override(api.MapDelete("/game-invite/@me/{inviteId}", DeleteGameInvite));
        Override(api.MapDelete("/game-invite/@me", DeleteGameInvites));
    }

    // 0 is the default order; -1 makes these endpoints win over the MissingClientRoutes stubs.
    private static void Override(RouteHandlerBuilder endpoint) =>
        endpoint.Add(builder => ((RouteEndpointBuilder)builder).Order = -1);

    // Same contract as InstanceEndpoints.RequireSession, plus the OAuth2 access tokens the
    // RouteHeader's supportsOAuth2 marker promises: those are stored hashed in dbo.oauth2_tokens
    // (OAuth2Routes), which SpacebarSessions does not resolve.
    private static async ValueTask<object?> RequireSessionOrOAuth2(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var authorization = http.Request.Headers.Authorization.ToString();
        long? user = await http.RequestServices.GetRequiredService<SpacebarSessions>()
            .FindUserAsync(authorization, http.RequestAborted);
        if (user is null && authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = authorization["Bearer ".Length..].Trim();
            if (token.Length > 0)
            {
                await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>()
                    .OpenAsync(http.RequestAborted);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT user_id FROM dbo.oauth2_tokens WHERE access_token_hash=@hash AND expires_at>SYSUTCDATETIME()";
                cmd.Parameters.Add("@hash", SqlDbType.VarChar, 43).Value = OAuth2Routes.Hash(token);
                if (await cmd.ExecuteScalarAsync(http.RequestAborted) is long oauthUser) user = oauthUser;
            }
        }
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        http.Items[ClientCompatibility.AuthenticatedUser] = userId;
        return await next(context);
    }

    // ---- create ------------------------------------------------------------------------------

    private static async Task<IResult> CreateGameInvite(JsonElement body, HttpContext http, SpacebarDatabase database,
        SpacebarSnowflake snowflakes, SpacebarEvents events, CancellationToken ct)
    {
        var errors = new Dictionary<string, object>();
        void Fail(string field, string code, string message) =>
            errors[field] = new { _errors = new[] { new { code, message } } };

        if (body.ValueKind != JsonValueKind.Object)
        {
            Fail("_errors", "BASE_TYPE_REQUIRED", "Expected a JSON object");
            return FormError(http.Request, errors);
        }

        long recipientId = 0;
        if (!body.TryGetProperty("recipient_id", out var recipient) || recipient.ValueKind == JsonValueKind.Null)
            Fail("recipient_id", "BASE_TYPE_REQUIRED", "This field is required");
        else if (!TrySnowflake(recipient, out recipientId))
            Fail("recipient_id", "BASE_TYPE_BAD_SNOWFLAKE", "Value is not a valid snowflake");

        string? launchParameters = null;
        if (!body.TryGetProperty("launch_parameters", out var launch) || launch.ValueKind == JsonValueKind.Null)
            Fail("launch_parameters", "BASE_TYPE_REQUIRED", "This field is required");
        else if (launch.ValueKind != JsonValueKind.String)
            Fail("launch_parameters", "BASE_TYPE_STRING", "Value must be a string");
        else if (launch.GetString() is { Length: > MaxLaunchParameters })
            Fail("launch_parameters", "BASE_TYPE_MAX_LENGTH", $"Must be {MaxLaunchParameters} or fewer in length");
        else launchParameters = launch.GetString();

        string? applicationAsset = null;
        if (!body.TryGetProperty("application_asset", out var asset) || asset.ValueKind == JsonValueKind.Null)
            Fail("application_asset", "BASE_TYPE_REQUIRED", "This field is required");
        else if (asset.ValueKind != JsonValueKind.String)
            Fail("application_asset", "BASE_TYPE_STRING", "Value must be a string");
        else applicationAsset = asset.GetString();

        string? applicationName = null;
        if (!body.TryGetProperty("application_name", out var name) || name.ValueKind == JsonValueKind.Null)
            Fail("application_name", "BASE_TYPE_REQUIRED", "This field is required");
        else if (name.ValueKind != JsonValueKind.String)
            Fail("application_name", "BASE_TYPE_STRING", "Value must be a string");
        else if (name.GetString() is not { Length: >= MinApplicationName and <= MaxApplicationName })
            Fail("application_name", "BASE_TYPE_BAD_LENGTH", $"Must be between {MinApplicationName} and {MaxApplicationName} in length");
        else applicationName = name.GetString();

        string? fallbackUrl = null;
        if (body.TryGetProperty("fallback_url", out var fallback) && fallback.ValueKind != JsonValueKind.Null)
        {
            if (fallback.ValueKind != JsonValueKind.String)
                Fail("fallback_url", "BASE_TYPE_STRING", "Value must be a string");
            else fallbackUrl = fallback.GetString();
        }

        var ttl = DefaultTtl;
        if (body.TryGetProperty("ttl", out var ttlElement) && ttlElement.ValueKind != JsonValueKind.Null)
        {
            if (ttlElement.ValueKind != JsonValueKind.Number || !ttlElement.TryGetInt32(out var requested))
                Fail("ttl", "BASE_TYPE_INT", "Value must be an integer");
            else if (requested < MinTtl)
                Fail("ttl", "NUMBER_TYPE_MIN", $"Must be greater than or equal to {MinTtl}.");
            else if (requested > MaxTtl)
                Fail("ttl", "NUMBER_TYPE_MAX", $"Must be less than or equal to {MaxTtl}.");
            else ttl = requested;
        }

        if (errors.Count > 0) return FormError(http.Request, errors);

        await using (var db = await database.OpenAsync(ct))
        {
            await using var exists = db.CreateCommand();
            exists.CommandText = "SELECT 1 FROM dbo.users WHERE id=@id AND disabled=0 AND deleted=0";
            exists.Parameters.Add("@id", SqlDbType.BigInt).Value = recipientId;
            if (await exists.ExecuteScalarAsync(ct) is null)
                return Results.Json(new { code = 10013, message = "Unknown User", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 404);
        }

        var now = DateTimeOffset.UtcNow;
        PruneExpired(now);
        var self = ClientCompatibility.UserId(http);
        var invite = new GameInvite(snowflakes.Next(), now, ttl, self, recipientId, XboxPlatform,
            launchParameters!, fallbackUrl, applicationAsset!, applicationName!);
        Invites[invite.InviteId] = invite;
        EnforceReceivedLimit(recipientId, now);
        events.PublishToUser(recipientId, "GAME_INVITE_CREATE", Payload(invite));
        return Results.Json(new { invite_id = Snow(invite.InviteId) });
    }

    // ---- delete ------------------------------------------------------------------------------

    private static IResult DeleteGameInvite(string inviteId, HttpContext http, SpacebarEvents events)
    {
        PruneExpired(DateTimeOffset.UtcNow);
        var self = ClientCompatibility.UserId(http);
        if (!long.TryParse(inviteId, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            || !Invites.TryGetValue(id, out var invite) || (invite.InviterId != self && invite.RecipientId != self))
            return UnknownInvite(http.Request);
        if (!Invites.TryRemove(id, out invite)) return UnknownInvite(http.Request);
        PublishDelete(events, invite);
        return Results.NoContent();
    }

    private static IResult DeleteGameInvites(HttpContext http, SpacebarEvents events)
    {
        PruneExpired(DateTimeOffset.UtcNow);
        var self = ClientCompatibility.UserId(http);
        var removed = new Dictionary<long, List<long>>();
        foreach (var (id, invite) in Invites)
        {
            if (invite.InviterId != self && invite.RecipientId != self) continue;
            if (Invites.TryRemove(id, out var gone)) Remove(removed, gone);
        }
        foreach (var (user, ids) in removed)
            events.PublishToUser(user, "GAME_INVITE_DELETE_MANY", new { invite_ids = ids.Select(Snow).ToArray() });
        return Results.NoContent();
    }

    // ---- helpers -----------------------------------------------------------------------------

    private static void Remove(Dictionary<long, List<long>> removed, GameInvite invite)
    {
        Add(removed, invite.InviterId, invite.InviteId);
        if (invite.RecipientId != invite.InviterId) Add(removed, invite.RecipientId, invite.InviteId);
    }

    private static void Add(Dictionary<long, List<long>> removed, long user, long id)
    {
        if (!removed.TryGetValue(user, out var ids)) removed[user] = ids = [];
        if (!ids.Contains(id)) ids.Add(id);
    }

    private static void PublishDelete(SpacebarEvents events, GameInvite invite)
    {
        var payload = new { invite_id = Snow(invite.InviteId) };
        events.PublishToUser(invite.InviterId, "GAME_INVITE_DELETE", payload);
        if (invite.RecipientId != invite.InviterId) events.PublishToUser(invite.RecipientId, "GAME_INVITE_DELETE", payload);
    }

    private static void PruneExpired(DateTimeOffset now)
    {
        foreach (var (id, invite) in Invites)
            if (invite.IsExpired(now)) Invites.TryRemove(id, out _);
    }

    // READY only carries the newest 100 received invites, so older ones stop being visible.
    private static void EnforceReceivedLimit(long recipientId, DateTimeOffset now)
    {
        var received = Invites.Where(pair => pair.Value.RecipientId == recipientId && !pair.Value.IsExpired(now))
            .OrderBy(pair => pair.Value.CreatedAt).ToArray();
        for (var i = 0; i < received.Length - MaxReceived; i++) Invites.TryRemove(received[i].Key, out _);
    }

    private static object Payload(GameInvite invite) => new
    {
        invite_id = Snow(invite.InviteId),
        created_at = invite.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
        ttl = invite.Ttl,
        inviter_id = Snow(invite.InviterId),
        recipient_id = Snow(invite.RecipientId),
        platform_type = invite.PlatformType,
        launch_parameters = invite.LaunchParameters,
        fallback_url = invite.FallbackUrl,
        application_asset = invite.ApplicationAsset,
        application_name = invite.ApplicationName,
    };

    private static bool TrySnowflake(JsonElement element, out long id)
    {
        id = 0;
        return element.ValueKind switch
        {
            JsonValueKind.String => long.TryParse(element.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0,
            JsonValueKind.Number => element.TryGetInt64(out id) && id > 0,
            _ => false,
        };
    }

    private static string Snow(long id) => id.ToString(CultureInfo.InvariantCulture);

    private static IResult FormError(HttpRequest request, Dictionary<string, object> errors) =>
        Results.Json(new { code = 50035, message = "Invalid Form Body", errors, request = SpacebarHttp.RequestLine(request) }, statusCode: 400);

    private static IResult UnknownInvite(HttpRequest request) =>
        Results.Json(new { code = 10006, message = "Unknown Invite", request = SpacebarHttp.RequestLine(request) }, statusCode: 404);
}
