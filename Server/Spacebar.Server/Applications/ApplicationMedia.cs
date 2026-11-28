// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using System.Text.Json;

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

    private static async Task<IResult> Emojis(Request r)
    {
        var app = await AuthorizedApp(r);
        long? id = r.OptionalId("emojiId");
        const string select = "SELECT id,name,animated,available,managed,require_colons,roles,groups,guild_id,user_id,application_id FROM dbo.emojis WHERE application_id=@a";
        var args = new (string, object?)[] { ("a", app.Id()), ("e", id) };
        if (r.Method == "GET" || id != null)
        {
            var results = await r.Db.Rows(select + " AND (@e IS NULL OR id=@e) ORDER BY id", args);
            if (id != null && results.Count == 0) throw new GuildError(404, 10014, "Unknown Emoji");
            if (r.Method == "GET")
            {
                foreach (var e in results) { ParseColumns(e, "roles", "groups"); e["user"] = await PublicUser(r, e["user_id"]); }
                return id == null ? Results.Json(new { items = results }) : Results.Json(results.Single());
            }
        }
        if (r.Method == "DELETE")
        {
            await r.Db.Write("DELETE FROM dbo.emojis WHERE id=@e AND application_id=@a", args);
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
            int count = Convert.ToInt32(await r.Db.Scalar("SELECT COUNT_BIG(*) FROM dbo.emojis WHERE application_id=@a", ("a", app.Id())));
            if (count >= await r.Setting("limits_application_maxEmojis", 1000)) throw new GuildError(400, 30008, "Maximum number of emojis reached");
            id = r.Next();
            if (!body.TryGetProperty("image", out var data) || await Image(r, "emojis", id.Value, data) is not string hash) throw GuildError.Invalid("image");
            bool colons = !body.TryGetProperty("require_colons", out var value) || value.ValueKind == JsonValueKind.Null || GuildInput.Bool(value, "require_colons");
            await r.Db.Write("INSERT INTO dbo.emojis (id,application_id,user_id,name,animated,available,managed,require_colons,roles) VALUES (@e,@a,@u,@n,@animated,1,0,@colons,N'[]')",
                ("e", id), ("a", app.Id()), ("u", r.User), ("n", name), ("animated", hash.StartsWith("a_", StringComparison.Ordinal)), ("colons", colons));
        }
        else await r.Db.Write("UPDATE dbo.emojis SET name=@n WHERE id=@e AND application_id=@a", ("n", name), ("e", id), ("a", app.Id()));
        var emoji = (await r.Db.Rows(select + " AND id=@e", ("a", app.Id()), ("e", id))).Single();
        ParseColumns(emoji, "roles", "groups");
        emoji["user"] = await PublicUser(r, emoji["user_id"]);
        return Results.Json(emoji, statusCode: create ? 201 : 200);
    }
}
