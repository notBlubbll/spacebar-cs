// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    // Files are immutable by key and published only after validation + all database writes.
    // A crash during SQL COMMIT can leave an unreferenced file, never a row pointing at a partial file.
    private static async Task PublishFiles(MediaStore store, Request r)
    {
        var created = new List<string>();
        try
        {
            foreach (var (key, data) in r.Files)
            {
                await using var existing = store.Open(key);
                if (existing != null)
                {
                    var same = existing.Length == data.Length && CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(existing, r.Ct), SHA256.HashData(data));
                    if (!same) throw new GuildError(409, 0, "Media object identifier conflict");
                    continue;
                }
                await store.Write(key, data, r.Ct);
                created.Add(key);
            }
        }
        catch
        {
            foreach (string key in created) store.Delete(key);
            throw;
        }
    }
    private static async Task<string?> Image(Request r, string category, long id, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        int max = Math.Clamp(await r.Setting("cdn_maxAttachmentSize", 25 * 1024 * 1024), 1, 100 * 1024 * 1024);
        var text = GuildInput.String(value, category, 0, 4 * ((max + 2) / 3) + 64);
        if (text.Length == 0) return null;
        int comma = text.IndexOf(',');
        if (comma is < 10 or > 64 || !text.StartsWith("data:image/", StringComparison.Ordinal) || !text[..comma].EndsWith(";base64", StringComparison.Ordinal)) throw GuildError.Invalid("Expected a base64 image");
        byte[] data;
        try { data = Convert.FromBase64String(text[(comma + 1)..]); }
        catch (FormatException) { throw GuildError.Invalid("Invalid base64 image"); }
        var info = MediaContent.Detect(data);
        if (data.Length > max || !info.Mime.StartsWith("image/", StringComparison.Ordinal) || text[5..(comma-7)] != info.Mime && !(info.Animated && text.StartsWith("data:image/png;", StringComparison.Ordinal))) throw GuildError.Invalid("Invalid image format or size");
        var hash = (info.Animated ? "a_" : "") + Convert.ToHexStringLower(MD5.HashData(data)); // upstream CDN content ID
        var path = category == "emojis" ? $"emojis/{id}" : $"{category}/{id}/{hash}";
        r.Files.Add((path, info.StripMetadata(data)));
        return hash;
    }

    private static async Task EnsureActivityColumns(Request r)
    {
        await r.Db.Write("""
            IF COL_LENGTH(N'dbo.applications', N'assets') IS NULL
                ALTER TABLE dbo.applications ADD assets nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL;
            """);
        await r.Db.Write("""
            IF COL_LENGTH(N'dbo.embedded_activities', N'url_mappings') IS NULL
                ALTER TABLE dbo.embedded_activities ADD url_mappings nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
                    CONSTRAINT df_embedded_activities_url_mappings DEFAULT (N'[]');
            """);
        await r.Db.Write("""
            IF COL_LENGTH(N'dbo.embedded_activities', N'assets') IS NULL
                ALTER TABLE dbo.embedded_activities ADD assets nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
                    CONSTRAINT df_embedded_activities_assets DEFAULT (N'[]');
            """);
    }

    private static List<Dictionary<string, object?>> ParseAssets(object? raw) =>
        raw is string json && json.Length > 0
            ? JsonSerializer.Deserialize<List<Dictionary<string, JsonElement>>>(json)!.Select(item => new Dictionary<string, object?>
            {
                ["id"] = item["id"].GetString(),
                ["name"] = item["name"].GetString(),
                ["type"] = item["type"].GetInt32(),
            }).ToList()
            : [];

    // discord-oss oauth2/applications/#application_id/assets.ts. GET is any session that knows the id;
    // POST and DELETE are owner-only. Activity assets are concatenated, never edited here.
    private static async Task<IResult> ApplicationAssets(Request r)
    {
        await EnsureActivityColumns(r);
        if (r.Method == "GET")
        {
            var app = await FindApp(r, r.Id("appId"));
            await using var assets = EfApplicationReads.Bound(r.Connection, r.Transaction);
            var own = ParseAssets(await assets.Applications.AsNoTracking().Where(a => a.Id == app.Id()).Select(a => a.Assets).FirstOrDefaultAsync(r.Ct));
            var activity = ParseAssets(await assets.EmbeddedActivities.AsNoTracking().Where(a => a.ApplicationId == app.Id()).Select(a => a.Assets).FirstOrDefaultAsync(r.Ct));
            return Results.Json(own.Concat(activity).ToArray());
        }
        var owned = await AuthorizedApp(r, true);
        await using var assetsEf = EfApplicationReads.Bound(r.Connection, r.Transaction);
        var stored = ParseAssets(await assetsEf.Applications.AsNoTracking().Where(a => a.Id == owned.Id()).Select(a => a.Assets).FirstOrDefaultAsync(r.Ct));
        if (r.Method == "DELETE")
        {
            var assetId = (string)r.Http.Request.RouteValues["assetId"]!;
            var asset = stored.FirstOrDefault(item => (string?)item["id"] == assetId) ?? throw new GuildError(404, 10002, "Unknown asset");
            stored.Remove(asset);
            await using (var saved = EfApplicationReads.Bound(r.Connection, r.Transaction))
            await saved.Applications.Where(a => a.Id == owned.Id()).ExecuteUpdateAsync(s => s.SetProperty(a => a.Assets, JsonSerializer.Serialize(stored)), r.Ct);
            r.DeletedFiles.Add($"app-assets/{owned.Id()}/{assetId}");
            return Results.NoContent();
        }
        var body = await r.Body();
        GuildInput.Only(body, "name", "image", "type");
        if (!body.TryGetProperty("name", out var nameValue)) throw GuildError.Invalid("name");
        var name = GuildInput.String(nameValue, "name", 1, 100).Trim().ToLowerInvariant();
        if (name.Length == 0) throw GuildError.Invalid("name");
        if (stored.Count >= 300) throw GuildError.Invalid("image");
        if (stored.Any(item => (string?)item["name"] == name)) throw GuildError.Invalid("name");
        if (!body.TryGetProperty("image", out var image)) throw GuildError.Invalid("image");
        var hash = await Image(r, "app-assets", owned.Id(), image) ?? throw GuildError.Invalid("image");
        if (stored.Any(item => (string?)item["id"] == hash)) throw GuildError.Invalid("image");
        int type = body.TryGetProperty("type", out var typeValue) && typeValue.ValueKind != JsonValueKind.Null && GuildInput.Number(typeValue, "type", 1, 2) == 2 ? 2 : 1;
        var created = new Dictionary<string, object?> { ["id"] = hash, ["name"] = name, ["type"] = type };
        stored.Add(created);
        await using (var saved = EfApplicationReads.Bound(r.Connection, r.Transaction))
            await saved.Applications.Where(a => a.Id == owned.Id()).ExecuteUpdateAsync(s => s.SetProperty(a => a.Assets, JsonSerializer.Serialize(stored)), r.Ct);
        return Results.Json(created, statusCode: 201);
    }

    private static async Task<IResult> Emojis(Request r)
    {
        var app = await AuthorizedApp(r);
        long? id = r.OptionalId("emojiId");
        if (r.Method == "GET" || id != null)
        {
            var results = await EfApplicationReads.ApplicationEmojis(r.Http, app.Id(), id, r.Ct);
            if (id != null && results.Count == 0) throw new GuildError(404, 10014, "Unknown Emoji");
            if (r.Method == "GET")
            {
                foreach (var e in results) { ParseColumns(e, "roles", "groups"); e["user"] = await PublicUser(r, e["user_id"]); }
                return id == null ? Results.Json(new { items = results }) : Results.Json(results.Single());
            }
        }
        if (r.Method == "DELETE")
        {
            await using var removed = EfApplicationReads.Bound(r.Connection, r.Transaction);
            await removed.Emojis.Where(e => e.Id == id!.Value && e.ApplicationId == app.Id()).ExecuteDeleteAsync(r.Ct);
            r.DeletedFiles.Add($"emojis/{id}");
            return Results.NoContent();
        }
        var body = await r.Body();
        var create = id == null;
        GuildInput.Only(body, create ? ["name", "image", "require_colons", "roles"] : ["name"]);
        var name = Name(body, "name", 32).Replace("-", "", StringComparison.Ordinal);
        if (name.Length < 2 || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_'))) throw GuildError.Invalid("name");
        if (create)
        {
            if (body.TryGetProperty("roles", out var roles) && (roles.ValueKind != JsonValueKind.Array || roles.GetArrayLength() != 0)) throw GuildError.Invalid("Application emojis cannot be restricted to guild roles");
            int count = Convert.ToInt32(await EfApplicationReads.ApplicationEmojiCount(r.Http, app.Id(), r.Ct));
            if (count >= await r.Setting("limits_application_maxEmojis", 1000)) throw new GuildError(400, 30008, "Maximum number of emojis reached");
            id = r.Next();
            if (!body.TryGetProperty("image", out var data) || await Image(r, "emojis", id.Value, data) is not string hash) throw GuildError.Invalid("image");
            bool colons = !body.TryGetProperty("require_colons", out var value) || value.ValueKind == JsonValueKind.Null || GuildInput.Bool(value, "require_colons");
            await using var created = EfApplicationReads.Bound(r.Connection, r.Transaction);
            created.Emojis.Add(new Emoji
            {
                Id = id.Value, ApplicationId = app.Id(), UserId = r.User, Name = name,
                Animated = hash.StartsWith("a_", StringComparison.Ordinal), Available = true, Managed = false,
                RequireColons = colons, Roles = "[]",
            });
            await created.SaveChangesAsync(r.Ct);
        }
        else
        {
            await using var renamed = EfApplicationReads.Bound(r.Connection, r.Transaction);
            await renamed.Emojis.Where(e => e.Id == id && e.ApplicationId == app.Id()).ExecuteUpdateAsync(s => s.SetProperty(e => e.Name, name), r.Ct);
        }
        await using var reread = EfApplicationReads.Bound(r.Connection, r.Transaction);
        var emoji = (await EfApplicationReads.ApplicationEmojis(reread, app.Id(), id, r.Ct)).Single();
        ParseColumns(emoji, "roles", "groups");
        emoji["user"] = await PublicUser(r, emoji["user_id"]);
        return Results.Json(emoji, statusCode: create ? 201 : 200);
    }
}
