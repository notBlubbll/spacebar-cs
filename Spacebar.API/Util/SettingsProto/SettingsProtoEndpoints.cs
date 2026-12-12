// SPDX-License-Identifier: AGPL-3.0-or-later
// Adapted from spacebarchat/server fb69198a, api/routes/users/@me/settings-proto/{1,2}.ts.
// Discord docs: resources/user-settings-proto (GET/PATCH /users/@me/settings-proto/{user_settings_proto_type}).
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class SettingsProtoEndpoints
{
    private const int MaxBytes = 10 * 1024 * 1024; // upstream BodyParser limit
    private const int MaxSettingsChars = 5_242_880; // documented settings max length
    private const string ProtoContentType = "application/x-protobuf";

    /// <summary>Encode the existing user_settings column for READY. Identify omits both fields for SQL NULL.</summary>
    public static (string Base64, JsonObject Json) PreloadedFromStorage(string json)
    {
        var value = SettingsMessage.Preloaded.FromStorage(json);
        return (value.Base64, value.Json);
    }

    public static void MapSettingsProto(this WebApplication app)
    {
        var group = app.MapGroup("/api/users/@me/settings-proto").AddEndpointFilter(InstanceEndpoints.RequireSession);
        foreach (var schema in new[] { SettingsMessage.Preloaded, SettingsMessage.Frecency })
        foreach (var json in new[] { false, true })
        {
            var route = $"/{schema.Type}" + (json ? "/json" : "");
            // /json always speaks JSON. The bare route keeps the JSON contract for existing
            // clients and serves raw protobuf when the caller explicitly asks for it.
            group.MapGet(route, (HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
                !json && WantsProto(http.Request) ? GetProto(http, database, schema, ct) : Get(http, database, schema, json, ct));
            group.MapPatch(route, (HttpContext http, SpacebarDatabase database, SpacebarEvents events, CancellationToken ct) =>
                !json && IsProto(http.Request) ? PatchProto(http, database, events, schema, ct) : Patch(http, database, events, schema, json, ct));
        }
        // Type 3 is TEST_SETTINGS, whose payload the docs leave unknown. Discord answers it
        // with an empty document and never stores it (discord-oss .../settings-proto/3.ts).
        group.MapGet("/3", () => Results.Ok(new { settings = "" }));
        group.MapPatch("/3", () => Results.Ok(new { settings = "", out_of_date = false }));
    }

    private static async Task<IResult> Get(HttpContext http, SpacebarDatabase database, SettingsMessage schema, bool json, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        await using var db = await database.OpenAsync(ct);
        var current = await Read(db, null, ClientCompatibility.UserId(http), schema, ct);
        return json ? Results.Ok(new { settings = current.Json }) : Results.Ok(new { settings = current.Base64 });
    }

    private static async Task<SettingsMessage.Value> Read(SqlConnection db, SqlTransaction? tx, long owner, SettingsMessage schema, CancellationToken ct)
    {
        // The only interpolated identifiers are the two fixed schema columns. A serializable
        // update lock also protects an absent PK on first write, across all server instances.
        var hint = tx is null ? "" : " WITH (UPDLOCK, HOLDLOCK)";
        await using var select = AccountSql.Command(db, $"SELECT {schema.Column} FROM dbo.user_settings_protos{hint} WHERE user_id=@u", tx, ("u", owner));
        return schema.FromStorage(await select.ExecuteScalarAsync(ct) as string);
    }

    // Raw wire form, mirroring dbo.user_settings_protos for /users/@me/settings-proto/{1,2}
    // when the caller sends or accepts application/x-protobuf. The message definitions are
    // discord-protos discord_users/v1/PreloadedUserSettings.proto (1) and
    // FrecencyUserSettings.proto (2); see 0084_user_settings_proto.sql for the pin.
    private static bool WantsProto(HttpRequest request) =>
        request.Headers.Accept.Any(value => value?.Contains(ProtoContentType, StringComparison.OrdinalIgnoreCase) == true);

    private static bool IsProto(HttpRequest request) =>
        request.ContentType?.StartsWith(ProtoContentType, StringComparison.OrdinalIgnoreCase) == true;

    private static async Task<IResult> GetProto(HttpContext http, SpacebarDatabase database, SettingsMessage schema, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        await using var db = await database.OpenAsync(ct);
        var owner = ClientCompatibility.UserId(http);
        var stored = await ReadProto(db, null, owner, schema, ct);
        if (stored is not null) return Results.Bytes(stored, ProtoContentType);
        // No raw row yet: expose the JSON document as wire bytes without creating a row.
        var current = await Read(db, null, owner, schema, ct);
        return Results.Bytes(current.Message.ToByteArray(), ProtoContentType);
    }

    private static async Task<byte[]?> ReadProto(SqlConnection db, SqlTransaction? tx, long owner, SettingsMessage schema, CancellationToken ct)
    {
        // Same serializable update lock as Read, so a first raw write cannot race another instance.
        var hint = tx is null ? "" : " WITH (UPDLOCK, HOLDLOCK)";
        await using var select = AccountSql.Command(db, $"SELECT data FROM dbo.user_settings_proto{hint} WHERE user_id=@u AND version=@v", tx, ("u", owner), ("v", schema.Type));
        return await select.ExecuteScalarAsync(ct) as byte[];
    }

    private static async Task WriteProto(SqlConnection db, SqlTransaction tx, long owner, SettingsMessage schema, byte[] data, CancellationToken ct)
    {
        await using var write = AccountSql.Command(db, """
            UPDATE dbo.user_settings_proto SET data=@data WHERE user_id=@u AND version=@v;
            IF @@ROWCOUNT=0 INSERT dbo.user_settings_proto (user_id,version,data) VALUES (@u,@v,@data);
            """, tx, ("u", owner), ("v", schema.Type), ("data", data));
        await write.ExecuteNonQueryAsync(ct);
    }

    private static async Task<IResult> PatchProto(HttpContext http, SpacebarDatabase database, SpacebarEvents events, SettingsMessage schema, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        var request = http.Request;
        var owner = ClientCompatibility.UserId(http);
        byte[] incoming;
        try { incoming = await ReadProtoBody(request, ct); }
        catch (BadHttpRequestException e) { return Results.Json(new { code = e.StatusCode, message = e.Message }, statusCode: e.StatusCode); }
        try { schema.FromWire(incoming); }
        catch (Exception e) when (InvalidInput(e)) { return Invalid(request); }

        await using var db = await database.OpenAsync(ct);
        await using var tx = db.BeginTransaction();
        var current = await Read(db, tx, owner, schema, ct);
        var stored = await ReadProto(db, tx, owner, schema, ct) ?? current.Message.ToByteArray();
        // Protobuf merge semantics: concatenating two serialized messages parses as the
        // second message merged over the first, keeping fields only the first one has.
        var merged = new byte[stored.Length + incoming.Length];
        stored.CopyTo(merged, 0);
        incoming.CopyTo(merged, stored.Length);
        SettingsMessage.Value value;
        string storage;
        try
        {
            value = schema.FromWire(merged);
            storage = schema.ToStorage(value);
        }
        catch (Exception e) when (InvalidInput(e)) { return Invalid(request); }
        if (Encoding.UTF8.GetByteCount(storage) > MaxBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        await WriteProto(db, tx, owner, schema, merged, ct);
        await WriteSettings(db, tx, owner, schema, storage, ct);
        await tx.CommitAsync(ct);
        var binary = Convert.ToBase64String(merged);
        events.PublishToUser(owner, "USER_SETTINGS_PROTO_UPDATE", new
        {
            settings = new { proto = binary, type = schema.Type },
            json_settings = new { proto = value.Json, type = schema.Column },
            partial = false
        });
        return Results.Bytes(merged, ProtoContentType);
    }

    private static async Task<byte[]> ReadProtoBody(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > MaxBytes) throw new BadHttpRequestException("Request body too large", 413);
        var feature = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false } && (feature.MaxRequestBodySize is null || feature.MaxRequestBodySize > MaxBytes)) feature.MaxRequestBodySize = MaxBytes;
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = await request.Body.ReadAsync(buffer, ct)) != 0)
        {
            if (bytes.Length + count > MaxBytes) throw new BadHttpRequestException("Request body too large", 413);
            bytes.Write(buffer, 0, count);
        }
        return bytes.ToArray();
    }

    // Upstream getOrDefault initializes BOTH columns on first save. Initialize an existing
    // SQL NULL too, but never round-trip/rewrite the other settings document.
    private static async Task WriteSettings(SqlConnection db, SqlTransaction tx, long owner, SettingsMessage schema, string stored, CancellationToken ct)
    {
        var preloaded = schema.Type == 1 ? stored : SettingsMessage.DefaultJson;
        var frecency = schema.Type == 2 ? stored : SettingsMessage.DefaultFrecencyStorage;
        await using var write = AccountSql.Command(db, """
            UPDATE dbo.user_settings_protos SET
                user_settings=CASE WHEN @type=1 THEN @preloaded ELSE COALESCE(user_settings,@preloaded) END,
                frecency_settings=CASE WHEN @type=2 THEN @frecency ELSE COALESCE(frecency_settings,@frecency) END
            WHERE user_id=@u;
            IF @@ROWCOUNT=0 INSERT dbo.user_settings_protos (user_id,user_settings,frecency_settings) VALUES (@u,@preloaded,@frecency);
            """, tx, ("u", owner), ("type", schema.Type), ("preloaded", preloaded), ("frecency", frecency));
        await write.ExecuteNonQueryAsync(ct);
    }

    private static async Task<IResult> Patch(HttpContext http, SpacebarDatabase database, SpacebarEvents events, SettingsMessage schema, bool json, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        var request = http.Request;
        var owner = ClientCompatibility.UserId(http);
        SettingsMessage.Value change;
        double requiredVersion = 0;
        try
        {
            using var body = await ReadBody(request, ct);
            var root = body.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("settings", out var settings)) return Invalid(request);
            if (root.TryGetProperty("required_data_version", out var version) &&
                (version.ValueKind != JsonValueKind.Number || !version.TryGetDouble(out requiredVersion) ||
                 !double.IsFinite(requiredVersion) || requiredVersion != Math.Truncate(requiredVersion))) return Invalid(request);
            if (settings.ValueKind != (json ? JsonValueKind.Object : JsonValueKind.String)) return Invalid(request);
            // The documented max applies to the base64 `settings` string, not the JSON form.
            if (!json && settings.GetString()!.Length > MaxSettingsChars) return Invalid(request);
            change = json ? schema.FromJson(JsonObject.Create(settings)!) : schema.FromBinary(settings.GetString()!);
        }
        catch (BadHttpRequestException e) { return Results.Json(new { code = e.StatusCode, message = e.Message }, statusCode: e.StatusCode); }
        catch (Exception e) when (InvalidInput(e)) { return Invalid(request); }

        await using var db = await database.OpenAsync(ct);
        await using var tx = db.BeginTransaction();
        var current = await Read(db, tx, owner, schema, ct);
        var stale = requiredVersion != 0 && current.Json["versions"] is not null && current.DataVersion > requiredVersion;
        if (!stale)
        {
            try { current = schema.Apply(current, change, request.Query["atomic"].ToString() == "true"); }
            catch (Exception e) when (InvalidInput(e)) { return Invalid(request); }
            var stored = schema.ToStorage(current);
            if (Encoding.UTF8.GetByteCount(stored) > MaxBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            await WriteSettings(db, tx, owner, schema, stored, ct);
            // Keep the raw wire document in step with the canonical JSON one.
            await WriteProto(db, tx, owner, schema, current.Message.ToByteArray(), ct);
        }
        var binary = current.Base64;
        await tx.CommitAsync(ct);
        if (!stale) events.PublishToUser(owner, "USER_SETTINGS_PROTO_UPDATE", new
        {
            settings = new { proto = binary, type = schema.Type },
            json_settings = new { proto = current.Json, type = schema.Column },
            partial = false
        });
        return json ? Results.Ok(new { settings = current.Json, out_of_date = stale }) : Results.Ok(new { settings = binary, out_of_date = stale });
    }

    private static IResult Invalid(HttpRequest request) => Results.BadRequest(new
    {
        code = 50035, message = "Invalid Form Body", request = SpacebarHttp.RequestLine(request)
    });

    private static bool InvalidInput(Exception e) => e is JsonException or InvalidProtocolBufferException or InvalidJsonException
        or FormatException or InvalidOperationException or ArgumentException or InvalidDataException or OverflowException;

    // The /json contract is intentionally excluded from AJV upstream. It still passes
    // through the common bounded, decompressing JSON body parser before its handler.
    private static async Task<JsonDocument> ReadBody(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentType is not null && !request.HasJsonContentType()) throw new BadHttpRequestException("Expected a JSON body", 415);
        if (request.ContentLength > MaxBytes) throw new BadHttpRequestException("Request body too large", 413);
        var feature = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false } && (feature.MaxRequestBodySize is null || feature.MaxRequestBodySize > MaxBytes)) feature.MaxRequestBodySize = MaxBytes;
        using Stream? decoded = request.Headers.ContentEncoding.ToString().ToLowerInvariant() switch
        {
            "" or "identity" => null,
            "gzip" => new GZipStream(request.Body, CompressionMode.Decompress, true),
            "deflate" => new ZLibStream(request.Body, CompressionMode.Decompress, true),
            "br" => new BrotliStream(request.Body, CompressionMode.Decompress, true),
            _ => throw new BadHttpRequestException("Unsupported content encoding", 415)
        };
        using var bytes = new MemoryStream();
        var stream = decoded ?? request.Body;
        var buffer = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(buffer, ct)) != 0)
        {
            if (bytes.Length + count > MaxBytes) throw new BadHttpRequestException("Request body too large", 413);
            bytes.Write(buffer, 0, count);
        }
        var charset = request.GetTypedHeaders().ContentType?.Charset.Value?.Trim('"').ToLowerInvariant();
        Encoding encoding = charset switch
        {
            null or "utf-8" => new UTF8Encoding(false, true),
            "utf-16" or "utf-16le" => new UnicodeEncoding(false, false, true),
            "utf-16be" => new UnicodeEncoding(true, false, true),
            _ => throw new BadHttpRequestException("Unsupported charset", 415)
        };
        return JsonDocument.Parse(encoding.GetString(bytes.GetBuffer(), 0, (int)bytes.Length).TrimStart('\uFEFF'));
    }
}
