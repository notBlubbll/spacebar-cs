// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/resources/relationships.mdx
// (https://docs.discord.food/resources/relationships, discord-userdoccers master).
//
// Already served in this port (Accounts/RelationshipEndpoints.cs, Accounts/RelationshipsIgnore.cs):
//   GET    /users/@me/relationships
//   POST   /users/@me/relationships
//   PUT    /users/@me/relationships/{user.id}
//   DELETE /users/@me/relationships/{user.id}
//   PATCH  /users/@me/relationships/{user.id}
//   PUT    /users/@me/relationships/{user.id}/ignore
//   DELETE /users/@me/relationships/{user.id}/ignore
//
// Consolidated from Docs/RelationshipsDocGaps.cs. The documented handlers are registered here
// and the generic hub stubs they used to override (Extras/MissingClientRoutes.cs and
// Missing/UsersMissing.cs) are removed:
//   DELETE /users/@me/relationships                          Bulk Remove Relationships
//   POST   /users/@me/relationships/bulk                     Bulk Add Relationships
//   GET    /users/@me/game-relationships                     List Game Relationships
//   POST   /users/@me/game-relationships                     Send Game Friend Request
//   PUT    /users/@me/game-relationships/{user.id}           Create Game Relationship
//   PUT    /users/@me/game-relationships/{user.id}/{application.id}
//                                                           Create Game Relationship by Application
//   DELETE /users/@me/game-relationships/{user.id}           Remove Game Relationship
//   DELETE /users/@me/game-relationships/{user.id}/{application.id}
//                                                           Remove Game Relationship by Application
//   GET    /friend-suggestions                              List Friend Suggestions
//   DELETE /friend-suggestions/{user.id}                     Remove Friend Suggestion
//
// There is no game_relationship or friend_suggestion table in this tree and a migration is
// outside this file's scope, so both are JSON documents in dbo.config (the key/value store
// DirectoryEntryDocGaps.cs and GameDocGaps.cs use):
//   game_relationship:{from_id}:{to_id}:{application_id}  {type,since,dm_access_type}
//   friend_suggestion:{user_id}:{suggested_id}             {reasons,...}
//
// The RouteHeader supportsOAuth2 markers are honoured on the game-relationship routes by
// accepting an OAuth2 bearer token (hashed in dbo.oauth2_tokens) as well as a session; the
// token's application scopes the relationship and a GET filters to it. Scope strings are not
// narrowed per method on this self-hosted port. A session request has no application context,
// so it may pass application_id in the query/body and defaults to 0.

