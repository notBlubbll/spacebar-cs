// SPDX-License-Identifier: AGPL-3.0-or-later
// Gap fill for pages/resources/voice.mdx (https://docs.discord.food/resources/voice),
// the 15 RouteHeader blocks of the voice resource page.
//
// Native server coverage:
//   GET    /voice/regions                              Media/VoiceEndpoint.cs
//   GET    /guilds/{guild.id}/regions                   Media/VoiceEndpoint.cs
//   GET    /guilds/{guild.id}/voice-states/@me          Guilds/GuildSpecRoutes.cs
//   PATCH  /guilds/{guild.id}/voice-states/@me          Guilds/GuildSpecRoutes.cs
//   GET    /guilds/{guild.id}/voice-states/{user.id}    Chat/Calls.cs
//   PATCH  /guilds/{guild.id}/voice-states/{user.id}    Media/StageVoice.cs
//   POST   /channels/{channel.id}/voice-channel-effects Media/VoiceEndpoint.cs
//   GET    /streams/{stream_key}/preview                Media/StreamPreviews.cs
//   POST   /streams/{stream_key}/preview                Media/StreamPreviews.cs
//
// The handlers below replace client-internal stubs that answered the remaining RouteHeaders
// with the wrong shape (Extras/MissingClientRoutes.cs registers /voice/public-keys,
// /voice/{id}/match-public-key and /channels/{id}/custom-call-sounds for every verb;
// ApplicationsMissing.cs answers PATCH /streams/{id}/stream like a GET; StreamPreviews.cs
// hard-codes 204 for /notify) and add the missing POST /streams/{stream_key}/preview/video.
// Overrides are mapped with Order = -1 so the documented route wins without touching the
// shared controllers (concurrent work owns those files).
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Spacebar.Server;

