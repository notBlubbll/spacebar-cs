// SPDX-License-Identifier: AGPL-3.0-or-later
// Request-body reader for the announcement admin routes: application/json (the original shape)
// or multipart/form-data carrying the same JSON fields plus files[n]/files/file uploads
// (discord-oss e9d908f3 src/api/routes/admin/announcements/index.ts multer.any()).
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace Spacebar.Server;

internal static class AnnouncementUpload
{
    internal sealed record Parsed(JsonObject Json, List<AnnouncementSpool.Upload> Files);

    private const int MaxFieldBytes = 1024 * 1024;

    /// <summary>
    /// Read the request. `maxTotal` is the combined file budget, `maxFile` one file's budget and
    /// `maxFiles` the number of file parts. Throws AdminPublishing.SiteError for bad input.
    /// </summary>
    internal static async Task<Parsed> Read(HttpRequest request, long maxTotal, int maxFiles, int maxFile, CancellationToken ct)
    {
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type))
            throw AdminPublishing.Bad("Expected application/json or multipart/form-data");
        if (type.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
        {
            MediaStore.Limit(request, MaxFieldBytes);
            var bytes = await MediaStore.ReadBounded(request.Body, MaxFieldBytes, ct);
            try
            {
                return new Parsed(JsonNode.Parse(bytes) as JsonObject ?? throw AdminPublishing.Bad("Expected a JSON object"), []);
            }
            catch (JsonException) { throw AdminPublishing.Bad("Invalid request body"); }
        }
        if (!type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            throw AdminPublishing.Bad("Expected application/json or multipart/form-data");
        var boundary = HeaderUtilities.RemoveQuotes(type.Boundary).Value;
        if (string.IsNullOrEmpty(boundary) || boundary.Length > 70) throw AdminPublishing.Bad("Invalid multipart boundary");
        MediaStore.Limit(request, maxTotal + 2 * 1024 * 1024);
        var fields = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var files = new List<AnnouncementSpool.Upload>();
        long total = 0;
        try
        {
            var reader = new MultipartReader(boundary, request.Body);
            for (var index = 0; index < 200; index++)
            {
                var section = await reader.ReadNextSectionAsync(ct);
                if (section is null) break;
                if (section.AsFileSection() is { } file)
                {
                    if (!IsFileField(file.Name)) throw AdminPublishing.Bad("Unexpected file field");
                    if (files.Count >= maxFiles) throw AdminPublishing.Bad("Too many attachments");
                    var room = Math.Min(maxFile, maxTotal - total);
                    if (room < 0) throw AdminPublishing.Bad("Attachments exceed the combined 10 MiB limit");
                    byte[] bytes;
                    try { bytes = await MediaStore.ReadBounded(file.FileStream!, (int)room, ct); }
                    catch (BadHttpRequestException) { throw AdminPublishing.Bad(files.Count == 0 ? "Attachment exceeds the file size limit" : "Attachments exceed the combined 10 MiB limit"); }
                    total += bytes.Length;
                    if (total > maxTotal) throw AdminPublishing.Bad("Attachments exceed the combined 10 MiB limit");
                    files.Add(new AnnouncementSpool.Upload(file.Name ?? "file", file.FileName ?? "file", bytes));
                }
                else if (section.AsFormDataSection() is { } form)
                {
                    var value = await form.GetValueAsync(ct);
                    var name = form.Name.EndsWith("[]", StringComparison.Ordinal) ? form.Name[..^2] : form.Name;
                    if (!fields.TryGetValue(name, out var values)) fields[name] = values = [];
                    values.Add(value);
                }
            }
        }
        catch (InvalidDataException) { throw AdminPublishing.Bad("Invalid multipart data"); }

        JsonObject json;
        if (fields.TryGetValue("payload_json", out var payload))
        {
            try { json = JsonNode.Parse(payload[^1]) as JsonObject ?? throw AdminPublishing.Bad("Invalid announcement payload"); }
            catch (JsonException) { throw AdminPublishing.Bad("Invalid announcement payload"); }
        }
        else json = new JsonObject();
        foreach (var (name, values) in fields)
        {
            if (name == "payload_json") continue;
            json[name] = FieldValue(name, values);
        }
        return new Parsed(json, files);
    }

    private static bool IsFileField(string? name) =>
        name is "file" or "files" || (name is not null && name.StartsWith("files[", StringComparison.Ordinal) && name.EndsWith(']'));

    private static JsonNode? FieldValue(string name, List<string> values)
    {
        if (name is "recipient_ids" or "attachments")
        {
            if (values.Count > 1) return new JsonArray(values.Select(value => JsonValue.Create(value)!).ToArray());
            var text = values[^1];
            try
            {
                if (JsonNode.Parse(text) is { } parsed)
                    return parsed is JsonArray ? parsed : new JsonArray(parsed);
            }
            catch (JsonException) { }
            if (text.Contains(',')) return new JsonArray(text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(value => JsonValue.Create(value)!).ToArray());
            return new JsonArray(JsonValue.Create(text)!);
        }
        return JsonValue.Create(values[^1]);
    }
}
