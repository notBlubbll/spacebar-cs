// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 admin help-centre API:
//   /api/admin/help/categories      GET (whole tree), POST, PATCH (reorder)  + PATCH, DELETE /{id}
//   /api/admin/help/sections        POST, PATCH (reorder within one category) + PATCH, DELETE /{id}
//   /api/admin/help/articles       POST, PATCH (reorder within one section)  + GET, PATCH, DELETE /{id}
// Ported from src/api/routes/admin/help/** and src/api/util/utility/siteAdmin.ts
// (helpCentreTree, serializeHelp*, applyOrder, resolveSlug, siteImageField). OPERATOR-only upstream.
//
// Helpers (rights gate, request/error plumbing, slugs, site-image validation) are shared with
// Admin/AdminPublishing.cs; see that file for the conventions. Storage is Database/0024_publishing_help.sql.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AdminHelp
{
    public static void MapAdminHelp(this WebApplication app)
    {
        var categories = app.MapGroup("/api/admin/help/categories").AddEndpointFilter(InstanceEndpoints.RequireSession);
        var sections = app.MapGroup("/api/admin/help/sections").AddEndpointFilter(InstanceEndpoints.RequireSession);
        var articles = app.MapGroup("/api/admin/help/articles").AddEndpointFilter(InstanceEndpoints.RequireSession);

        categories.MapGet("/", GetTreeRoute).AddEndpointFilter(AdminPublishing.RequireOperator);
        categories.MapPost("/", CreateCategory).AddEndpointFilter(AdminPublishing.RequireOperator);
        categories.MapPatch("/", ReorderCategories).AddEndpointFilter(AdminPublishing.RequireOperator);
        categories.MapPatch("/{id:long}", UpdateCategory).AddEndpointFilter(AdminPublishing.RequireOperator);
        categories.MapDelete("/{id:long}", DeleteCategory).AddEndpointFilter(AdminPublishing.RequireOperator);

        sections.MapPost("/", CreateSection).AddEndpointFilter(AdminPublishing.RequireOperator);
        sections.MapPatch("/", ReorderSections).AddEndpointFilter(AdminPublishing.RequireOperator);
        sections.MapPatch("/{id:long}", UpdateSection).AddEndpointFilter(AdminPublishing.RequireOperator);
        sections.MapDelete("/{id:long}", DeleteSection).AddEndpointFilter(AdminPublishing.RequireOperator);

        articles.MapPost("/", CreateArticle).AddEndpointFilter(AdminPublishing.RequireOperator);
        articles.MapPatch("/", ReorderArticles).AddEndpointFilter(AdminPublishing.RequireOperator);
        articles.MapGet("/{id:long}", GetArticle).AddEndpointFilter(AdminPublishing.RequireOperator);
        articles.MapPatch("/{id:long}", UpdateArticle).AddEndpointFilter(AdminPublishing.RequireOperator);
        articles.MapDelete("/{id:long}", DeleteArticle).AddEndpointFilter(AdminPublishing.RequireOperator);
    }

    // ========================================================================
    // Row types + serializers (siteAdmin.ts serializeHelp*)
    // ========================================================================
    internal sealed record HelpCategory(long Id, string Name, string Slug, string Description, string Icon, string? IconImage, int Position);
    internal sealed record HelpSection(long Id, long CategoryId, string Name, int Position);
    internal sealed record HelpArticle(long Id, long SectionId, string Title, string Slug, string Body, int Position, bool Published, bool Promoted,
        int HelpfulYes, int HelpfulNo, DateTime CreatedAt, DateTime UpdatedAt);

    internal static object CategoryJson(HelpCategory c, InstanceSettings settings) => new
    {
        id = AccountSql.Id(c.Id), name = c.Name, slug = c.Slug, description = c.Description, icon = c.Icon, icon_image = c.IconImage,
        icon_image_url = c.IconImage is { } image ? AdminPublishing.SiteImageUrl(image, settings.Cdn) : null,
        position = c.Position, url = $"/support/categories/{c.Slug}",
    };

    internal static object SectionJson(HelpSection s) => new { id = AccountSql.Id(s.Id), category_id = AccountSql.Id(s.CategoryId), name = s.Name, position = s.Position };

    internal static JsonObject ArticleJson(HelpArticle a, bool withBody, InstanceSettings settings)
    {
        var json = JsonSerializer.SerializeToNode(new
        {
            id = AccountSql.Id(a.Id), section_id = AccountSql.Id(a.SectionId), title = a.Title, slug = a.Slug, body = withBody ? a.Body : null,
            position = a.Position, published = a.Published, promoted = a.Promoted, helpful_yes = a.HelpfulYes, helpful_no = a.HelpfulNo,
            created_at = AdminPublishing.UtcIso(a.CreatedAt), updated_at = AdminPublishing.UtcIso(a.UpdatedAt), url = $"/support/articles/{a.Slug}",
        })!.AsObject();
        if (!withBody) json.Remove("body");
        return json;
    }

    private static HelpCategory ReadCategory(SqlDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
        r.IsDBNull(5) ? null : r.GetString(5), r.GetInt32(6));
    private static HelpSection ReadSection(SqlDataReader r) => new(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetInt32(3));
    private const string ArticleColumns = "id,section_id,title,slug,body,position,published,promoted,helpful_yes,helpful_no,created_at,updated_at";
    private static HelpArticle ReadArticle(SqlDataReader r) => new(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt32(5),
        r.GetBoolean(6), r.GetBoolean(7), r.GetInt32(8), r.GetInt32(9), r.GetDateTime(10), r.GetDateTime(11));

    // ========================================================================
    // GET /api/admin/help/categories -- helpCentreTree
    // ========================================================================
    private static async Task<List<object>> Tree(SqlConnection db, InstanceSettings settings, CancellationToken ct)
    {
        var categories = new List<HelpCategory>();
        await using (var cmd = AccountSql.Command(db, "SELECT id,name,slug,description,icon,icon_image,position FROM dbo.help_categories ORDER BY position,name;", null))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) categories.Add(ReadCategory(reader));
        var sections = new List<HelpSection>();
        await using (var cmd = AccountSql.Command(db, "SELECT id,category_id,name,position FROM dbo.help_sections ORDER BY position,name;", null))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) sections.Add(ReadSection(reader));
        var articles = new List<HelpArticle>();
        await using (var cmd = AccountSql.Command(db, $"SELECT {ArticleColumns} FROM dbo.help_articles ORDER BY position,title;", null))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) articles.Add(ReadArticle(reader));
        return categories.Select(category =>
        {
            // serializeHelpCategory + a `sections` array (serializeHelpSection + `articles` summaries).
            var node = JsonSerializer.SerializeToNode(CategoryJson(category, settings))!.AsObject();
            node["sections"] = JsonSerializer.SerializeToNode(sections.Where(s => s.CategoryId == category.Id).Select(section =>
            {
                var sectionNode = JsonSerializer.SerializeToNode(SectionJson(section))!.AsObject();
                sectionNode["articles"] = JsonSerializer.SerializeToNode(articles.Where(a => a.SectionId == section.Id).Select(a => ArticleJson(a, false, settings)));
                return sectionNode;
            }));
            return node;
        }).Cast<object>().ToList();
    }

    private static async Task<IResult> GetTreeRoute(SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        return Results.Json(await Tree(db, settings, ct));
    }

    // ========================================================================
    // Categories: POST, PATCH (order), PATCH /{id}, DELETE /{id}
    // ========================================================================
    private static string Required(JsonObject body, string key, int max, string missing)
    {
        var text = AdminPublishing.OptText(body, key, max);
        if (text is null || text.Trim().Length == 0) throw AdminPublishing.Bad(missing);
        return text.Trim();
    }

    private static Func<string, Task<bool>> Taken(SqlConnection db, string table, long? except, CancellationToken ct) => async slug =>
        await AdminPublishing.SlugTaken(db, table, slug, except, ct);

    private static async Task<IResult> CreateCategory(JsonElement body, SpacebarDatabase database, SpacebarSnowflake snowflakes, InstanceSettings settings, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        var json = AdminPublishing.ObjectBody(body);
        var name = Required(json, "name", 80, "A category needs a name");
        await using var db = await database.OpenAsync(ct);
        var slug = await AdminPublishing.ResolveSlug(AdminPublishing.OptText(json, "slug", 80), Taken(db, "dbo.help_categories", null, ct))
            ?? await AdminPublishing.UniqueSlug(name, "category", Taken(db, "dbo.help_categories", null, ct));
        var position = Convert.ToInt32(await AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.help_categories;", null).ExecuteScalarAsync(ct));
        var category = new HelpCategory(snowflakes.Next(), name, slug, (AdminPublishing.OptText(json, "description", 300) ?? "").Trim(),
            (AdminPublishing.OptText(json, "icon", 16) ?? "").Trim(), AdminPublishing.SiteImageField(json, "icon_image"), position);
        await using var insert = AccountSql.Command(db, "INSERT dbo.help_categories (id,name,slug,description,icon,icon_image,position) VALUES (@id,@name,@slug,@description,@icon,@iconImage,@position);", null,
            ("id", category.Id), ("name", category.Name), ("slug", category.Slug), ("description", category.Description), ("icon", category.Icon), ("iconImage", category.IconImage), ("position", category.Position));
        await insert.ExecuteNonQueryAsync(ct);
        return Results.Json(CategoryJson(category, settings), statusCode: 201);
    });

    private static async Task<IResult> ReorderCategories(JsonElement body, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        var ids = AdminPublishing.OrderIds(AdminPublishing.ObjectBody(body));
        await using var db = await database.OpenAsync(ct);
        await AdminPublishing.ApplyOrder(db, "dbo.help_categories", ids, ct);
        return Results.Json(await Tree(db, settings, ct));
    });

    private static async Task<HelpCategory> FindCategory(SqlConnection db, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT id,name,slug,description,icon,icon_image,position FROM dbo.help_categories WHERE id=@id;", null, ("id", id));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadCategory(reader) : throw AdminPublishing.Missing("Unknown help centre category");
    }

    private static async Task<IResult> UpdateCategory(long id, JsonElement body, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        var json = AdminPublishing.ObjectBody(body);
        await using var db = await database.OpenAsync(ct);
        var category = await FindCategory(db, id, ct);
        var name = json["name"] is { } ? Required(json, "name", 80, "A category needs a name") : category.Name;
        var slug = await AdminPublishing.ResolvePatchSlug(json, AdminPublishing.OptText(json, "slug", 80), name, Taken(db, "dbo.help_categories", id, ct)) ?? category.Slug;
        var description = json.ContainsKey("description") ? (AdminPublishing.OptText(json, "description", 300) ?? "").Trim() : category.Description;
        var icon = json.ContainsKey("icon") ? (AdminPublishing.OptText(json, "icon", 16) ?? "").Trim() : category.Icon;
        var iconImage = json.ContainsKey("icon_image") ? AdminPublishing.SiteImageField(json, "icon_image") : category.IconImage;
        await using var update = AccountSql.Command(db, "UPDATE dbo.help_categories SET name=@name,slug=@slug,description=@description,icon=@icon,icon_image=@iconImage WHERE id=@id;", null,
            ("name", name), ("slug", slug), ("description", description), ("icon", icon), ("iconImage", iconImage), ("id", id));
        await update.ExecuteNonQueryAsync(ct);
        return Results.Json(CategoryJson(category with { Name = name, Slug = slug, Description = description, Icon = icon, IconImage = iconImage }, settings));
    });

    // Upstream deletes the category's articles, then its sections, then the category. The schema cascades
    // both links anyway (0024), so the order is kept for parity and the rows are gone either way.
    private static async Task<IResult> DeleteCategory(long id, SpacebarDatabase database, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        await using var db = await database.OpenAsync(ct);
        await FindCategory(db, id, ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var cmd = AccountSql.Command(db, """
            DELETE a FROM dbo.help_articles a JOIN dbo.help_sections s ON s.id=a.section_id WHERE s.category_id=@id;
            DELETE dbo.help_sections WHERE category_id=@id;
            DELETE dbo.help_categories WHERE id=@id;
            """, tx, ("id", id));
        await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    });

    // ========================================================================
    // Sections: POST, PATCH (order), PATCH /{id}, DELETE /{id}
    // ========================================================================
    private static async Task<bool> CategoryExists(SqlConnection db, long id, CancellationToken ct) =>
        Convert.ToInt32(await AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.help_categories WHERE id=@id;", null, ("id", id)).ExecuteScalarAsync(ct)) == 1;

    private static async Task<IResult> CreateSection(JsonElement body, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        var json = AdminPublishing.ObjectBody(body);
        var categoryId = AdminPublishing.Id(json["category_id"], "category_id");
        await using var db = await database.OpenAsync(ct);
        if (!await CategoryExists(db, categoryId, ct)) throw AdminPublishing.Bad("Unknown help centre category");
        var position = Convert.ToInt32(await AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.help_sections WHERE category_id=@id;", null, ("id", categoryId)).ExecuteScalarAsync(ct));
        var section = new HelpSection(snowflakes.Next(), categoryId, Required(json, "name", 120, "A section needs a name"), position);
        await using var insert = AccountSql.Command(db, "INSERT dbo.help_sections (id,category_id,name,position) VALUES (@id,@category,@name,@position);", null,
            ("id", section.Id), ("category", section.CategoryId), ("name", section.Name), ("position", section.Position));
        await insert.ExecuteNonQueryAsync(ct);
        return Results.Json(SectionJson(section), statusCode: 201);
    });

    private static async Task<IResult> ReorderSections(JsonElement body, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        var ids = AdminPublishing.OrderIds(AdminPublishing.ObjectBody(body));
        await using var db = await database.OpenAsync(ct);
        var first = AdminPublishing.FirstId(ids) is { } firstId
            ? await AccountSql.Command(db, "SELECT TOP (1) category_id FROM dbo.help_sections WHERE id=@id;", null, ("id", firstId)).ExecuteScalarAsync(ct)
            : null;
        if (first is null || first is DBNull) throw AdminPublishing.Bad("Unknown help centre section");
        await AdminPublishing.ApplyOrder(db, "dbo.help_sections", ids, ct, "category_id=@parent", Convert.ToInt64(first));
        return Results.Json(await Tree(db, settings, ct));
    });

    private static async Task<IResult> UpdateSection(long id, JsonElement body, SpacebarDatabase database, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        var json = AdminPublishing.ObjectBody(body);
        await using var db = await database.OpenAsync(ct);
        // Read the row and release the reader BEFORE any write: another statement on the same connection
        // while a DataReader is open fails unless the connection string enables MARS.
        var section = await FindSection(db, id, ct);
        var name = json["name"] is { } ? Required(json, "name", 120, "A section needs a name") : section.Name;
        var categoryId = section.CategoryId;
        var position = section.Position;
        if (json["category_id"] is { } c && c.GetValueKind() != JsonValueKind.Null)
        {
            var moved = AdminPublishing.Id(c, "category_id");
            if (moved != section.CategoryId)
            {
                if (!await CategoryExists(db, moved, ct)) throw AdminPublishing.Bad("Unknown help centre category");
                categoryId = moved;
                position = Convert.ToInt32(await AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.help_sections WHERE category_id=@id;", null, ("id", moved)).ExecuteScalarAsync(ct));
            }
        }
        await using var update = AccountSql.Command(db, "UPDATE dbo.help_sections SET name=@name,category_id=@category,position=@position WHERE id=@id;", null,
            ("name", name), ("category", categoryId), ("position", position), ("id", id));
        await update.ExecuteNonQueryAsync(ct);
        return Results.Json(SectionJson(section with { Name = name, CategoryId = categoryId, Position = position }));
    });

    private static async Task<HelpSection> FindSection(SqlConnection db, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT id,category_id,name,position FROM dbo.help_sections WHERE id=@id;", null, ("id", id));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadSection(reader) : throw AdminPublishing.Missing("Unknown help centre section");
    }

    private static async Task<IResult> DeleteSection(long id, SpacebarDatabase database, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        var found = await AccountSql.Command(db, "SELECT 1 FROM dbo.help_sections WITH (UPDLOCK, HOLDLOCK) WHERE id=@id;", tx, ("id", id)).ExecuteScalarAsync(ct);
        if (found is null) { await tx.DisposeAsync(); throw AdminPublishing.Missing("Unknown help centre section"); }
        await AccountSql.Command(db, "DELETE dbo.help_articles WHERE section_id=@id; DELETE dbo.help_sections WHERE id=@id;", tx, ("id", id)).ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    });

    // ========================================================================
    // Articles: POST, PATCH (order), GET /{id}, PATCH /{id}, DELETE /{id}
    // ========================================================================
    private static async Task<IResult> CreateArticle(JsonElement body, SpacebarDatabase database, SpacebarSnowflake snowflakes, InstanceSettings settings, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        var json = AdminPublishing.ObjectBody(body);
        var sectionId = AdminPublishing.Id(json["section_id"], "section_id");
        await using var db = await database.OpenAsync(ct);
        if (Convert.ToInt32(await AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.help_sections WHERE id=@id;", null, ("id", sectionId)).ExecuteScalarAsync(ct)) != 1)
            throw AdminPublishing.Bad("Unknown help centre section");
        var title = Required(json, "title", 200, "An article needs a title");
        var slug = await AdminPublishing.ResolveSlug(AdminPublishing.OptText(json, "slug", 80), Taken(db, "dbo.help_articles", null, ct))
            ?? await AdminPublishing.UniqueSlug(title, "article", Taken(db, "dbo.help_articles", null, ct));
        var now = DateTime.UtcNow;
        var article = new HelpArticle(snowflakes.Next(), sectionId, title, slug, AdminPublishing.OptText(json, "body", 100000) ?? "",
            Convert.ToInt32(await AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.help_articles WHERE section_id=@id;", null, ("id", sectionId)).ExecuteScalarAsync(ct)),
            AdminPublishing.OptBool(json, "published") ?? false, AdminPublishing.OptBool(json, "promoted") ?? false, 0, 0, now, now);
        await using var insert = AccountSql.Command(db, """
            INSERT dbo.help_articles (id,section_id,title,slug,body,position,published,promoted,helpful_yes,helpful_no,created_at,updated_at)
            VALUES (@id,@section,@title,@slug,@body,@position,@published,@promoted,0,0,@created,@updated);
            """, null, ("id", article.Id), ("section", article.SectionId), ("title", article.Title), ("slug", article.Slug), ("body", article.Body), ("position", article.Position),
            ("published", article.Published), ("promoted", article.Promoted), ("created", article.CreatedAt), ("updated", article.UpdatedAt));
        await insert.ExecuteNonQueryAsync(ct);
        return Results.Json(ArticleJson(article, true, settings), statusCode: 201);
    });

    private static async Task<IResult> ReorderArticles(JsonElement body, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        var ids = AdminPublishing.OrderIds(AdminPublishing.ObjectBody(body));
        await using var db = await database.OpenAsync(ct);
        var first = AdminPublishing.FirstId(ids) is { } firstId
            ? await AccountSql.Command(db, "SELECT TOP (1) section_id FROM dbo.help_articles WHERE id=@id;", null, ("id", firstId)).ExecuteScalarAsync(ct)
            : null;
        if (first is null || first is DBNull) throw AdminPublishing.Bad("Unknown help centre article");
        await AdminPublishing.ApplyOrder(db, "dbo.help_articles", ids, ct, "section_id=@parent", Convert.ToInt64(first));
        return Results.Json(await Tree(db, settings, ct));
    });

    private static async Task<HelpArticle> FindArticle(SqlConnection db, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, $"SELECT {ArticleColumns} FROM dbo.help_articles WHERE id=@id;", null, ("id", id));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadArticle(reader) : throw AdminPublishing.Missing("Unknown help centre article");
    }

    private static async Task<IResult> GetArticle(long id, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        await using var db = await database.OpenAsync(ct);
        return Results.Json(ArticleJson(await FindArticle(db, id, ct), true, settings));
    });

    private static async Task<IResult> UpdateArticle(long id, JsonElement body, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        var json = AdminPublishing.ObjectBody(body);
        await using var db = await database.OpenAsync(ct);
        var article = await FindArticle(db, id, ct);
        if (json["title"] is { } t && t.GetValueKind() != JsonValueKind.Null) article = article with { Title = Required(json, "title", 200, "An article needs a title") };
        var patchedSlug = await AdminPublishing.ResolvePatchSlug(json, AdminPublishing.OptText(json, "slug", 80), article.Title, Taken(db, "dbo.help_articles", id, ct));
        if (patchedSlug is not null) article = article with { Slug = patchedSlug };
        if (json.ContainsKey("body")) article = article with { Body = AdminPublishing.OptText(json, "body", 100000) ?? "" };
        if (json["section_id"] is { } sec && sec.GetValueKind() != JsonValueKind.Null)
        {
            var sectionId = AdminPublishing.Id(sec, "section_id");
            if (sectionId != article.SectionId)
            {
                if (Convert.ToInt32(await AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.help_sections WHERE id=@id;", null, ("id", sectionId)).ExecuteScalarAsync(ct)) != 1)
                    throw AdminPublishing.Bad("Unknown help centre section");
                article = article with { SectionId = sectionId, Position = Convert.ToInt32(await AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.help_articles WHERE section_id=@id;", null, ("id", sectionId)).ExecuteScalarAsync(ct)) };
            }
        }
        if (json.ContainsKey("published")) article = article with { Published = AdminPublishing.OptBool(json, "published") ?? article.Published };
        if (json.ContainsKey("promoted")) article = article with { Promoted = AdminPublishing.OptBool(json, "promoted") ?? article.Promoted };
        article = article with { UpdatedAt = DateTime.UtcNow };
        await using var update = AccountSql.Command(db, """
            UPDATE dbo.help_articles SET title=@title,slug=@slug,body=@body,section_id=@section,position=@position,published=@published,promoted=@promoted,updated_at=@updated WHERE id=@id;
            """, null, ("title", article.Title), ("slug", article.Slug), ("body", article.Body), ("section", article.SectionId), ("position", article.Position),
            ("published", article.Published), ("promoted", article.Promoted), ("updated", article.UpdatedAt), ("id", id));
        await update.ExecuteNonQueryAsync(ct);
        return Results.Json(ArticleJson(article, true, settings));
    });

    private static async Task<IResult> DeleteArticle(long id, SpacebarDatabase database, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        await using var db = await database.OpenAsync(ct);
        if (await AccountSql.Command(db, "DELETE dbo.help_articles WHERE id=@id;", null, ("id", id)).ExecuteNonQueryAsync(ct) == 0) throw AdminPublishing.Missing("Unknown help centre article");
        return Results.NoContent();
    });
}