public static class VoiceDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        Override(app, "PUT", "/api/voice/public-keys", UploadPublicKey);
        Override(app, "POST", "/api/voice/{user_id:long}/match-public-key", MatchPublicKey);
        Override(app, "POST", "/api/channels/{channel_id:long}/custom-call-sounds", CustomCallSound);
        Override(app, "PATCH", "/api/streams/{stream_key}/stream", ModifyStream);
        app.MapPost("/api/streams/{stream_key}/preview/video", (Func<HttpContext, Task<IResult>>)UploadVideoPreview);
        Override(app, "POST", "/api/streams/{stream_key}/notify", NotifyStream);
    }

    // Duplicate templates are otherwise an AmbiguousMatchException; the lowest Order wins.
    private static void Override(WebApplication app, string method, string pattern, Func<HttpContext, Task<IResult>> handler) =>
        app.MapMethods(pattern, [method], handler).Add(builder =>
        {
            if (builder is RouteEndpointBuilder endpoint) endpoint.Order = -1;
        });

    // ---- shared plumbing --------------------------------------------------------------------

    private static async Task<long?> Session(HttpContext http) =>
        await http.RequestServices.GetRequiredService<SpacebarSessions>()
            .FindUserAsync(http.Request.Headers.Authorization.ToString(), http.RequestAborted);

    private static async Task<SqlConnection> Open(HttpContext http) =>
        await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);

    private static string Route(HttpContext http, string name) =>
        http.Request.RouteValues[name]?.ToString() ?? "";

    private static SqlCommand Cmd(SqlConnection db, string sql, params (string Name, object? Value)[] args)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private static async Task<string?> ConfigValue(SqlConnection db, string key, CancellationToken ct)
    {
        using var cmd = Cmd(db, "SELECT [value] FROM dbo.config WHERE [key]=@k", ("@k", key));
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    private static async Task WriteConfig(SqlConnection db, string key, string? value, CancellationToken ct)
    {
        using var cmd = value is null
            ? Cmd(db, "DELETE dbo.config WHERE [key]=@k", ("@k", key))
            : Cmd(db, """
                UPDATE dbo.config SET [value]=@v WHERE [key]=@k;
                IF @@ROWCOUNT=0 INSERT dbo.config([key],[value]) VALUES(@k,@v);
                """, ("@k", key), ("@v", value));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<object?> Scalar(SqlConnection db, string sql, CancellationToken ct, params (string Name, object? Value)[] args)
    {
        using var cmd = Cmd(db, sql, args);
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is DBNull ? null : result;
    }

    private static IResult Error(int status, int code, string message) =>
        Results.Json(new { code, message }, statusCode: status);

    private static IResult FieldError(string field, string code, string message) =>
        Results.Json(new
        {
            code = 50035, message = "Invalid Form Body",
            errors = new Dictionary<string, object> { [field] = new { _errors = new[] { new { code, message } } } }
        }, statusCode: 400);

    // Same body contract as the native media handlers: bounded, object-shaped JSON.
    private static async Task<(JsonElement Body, IResult? Error)> Body(HttpContext http, int max = 65536)
    {
        var ct = http.RequestAborted;
        try
        {
            if (http.Request.ContentLength is null or 0 && !http.Request.Headers.ContainsKey("Transfer-Encoding"))
                return (JsonDocument.Parse("{}").RootElement.Clone(), null);
            MediaStore.Limit(http.Request, max);
            using var document = JsonDocument.Parse(await MediaStore.ReadBounded(http.Request.Body, max, ct));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return (default, Error(400, 50035, "Invalid Form Body"));
            return (document.RootElement.Clone(), null);
        }
        catch (JsonException) { return (default, Error(400, 50109, "The request body contains invalid JSON.")); }
        catch (BadHttpRequestException e) { return (default, Error(e.StatusCode, 50035, e.Message)); }
    }

    // ---- PUT /voice/public-keys -------------------------------------------------------------
    // voice.mdx: uploads a persistent public key used for voice encryption (DAVE persistent
    // signature keypairs); 204 on success. There is no dedicated table, so the key material is
    // kept in the generic dbo.config store per user and read back by match-public-key below.
    private static async Task<IResult> UploadPublicKey(HttpContext http)
    {
        long? user = await Session(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var (body, error) = await Body(http);
        if (error is not null) return error;
        if (!body.TryGetProperty("key_version", out var versionElement) || versionElement.ValueKind != JsonValueKind.Number || !versionElement.TryGetInt32(out int keyVersion))
            return FieldError("key_version", "BASE_TYPE_REQUIRED", "This field is required");
        if (!body.TryGetProperty("public_key", out var keyElement) || keyElement.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(keyElement.GetString()))
            return FieldError("public_key", "BASE_TYPE_REQUIRED", "This field is required");
        if (!body.TryGetProperty("signature", out var signatureElement) || signatureElement.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(signatureElement.GetString()))
            return FieldError("signature", "BASE_TYPE_REQUIRED", "This field is required");
        string publicKey = keyElement.GetString()!;
        string signature = signatureElement.GetString()!;
        if (publicKey.Length > 1024) return FieldError("public_key", "BASE_TYPE_MAX_LENGTH", "Must be 1024 or fewer in length.");
        if (signature.Length > 1024) return FieldError("signature", "BASE_TYPE_MAX_LENGTH", "Must be 1024 or fewer in length.");

        var ct = http.RequestAborted;
        await using var db = await Open(http);
        string configKey = PublicKeyConfig(user.Value);
        var keys = ParseKeys(await ConfigValue(db, configKey, ct));
        for (int i = keys.Count - 1; i >= 0; i--)
            if (keys[i] is JsonObject existing && existing["key_version"] is JsonValue stored && stored.TryGetValue<int>(out var storedVersion) && storedVersion == keyVersion)
                keys.RemoveAt(i);
        keys.Add(new JsonObject
        {
            ["key_version"] = keyVersion, ["public_key"] = publicKey, ["signature"] = signature,
            ["created_at"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
        });
        await WriteConfig(db, configKey, keys.ToJsonString(), ct);
        return Results.NoContent();
    }

    // ---- POST /voice/{user.id}/match-public-key ---------------------------------------------
    // voice.mdx: Response Body is exactly { is_match: boolean } - whether the public key matches
    // one of the user's uploaded persistent public keys. Keys uploaded through the E2EE surface
    // and through PUT /voice/public-keys are both considered.
    private static async Task<IResult> MatchPublicKey(HttpContext http)
    {
        long? user = await Session(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!long.TryParse(Route(http, "user_id"), NumberStyles.None, CultureInfo.InvariantCulture, out long target) || target <= 0)
            return Error(404, 10013, "Unknown User");
        var (body, error) = await Body(http);
        if (error is not null) return error;
        if (!body.TryGetProperty("public_key", out var keyElement) || keyElement.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(keyElement.GetString()))
            return FieldError("public_key", "BASE_TYPE_REQUIRED", "This field is required");
        string publicKey = keyElement.GetString()!;
        int? keyVersion = body.TryGetProperty("key_version", out var versionElement) && versionElement.ValueKind == JsonValueKind.Number && versionElement.TryGetInt32(out int parsedVersion)
            ? parsedVersion : null;

        var ct = http.RequestAborted;
        await using var db = await Open(http);
        if (await Scalar(db, "SELECT 1 FROM dbo.users WHERE id=@u", ct, ("@u", target)) is null)
            return Error(404, 10013, "Unknown User");

        var candidates = new List<(int Version, string Key)>();
        using (var cmd = Cmd(db, """
            SELECT 1,public_key FROM dbo.e2ee_identities WHERE user_id=@u
            UNION ALL
            SELECT 1,signing_key FROM dbo.e2ee_devices WHERE user_id=@u AND status='active'
            """, ("@u", target)))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                if (!reader.IsDBNull(1)) candidates.Add((reader.GetInt32(0), reader.GetString(1)));
        }
        foreach (var entry in ParseKeys(await ConfigValue(db, PublicKeyConfig(target), ct)).OfType<JsonObject>())
        {
            string? stored = entry["public_key"]?.ToString();
            if (string.IsNullOrEmpty(stored)) continue;
            int version = entry["key_version"] is JsonValue value && value.TryGetValue<int>(out var v) ? v : 1;
            candidates.Add((version, stored));
        }
        bool isMatch = candidates.Any(candidate =>
            string.Equals(candidate.Key, publicKey, StringComparison.Ordinal) && (keyVersion is null || candidate.Version == keyVersion));
        return Results.Json(new { is_match = isMatch });
    }

    private static string PublicKeyConfig(long user) => "voice:public-keys:" + user.ToString(CultureInfo.InvariantCulture);

    private static JsonArray ParseKeys(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonArray();
        try { return JsonNode.Parse(json) as JsonArray ?? new JsonArray(); }
        catch (JsonException) { return new JsonArray(); }
    }

    // ---- POST /channels/{channel.id}/custom-call-sounds -------------------------------------
    // voice.mdx: plays the user's configured custom call sound in the voice channel, 204 on
    // success, fires Voice Channel Effect Send. The user must be connected to the channel and
    // must not be server muted, deafened or suppressed. animation_type/animation_id select the
    // animation set (BASIC = 1 supports id 0; PREMIUM = 0 supports 0-20).
    private static async Task<IResult> CustomCallSound(HttpContext http)
    {
        long? user = await Session(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!long.TryParse(Route(http, "channel_id"), NumberStyles.None, CultureInfo.InvariantCulture, out long channel) || channel <= 0)
            return Error(404, 10003, "Unknown Channel");
        var ct = http.RequestAborted;
        await using var db = await Open(http);
        if (await Scalar(db, "SELECT 1 FROM dbo.channels WHERE id=@c", ct, ("@c", channel)) is null)
            return Error(404, 10003, "Unknown Channel");

        long? guild;
        bool muted, deafened, suppressed;
        using (var cmd = Cmd(db, """
            SELECT vs.guild_id,vs.mute,vs.deaf,vs.suppress,ISNULL(m.mute,0),ISNULL(m.deaf,0)
            FROM dbo.voice_states vs LEFT JOIN dbo.members m ON m.guild_id=vs.guild_id AND m.id=vs.user_id
            WHERE vs.user_id=@u AND vs.channel_id=@c
            """, ("@u", user), ("@c", channel)))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return Error(400, 400, "You must be connected to this voice channel");
            guild = reader.IsDBNull(0) ? null : reader.GetInt64(0);
            muted = !reader.IsDBNull(1) && reader.GetBoolean(1) || !reader.IsDBNull(4) && reader.GetBoolean(4);
            deafened = !reader.IsDBNull(2) && reader.GetBoolean(2) || !reader.IsDBNull(5) && reader.GetBoolean(5);
            suppressed = !reader.IsDBNull(3) && reader.GetBoolean(3);
        }
        if (muted || deafened || suppressed) return Error(400, 400, "You cannot send a sound while muted, deafened, or suppressed");

        var (body, error) = await Body(http);
        if (error is not null) return error;
        int animationType = 1, animationId = 0;
        if (body.TryGetProperty("animation_type", out var typeElement) && typeElement.ValueKind != JsonValueKind.Null)
        {
            if (typeElement.ValueKind != JsonValueKind.Number || !typeElement.TryGetInt32(out animationType))
                return FieldError("animation_type", "NUMBER_TYPE_COERCE", "Must be an integer.");
        }
        if (body.TryGetProperty("animation_id", out var idElement) && idElement.ValueKind != JsonValueKind.Null)
        {
            if (idElement.ValueKind != JsonValueKind.Number || !idElement.TryGetInt32(out animationId))
                return FieldError("animation_id", "NUMBER_TYPE_COERCE", "Must be an integer.");
        }

        // The client's join sound lives in PreloadedUserSettings.guilds.<id>.join_sound
        // (Schemas/PreloadedUserSettings.proto). Fall back to a usable soundboard sound when the
        // user has never configured one.
        long? soundId = null;
        double? soundVolume = null;
        if (guild is long guildId)
        {
            string? settings = await Scalar(db, "SELECT user_settings FROM dbo.user_settings_protos WHERE user_id=@u", ct, ("@u", user)) as string;
            if (ConfiguredCallSound(settings, guildId) is long configured)
            {
                using var cmd = Cmd(db, "SELECT volume FROM dbo.soundboard_sounds WHERE id=@id", ("@id", configured));
                if (await cmd.ExecuteScalarAsync(ct) is { } volume)
                {
                    soundId = configured;
                    soundVolume = volume is DBNull ? 1 : Convert.ToDouble(volume, CultureInfo.InvariantCulture);
                }
            }
            if (soundId is null)
            {
                using var cmd = Cmd(db, """
                    SELECT TOP(1) id,volume FROM dbo.soundboard_sounds
                    WHERE available=1 AND (guild_id=@g OR guild_id=0)
                    ORDER BY CASE WHEN user_id=@u THEN 0 WHEN guild_id=@g THEN 1 ELSE 2 END,id
                    """, ("@g", guildId), ("@u", user));
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    soundId = reader.GetInt64(0);
                    soundVolume = reader.IsDBNull(1) ? 1 : reader.GetDouble(1);
                }
            }
        }

        var payload = new Dictionary<string, object?>
        {
            ["channel_id"] = GuildInput.Snow(channel),
            ["guild_id"] = guild is long g ? GuildInput.Snow(g) : null,
            ["user_id"] = GuildInput.Snow(user.Value),
            ["animation_type"] = animationType,
            ["animation_id"] = animationId,
            ["emoji"] = null,
        };
        if (soundId is long sound)
        {
            payload["sound_id"] = GuildInput.Snow(sound);
            payload["sound_volume"] = soundVolume ?? 1;
        }
        var recipients = new HashSet<long> { user.Value };
        using (var cmd = Cmd(db, "SELECT DISTINCT user_id FROM dbo.voice_states WHERE channel_id=@c", ("@c", channel)))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) recipients.Add(reader.GetInt64(0));
        }
        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        foreach (long recipient in recipients) events.PublishToUser(recipient, "VOICE_CHANNEL_EFFECT_SEND", payload);
        return Results.NoContent();
    }

    private static long? ConfiguredCallSound(string? settingsJson, long guild)
    {
        if (string.IsNullOrWhiteSpace(settingsJson)) return null;
        try
        {
            var root = JsonNode.Parse(settingsJson) as JsonObject;
            var guildNode = root?["guilds"]?[guild.ToString(CultureInfo.InvariantCulture)];
            var join = guildNode?["joinSound"] ?? guildNode?["join_sound"];
            var id = join?["soundId"] ?? join?["sound_id"];
            return long.TryParse(id?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return null; }
    }

    // ---- stream key parsing (gateway-events.mdx#stream-key) ---------------------------------
    private sealed record StreamKey(string Type, long? Guild, long Channel, long Owner);
    private sealed record StreamRow(long Id, long Channel, long? Guild);

    private static StreamKey? ParseStreamKey(string text)
    {
        var parts = text.Split(':');
        if (parts.Length == 3 && parts[0] == "call" && Id(parts[1], out long channel) && Id(parts[2], out long owner))
            return new StreamKey("call", null, channel, owner);
        if (parts.Length == 4 && parts[0] == "guild" && Id(parts[1], out long guild) && Id(parts[2], out long guildChannel) && Id(parts[3], out long guildOwner))
            return new StreamKey("guild", guild, guildChannel, guildOwner);
        if (parts.Length == 2 && parts[0] == "test" && Id(parts[1], out long testOwner))
            return new StreamKey("test", null, 0, testOwner);
        return null;
    }

    private static bool Id(string text, out long id) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0 && text[0] != '0';

    private static async Task<StreamRow?> FindStream(SqlConnection db, StreamKey key, CancellationToken ct)
    {
        using var cmd = Cmd(db, """
            SELECT s.id,s.channel_id,c.guild_id FROM dbo.streams s JOIN dbo.channels c ON c.id=s.channel_id
            WHERE s.owner_id=@o AND s.channel_id=@c AND (@g IS NULL OR c.guild_id=@g)
            """, ("@o", key.Owner), ("@c", key.Channel), ("@g", key.Guild));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new StreamRow(reader.GetInt64(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt64(2))
            : null;
    }

    // ---- PATCH /streams/{stream_key}/stream --------------------------------------------------
    // voice.mdx: modifies a stream; the user must own it, region is the optional voice region id,
    // 204 on success and a Stream Update Gateway event. dbo.streams has no region column, so the
    // selection is kept in dbo.config and published in the event payload.
    private static async Task<IResult> ModifyStream(HttpContext http)
    {
        long? user = await Session(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        string text = Route(http, "stream_key");
        var key = ParseStreamKey(text);
        if (key is null) return Error(404, 404, "Unknown stream");
        if (key.Owner != user) return Error(403, 403, "Only the stream owner can modify the stream");
        var ct = http.RequestAborted;
        await using var db = await Open(http);
        var stream = await FindStream(db, key, ct);
        if (stream is null) return Error(404, 404, "Unknown stream");
        var (body, error) = await Body(http);
        if (error is not null) return error;

        string configKey = "stream:region:" + stream.Id.ToString(CultureInfo.InvariantCulture);
        string? selected = await ConfigValue(db, configKey, ct);
        if (body.TryGetProperty("region", out var regionElement))
        {
            if (regionElement.ValueKind == JsonValueKind.Null)
            {
                await WriteConfig(db, configKey, null, ct);
                selected = null;
            }
            else if (regionElement.ValueKind == JsonValueKind.String)
            {
                string region = regionElement.GetString()!;
                if (region.Length > 100) return FieldError("region", "BASE_TYPE_MAX_LENGTH", "Must be 100 or fewer in length.");
                await WriteConfig(db, configKey, JsonSerializer.Serialize(region), ct);
                selected = region;
            }
            else return FieldError("region", "BASE_TYPE_STRING", "Must be a string.");
        }
        string regionName = selected ?? await DefaultRegion(db, ct);

        var viewerIds = new List<long>();
        using (var cmd = Cmd(db, "SELECT DISTINCT user_id FROM dbo.stream_sessions WHERE stream_id=@id ORDER BY user_id", ("@id", stream.Id)))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) viewerIds.Add(reader.GetInt64(0));
        }
        var payload = new Dictionary<string, object?>
        {
            ["stream_key"] = text, ["region"] = regionName,
            ["viewer_ids"] = viewerIds.Select(GuildInput.Snow).ToArray(), ["paused"] = false
        };
        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        foreach (long recipient in viewerIds.Append(user.Value).Distinct())
            events.PublishToUser(recipient, "STREAM_UPDATE", payload);
        return Results.NoContent();
    }

    private static async Task<string> DefaultRegion(SqlConnection db, CancellationToken ct)
    {
        string? raw = await ConfigValue(db, "regions_default", ct);
        if (string.IsNullOrWhiteSpace(raw)) return "spacebar";
        try { return JsonSerializer.Deserialize<string>(raw) ?? "spacebar"; }
        catch (JsonException) { return "spacebar"; }
    }

    // ---- POST /streams/{stream_key}/preview/video --------------------------------------------
    // voice.mdx: uploads a stream preview video (form field file); the user must own the stream;
    // 204 on success. Stored through MediaStore, with the object key kept in dbo.config.
    private static async Task<IResult> UploadVideoPreview(HttpContext http)
    {
        long? user = await Session(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var key = ParseStreamKey(Route(http, "stream_key"));
        if (key is null) return Error(404, 404, "Unknown stream");
        if (key.Owner != user) return Error(403, 403, "Only the stream owner can upload a preview");
        var ct = http.RequestAborted;
        await using var db = await Open(http);
        var stream = await FindStream(db, key, ct);
        if (stream is null) return Error(404, 404, "Unknown stream");

        const int max = 8 * 1024 * 1024;
        string name;
        byte[] bytes;
        try { (name, bytes) = await MediaStore.Multipart(http.Request, max, ct); }
        catch (BadHttpRequestException e) { return Error(e.StatusCode, 50035, e.Message); }
        string extension = Path.GetExtension(name).ToLowerInvariant();
        if (extension is not (".mp4" or ".webm" or ".mov" or ".mkv")) extension = ".mp4";
        string objectKey = "stream-preview-videos/" + stream.Id.ToString(CultureInfo.InvariantCulture) + extension;
        var services = http.RequestServices;
        var store = new MediaStore(services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<IWebHostEnvironment>().ContentRootPath);
        await store.Write(objectKey, bytes, ct);
        await WriteConfig(db, "stream:preview-video:" + stream.Id.ToString(CultureInfo.InvariantCulture), JsonSerializer.Serialize(objectKey), ct);
        return Results.NoContent();
    }

    // ---- POST /streams/{stream_key}/notify ---------------------------------------------------
    // voice.mdx: broadcasts a stream notification to friends in the same guild; the user must
    // own the stream and be streaming in a guild, and the guild must have more than 1 and no more
    // than 50 members. 204 on success. Push fan-out is provider-side, so the documented
    // eligibility contract is enforced here and the route answers 204.
    private static async Task<IResult> NotifyStream(HttpContext http)
    {
        long? user = await Session(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var key = ParseStreamKey(Route(http, "stream_key"));
        if (key is null) return Error(404, 404, "Unknown stream");
        if (key.Owner != user) return Error(403, 403, "Only the stream owner can notify about the stream");
        var ct = http.RequestAborted;
        await using var db = await Open(http);
        var stream = await FindStream(db, key, ct);
        if (stream is null) return Error(404, 404, "Unknown stream");
        if (stream.Guild is not long guild) return Error(400, 400, "Stream notifications require a guild stream");
        int members = Convert.ToInt32(await Scalar(db, "SELECT COUNT(*) FROM dbo.members WHERE guild_id=@g", ct, ("@g", guild)) ?? 0, CultureInfo.InvariantCulture);
        if (members <= 1 || members > 50) return Error(400, 400, "Guild is not eligible for stream notifications");
        return Results.NoContent();
    }
}
