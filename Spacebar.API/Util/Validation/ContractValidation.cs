// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar protocol: Copyright (C) Spacebar and Spacebar Contributors.
using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;

namespace Spacebar.Server;

internal sealed class BodyLimitException : Exception;

public static class ContractValidation
{
    private const int MaxBytes = 10 * 1024 * 1024; // src/api/Server.ts: BodyParser({limit: "10mb"})
    private static readonly JsonDocumentOptions ParseOptions = new() { MaxDepth = 64 };

    public static void UseSpacebarValidation(this WebApplication app)
    {
        var routes = new ContractRoutes();
        var schemas = new RequestSchemas(routes.SchemaNames);
        app.Use(async (http, next) =>
        {
            var contract = routes.Match(http);
            var request = http.Request;
            // The native multipart/protobuf readers own those bodies. Never bind or read
            // a body on behalf of an unmatched endpoint, a 405, or a non-contract route.
            if (contract is null)
            {
                await next(http);
                return;
            }
            // Native endpoints may serve an upstream authenticated path without a session
            // (sticker-pack catalogue, detectable-game executables); their anonymous flag
            // is authoritative over the OpenAPI security requirement.
            if (contract.RequiredAuth && http.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() is null)
            {
                var token = request.Headers.Authorization.ToString();
                var identity = string.IsNullOrWhiteSpace(token) ? null : await http.RequestServices.GetRequiredService<SpacebarSessions>()
                    .AuthenticateAsync(token, http.Connection.RemoteIpAddress?.ToString(), SpacebarSessions.RequestFingerprint(http), http.RequestAborted);
                if (identity is null)
                {
                    await SpacebarHttp.Unauthenticated(request).ExecuteAsync(http);
                    return;
                }
                // Accounts uses this same per-request identity slot. Never transfer identities
                // between requests or to a caller presenting another token.
                http.Items[typeof(SpacebarSessions.Identity)] = identity;
            }
            if (contract.Schema is null || request.ContentType is not null && !request.HasJsonContentType())
            {
                await next(http);
                return;
            }

            byte[] normalized;
            try
            {
                var text = await ReadBody(request, http.RequestAborted);
                var body = PrepareJson(text, contract, out var holes);
                var result = schemas.Evaluate(contract.Schema, ref body, holes);
                if (!result.IsValid)
                {
                    await ValidationErrors.Respond(http, contract.Schema, schemas, result, body);
                    return;
                }
                normalized = JsonSerializer.SerializeToUtf8Bytes(body);
            }
            catch (BodyLimitException) { await Reject(http, 413, "Request body too large"); return; }
            catch (UnsupportedEncoding e) { await Reject(http, 415, e.Message); return; }
            catch (Exception e) when (e is JsonException or InvalidDataException or DecoderFallbackException)
            { await Reject(http, 400, "Invalid JSON body"); return; }

            // ASP.NET's body binder and handlers both see the same validated, coerced JSON.
            var original = request.Body;
            var oldType = request.ContentType;
            var oldLength = request.ContentLength;
            var oldEncoding = request.Headers.ContentEncoding;
            var detection = http.Features.Get<IHttpRequestBodyDetectionFeature>();
            bool replaceDetection = detection is { CanHaveBody: false };
            using var stream = new MemoryStream(normalized, writable: false);
            request.Body = stream;
            if (replaceDetection) http.Features.Set<IHttpRequestBodyDetectionFeature>(BufferedBody.Instance);
            request.ContentType = "application/json; charset=utf-8";
            request.ContentLength = normalized.Length;
            request.Headers.Remove("Content-Encoding");
            try { await next(http); }
            finally
            {
                request.Body = original;
                if (replaceDetection) http.Features.Set(detection);
                request.ContentType = oldType;
                request.ContentLength = oldLength;
                if (oldEncoding.Count > 0) request.Headers.ContentEncoding = oldEncoding;
            }
        });
    }

    private sealed class BufferedBody : IHttpRequestBodyDetectionFeature
    {
        internal static readonly BufferedBody Instance = new();
        public bool CanHaveBody => true;
    }

    internal static JsonNode? PrepareJson(string text, RouteContract contract, out HashSet<(JsonArray, int)>? holes)
    {
        using var json = JsonDocument.Parse(text.Length == 0 ? "{}" : text, ParseOptions);
        if (json.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) throw new JsonException();
        int count = 0;
        var body = ReadNode(json.RootElement, ref count, preserveBigNumbers: true);
        if (contract.UnwrapPayload && body is JsonObject wrapper && wrapper["payload_json"] is JsonValue payload &&
            payload.TryGetValue<string>(out var inner) && inner.Length > 0)
        {
            using var parsed = JsonDocument.Parse(inner, ParseOptions);
            body = ReadNode(parsed.RootElement, ref count, preserveBigNumbers: false);
        }
        holes = contract.StripAll || contract.StripMessageFields ? [] : null;
        if (contract.StripAll) StripNull(body, holes!);
        if (contract.StripMessageFields && body is JsonObject message)
        {
            StripNull(message["embeds"], holes!);
            StripNull(message["components"], holes!);
        }
        return body;
    }

