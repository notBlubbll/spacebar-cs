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
//   * the text is stored plain rather than as an E2EE payload, and attachments are not accepted.
// See .opencode-findings/admin-content-implementation.md. The worker is Admin/OfficialDeliveryWorker.cs.
//
// Auth convention mirrors Community/AdminAutomod.cs: InstanceEndpoints.RequireSession plus an OPERATOR
// rights filter returning {code:50013,message:"Missing Permissions"}.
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
            .Select(u => new { u.Id, u.Username, u.Discriminator, u.Data, u.Avatar })
            .FirstOrDefaultAsync(ct));
        if (existing != null) return new OfficialAccount(existing.Id, existing.Username, existing.Discriminator, UserDataText(existing.Data, "global_name"), existing.Avatar);

        var id = snowflakes.Next();
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        // Same participant-set lock idea as Chat/DirectMessages.cs OpenDm: hold it until the row is committed.
        await using (var gate = AccountSql.Command(db, """
            DECLARE @result int;
            EXEC @result=sys.sp_getapplock @Resource=N'spacebar:system-account:official',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
            SELECT @result;
            """, tx))
        {
            if (Convert.ToInt32(await gate.ExecuteScalarAsync(ct)) < 0)
            {
                await tx.RollbackAsync(ct);
                throw new AdminPublishing.SiteError(503, "Could not acquire the system-account lock; retry");
            }
        }
        await using (var again = AccountSql.Command(db, "SELECT TOP (1) id FROM dbo.users WITH (UPDLOCK, HOLDLOCK) WHERE username=@name AND bot=0 AND (flags & @marker)<>0;", tx,
            ("name", OfficialUsername), ("marker", SystemMarker)))
        {
            if (await again.ExecuteScalarAsync(ct) is long already)
            {
                await tx.CommitAsync(ct);
                return await GetOfficialAccount(db, instanceName, snowflakes, ct);
            }
        }
        // A settings row is created first (user_settings.index), the same way Registration and bot creation do.
        var settings = Convert.ToInt32(await AccountSql.Command(db, "INSERT INTO dbo.user_settings (locale,theme,status) OUTPUT inserted.[index] VALUES (N'en-US',N'dark',N'online');", tx).ExecuteScalarAsync(ct));
        // Column list mirrors Accounts/Authentication.cs's registration INSERT. data = {hash: null,
        // valid_tokens_since}: no hash means no password, exactly like upstream's system accounts.
        var data = JsonSerializer.Serialize(new { hash = (string?)null, global_name = instanceName, valid_tokens_since = "2026-01-01T00:00:00.000Z" });
        await using (var insert = AccountSql.Command(db, """
            INSERT INTO dbo.users (id,username,discriminator,data,fingerprints,settings_index,created_at,rights,premium,premium_type,verified,
              desktop,mobile,bot,bio,system,nsfw_allowed,mfa_enabled,webauthn_enabled,disabled,deleted,flags,public_flags,purchased_flags,premium_usage_flags)
            VALUES (@id,@name,N'0',@data,N'[]',@settings,SYSUTCDATETIME(),@rights,0,0,1,0,0,0,N'',1,0,0,0,0,0,@flags,0,0,0);
            """, tx, ("id", id), ("name", OfficialUsername), ("data", data), ("settings", settings), ("rights", SystemRights), ("flags", SystemMarker)))
            await insert.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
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


    /// <summary>JSON_VALUE(data, '$.key') for a string property. EF Core 9 has no JsonValue translation.</summary>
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

    /// <summary>A real recipient: not deleted, not a bot, not a system account.</summary>
    private const string RealUser = "u.deleted=0 AND u.bot=0 AND u.system=0";

    // ========================================================================
    // GET /api/admin/announcements
    // ========================================================================
    private static async Task<IResult> ListAnnouncements(HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        var settings = http.RequestServices.GetRequiredService<InstanceSettings>();
        await using var db = await database.OpenAsync(ct);
        var official = await GetOfficialAccount(db, settings.Name, snowflakes, ct);
        var announcements = new List<(long Id, string? Title, string Body, string Audience, long? SentBy, int Recipients, int Attachments, bool Durable, DateTime CreatedAt)>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT TOP (50) id,title,body,audience,sent_by,recipient_count,attachment_count,durable,created_at
            FROM dbo.announcements ORDER BY created_at DESC;
            """, null))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                announcements.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetInt64(4), reader.GetInt32(5), reader.GetInt32(6), reader.GetBoolean(7), reader.GetDateTime(8)));
        var counts = await DeliveryCounts(db, announcements.Select(a => a.Id).ToArray(), ct);
        return Results.Json(new
        {
            official = OfficialJson(official),
            announcements = announcements.Select(a => (object)new Dictionary<string, object?>
            {
                ["id"] = AccountSql.Id(a.Id), ["title"] = a.Title, ["body"] = a.Body, ["audience"] = a.Audience,
                ["sent_by"] = a.SentBy is { } by ? AccountSql.Id(by) : null, ["recipient_count"] = a.Recipients, ["attachment_count"] = a.Attachments,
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
        // AccountSql.Command prefixes every name with @, so these are "id0", not "@id0".
        var args = ids.Select((id, index) => (Name: $"id{index}", Value: (object?)id)).ToArray();
        var placeholders = string.Join(",", ids.Select((_, index) => $"@id{index}"));
        await using var cmd = AccountSql.Command(db, $"SELECT announcement_id,status,COUNT(*) FROM dbo.announcement_deliveries WHERE announcement_id IN ({placeholders}) GROUP BY announcement_id,status;", null, args);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) tally[reader.GetInt64(0)][reader.GetString(1)] = Convert.ToInt32(reader.GetValue(2));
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

    private static async Task<IResult> CreateAnnouncement(HttpContext http, JsonElement body, SpacebarDatabase database, SpacebarSnowflake snowflakes,
        IServiceProvider services, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        var actor = ClientCompatibility.UserId(http);
        var json = ParseBody(body);
        var content = OptionalText(json, "body", 4000)?.Trim() ?? "";
        var audience = OptionalText(json, "audience", 16) ?? "";
        if (audience is not ("everyone" or "staff" or "selected")) throw AdminPublishing.Bad("audience must be everyone, staff or selected");
        var selected = ParseRecipients(json, audience);
        var settings = services.GetRequiredService<InstanceSettings>();
        await using var db = await database.OpenAsync(ct);
        if (content.Length == 0 || content.Length > await MaxCharacters(db, ct))
            throw AdminPublishing.Bad("Announcement text exceeds the message limit or is empty");
        // Every selected id must name a real account before anything is queued.
        if (audience == "selected")
        {
            var real = Convert.ToInt32(await AccountSql.Command(db, $"SELECT COUNT(*) FROM dbo.users u WHERE {RealUser} AND u.id IN (SELECT CONVERT(bigint,[value]) FROM OPENJSON(@ids));",
                null, ("ids", JsonSerializer.Serialize(selected))).ExecuteScalarAsync(ct));
            if (real != selected.Length) throw AdminPublishing.Bad("One or more selected recipients are unavailable");
        }
        var official = await GetOfficialAccount(db, settings.Name, snowflakes, ct);
        var id = snowflakes.Next();
        var recipientCount = 0;
        await using (var tx = (SqlTransaction)await db.BeginTransactionAsync(ct))
        {
            // Same INSERT...SELECT as upstream (OUTPUT stands in for RETURNING). "everyone" is every real
            // account except the official account itself; "staff" is any account holding one of the three
            // staff rights or a staff-role membership.
            var filter = audience switch
            {
                "staff" => $"AND ((u.rights & {StaffRightsMask}) <> 0 OR u.id IN (SELECT m.user_id FROM dbo.staff_role_members m))",
                "selected" => "AND u.id IN (SELECT CONVERT(bigint,[value]) FROM OPENJSON(@selected))",
                _ => "",
            };
            await using (var insert = AccountSql.Command(db, "INSERT dbo.announcements (id,title,body,audience,sent_by,recipient_count,attachment_count,durable,created_at) VALUES (@id,NULL,@body,@audience,@sent,0,0,1,SYSUTCDATETIME());",
                tx, ("id", id), ("body", content), ("audience", audience), ("sent", actor)))
                await insert.ExecuteNonQueryAsync(ct);
            var args = new List<(string, object?)> { ("id", id), ("official", official.Id), ("selected", JsonSerializer.Serialize(selected)) };
            await using (var spool = AccountSql.Command(db, $"""
                INSERT dbo.announcement_deliveries (announcement_id,user_id,status,attempts,next_retry_at)
                OUTPUT inserted.user_id
                SELECT @id,u.id,'queued',0,SYSUTCDATETIME() FROM dbo.users u
                WHERE {RealUser} AND u.id<>@official {filter};
                """, tx, [.. args]))
            {
                await using var reader = await spool.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) recipientCount++;
            }
            if (audience == "selected" && recipientCount != selected.Length)
            {
                await tx.RollbackAsync(ct);
                throw AdminPublishing.Bad("One or more selected recipients are unavailable");
            }
            await using var update = AccountSql.Command(db, "UPDATE dbo.announcements SET recipient_count=@count WHERE id=@id;", tx, ("count", recipientCount), ("id", id));
            await update.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
        }
        // Do not wait for the worker's next tick: ask it to drain now, as upstream's runAnnouncementDeliveries does.
        // AddHostedService<T> registers T only as IHostedService, so resolve it through that service.
        if (services.GetService<IHostedService>() is OfficialDeliveryWorker worker) await worker.DeliverOutstanding(ct);
        else foreach (var hosted in services.GetServices<IHostedService>()) if (hosted is OfficialDeliveryWorker found) await found.DeliverOutstanding(ct);
        return Results.Json(new
        {
            id = AccountSql.Id(id), title = (string?)null, body = content, audience, sent_by = AccountSql.Id(actor),
            recipient_count = recipientCount, attachment_count = 0, durable = true,
            created_at = AdminPublishing.UtcIso(DateTime.UtcNow),
            delivery = new { queued = recipientCount, delivering = 0, delivered = 0, failed = 0 },
        }, statusCode: 201);
    });

    // ========================================================================
    // DELETE /api/admin/announcements/{announcementId} -- take the announcement and its DMs back
    // ========================================================================
    private static async Task<IResult> DeleteAnnouncement(long announcementId, SpacebarDatabase database, SpacebarEvents events, CancellationToken ct) => await AdminPublishing.Site(async () =>
    {
        await using var db = await database.OpenAsync(ct);
        var messages = new List<(long Id, long Channel, long Recipient)>();
        await using (var tx = (SqlTransaction)await db.BeginTransactionAsync(ct))
        {
            // Lock the announcement row so the worker cannot be mid-delivery on it (upstream: pessimistic_write).
            var found = await AccountSql.Command(db, "SELECT 1 FROM dbo.announcements WITH (UPDLOCK, HOLDLOCK) WHERE id=@id;", tx, ("id", announcementId)).ExecuteScalarAsync(ct);
            if (found is null) { await tx.RollbackAsync(ct); throw AdminPublishing.Missing("Unknown announcement"); }
            await using (var select = AccountSql.Command(db, "SELECT message_id,channel_id,user_id FROM dbo.announcement_messages WHERE announcement_id=@id;", tx, ("id", announcementId)))
            await using (var reader = await select.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) messages.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)));
            await AccountSql.Command(db, """
                DELETE dbo.announcement_messages WHERE announcement_id=@id;
                DELETE dbo.announcement_deliveries WHERE announcement_id=@id;
                DELETE dbo.announcements WHERE id=@id;
                """, tx, ("id", announcementId)).ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
        }
        await TakeBackMessages(db, events, messages, ct);
        return Results.NoContent();
    });

    /// <summary>
    /// deleteAnnouncementMessages: remove each DM (and its dependent rows) and emit MESSAGE_DELETE to the
    /// recipient the DM was sent to. `recipient` comes from the tracked announcement_messages row.
    /// </summary>
    internal static async Task TakeBackMessages(SqlConnection db, SpacebarEvents events, IReadOnlyList<(long Id, long Channel, long Recipient)> messages, CancellationToken ct)
    {
        foreach (var (id, channel, recipient) in messages)
        {
            await EfAdminReads.Write(db, null, async ctx =>
            {
                await ctx.Attachments.Where(a => a.MessageId == id).ExecuteDeleteAsync(ct);
                await ctx.MessageStickers.Where(s => s.MessageId == id).ExecuteDeleteAsync(ct);
                await ctx.MessageUserMentions.Where(m => m.MessageId == id).ExecuteDeleteAsync(ct);
                await ctx.MessageRoleMentions.Where(m => m.MessageId == id).ExecuteDeleteAsync(ct);
                return await ctx.Messages.Where(m => m.Id == id && m.ChannelId == channel).ExecuteDeleteAsync(ct);
            });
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
            // dbo.users.avatar is NOT NULL; an empty string is "no picture", the same value registration writes.
            // An empty SqlParameter is easy to bind as NULL; write the empty literal directly when clearing.
            var sql = avatar is null
                ? "UPDATE dbo.users SET avatar=N'' WHERE id=@id;"
                : "UPDATE dbo.users SET avatar=@avatar WHERE id=@id;";
            var rows = await AccountSql.Command(db, sql, null, ("id", official.Id), ("avatar", avatar ?? "")).ExecuteNonQueryAsync(ct);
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
        var rows = new List<Dictionary<string, object?>>();
        await using (var cmd = AccountSql.Command(db, """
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
            SELECT person.id, person.username, JSON_VALUE(person.data,'$.global_name'), person.discriminator, person.avatar,
                activity.channel_id, activity.last_message_at, activity.last_incoming_at
            FROM dbo.users person LEFT JOIN activity ON activity.user_id = person.id
            WHERE person.deleted = 0 AND person.bot = 0 AND person.system = 0 AND person.id <> @official
              AND (@search = '' OR CONVERT(varchar(20), person.id) = @search OR person.username LIKE @pattern ESCAPE '\'
                   OR JSON_VALUE(person.data,'$.global_name') LIKE @pattern ESCAPE '\')
            ORDER BY CASE WHEN activity.last_incoming_at IS NOT NULL THEN 0 ELSE 1 END, activity.last_incoming_at DESC,
                activity.last_message_at DESC, LOWER(person.username), person.id
            OFFSET @offset ROWS FETCH NEXT 51 ROWS ONLY;
            """, null, ("official", official.Id), ("search", search), ("pattern", pattern), ("offset", offset)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                rows.Add(new Dictionary<string, object?>
                {
                    ["id"] = AccountSql.Id(reader.GetInt64(0)), ["username"] = reader.GetString(1), ["global_name"] = reader.IsDBNull(2) ? null : reader.GetString(2),
                    ["discriminator"] = reader.GetString(3), ["avatar"] = reader.IsDBNull(4) ? null : reader.GetString(4),
                    ["channel_id"] = reader.IsDBNull(5) ? null : AccountSql.Id(reader.GetInt64(5)),
                    ["last_message_at"] = reader.IsDBNull(6) ? null : AdminPublishing.UtcIso(reader.GetDateTime(6)),
                    ["last_incoming_at"] = reader.IsDBNull(7) ? null : AdminPublishing.UtcIso(reader.GetDateTime(7)),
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

    internal static async Task<long?> FindConversation(SqlConnection db, long officialId, long userId, SqlTransaction? tx, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT TOP (1) c.id FROM dbo.channels c
            WHERE c.type=1 AND c.guild_id IS NULL
              AND EXISTS (SELECT 1 FROM dbo.recipients o WHERE o.channel_id=c.id AND o.user_id=@official)
              AND EXISTS (SELECT 1 FROM dbo.recipients p WHERE p.channel_id=c.id AND p.user_id=@user)
              AND NOT EXISTS (SELECT 1 FROM dbo.recipients x WHERE x.channel_id=c.id AND x.user_id NOT IN (@official,@user))
            ORDER BY c.id;
            """, tx, ("official", officialId), ("user", userId));
        return await cmd.ExecuteScalarAsync(ct) is long id ? id : null;
    }

    /// <summary>target(): a real, non-system user, else 404 "User not found".</summary>
    private static async Task<(long Id, string Username, string? GlobalName, string Discriminator, string? Avatar)> Target(SqlConnection db, long userId, CancellationToken ct)
    {
        var row = await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking()
            .Where(u => u.Id == userId && !u.Deleted && !u.Bot && !u.System)
            .Select(u => new { u.Id, u.Username, u.Data, u.Discriminator, u.Avatar })
            .FirstOrDefaultAsync(ct)) ?? throw new AdminPublishing.SiteError(404, "User not found");
        return (row.Id, row.Username, UserDataText(row.Data, "global_name"), row.Discriminator, row.Avatar);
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
        try { channel = await OfficialDelivery.SendSystemDm(db, events, snowflakes, official, user.Id, messageId, content, ct); }
        catch
        {
            // Upstream removes the audit entry when nothing was sent, unless the message itself exists.
            if (!await EfAdminReads.Read(db, null, ctx => ctx.Messages.AsNoTracking().AnyAsync(m => m.Id == messageId, CancellationToken.None)))
                await EfAdminReads.Write(db, null, ctx => ctx.AuditLogs.Where(a => a.Id == auditId).ExecuteDeleteAsync(CancellationToken.None));
            throw;
        }
        return Results.Json(new { id = AccountSql.Id(messageId), channel_id = AccountSql.Id(channel), timestamp = AdminPublishing.UtcIso(DateTime.UtcNow) }, statusCode: 201);
    });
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
        long recipientId, long messageId, string content, CancellationToken ct)
    {
await using var tx = (SqlTransaction)await db.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        // Idempotent like upstream's sendEncryptedSystemDM: if this message id was already delivered (the DM
        // committed but the bookkeeping after it did not), return its channel instead of failing on the key.
                long? existingChannel;
        await using (var existing = AccountSql.Command(db, "SELECT channel_id FROM dbo.messages WHERE id=@m;", tx, ("m", messageId)))
            existingChannel = await existing.ExecuteScalarAsync(ct) as long?;
        if (existingChannel is long already)
        {
            await tx.CommitAsync(ct);
            return already;
        }
var channelId = await OfficialCommunications.FindConversation(db, sender.Id, recipientId, tx, ct);
        var created = channelId is null;
        if (created)
        {
            // Same participant-set lock as OpenDm, so a staff reply and an announcement delivery to the same
            // user concurrently cannot create two channels.
            var participants = string.Join(',', new[] { sender.Id, recipientId }.Order().Select(x => x.ToString(CultureInfo.InvariantCulture)));
            var lockKey = "spacebar:dm:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(participants)));
            await using (var gate = AccountSql.Command(db, """
                DECLARE @result int;
                EXEC @result=sys.sp_getapplock @Resource=@key,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
                SELECT @result;
                """, tx, ("key", lockKey)))
                                if (Convert.ToInt32(await gate.ExecuteScalarAsync(ct)) < 0) throw new AdminPublishing.SiteError(503, "Could not acquire the DM creation lock; retry");
            channelId = await OfficialCommunications.FindConversation(db, sender.Id, recipientId, tx, ct);
            created = channelId is null;
        }
        if (created)
        {
            channelId = snowflakes.Next();
            await using var channel = AccountSql.Command(db, "INSERT dbo.channels (id,created_at,type,name,owner_id,flags,nsfw) VALUES (@c,SYSUTCDATETIME(),1,NULL,NULL,0,0);", tx, ("c", channelId));
            await channel.ExecuteNonQueryAsync(ct);
            // Both parties are open: this DM exists because a message is being delivered into it, so the
            // recipient must see it in their list straight away (upstream reopenDirectMessage).
            await using var recipients = AccountSql.Command(db, "INSERT dbo.recipients (id,channel_id,user_id,closed) VALUES (@a,@c,@sender,0),(@b,@c,@recipient,0);", tx,
                ("a", snowflakes.Next()), ("c", channelId), ("sender", sender.Id), ("b", snowflakes.Next()), ("recipient", recipientId));
            await recipients.ExecuteNonQueryAsync(ct);
        }
        // Reopen the DM for the recipient if they had closed it (ReopenDms): a new message makes it visible again.
        await AccountSql.Command(db, "UPDATE dbo.recipients SET closed=0 WHERE channel_id=@c AND user_id=@recipient AND closed=1;", tx, ("c", channelId), ("recipient", recipientId)).ExecuteNonQueryAsync(ct);
        var timestamp = DateTime.UtcNow;
        await using (var message = AccountSql.Command(db, """
            INSERT dbo.messages (id,channel_id,guild_id,author_id,member_id,content,[timestamp],tts,mention_everyone,embeds,reactions,nonce,type,flags,message_reference,message_reference_id,message_snapshots,poll,components)
            VALUES (@m,@c,NULL,@author,NULL,@content,@date,0,0,N'[]',N'[]',NULL,0,0,NULL,NULL,N'[]',NULL,NULL);
            UPDATE dbo.channels SET last_message_id=CASE WHEN last_message_id>@m THEN last_message_id ELSE @m END WHERE id=@c;
            """, tx, ("m", messageId), ("c", channelId), ("author", sender.Id), ("content", content), ("date", timestamp)))
                        await message.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        // Gateway delivery mirrors what the chat path emits after commit: CHANNEL_CREATE when the channel is
        // new (both participants), then MESSAGE_CREATE to the recipient.
        if (created)
        {
            var channelJson = new { id = AccountSql.Id(channelId.Value), type = 1 };
            events.PublishToUser(recipientId, "CHANNEL_CREATE", channelJson);
            events.PublishToUser(sender.Id, "CHANNEL_CREATE", channelJson);
        }
        events.PublishToUser(recipientId, "MESSAGE_CREATE", new
        {
            id = AccountSql.Id(messageId), channel_id = AccountSql.Id(channelId.Value), author = new
            {
                id = AccountSql.Id(sender.Id), username = sender.Username, discriminator = sender.Discriminator, global_name = sender.GlobalName, avatar = sender.Avatar,
            },
            content, timestamp = AdminPublishing.UtcIso(timestamp), edited_timestamp = (string?)null, tts = false, mention_everyone = false, mentions = Array.Empty<object>(),
            embeds = Array.Empty<object>(), attachments = Array.Empty<object>(), reactions = Array.Empty<object>(), type = 0, flags = 0,
        });
        return channelId.Value;
    }
}

