// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc parity: https://docs.discord.food/resources/connected-accounts
// Fills the connected-account routes from that page that had no native implementation.
// Consolidated from Docs/ConnectedAccountsDocGaps.cs into UserConnectionEndpoints.
// Already implemented elsewhere (not duplicated here):
//   GET  /connections/{connection.type}/authorize          Integrations/IntegrationEndpoints.cs
//   POST /connections/{connection.type}/callback           Integrations/IntegrationEndpoints.cs
//   POST /users/@me/connections/domain/{connection.id}     Integrations/UserConnectionEndpoints.cs
//   GET  /users/@me/connections                            Integrations/UserConnectionEndpoints.cs
//   GET  /users/@me/connections/{type}/{id}/access-token   Integrations/UserConnectionEndpoints.cs
//   PATCH/DELETE /users/@me/connections/{type}/{id}         Integrations/UserConnectionEndpoints.cs
//   /consoles/**                                          Missing/AgeMissing.cs (local console stubs)
//   POST /users/@me/connections/{type}/{id}/refresh        generic MissingClientRoutes pattern

using System.Text.Json;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Spacebar.Server;

internal static partial class UserConnectionEndpoints
{
    private static class ConnectedAccountsDocs
    {

        // The generic hub already registers the literal @me contact-sync pattern for every method and
        // answers it with an empty array, shadowing the parameter route below for that ID. The hub's
        // Handle registry is the supported way for an area to claim a pattern, so the @me PUT is routed
        // to the same implementation while every other method keeps the existing empty-array shape.
        private const string ContactEntriesPattern = "/api/users/@me/connections/contacts/@me/external-friend-list-entries";

        internal static void Map(WebApplication app)
        {
            var group = app.MapGroup("/api/users/@me/connections").AddEndpointFilter(InstanceEndpoints.RequireSession);
            // Create Contact Sync Connection
            group.MapPut("/contacts/{connection_id}", CreateContactSync);
            // Update External Friend List Entries
            group.MapPut("/contacts/{connection_id}/external-friend-list-entries", UpdateExternalFriendListEntries);
            // Contact Sync Settings
            group.MapGet("/contacts/{connection_id}/external-friend-list-entries/settings", ContactSyncSettings);
            // List User Connection Subreddits
            group.MapGet("/reddit/{connection_id}/subreddits", Subreddits);
            // List User Linked Connections (supportsOAuth2="connections")
            app.MapGet("/api/users/@me/linked-connections", LinkedConnections);
            MissingClientRoutes.Handle(ContactEntriesPattern, http => HttpMethods.IsPut(http.Request.Method)
                ? UpdateExternalFriendListEntriesCore(http, "@me")
                : ListExternalFriendListEntries(http));
        }

        // ------------------------------------------------------------------ contacts

        // PUT /users/@me/connections/contacts/{connection.id}: upserts the contact-sync connection for
        // the caller and publishes USER_CONNECTIONS_UPDATE. Only the local contact-sync link is stored;
        // no address book ever leaves this server.
        private static async Task<IResult> CreateContactSync(string connection_id, HttpContext http, SpacebarDatabase database,
            SpacebarSnowflake snowflakes, SpacebarEvents events, CancellationToken ct)
        {
            var (body, error) = await ReadJson(http.Request, ct);
            if (error is not null) return error;
            if (body.ValueKind != JsonValueKind.Object) return IntegrationEndpoints.FieldError(http.Request, "", "must be object", "type");
            if (!StringField(http.Request, body, "name", 100, out var name)) return name.Error!;
            var friendSync = false;
            if (body.TryGetProperty("friend_sync", out var sync))
            {
                if (sync.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return IntegrationEndpoints.FieldError(http.Request, "friend_sync", "Expected a boolean.", "BASE_TYPE_INVALID");
                friendSync = sync.GetBoolean();
            }

            var owner = ClientCompatibility.UserId(http);
            await using var db = await database.OpenAsync(ct);
            await using var tx = db.BeginTransaction();
            long id;
            if (await FindContactAsync(db, tx, owner, connection_id, ct) is long existing)
            {
                id = existing;
                await using var update = AccountSql.Command(db,
                    "UPDATE dbo.connected_accounts SET name=@name,friend_sync=@sync,revoked=0 WHERE id=@id;",
                    tx, ("name", name.Value!), ("sync", friendSync), ("id", id));
                await update.ExecuteNonQueryAsync(ct);
            }
            else
            {
                id = snowflakes.Next();
                await using var insert = AccountSql.Command(db, """
                    INSERT INTO dbo.connected_accounts
                        (id,user_id,external_id,type,name,friend_sync,revoked,show_activity,verified,visibility,integrations,metadata_visibility,two_way_link)
                    VALUES (@id,@owner,@external,N'contacts',@name,@sync,0,0,1,0,N'[]',0,0);
                    """, tx, ("id", id), ("owner", owner), ("external", connection_id), ("name", name.Value!), ("sync", friendSync));
                await insert.ExecuteNonQueryAsync(ct);
            }
            Dictionary<string, object?> connection;
            await using (var read = AccountSql.Command(db, ConnectionColumns + " WHERE id=@id;", tx, ("id", id)))
            await using (var reader = await read.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct)) return IntegrationEndpoints.Error(http.Request, 404, 404, "ConnectedAccount could not be found");
                connection = AccountSql.Row(reader, "integrations", "metadata");
            }
            await tx.CommitAsync(ct);
            if (connection["metadata"] is null) connection.Remove("metadata");
            events.PublishToUser(owner, "USER_CONNECTIONS_UPDATE", connection);
            return Results.Ok(connection);
        }