    private static Task Reject(HttpContext http, int code, string message) =>
        Results.Json(new { code, message = "Error: " + message, request = SpacebarHttp.RequestLine(http.Request) }, statusCode: code).ExecuteAsync(http);

    private sealed class UnsupportedEncoding(string message) : Exception(message);

    private static async Task<string> ReadBody(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > MaxBytes) throw new BodyLimitException();
        var charset = MediaTypeHeaderValue.TryParse(request.ContentType, out var media) ? media.CharSet?.Trim('"').ToLowerInvariant() : null;
        Encoding encoding = charset switch
        {
            null or "utf-8" => new UTF8Encoding(false, true),
            "utf-16" or "utf-16le" => new UnicodeEncoding(false, false, true),
            "utf-16be" => new UnicodeEncoding(true, false, true),
            _ => throw new UnsupportedEncoding($"Unsupported charset \"{charset}\"")
        };
        var contentEncoding = request.Headers.ContentEncoding.ToString().ToLowerInvariant();
        using var encoded = await ReadLimited(request.Body, ct);
        using Stream? decompressed = contentEncoding switch
        {
            "" or "identity" => null,
            "gzip" => new GZipStream(encoded, CompressionMode.Decompress, true),
            "deflate" => new ZLibStream(encoded, CompressionMode.Decompress, true),
            "br" => new BrotliStream(encoded, CompressionMode.Decompress, true),
            _ => throw new UnsupportedEncoding($"Unsupported content encoding \"{contentEncoding}\"")
        };
        using var decoded = decompressed is null ? null : await ReadLimited(decompressed, ct);
        var bytes = decoded ?? encoded;
        var text = encoding.GetString(bytes.GetBuffer(), 0, (int)bytes.Length);
        return text.StartsWith('\uFEFF') ? text[1..] : text;
    }

    private static async Task<MemoryStream> ReadLimited(Stream input, CancellationToken ct)
    {
        var bytes = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            int n;
            while ((n = await input.ReadAsync(buffer.AsMemory(), ct)) != 0)
            {
                if (bytes.Length + n > MaxBytes) throw new BodyLimitException();
                bytes.Write(buffer, 0, n);
            }
        }
        catch { bytes.Dispose(); throw; }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        bytes.Position = 0;
        return bytes;
    }

    private static JsonNode? ReadNode(JsonElement e, ref int count, bool preserveBigNumbers)
    {
        if (++count > 65_536) throw new BodyLimitException();
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                var obj = new JsonObject();
                foreach (var p in e.EnumerateObject())
                {
                    if (preserveBigNumbers && (p.Name.Contains("__proto__", StringComparison.Ordinal) || p.Name.Contains("constructor", StringComparison.Ordinal))) throw new JsonException();
                    obj[p.Name] = ReadNode(p.Value, ref count, preserveBigNumbers);
                }
                return obj;
            case JsonValueKind.Array:
                var arr = new JsonArray();
                foreach (var item in e.EnumerateArray()) arr.Add(ReadNode(item, ref count, preserveBigNumbers));
                return arr;
            case JsonValueKind.Number:
                var number = e.GetDouble();
                if (!double.IsFinite(number)) throw new JsonException();
                var raw = e.GetRawText();
                if (preserveBigNumbers && raw.Length > 15) return JsonValue.Create(AjvScalars.CanonicalDecimal(raw));
                return JsonNode.Parse(AjvScalars.CanonicalDecimal(number.ToString("R", CultureInfo.InvariantCulture)));
            case JsonValueKind.String: return JsonValue.Create(e.GetString());
            case JsonValueKind.True: case JsonValueKind.False: return JsonValue.Create(e.GetBoolean());
            default: return null;
        }
    }

    private static void StripNull(JsonNode? node, HashSet<(JsonArray, int)> holes)
    {
        // JavaScript's delete leaves holes: the length is unchanged, Ajv sees undefined
        // instead of a coercible null, and JSON serialization emits null for a surviving hole.
        if (node is JsonArray array)
        {
            for (int i = 0; i < array.Count; i++)
                if (array[i] is null) holes.Add((array, i)); else StripNull(array[i], holes);
        }
        else if (node is JsonObject obj)
            foreach (var (key, value) in obj.ToArray())
                if (value is null) obj.Remove(key); else StripNull(value, holes);
    }
}
