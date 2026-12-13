// SPDX-License-Identifier: AGPL-3.0-or-later
// Consolidated into ChatEndpoints from Docs/ChannelDocGaps.cs.
// Gap fill for pages/resources/channel.mdx (https://docs.discord.food/resources/channel),
// the 53 RouteHeader blocks of the channel resource page. Two of them had no real
// implementation in the native server:
//   * GET  /channels/{channel.id}/linked-accounts  - no registration at all
//   * POST /users/@me/channels/group-dm-shell       - only the generic missing-routes default
// Both are Discord-only routes (neither is in discord-oss), so the documented request/response
// shapes are the oracle. Every other route on the page already has exactly one native
// registration, so those are left to their owners (see Extras/ChannelExtras.cs for the same
// reasoning).
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    // Registered from MapChat (Chat/ChatEndpoints.cs).
    internal static void MapChannelDocs(WebApplication app)
    {
        // MissingClientRoutes no longer maps this template: the documented POST is the only
        // method the client uses, so there is exactly one registration.
        app.MapPost("/api/users/@me/channels/group-dm-shell",
            (Func<HttpContext, Task<IResult>>)GroupDmShellEntry);
        // The canary reads the shell with GET before posting; there is no stored shell, so {}.
        app.MapGet("/api/users/@me/channels/group-dm-shell", () => Results.Json(new { }))
            .AddEndpointFilter(InstanceEndpoints.RequireSession);
        app.MapGet("/api/channels/{channelId:long}/linked-accounts",
            (Func<HttpContext, Task<IResult>>)LinkedAccountsEntry);
    }
    // ---- POST /users/@me/channels/group-dm-shell ---------------------------------------------
    // channel.mdx: "Creates a group DM channel with one recipient. Returns a private channel
    // object. Fires a Channel Create Gateway event."
    internal static async Task<IResult> GroupDmShellEntry(HttpContext http) => await Run(http, GroupDmShell);

    private static async Task<IResult> GroupDmShell(Request r)
    {
        var body = await r.Body();
        long target = Snowflake(body["recipient_id"]?.ToString(), "recipient_id");
        if (target == r.User) throw Invalid("recipient_id: Cannot create a group DM with yourself");
        await using (var users = EfChatReads.Bound(r.Db))
            if (!await users.Users.AsNoTracking().AnyAsync(u => u.Id == target, r.Ct))
                throw new ChatError(400, 50033, "Invalid recipient");
        // Same participant rules as Create Private Channel (users/@me/channels.ts:68).
        if ((await BlockedAmong(r, r.User, [target])).Count > 0)
            throw new ChatError(403, 50007, "Cannot send messages to this user");
        await CheckDmCreation(r, [target]);
        int limit = r.Policy.Number("limits_channel_maxGroupDmRecipients", 25);
        if (limit < 2) throw new ChatError(400, 30004, $"Maximum number of recipients reached ({limit})");

        long id = r.Next();
        await r.Execute("""
            INSERT dbo.channels (id,created_at,type,name,owner_id,flags,nsfw)
            VALUES(@c,SYSUTCDATETIME(),3,NULL,@owner,0,0)
            """, ("@c", id), ("@owner", r.User));
        await using (var ef = EfChatReads.Bound(r.Db))
        {
            ef.Recipients.Add(new Recipient { Id = r.Next(), ChannelId = id, UserId = r.User, Closed = false });
            ef.Recipients.Add(new Recipient { Id = r.Next(), ChannelId = id, UserId = target, Closed = false });
            await ef.SaveChangesAsync(r.Ct);
        }
        var dto = (await Dms(r, id, null)).Single();
        // channel.mdx Channel Structure fields the private-channel projection does not carry.
        dto["flags"] = 0;
        dto["managed"] = false;
        var channel = new Channel(id, null, 3, r.User, false, 0);
        foreach (long u in new[] { r.User, target })
            r.NotifyUser(u, "CHANNEL_CREATE", WithoutRecipient(dto, u), channel);
        return Results.Json(WithoutRecipient(dto, r.User));
    }

    // ---- GET /channels/{channel.id}/linked-accounts ------------------------------------------
    // channel.mdx: OAuth2 (dm_channels.read); returns
    // { linked_accounts: { "<user id>": [{ id, name }] } } for the users in a group DM.
    internal static async Task<IResult> LinkedAccountsEntry(HttpContext http)
    {
        var services = http.RequestServices;
        var ct = http.RequestAborted;
        long? user = await services.GetRequiredService<SpacebarSessions>()
            .FindUserAsync(http.Request.Headers.Authorization.ToString(), ct);
        await using var db = await services.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        if (user is null)
        {
            var (oauthUser, error) = await OAuthUser(http, db, ct);
            if (error is not null) return error;
            user = oauthUser;
        }
        var request = new Request(http, db, user.Value);
        try { return await LinkedAccounts(request); }
        catch (ChatError error) { return Results.Json(new { code = error.Code, message = error.Message }, statusCode: error.Status); }
        catch (JsonException) { return Results.Json(new { code = 50035, message = "Invalid JSON body" }, statusCode: 400); }
    }

    // The docs make this route OAuth2-only; sessions are accepted as well because every other
    // channel route in this server is session-authenticated. The documented scope is enforced
    // for opaque OAuth2 bearer tokens.
    private static async Task<(long User, IResult? Error)> OAuthUser(HttpContext http, SqlConnection db, CancellationToken ct)
    {
        string header = http.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) || header.Length <= 7)
            return (0, SpacebarHttp.Unauthenticated(http.Request));
        long user; string? scopes;
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT user_id,scopes FROM dbo.oauth2_tokens WHERE access_token_hash=@hash AND expires_at>SYSUTCDATETIME()";
        cmd.Parameters.AddWithValue("@hash", OAuth2Routes.Hash(header[7..]));
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
                return (0, Results.Json(new { code = 0, message = "401: Unauthorized" }, statusCode: 401));
            user = reader.GetInt64(0);
            scopes = reader.IsDBNull(1) ? null : reader.GetString(1);
        }
        bool hasScope;
        try { hasScope = scopes is not null && (JsonSerializer.Deserialize<string[]>(scopes) ?? []).Contains("dm_channels.read", StringComparer.Ordinal); }
        catch (JsonException) { hasScope = false; }
        // MISSING_REQUIRED_OAUTH2_SCOPE, as GuildMembers.cs uses for guilds.join.
        if (!hasScope) return (0, Results.Json(new { code = 50026, message = "Missing required OAuth2 scope" }, statusCode: 400));
        return (user, null);
    }

    private static async Task<IResult> LinkedAccounts(Request r)
    {
        var channel = await r.GetChannel();
        if (channel.Guild is not null || channel.Type is not (1 or 3))
            throw new ChatError(400, 50024, "Cannot execute action on this channel type");
        HashSet<long> recipients;
        await using (var ef = EfChatReads.Bound(r.Db))
            recipients = (await ef.Recipients.AsNoTracking().Where(rc => rc.ChannelId == channel.Id)
                .Select(rc => rc.UserId).ToListAsync(r.Ct)).ToHashSet();
        var requested = new List<long>();
        foreach (var key in new[] { "user_ids", "user_ids[]" })
            foreach (var raw in r.Http.Request.Query[key])
                if (!string.IsNullOrWhiteSpace(raw))
                    foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        requested.Add(Snowflake(part, key));
        // Whatever the query asks for, only users in this channel are ever disclosed.
        var targets = (requested.Count == 0 ? recipients : requested.Where(recipients.Contains)).Distinct().Order().ToList();
        var accounts = new Dictionary<long, List<JsonObject>>();
        if (targets.Count > 0)
            foreach (var (userId, account) in await r.Rows("""
                SELECT user_id,external_id,name FROM dbo.connected_accounts
                WHERE user_id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@ids)) AND revoked=0 AND visibility<>0
                ORDER BY user_id,id
                """, row => (User: row.GetInt64(0), Account: new JsonObject
                {
                    ["id"] = row.GetString(1), ["name"] = row.GetString(2)
                }), ("@ids", Ids(targets))))
            {
                if (!accounts.TryGetValue(userId, out var list)) accounts[userId] = list = [];
                list.Add(account);
            }
        var linked = new JsonObject();
        foreach (long id in targets)
        {
            var array = new JsonArray();
            if (accounts.TryGetValue(id, out var list))
                foreach (var account in list) array.Add(account.DeepClone());
            linked[Id(id)] = array;
        }
        return Results.Json(new { linked_accounts = linked });
    }
}