        private const string ConnectionColumns = """
            SELECT external_id AS id,type,name,verified,metadata,metadata_visibility,revoked,integrations,
                   friend_sync,show_activity,two_way_link,visibility
            FROM dbo.connected_accounts
            """;

        private static async Task<long?> FindContactAsync(Microsoft.Data.SqlClient.SqlConnection db, Microsoft.Data.SqlClient.SqlTransaction tx,
            long owner, string connectionId, CancellationToken ct)
        {
            await using var find = AccountSql.Command(db, """
                SELECT TOP (1) id FROM dbo.connected_accounts WITH (UPDLOCK,HOLDLOCK)
                WHERE user_id=@owner AND type=N'contacts' AND external_id=@external ORDER BY id;
                """, tx, ("owner", owner), ("external", connectionId));
            return await find.ExecuteScalarAsync(ct) is long id ? id : null;
        }

        // PUT /users/@me/connections/contacts/{connection.id}/external-friend-list-entries: validates the
        // device contact list and stores the suggestion preferences on the connection. This server has no
        // friend-suggestion pipeline, so no FRIEND_SUGGESTION_CREATE events are emitted and the documented
        // response carries an empty suggestion list.
        private static Task<IResult> UpdateExternalFriendListEntries(string connection_id, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
            UpdateExternalFriendListEntriesCore(http, connection_id, ClientCompatibility.UserId(http), database, ct);

        private static async Task<IResult> UpdateExternalFriendListEntriesCore(HttpContext http, string connection_id)
        {
            if (await MissingClientRoutes.User(http) is not long owner) return SpacebarHttp.Unauthenticated(http.Request);
            return await UpdateExternalFriendListEntriesCore(http, connection_id, owner,
                http.RequestServices.GetRequiredService<SpacebarDatabase>(), http.RequestAborted);
        }

        private static async Task<IResult> UpdateExternalFriendListEntriesCore(HttpContext http, string connection_id, long owner,
            SpacebarDatabase database, CancellationToken ct)
        {
            var (body, error) = await ReadJson(http.Request, ct);
            if (error is not null) return error;
            if (body.ValueKind != JsonValueKind.Object) return IntegrationEndpoints.FieldError(http.Request, "", "must be object", "type");

            if (!body.TryGetProperty("friend_list_entries", out var entries))
                entries = JsonSerializer.SerializeToElement(Array.Empty<object>());
            if (entries.ValueKind != JsonValueKind.Array)
                return IntegrationEndpoints.FieldError(http.Request, "friend_list_entries", "Expected an array of friend list entries.", "BASE_TYPE_INVALID");
            if (entries.GetArrayLength() > 10000)
                return IntegrationEndpoints.FieldError(http.Request, "friend_list_entries", "Enter at most 10000 entries.", "BASE_TYPE_BAD_LENGTH");
            foreach (var entry in entries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("friend_id", out var friendId) ||
                    friendId.ValueKind != JsonValueKind.String || !IsE164(friendId.GetString()))
                    return IntegrationEndpoints.FieldError(http.Request, "friend_list_entries",
                        "Each entry must be an object with a friend_id holding an E.164 phone number.", "BASE_TYPE_INVALID");
            }
            if (!BoolField(http.Request, body, "background", required: false, out var background)) return background.Error!;
            if (!BoolField(http.Request, body, "include_mutual_friends_count", required: false, out var mutualCount)) return mutualCount.Error!;
            if (!BoolField(http.Request, body, "add_reverse_friend_suggestions", required: false, out var reverseSuggestions)) return reverseSuggestions.Error!;
            if (!ChoiceField(http.Request, body, "allowed_in_suggestions", out var allowed, required: false)) return allowed.Error!;

            await using var db = await database.OpenAsync(ct);
            await using var tx = db.BeginTransaction();
            long id;
            string? metadataJson;
            await using (var find = AccountSql.Command(db, """
                SELECT TOP (1) id,metadata FROM dbo.connected_accounts WITH (UPDLOCK,ROWLOCK)
                WHERE user_id=@owner AND type=N'contacts' AND external_id=@external ORDER BY id;
                """, tx, ("owner", owner), ("external", connection_id)))
            await using (var reader = await find.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct))
                {
                    // A caller with no contact-sync link yet still gets a local row to sync into.
                    id = 0;
                    metadataJson = null;
                }
                else
                {
                    id = reader.GetInt64(0);
                    metadataJson = reader.IsDBNull(1) ? null : reader.GetString(1);
                }
            }
            if (id == 0)
            {
                await using var insert = AccountSql.Command(db, """
                    INSERT INTO dbo.connected_accounts (id, external_id, user_id, friend_sync, name, revoked, show_activity, type, verified, visibility, integrations, metadata_visibility, two_way_link)
                    OUTPUT INSERTED.id
                    VALUES (@id, @external, @owner, 1, N'Contacts', 0, 1, N'contacts', 1, 1, '[]', 1, 0);
                    """, tx, ("id", http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next()), ("external", connection_id), ("owner", owner));
                id = Convert.ToInt64(await insert.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            }
            var metadata = ParseMetadata(metadataJson);
            metadata["allowed_in_suggestions"] = allowed.Value;
            metadata["include_mutual_friends_count"] = mutualCount.Value;
            metadata["add_reverse_friend_suggestions"] = reverseSuggestions.Value;
            metadata["external_friend_list_entry_count"] = entries.GetArrayLength();
            metadata["external_friend_list_entries"] = JsonNode.Parse(entries.GetRawText());
            metadata["external_friend_list_synced_at"] = DateTimeOffset.UtcNow.ToString("O");
            await using (var update = AccountSql.Command(db, "UPDATE dbo.connected_accounts SET metadata=@metadata WHERE id=@id;",
                tx, ("metadata", metadata.ToJsonString()), ("id", id)))
                await update.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            return Results.Json(Array.Empty<object>());
        }

        // GET /users/@me/connections/contacts/@me/external-friend-list-entries: the stored entries.
        private static async Task<IResult> ListExternalFriendListEntries(HttpContext http)
        {
            long? user = await MissingClientRoutes.User(http);
            if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
            await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
            await using var cmd = AccountSql.Command(db,
                "SELECT TOP 1 metadata FROM dbo.connected_accounts WHERE user_id=@owner AND type=N'contacts' ORDER BY id;",
                null, ("owner", user.Value));
            var raw = await cmd.ExecuteScalarAsync(http.RequestAborted) as string;
            var metadata = ParseMetadata(raw);
            return Results.Json(metadata["external_friend_list_entries"] ?? new JsonArray());
        }

        // GET /users/@me/connections/contacts/{connection.id}/external-friend-list-entries/settings
        private static async Task<IResult> ContactSyncSettings(string connection_id, HttpContext http, SpacebarDatabase database, CancellationToken ct)
        {
            await using var db = await database.OpenAsync(ct);
            await using var find = AccountSql.Command(db, """
                SELECT TOP (1) metadata FROM dbo.connected_accounts
                WHERE user_id=@owner AND type=N'contacts' AND external_id=@external ORDER BY id;
                """, null, ("owner", ClientCompatibility.UserId(http)), ("external", connection_id));
            string? metadataJson;
            await using (var reader = await find.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct)) return IntegrationEndpoints.Error(http.Request, 404, 404, "ConnectedAccount could not be found");
                metadataJson = reader.IsDBNull(0) ? null : reader.GetString(0);
            }
            var allowed = 1;
            if (ParseMetadata(metadataJson)["allowed_in_suggestions"] is JsonValue value && value.TryGetValue<int>(out var stored) && stored is 1 or 2)
                allowed = stored;
            return Results.Json(new { allowed_in_suggestions = allowed });
        }

        // E.164: a leading plus, a non-zero country code and at most 15 digits in total.
        private static bool IsE164(string? phone) =>
            phone is { Length: >= 8 and <= 16 } && phone[0] == '+' && phone[1] is >= '1' and <= '9' &&
            phone.Skip(1).All(c => c is >= '0' and <= '9');

        private static JsonObject ParseMetadata(string? json)
        {
            if (json is null) return new JsonObject();
            try { return JsonNode.Parse(json) as JsonObject ?? new JsonObject(); }
            catch (JsonException) { return new JsonObject(); }
        }

        // ------------------------------------------------------------------ reddit

        // GET /users/@me/connections/reddit/{connection.id}/subreddits: the connected Reddit account's
        // moderated subreddits ({id,subscribers,url}). Without a usable token or an enabled Reddit
        // provider the list is empty; provider failures never surface their bodies.
        private static async Task<IResult> Subreddits(string connection_id, HttpContext http, SpacebarDatabase database,
            IntegrationSettings settings, IHttpClientFactory clients, IConfiguration configuration, TimeProvider clock, CancellationToken ct)
        {
            http.Response.Headers.CacheControl = "no-store";
            var owner = ClientCompatibility.UserId(http);
            await using var db = await database.OpenAsync(ct);
            await using var find = AccountSql.Command(db, """
                SELECT TOP (1) revoked,token_data FROM dbo.connected_accounts
                WHERE user_id=@owner AND type=N'reddit' AND external_id=@external ORDER BY id;
                """, null, ("owner", owner), ("external", connection_id));
            bool revoked; string? tokenData;
            await using (var reader = await find.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct)) return IntegrationEndpoints.Error(http.Request, 400, 10017, "Unknown connection");
                revoked = reader.GetBoolean(0);
                tokenData = reader.IsDBNull(1) ? null : reader.GetString(1);
            }
            if (revoked) return IntegrationEndpoints.Error(http.Request, 400, 40012, "The connection has been revoked");
            var token = UserConnectionEndpoints.AccessTokenOf(tokenData, clock);
            var reddit = (await settings.ConnectionsAsync(ct))["reddit"];
            if (token is null || !reddit.Available) return Results.Json(Array.Empty<object>());

            var baseUrl = (configuration["Spacebar:Connections:reddit:apiBase"] ?? "https://oauth.reddit.com").TrimEnd('/');
            using var client = clients.CreateClient(ProviderHttp.ClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/subreddits/mine/moderator.json?limit=100");
            request.Headers.Authorization = new("Bearer", token);
            JsonElement listing;
            try { listing = await ProviderHttp.ReadAsync(client, request, ct); }
            catch (ProviderResponseException) { return Results.Json(Array.Empty<object>()); }
            var subreddits = new List<object>();
            if (listing.ValueKind == JsonValueKind.Object && listing.TryGetProperty("data", out var data) &&
                data.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
                foreach (var child in children.EnumerateArray())
                {
                    if (child.ValueKind != JsonValueKind.Object || !child.TryGetProperty("data", out var subreddit) ||
                        subreddit.ValueKind != JsonValueKind.Object) continue;
                    subreddits.Add(new
                    {
                        id = subreddit.TryGetProperty("name", out var name) ? name.GetString() : null,
                        subscribers = subreddit.TryGetProperty("subscribers", out var subscribers) && subscribers.TryGetInt64(out var count) ? count : 0,
                        url = subreddit.TryGetProperty("url", out var url) ? url.GetString() : null,
                    });
                }
            return Results.Json(subreddits);
        }

        // ------------------------------------------------------------------ linked connections

        // GET /users/@me/linked-connections: connection objects that are two-way linked with the
        // requesting application. An OAuth2 bearer token must carry the "connections" scope; an
        // ordinary session is accepted for self-hosted clients. The schema stores two-way links as a
        // flag on the connection, not per application, so every two-way linked connection is returned.
        private static async Task<IResult> LinkedConnections(HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, CancellationToken ct)
        {
            http.Response.Headers.CacheControl = "no-store";
            await using var db = await database.OpenAsync(ct);
            long? userId = null;
            var bearer = Bearer(http.Request);
            if (bearer is not null)
            {
                await using var token = AccountSql.Command(db,
                    "SELECT user_id,scopes FROM dbo.oauth2_tokens WHERE access_token_hash=@hash AND expires_at>SYSUTCDATETIME();",
                    null, ("hash", OAuth2Routes.Hash(bearer)));
                await using var reader = await token.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    var scopes = JsonSerializer.Deserialize<string[]>(reader.GetString(1)) ?? [];
                    if (!scopes.Contains("connections", StringComparer.Ordinal)) return SpacebarHttp.Unauthenticated(http.Request);
                    userId = reader.GetInt64(0);
                }
            }
            userId ??= await sessions.FindUserAsync(http.Request.Headers.Authorization.ToString(), ct);
            if (userId is not long owner) return SpacebarHttp.Unauthenticated(http.Request);

            await using var command = AccountSql.Command(db, """
                SELECT external_id AS id,type,name,verified,metadata,metadata_visibility,revoked,integrations,
                       friend_sync,show_activity,two_way_link,visibility
                FROM dbo.connected_accounts WHERE user_id=@owner AND two_way_link=1 ORDER BY id;
                """, null, ("owner", owner));
            await using var rows = await command.ExecuteReaderAsync(ct);
            var connections = new List<Dictionary<string, object?>>();
            while (await rows.ReadAsync(ct))
            {
                var connection = AccountSql.Row(rows, "integrations", "metadata");
                if (connection["metadata"] is null) connection.Remove("metadata");
                connections.Add(connection);
            }
            return Results.Ok(connections);
        }

        private static string? Bearer(HttpRequest request)
        {
            var value = request.Headers.Authorization.ToString();
            return value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && value.Length > 7 ? value[7..] : null;
        }

        // ------------------------------------------------------------------ helpers

        private static async Task<(JsonElement Body, IResult? Error)> ReadJson(HttpRequest request, CancellationToken ct)
        {
            if (!request.HasJsonContentType()) return (default, Results.StatusCode(415));
            if (request.ContentLength is null or 0) return (JsonSerializer.SerializeToElement(new { }), null);
            try { return (await request.ReadFromJsonAsync<JsonElement>(ct), null); }
            catch (JsonException) { return (default, IntegrationEndpoints.Error(request, 400, 50109, "The request body contains invalid JSON.")); }
        }

        private static bool StringField(HttpRequest request, JsonElement body, string name, int maxLength,
            out (string? Value, IResult? Error) result)
        {
            result = (null, null);
            if (!body.TryGetProperty(name, out var property))
            {
                result.Error = IntegrationEndpoints.FieldError(request, name, "This field is required", "BASE_TYPE_REQUIRED");
                return false;
            }
            if (property.ValueKind != JsonValueKind.String)
            {
                result.Error = IntegrationEndpoints.FieldError(request, name, "Expected a string.", "BASE_TYPE_INVALID");
                return false;
            }
            var value = property.GetString();
            if (string.IsNullOrEmpty(value) || value.Length > maxLength)
            {
                result.Error = IntegrationEndpoints.FieldError(request, name, $"Enter 1 to {maxLength} characters.", "BASE_TYPE_BAD_LENGTH");
                return false;
            }
            result = (value, null);
            return true;
        }

        private static bool BoolField(HttpRequest request, JsonElement body, string name, bool required, out (bool Value, IResult? Error) result)
        {
            result = (false, null);
            if (!body.TryGetProperty(name, out var property))
            {
                if (required) result.Error = IntegrationEndpoints.FieldError(request, name, "This field is required", "BASE_TYPE_REQUIRED");
                return !required;
            }
            if (property.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                result.Error = IntegrationEndpoints.FieldError(request, name, "Expected a boolean.", "BASE_TYPE_INVALID");
                return false;
            }
            result = (property.GetBoolean(), null);
            return true;
        }

        private static bool ChoiceField(HttpRequest request, JsonElement body, string name, out (int Value, IResult? Error) result, bool required = true)
        {
            result = (0, null);
            if (!body.TryGetProperty(name, out var property))
            {
                if (!required) { result.Value = 1; return true; }
                result.Error = IntegrationEndpoints.FieldError(request, name, "This field is required", "BASE_TYPE_REQUIRED");
                return false;
            }
            if (property.ValueKind != JsonValueKind.Number || !property.TryGetInt32(out var value) || value is not (1 or 2))
            {
                result.Error = IntegrationEndpoints.FieldError(request, name, "This field must be one of (1, 2)", "BASE_TYPE_CHOICES");
                return false;
            }
            result = (value, null);
            return true;
        }
    }
}
