// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 "Server Guide" / guild-space home
// tab routes: src/api/routes/guilds/#guild_id/{space,new-member-*,resource-channels,incident-actions}.ts.
//
// This file is intentionally self-contained (its own Map wrapper + EF binding) rather than an
// extension of the GuildEndpoints partial class, so it can be wired into Program.cs with its own
// MapSpaceHome(app) call and never needs a concurrent edit to Guilds/GuildEndpoints.cs. It reuses
// the shared Guilds infrastructure (GuildRequest/GuildStore/GuildError/GuildInput/GuildPerm from
// Guilds/GuildStore.cs + ChannelAccess.cs) without modifying those files.
//
// Known simplifications vs. upstream (documented, not silently dropped):
//  - No gateway events are emitted by this slice (GUILD_UPDATE / GUILD_MEMBER_UPDATE need full
//    guild/member re-serialization helpers that live in other agents' owned files).
//  - guild-space widget image uploads and the "whiteboard" auto-created channel
//    (ensureGuildSpaceChannel) are not wired; custom_banner/image_text image values are stored
//    verbatim as the "hash" (no CDN upload pipeline exists for this slice).
//  - leaderboard/popular_games widget hydration returns well-shaped empty data: the underlying
//    upstream game-play-tracking tables (game_play_days, DetectableGames) do not exist here.
//  - PATCH /new-member-action/:channel_id does not flip Member.flags STARTED/COMPLETED bits
//    (Member entity is owned by another slice); only completion tracking + the 204 contract apply.
//  - PUT /incident-actions does not post a GUILD_INCIDENT_ALERT_MODE_* system message (Chat/ is
//    another agent's area); it does call Security/RaidProtection's existing public instance
//    methods (ResumeInvites/ResumeDms) to keep automatic raid-protection state in sync when a mod
//    manually clears a pause, without modifying Security/RaidProtection.cs.
using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static class SpaceHomeEndpoints
{
    private const string GuildPath = "/api/guilds/{guildId:long}";
    private static readonly JsonSerializerOptions SpaceHomeJsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly TimeSpan MaxIncidentPause = TimeSpan.FromHours(24);

    public static void MapSpaceHome(this WebApplication app)
    {
        Map(app, "GET", GuildPath + "/space", GetSpace);
        Map(app, "PUT", GuildPath + "/space", PutSpace);
        Map(app, "GET", GuildPath + "/space/settings", GetSpaceSettings);
        Map(app, "PATCH", GuildPath + "/space/settings", PatchSpaceSettings);
        Map(app, "GET", GuildPath + "/space/widgets/catalog", GetCatalog);
        Map(app, "GET", GuildPath + "/space/widgets/hydrate", GetHydrate);
        Map(app, "GET", GuildPath + "/new-member-actions", GetNewMemberActions);
        Map(app, "PATCH", GuildPath + "/new-member-actions/{channelId:long}", PatchNewMemberAction);
        Map(app, "POST", GuildPath + "/new-member-action/{channelId:long}", PostNewMemberAction);
        Map(app, "GET", GuildPath + "/new-member-welcome", GetNewMemberWelcome);
        Map(app, "PUT", GuildPath + "/new-member-welcome", PutNewMemberWelcome);
        Map(app, "PUT", GuildPath + "/resource-channels/{channelId:long}", PutResourceChannel);
        Map(app, "PUT", GuildPath + "/incident-actions", PutIncidentActions);
    }

    // ------------------------------------------------------------------
    // Request plumbing (mirrors GuildEndpoints.Map / GuildEfWrites, kept local so this file has no
    // dependency on Guilds/GuildEndpoints.cs internals).
    // ------------------------------------------------------------------

    private static class EfBound
    {
        internal const string ConnectionItem = "Spacebar.SpaceHome.Connection";
        internal const string TransactionItem = "Spacebar.SpaceHome.Transaction";
    }

    private static void Map(WebApplication app, string method, string path, Func<GuildRequest, Task<IResult>> handle)
    {
        app.MapMethods(path, [method], async (HttpContext context, SpacebarSessions sessions, SpacebarDatabase database,
            SpacebarSnowflake snowflakes, SpacebarEvents events, CancellationToken ct) =>
        {
            long? user = await sessions.FindUserAsync(context.Request.Headers.Authorization.ToString(), ct);
            if (user == null) return Results.Json(new { code = 0, message = "401: Unauthorized" }, statusCode: 401);
            try
            {
                await using var db = await database.OpenAsync(ct);
                await using var tx = method == "GET" ? null : (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                var request = new GuildRequest(context, new GuildStore(db, tx, ct), user.Value, snowflakes);
                context.Items[EfBound.ConnectionItem] = db;
                context.Items[EfBound.TransactionItem] = tx;
                var result = await handle(request);
                if (tx != null) await tx.CommitAsync(ct);
                foreach (var (recipient, name, data) in request.Events) events.PublishToUser(recipient, name, data);
                return result;
            }
            catch (GuildError error) { return error.Result; }
            catch (JsonException) { return GuildError.Invalid("JSON").Result; }
            catch (SqlException ex) when (ex.Number is 1205 or 2601 or 2627 or 547)
            {
                return Results.Json(new { code = 0, message = "Conflicting guild operation" }, statusCode: 409);
            }
        });
    }

    private static SpacebarDbContext Context(GuildRequest r)
    {
        var ctx = new SpacebarDbContext(new DbContextOptionsBuilder<SpacebarDbContext>()
            .UseSqlServer((SqlConnection)r.Http.Items[EfBound.ConnectionItem]!, contextOwnsConnection: false).UseSqlJson().Options);
        if (r.Http.Items[EfBound.TransactionItem] is SqlTransaction transaction) ctx.Database.UseTransaction(transaction);
        return ctx;
    }

    private static GuildError Invalid(string field, string message) => new(400, 50035, $"Invalid form body: {field}: {message}");

    private static string? Capped(string? value, int max, string field)
    {
        if (value != null && value.Length > max) throw Invalid(field, $"Must be {max} or fewer in length.");
        return value;
    }

    // ------------------------------------------------------------------
    // guild_space / widgets
    // ------------------------------------------------------------------

    private sealed record CatalogEntry(string Type, string Name, int MaxInstances, bool RequiresHydration);

    private static readonly CatalogEntry[] Catalog =
    [
        new("leaderboard", "Gaming Leaderboard", 1, true),
        new("popular_games", "Popular Games", 1, true),
        new("whiteboard", "Whiteboard", 1, false),
        new("image_text", "Image and Text", 3, false),
    ];

    private static CatalogEntry? CatalogOf(string type) => Catalog.FirstOrDefault(e => e.Type == type);

    private sealed class StoredWidget
    {
        public string Id { get; set; } = "";
        public string Type { get; set; } = "";
        public int Column { get; set; }
        public int Order { get; set; }
        public string? Title { get; set; }
        public string? Text { get; set; }
        public string? ImageHash { get; set; }
    }

    private static List<StoredWidget> DefaultWidgets() =>
    [
        new() { Id = "1", Type = "leaderboard", Column = 0, Order = 0 },
        new() { Id = "2", Type = "whiteboard", Column = 0, Order = 1 },
        new() { Id = "3", Type = "popular_games", Column = 1, Order = 0 },
    ];

    private static List<StoredWidget> Widgets(GuildSpaceSettings row) =>
        JsonSerializer.Deserialize<List<StoredWidget>>(row.WidgetsJson, SpaceHomeJsonOptions) ?? [];

    private static List<StoredWidget> Ordered(List<StoredWidget> widgets)
    {
        var columns = new List<(StoredWidget Widget, int Index)>[] { [], [] };
        for (int i = 0; i < widgets.Count; i++) columns[widgets[i].Column == 1 ? 1 : 0].Add((widgets[i], i));
        var result = new List<StoredWidget>();
        foreach (var column in columns)
        {
            var sorted = column.OrderBy(x => x.Widget.Order).ThenBy(x => x.Index).Select(x => x.Widget).ToList();
            for (int order = 0; order < sorted.Count; order++)
            {
                sorted[order].Order = order;
                result.Add(sorted[order]);
            }
        }
        return result;
    }

    private static GuildSpaceSettings DefaultSpaceRow(long gid) => new()
    {
        GuildId = gid,
        Enabled = true,
        PublishStatus = 0,
        WidgetsJson = JsonSerializer.Serialize(DefaultWidgets(), SpaceHomeJsonOptions)
    };

    private static Task<GuildSpaceSettings?> SpaceRowOrNull(SpacebarDbContext ctx, long gid, CancellationToken ct) =>
        ctx.GuildSpaceSettings.SingleOrDefaultAsync(x => x.GuildId == gid, ct);

    private static async Task<GuildSpaceSettings> SpaceRowForWrite(SpacebarDbContext ctx, long gid, CancellationToken ct)
    {
        var row = await SpaceRowOrNull(ctx, gid, ct);
        if (row != null) return row;
        row = DefaultSpaceRow(gid);
        ctx.GuildSpaceSettings.Add(row);
        return row;
    }

    private static object SerializeWidget(StoredWidget w)
    {
        var entry = CatalogOf(w.Type);
        object config = w.Type == "image_text"
            ? new Dictionary<string, object?> { ["type"] = "image_text", ["title"] = w.Title, ["text"] = w.Text, ["image_hash"] = w.ImageHash }
            : new Dictionary<string, object?> { ["type"] = w.Type };
        return new
        {
            id = w.Id,
            type = w.Type,
            position = new { column = w.Column, order = w.Order },
            config,
            requires_hydration = entry?.RequiresHydration ?? false,
            default_title = entry?.Name,
            locked = false
        };
    }

    private static object SerializeSpace(long gid, GuildSpaceSettings row) => new
    {
        guild_id = GuildInput.Snow(gid),
        channel_id = row.ChannelId is long c ? GuildInput.Snow(c) : null,
        header = new { custom_banner_hash = row.CustomBannerHash },
        widgets = Ordered(Widgets(row).Where(w => CatalogOf(w.Type) != null).ToList()).Select(SerializeWidget).ToList()
    };

    private static async Task<IResult> GetSpace(GuildRequest r)
    {
        long gid = r.Guild;
        var auth = await r.Authority(gid);
        var row = await SpaceRowOrNull(Context(r), gid, r.Http.RequestAborted) ?? DefaultSpaceRow(gid);
        bool canManage = (auth.Bits & GuildPerm.Guild) != 0;
        if (!(row.Enabled && (canManage || row.PublishStatus == 1))) throw new GuildError(404, 0, "Unknown Server Hub");
        return Results.Json(SerializeSpace(gid, row));
    }

    private static async Task<IResult> PutSpace(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Guild);
        var body = await r.Body();
        GuildInput.Only(body, "header", "widgets");
        if (!body.TryGetProperty("widgets", out var widgetsEl) || widgetsEl.ValueKind != JsonValueKind.Array || widgetsEl.GetArrayLength() > 12)
            throw Invalid("widgets", "Must be an array of 12 or fewer.");

        var ctx = Context(r);
        var existingRow = await SpaceRowOrNull(ctx, gid, r.Http.RequestAborted);
        var previousById = (existingRow != null ? Widgets(existingRow) : DefaultWidgets()).ToDictionary(w => w.Id);

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var widgets = new List<StoredWidget>();
        int index = 0;
        foreach (var item in widgetsEl.EnumerateArray())
        {
            string path = $"widgets.{index}";
            GuildInput.Only(item, "id", "type", "position", "config");
            if (!item.TryGetProperty("type", out var typeEl) || typeEl.ValueKind != JsonValueKind.String) throw Invalid(path + ".type", "Required.");
            string type = typeEl.GetString()!;
            var entry = CatalogOf(type) ?? throw Invalid(path, "This widget isn't available on this server.");
            counts[type] = counts.GetValueOrDefault(type) + 1;
            if (counts[type] > entry.MaxInstances)
                throw Invalid(path, entry.MaxInstances == 1 ? "You can only add this widget once." : $"You can add this widget up to {entry.MaxInstances} times.");
            if (!item.TryGetProperty("position", out var posEl) || posEl.ValueKind != JsonValueKind.Object) throw Invalid(path + ".position", "Required.");
            int column = posEl.TryGetProperty("column", out var colEl) ? GuildInput.Number(colEl, path + ".position.column", 0, 1) : 0;
            int order = posEl.TryGetProperty("order", out var ordEl) ? GuildInput.Number(ordEl, path + ".position.order", 0, 99) : 0;
            string? incomingId = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
            var existingWidget = incomingId != null && previousById.TryGetValue(incomingId, out var prev) && prev.Type == type && used.Add(prev.Id) ? prev : null;
            string id = existingWidget?.Id ?? GuildInput.Snow(r.Next());
            used.Add(id);
            var widget = new StoredWidget { Id = id, Type = type, Column = column, Order = order };
            if (type == "image_text")
            {
                string? title = null, text = null, imageHash = existingWidget?.ImageHash;
                if (item.TryGetProperty("config", out var cfg) && cfg.ValueKind == JsonValueKind.Object)
                {
                    if (cfg.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String) title = Trim(t.GetString(), 100);
                    if (cfg.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.String) text = Trim(tx.GetString(), 500);
                    if (cfg.TryGetProperty("image", out var img))
                    {
                        // Simplified: no CDN upload pipeline for this slice. A non-null string is
                        // stored verbatim (truncated) as the "hash"; null clears it.
                        if (img.ValueKind == JsonValueKind.Null) imageHash = null;
                        else if (img.ValueKind == JsonValueKind.String) imageHash = Trim(img.GetString(), 128);
                    }
                }
                if (string.IsNullOrEmpty(text) && string.IsNullOrEmpty(imageHash)) throw Invalid(path, "Add some text or an image.");
                widget.Title = title; widget.Text = text; widget.ImageHash = imageHash;
            }
            widgets.Add(widget);
            index++;
        }

        var row = await SpaceRowForWrite(ctx, gid, r.Http.RequestAborted);
        if (body.TryGetProperty("header", out var header) && header.ValueKind == JsonValueKind.Object && header.TryGetProperty("custom_banner", out var banner))
        {
            if (banner.ValueKind == JsonValueKind.Null) row.CustomBannerHash = null;
            else if (banner.ValueKind == JsonValueKind.String) row.CustomBannerHash = Trim(banner.GetString(), 128);
            else throw Invalid("header.custom_banner", "Must be a string or null.");
        }
        row.WidgetsJson = JsonSerializer.Serialize(Ordered(widgets), SpaceHomeJsonOptions);
        await ctx.SaveChangesAsync(r.Http.RequestAborted);
        return Results.Json(SerializeSpace(gid, row));
    }

    private static string? Trim(string? value, int max)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) ? null : (text.Length > max ? text[..max] : text);
    }

    private static async Task<IResult> GetSpaceSettings(GuildRequest r)
    {
        await r.Authority(r.Guild, GuildPerm.Guild);
        var row = await SpaceRowOrNull(Context(r), r.Guild, r.Http.RequestAborted) ?? DefaultSpaceRow(r.Guild);
        return Results.Json(new { enabled = row.Enabled, publish_status = row.PublishStatus });
    }

    private static async Task<IResult> PatchSpaceSettings(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Guild);
        var body = await r.Body();
        GuildInput.Only(body, "enabled", "publish_status");
        var ctx = Context(r);
        var row = await SpaceRowForWrite(ctx, gid, r.Http.RequestAborted);
        if (body.TryGetProperty("enabled", out var enabled)) row.Enabled = GuildInput.Bool(enabled, "enabled");
        if (body.TryGetProperty("publish_status", out var status)) row.PublishStatus = GuildInput.Number(status, "publish_status", 0, 1);
        if (!row.Enabled) row.PublishStatus = 0;
        await ctx.SaveChangesAsync(r.Http.RequestAborted);
        return Results.Json(new { enabled = row.Enabled, publish_status = row.PublishStatus });
    }

    private static async Task<IResult> GetCatalog(GuildRequest r)
    {
        await r.Authority(r.Guild, GuildPerm.Guild);
        return Results.Json(new
        {
            widgets = Catalog.Select(e => new
            {
                type = e.Type,
                name = e.Name,
                max_instances = e.MaxInstances,
                boost_price = 0,
                powerup_sku_id = (string?)null,
                locked = false,
                assets = new { catalog_image_static_url = $"/assets/guild-space/{e.Type}.svg", catalog_image_animated_url = (string?)null }
            })
        });
    }

    private static async Task<IResult> GetHydrate(GuildRequest r)
    {
        long gid = r.Guild;
        var auth = await r.Authority(gid);
        var row = await SpaceRowOrNull(Context(r), gid, r.Http.RequestAborted) ?? DefaultSpaceRow(gid);
        // discord-oss space/widgets/hydrate.ts:18 hides a disabled/unpublished hub behind 404,
        // exactly like GetSpace above (MANAGE_GUILD bypasses the publish check).
        if (!(row.Enabled && ((auth.Bits & GuildPerm.Guild) != 0 || row.PublishStatus == 1)))
            throw new GuildError(404, 0, "Unknown Server Hub");
        string query = r.Http.Request.Query["widget_ids"].ToString();
        var ids = (string.IsNullOrEmpty(query) ? [] : query.Split(','))
            .Where(id => id.Length is > 0 and <= 20 && id.All(char.IsAsciiDigit))
            .Take(12)
            .ToHashSet(StringComparer.Ordinal);
        // Out-of-scope simplification (see file header): real leaderboard/popular-games hydration
        // needs upstream's game-play-tracking subsystem, absent here. Shape-correct empty data only.
        var hydrated = Widgets(row)
            .Where(w => ids.Contains(w.Id) && (CatalogOf(w.Type)?.RequiresHydration ?? false))
            .Select(w => new
            {
                id = w.Id,
                data = w.Type == "leaderboard"
                    ? (object)new { stat = 2, next_stat = 1, week_start_ts = 0L, day_pt = "", computed_at = DateTime.UtcNow.ToString("O"), entries = Array.Empty<object>() }
                    : new { games = Array.Empty<object>(), user_ids = Array.Empty<string>(), total_users = 0, total_games = 0 }
            })
            .ToList();
        return Results.Json(new { widgets = hydrated });
    }

    // ------------------------------------------------------------------
    // guild_home_settings: new-member welcome, new-member actions, resource channels
    // ------------------------------------------------------------------

    private sealed class WelcomeMessage
    {
        public List<string> AuthorIds { get; set; } = [];
        public string Message { get; set; } = "";
    }

    private sealed class StoredHomeItem
    {
        public string ChannelId { get; set; } = "";
        public string? Title { get; set; }
        public string? Description { get; set; }
        public string? Icon { get; set; }
        public JsonElement? Emoji { get; set; }
    }

    private static GuildHomeSettings DefaultHomeRow(long gid) => new() { GuildId = gid };

    private static Task<GuildHomeSettings?> HomeRowOrNull(SpacebarDbContext ctx, long gid, CancellationToken ct) =>
        ctx.GuildHomeSettings.SingleOrDefaultAsync(x => x.GuildId == gid, ct);

    private static async Task<GuildHomeSettings> HomeRowForWrite(SpacebarDbContext ctx, long gid, CancellationToken ct)
    {
        var row = await HomeRowOrNull(ctx, gid, ct);
        if (row != null) return row;
        row = DefaultHomeRow(gid);
        ctx.GuildHomeSettings.Add(row);
        return row;
    }

    private static WelcomeMessage Welcome(GuildHomeSettings home) =>
        JsonSerializer.Deserialize<WelcomeMessage>(home.WelcomeMessageJson, SpaceHomeJsonOptions) ?? new();

    private static List<StoredHomeItem> Actions(GuildHomeSettings home) =>
        JsonSerializer.Deserialize<List<StoredHomeItem>>(home.NewMemberActionsJson, SpaceHomeJsonOptions) ?? [];

    private static List<StoredHomeItem> Resources(GuildHomeSettings home) =>
        JsonSerializer.Deserialize<List<StoredHomeItem>>(home.ResourceChannelsJson, SpaceHomeJsonOptions) ?? [];

    private static object SerializeHomeItem(StoredHomeItem item) => new
    {
        channel_id = item.ChannelId,
        title = item.Title,
        description = item.Description,
        icon = item.Icon,
        emoji = item.Emoji
    };

    private static object SerializeHome(long gid, GuildHomeSettings home)
    {
        var welcome = Welcome(home);
        return new
        {
            guild_id = GuildInput.Snow(gid),
            enabled = home.Enabled,
            welcome_message = new { author_ids = welcome.AuthorIds, message = welcome.Message },
            new_member_actions = Actions(home).Select(SerializeHomeItem).ToList(),
            resource_channels = Resources(home).Select(SerializeHomeItem).ToList()
        };
    }

    // Shared by new_member_actions/resource_channels (identical caps.ts shape: channel_id, title,
    // description, icon, emoji). Caps match src/api/util/utility/fieldCaps.ts newMemberWelcomeCaps.
    private static async Task<List<StoredHomeItem>> ParseHomeItems(SpacebarDbContext ctx, long gid, JsonElement el, int max, string field, CancellationToken ct)
    {
        if (el.ValueKind != JsonValueKind.Array || el.GetArrayLength() > max) throw Invalid(field, $"Must be an array of {max} or fewer.");
        var result = new List<StoredHomeItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int index = 0;
        foreach (var item in el.EnumerateArray())
        {
            string path = $"{field}.{index}";
            if (item.ValueKind != JsonValueKind.Object) throw Invalid(path, "Must be an object.");
            if (!item.TryGetProperty("channel_id", out var idEl)) throw Invalid(path + ".channel_id", "Required.");
            long channelId = GuildInput.Id(idEl, path + ".channel_id");
            string channelIdStr = GuildInput.Snow(channelId);
            if (!seen.Add(channelIdStr)) throw Invalid(path + ".channel_id", "Duplicate channel.");
            if (!await ctx.Channels.AnyAsync(c => c.Id == channelId && c.GuildId == gid, ct)) throw GuildError.Channel();
            var stored = new StoredHomeItem { ChannelId = channelIdStr };
            if (item.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String) stored.Title = Capped(titleEl.GetString(), 60, path + ".title");
            if (item.TryGetProperty("description", out var descEl) && descEl.ValueKind == JsonValueKind.String) stored.Description = Capped(descEl.GetString(), 200, path + ".description");
            if (item.TryGetProperty("icon", out var iconEl) && iconEl.ValueKind == JsonValueKind.String) stored.Icon = Capped(iconEl.GetString(), 64, path + ".icon");
            if (item.TryGetProperty("emoji", out var emojiEl) && emojiEl.ValueKind == JsonValueKind.Object)
            {
                if (emojiEl.TryGetProperty("id", out var eid) && eid.ValueKind == JsonValueKind.String) Capped(eid.GetString(), 20, path + ".emoji.id");
                if (emojiEl.TryGetProperty("name", out var ename) && ename.ValueKind == JsonValueKind.String) Capped(ename.GetString(), 32, path + ".emoji.name");
                stored.Emoji = emojiEl.Clone();
            }
            result.Add(stored);
            index++;
        }
        return result;
    }

    // discord-oss getPermission throws UNKNOWN_MEMBER (404) for a non-member on these routes.
    private static async Task RequireMember(GuildRequest r, long gid)
    {
        if (await r.Db.Scalar("SELECT 1 FROM dbo.members WHERE guild_id=@g AND id=@u", ("g", gid), ("u", r.User)) is null)
            throw GuildError.Member();
    }

    private static async Task<IResult> GetNewMemberWelcome(GuildRequest r)
    {
        long gid = r.Guild;
        await RequireMember(r, gid);
        await r.Authority(gid);
        var home = await HomeRowOrNull(Context(r), gid, r.Http.RequestAborted) ?? DefaultHomeRow(gid);
        return Results.Json(SerializeHome(gid, home));
    }

    private static async Task<IResult> PutNewMemberWelcome(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Guild);
        var body = await r.Body();
        GuildInput.Only(body, "enabled", "welcome_message", "new_member_actions", "resource_channels");
        var ctx = Context(r);
        var home = await HomeRowForWrite(ctx, gid, r.Http.RequestAborted);

        if (body.TryGetProperty("enabled", out var enabledEl)) home.Enabled = GuildInput.Bool(enabledEl, "enabled");

        if (body.TryGetProperty("welcome_message", out var messageEl) && messageEl.ValueKind == JsonValueKind.Object)
        {
            var message = Welcome(home);
            if (messageEl.TryGetProperty("author_ids", out var authorsEl))
            {
                if (authorsEl.ValueKind != JsonValueKind.Array || authorsEl.GetArrayLength() > 10)
                    throw Invalid("welcome_message.author_ids", "Must be an array of 10 or fewer.");
                message.AuthorIds = authorsEl.EnumerateArray()
                    .Select(a => Capped(GuildInput.Snow(GuildInput.Id(a, "welcome_message.author_ids")), 20, "welcome_message.author_ids")!)
                    .ToList();
            }
            if (messageEl.TryGetProperty("message", out var textEl) && textEl.ValueKind == JsonValueKind.String)
                message.Message = Capped(textEl.GetString(), 300, "welcome_message.message") ?? "";
            home.WelcomeMessageJson = JsonSerializer.Serialize(message, SpaceHomeJsonOptions);
        }

        if (body.TryGetProperty("new_member_actions", out var actionsEl))
            home.NewMemberActionsJson = JsonSerializer.Serialize(await ParseHomeItems(ctx, gid, actionsEl, 5, "new_member_actions", r.Http.RequestAborted), SpaceHomeJsonOptions);

        if (body.TryGetProperty("resource_channels", out var resourcesEl))
            home.ResourceChannelsJson = JsonSerializer.Serialize(await ParseHomeItems(ctx, gid, resourcesEl, 7, "resource_channels", r.Http.RequestAborted), SpaceHomeJsonOptions);

        await ctx.SaveChangesAsync(r.Http.RequestAborted);
        return Results.Json(SerializeHome(gid, home));
    }

    private static async Task<IResult> GetNewMemberActions(GuildRequest r)
    {
        long gid = r.Guild;
        await RequireMember(r, gid);
        await r.Authority(gid);
        var ctx = Context(r);
        var home = await HomeRowOrNull(ctx, gid, r.Http.RequestAborted);
        var actionChannels = (home != null ? Actions(home) : []).Select(a => a.ChannelId).ToHashSet(StringComparer.Ordinal);
        var completed = await ctx.GuildMemberHomeActions.Where(x => x.GuildId == gid && x.UserId == r.User).Select(x => x.ChannelId).ToListAsync(r.Http.RequestAborted);
        var channelActions = completed.Select(GuildInput.Snow).Where(actionChannels.Contains)
            .ToDictionary(id => id, _ => (object)new { completed = true });
        return Results.Json(new { channel_actions = channelActions });
    }

    private static async Task<IResult> PatchNewMemberAction(GuildRequest r)
    {
        long gid = r.Guild, channelId = r.Id("channelId");
        await r.Authority(gid, GuildPerm.Guild);
        var body = await r.Body();
        GuildInput.Only(body, "emoji", "icon");
        bool hasEmoji = body.TryGetProperty("emoji", out var emojiEl);
        bool hasIcon = body.TryGetProperty("icon", out var iconEl);
        if (hasIcon && iconEl.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) throw Invalid("icon", "Must be a string or null.");
        if (hasEmoji && emojiEl.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null)) throw Invalid("emoji", "Must be an object or null.");

        var ctx = Context(r);
        var home = await HomeRowForWrite(ctx, gid, r.Http.RequestAborted);
        var actions = Actions(home);
        string channelIdStr = GuildInput.Snow(channelId);
        var action = actions.FirstOrDefault(a => a.ChannelId == channelIdStr) ?? throw GuildError.Channel();
        if (hasEmoji)
        {
            action.Emoji = emojiEl.ValueKind == JsonValueKind.Null ? null : emojiEl.Clone();
            action.Icon = null;
        }
        else if (hasIcon)
        {
            action.Icon = iconEl.ValueKind == JsonValueKind.Null ? null : Capped(iconEl.GetString(), 64, "icon");
            action.Emoji = null;
        }
        home.NewMemberActionsJson = JsonSerializer.Serialize(actions, SpaceHomeJsonOptions);
        await ctx.SaveChangesAsync(r.Http.RequestAborted);
        return Results.Json(SerializeHomeItem(action));
    }

    private const int StartedHomeActions = 1 << 5;
    private const int CompletedHomeActions = 1 << 6;

    private static async Task<IResult> PostNewMemberAction(GuildRequest r)
    {
        long gid = r.Guild, channelId = r.Id("channelId");
        await RequireMember(r, gid);
        await r.Authority(gid);
        var ct = r.Http.RequestAborted;
        var ctx = Context(r);
        var home = await HomeRowOrNull(ctx, gid, ct);
        var actions = (home != null ? Actions(home) : []).Select(a => a.ChannelId).ToList();
        string channel = GuildInput.Snow(channelId);
        if (!actions.Contains(channel)) throw GuildError.Channel();
        var member = await ctx.Members.FirstOrDefaultAsync(m => m.GuildId == gid && m.Id == r.User, ct) ?? throw GuildError.Member();
        var completed = (await ctx.GuildMemberHomeActions.Where(x => x.GuildId == gid && x.UserId == r.User)
                .Select(x => x.ChannelId).ToListAsync(ct))
            .Select(GuildInput.Snow).Where(actions.Contains).Append(channel).Distinct().ToList();
        // discord-oss new-member-action/#channel_id.ts: STARTED_HOME_ACTIONS (1<<5) always,
        // COMPLETED_HOME_ACTIONS (1<<6) once every configured action is acknowledged.
        int flags = member.Flags | StartedHomeActions | (actions.All(completed.Contains) ? CompletedHomeActions : 0);
        bool already = await ctx.GuildMemberHomeActions.AnyAsync(x => x.GuildId == gid && x.UserId == r.User && x.ChannelId == channelId, ct);
        if (already && flags == member.Flags) return Results.NoContent();
        if (!already)
            ctx.GuildMemberHomeActions.Add(new GuildMemberHomeAction { GuildId = gid, UserId = r.User, ChannelId = channelId, CompletedAt = DateTime.UtcNow });
        bool changed = flags != member.Flags;
        // ExecuteUpdate keeps the members UPDATE out of EF's tracked SaveChanges: dbo.members carries
        // image-sweep triggers, and an OUTPUT clause on a triggered table is rejected by SQL Server.
        if (changed)
            await ctx.Members.Where(m => m.GuildId == gid && m.Id == r.User)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.Flags, flags), ct);
        await ctx.SaveChangesAsync(ct);
        if (changed)
        {
            var row = await GuildEndpoints.MemberRow(r, gid, r.User);
            if (row["roles"] is JsonElement roles && roles.ValueKind == JsonValueKind.Array)
                row["roles"] = roles.EnumerateArray().Select(x => x.GetString()!).Where(x => x != GuildInput.Snow(gid)).ToArray();
            r.Emit(await r.Audience(gid), "GUILD_MEMBER_UPDATE", row);
        }
        return Results.NoContent();
    }

    private static async Task<IResult> PutResourceChannel(GuildRequest r)
    {
        long gid = r.Guild, channelId = r.Id("channelId");
        await r.Authority(gid, GuildPerm.Guild);
        var body = await r.Body();
        GuildInput.Only(body, "icon");
        string? icon = null;
        bool hasIcon = body.TryGetProperty("icon", out var iconEl);
        if (hasIcon)
        {
            if (iconEl.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) throw Invalid("icon", "Must be a string or null.");
            icon = iconEl.ValueKind == JsonValueKind.Null ? null : Capped(iconEl.GetString(), 64, "icon");
        }

        var ctx = Context(r);
        var home = await HomeRowForWrite(ctx, gid, r.Http.RequestAborted);
        var resources = Resources(home);
        string channelIdStr = GuildInput.Snow(channelId);
        var resource = resources.FirstOrDefault(x => x.ChannelId == channelIdStr) ?? throw GuildError.Channel();
        resource.Icon = icon;
        if (icon != null) resource.Emoji = null;
        home.ResourceChannelsJson = JsonSerializer.Serialize(resources, SpaceHomeJsonOptions);
        await ctx.SaveChangesAsync(r.Http.RequestAborted);
        return Results.Json(SerializeHomeItem(resource));
    }

    // ------------------------------------------------------------------
    // guild_incident_actions: mod-triggered invite/DM lockdown pauses
    // ------------------------------------------------------------------

    private static async Task<IResult> PutIncidentActions(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Guild);
        var body = await r.Body();
        GuildInput.Only(body, "invites_disabled_until", "dms_disabled_until", "lockdown_duration_hours");
        DateTime now = DateTime.UtcNow;

        DateTime? ParsePause(string field)
        {
            if (!body.TryGetProperty(field, out var el) || el.ValueKind == JsonValueKind.Null) return null;
            if (el.ValueKind != JsonValueKind.String || !DateTimeOffset.TryParse(el.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                throw Invalid(field, "Invalid ISO8601 timestamp.");
            var utc = parsed.UtcDateTime;
            if (utc > now + MaxIncidentPause + TimeSpan.FromMinutes(1)) throw Invalid(field, "Pauses can last at most 24 hours.");
            return utc <= now ? null : utc;
        }

        var invitesUntil = ParsePause("invites_disabled_until");
        var dmsUntil = ParsePause("dms_disabled_until");
        int? lockdownHours = null;
        if (body.TryGetProperty("lockdown_duration_hours", out var hoursEl) && hoursEl.ValueKind != JsonValueKind.Null)
            lockdownHours = GuildInput.Number(hoursEl, "lockdown_duration_hours", 0, 24);

        var ctx = Context(r);
        var row = await ctx.GuildIncidentActions.SingleOrDefaultAsync(x => x.GuildId == gid, r.Http.RequestAborted);
        bool wasInvitesLocked = row?.InvitesDisabledUntil is DateTime iu && iu > now;
        bool wasDmsLocked = row?.DmsDisabledUntil is DateTime du && du > now;
        if (row == null)
        {
            row = new GuildIncidentActions { GuildId = gid };
            ctx.GuildIncidentActions.Add(row);
        }
        row.InvitesDisabledUntil = invitesUntil;
        row.DmsDisabledUntil = dmsUntil;
        row.LockdownDurationHours = invitesUntil != null || dmsUntil != null ? lockdownHours : null;
        await ctx.SaveChangesAsync(r.Http.RequestAborted);

        // discord-oss incident-actions.ts: Guild.emitUpdate, then a GUILD_INCIDENT_ALERT_MODE_*
        // system message in safetyChannelId(guild) whenever a pause is active or one just ended.
        r.Emit(await r.Audience(gid), "GUILD_UPDATE", new
        {
            id = GuildInput.Snow(gid),
            incidents_data = new
            {
                invites_disabled_until = invitesUntil,
                dms_disabled_until = dmsUntil,
                dm_spam_detected_at = row.DmSpamDetectedAt,
                raid_detected_at = row.RaidDetectedAt,
                lockdown_duration_hours = row.LockdownDurationHours
            }
        });
        DateTime? until = invitesUntil == null ? dmsUntil : dmsUntil == null ? invitesUntil : (invitesUntil > dmsUntil ? invitesUntil : dmsUntil);
        var safetyChannel = await r.Db.Scalar("""
            SELECT COALESCE(g.safety_alerts_channel_id,g.public_updates_channel_id) FROM dbo.guilds g
            JOIN dbo.channels c ON c.id=COALESCE(g.safety_alerts_channel_id,g.public_updates_channel_id) AND c.guild_id=g.id
            WHERE g.id=@g
            """, ("g", gid));
        if (safetyChannel is long alertChannel && (until != null || wasInvitesLocked || wasDmsLocked))
            await PostIncidentSystemMessage(r, gid, alertChannel, until);

        // Surgical interaction with Security/RaidProtection (documented in the file header): clearing
        // a manual pause here also clears any automatic raid-triggered pause, via RaidProtection's
        // existing public instance methods. Security/RaidProtection.cs itself is not modified.
        var raidProtection = r.Http.RequestServices.GetRequiredService<RaidProtection>();
        if (invitesUntil == null && wasInvitesLocked) raidProtection.ResumeInvites(gid);
        if (dmsUntil == null && wasDmsLocked) raidProtection.ResumeDms(gid);

        return Results.Json(new
        {
            invites_disabled_until = invitesUntil?.ToString("O"),
            dms_disabled_until = dmsUntil?.ToString("O"),
            dm_spam_detected_at = row.DmSpamDetectedAt?.ToString("O"),
            raid_detected_at = row.RaidDetectedAt?.ToString("O"),
            lockdown_duration_hours = row.LockdownDurationHours
        });
    }

    // MessageType.GUILD_INCIDENT_ALERT_MODE_ENABLED=36 / DISABLED=37 (discord-oss
    // schemas/api/messages/Message.ts); the content is the pause expiry (or empty on clear).
    private static async Task PostIncidentSystemMessage(GuildRequest r, long gid, long channel, DateTime? until)
    {
        long id = r.Next();
        DateTime timestamp = DateTime.UtcNow;
        int type = until != null ? 36 : 37;
        string content = until?.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) ?? "";
        await r.Db.Write("""
            INSERT dbo.messages(id,channel_id,guild_id,author_id,type,content,[timestamp],embeds,reactions,mention_everyone,tts)
            VALUES(@id,@c,@g,@u,@t,@content,@ts,N'[]',N'[]',0,0);
            UPDATE dbo.channels SET last_message_id=@id WHERE id=@c AND (last_message_id IS NULL OR last_message_id<@id)
            """, ("id", id), ("c", channel), ("g", gid), ("u", r.User), ("t", type), ("content", content), ("ts", timestamp));
        var authorJson = await r.Db.Scalar("""
            SELECT (SELECT CONVERT(varchar(20),id) id,username,discriminator,avatar,public_flags,bot
              FROM dbo.users WHERE id=@u FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER)
            """, ("u", r.User));
        object author = authorJson is string json ? JsonSerializer.Deserialize<JsonElement>(json) : new { id = GuildInput.Snow(r.User) };
        r.Emit(await r.Audience(gid, channel), "MESSAGE_CREATE", new
        {
            id = GuildInput.Snow(id), channel_id = GuildInput.Snow(channel), guild_id = GuildInput.Snow(gid),
            author, type, content, timestamp = timestamp.ToString("O"), embeds = Array.Empty<object>(),
            attachments = Array.Empty<object>(), mentions = Array.Empty<object>(), mention_roles = Array.Empty<object>(),
            mention_everyone = false, tts = false, pinned = false, flags = 0,
            components = Array.Empty<object>(), reactions = Array.Empty<object>()
        });
    }
}
