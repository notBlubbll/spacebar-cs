// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc parity: https://docs.discord.food/resources/user-settings
// Fills the routes of pages/resources/user-settings.mdx that had no native implementation:
//   GET/POST /users/@me/notification-settings/snapshots
//   POST     /users/@me/notification-settings/snapshots/{notification_settings_snapshot.id}/restore-guilds
//   DELETE   /users/@me/notification-settings/snapshots/{notification_settings_snapshot.id}
//   PATCH    /users/@me/audio-settings/{audio_context_type}/{user.id}
//   GET/POST /users/@me/video-filters/assets
//   DELETE   /users/@me/video-filters/assets/{video_filter_asset.id}
//   POST     /users/@me/video-filters/assets/{video_filter_asset.id}/last-used
// Already implemented elsewhere (not duplicated here):
//   GET/PATCH /users/@me/settings                    Accounts/UserEndpoints.cs + Accounts/UserSettings.cs
//   GET/POST  /users/@me/consent                     StandingAndAppeals.cs
//   GET/PATCH /users/@me/email-settings              Accounts/EmailPhoneVerification.cs
//   PATCH     /users/@me/notification-settings       Accounts/NotificationPrefs.cs
//   PATCH     /users/@me/guilds/{guild.id}/settings  Guilds/GuildEndpoints.cs (also "@me" private channels)
//   PATCH     /users/@me/guilds/settings             Guilds/GuildClientRemainder.cs
// Snapshot, audio and asset metadata live in the shared dbo.users.account_preferences JSON blob
// (0020_accounts_apps_extra.sql), so no migration is needed; video-filter bytes go through
// MediaStore under video-filter-assets/{user_id}/{asset_id}/{hash}.{ext}.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private static class UserSettingsDocs
    {

        /// <summary>Registered from AccountEndpoints.MapAccounts.</summary>
        internal static void Map(WebApplication app)
        {
            var api = app.MapGroup("/api/users/@me").AddEndpointFilter(InstanceEndpoints.RequireSession);
            // https://docs.discord.food/resources/user-settings#modify-audio-settings
            api.MapPatch("/audio-settings/{context}/{userId:long}", ModifyAudioSettings);

            // The generic hub already registers these patterns for every method and answers them with
            // the empty shapes (Extras/MissingClientRoutes.cs, Missing/UsersMissing.cs). Its Handle
            // registry is the supported way for an area to claim a pattern, so each stub is routed to
            // the real implementation while undocumented methods keep their previous answer.
            MissingClientRoutes.Handle(SnapshotsPattern, Snapshots);
            MissingClientRoutes.Handle(SnapshotPattern, SnapshotById);
            MissingClientRoutes.Handle(RestoreSnapshotPattern, RestoreSnapshot);
            MissingClientRoutes.Handle(AssetsPattern, VideoFilterAssets);
            MissingClientRoutes.Handle(AssetPattern, VideoFilterAssetById);
            MissingClientRoutes.Handle(LastUsedPattern, VideoFilterAssetLastUsed);
        }

        private const string SnapshotsPattern = "/api/users/@me/notification-settings/snapshots";
        private const string SnapshotPattern = "/api/users/@me/notification-settings/snapshots/{id}";
        private const string RestoreSnapshotPattern = "/api/users/@me/notification-settings/snapshots/{id}/restore-guilds";
        private const string AssetsPattern = "/api/users/@me/video-filters/assets";
        private const string AssetPattern = "/api/users/@me/video-filters/assets/{id}";
        private const string LastUsedPattern = "/api/users/@me/video-filters/assets/{id}/last-used";

        // Keys inside dbo.users.account_preferences.
        private const string SnapshotsKey = "notification_settings_snapshots";
        private const string AudioKey = "audio_settings";
        private const string AssetsKey = "video_filter_assets";

        // Documented limits: 5 snapshots or 1 MiB per user; the official client uploads at most 25
        // custom video backgrounds (Gravecord background.rs maxCustomBackgrounds).
        private const int SnapshotLimit = 5;
        private const long SnapshotBytes = 1024 * 1024;
        private const int AssetLimit = 25;

        // ------------------------------------------------------------------ shared

        private static IResult Error(int status, int code, string message) =>
            Results.Json(new { message, code }, statusCode: status);

        // Discord's invalid-form shape: { code: 50035, message, errors: { field: { _errors: [...] } } }.
        private static IResult FieldError(string field, string code, string message)
        {
            object errors = field.Length == 0
                ? new { _errors = new[] { new { code, message } } }
                : new Dictionary<string, object> { [field] = new { _errors = new[] { new { code, message } } } };
            return Results.Json(new { code = 50035, message = "Invalid Form Body", errors }, statusCode: 400);
        }

        private static Task<long?> Caller(HttpContext http) => MissingClientRoutes.User(http);

        // Reads an optional JSON object body. An empty body is allowed and comes back as Undefined.
        private static async Task<(JsonElement Body, IResult? Error)> ReadObject(HttpRequest request, CancellationToken ct)
        {
            using var reader = new StreamReader(request.Body, Encoding.UTF8);
            var text = await reader.ReadToEndAsync(ct);
            if (string.IsNullOrWhiteSpace(text)) return (default, null);
            try
            {
                using var document = JsonDocument.Parse(text);
                return document.RootElement.ValueKind == JsonValueKind.Object
                    ? (document.RootElement.Clone(), null)
                    : (default, Error(400, 50109, "The request body contains invalid JSON."));
            }
            catch (JsonException) { return (default, Error(400, 50109, "The request body contains invalid JSON.")); }
        }

        private static async Task<JsonObject> ReadPreferences(SqlConnection db, SqlTransaction? tx, long userId, CancellationToken ct, bool lockRow = false)
        {
            var hint = lockRow ? " WITH (UPDLOCK,HOLDLOCK)" : "";
            await using var cmd = AccountSql.Command(db, $"SELECT account_preferences FROM dbo.users{hint} WHERE id=@id;", tx, ("id", userId));
            return await cmd.ExecuteScalarAsync(ct) is string stored && JsonNode.Parse(stored) is JsonObject prefs
                ? prefs : new JsonObject();
        }

        private static async Task WritePreferences(SqlConnection db, SqlTransaction tx, long userId, JsonObject prefs, CancellationToken ct)
        {
            await using var cmd = AccountSql.Command(db, "UPDATE dbo.users SET account_preferences=@prefs WHERE id=@id;", tx,
                ("prefs", prefs.ToJsonString()), ("id", userId));
            await cmd.ExecuteNonQueryAsync(ct);
        }

        private static string RecordedAt(DateTimeOffset at) =>
            at.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffffzzz", CultureInfo.InvariantCulture);

        // ------------------------------------------------------------------ notification settings snapshots
        // https://docs.discord.food/resources/user-settings#notification-settings-snapshot-object

        private static JsonArray SnapshotList(JsonObject prefs)
        {
            var list = new JsonArray();
            if (prefs[SnapshotsKey] is JsonArray stored)
                foreach (var entry in stored.OfType<JsonObject>())
                    list.Add(new JsonObject
                    {
                        ["id"] = entry["id"]?.DeepClone(),
                        ["label"] = entry["label"]?.DeepClone(),
                        ["recorded_at"] = entry["recorded_at"]?.DeepClone(),
                        ["length"] = entry["length"]?.DeepClone()
                    });
            return list;
        }

        private static JsonObject? FindSnapshot(JsonObject prefs, string id) =>
            (prefs[SnapshotsKey] as JsonArray)?.OfType<JsonObject>()
                .FirstOrDefault(entry => entry["id"]?.ToString() == id);

        private static async Task<IResult> Snapshots(HttpContext http)
        {
            if (await Caller(http) is not long user) return SpacebarHttp.Unauthenticated(http.Request);
            var method = http.Request.Method;
            if (!HttpMethods.IsGet(method) && !HttpMethods.IsPost(method)) return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
            var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
            var ct = http.RequestAborted;
            await using var db = await database.OpenAsync(ct);
            if (HttpMethods.IsGet(method))
                return Results.Json(SnapshotList(await ReadPreferences(db, null, user, ct)));

            var (body, error) = await ReadObject(http.Request, ct);
            if (error is not null) return error;
            string? label = null;
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("label", out var raw))
            {
                if (raw.ValueKind == JsonValueKind.String)
                {
                    label = raw.GetString();
                    if (label is { Length: > 100 }) return FieldError("label", "BASE_TYPE_MAX_LENGTH", "Must be 100 or fewer in length.");
                }
                else if (raw.ValueKind != JsonValueKind.Null) return FieldError("label", "BASE_TYPE_INVALID", "Expected a string.");
            }
            var snowflakes = http.RequestServices.GetRequiredService<SpacebarSnowflake>();
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
            var prefs = await ReadPreferences(db, tx, user, ct, lockRow: true);
            if (prefs[SnapshotsKey] is not JsonArray snapshots) { snapshots = new JsonArray(); prefs[SnapshotsKey] = snapshots; }
            if (snapshots.Count >= SnapshotLimit) return Error(400, 0, "Maximum number of notification settings snapshots reached.");
            long stored = snapshots.OfType<JsonObject>().Sum(entry => entry["length"]?.GetValue<long>() ?? 0);

            // The snapshot carries the raw per-guild member settings plus the private-channel settings,
            // so restore-guilds can write them back verbatim.
            var data = new JsonObject();
            var guilds = new JsonObject();
            await using (var cmd = AccountSql.Command(db,
                "SELECT guild_id,COALESCE(settings,N'{}') AS settings FROM dbo.members WHERE id=@u ORDER BY guild_id;", tx, ("u", user)))
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                    guilds[AccountSql.Id(reader.GetInt64(0))] = JsonNode.Parse(reader.GetString(1));
            data["guilds"] = guilds;
            if (await ReadPrivateSettings(db, tx, user, ct) is JsonObject privateSettings) data["private"] = privateSettings;
            long length = Encoding.UTF8.GetByteCount(data.ToJsonString());
            if (stored + length > SnapshotBytes) return Error(400, 0, "Notification settings snapshots exceed 1 MiB.");

            snapshots.Add(new JsonObject
            {
                ["id"] = AccountSql.Id(snowflakes.Next()),
                ["label"] = label,
                ["recorded_at"] = RecordedAt(DateTimeOffset.UtcNow),
                ["length"] = length,
                ["data"] = data
            });
            await WritePreferences(db, tx, user, prefs, ct);
            await tx.CommitAsync(ct);
            return Results.Json(SnapshotList(prefs));
        }

        private static async Task<IResult> SnapshotById(HttpContext http)
        {
            if (await Caller(http) is not long user) return SpacebarHttp.Unauthenticated(http.Request);
            var id = http.Request.RouteValues["id"]?.ToString() ?? "";
            if (HttpMethods.IsGet(http.Request.Method))
            {
                var databaseRead = http.RequestServices.GetRequiredService<SpacebarDatabase>();
                await using var readDb = await databaseRead.OpenAsync(http.RequestAborted);
                var current = await ReadPreferences(readDb, null, user, http.RequestAborted);
                var snapshot = FindSnapshot(current, id);
                return snapshot is null ? Error(404, 0, "Unknown Snapshot") : Results.Json(snapshot.DeepClone());
            }
            if (!HttpMethods.IsDelete(http.Request.Method)) return Results.NoContent();
            var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
            var ct = http.RequestAborted;
            await using var db = await database.OpenAsync(ct);
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
            var prefs = await ReadPreferences(db, tx, user, ct, lockRow: true);
            var snapshots = prefs[SnapshotsKey] as JsonArray;
            var index = snapshots is null ? -1 : snapshots.IndexOf(FindSnapshot(prefs, id));
            if (snapshots is null || index < 0) return Error(404, 0, "Unknown Snapshot");
            snapshots.RemoveAt(index);
            await WritePreferences(db, tx, user, prefs, ct);
            await tx.CommitAsync(ct);
            return Results.Json(SnapshotList(prefs));
        }

        private static async Task<JsonObject?> ReadPrivateSettings(SqlConnection db, SqlTransaction? tx, long user, CancellationToken ct)
        {
            await using var cmd = AccountSql.Command(db, "SELECT private_channel_settings FROM dbo.users WHERE id=@u;", tx, ("u", user));
            return await cmd.ExecuteScalarAsync(ct) is string stored && stored.Length > 0
                ? JsonNode.Parse(stored) as JsonObject : null;
        }

        private static async Task<IResult> RestoreSnapshot(HttpContext http)
        {
            if (await Caller(http) is not long user) return SpacebarHttp.Unauthenticated(http.Request);
            if (!HttpMethods.IsPost(http.Request.Method)) return Results.NoContent();
            var id = http.Request.RouteValues["id"]?.ToString() ?? "";
            var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
            var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
            var ct = http.RequestAborted;
            await using var db = await database.OpenAsync(ct);
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
            var prefs = await ReadPreferences(db, tx, user, ct, lockRow: true);
            var snapshot = FindSnapshot(prefs, id);
            if (snapshot?["data"] is not JsonObject data) return Error(404, 0, "Unknown Snapshot");

            var restored = new JsonObject();
            if (data["guilds"] is JsonObject guilds)
                foreach (var (key, value) in guilds)
                {
                    if (!long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var gid) || value is not JsonObject settings) continue;
                    var stored = settings.DeepClone().AsObject();
                    BumpVersion(stored, gid);
                    await using var update = AccountSql.Command(db, "UPDATE dbo.members SET settings=@s WHERE guild_id=@g AND id=@u;", tx,
                        ("s", stored.ToJsonString()), ("g", gid), ("u", user));
                    if (await update.ExecuteNonQueryAsync(ct) == 0) continue;
                    restored[AccountSql.Id(gid)] = GatewayGuildSettings.Entry(stored, gid);
                }
            if (data["private"] is JsonObject privateSettings)
            {
                var stored = privateSettings.DeepClone().AsObject();
                BumpVersion(stored, null);
                await using var update = AccountSql.Command(db, "UPDATE dbo.users SET private_channel_settings=@s WHERE id=@u;", tx,
                    ("s", stored.ToJsonString()), ("u", user));
                await update.ExecuteNonQueryAsync(ct);
                restored["null"] = GatewayGuildSettings.Entry(stored, null);
            }
            await tx.CommitAsync(ct);
            foreach (var (_, entry) in restored)
                if (entry is not null) events.PublishToUser(user, "USER_GUILD_SETTINGS_UPDATE", entry.DeepClone());
            return Results.Json(restored);
        }

        // Member.updateGuildSettings bumps version on every settings write.
        private static void BumpVersion(JsonObject settings, long? guildId)
        {
            settings["version"] = (settings["version"] is JsonValue version && version.TryGetValue<int>(out var current) ? current : 0) + 1;
            settings["guild_id"] = guildId is long id ? AccountSql.Id(id) : null;
        }

        // ------------------------------------------------------------------ audio settings
        // https://docs.discord.food/resources/user-settings#audio-context-object

        private static async Task<IResult> ModifyAudioSettings(string context, long userId, HttpContext http, SpacebarDatabase database, SpacebarEvents events, CancellationToken ct)
        {
            if (context is not ("user" or "stream")) return Error(404, 0, "Unknown Audio Context Type");
            var (body, error) = await ReadObject(http.Request, ct);
            if (error is not null) return error;
            if (body.ValueKind != JsonValueKind.Object) return FieldError("", "BASE_TYPE_REQUIRED", "This field is required");
            bool? muted = null, soundboard = null;
            double? volume = null;
            foreach (var prop in body.EnumerateObject())
                switch (prop.Name)
                {
                    case "muted":
                        if (prop.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return FieldError("muted", "BASE_TYPE_INVALID", "Expected a boolean.");
                        muted = prop.Value.GetBoolean();
                        break;
                    case "volume":
                        if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetDouble(out var value) || value is < 0 or > 200)
                            return FieldError("volume", "BASE_TYPE_INVALID", "Must be between 0 and 200.");
                        volume = value;
                        break;
                    case "soundboard_muted":
                        if (prop.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return FieldError("soundboard_muted", "BASE_TYPE_INVALID", "Expected a boolean.");
                        soundboard = prop.Value.GetBoolean();
                        break;
                    default: return FieldError(prop.Name, "BASE_TYPE_INVALID", "Unknown audio setting.");
                }
            if (muted is null && volume is null && soundboard is null) return FieldError("", "BASE_TYPE_REQUIRED", "This field is required");

            var user = ClientCompatibility.UserId(http);
            await using var db = await database.OpenAsync(ct);
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
            // Plain existence read: the caller's row is the one the write below locks.
            await using (var exists = AccountSql.Command(db, "SELECT 1 FROM dbo.users WHERE id=@id;", tx, ("id", userId)))
                if (await exists.ExecuteScalarAsync(ct) is null) return Error(404, 10013, "Unknown User");
            var prefs = await ReadPreferences(db, tx, user, ct, lockRow: true);
            if (prefs[AudioKey] is not JsonObject audio) { audio = new JsonObject(); prefs[AudioKey] = audio; }
            if (audio[context] is not JsonObject contexts) { contexts = new JsonObject(); audio[context] = contexts; }
            var key = AccountSql.Id(userId);
            if (contexts[key] is not JsonObject entry) { entry = new JsonObject(); contexts[key] = entry; }
            if (muted is not null) entry["muted"] = muted.Value;
            if (volume is not null) entry["volume"] = volume.Value;
            // soundboard_muted is documented as user-only.
            if (soundboard is not null && context == "user") entry["soundboard_muted"] = soundboard.Value;
            await WritePreferences(db, tx, user, prefs, ct);
            await tx.CommitAsync(ct);
            // Audio Settings Update: only the modified context map is sent.
            object payload = context == "user"
                ? (object)new { user = new Dictionary<string, object> { [key] = entry.DeepClone() } }
                : new { stream = new Dictionary<string, object> { [key] = entry.DeepClone() } };
            events.PublishToUser(user, "AUDIO_SETTINGS_UPDATE", payload);
            return Results.NoContent();
        }

        // ------------------------------------------------------------------ video filter assets
        // https://docs.discord.food/resources/user-settings#video-filter-asset-object

        private static JsonObject AssetObject(JsonObject entry)
        {
            var asset = new JsonObject
            {
                ["id"] = entry["id"]?.DeepClone(),
                ["type"] = entry["type"]?.DeepClone(),
                ["user_id"] = entry["user_id"]?.DeepClone(),
                ["asset"] = entry["asset"]?.DeepClone()
            };
            if (entry["last_used"] is JsonNode lastUsed) asset["last_used"] = lastUsed.DeepClone();
            return asset;
        }

        private static JsonArray? AssetList(JsonObject prefs) => prefs[AssetsKey] as JsonArray;

        private static JsonObject? FindAsset(JsonObject prefs, string id) =>
            AssetList(prefs)?.OfType<JsonObject>().FirstOrDefault(entry => entry["id"]?.ToString() == id);

        private static async Task<IResult> VideoFilterAssets(HttpContext http)
        {
            if (await Caller(http) is not long user) return SpacebarHttp.Unauthenticated(http.Request);
            var method = http.Request.Method;
            if (!HttpMethods.IsGet(method) && !HttpMethods.IsPost(method)) return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
            var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
            var ct = http.RequestAborted;
            await using var db = await database.OpenAsync(ct);
            if (HttpMethods.IsGet(method))
            {
                var current = await ReadPreferences(db, null, user, ct);
                return Results.Json(AssetList(current)?.DeepClone() ?? new JsonArray());
            }

            var (body, error) = await ReadObject(http.Request, ct);
            if (error is not null) return error;
            if (body.ValueKind != JsonValueKind.Object) return FieldError("", "BASE_TYPE_REQUIRED", "This field is required");
            if (!body.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.Number || !type.TryGetInt32(out var typeValue))
                return FieldError("type", "BASE_TYPE_REQUIRED", "This field is required");
            if (typeValue != 0) return FieldError("type", "BASE_TYPE_INVALID", "Unknown video filter type.");
            if (!body.TryGetProperty("asset", out var assetValue)) return FieldError("asset", "BASE_TYPE_REQUIRED", "This field is required");
            var decoded = await DecodeAsset(http, assetValue);
            if (decoded is not (string assetName, byte[] bytes)) return FieldError("asset", "IMAGE_INVALID", "Expected a base64-encoded PNG, JPEG, GIF, WebP or MP4 asset.");

            var snowflakes = http.RequestServices.GetRequiredService<SpacebarSnowflake>();
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
            var prefs = await ReadPreferences(db, tx, user, ct, lockRow: true);
            if (prefs[AssetsKey] is not JsonArray assets) { assets = new JsonArray(); prefs[AssetsKey] = assets; }
            if (assets.Count >= AssetLimit) return Error(400, 0, "Maximum number of video filter assets reached.");
            long id = snowflakes.Next();
            var store = Store(http);
            await store.Write($"video-filter-assets/{AccountSql.Id(user)}/{AccountSql.Id(id)}/{assetName}", bytes, ct);
            var entry = new JsonObject
            {
                ["id"] = AccountSql.Id(id),
                ["type"] = typeValue,
                ["user_id"] = AccountSql.Id(user),
                ["asset"] = assetName
            };
            assets.Add(entry);
            await WritePreferences(db, tx, user, prefs, ct);
            await tx.CommitAsync(ct);
            return Results.Json(AssetObject(entry));
        }

        private static async Task<IResult> VideoFilterAssetById(HttpContext http)
        {
            if (await Caller(http) is not long user) return SpacebarHttp.Unauthenticated(http.Request);
            var id = http.Request.RouteValues["id"]?.ToString() ?? "";
            var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
            if (HttpMethods.IsGet(http.Request.Method))
            {
                await using var readDb = await database.OpenAsync(http.RequestAborted);
                var current = await ReadPreferences(readDb, null, user, http.RequestAborted);
                var found = FindAsset(current, id);
                return found is null ? Error(404, 0, "Unknown Video Filter Asset") : Results.Json(AssetObject(found));
            }
            if (!HttpMethods.IsDelete(http.Request.Method)) return Results.NoContent();
            var ct = http.RequestAborted;
            await using var db = await database.OpenAsync(ct);
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
            var prefs = await ReadPreferences(db, tx, user, ct, lockRow: true);
            var assets = AssetList(prefs);
            var entry = FindAsset(prefs, id);
            if (assets is null || entry is null) return Error(404, 0, "Unknown Video Filter Asset");
            assets.Remove(entry);
            await WritePreferences(db, tx, user, prefs, ct);
            await tx.CommitAsync(ct);
            if (entry["asset"]?.ToString() is string name)
                await Store(http).DeleteAsync($"video-filter-assets/{AccountSql.Id(user)}/{id}/{name}", ct);
            return Results.NoContent();
        }

        private static async Task<IResult> VideoFilterAssetLastUsed(HttpContext http)
        {
            if (await Caller(http) is not long user) return SpacebarHttp.Unauthenticated(http.Request);
            if (!HttpMethods.IsPost(http.Request.Method)) return Results.NoContent();
            var id = http.Request.RouteValues["id"]?.ToString() ?? "";
            var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
            var ct = http.RequestAborted;
            await using var db = await database.OpenAsync(ct);
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
            var prefs = await ReadPreferences(db, tx, user, ct, lockRow: true);
            var entry = FindAsset(prefs, id);
            if (entry is null) return Error(404, 0, "Unknown Video Filter Asset");
            entry["last_used"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await WritePreferences(db, tx, user, prefs, ct);
            await tx.CommitAsync(ct);
            return Results.Json(AssetObject(entry));
        }

        // Same data: URI -> CDN object rule as Accounts/ProfileMedia.cs DecodeProfileImage, widened to
        // the video container types the client offers for animated backgrounds (background.rs EXTENSIONS).
        private static async Task<(string Asset, byte[] Bytes)?> DecodeAsset(HttpContext http, JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not string uri) return null;
            var comma = uri.IndexOf(',');
            if (comma is <= 0 or > 64 || !uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || !uri[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) return null;
            int maximum = (await CdnPolicy.Load(http)).Max;
            if (uri.Length - comma - 1 > (maximum + 2L) / 3 * 4) return null;
            byte[] bytes;
            try { bytes = Convert.FromBase64String(uri[(comma + 1)..]); } catch (FormatException) { return null; }
            if (bytes.Length == 0 || bytes.Length > maximum) return null;
            var info = MediaContent.Detect(bytes);
            bool allowed = info.Mime.StartsWith("image/", StringComparison.Ordinal) || info.Mime is "video/mp4" or "video/webm";
            var declared = uri[5..(comma - 7)];
            if (!allowed || !(string.Equals(declared, info.Mime, StringComparison.OrdinalIgnoreCase) || declared == "image/png" && info.Mime == "image/apng")) return null;
            string extension = info.Mime switch
            {
                "image/png" or "image/apng" => "png",
                "image/jpeg" => "jpg",
                "image/gif" => "gif",
                "image/webp" => "webp",
                "image/avif" => "avif",
                "video/mp4" => "mp4",
                "video/webm" => "webm",
                _ => "bin"
            };
            return (Convert.ToHexStringLower(MD5.HashData(bytes)) + "." + extension, bytes);
        }

        private static MediaStore Store(HttpContext http) => new(
            http.RequestServices.GetRequiredService<IConfiguration>(),
            http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath);
    }
}