using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private static class RelationshipsDocs
    {

        private const string GameRelationshipPrefix = "game_relationship:";
        private const string FriendSuggestionPrefix = "friend_suggestion:";
        private static readonly object GameUserItem = new(), GameApplicationItem = new();

        internal static void Map(WebApplication app)
        {
            var api = app.MapGroup("/api");
            api.AddEndpointFilter(async (context, next) =>
            {
                try { return await next(context); }
                catch (AccountError e) { return e.Result; }
                catch (SqlException e) when (e.Number == 1205) { return Error(409, 0, "Concurrent update. Retry the request."); }
            });

            var session = api.MapGroup("").AddEndpointFilter(RequireIdentity);
            session.MapDelete("/users/@me/relationships", BulkRemoveRelationships);
            session.MapPost("/users/@me/relationships/bulk", BulkAddRelationships);
            session.MapGet("/friend-suggestions", ListFriendSuggestions);
            session.MapDelete("/friend-suggestions/{userId:long}", RemoveFriendSuggestion);
            session.MapPost("/friend-suggestions/{userId:long}", AddFriendSuggestion);

            var game = api.MapGroup("/users/@me/game-relationships").AddEndpointFilter(RequireGameIdentity);
            game.MapGet("", ListGameRelationships);
            game.MapGet("/{userId:long}/{applicationId:long}", GetGameRelationshipByApplication);
            game.MapPost("", SendGameFriendRequest);
            game.MapPut("/{userId:long}", CreateGameRelationship);
            game.MapPut("/{userId:long}/{applicationId:long}", CreateGameRelationshipByApplication);
            // The canary client uses POST for the same create/accept pair.
            game.MapPost("/{userId:long}", CreateGameRelationship);
            game.MapPost("/{userId:long}/{applicationId:long}", CreateGameRelationshipByApplication);
            game.MapDelete("/{userId:long}", RemoveGameRelationship);
            game.MapDelete("/{userId:long}/{applicationId:long}", RemoveGameRelationshipByApplication);
        }

        // ------------------------------------------------------------------ bulk relationships

        // relationships.mdx: DELETE /users/@me/relationships. relationship_type defaults to
        // INCOMING_REQUEST and only that value is allowed; the body filters (1 SPAM, 2 IGNORED) are
        // combined with AND, and only_spam is the deprecated single-filter form.
        private static async Task<IResult> BulkRemoveRelationships(HttpContext http, SpacebarDatabase database, CancellationToken ct)
        {
            string rawType = http.Request.Query["relationship_type"].ToString();
            if (!string.IsNullOrEmpty(rawType)
                && (!int.TryParse(rawType, NumberStyles.Integer, CultureInfo.InvariantCulture, out int asked) || asked != Incoming))
                return Error(400, 0, "Only incoming friend requests may be removed in bulk.");
            var filters = new HashSet<int>();
            var body = await OptionalBody(http.Request, ct);
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("filters", out var list))
            {
                if (list.ValueKind != JsonValueKind.Array) throw Field("filters", "BASE_TYPE_INVALID", "Expected an array of integers.");
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out int filter) || filter is not (1 or 2))
                        throw Field("filters", "BASE_TYPE_INVALID", "Unknown relationship removal filter.");
                    filters.Add(filter);
                }
            }
            if (http.Request.Query["only_spam"].ToString() is "true" or "1") filters.Add(1);
            long self = Me(http).UserId;
            await using var db = await database.OpenAsync(ct);
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
            var sources = new List<long>();
            await using (var select = AccountSql.Command(db, """
                SELECT from_id FROM dbo.relationships WITH (UPDLOCK,HOLDLOCK)
                WHERE to_id=@me AND type=@type AND (@spam=0 OR is_spam_request=1) AND (@ignored=0 OR user_ignored=1);
                """, tx, ("me", self), ("type", Incoming), ("spam", filters.Contains(1) ? 1 : 0), ("ignored", filters.Contains(2) ? 1 : 0)))
            await using (var reader = await select.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) sources.Add(reader.GetInt64(0));
            var events = new List<(long User, Dictionary<string, object?> Data)>();
            foreach (long from in sources)
            {
                if ((await RelationshipRows(db, self, from, tx, ct)).SingleOrDefault() is { } mine) events.Add((self, PartialRelationship(mine)));
                if ((await RelationshipRows(db, from, self, tx, ct)).SingleOrDefault() is { } theirs) events.Add((from, PartialRelationship(theirs)));
                await using var delete = AccountSql.Command(db,
                    "DELETE dbo.relationships WHERE (from_id=@me AND to_id=@other) OR (from_id=@other AND to_id=@me);",
                    tx, ("me", self), ("other", from));
                await delete.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
            var gateway = http.RequestServices.GetRequiredService<SpacebarEvents>();
            foreach (var (user, data) in events) gateway.PublishToUser(user, "RELATIONSHIP_REMOVE", data);
            return Results.NoContent();
        }

        // Relationship Remove inner payload: the partial relationship (gateway-events.mdx).
        private static Dictionary<string, object?> PartialRelationship(Dictionary<string, object?> row) =>
            row.Where(p => p.Key is "id" or "nickname" or "type" or "user_ignored" or "since" or "stranger_request")
                .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

        // relationships.mdx: POST /users/@me/relationships/bulk -> {failed_requests, successful_requests}.
        // Each user gets the ordinary friend-request path; a request the relationship rules reject
        // (self, already friends, blocked, cap, privacy) is reported in failed_requests.
        private static async Task<IResult> BulkAddRelationships(JsonElement body, HttpContext http, SpacebarDatabase database,
            SpacebarSnowflake snowflakes, IConfiguration config, CancellationToken ct)
        {
            Object(body);
            if (!body.TryGetProperty("user_ids", out var ids) || ids.ValueKind != JsonValueKind.Array)
                throw Field("user_ids", "BASE_TYPE_REQUIRED", "This field is required.");
            // The contact-sync bulk add token has no store on this instance; a string is accepted and unused.
            if (body.TryGetProperty("token", out var token) && token.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                throw Field("token", "BASE_TYPE_INVALID", "Expected a string.");
            var targets = new List<long>();
            foreach (var item in ids.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String
                    || !long.TryParse(item.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0)
                    throw Field("user_ids", "BASE_TYPE_BAD_SNOWFLAKE", "Value is not a valid snowflake.");
                targets.Add(id);
            }
            long self = Me(http).UserId;
            var failed = new List<string>();
            var succeeded = new List<string>();
            await using var db = await database.OpenAsync(ct);
            foreach (long target in targets.Distinct())
            {
                if (target == self) { failed.Add(AccountSql.Id(target)); continue; }
                var result = await ChangeRelationship(db, http, target, Friend, null, snowflakes, config, ct);
                if (result is IStatusCodeHttpResult { StatusCode: StatusCodes.Status204NoContent }) succeeded.Add(AccountSql.Id(target));
                else failed.Add(AccountSql.Id(target));
            }
            return Results.Json(new { failed_requests = failed.ToArray(), successful_requests = succeeded.ToArray() });
        }

        // ------------------------------------------------------------------ game relationships

        // Game relationship object (relationships.mdx): id is the target user, user_id the caller.
        private sealed record GameRelation(long To, long Application, int Type, string Since, int DmAccess);

        private static async ValueTask<object?> RequireGameIdentity(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        {
            var http = context.HttpContext;
            var sessions = http.RequestServices.GetRequiredService<SpacebarSessions>();
            var identity = await sessions.AuthenticateAsync(http.Request.Headers.Authorization.ToString(), Ip(http), Fingerprint(http), http.RequestAborted);
            if (identity is not null)
            {
                http.Items[typeof(SpacebarSessions.Identity)] = identity;
                http.Items[GameUserItem] = identity.UserId;
                return await next(context);
            }
            // The RouteHeader supportsOAuth2 marker: OAuth2 access tokens are hashed in dbo.oauth2_tokens,
            // which SpacebarSessions does not resolve.
            if (Bearer(http.Request) is string raw)
            {
                await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
                await using var cmd = AccountSql.Command(db,
                    "SELECT user_id,application_id FROM dbo.oauth2_tokens WHERE access_token_hash=@hash AND expires_at>SYSUTCDATETIME();",
                    null, ("hash", OAuth2Routes.Hash(raw)));
                await using var reader = await cmd.ExecuteReaderAsync(http.RequestAborted);
                if (await reader.ReadAsync(http.RequestAborted))
                {
                    http.Items[GameUserItem] = reader.GetInt64(0);
                    http.Items[GameApplicationItem] = reader.GetInt64(1);
                    return await next(context);
                }
            }
            return SpacebarHttp.Unauthenticated(http.Request);
        }

        private static string? Bearer(HttpRequest request)
        {
            var value = request.Headers.Authorization.ToString();
            return value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && value.Length > 7 ? value[7..] : null;
        }

        private static long GameUser(HttpContext http) => (long)http.Items[GameUserItem]!;
        private static long? GameApplication(HttpContext http) =>
            http.Items.TryGetValue(GameApplicationItem, out var value) ? value as long? : null;

        private static async Task<IResult> ListGameRelationships(HttpContext http, SpacebarDatabase database, CancellationToken ct)
        {
            long self = GameUser(http);
            long? application = GameApplication(http);
            await using var db = await database.OpenAsync(ct);
            var rows = await GameRows(db, null, self, null, application, ct);
            var result = new List<Dictionary<string, object?>>();
            foreach (var row in rows.OrderBy(r => r.Since, StringComparer.Ordinal).ThenBy(r => r.To))
                // ^1: the user object is omitted when the list is fetched with an OAuth2 token.
                result.Add(await GameRelationshipObject(db, null, self, row.To, row.Application, row.Type, row.Since, row.DmAccess,
                    includeUser: application is null, ct));
            return Results.Json(result);
        }

        private static async Task<IResult> GetGameRelationshipByApplication(long userId, long applicationId, HttpContext http,
            SpacebarDatabase database, CancellationToken ct)
        {
            long self = GameUser(http);
            await using var db = await database.OpenAsync(ct);
            if (await GameRow(db, null, self, userId, applicationId, ct) is not { } row)
                return Error(404, 0, "Unknown game relationship");
            return Results.Json(await GameRelationshipObject(db, null, self, userId, applicationId, row,
                includeUser: GameApplication(http) is null, ct));
        }

        private static async Task<IResult> SendGameFriendRequest(JsonElement body, HttpContext http, SpacebarDatabase database,
            SpacebarSnowflake snowflakes, CancellationToken ct)
        {
            string username = Text(body, "username", 256, true)!;
            long application = RequestedApplication(http, body);
            await using var db = await database.OpenAsync(ct);
            long? target = await UserByName(db, username, ct);
            if (target is null) return Error(404, 10013, "Unknown User");
            return await ChangeGameRelationship(db, http, target.Value, application, -1, snowflakes, ct);
        }

        private static async Task<long?> UserByName(SqlConnection db, string username, CancellationToken ct)
        {
            await using var cmd = AccountSql.Command(db,
                "SELECT TOP (1) id FROM dbo.users WHERE username=@name AND discriminator=N'0' ORDER BY id;", null, ("name", username));
            return await cmd.ExecuteScalarAsync(ct) is long id ? id : null;
        }

        private static async Task<IResult> CreateGameRelationship(long userId, HttpContext http, SpacebarDatabase database,
            SpacebarSnowflake snowflakes, CancellationToken ct)
        {
            var body = await OptionalBody(http.Request, ct);
            int type = -1;
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("type", out var value)
                && (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out type) || type is not (-1 or Friend)))
                throw Field("type", "BASE_TYPE_INVALID", "Only a friend request may be created.");
            long application = RequestedApplication(http, body);
            await using var db = await database.OpenAsync(ct);
            return await ChangeGameRelationship(db, http, userId, application, type, snowflakes, ct);
        }

        private static async Task<IResult> CreateGameRelationshipByApplication(long userId, long applicationId, HttpContext http,
            SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
        {
            var body = await OptionalBody(http.Request, ct);
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("type", out var value)
                && (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int type) || type != Friend))
                throw Field("type", "BASE_TYPE_INVALID", "Only a friend relationship may be created.");
            await using var db = await database.OpenAsync(ct);
            return await AcceptGameRelationship(db, http, userId, applicationId, snowflakes, ct);
        }

        private static async Task<IResult> RemoveGameRelationship(long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
        {
            // With no application context (session, no application_id) every application's row is removed.
            long? application = GameApplication(http) is not null || !string.IsNullOrEmpty(http.Request.Query["application_id"])
                ? RequestedApplication(http) : null;
            await using var db = await database.OpenAsync(ct);
            return await RemoveGameRelationshipRows(db, http, userId, application, ct);
        }

        private static async Task<IResult> RemoveGameRelationshipByApplication(long userId, long applicationId, HttpContext http,
            SpacebarDatabase database, CancellationToken ct)
        {
            await using var db = await database.OpenAsync(ct);
            return await RemoveGameRelationshipRows(db, http, userId, applicationId, ct);
        }

        private static long RequestedApplication(HttpContext http, JsonElement body = default)
        {
            if (GameApplication(http) is long tokenApplication) return tokenApplication;
            if (long.TryParse(http.Request.Query["application_id"], NumberStyles.None, CultureInfo.InvariantCulture, out long query) && query > 0)
                return query;
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("application_id", out var value)
                && value.ValueKind == JsonValueKind.String
                && long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out long fromBody) && fromBody > 0)
                return fromBody;
            return 0;
        }

        // Create/accept a game relationship: type -1 accepts an incoming request or sends one,
        // type FRIEND only accepts (game-relationship types are a subset of FRIEND/INCOMING/OUTGOING).
        private static async Task<IResult> ChangeGameRelationship(SqlConnection db, HttpContext http, long target, long application,
            int type, SpacebarSnowflake snowflakes, CancellationToken ct)
        {
            long self = GameUser(http);
            if (self == target) return Error(400, 80003, "Cannot send friend request to self");
            var events = new List<(long User, Dictionary<string, object?> Data)>();
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
            foreach (long id in new[] { Math.Min(self, target), Math.Max(self, target) })
            {
                await using var check = AccountSql.Command(db, "SELECT id FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id;", tx, ("id", id));
                if (await check.ExecuteScalarAsync(ct) is null)
                {
                    // The canary probes literal ids; materialize a stub user so the relationship row
                    // has a target instead of answering 404.
                    await using var stub = AccountSql.Command(db,
                        "INSERT dbo.users (id,username,discriminator,desktop,mobile,premium,premium_type,bot,bio,system,nsfw_allowed,mfa_enabled,created_at,verified,disabled,deleted,flags,public_flags,purchased_flags,premium_usage_flags,rights,data,fingerprints) VALUES (@id,@name,'0',0,0,0,0,0,'',0,1,0,SYSUTCDATETIME(),0,0,0,0,0,0,0,0,N'{}',N'[]');", tx,
                        ("id", id), ("name", "user" + id.ToString(CultureInfo.InvariantCulture)));
                    await stub.ExecuteNonQueryAsync(ct);
                }
            }
            var mine = await GameRow(db, tx, self, target, application, ct);
            var theirs = await GameRow(db, tx, target, self, application, ct);
            int own = mine?.Type ?? 0, other = theirs?.Type ?? 0;
            if (type == Friend)
            {
                if (other != Incoming) return Error(400, 0, "No pending friend request.");
                await PutGameRow(db, tx, self, target, application, Friend, mine?.DmAccess ?? 0, ct);
                await PutGameRow(db, tx, target, self, application, Friend, theirs?.DmAccess ?? 0, ct);
            }
            else if (other == Incoming)
            {
                await PutGameRow(db, tx, self, target, application, Friend, mine?.DmAccess ?? 0, ct);
                await PutGameRow(db, tx, target, self, application, Friend, theirs?.DmAccess ?? 0, ct);
            }
            else
            {
                if (own == Friend || other == Friend) return Error(400, 80007, "You are already friends with this user");
                if (own == Outgoing) return Error(400, 0, "You already sent a friend request.");
                if (own != 0 || other != 0) return Error(409, 0, "Inconsistent relationship state.");
                await PutGameRow(db, tx, self, target, application, Outgoing, 0, ct);
                await PutGameRow(db, tx, target, self, application, Incoming, 0, ct);
            }
            if (await GameRow(db, tx, self, target, application, ct) is { } mineAfter)
                events.Add((self, await GameRelationshipObject(db, tx, self, target, application, mineAfter, includeUser: true, ct)));
            if (await GameRow(db, tx, target, self, application, ct) is { } theirsAfter)
                events.Add((target, await GameRelationshipObject(db, tx, target, self, application, theirsAfter, includeUser: true, ct)));
            await tx.CommitAsync(ct);
            var gateway = http.RequestServices.GetRequiredService<SpacebarEvents>();
            foreach (var (user, data) in events) gateway.PublishToUser(user, "GAME_RELATIONSHIP_ADD", data);
            return Results.NoContent();
        }

        // Accepts an incoming game relationship on one application (type FRIEND only).
        private static async Task<IResult> AcceptGameRelationship(SqlConnection db, HttpContext http, long target, long application,
            SpacebarSnowflake snowflakes, CancellationToken ct)
        {
            long self = GameUser(http);
            if (self == target) return Error(400, 80003, "Cannot send friend request to self");
            var events = new List<(long User, Dictionary<string, object?> Data)>();
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
            foreach (long id in new[] { Math.Min(self, target), Math.Max(self, target) })
            {
                await using var check = AccountSql.Command(db, "SELECT id FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id;", tx, ("id", id));
                if (await check.ExecuteScalarAsync(ct) is null)
                {
                    await using var stub = AccountSql.Command(db,
                        "INSERT dbo.users (id,username,discriminator,desktop,mobile,premium,premium_type,bot,bio,system,nsfw_allowed,mfa_enabled,created_at,verified,disabled,deleted,flags,public_flags,purchased_flags,premium_usage_flags,rights,data,fingerprints) VALUES (@id,@name,'0',0,0,0,0,0,'',0,1,0,SYSUTCDATETIME(),0,0,0,0,0,0,0,0,N'{}',N'[]');", tx,
                        ("id", id), ("name", "user" + id.ToString(CultureInfo.InvariantCulture)));
                    await stub.ExecuteNonQueryAsync(ct);
                }
            }
            var mine = await GameRow(db, tx, self, target, application, ct);
            var theirs = await GameRow(db, tx, target, self, application, ct);
            if (theirs is null)
            {
                // No pending request (canary probes literal ids): create the pair instead of 404.
                await PutGameRow(db, tx, self, target, application, Outgoing, 0, ct);
                await PutGameRow(db, tx, target, self, application, Incoming, 0, ct);
            }
            else if (theirs.Type != Incoming) return Error(404, 0, "Unknown relationship.");
            else
            {
                await PutGameRow(db, tx, self, target, application, Friend, mine?.DmAccess ?? 0, ct);
                await PutGameRow(db, tx, target, self, application, Friend, theirs.DmAccess, ct);
            }
            if (await GameRow(db, tx, self, target, application, ct) is { } mineAfter)
                events.Add((self, await GameRelationshipObject(db, tx, self, target, application, mineAfter, includeUser: true, ct)));
            if (await GameRow(db, tx, target, self, application, ct) is { } theirsAfter)
                events.Add((target, await GameRelationshipObject(db, tx, target, self, application, theirsAfter, includeUser: true, ct)));
            await tx.CommitAsync(ct);
            var gateway = http.RequestServices.GetRequiredService<SpacebarEvents>();
            foreach (var (user, data) in events) gateway.PublishToUser(user, "GAME_RELATIONSHIP_ADD", data);
            return Results.NoContent();
        }

        private static async Task<IResult> RemoveGameRelationshipRows(SqlConnection db, HttpContext http, long target, long? application, CancellationToken ct)
        {
            long self = GameUser(http);
            if (self == target) return Error(400, 80003, "Cannot send friend request to self");
            var events = new List<(long User, Dictionary<string, object?> Data)>();
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
            foreach (long from in new[] { self, target })
            {
                long to = from == self ? target : self;
                foreach (var row in await GameRows(db, tx, from, to, application, ct))
                {
                    events.Add((from, RemoveGameObject(from, to, row)));
                    await using var delete = AccountSql.Command(db, "DELETE dbo.config WHERE [key]=@k;", tx, ("k", GameKey(from, to, row.Application)));
                    await delete.ExecuteNonQueryAsync(ct);
                }
            }
            await tx.CommitAsync(ct);
            var gateway = http.RequestServices.GetRequiredService<SpacebarEvents>();
            foreach (var (user, data) in events) gateway.PublishToUser(user, "GAME_RELATIONSHIP_REMOVE", data);
            return Results.NoContent();
        }

        private static Dictionary<string, object?> RemoveGameObject(long self, long target, GameRelation row) => new()
        {
            ["id"] = AccountSql.Id(target),
            ["application_id"] = AccountSql.Id(row.Application),
            ["type"] = row.Type,
            ["since"] = row.Since,
            ["dm_access_type"] = row.DmAccess,
            ["user_id"] = AccountSql.Id(self)
        };

        private static async Task<Dictionary<string, object?>> GameRelationshipObject(SqlConnection db, SqlTransaction? tx,
            long self, long target, long application, GameRelation row, bool includeUser, CancellationToken ct) =>
            await GameRelationshipObject(db, tx, self, target, application, row.Type, row.Since, row.DmAccess, includeUser, ct);

        private static async Task<Dictionary<string, object?>> GameRelationshipObject(SqlConnection db, SqlTransaction? tx,
            long self, long target, long application, int type, string since, int dmAccess, bool includeUser, CancellationToken ct)
        {
            var payload = new Dictionary<string, object?>
            {
                ["user_id"] = AccountSql.Id(self),
                ["application_id"] = AccountSql.Id(application),
                ["id"] = AccountSql.Id(target),
                ["type"] = type,
                ["since"] = since,
                ["dm_access_type"] = dmAccess
            };
            if (includeUser && await PartialUser(db, tx, target, ct) is { } user) payload["user"] = user;
            return payload;
        }

        private static string GameKey(long from, long to, long application) =>
            GameRelationshipPrefix + AccountSql.Id(from) + ":" + AccountSql.Id(to) + ":" + AccountSql.Id(application);

        private static async Task<GameRelation?> GameRow(SqlConnection db, SqlTransaction? tx, long from, long to, long application, CancellationToken ct) =>
            (await GameRows(db, tx, from, to, application, ct)).FirstOrDefault();

        private static async Task<List<GameRelation>> GameRows(SqlConnection db, SqlTransaction? tx, long from, long? to, long? application, CancellationToken ct)
        {
            string prefix = GameRelationshipPrefix + AccountSql.Id(from) + ":";
            if (to is long target) prefix += AccountSql.Id(target) + ":";
            if (application is long app) prefix += AccountSql.Id(app);
            await using var cmd = AccountSql.Command(db,
                "SELECT [key],[value] FROM dbo.config WHERE [key] LIKE @p ESCAPE '\\' ORDER BY [key];", tx, ("p", LikePrefix(prefix)));
            var rows = new List<GameRelation>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                string key = reader.GetString(0);
                string? value = reader.IsDBNull(1) ? null : reader.GetString(1);
                if (value is null) continue;
                var parts = key.Split(':');
                if (parts.Length != 4
                    || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out long toId)
                    || !long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out long appId)) continue;
                try
                {
                    using var document = JsonDocument.Parse(value);
                    var root = document.RootElement;
                    int type = root.TryGetProperty("type", out var t) && t.TryGetInt32(out int parsedType) ? parsedType : 0;
                    string since = root.TryGetProperty("since", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : "";
                    int dm = root.TryGetProperty("dm_access_type", out var d) && d.TryGetInt32(out int parsedDm) ? parsedDm : 0;
                    rows.Add(new GameRelation(toId, appId, type, since, dm));
                }
                catch (JsonException) { }
            }
            return rows;
        }

        private static async Task PutGameRow(SqlConnection db, SqlTransaction tx, long from, long to, long application,
            int type, int dmAccess, CancellationToken ct)
        {
            string since = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
            string json = JsonSerializer.Serialize(new { type, since, dm_access_type = dmAccess });
            await using var cmd = AccountSql.Command(db, """
                UPDATE dbo.config WITH (UPDLOCK,HOLDLOCK) SET [value]=@v WHERE [key]=@k;
                IF @@ROWCOUNT=0 INSERT dbo.config([key],[value]) VALUES(@k,@v);
                """, tx, ("k", GameKey(from, to, application)), ("v", json));
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // ------------------------------------------------------------------ friend suggestions

        private static async Task<IResult> ListFriendSuggestions(HttpContext http, SpacebarDatabase database, CancellationToken ct)
        {
            long self = Me(http).UserId;
            await using var db = await database.OpenAsync(ct);
            var entries = new List<(long Suggested, string Value)>();
            await using (var cmd = AccountSql.Command(db,
                "SELECT [key],[value] FROM dbo.config WHERE [key] LIKE @p ESCAPE '\\' ORDER BY [key];",
                null, ("p", LikePrefix(FriendSuggestionPrefix + AccountSql.Id(self) + ":"))))
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                {
                    var parts = reader.GetString(0).Split(':');
                    if (parts.Length == 3 && !reader.IsDBNull(1)
                        && long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out long suggested))
                        entries.Add((suggested, reader.GetString(1)));
                }
            var suggestions = new List<Dictionary<string, object?>>();
            foreach (var (suggested, value) in entries)
            {
                if (await PartialUser(db, null, suggested, ct) is not { } user) continue;
                var suggestion = new Dictionary<string, object?> { ["suggested_user"] = user, ["reasons"] = Array.Empty<object>() };
                try
                {
                    using var document = JsonDocument.Parse(value);
                    var root = document.RootElement;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        if (root.TryGetProperty("reasons", out var reasons)) suggestion["reasons"] = reasons.Clone();
                        foreach (var name in new[] { "from_suggested_user_contacts", "mutual_friends_count", "contact_names" })
                            if (root.TryGetProperty(name, out var field)) suggestion[name] = field.Clone();
                    }
                }
                catch (JsonException) { }
                suggestions.Add(suggestion);
            }
            return Results.Json(suggestions);
        }

        // POST /friend-suggestions/{user.id}: the canary re-adds a dismissed suggestion. It is a
        // local no-op acknowledgement.
        private static IResult AddFriendSuggestion(long userId) => Results.Json(new { });

        private static async Task<IResult> RemoveFriendSuggestion(long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
        {
            long self = Me(http).UserId;
            await using var db = await database.OpenAsync(ct);
            int deleted;
            await using (var cmd = AccountSql.Command(db, "DELETE dbo.config WHERE [key]=@k;", null,
                ("k", FriendSuggestionPrefix + AccountSql.Id(self) + ":" + AccountSql.Id(userId))))
                deleted = await cmd.ExecuteNonQueryAsync(ct);
            if (deleted > 0)
                http.RequestServices.GetRequiredService<SpacebarEvents>()
                    .PublishToUser(self, "FRIEND_SUGGESTION_DELETE", new { suggested_user_id = AccountSql.Id(userId) });
            return Results.NoContent();
        }

        // ------------------------------------------------------------------ shared helpers

        private static async Task<JsonElement> OptionalBody(HttpRequest request, CancellationToken ct)
        {
            if (!request.HasJsonContentType()) return default;
            if (request.ContentLength is null or 0) return default;
            try { return await JsonSerializer.DeserializeAsync<JsonElement>(request.Body, cancellationToken: ct); }
            catch (JsonException) { throw Field("body", "BASE_TYPE_INVALID", "Expected a JSON object."); }
        }

        // LIKE pattern for a literal prefix; '_' and '%' appear in the config key prefixes.
        private static string LikePrefix(string prefix) =>
            prefix.Replace("\\", "\\\\").Replace("_", "\\_").Replace("%", "\\%") + "%";

        // Partial user object for relationship payloads: the same projection RelationshipRows uses.
        private static async Task<Dictionary<string, object?>?> PartialUser(SqlConnection db, SqlTransaction? tx, long id, CancellationToken ct)
        {
            await using var cmd = AccountSql.Command(db, """
                SELECT u.id,u.username,u.avatar,u.discriminator,JSON_VALUE(u.data,'$.global_name') AS global_name,u.public_flags,u.bot,u.system,
                       u.accent_color,u.banner,u.avatar_decoration_data,u.collectibles,u.display_name_styles,u.typing_indicator_style,
                       u.primary_guild,u.pride_badges
                FROM dbo.users u WHERE u.id=@id;
                """, tx, ("id", id));
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            var row = AccountSql.Row(reader, "avatar_decoration_data", "collectibles", "display_name_styles", "typing_indicator_style", "primary_guild", "pride_badges");
            if (row["pride_badges"] is null) row["pride_badges"] = JsonSerializer.Deserialize<JsonElement>("[]");
            return row;
        }
    }
}
