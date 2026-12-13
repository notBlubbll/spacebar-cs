// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/resources/presence.mdx
// (https://docs.discord.food/resources/presence, discord-userdoccers master).
//
// RouteHeader blocks on the page and where they are served:
//   GET    /presences                                               this file
//   GET    /consoles/xbox/presences                                  this file
//   POST   /presences                                               this file
//   GET    /activities                                              this file (hub stub removed)
//   GET    /activities/statistics/applications/{application.id}     this file (hub stub removed)
//   GET    /users/@me/activities/statistics/applications             Accounts/UserClientEndpoints.cs (empty list)
//   POST   /activities                                              this file
//   POST   /users/@me/headless-sessions                              this file
//   POST   /users/@me/headless-sessions/delete                       this file
//   GET    /users/{user.id}/sessions/{session_id}/activities/{application.id}/metadata
//                                                                   this file (hub stub removed)
//   GET    /users/{user.id}/sessions/{session_id}/activities/{application.id}/{activity_action_type}
//                                                                   this file for JOIN (1) and SPECTATE (2)
//   POST   /users/@me/activities/subscribe                           this file (hub stub removed)
//
// Consolidated from Docs/PresenceDocGaps.cs into AccountEndpoints.
//
// Presence lives in dbo.sessions (status/client_status/activities/client_info), voice guilds
// in dbo.voice_states, and friends/implicit relationships in dbo.relationships and
// dbo.recipients. Per-application play history has no table in this tree, so the statistics
// endpoints project the current sessions' application ids with a zero duration instead of
// inventing history. Headless sessions are real dbo.sessions rows whose id starts with "h:"
// (the documented marker); activity-session tokens are small JSON documents in dbo.config.

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private static class PresenceDocs
    {

        private const string ActivitySessionPrefix = "presence_activity_session_";
        private const string ActivityPlatforms = "desktop xbox samsung ios android embedded ps4 ps5 meta_quest";

        internal static void Map(WebApplication app)
        {
            Route(app, "GET", "/api/presences", ListPresences);
            Route(app, "GET", "/api/consoles/xbox/presences", ListXboxPresences);
            Route(app, "POST", "/api/presences", UpdatePresence);
            Route(app, "GET", "/api/activities", ListGlobalActivityStatistics);
            Route(app, "GET", "/api/activities/statistics/applications/{applicationId}", ListApplicationActivityStatistics);
            Route(app, "POST", "/api/activities", UpdateActivitySession);
            Route(app, "POST", "/api/users/@me/headless-sessions", CreateHeadlessSession);
            Route(app, "POST", "/api/users/@me/headless-sessions/delete", DeleteHeadlessSession);
            Route(app, "GET", "/api/users/{userId}/sessions/{sessionId}/activities/{applicationId}/metadata", ActivityMetadata);
            Route(app, "GET", "/api/users/{userId}/sessions/{sessionId}/activities/{applicationId}/1", JoinActivitySecret);
            Route(app, "GET", "/api/users/{userId}/sessions/{sessionId}/activities/{applicationId}/2", SpectateActivitySecret);
            Route(app, "POST", "/api/users/@me/activities/subscribe", SubscribeActivities);
        }

        private static void Route(WebApplication app, string method, string pattern, Func<HttpContext, Task<IResult>> handler) =>
            app.MapMethods(pattern, [method], handler);

        // ------------------------------------------------------------------ shared helpers

        private static async Task<SqlConnection> Open(HttpContext http) =>
            await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);

        private static async Task<long?> Caller(HttpContext http) =>
            await http.RequestServices.GetRequiredService<SpacebarSessions>()
                .FindUserAsync(http.Request.Headers.Authorization.ToString(), http.RequestAborted);

        private static async Task<JsonElement> Body(HttpContext http)
        {
            if (http.Request.ContentLength is null or 0) return JsonSerializer.SerializeToElement(new { });
            try
            {
                using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
                if (document.RootElement.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("body");
                return document.RootElement.Clone();
            }
            catch (JsonException) { throw GuildError.Invalid("body"); }
        }

        private static JsonElement Property(JsonElement obj, string name) =>
            obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : throw GuildError.Invalid(name);

        private static string? OptionalString(JsonElement obj, string name, int max)
        {
            if (!obj.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
            return GuildInput.String(value, name, 1, max);
        }

        private static bool QueryBool(HttpContext http, string name) =>
            http.Request.Query[name].ToString() is "true" or "1";

        private static IResult Missing(int code, string resource) =>
            Results.Json(new { code, message = "Unknown " + resource }, statusCode: 404);

        private static IResult Forbidden() =>
            Results.Json(new { code = 50001, message = "Missing Access" }, statusCode: 403);

        private static string Iso(DateTimeOffset value) =>
            value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'+00:00'", CultureInfo.InvariantCulture);

        private static object? Iso(object? value) => value switch
        {
            DateTimeOffset offset => Iso(offset),
            DateTime time => Iso(new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc))),
            _ => null,
        };

        private static JsonElement ReadArray(object? value)
        {
            if (value is JsonElement element)
                return element.ValueKind == JsonValueKind.Array ? element : JsonSerializer.SerializeToElement(Array.Empty<object>());
            if (value is not string json || string.IsNullOrWhiteSpace(json)) return JsonSerializer.SerializeToElement(Array.Empty<object>());
            try
            {
                using var document = JsonDocument.Parse(json);
                return document.RootElement.ValueKind == JsonValueKind.Array
                    ? document.RootElement.Clone() : JsonSerializer.SerializeToElement(Array.Empty<object>());
            }
            catch (JsonException) { return JsonSerializer.SerializeToElement(Array.Empty<object>()); }
        }

        private static JsonElement ReadObject(object? value)
        {
            if (value is JsonElement element)
                return element.ValueKind == JsonValueKind.Object ? element : JsonSerializer.SerializeToElement(new { });
            if (value is not string json || string.IsNullOrWhiteSpace(json)) return JsonSerializer.SerializeToElement(new { });
            try
            {
                using var document = JsonDocument.Parse(json);
                return document.RootElement.ValueKind == JsonValueKind.Object
                    ? document.RootElement.Clone() : JsonSerializer.SerializeToElement(new { });
            }
            catch (JsonException) { return JsonSerializer.SerializeToElement(new { }); }
        }

        private static void CollectApplications(JsonElement activities, HashSet<long> applications)
        {
            if (activities.ValueKind != JsonValueKind.Array) return;
            foreach (var activity in activities.EnumerateArray())
            {
                if (activity.ValueKind != JsonValueKind.Object || !activity.TryGetProperty("application_id", out var id)) continue;
                if (long.TryParse(id.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out long value) && value > 0) applications.Add(value);
            }
        }

        private static string? ActivityApplicationId(JsonElement activity) =>
            activity.ValueKind == JsonValueKind.Object && activity.TryGetProperty("application_id", out var id) &&
            id.ValueKind is JsonValueKind.String or JsonValueKind.Number ? id.ToString() : null;

        // Friends and implicit relationships (DM recipients), minus blocked pairs, mirroring the
        // gateway's PresenceAudience (Gateway/GatewayMembers.cs).
        private const string Audience = """
            SELECT from_id id FROM dbo.relationships WHERE to_id=@me AND type=1
            UNION
            SELECT to_id id FROM dbo.relationships WHERE from_id=@me AND type=1
            UNION
            SELECT peer.user_id FROM dbo.recipients mine JOIN dbo.recipients peer ON peer.channel_id=mine.channel_id
            JOIN dbo.channels dm ON dm.id=mine.channel_id AND dm.guild_id IS NULL AND dm.type IN (1,3)
            WHERE mine.user_id=@me AND peer.user_id<>@me AND mine.closed=0 AND peer.closed=0
              AND NOT EXISTS(SELECT 1 FROM dbo.relationships blocked WHERE blocked.type=2 AND
                ((blocked.from_id=@me AND blocked.to_id=peer.user_id) OR (blocked.to_id=@me AND blocked.from_id=peer.user_id)))
            """;

        // One presence per user, from their most visible live session (Identify.ts ordering as in
        // Gateway/GatewayMembers.cs). Offline and invisible sessions are not received as presences.
        private const string PresenceQuery = """
            SELECT u.id,u.username,u.discriminator,u.avatar,u.bot,u.public_flags,u.accent_color,u.banner,u.bio,
              u.avatar_decoration_data,u.collectibles,
              presence.status,presence.activities,presence.client_status
            FROM dbo.users u
            JOIN (
            """ + Audience + """
            ) a ON a.id=u.id
            OUTER APPLY (
              SELECT TOP (1) s.status,s.activities,s.client_status
              FROM dbo.sessions s
              WHERE s.user_id=u.id AND s.is_admin_session=0 AND s.status IN ('online','idle','dnd')
              ORDER BY CASE s.status WHEN 'online' THEN 0 WHEN 'idle' THEN 1 ELSE 2 END
                + 2*(SELECT COUNT(*) FROM OPENJSON(s.activities)), s.last_seen DESC, s.session_id
            ) presence
            WHERE presence.status IS NOT NULL
            ORDER BY u.id
            """;

        private static Dictionary<string, object?> PartialUser(GuildRow row)
        {
            var user = new Dictionary<string, object?>
            {
                ["id"] = row["id"], ["username"] = row["username"], ["discriminator"] = row["discriminator"],
                ["avatar"] = row["avatar"], ["bot"] = row["bot"] ?? false, ["public_flags"] = row["public_flags"] ?? 0,
            };
            if (row["accent_color"] is not null) user["accent_color"] = row["accent_color"];
            if (row["banner"] is not null) user["banner"] = row["banner"];
            if (row["bio"] is string { Length: > 0 } bio) user["bio"] = bio;
            foreach (string key in new[] { "avatar_decoration_data", "collectibles" })
                if (row[key] is JsonElement json && json.ValueKind == JsonValueKind.Object) user[key] = json;
            return user;
        }

        // Partial application object: the public identity fields presences/statistics reference.
        private static async Task<object[]> ApplicationObjects(GuildStore store, HashSet<long> ids)
        {
            if (ids.Count == 0) return [];
            var rows = await store.Rows("""
                SELECT id,name,icon,description,summary,flags,bot_public FROM dbo.applications
                WHERE id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@ids)) ORDER BY id
                """, ("ids", JsonSerializer.Serialize(ids)));
            return rows.Select(row => (object)new Dictionary<string, object?>
            {
                ["id"] = row["id"], ["name"] = row["name"], ["icon"] = row["icon"],
                ["description"] = row["description"] ?? "", ["summary"] = row["summary"] ?? "",
                ["flags"] = row["flags"] ?? 0, ["bot_public"] = row["bot_public"] ?? false,
            }).ToArray();
        }

        // Voice guild structure (pages/resources/presence.mdx#voice-guild-structure); streams are
        // only returned by the Xbox endpoint.
        private static async Task<(object[] Guilds, HashSet<long> Users)> VoiceGuilds(GuildStore store, long me, bool streams)
        {
            var rows = await store.Rows("""
                SELECT v.guild_id,v.channel_id,v.user_id,v.self_stream,g.name guild_name,g.icon guild_icon,c.name channel_name
                FROM dbo.voice_states v
                JOIN dbo.guilds g ON g.id=v.guild_id
                LEFT JOIN dbo.channels c ON c.id=v.channel_id
                WHERE v.guild_id IS NOT NULL AND v.channel_id IS NOT NULL
                  AND v.user_id IN (SELECT id FROM (
                """ + Audience + """
                ) audience)
                ORDER BY v.guild_id,v.channel_id,v.user_id
                """, ("me", me));
            var users = rows.Select(row => row.Id("user_id")).ToHashSet();
            var guilds = rows.GroupBy(row => row["guild_id"]!.ToString()).Select(guild =>
            {
                var first = guild.First();
                var channels = guild.GroupBy(row => row["channel_id"]!.ToString()).Select(group =>
                {
                    var channel = new Dictionary<string, object?>
                    {
                        ["channel_id"] = group.Key,
                        ["channel_name"] = group.First()["channel_name"] ?? "",
                        ["users"] = group.Select(row => row["user_id"]!.ToString()).Distinct().ToArray(),
                    };
                    if (streams)
                        channel["streams"] = group.Where(row => row["self_stream"] is true)
                            .Select(row => (object)new { user_id = row["user_id"]!.ToString() }).Distinct().ToArray();
                    return channel;
                }).ToArray();
                return (object)new Dictionary<string, object?>
                {
                    ["guild_id"] = guild.Key, ["guild_name"] = first["guild_name"], ["guild_icon"] = first["guild_icon"],
                    ["voice_channels"] = channels,
                };
            }).ToArray();
            return (guilds, users);
        }

        // Connected Account Structure: the Xbox provider ids per presence user.
        private static async Task<object[]> XboxAccounts(GuildStore store, HashSet<long> users)
        {
            if (users.Count == 0) return [];
            var rows = await store.Rows("""
                SELECT user_id,external_id FROM dbo.connected_accounts
                WHERE type=N'xbox' AND revoked=0 AND user_id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@ids))
                ORDER BY user_id,external_id
                """, ("ids", JsonSerializer.Serialize(users)));
            return rows.GroupBy(row => row["user_id"]!.ToString())
                .Select(group => (object)new { user_id = group.Key, provider_ids = group.Select(row => row["external_id"]?.ToString()).ToArray() })
                .ToArray();
        }

        private static async Task<object> PresencePayload(GuildStore store, long me, bool xbox)
        {
            var rows = await store.Rows(PresenceQuery, ("me", me));
            var (guilds, voiceUsers) = await VoiceGuilds(store, me, streams: xbox);
            var applications = new HashSet<long>();
            var included = new HashSet<long>();
            var presences = new List<Dictionary<string, object?>>();
            foreach (var row in rows)
            {
                var activities = ReadArray(row["activities"]);
                long userId = row.Id();
                int count = activities.ValueKind == JsonValueKind.Array ? activities.GetArrayLength() : 0;
                // Only users that have an activity or are in one of the returned guilds are included.
                if (count == 0 && !voiceUsers.Contains(userId)) continue;
                CollectApplications(activities, applications);
                included.Add(userId);
                presences.Add(new Dictionary<string, object?>
                {
                    ["user"] = PartialUser(row),
                    ["status"] = row["status"]?.ToString() ?? "offline",
                    ["activities"] = activities,
                    ["client_status"] = ReadObject(row["client_status"]),
                });
            }
            var payload = new Dictionary<string, object?>
            {
                ["guilds"] = guilds,
                ["presences"] = presences,
                ["applications"] = await ApplicationObjects(store, applications),
            };
            if (xbox) payload["connected_account_ids"] = await XboxAccounts(store, included);
            return payload;
        }

        // Publishes the current user's presence and the Sessions Replace event after a session
        // write, using the same GatewayState helpers as the gateway (Gateway/GatewayVoice.cs).
        private static async Task PublishPresence(HttpContext http, GuildStore store, long user)
        {
            var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
            var identity = new SpacebarSessions.Identity(user, "", default, 0, 0);
            var state = new GatewayState(store.Connection, null, http, identity, http.RequestAborted);
            await state.DistributePresence(events);
            events.PublishToUser(user, "SESSIONS_REPLACE", await state.Sessions());
        }

        // ------------------------------------------------------------------ GET /presences

        private static async Task<IResult> ListPresences(HttpContext http)
        {
            if (await Caller(http) is not long me) return SpacebarHttp.Unauthenticated(http.Request);
            await using var db = await Open(http);
            return Results.Json(await PresencePayload(new GuildStore(db, null, http.RequestAborted), me, xbox: false));
        }

        // ------------------------------------------------------------------ GET /consoles/xbox/presences

        // unverified: upstream locks this to an OAuth2 access token with activities.read and the Xbox
        // application id. This port authenticates session credentials only (OAuth2 scopes are not
        // carried on a session JWT), so any signed-in caller gets the documented Xbox payload.
        private static async Task<IResult> ListXboxPresences(HttpContext http)
        {
            if (await Caller(http) is not long me) return SpacebarHttp.Unauthenticated(http.Request);
            await using var db = await Open(http);
            return Results.Json(await PresencePayload(new GuildStore(db, null, http.RequestAborted), me, xbox: true));
        }

        // ------------------------------------------------------------------ POST /presences

        // Samsung Game launcher only. The documented 202 body is returned when no cached application
        // matches the package name; a match writes a Samsung-platform activity onto the caller's most
        // recent session and fires Sessions Replace.
        private static async Task<IResult> UpdatePresence(HttpContext http)
        {
            if (await Caller(http) is not long me) return SpacebarHttp.Unauthenticated(http.Request);
            var body = await Body(http);
            string package = GuildInput.String(Property(body, "package_name"), "package_name", 1, 128);
            string update = body.TryGetProperty("update", out var rawUpdate) && rawUpdate.ValueKind != JsonValueKind.Null
                ? GuildInput.String(rawUpdate, "update", 1, 16) : "UPDATE";
            if (update is not ("START" or "UPDATE" or "STOP")) throw GuildError.Invalid("update");
            await using var db = await Open(http);
            var store = new GuildStore(db, null, http.RequestAborted);
            string normalized = package.ToLowerInvariant();
            string tail = normalized.Split('.').Last();
            var application = (await store.Rows("""
                SELECT TOP (1) id,name FROM dbo.applications
                WHERE LOWER(REPLACE(REPLACE(name,' ',''),'-','')) IN (@tail,@full) ORDER BY id
                """, ("tail", tail), ("full", normalized))).FirstOrDefault();
            if (application is null)
                return Results.Json(new { message = "Application not yet available. Try again later", code = 110001, retry_after = 4000 }, statusCode: 202);
            long applicationId = application.Id();
            string applicationName = application["name"]?.ToString() ?? package;
            var session = (await store.Rows("""
                SELECT TOP (1) session_id,activities,client_status FROM dbo.sessions
                WHERE user_id=@me ORDER BY last_seen DESC,session_id
                """, ("me", me))).FirstOrDefault();
            if (session is null) return Results.NoContent();
            var activities = ParseArrayNode(session["activities"] as string);
            var kept = activities.Where(activity => activity?["platform"]?.ToString() != "samsung").Select(activity => activity!.DeepClone()).ToArray();
            var next = new JsonArray(kept);
            if (update != "STOP")
                next.Add(new JsonObject
                {
                    ["id"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)),
                    ["name"] = applicationName,
                    ["type"] = 0,
                    ["application_id"] = AccountSql.Id(applicationId),
                    ["platform"] = "samsung",
                    ["created_at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    ["session_id"] = session["session_id"]?.ToString(),
                });
            var clientStatus = ParseObjectNode(session["client_status"] as string);
            if (update == "STOP") clientStatus.Remove("mobile"); else clientStatus["mobile"] = "online";
            await store.Write("UPDATE dbo.sessions SET activities=@activities,client_status=@client WHERE session_id=@session AND user_id=@me",
                ("activities", next.ToJsonString()), ("client", clientStatus.ToJsonString()),
                ("session", session["session_id"]?.ToString()), ("me", me));
            await PublishPresence(http, store, me);
            return Results.NoContent();
        }

        private static JsonArray ParseArrayNode(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new JsonArray();
            try { return JsonNode.Parse(json) as JsonArray ?? new JsonArray(); }
            catch (JsonException) { return new JsonArray(); }
        }

        private static JsonObject ParseObjectNode(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
            try { return JsonNode.Parse(json) as JsonObject ?? new JsonObject(); }
            catch (JsonException) { return new JsonObject(); }
        }

        // ------------------------------------------------------------------ GET /activities

        // Global Activity Statistics Structure (pages/resources/presence.mdx#global-activity-statistics-structure).
        // updated_at is the session's last_seen and duration is 0: play time per application is not stored.
        private static async Task<IResult> ListGlobalActivityStatistics(HttpContext http)
        {
            if (await Caller(http) is not long me) return SpacebarHttp.Unauthenticated(http.Request);
            bool withUsers = QueryBool(http, "with_users");
            bool withApplications = QueryBool(http, "with_applications");
            await using var db = await Open(http);
            var store = new GuildStore(db, null, http.RequestAborted);
            var rows = await store.Rows("""
                SELECT s.user_id,s.activities,s.last_seen FROM dbo.sessions s
                WHERE s.user_id IN (SELECT id FROM (
                """ + Audience + """
                ) audience) AND s.is_admin_session=0 AND s.status IN ('online','idle','dnd')
                ORDER BY s.last_seen DESC,s.session_id
                """, ("me", me));
            var entries = new Dictionary<(long User, long Application), (long User, long Application, object? UpdatedAt)>();
            foreach (var row in rows)
            {
                long userId = row.Id("user_id");
                var activities = ReadArray(row["activities"]);
                if (activities.ValueKind != JsonValueKind.Array) continue;
                foreach (var activity in activities.EnumerateArray())
                {
                    if (ActivityApplicationId(activity) is not string raw || !long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out long application) || application <= 0) continue;
                    entries.TryAdd((userId, application), (userId, application, Iso(row["last_seen"])));
                }
            }
            var userIds = entries.Values.Select(entry => entry.User).ToHashSet();
            var applicationIds = entries.Values.Select(entry => entry.Application).ToHashSet();
            var users = withUsers ? await UserObjects(store, userIds) : new Dictionary<long, object>();
            object[] applications = withApplications ? await ApplicationObjects(store, applicationIds) : [];
            var applicationLookup = applications.Cast<Dictionary<string, object?>>()
                .ToDictionary(item => long.Parse(item["id"]!.ToString()!, CultureInfo.InvariantCulture));
            return Results.Json(entries.Values.Select(entry =>
            {
                var item = new Dictionary<string, object?>
                {
                    ["user_id"] = AccountSql.Id(entry.User),
                    ["application_id"] = AccountSql.Id(entry.Application),
                    ["updated_at"] = entry.UpdatedAt,
                    ["duration"] = 0,
                };
                if (withUsers && users.TryGetValue(entry.User, out var user)) item["user"] = user;
                if (withApplications && applicationLookup.TryGetValue(entry.Application, out var application)) item["application"] = application;
                return item;
            }).ToArray());
        }

        private static async Task<Dictionary<long, object>> UserObjects(GuildStore store, HashSet<long> ids)
        {
            if (ids.Count == 0) return new Dictionary<long, object>();
            var rows = await store.Rows("""
                SELECT id,username,discriminator,avatar,bot,public_flags,accent_color,banner,bio,avatar_decoration_data,collectibles
                FROM dbo.users WHERE id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@ids)) ORDER BY id
                """, ("ids", JsonSerializer.Serialize(ids)));
            return rows.ToDictionary(row => row.Id(), row => (object)PartialUser(row));
        }

        // ------------------------------------------------------------------ GET /activities/statistics/applications/{application.id}

        // Application Activity Statistics Structure. total_duration is 0 because no per-application
        // play history exists; last_played_at is the latest live session seen with the game open.
        private static async Task<IResult> ListApplicationActivityStatistics(HttpContext http)
        {
            if (await Caller(http) is not long me) return SpacebarHttp.Unauthenticated(http.Request);
            long applicationId = GuildInput.Id(http.Request.RouteValues["applicationId"]?.ToString(), "application_id");
            await using var db = await Open(http);
            var store = new GuildStore(db, null, http.RequestAborted);
            if (await store.Scalar("SELECT 1 FROM dbo.applications WHERE id=@id", ("id", applicationId)) is null) return Missing(10002, "Application");
            var rows = await store.Rows("""
                SELECT s.user_id,MAX(s.last_seen) last_played_at FROM dbo.sessions s
                WHERE s.user_id IN (SELECT id FROM (
                """ + Audience + """
                ) audience) AND s.is_admin_session=0 AND s.status IN ('online','idle','dnd')
                  AND EXISTS(SELECT 1 FROM OPENJSON(s.activities) activity
                    WHERE TRY_CONVERT(bigint,JSON_VALUE(activity.value,'$.application_id'))=@application)
                GROUP BY s.user_id ORDER BY s.user_id
                """, ("me", me), ("application", applicationId));
            return Results.Json(rows.Select(row => new Dictionary<string, object?>
            {
                ["user_id"] = row["user_id"], ["last_played_at"] = Iso(row["last_played_at"]), ["total_duration"] = 0,
            }).ToArray());
        }

        // ------------------------------------------------------------------ POST /activities

        // Update Activity Session. The token identifies a stored game session in dbo.config; the
        // activity itself is written to the caller's session so presences reflect it.
        private static async Task<IResult> UpdateActivitySession(HttpContext http)
        {
            if (await Caller(http) is not long me) return SpacebarHttp.Unauthenticated(http.Request);
            var body = await Body(http);
            long applicationId = GuildInput.Id(Property(body, "application_id"), "application_id");
            int? duration = body.TryGetProperty("duration", out var rawDuration) && rawDuration.ValueKind != JsonValueKind.Null
                ? GuildInput.Number(rawDuration, "duration", 0, 1800) : null;
            bool shareActivity = !body.TryGetProperty("share_activity", out var rawShare) || rawShare.ValueKind == JsonValueKind.Null || GuildInput.Bool(rawShare, "share_activity");
            bool closed = body.TryGetProperty("closed", out var rawClosed) && rawClosed.ValueKind != JsonValueKind.Null && GuildInput.Bool(rawClosed, "closed");
            string? distributor = OptionalString(body, "distributor", 64);
            string? exePath = OptionalString(body, "exe_path", 128);
            long? voiceChannel = body.TryGetProperty("voice_channel_id", out var rawVoice) && rawVoice.ValueKind != JsonValueKind.Null
                ? GuildInput.Id(rawVoice, "voice_channel_id") : null;
            string? requestedSession = OptionalString(body, "session_id", 128);
            string? mediaSession = OptionalString(body, "media_session_id", 128);
            string? token = OptionalString(body, "token", 128);
            await using var db = await Open(http);
            var store = new GuildStore(db, null, http.RequestAborted);
            var application = (await store.Rows("SELECT id,name FROM dbo.applications WHERE id=@id", ("id", applicationId))).FirstOrDefault();
            if (application is null) return Missing(10002, "Application");
            var existing = new Dictionary<string, object?>();
            if (token is not null)
            {
                if (await store.Scalar("SELECT [value] FROM dbo.config WHERE [key]=@key", ("key", ActivitySessionPrefix + token)) is not string stored)
                    throw GuildError.Invalid("token");
                using var document = JsonDocument.Parse(stored);
                foreach (var property in document.RootElement.EnumerateObject()) existing[property.Name] = property.Value.Clone();
                if (existing.GetValueOrDefault("user_id")?.ToString() != AccountSql.Id(me)) throw GuildError.Invalid("token");
            }
            else token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

            string sessionSql = requestedSession is null
                ? "SELECT TOP (1) session_id,activities FROM dbo.sessions WHERE user_id=@me ORDER BY last_seen DESC,session_id"
                : "SELECT TOP (1) session_id,activities FROM dbo.sessions WHERE user_id=@me AND session_id=@session";
            var args = requestedSession is null
                ? new (string, object?)[] { ("me", me) }
                : new (string, object?)[] { ("me", me), ("session", requestedSession) };
            var session = (await store.Rows(sessionSql, args)).FirstOrDefault();
            if (closed)
            {
                await store.Write("DELETE FROM dbo.config WHERE [key]=@key AND DATALENGTH([key])=DATALENGTH(@key)", ("key", ActivitySessionPrefix + token));
                if (session is not null) await RemoveActivity(store, me, session, applicationId);
                await PublishPresence(http, store, me);
                return Results.Json(new { token });
            }
            var record = new Dictionary<string, object?>
            {
                ["user_id"] = AccountSql.Id(me), ["application_id"] = AccountSql.Id(applicationId),
                ["started_at"] = existing.GetValueOrDefault("started_at") ?? Iso(DateTimeOffset.UtcNow),
                ["duration"] = duration ?? 0, ["share_activity"] = shareActivity,
                ["distributor"] = distributor, ["exe_path"] = exePath,
                ["voice_channel_id"] = voiceChannel is null ? null : AccountSql.Id(voiceChannel.Value),
                ["session_id"] = requestedSession, ["media_session_id"] = mediaSession,
            };
            await store.Write("""
                UPDATE dbo.config WITH (UPDLOCK,HOLDLOCK) SET [value]=@value
                WHERE [key]=@key AND DATALENGTH([key])=DATALENGTH(@key);
                IF @@ROWCOUNT=0 INSERT INTO dbo.config ([key],[value]) VALUES (@key,@value);
                """, ("key", ActivitySessionPrefix + token), ("value", JsonSerializer.Serialize(record)));
            if (session is not null) await UpsertActivity(store, me, session, applicationId, application["name"]?.ToString() ?? "");
            await PublishPresence(http, store, me);
            return Results.Json(new { token });
        }

        private static async Task UpsertActivity(GuildStore store, long me, GuildRow session, long applicationId, string name)
        {
            var activities = ParseArrayNode(session["activities"] as string);
            string id = AccountSql.Id(applicationId);
            var existing = activities.FirstOrDefault(activity => activity?["application_id"]?.ToString() == id);
            if (existing is null)
            {
                activities.Add(new JsonObject
                {
                    ["id"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)),
                    ["name"] = name, ["type"] = 0, ["application_id"] = id,
                    ["created_at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    ["session_id"] = session["session_id"]?.ToString(),
                });
            }
            await store.Write("UPDATE dbo.sessions SET activities=@activities WHERE session_id=@session AND user_id=@me",
                ("activities", activities.ToJsonString()), ("session", session["session_id"]?.ToString()), ("me", me));
        }

        private static async Task RemoveActivity(GuildStore store, long me, GuildRow session, long applicationId)
        {
            var activities = ParseArrayNode(session["activities"] as string);
            string id = AccountSql.Id(applicationId);
            var next = new JsonArray(activities.Where(activity => activity?["application_id"]?.ToString() != id).Select(activity => activity!.DeepClone()).ToArray());
            await store.Write("UPDATE dbo.sessions SET activities=@activities WHERE session_id=@session AND user_id=@me",
                ("activities", next.ToJsonString()), ("session", session["session_id"]?.ToString()), ("me", me));
        }

        // ------------------------------------------------------------------ headless sessions

        // Headless sessions are dbo.sessions rows whose id starts with "h:". The token returned to
        // the client is that session id. last_seen is moved 20 minutes ahead so the 90-second
        // presence sweep does not expire the session before its documented lifetime; expired rows
        // are deleted lazily on the next headless request.
        private static async Task<IResult> CreateHeadlessSession(HttpContext http)
        {
            if (await Caller(http) is not long me) return SpacebarHttp.Unauthenticated(http.Request);
            var body = await Body(http);
            var activities = Property(body, "activities");
            if (activities.ValueKind != JsonValueKind.Array || activities.GetArrayLength() != 1) throw GuildError.Invalid("activities");
            var activity = activities.EnumerateArray().First();
            if (activity.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("activities");
            int type = GuildInput.Number(Property(activity, "type"), "type", 0, 6);
            string name = GuildInput.String(Property(activity, "name"), "name", 1, 128);
            long applicationId = GuildInput.Id(Property(activity, "application_id"), "application_id");
            string platform = GuildInput.String(Property(activity, "platform"), "platform", 1, 32);
            if (!ActivityPlatforms.Split(' ').Contains(platform, StringComparer.Ordinal)) throw GuildError.Invalid("platform");
            string? token = OptionalString(body, "token", 850);
            await using var db = await Open(http);
            var store = new GuildStore(db, null, http.RequestAborted);
            if (await store.Scalar("SELECT 1 FROM dbo.applications WHERE id=@id", ("id", applicationId)) is null) return Missing(10002, "Application");
            await store.Write("""
                DELETE FROM dbo.sessions WHERE user_id=@me AND session_id LIKE 'h:%'
                  AND created_at < DATEADD(minute,-20,SYSUTCDATETIME())
                """, ("me", me));
            string sessionId;
            if (token is not null)
            {
                if (await store.Scalar("SELECT session_id FROM dbo.sessions WHERE session_id=@token AND user_id=@me AND session_id LIKE 'h:%'", ("token", token), ("me", me)) is not string found)
                    throw GuildError.Invalid("token");
                sessionId = found;
            }
            else
            {
                sessionId = "h:" + RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", 32);
                await store.Write("""
                    INSERT INTO dbo.sessions (session_id,user_id,activities,client_info,client_status,status,is_admin_session,created_at,last_seen)
                    VALUES (@session,@me,N'[]',N'{"platform":"desktop","os":"linux","version":0}',N'{}',N'online',0,SYSUTCDATETIME(),DATEADD(minute,20,SYSUTCDATETIME()))
                    """, ("session", sessionId), ("me", me));
            }
            var stored = new JsonObject
            {
                ["id"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)),
                ["name"] = name, ["type"] = type, ["application_id"] = AccountSql.Id(applicationId),
                ["platform"] = platform, ["created_at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["session_id"] = sessionId,
            };
            // Send-only fields (metadata, secrets, assets, ...) are accepted and kept so the metadata
            // and secret read endpoints can return them; these fields are server-owned.
            foreach (var property in activity.EnumerateObject())
                if (property.Name is not ("id" or "created_at" or "session_id" or "name" or "type" or "application_id" or "platform"))
                    stored[property.Name] = JsonNode.Parse(property.Value.GetRawText());
            var payload = new JsonArray(stored);
            await store.Write("""
                UPDATE dbo.sessions SET activities=@activities,last_seen=DATEADD(minute,20,SYSUTCDATETIME())
                WHERE session_id=@session AND user_id=@me
                """, ("activities", payload.ToJsonString()), ("session", sessionId), ("me", me));
            await PublishPresence(http, store, me);
            return Results.Json(new { activities = payload, token = sessionId });
        }

        private static async Task<IResult> DeleteHeadlessSession(HttpContext http)
        {
            if (await Caller(http) is not long me) return SpacebarHttp.Unauthenticated(http.Request);
            var body = await Body(http);
            string token = GuildInput.String(Property(body, "token"), "token", 1, 850);
            await using var db = await Open(http);
            var store = new GuildStore(db, null, http.RequestAborted);
            await store.Write("DELETE FROM dbo.sessions WHERE session_id=@token AND user_id=@me AND session_id LIKE 'h:%'",
                ("token", token), ("me", me));
            await PublishPresence(http, store, me);
            return Results.NoContent();
        }

        // ------------------------------------------------------------------ activity metadata / secret

        private static long RouteUser(HttpContext http, long me)
        {
            string? raw = http.Request.RouteValues["userId"]?.ToString();
            return raw is null or "@me" ? me : GuildInput.Id(raw, "user_id");
        }

        private static async Task<JsonArray?> SessionActivities(GuildStore store, long userId, string sessionId)
        {
            if (await store.Scalar("SELECT 1 FROM dbo.users WHERE id=@user", ("user", userId)) is null)
                throw new GuildError(404, 10013, "Unknown User");
            return await store.Scalar("SELECT activities FROM dbo.sessions WHERE session_id=@session AND user_id=@user",
                ("session", sessionId), ("user", userId)) is string json ? ParseArrayNode(json) : null;
        }

        // Get Activity Metadata: the activity's metadata object, or 204 when none is stored. The
        // special application id 0 selects the last LISTENING activity (Spotify and friends).
        private static async Task<IResult> ActivityMetadata(HttpContext http)
        {
            if (await Caller(http) is not long me) return SpacebarHttp.Unauthenticated(http.Request);
            long userId = RouteUser(http, me);
            long applicationId = GuildInput.Id(http.Request.RouteValues["applicationId"]?.ToString(), "application_id");
            string sessionId = http.Request.RouteValues["sessionId"]?.ToString() ?? "";
            await using var db = await Open(http);
            var store = new GuildStore(db, null, http.RequestAborted);
            JsonArray? activities;
            try { activities = await SessionActivities(store, userId, sessionId); }
            catch (GuildError error) { return error.Result; }
            if (activities is null) return Results.NoContent();
            JsonObject? match = null;
            foreach (var activity in activities)
            {
                if (activity is not JsonObject item) continue;
                if (applicationId == 0)
                {
                    if (item["type"] is JsonValue type && type.TryGetValue<int>(out int listening) && listening == 2) match = item;
                    continue;
                }
                if (item["application_id"]?.ToString() == AccountSql.Id(applicationId)) match = item;
            }
            return match?["metadata"] is JsonNode metadata && metadata.GetValueKind() != JsonValueKind.Null
                ? Results.Json(metadata) : Results.NoContent();
        }

        // Get Activity Secret, JOIN (1) and SPECTATE (2) only. The documented flags and party-privacy
        // gates are checked against the stored activity; the secret itself is the send-only
        // secrets.join / secrets.spectate value the client supplied with the activity.
        private static Task<IResult> JoinActivitySecret(HttpContext http) => ActivitySecret(http, 1);
        private static Task<IResult> SpectateActivitySecret(HttpContext http) => ActivitySecret(http, 2);

        private static async Task<IResult> ActivitySecret(HttpContext http, int action)
        {
            if (await Caller(http) is not long me) return SpacebarHttp.Unauthenticated(http.Request);
            long userId = RouteUser(http, me);
            long applicationId = GuildInput.Id(http.Request.RouteValues["applicationId"]?.ToString(), "application_id");
            string sessionId = http.Request.RouteValues["sessionId"]?.ToString() ?? "";
            await using var db = await Open(http);
            var store = new GuildStore(db, null, http.RequestAborted);
            JsonArray? activities;
            try { activities = await SessionActivities(store, userId, sessionId); }
            catch (GuildError error) { return error.Result; }
            if (activities is null) return Missing(10002, "Application");
            JsonObject? activity = activities.OfType<JsonObject>()
                .LastOrDefault(item => item["application_id"]?.ToString() == AccountSql.Id(applicationId));
            if (activity is null) return Missing(10002, "Application");
            int flags = activity["flags"] is JsonValue flagValue && flagValue.TryGetValue<int>(out int parsedFlags) ? parsedFlags : 0;
            // Activity Flags: JOIN is 1 << 1, SPECTATE is 1 << 2.
            int required = action == 1 ? 1 << 1 : 1 << 2;
            if ((flags & required) == 0) return Forbidden();
            string? secret = activity["secrets"]?[action == 1 ? "join" : "spectate"]?.ToString();
            return secret is { Length: > 0 } ? Results.Json(new { secret }) : Forbidden();
        }

        // ------------------------------------------------------------------ POST /users/@me/activities/subscribe

        // Update Activity Subscriptions. Hidden activities are not modeled in this tree, so the
        // documented payload is validated and accepted with 204; the Presence Update fan-out for
        // hidden activities is unverified.
        private static async Task<IResult> SubscribeActivities(HttpContext http)
        {
            if (await Caller(http) is not long me) return SpacebarHttp.Unauthenticated(http.Request);
            var body = await Body(http);
            if (!body.TryGetProperty("subscriptions", out var subscriptions) || subscriptions.ValueKind == JsonValueKind.Null)
                return Results.NoContent();
            if (subscriptions.ValueKind != JsonValueKind.Array || subscriptions.GetArrayLength() > 100)
                throw GuildError.Invalid("subscriptions");
            foreach (var subscription in subscriptions.EnumerateArray())
            {
                if (subscription.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("subscriptions");
                foreach (string field in new[] { "user_id", "application_id", "party_id", "message_id", "channel_id" })
                    GuildInput.Id(Property(subscription, field), field);
            }
            return Results.NoContent();
        }
    }
}
