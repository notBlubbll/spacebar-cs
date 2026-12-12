// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 official communications:
//   /api/admin/announcements                 GET, POST          + DELETE /{announcementId}, PATCH /official
//   /api/admin/conversations                 GET                + GET, POST /{userId}
// Ported from src/api/routes/admin/{announcements,conversations}/** and
// src/api/util/utility/{announcementDelivery,announcements,systemAccounts}.ts (all OPERATOR-only upstream).
//
// How delivery works here. Upstream keeps an "announcements" row plus one
// "announcement_deliveries" row per recipient, which a 5-second worker drains through
// sendSystemDM("official", user, {...}) -- an end-to-end-encrypted DM whose plaintext only the
// recipient's browsers hold. This port's DM pipeline is not end-to-end encrypted, so:
//   * the spool is Database/0023_official_delivery.sql (dbo.announcement_deliveries), same states;
//   * a system DM is created and posted exactly the way the chat module does it for every DM
//     (Chat/DirectMessages.cs OpenDm: dbo.channels type 1 + dbo.recipients; Chat/MessageWrites.cs:
//     dbo.messages + channels.last_message_id; SpacebarEvents CHANNEL_CREATE / MESSAGE_CREATE);
//   * the text is stored plain rather than as an E2EE payload, and attachments are spooled
//     plain under the media root (Admin/AdminAnnouncementsSpool.cs) instead of being sealed to
//     the official account's E2EE identity.
// See .opencode-findings/admin-content-implementation.md. The worker is Admin/OfficialDeliveryWorker.cs.
//
// Auth convention mirrors Community/AdminAutomod.cs: InstanceEndpoints.RequireSession plus an OPERATOR
// rights filter returning {code:50013,message:"Missing Permissions"}.
using System.ComponentModel.DataAnnotations.Schema;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class OfficialCommunications
{
    public static void MapOfficialCommunications(this WebApplication app)
    {
        var announcements = app.MapGroup("/api/admin/announcements").AddEndpointFilter(InstanceEndpoints.RequireSession);
        var conversations = app.MapGroup("/api/admin/conversations").AddEndpointFilter(InstanceEndpoints.RequireSession);

        announcements.MapGet("/", ListAnnouncements).AddEndpointFilter(AdminPublishing.RequireOperator);
        announcements.MapPost("/", CreateAnnouncement).AddEndpointFilter(AdminPublishing.RequireOperator);
        // "official" is a literal segment; the {announcementId:long} constraint can never match it.
        announcements.MapPatch("/official", PatchOfficial).AddEndpointFilter(AdminPublishing.RequireOperator);
        // Editing is a native extension (upstream only creates and deletes); both the collection
        // form with an id in the payload and the resource form are accepted.
        announcements.MapPatch("/{announcementId:long}", UpdateAnnouncement).AddEndpointFilter(AdminPublishing.RequireOperator);
        announcements.MapPatch("/", UpdateAnnouncementRoot).AddEndpointFilter(AdminPublishing.RequireOperator);
        announcements.MapDelete("/{announcementId:long}", DeleteAnnouncement).AddEndpointFilter(AdminPublishing.RequireOperator);

        conversations.MapGet("/", ListConversations).AddEndpointFilter(AdminPublishing.RequireOperator);
        conversations.MapGet("/{userId:long}", GetConversation).AddEndpointFilter(AdminPublishing.RequireOperator);
        conversations.MapPost("/{userId:long}", SendConversationMessage).AddEndpointFilter(AdminPublishing.RequireOperator);
    }

    // ========================================================================
    // The official system account (systemAccounts.ts getSystemAccount("official"))
    // ========================================================================
    /// <summary>UserFlags.FLAGS.SYSTEM (1 &lt;&lt; 13): the private marker naming a server-owned account.</summary>
    internal const long SystemMarker = 1L << 13;
    private const string OfficialUsername = "official";
    /// <summary>Upstream SYSTEM_RIGHTS: SEND_MESSAGES (25) | SELF_ADD_REACTIONS (21) | BYPASS_RATE_LIMITS (9), nothing else.</summary>
    private const long SystemRights = (1L << 25) | (1L << 21) | (1L << 9);
    internal const int AnnouncementMaxBytes = 10 * 1024 * 1024;
    internal const int MaxSelectedRecipients = 100;
    /// <summary>Upstream STAFF_RIGHTS_MASK = 1 + 4 + 128 (OPERATOR | MANAGE_GUILDS | MANAGE_USERS).</summary>
    private const long StaffRightsMask = 1 + 4 + 128;

    internal sealed record OfficialAccount(long Id, string Username, string Discriminator, string? GlobalName, string? Avatar);

    /// <summary>serializeOfficial: the five fields the admin panel shows for a system account.</summary>
    private static object OfficialJson(OfficialAccount account) => new
    {
        id = AccountSql.Id(account.Id), username = account.Username, discriminator = account.Discriminator,
        global_name = account.GlobalName, avatar = account.Avatar,
    };

    /// <summary>
    /// Find the oldest account named "official" with the SYSTEM marker, or create it. Created without an email
    /// and without a password hash, so nobody can sign in as it. `global_name` follows the instance name.
    /// Serialized with an application lock so two first-time callers cannot both create it.
    /// </summary>
    internal static async Task<OfficialAccount> GetOfficialAccount(SqlConnection db, string instanceName, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        var existing = await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking()
            .Where(u => u.Username == OfficialUsername && !u.Bot && (u.Flags & SystemMarker) != 0)
            .OrderBy(u => u.CreatedAt).ThenBy(u => u.Id)
            .Select(u => new { u.Id, u.Username, u.Discriminator, GlobalName = EF.Functions.JsonValue(u.Data, "$.global_name"), u.Avatar })
            .FirstOrDefaultAsync(ct));
        if (existing != null) return new OfficialAccount(existing.Id, existing.Username, existing.Discriminator, existing.GlobalName, existing.Avatar);

        var id = snowflakes.Next();
        var created = false;
        await using (var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct))
        {
            await using (var ctx = EfAdminReads.Bound(db, tx))
            {
                // Same participant-set lock idea as Chat/DirectMessages.cs OpenDm: hold it until the row is committed.
                if (await ctx.Database.AcquireAppLockAsync("spacebar:system-account:official", AppLockMode.Exclusive, AppLockOwner.Transaction, 10_000, ct) < 0)
                {
                    await tx.RollbackAsync(ct);
                    throw new AdminPublishing.SiteError(503, "Could not acquire the system-account lock; retry");
                }
                // TOP (1) without an ORDER BY: any locked row is enough; the read below orders the account.
                var already = await ctx.Users.WithHints("UPDLOCK", "HOLDLOCK").AsNoTracking()
                    .Where(u => u.Username == OfficialUsername && !u.Bot && (u.Flags & SystemMarker) != 0)
                    .Select(u => (long?)u.Id)
                    .FirstOrDefaultAsync(ct);
                if (already is null)
                {
                    // A settings row is created first (user_settings.index is NEXT VALUE FOR, read back by EF).
                    var setting = new Data.Entities.UserSetting { Locale = "en-US", Theme = "dark", Status = "online" };
                    ctx.UserSettings.Add(setting);
                    await ctx.SaveChangesAsync(ct);
                    // data = {hash: null, valid_tokens_since}: no hash means no password, exactly like upstream's system accounts.
                    // PrideBadges/Fingerprints/ProfileWidgets must be JSON arrays; the column CHECKs reject "".
                    var data = JsonSerializer.Serialize(new { hash = (string?)null, global_name = instanceName, valid_tokens_since = "2026-01-01T00:00:00.000Z" });
                    ctx.Users.Add(new Data.Entities.User
                    {
                        Id = id, Username = OfficialUsername, Discriminator = "0", Data = data, Fingerprints = "[]",
                        SettingsIndex = setting.Index, CreatedAt = DateTime.UtcNow, Rights = SystemRights,
                        Premium = false, PremiumType = 0, Verified = true, Desktop = false, Mobile = false, Bot = false,
                        Bio = "", System = true, NsfwAllowed = false, MfaEnabled = false, WebauthnEnabled = false,
                        Disabled = false, Deleted = false, Flags = SystemMarker, PublicFlags = 0, PurchasedFlags = 0,
                        PremiumUsageFlags = 0, PrideBadges = "[]", ProfileWidgets = "[]",
                    });
                    await ctx.SaveChangesAsync(ct);
                    created = true;
                }
            }
            await tx.CommitAsync(ct);
        }
        if (!created) return await GetOfficialAccount(db, instanceName, snowflakes, ct);
        return new OfficialAccount(id, OfficialUsername, "0", instanceName, null);
    }

    // ========================================================================
    // Shared request helpers
    // ========================================================================
    private static IResult Error(int status, string message) => status == 404
        ? Results.Json(new { message, code = 404 }, statusCode: 404)
        : Results.Json(new { code = 50035, message }, statusCode: status);

    private static JsonObject ParseBody(JsonElement body)
    {
        if (JsonNode.Parse(body.GetRawText()) is JsonObject json) return json;
        throw new AdminPublishing.SiteError(400, "Expected a JSON object");
    }

    private static string? OptionalText(JsonObject body, string key, int max)
    {
        if (body[key] is not { } node || node.GetValueKind() == JsonValueKind.Null) return null;
        if (node is not JsonValue v || !v.TryGetValue<string>(out var s)) throw AdminPublishing.Bad($"{key} must be a string");
        if (s.Length > max) throw AdminPublishing.Bad($"{key} must be at most {max} characters");
        return s;
    }

    /// <summary>min(4000, limits.message.maxCharacters), read from dbo.config the same way Chat/ChatPolicy.cs does.</summary>
    internal static async Task<int> MaxCharacters(SqlConnection db, CancellationToken ct)
    {
        var raw = await EfAdminReads.Read(db, null, ctx => ctx.ConfigEntries.AsNoTracking().Where(c => c.Key == "limits_message_maxCharacters").Select(c => c.Value).FirstOrDefaultAsync(ct));
        // dbo.config values are JSON scalars ("4000" is stored as 4000), so unwrap a quoted string too.
        var text = raw is { } && raw.StartsWith('"') ? JsonSerializer.Deserialize<string>(raw) : raw;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) && limit > 0 ? Math.Min(4000, limit) : 4000;
    }

    /// <summary>One integer dbo.config value (JSON scalar), or the fallback when it is absent or malformed.</summary>
    private static async Task<int> ConfigInt(SqlConnection db, string key, int fallback, CancellationToken ct)
    {
        var raw = await EfAdminReads.Read(db, null, ctx => ctx.ConfigEntries.AsNoTracking().Where(c => c.Key == key).Select(c => c.Value).FirstOrDefaultAsync(ct));
        var text = raw is { } && raw.StartsWith('"') ? JsonSerializer.Deserialize<string>(raw) : raw;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : fallback;
    }

    /// <summary>
    /// The upload budgets shared with chat: one file is capped by the announcement limit, the CDN
    /// limit and limits.message.maxAttachmentSize; the count by limits.message.maxAttachments (10
    /// at most, like upstream's multer files limit).
    /// </summary>
    private static async Task<(int MaxFile, int MaxFiles)> UploadLimits(SqlConnection db, CdnPolicy policy, CancellationToken ct)
    {
        var messageMax = await ConfigInt(db, "limits_message_maxAttachmentSize", int.MaxValue, ct);
        var maxAttachments = await ConfigInt(db, "limits_message_maxAttachments", 15, ct);
        var maxFile = Math.Max(1, Math.Min(AnnouncementMaxBytes, Math.Min(policy.Max, messageMax)));
        return (maxFile, Math.Clamp(Math.Min(10, maxAttachments), 0, 10));
    }

    private static MediaStore Store(HttpContext http) => new(
        http.RequestServices.GetRequiredService<IConfiguration>(),
        http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath);


    /// <summary>
    /// A string property of an already-loaded users.data document. SQL filters use
    /// EF.Functions.JsonValue; this stays in process because the row is already materialized
    /// (and AdminGuilds/AdminSystem/E2eeEndpoints share it).
    /// </summary>
    internal static string? UserDataText(string? data, string key)
    {
        if (string.IsNullOrEmpty(data)) return null;
        try
        {
            using var doc = JsonDocument.Parse(data);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    // ========================================================================
    // GET /api/admin/announcements
    // ========================================================================
    private static async Task<IResult> ListAnnouncements(HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        var settings = http.RequestServices.GetRequiredService<InstanceSettings>();
        await using var db = await database.OpenAsync(ct);
        var official = await GetOfficialAccount(db, settings.Name, snowflakes, ct);
        var announcements = await EfAdminReads.Read(db, null, ctx => ctx.Announcements.AsNoTracking()
            .OrderByDescending(a => a.CreatedAt)
            .Take(50)
            .Select(a => new { a.Id, a.Title, a.Body, a.Audience, a.SentBy, a.RecipientCount, a.AttachmentCount, a.Durable, a.CreatedAt })
            .ToListAsync(ct));
        var counts = await DeliveryCounts(db, announcements.Select(a => a.Id).ToArray(), ct);
        return Results.Json(new
        {
            official = OfficialJson(official),
            announcements = announcements.Select(a => (object)new Dictionary<string, object?>
            {
                ["id"] = AccountSql.Id(a.Id), ["title"] = a.Title, ["body"] = a.Body, ["audience"] = a.Audience,
                ["sent_by"] = a.SentBy is { } by ? AccountSql.Id(by) : null, ["recipient_count"] = a.RecipientCount, ["attachment_count"] = a.AttachmentCount,
                ["durable"] = a.Durable, ["created_at"] = AdminPublishing.UtcIso(a.CreatedAt),
                // Upstream: delivery counts exist only for durable (queued) announcements.
                ["delivery"] = a.Durable ? counts.GetValueOrDefault(a.Id) : null,
            }).ToList(),
            limits = new { total_attachment_bytes = AnnouncementMaxBytes, max_selected_recipients = MaxSelectedRecipients },
        });
    });

    /// <summary>announcementCounts: per-announcement {queued, delivering, delivered, failed}.</summary>
    internal static async Task<Dictionary<long, object>> DeliveryCounts(SqlConnection db, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var counts = new Dictionary<long, object>();
        if (ids.Count == 0) return counts;
        var tally = ids.ToDictionary(id => id, _ => new Dictionary<string, int> { ["queued"] = 0, ["delivering"] = 0, ["delivered"] = 0, ["failed"] = 0 });
        var idList = ids as IReadOnlyList<long> ?? ids.ToArray();
        var grouped = await EfAdminReads.Read(db, null, ctx => ctx.AnnouncementDeliveries.AsNoTracking()
            .Where(d => idList.Contains(d.AnnouncementId))
            .GroupBy(d => new { d.AnnouncementId, d.Status })
            .Select(g => new { g.Key.AnnouncementId, g.Key.Status, Count = g.Count() })
            .ToListAsync(ct));
        foreach (var row in grouped) tally[row.AnnouncementId][row.Status] = row.Count;
        foreach (var pair in tally) counts[pair.Key] = pair.Value;
        return counts;
    }

    // ========================================================================
    // POST /api/admin/announcements -- validate, store and queue for delivery
    // ========================================================================
    /// <summary>recipient_ids: only with audience "selected"; 1..100 unique numeric ids.</summary>
    private static long[] ParseRecipients(JsonObject body, string audience)
    {
        var node = body["recipient_ids"];
        if (node is null || node.GetValueKind() == JsonValueKind.Null)
        {
            if (audience == "selected") throw AdminPublishing.Bad("Selected recipients must be 1-100 unique numeric user IDs");
            return [];
        }
        if (audience != "selected") throw AdminPublishing.Bad("Recipient IDs require the selected audience");
        if (node is not JsonArray arr) throw AdminPublishing.Bad("recipient_ids must be an array");
        var ids = new List<long>();
        foreach (var item in arr)
        {
            var text = item is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            // Upstream: /^[1-9]\d{0,18}$/ and within the bigint range.
            if (text is null || !RecipientIdRegex.IsMatch(text) || !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                throw AdminPublishing.Bad("Selected recipients must be 1-100 unique numeric user IDs");
            ids.Add(id);
        }
        if (ids.Count is < 1 or > MaxSelectedRecipients || ids.Distinct().Count() != ids.Count)
            throw AdminPublishing.Bad("Selected recipients must be 1-100 unique numeric user IDs");
        return [.. ids];
    }

    private static readonly Regex RecipientIdRegex = new(@"^[1-9]\d{0,18}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static async Task<IResult> CreateAnnouncement(HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes,
        IServiceProvider services, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        var actor = ClientCompatibility.UserId(http);
        var settings = services.GetRequiredService<InstanceSettings>();
        await using var db = await database.OpenAsync(ct);
        var policy = await CdnPolicy.Load(http);
        var (maxFile, maxFiles) = await UploadLimits(db, policy, ct);
        var parsed = await AnnouncementUpload.Read(http.Request, AnnouncementMaxBytes, maxFiles, maxFile, ct);
        var json = parsed.Json;
        var content = OptionalText(json, "body", 4000)?.Trim() ?? "";
        var audience = OptionalText(json, "audience", 16) ?? "";
        if (audience is not ("everyone" or "staff" or "selected")) throw AdminPublishing.Bad("audience must be everyone, staff or selected");
        var selected = ParseRecipients(json, audience);
        if (content.Length == 0 || content.Length > await MaxCharacters(db, ct))
            throw AdminPublishing.Bad("Announcement text exceeds the message limit or is empty");
        // Every selected id must name a real account before anything is queued.
        if (audience == "selected")
        {
            var selectedJson = JsonSerializer.Serialize(selected);
            var real = await EfAdminReads.Read(db, null, ctx =>
            {
                var open = ctx.Database.OpenJsonBigInts(selectedJson);
                return ctx.Users.CountAsync(u => !u.Deleted && !u.Bot && !u.System && open.Contains(u.Id), ct);
            });
            if (real != selected.Length) throw AdminPublishing.Bad("One or more selected recipients are unavailable");
        }
        var official = await GetOfficialAccount(db, settings.Name, snowflakes, ct);
        var id = snowflakes.Next();
        var store = Store(http);
        // The spool is written before the row, like upstream, and removed again if the row cannot be.
        var spool = await AnnouncementSpool.Write(store, id, parsed.Files, null, ct);
        var recipientCount = 0;
        try
        {
        await using (var tx = (SqlTransaction)await db.BeginTransactionAsync(ct))
        {
            await using var ctx = EfAdminReads.Bound(db, tx);
            // created_at is store-generated (SYSUTCDATETIME()) so it is not assigned here.
            ctx.Announcements.Add(new Data.Entities.Announcement
            {
                Id = id, Title = null, Body = content, Audience = audience, SentBy = actor,
                RecipientCount = 0, AttachmentCount = spool.Count, Durable = true,
            });
            await ctx.SaveChangesAsync(ct);
            // Same INSERT...SELECT as upstream (OUTPUT stands in for RETURNING). "everyone" is every real
            // account except the official account itself; "staff" is any account holding one of the three
            // staff rights or a staff-role membership. OPENJSON stays in this batch: InsertOutputAsync
            // writes one VALUES row, and a composable OpenJsonBigInts query cannot drive INSERT...OUTPUT.
            var filter = audience switch
            {
                "staff" => $"AND ((u.rights & {StaffRightsMask}) <> 0 OR u.id IN (SELECT m.user_id FROM dbo.staff_role_members m))",
                "selected" => "AND u.id IN (SELECT CONVERT(bigint,[value]) FROM OPENJSON(@selected))",
                _ => "",
            };
            var inserted = await ctx.Database.QueryScalarsAsync<long>($"""
                INSERT dbo.announcement_deliveries (announcement_id,user_id,status,attempts,next_retry_at)
                OUTPUT INSERTED.user_id
                SELECT @id,u.id,'queued',0,SYSUTCDATETIME() FROM dbo.users u
                WHERE u.deleted=0 AND u.bot=0 AND u.system=0 AND u.id<>@official {filter};
                """, ct,
                new SqlParameter("@id", SqlDbType.BigInt) { Value = id },
                new SqlParameter("@official", SqlDbType.BigInt) { Value = official.Id },
                new SqlParameter("@selected", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(selected) });
            recipientCount = inserted.Count;
            if (audience == "selected" && recipientCount != selected.Length)
            {
                await tx.RollbackAsync(ct);
                throw AdminPublishing.Bad("One or more selected recipients are unavailable");
            }
            await ctx.Announcements.Where(a => a.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.RecipientCount, recipientCount), ct);
            await tx.CommitAsync(ct);
        }
        }
        catch
        {
            await AnnouncementSpool.Delete(store, id, CancellationToken.None);
            throw;
        }
        // Do not wait for the worker's next tick: ask it to drain now, as upstream's runAnnouncementDeliveries does.
        // AddHostedService<T> registers T only as IHostedService, so resolve it through that service.
        if (services.GetService<IHostedService>() is OfficialDeliveryWorker worker) await worker.DeliverOutstanding(ct);
        else foreach (var hosted in services.GetServices<IHostedService>()) if (hosted is OfficialDeliveryWorker found) await found.DeliverOutstanding(ct);
        return Results.Json(new
        {
            id = AccountSql.Id(id), title = (string?)null, body = content, audience, sent_by = AccountSql.Id(actor),
            recipient_count = recipientCount, attachment_count = spool.Count, durable = true,
            created_at = AdminPublishing.UtcIso(DateTime.UtcNow),
            delivery = new { queued = recipientCount, delivering = 0, delivered = 0, failed = 0 },
        }, statusCode: 201);
    });


    // ========================================================================
    // PATCH /api/admin/announcements[/{announcementId}] -- edit text and attachments
    // ========================================================================
    private static Task<IResult> UpdateAnnouncement(long announcementId, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes,
        IServiceProvider services, CancellationToken ct) =>
        UpdateAnnouncementCore(announcementId, http, database, snowflakes, services, ct);

    private static Task<IResult> UpdateAnnouncementRoot(HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes,
        IServiceProvider services, CancellationToken ct) =>
        UpdateAnnouncementCore(null, http, database, snowflakes, services, ct);

    private static long AnnouncementId(JsonNode? node)
    {
        var text = node is JsonValue value && value.TryGetValue<long>(out var number) ? number.ToString(CultureInfo.InvariantCulture) : node?.ToString() ?? "";
        if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            throw AdminPublishing.Bad("id must be a decimal snowflake");
        return id;
    }

    private static bool SameSpool(IReadOnlyList<AnnouncementSpoolFile> left, IReadOnlyList<AnnouncementSpoolFile> right) =>
        left.Count == right.Count && left.Zip(right).All(pair => pair.First.Path == pair.Second.Path && pair.First.Filename == pair.Second.Filename);

    /// <summary>attachments: [] clears the spool; otherwise hashes (or filenames) of spooled files to keep.</summary>
    private static List<AnnouncementSpoolFile> KeptAttachments(JsonNode? node, IReadOnlyList<AnnouncementSpoolFile> old)
    {
        if (node is null || node.GetValueKind() == JsonValueKind.Null) return [];
        if (node is not JsonArray array) throw AdminPublishing.Bad("attachments must be an array");
        if (array.Count == 0) return [];
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in array)
        {
            var key = item switch
            {
                JsonValue value when value.TryGetValue<string>(out var text) => text,
                JsonObject obj => obj["hash"]?.ToString() ?? obj["filename"]?.ToString() ?? obj["id"]?.ToString(),
                _ => null,
            };
            if (string.IsNullOrEmpty(key)) throw AdminPublishing.Bad("attachments entries must name a spooled file");
            wanted.Add(key);
        }
        var kept = old.Where(entry => wanted.Contains(entry.Hash) || wanted.Contains(entry.Filename)).ToList();
        if (kept.Select(entry => entry.Hash).Distinct(StringComparer.Ordinal).Count() != wanted.Count)
            throw AdminPublishing.Bad("Unknown announcement attachment");
        return kept;
    }

    private static async Task<IResult> UpdateAnnouncementCore(long? routeId, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes,
        IServiceProvider services, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        var settings = services.GetRequiredService<InstanceSettings>();
        await using var db = await database.OpenAsync(ct);
        var policy = await CdnPolicy.Load(http);
        var (maxFile, maxFiles) = await UploadLimits(db, policy, ct);
        var parsed = await AnnouncementUpload.Read(http.Request, AnnouncementMaxBytes, maxFiles, maxFile, ct);
        var json = parsed.Json;
        var id = routeId ?? AnnouncementId(json["id"]);
        var current = await EfAdminReads.Read(db, null, ctx => ctx.Announcements.AsNoTracking()
            .Where(a => a.Id == id)
            .Select(a => new { a.Id, a.Body, a.Audience, a.RecipientCount, a.AttachmentCount, a.Durable, a.SentBy, a.CreatedAt })
            .FirstOrDefaultAsync(ct)) ?? throw AdminPublishing.Missing("Unknown announcement");

        var store = Store(http);
        var oldSpool = await AnnouncementSpool.Read(store, id, ct);
        var newSpool = oldSpool;
        var filesChanged = false;
        if (parsed.Files.Count > 0)
        {
            newSpool = await AnnouncementSpool.Write(store, id, parsed.Files, oldSpool.Select(entry => entry.Path).ToHashSet(StringComparer.Ordinal), ct);
            filesChanged = true;
        }
        else if (json.ContainsKey("attachments"))
        {
            newSpool = KeptAttachments(json["attachments"], oldSpool);
            filesChanged = !SameSpool(oldSpool, newSpool);
            if (filesChanged) await AnnouncementSpool.SaveManifest(store, id, newSpool, ct);
        }

        var body = current.Body;
        if (json.ContainsKey("body"))
        {
            body = OptionalText(json, "body", 4000)?.Trim() ?? "";
            if (body.Length == 0 || body.Length > await MaxCharacters(db, ct))
                throw AdminPublishing.Bad("Announcement text exceeds the message limit or is empty");
        }
        if (json.ContainsKey("audience"))
        {
            var audience = OptionalText(json, "audience", 16) ?? "";
            if (audience != current.Audience) throw AdminPublishing.Bad("audience cannot be changed");
        }
        var bodyChanged = body != current.Body;
        try
        {
            var rows = await EfAdminReads.Write(db, null, ctx => ctx.Announcements.Where(a => a.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.Body, body).SetProperty(a => a.AttachmentCount, newSpool.Count), ct));
            if (rows != 1) throw AdminPublishing.Missing("Unknown announcement");
        }
        catch
        {
            // Put the previous manifest back so the spool on disk matches the row again.
            if (filesChanged)
            {
                await AnnouncementSpool.SaveManifest(store, id, oldSpool, CancellationToken.None);
                await AnnouncementSpool.DeleteUnreferenced(store, newSpool, oldSpool, CancellationToken.None);
            }
            throw;
        }

        await SyncAnnouncementMessages(db, services, store, snowflakes, id, body, bodyChanged, newSpool, filesChanged, settings.Cdn, ct);
        if (filesChanged) await AnnouncementSpool.DeleteUnreferenced(store, oldSpool, newSpool, ct);
        var delivery = current.Durable ? (await DeliveryCounts(db, [id], ct)).GetValueOrDefault(id) : null;
        return Results.Json(new
        {
            id = AccountSql.Id(id), title = (string?)null, body, audience = current.Audience,
            sent_by = current.SentBy is { } by ? AccountSql.Id(by) : null, recipient_count = current.RecipientCount,
            attachment_count = newSpool.Count, durable = current.Durable, created_at = AdminPublishing.UtcIso(current.CreatedAt), delivery,
        });
    });

    /// <summary>
    /// Keep already-delivered DMs in step with an edited announcement: rewrite the text and, when the
    /// spool changed, replace the message's attachment rows and files. Pending deliveries simply read
    /// the new manifest when the worker gets to them.
    /// </summary>
    private static async Task SyncAnnouncementMessages(SqlConnection db, IServiceProvider services, MediaStore store, SpacebarSnowflake snowflakes,
        long announcementId, string body, bool bodyChanged, IReadOnlyList<AnnouncementSpoolFile> spool, bool filesChanged, string cdn, CancellationToken ct)
    {
        if (!bodyChanged && !filesChanged) return;
        var events = services.GetRequiredService<SpacebarEvents>();
        var tracked = await EfAdminReads.Read(db, null, ctx => ctx.AnnouncementMessages.AsNoTracking()
            .Where(m => m.AnnouncementId == announcementId)
            .Select(m => new { m.MessageId, m.ChannelId, m.UserId })
            .ToListAsync(ct));
        foreach (var message in tracked)
        {
            var retired = new List<(long Id, string Filename)>();
            var descriptors = new List<JsonObject>();
            var edited = DateTime.UtcNow;
            await using (var tx = (SqlTransaction)await db.BeginTransactionAsync(ct))
            {
                if (bodyChanged)
                    await EfAdminReads.Write(db, tx, ctx => ctx.Messages.Where(m => m.Id == message.MessageId)
                        .ExecuteUpdateAsync(s => s.SetProperty(m => m.Content, body).SetProperty(m => m.EditedTimestamp, (DateTime?)edited), ct));
                if (filesChanged)
                {
                    var old = await EfAdminReads.Read(db, tx, ctx => ctx.Attachments.AsNoTracking()
                        .Where(a => a.MessageId == message.MessageId)
                        .Select(a => new { a.Id, a.Filename }).ToListAsync(ct));
                    retired.AddRange(old.Select(a => (a.Id, a.Filename)));
                    await EfAdminReads.Write(db, tx, ctx => ctx.Attachments.Where(a => a.MessageId == message.MessageId).ExecuteDeleteAsync(ct));
                    await using var ctx = EfAdminReads.Bound(db, tx);
                    descriptors = await OfficialDelivery.InsertAttachments(ctx, store, message.ChannelId, message.MessageId, spool, snowflakes, cdn, ct);
                }
                await tx.CommitAsync(ct);
            }
            foreach (var (attachment, filename) in retired)
                if (MediaStore.Safe(filename)) await store.DeleteAsync($"attachments/{message.ChannelId}/{attachment}/{filename}", ct);
            var payload = new JsonObject
            {
                ["id"] = AccountSql.Id(message.MessageId), ["channel_id"] = AccountSql.Id(message.ChannelId),
                ["content"] = body, ["edited_timestamp"] = AdminPublishing.UtcIso(edited),
            };
            if (filesChanged) payload["attachments"] = new JsonArray(descriptors.Select(descriptor => (JsonNode)descriptor.DeepClone()).ToArray());
            events.PublishToUser(message.UserId, "MESSAGE_UPDATE", payload);
        }
    }

    // ========================================================================
    // DELETE /api/admin/announcements/{announcementId} -- take the announcement and its DMs back
    // ========================================================================
    private static async Task<IResult> DeleteAnnouncement(long announcementId, SpacebarDatabase database, SpacebarEvents events, HttpContext http, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        await using var db = await database.OpenAsync(ct);
        var store = Store(http);
        var messages = new List<(long Id, long Channel, long Recipient)>();
        await using (var tx = (SqlTransaction)await db.BeginTransactionAsync(ct))
        {
            await using var ctx = EfAdminReads.Bound(db, tx);
            // Lock the announcement row so the worker cannot be mid-delivery on it (upstream: pessimistic_write).
            var found = await ctx.Announcements.WithHints("UPDLOCK", "HOLDLOCK").AnyAsync(a => a.Id == announcementId, ct);
            if (!found) { await tx.RollbackAsync(ct); throw AdminPublishing.Missing("Unknown announcement"); }
            var tracked = await ctx.AnnouncementMessages.AsNoTracking()
                .Where(m => m.AnnouncementId == announcementId)
                .Select(m => new { m.MessageId, m.ChannelId, m.UserId })
                .ToListAsync(ct);
            messages.AddRange(tracked.Select(m => (m.MessageId, m.ChannelId, m.UserId)));
            await ctx.AnnouncementMessages.Where(m => m.AnnouncementId == announcementId).ExecuteDeleteAsync(ct);
            await ctx.AnnouncementDeliveries.Where(d => d.AnnouncementId == announcementId).ExecuteDeleteAsync(ct);
            await ctx.Announcements.Where(a => a.Id == announcementId).ExecuteDeleteAsync(ct);
            await tx.CommitAsync(ct);
        }
        // Upstream removes the spool after the row transaction, then takes the DMs back.
        await AnnouncementSpool.Delete(store, announcementId, ct);
        await TakeBackMessages(db, events, messages, store, ct);
        return Results.NoContent();
    });

    /// <summary>
    /// deleteAnnouncementMessages: remove each DM (and its dependent rows) and emit MESSAGE_DELETE to the
    /// recipient the DM was sent to. `recipient` comes from the tracked announcement_messages row.
    /// </summary>
    internal static async Task TakeBackMessages(SqlConnection db, SpacebarEvents events, IReadOnlyList<(long Id, long Channel, long Recipient)> messages,
        MediaStore? store, CancellationToken ct)
    {
        foreach (var (id, channel, recipient) in messages)
        {
            var files = await EfAdminReads.Read(db, null, ctx => ctx.Attachments.AsNoTracking()
                .Where(a => a.MessageId == id)
                .Select(a => new { a.Id, a.Filename }).ToListAsync(ct));
            await EfAdminReads.Write(db, null, async ctx =>
            {
                await ctx.Attachments.Where(a => a.MessageId == id).ExecuteDeleteAsync(ct);
                await ctx.MessageStickers.Where(s => s.MessageId == id).ExecuteDeleteAsync(ct);
                await ctx.MessageUserMentions.Where(m => m.MessageId == id).ExecuteDeleteAsync(ct);
                await ctx.MessageRoleMentions.Where(m => m.MessageId == id).ExecuteDeleteAsync(ct);
                return await ctx.Messages.Where(m => m.Id == id && m.ChannelId == channel).ExecuteDeleteAsync(ct);
            });
            if (store is not null)
                foreach (var file in files)
                    if (MediaStore.Safe(file.Filename)) await store.DeleteAsync($"attachments/{channel}/{file.Id}/{file.Filename}", ct);
            events.PublishToUser(recipient, "MESSAGE_DELETE", new { id = AccountSql.Id(id), channel_id = AccountSql.Id(channel) });
        }
    }

    // ========================================================================
    // PATCH /api/admin/announcements/official -- the official account's profile picture
    // ========================================================================
    private static async Task<IResult> PatchOfficial(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, SpacebarEvents events, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        var json = ParseBody(body);
        var settings = http.RequestServices.GetRequiredService<InstanceSettings>();
        await using var db = await database.OpenAsync(ct);
        var official = await GetOfficialAccount(db, settings.Name, snowflakes, ct);
        // The indexer yields C# null for JSON null, so a pattern match would skip a clear.
        if (json.TryGetPropertyValue("avatar", out var node))
        {
            string? avatar = null;
            if (node is JsonValue value && value.GetValueKind() != JsonValueKind.Null)
            {
                // Same data: URI -> CDN object rule as Accounts/ProfileMedia.cs DecodeProfileImage.
                var invalid = new AdminPublishing.SiteError(400, "avatar must be a data: URI image");
                if (!value.TryGetValue<string>(out var uri) || uri.Length < 20) throw invalid;
                var comma = uri.IndexOf(',');
                if (comma <= 0 || comma > 64 || !uri.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) || !uri[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) throw invalid;
                var policy = await CdnPolicy.Load(http);
                byte[] bytes;
                try { bytes = Convert.FromBase64String(uri[(comma + 1)..]); } catch (FormatException) { throw invalid; }
                if (bytes.Length == 0 || bytes.Length > policy.Max) throw invalid;
                var info = MediaContent.Detect(bytes);
                if (!info.Mime.StartsWith("image/", StringComparison.Ordinal)) throw invalid;
                avatar = (info.Animated ? "a_" : "") + Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(bytes));
                var store = new MediaStore(http.RequestServices.GetRequiredService<IConfiguration>(), http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath);
                await store.Write($"avatars/{AccountSql.Id(official.Id)}/{avatar}", info.StripMetadata(bytes), ct);
            }
            // null puts the default picture back.
            // dbo.users.avatar stores an empty string for "no picture", the same value registration writes.
            var stored = avatar ?? "";
            var rows = await EfAdminReads.Write(db, null, ctx => ctx.Users.Where(u => u.Id == official.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.Avatar, stored), ct));
            if (rows != 1) throw new AdminPublishing.SiteError(500, "official avatar was not stored");
            official = official with { Avatar = avatar };
        }
        // Upstream emits USER_UPDATE with the account's private projection; this port's convention for that
        // event elsewhere is the account id (Accounts/UserEndpoints.cs, AdminUsersAndConfig.cs).
        events.PublishToUser(official.Id, "USER_UPDATE", new { id = AccountSql.Id(official.Id) });
        return Results.Json(OfficialJson(official));
    });

    // ========================================================================
    // GET /api/admin/conversations -- users who have a DM open with the official account
    // ========================================================================
    private static async Task<IResult> ListConversations(HttpRequest request, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        httpNoStore(request);
        var q = request.Query["q"].ToString();
        var offsetText = request.Query["offset"].ToString();
        if (q.Length > 100 || !OffsetRegex.IsMatch(offsetText)) throw AdminPublishing.Bad("Invalid user search or page");
        var offset = int.Parse(offsetText, CultureInfo.InvariantCulture);
        var settings = request.HttpContext.RequestServices.GetRequiredService<InstanceSettings>();
        await using var db = await database.OpenAsync(ct);
        var official = await GetOfficialAccount(db, settings.Name, snowflakes, ct);
        var search = q.Trim();
        // sqlLike: % _ and \ are escaped so user text is matched literally.
        var pattern = "%" + search.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        // CTE plus LIKE ... ESCAPE. EF.Functions.Like has no escape clause, so this stays a top-level batch.
        // JSON_VALUE stays inside it for the same reason: the predicate cannot move to EF.Functions.JsonValue
        // without losing the escape. Column aliases are only so QueryAsync can bind them.
        var listed = await EfAdminReads.Read(db, null, ctx => ctx.Database.QueryAsync<ConversationRow>("""
            WITH conversations AS (
                SELECT channel.id AS channel_id, peer.user_id
                FROM dbo.channels channel
                JOIN dbo.recipients managed ON managed.channel_id = channel.id AND managed.user_id = @official
                JOIN dbo.recipients peer ON peer.channel_id = channel.id AND peer.user_id <> @official
                WHERE channel.type = 1 AND channel.guild_id IS NULL
                  AND NOT EXISTS (SELECT 1 FROM dbo.recipients extra WHERE extra.channel_id = channel.id AND extra.user_id NOT IN (@official, peer.user_id))
            ),
            activity AS (
                SELECT conversations.user_id, MIN(conversations.channel_id) AS channel_id,
                    MAX(message.[timestamp]) AS last_message_at,
                    MAX(CASE WHEN message.author_id = conversations.user_id THEN message.[timestamp] END) AS last_incoming_at
                FROM conversations LEFT JOIN dbo.messages message ON message.channel_id = conversations.channel_id
                GROUP BY conversations.user_id
            )
            SELECT person.id AS id, person.username AS username, JSON_VALUE(person.data,'$.global_name') AS global_name,
                person.discriminator AS discriminator, person.avatar AS avatar,
                activity.channel_id AS channel_id, activity.last_message_at AS last_message_at,
                activity.last_incoming_at AS last_incoming_at
            FROM dbo.users person LEFT JOIN activity ON activity.user_id = person.id
            WHERE person.deleted = 0 AND person.bot = 0 AND person.system = 0 AND person.id <> @official
              AND (@search = '' OR CONVERT(varchar(20), person.id) = @search OR person.username LIKE @pattern ESCAPE '\'
                   OR JSON_VALUE(person.data,'$.global_name') LIKE @pattern ESCAPE '\')
            ORDER BY CASE WHEN activity.last_incoming_at IS NOT NULL THEN 0 ELSE 1 END, activity.last_incoming_at DESC,
                activity.last_message_at DESC, LOWER(person.username), person.id
            OFFSET @offset ROWS FETCH NEXT 51 ROWS ONLY;
            """, ct,
            new SqlParameter("@official", SqlDbType.BigInt) { Value = official.Id },
            new SqlParameter("@search", SqlDbType.NVarChar, -1) { Value = search },
            new SqlParameter("@pattern", SqlDbType.NVarChar, -1) { Value = pattern },
            new SqlParameter("@offset", SqlDbType.Int) { Value = offset }));
        var rows = new List<Dictionary<string, object?>>();
        foreach (var reader in listed)
            rows.Add(new Dictionary<string, object?>
            {
                ["id"] = AccountSql.Id(reader.Id), ["username"] = reader.Username, ["global_name"] = reader.GlobalName,
                ["discriminator"] = reader.Discriminator, ["avatar"] = reader.Avatar,
                ["channel_id"] = reader.ChannelId is { } channel ? AccountSql.Id(channel) : null,
                ["last_message_at"] = reader.LastMessageAt is { } at ? AdminPublishing.UtcIso(at) : null,
                ["last_incoming_at"] = reader.LastIncomingAt is { } incoming ? AdminPublishing.UtcIso(incoming) : null,
            });
        foreach (var row in rows) row["has_replied"] = row["last_incoming_at"] is not null;
        var page = rows.Take(50).ToList();
        return Results.Json(new { users = page, has_more = rows.Count > 50, offset = offset + page.Count });
    });

    private static readonly Regex OffsetRegex = new(@"^\d{1,7}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static void httpNoStore(HttpRequest request) => request.HttpContext.Response.Headers.CacheControl = "no-store";

    // ========================================================================
    // The conversation between the official account and one user
    // ========================================================================
    /// <summary>The single 1:1 DM channel between the official account and `userId`, if one exists.</summary>
    internal static Task<long?> FindConversation(SqlConnection db, long officialId, long userId, CancellationToken ct) =>
        FindConversation(db, officialId, userId, null, ct);

    internal static Task<long?> FindConversation(SqlConnection db, long officialId, long userId, SqlTransaction? tx, CancellationToken ct) =>
        EfAdminReads.Read(db, tx, ctx => FindConversation(ctx, officialId, userId, ct));

    internal static Task<long?> FindConversation(Data.SpacebarDbContext ctx, long officialId, long userId, CancellationToken ct) =>
        ctx.Channels.AsNoTracking()
            .Where(c => c.Type == 1 && c.GuildId == null
                && ctx.Recipients.Any(o => o.ChannelId == c.Id && o.UserId == officialId)
                && ctx.Recipients.Any(p => p.ChannelId == c.Id && p.UserId == userId)
                && !ctx.Recipients.Any(x => x.ChannelId == c.Id && x.UserId != officialId && x.UserId != userId))
            .OrderBy(c => c.Id)
            .Select(c => (long?)c.Id)
            .FirstOrDefaultAsync(ct);

    /// <summary>target(): a real, non-system user, else 404 "User not found".</summary>
    private static async Task<(long Id, string Username, string? GlobalName, string Discriminator, string? Avatar)> Target(SqlConnection db, long userId, CancellationToken ct)
    {
        var row = await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking()
            .Where(u => u.Id == userId && !u.Deleted && !u.Bot && !u.System)
            .Select(u => new { u.Id, u.Username, GlobalName = EF.Functions.JsonValue(u.Data, "$.global_name"), u.Discriminator, u.Avatar })
            .FirstOrDefaultAsync(ct)) ?? throw new AdminPublishing.SiteError(404, "User not found");
        return (row.Id, row.Username, row.GlobalName, row.Discriminator, row.Avatar);
    }

    private static async Task<IResult> GetConversation(long userId, HttpRequest request, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        httpNoStore(request);
        var before = request.Query["before"].ToString();
        // The cursor must be a snowflake that fits a bigint; a 20-digit value would overflow CONVERT below.
        if (before.Length > 0 && !(MessageIdRegex.IsMatch(before) && long.TryParse(before, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
            throw AdminPublishing.Bad("Invalid message cursor");
        var settings = request.HttpContext.RequestServices.GetRequiredService<InstanceSettings>();
        await using var db = await database.OpenAsync(ct);
        var user = await Target(db, userId, ct);
        var official = await GetOfficialAccount(db, settings.Name, snowflakes, ct);
        var channel = await FindConversation(db, official.Id, user.Id, ct);
        var messages = new List<Dictionary<string, object?>>();
        var found = 0;
        if (channel is { } channelId)
        {
            long? beforeId = before.Length == 0 ? null : long.Parse(before, CultureInfo.InvariantCulture);
            var pageRows = await EfAdminReads.Read(db, null, ctx => ctx.Messages.AsNoTracking()
                .Where(m => m.ChannelId == channelId && (beforeId == null || m.Id < beforeId))
                .OrderByDescending(m => m.Id)
                .Take(21)
                .Select(m => new { m.Id, m.AuthorId, m.Timestamp, m.EditedTimestamp, m.Content })
                .ToListAsync(ct));
            foreach (var row in pageRows)
            {
                found++;
                messages.Add(new Dictionary<string, object?>
                {
                    ["id"] = AccountSql.Id(row.Id), ["author_id"] = AccountSql.Id(row.AuthorId ?? 0),
                    ["timestamp"] = AdminPublishing.UtcIso(row.Timestamp),
                    ["edited_timestamp"] = row.EditedTimestamp is { } edited ? AdminPublishing.UtcIso(edited) : null,
                    // Not end-to-end encrypted here, so every message is readable (upstream: readable after decryption).
                    ["content"] = row.Content ?? "", ["readable"] = true,
                    ["attachments"] = new List<object>(),
                });
            }
        }
        // Oldest first, as a conversation reads.
        var page = messages.Take(20).Reverse().ToList();
        var rows = page.Select(m => long.Parse((string)m["id"]!, CultureInfo.InvariantCulture)).ToList();
        return Results.Json(new
        {
            official = OfficialJson(official),
            user = new { id = AccountSql.Id(user.Id), username = user.Username, discriminator = user.Discriminator, global_name = user.GlobalName, avatar = user.Avatar },
            channel_id = channel is { } c ? AccountSql.Id(c) : null,
            messages = page, has_more = found > 20, before = rows.Count == 0 ? null : AccountSql.Id(rows[0]),
            max_characters = await MaxCharacters(db, ct),
        });
    });

    private static readonly Regex MessageIdRegex = new(@"^\d{1,20}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>AuditLogEvents.ADMIN_OFFICIAL_MESSAGE_SEND (src/schemas/api/guilds/AuditLog.ts).</summary>
    private const int AuditOfficialMessageSend = 2001;

    private static async Task<IResult> SendConversationMessage(long userId, JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes,
        SpacebarEvents events, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        httpNoStore(http.Request);
        var actor = ClientCompatibility.UserId(http);
        var json = ParseBody(body);
        var settings = http.RequestServices.GetRequiredService<InstanceSettings>();
        await using var db = await database.OpenAsync(ct);
        var user = await Target(db, userId, ct);
        var content = OptionalText(json, "content", 4000)?.Trim() ?? "";
        var max = await MaxCharacters(db, ct);
        if (content.Length == 0 || content.Length > max) throw AdminPublishing.Bad($"Enter a message between 1 and {max} characters");
        var official = await GetOfficialAccount(db, settings.Name, snowflakes, ct);
        var messageId = snowflakes.Next();
        var auditId = snowflakes.Next();
        var options = JsonSerializer.Serialize(new { message_id = AccountSql.Id(messageId) });
        await EfAdminReads.Write(db, null, ctx =>
        {
            ctx.AuditLogs.Add(new Data.Entities.AuditLog { Id = auditId, GuildId = null, TargetId = user.Id, UserId = actor, ActionType = AuditOfficialMessageSend, Changes = "[]", Options = options, Reason = null });
            return ctx.SaveChangesAsync(ct);
        });
        long channel;
        try { channel = await OfficialDelivery.SendSystemDm(db, events, snowflakes, official, user.Id, messageId, content, null, null, settings.Cdn, ct); }
        catch
        {
            // Upstream removes the audit entry when nothing was sent, unless the message itself exists.
            if (!await EfAdminReads.Read(db, null, ctx => ctx.Messages.AsNoTracking().AnyAsync(m => m.Id == messageId, CancellationToken.None)))
                await EfAdminReads.Write(db, null, ctx => ctx.AuditLogs.Where(a => a.Id == auditId).ExecuteDeleteAsync(CancellationToken.None));
            throw;
        }
        return Results.Json(new { id = AccountSql.Id(messageId), channel_id = AccountSql.Id(channel), timestamp = AdminPublishing.UtcIso(DateTime.UtcNow) }, statusCode: 201);
    });

    /// <summary>One page row of the conversations CTE. Names match the SELECT aliases.</summary>
    private sealed class ConversationRow
    {
        [Column("id")] public long Id { get; set; }
        [Column("username")] public string Username { get; set; } = "";
        [Column("global_name")] public string? GlobalName { get; set; }
        [Column("discriminator")] public string Discriminator { get; set; } = "";
        [Column("avatar")] public string? Avatar { get; set; }
        [Column("channel_id")] public long? ChannelId { get; set; }
        [Column("last_message_at")] public DateTime? LastMessageAt { get; set; }
        [Column("last_incoming_at")] public DateTime? LastIncomingAt { get; set; }
    }
}

/// <summary>
/// The system-DM path shared by the conversations route and Admin/OfficialDeliveryWorker.cs. It is the
/// chat module's DM shape (Chat/DirectMessages.cs OpenDm for the channel and recipients;
/// Chat/MessageWrites.cs for the message row), written with a connection rather than a chat Request so
/// background delivery can use it too.
/// </summary>
internal static class OfficialDelivery
{
    /// <summary>Recipients start "closed" for the OTHER party, as a 1:1 DM opened by `sender` does in OpenDm.</summary>
    internal static async Task<long> SendSystemDm(SqlConnection db, SpacebarEvents events, SpacebarSnowflake snowflakes, OfficialCommunications.OfficialAccount sender,
        long recipientId, long messageId, string content, IReadOnlyList<AnnouncementSpoolFile>? attachments, MediaStore? store, string cdn, CancellationToken ct, string embedsJson = "[]")
    {
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await using var ctx = EfAdminReads.Bound(db, tx);
        // Idempotent like upstream's sendEncryptedSystemDM: if this message id was already delivered (the DM
        // committed but the bookkeeping after it did not), return its channel instead of failing on the key.
        var existingChannel = await ctx.Messages.AsNoTracking().Where(m => m.Id == messageId).Select(m => m.ChannelId).FirstOrDefaultAsync(ct);
        if (existingChannel is long already)
        {
            await tx.CommitAsync(ct);
            return already;
        }
        var channelId = await OfficialCommunications.FindConversation(ctx, sender.Id, recipientId, ct);
        var created = channelId is null;
        if (created)
        {
            // Same participant-set lock as OpenDm, so a staff reply and an announcement delivery to the same
            // user concurrently cannot create two channels.
            var participants = string.Join(',', new[] { sender.Id, recipientId }.Order().Select(x => x.ToString(CultureInfo.InvariantCulture)));
            var lockKey = "spacebar:dm:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(participants)));
            if (await ctx.Database.AcquireAppLockAsync(lockKey, AppLockMode.Exclusive, AppLockOwner.Transaction, 10_000, ct) < 0)
                throw new AdminPublishing.SiteError(503, "Could not acquire the DM creation lock; retry");
            channelId = await OfficialCommunications.FindConversation(ctx, sender.Id, recipientId, ct);
            created = channelId is null;
        }
        if (created)
        {
            channelId = snowflakes.Next();
            ctx.Channels.Add(new Data.Entities.Channel
            {
                Id = channelId.Value, CreatedAt = DateTime.UtcNow, Type = 1, Name = null, OwnerId = null, Flags = 0, Nsfw = false,
            });
            // Both parties are open: this DM exists because a message is being delivered into it, so the
            // recipient must see it in their list straight away (upstream reopenDirectMessage).
            ctx.Recipients.Add(new Data.Entities.Recipient { Id = snowflakes.Next(), ChannelId = channelId.Value, UserId = sender.Id, Closed = false });
            ctx.Recipients.Add(new Data.Entities.Recipient { Id = snowflakes.Next(), ChannelId = channelId.Value, UserId = recipientId, Closed = false });
            await ctx.SaveChangesAsync(ct);
        }
        var dmChannel = channelId ?? throw new InvalidOperationException("DM channel was not created");
        // Reopen the DM for the recipient if they had closed it (ReopenDms): a new message makes it visible again.
        await ctx.Recipients.Where(r => r.ChannelId == dmChannel && r.UserId == recipientId && r.Closed)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Closed, false), ct);
        var timestamp = DateTime.UtcNow;
        ctx.Messages.Add(new Data.Entities.Message
        {
            Id = messageId, ChannelId = dmChannel, GuildId = null, AuthorId = sender.Id, MemberId = null, Content = content,
            Timestamp = timestamp, Tts = false, MentionEveryone = false, Embeds = embedsJson, Reactions = "[]", Nonce = null,
            Type = 0, Flags = 0, MessageReference = null, MessageReferenceId = null, MessageSnapshots = "[]", Poll = null, Components = null,
        });
        await ctx.SaveChangesAsync(ct);
        var descriptors = attachments is { Count: > 0 }
            ? await InsertAttachments(ctx, store ?? throw new InvalidOperationException("A media store is required for announcement attachments"),
                dmChannel, messageId, attachments, snowflakes, cdn, ct)
            : [];
        // NULL last_message_id compares unknown, so the ELSE branch stores this id, matching the CASE.
        await ctx.Channels.Where(c => c.Id == dmChannel)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.LastMessageId, c => c.LastMessageId > messageId ? c.LastMessageId : messageId), ct);
        await tx.CommitAsync(ct);
        // Gateway delivery mirrors what the chat path emits after commit: CHANNEL_CREATE when the channel is
        // new (both participants), then MESSAGE_CREATE to the recipient.
        if (created)
        {
            // CHANNEL_CREATE carries the other participant like the chat path does, otherwise a client
            // that has never fetched the channel has no recipient to name it by ("???").
            foreach (var viewer in new[] { recipientId, sender.Id })
            {
                await using var cmd = AccountSql.Command(db, """
                    SELECT c.id,c.type,c.last_message_id,c.name,
                      (SELECT CONVERT(varchar(20),u.id) AS id,u.username,u.discriminator,u.avatar,u.public_flags,u.bot,u.accent_color,u.banner,u.avatar_decoration_data
                       FROM dbo.recipients rc JOIN dbo.users u ON u.id=rc.user_id WHERE rc.channel_id=c.id AND u.id<>@viewer FOR JSON PATH,INCLUDE_NULL_VALUES)
                    FROM dbo.channels c WHERE c.id=@c;
                    """, null, ("c", dmChannel), ("viewer", viewer));
                string? id, type, last, name, users;
                await using (var reader = await cmd.ExecuteReaderAsync(ct))
                {
                    if (!await reader.ReadAsync(ct)) continue;
                    id = AccountSql.Id(reader.GetInt64(0)); type = Convert.ToString(reader.GetValue(1));
                    last = reader.IsDBNull(2) ? null : AccountSql.Id(reader.GetInt64(2));
                    name = reader.IsDBNull(3) ? null : reader.GetString(3);
                    users = reader.IsDBNull(4) ? null : reader.GetString(4);
                }
                var channelJson = new Dictionary<string, object?>
                {
                    ["id"] = id, ["type"] = int.Parse(type!), ["last_message_id"] = last, ["icon"] = null, ["name"] = name,
                    ["origin_channel_id"] = null, ["recipients"] = users is null ? new JsonArray() : JsonNode.Parse(users),
                };
                events.PublishToUser(viewer, "CHANNEL_CREATE", channelJson);
            }
        }
        events.PublishToUser(recipientId, "MESSAGE_CREATE", new
        {
            id = AccountSql.Id(messageId), channel_id = AccountSql.Id(dmChannel), author = new
            {
                id = AccountSql.Id(sender.Id), username = sender.Username, discriminator = sender.Discriminator, global_name = sender.GlobalName, avatar = sender.Avatar,
            },
            content, timestamp = AdminPublishing.UtcIso(timestamp), edited_timestamp = (string?)null, tts = false, mention_everyone = false, mentions = Array.Empty<object>(),
            embeds = JsonSerializer.Deserialize<JsonElement>(embedsJson), attachments = descriptors, reactions = Array.Empty<object>(), type = 0, flags = 0,
        });
        return dmChannel;
    }

    /// <summary>
    /// Store the spooled files as ordinary dbo.attachments rows on `messageId` and copy their bytes to
    /// the CDN's attachment layout, so the normal message endpoints and CDN reads serve them. Returns
    /// the descriptors to put on the gateway event; each one is exactly what MessageReads projects.
    /// </summary>
    internal static async Task<List<JsonObject>> InsertAttachments(Data.SpacebarDbContext ctx, MediaStore store, long channelId, long messageId,
        IReadOnlyList<AnnouncementSpoolFile> files, SpacebarSnowflake snowflakes, string cdn, CancellationToken ct)
    {
        var descriptors = new List<JsonObject>();
        var written = new List<string>();
        try
        {
            foreach (var file in files)
            {
                var id = snowflakes.Next();
                var bytes = await AnnouncementSpool.ReadFile(store, file, OfficialCommunications.AnnouncementMaxBytes, ct);
                var path = $"attachments/{channelId}/{id}/{file.Filename}";
                await store.Write(path, bytes, ct);
                written.Add(path);
                ctx.Attachments.Add(new Data.Entities.Attachment
                {
                    Id = id, MessageId = messageId, ChannelId = channelId, Filename = file.Filename,
                    Size = bytes.Length, ContentType = file.ContentType, Width = file.Width, Height = file.Height,
                });
                descriptors.Add(AttachmentJson(id, file, path, cdn, bytes.Length));
            }
            await ctx.SaveChangesAsync(ct);
            return descriptors;
        }
        catch
        {
            foreach (var path in written) await store.DeleteAsync(path, CancellationToken.None);
            throw;
        }
    }

    private static JsonObject AttachmentJson(long id, AnnouncementSpoolFile file, string path, string cdn, int size)
    {
        var url = cdn.TrimEnd('/') + "/" + path;
        var json = new JsonObject
        {
            ["id"] = AccountSql.Id(id), ["filename"] = file.Filename, ["size"] = size,
            ["content_type"] = file.ContentType, ["url"] = url, ["proxy_url"] = url,
        };
        if (file.Width is int width) json["width"] = width;
        if (file.Height is int height) json["height"] = height;
        return json;
    }
}

