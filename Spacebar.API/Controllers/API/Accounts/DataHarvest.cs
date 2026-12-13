// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac3 src/api/routes/users/@me/harvest.ts + src/api/routes/data-packages/#token.ts
// + src/api/util/utility/harvest.ts (GDPR "data package" export). Scoped down from upstream's six-backend
// export (Account/Analytics/Activities/Messages/Servers/Zendesk) to a real Account backend plus an empty
// placeholder for the others the caller asked for -- the point of this slice is a genuine poll/enqueue/
// download lifecycle, not a byte-for-byte reproduction of every other slice's export format.
//
// Partial file of AccountEndpoints to reuse its private helpers (Me/Error/Field) and the SignedTicket
// helper from EmailPhoneVerification.cs; owns its own MapDataHarvest(app) entry point for the same reason
// that file does.
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private static readonly string[] HarvestBackends = ["Account", "Analytics", "Activities", "Messages", "Servers", "Zendesk"];

    public static void MapDataHarvest(this WebApplication app)
    {
        var api = app.MapGroup("/api");
        api.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(context); }
            catch (AccountError e) { return e.Result; }
            catch (SqlException e) when (e.Number == 1205) { return Error(409, 0, "Concurrent update. Retry the request."); }
        });

        api.MapGet("/data-packages/{token}", GetDataPackage);
        var auth = api.MapGroup("");
        auth.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var sessions = http.RequestServices.GetRequiredService<SpacebarSessions>();
            var identity = await sessions.AuthenticateAsync(http.Request.Headers.Authorization.ToString(), Ip(http), Fingerprint(http), http.RequestAborted);
            if (identity is null) return SpacebarHttp.Unauthenticated(http.Request);
            http.Items[typeof(SpacebarSessions.Identity)] = identity;
            return await next(context);
        });

        auth.MapGet("/users/@me/harvest", GetHarvest);
        auth.MapPost("/users/@me/harvest", PostHarvest);
    }

    private static string DownloadUrl(IConfiguration config, byte[] secret, long userId, long jobId)
    {
        var token = SignedTicket.Issue(secret, "harvest", new() { ["uid"] = AccountSql.Id(userId), ["hid"] = AccountSql.Id(jobId) }, TimeSpan.FromDays(14));
        var origin = (config["Spacebar:PublicOrigin"] ?? "http://localhost:3001").TrimEnd('/');
        return $"{origin}/api/data-packages/{token}";
    }

    // Pinned harvest.ts HarvestRecord shape (state/status/backends object/metadata plus the native
    // download_url convenience; upstream emails that link instead of returning it).
    private static object ProjectHarvest(IConfiguration config, byte[] secret, long userId, Data.Entities.HarvestJob job, string? email)
    {
        bool done = job.Status == "completed", failed = job.Status == "failed";
        var requested = JsonSerializer.Deserialize<string[]>(job.Backends) ?? [];
        var backends = new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var name in requested) backends[name.ToLowerInvariant()] = done ? "EXTRACTED" : "INITIAL";
        var created = AccountSql.Utc(job.RequestedAt);
        var updated = job.CompletedAt is DateTime changed ? AccountSql.Utc(changed) : created;
        return new
        {
            harvest_id = AccountSql.Id(job.Id),
            user_id = AccountSql.Id(userId),
            email = email ?? "",
            state = done ? "DELIVERED" : failed ? "FAILED" : "INCOMPLETE",
            status = done ? 3 : failed ? 2 : 0,
            created_at = created,
            completed_at = job.CompletedAt is DateTime completed ? AccountSql.Utc(completed) : (DateTimeOffset?)null,
            polled_at = (DateTimeOffset?)null,
            updated_at = updated,
            backends,
            shadow_run = false,
            harvest_metadata = new { user_is_staff = false, sla_email_sent = false, bypass_cooldown = false, is_provisional = false },
            download_url = done ? DownloadUrl(config, secret, userId, job.Id) : null,
        };
    }

    private static async Task<IResult> GetHarvest(HttpContext http, SpacebarDatabase database, IConfiguration config, CancellationToken ct)
    {
        var me = Me(http);
        await using var db = await database.OpenAsync(ct);
        // Plain TOP(1) read, newest job first, on the caller's autocommit connection.
        Data.Entities.HarvestJob? job;
        await using (var ef = EfAccountReads.Bound(db))
            job = await EfAccountReads.LatestHarvest(ef, me.UserId, ct);
        if (job is null) return Results.NoContent();
        await using var email = AccountSql.Command(db, "SELECT email FROM dbo.users WHERE id=@id;", null, ("id", me.UserId));
        var address = await email.ExecuteScalarAsync(ct) as string;
        var secret = await SignedTicket.Secret(db, null, "security_accountTicketKey", ct);
        return Results.Json(ProjectHarvest(config, secret, me.UserId, job, address));
    }

    private static async Task<IResult> PostHarvest(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, IConfiguration config, CancellationToken ct)
    {
        var me = Me(http);
        var backends = new List<string>();
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("backends", out var requested) && requested.ValueKind == JsonValueKind.Array)
            foreach (var item in requested.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && HarvestBackends.Contains(item.GetString()) && !backends.Contains(item.GetString()!))
                    backends.Add(item.GetString()!);
        if (backends.Count == 0) backends.AddRange(HarvestBackends);

        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using (var existing = AccountSql.Command(db, "SELECT 1 FROM dbo.harvest_jobs WITH (UPDLOCK,HOLDLOCK) WHERE user_id=@id AND status='pending';", tx, ("id", me.UserId)))
            if (await existing.ExecuteScalarAsync(ct) is not null)
            {
                await tx.RollbackAsync(ct);
                return Error(400, 0, "You already have a pending data package request.");
            }
        var jobId = snowflakes.Next();
        var backendsJson = JsonSerializer.Serialize(backends);
        // Single-row insert on the caller's connection and transaction (after the UPDLOCK probe above).
        await using (var ef = EfAccountReads.Bound(db, tx))
            await EfAccountReads.InsertHarvest(ef, jobId, me.UserId, backendsJson, ct);
        await tx.CommitAsync(ct);

        // Fire-and-forget on a fresh DI scope: this outlives the current request, so it must never
        // dereference http.RequestServices after the handler returns (same rule GatewayEndpoints'
        // CreateCleanup documents for its own post-request background work).
        var scopeFactory = http.RequestServices.GetRequiredService<IServiceScopeFactory>();
        _ = Task.Run(() => BuildHarvestAsync(scopeFactory, me.UserId, jobId, backends));

        await using var address = AccountSql.Command(db, "SELECT email FROM dbo.users WHERE id=@id;", null, ("id", me.UserId));
        var secret = await SignedTicket.Secret(db, null, "security_accountTicketKey", ct);
        return Results.Json(ProjectHarvest(config, secret, me.UserId,
            new Data.Entities.HarvestJob { Id = jobId, UserId = me.UserId, Status = "pending", Backends = backendsJson, RequestedAt = DateTime.UtcNow },
            await address.ExecuteScalarAsync(ct) as string));
    }

    private static async Task<List<Dictionary<string,object?>>> HarvestRows(SqlConnection db, string sql, CancellationToken ct, params (string Name, object? Value)[] parameters)
    {
        await using var cmd = AccountSql.Command(db, sql, null, parameters);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<Dictionary<string,object?>>();
        while (await reader.ReadAsync(ct)) rows.Add(AccountSql.Row(reader));
        return rows;
    }

    private static async Task BuildHarvestAsync(IServiceScopeFactory scopeFactory, long userId, long jobId, List<string> backends)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = cts.Token;
        using var scope = scopeFactory.CreateScope();
        var services = scope.ServiceProvider;
        try
        {
            await using var db = await services.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
            byte[] zip;
            using (var memory = new MemoryStream())
            {
                using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
                {
                    void Add(string name, string content)
                    {
                        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
                        using var entryStream = entry.Open();
                        var bytes = Encoding.UTF8.GetBytes(content);
                        entryStream.Write(bytes, 0, bytes.Length);
                    }
                    void AddJson(string name, object value) => Add(name, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
                    Add("README.txt", "This is your data package.\n\nAccount/user.json has your account, settings, connections and relationships.\nServers/index.json lists the servers you are in, with details in Servers/<id>/guild.json.\nMessages/index.json lists every channel you sent messages in, and Messages/c<id>/messages.json has those messages.\n");
                    if (backends.Contains("Account"))
                    {
                        // Pinned harvest.ts Account backend: private user + legacy settings + connections + relationships.
                        var user = await ReadUser(db, userId, true, null, ct);
                        var settings = await ReadSettings(db, userId, null, ct);
                        var connections = await HarvestRows(db, "SELECT type,external_id,name FROM dbo.connected_accounts WHERE user_id=@u ORDER BY id;", ct, ("u", userId));
                        var relationships = await HarvestRows(db, """
                            SELECT r.to_id,r.type,r.nickname,u.username,u.discriminator,JSON_VALUE(u.data,'$.global_name') AS global_name,u.avatar
                            FROM dbo.relationships r JOIN dbo.users u ON u.id=r.to_id WHERE r.from_id=@u ORDER BY r.to_id;
                            """, ct, ("u", userId));
                        await using var created = AccountSql.Command(db, "SELECT CONVERT(varchar(33),created_at,126)+'Z' FROM dbo.users WHERE id=@u;", null, ("u", userId));
                        var account = new Dictionary<string,object?>(user)
                        {
                            ["created_at"] = await created.ExecuteScalarAsync(ct),
                            ["settings"] = settings,
                            ["connections"] = connections.Select(x => new { type = x["type"], id = x["external_id"], name = x["name"] }).ToList(),
                            ["relationships"] = relationships.Select(x => new
                            {
                                id = x["to_id"], type = x["type"], nickname = x["nickname"],
                                user = new { username = x["username"], discriminator = x["discriminator"], global_name = x["global_name"], avatar = x["avatar"] }
                            }).ToList(),
                        };
                        AddJson("Account/user.json", account);
                    }
                    if (backends.Contains("Servers"))
                    {
                        // Pinned harvest.ts Servers backend.
                        var guilds = await HarvestRows(db, """
                            SELECT g.id,g.name,g.owner_id,m.nick,CONVERT(varchar(33),m.joined_at,126)+'Z' AS joined_at
                            FROM dbo.members m JOIN dbo.guilds g ON g.id=m.guild_id WHERE m.id=@u ORDER BY g.id;
                            """, ct, ("u", userId));
                        AddJson("Servers/index.json", guilds.ToDictionary(x => x["id"]?.ToString() ?? "", x => x["name"]));
                        foreach (var guild in guilds)
                        {
                            var gid = guild["id"]?.ToString() ?? "";
                            AddJson($"Servers/{gid}/guild.json", new
                            {
                                id = gid, name = guild["name"], owner = guild["owner_id"]?.ToString() == AccountSql.Id(userId),
                                nick = guild["nick"], joined_at = guild["joined_at"]
                            });
                        }
                    }
                    if (backends.Contains("Messages"))
                    {
                        // Pinned harvest.ts Messages backend: every message the user authored, grouped per channel.
                        var messages = await HarvestRows(db, """
                            SELECT id,channel_id,content,CONVERT(varchar(33),timestamp,126)+'Z' AS timestamp
                            FROM dbo.messages WHERE author_id=@u ORDER BY id DESC;
                            """, ct, ("u", userId));
                        var byChannel = messages.GroupBy(m => m["channel_id"]?.ToString() ?? "").Where(g => g.Key.Length > 0)
                            .ToDictionary(g => g.Key, g => g.ToList());
                        var ids = JsonSerializer.Serialize(byChannel.Keys);
                        var channels = await HarvestRows(db, """
                            SELECT c.id,c.name,c.type,c.guild_id,g.name AS guild_name
                            FROM dbo.channels c LEFT JOIN dbo.guilds g ON g.id=c.guild_id
                            WHERE c.id IN (SELECT TRY_CONVERT(bigint,value) FROM OPENJSON(@ids));
                            """, ct, ("ids", ids));
                        var recipients = await HarvestRows(db, """
                            SELECT r.channel_id,u.username FROM dbo.recipients r JOIN dbo.users u ON u.id=r.user_id
                            WHERE r.channel_id IN (SELECT TRY_CONVERT(bigint,value) FROM OPENJSON(@ids)) AND r.user_id<>@u;
                            """, ct, ("ids", ids), ("u", userId));
                        var attachments = await HarvestRows(db, """
                            SELECT message_id,filename FROM dbo.attachments
                            WHERE message_id IN (SELECT id FROM dbo.messages WHERE author_id=@u);
                            """, ct, ("u", userId));
                        var attachmentText = attachments.GroupBy(a => a["message_id"]?.ToString() ?? "")
                            .ToDictionary(g => g.Key, g => string.Join(" ", g.Select(x => x["filename"])));
                        var index = new Dictionary<string,object?>();
                        foreach (var (channelId, list) in byChannel)
                        {
                            var channel = channels.FirstOrDefault(c => c["id"]?.ToString() == channelId);
                            var guildName = channel?["guild_name"]?.ToString();
                            var channelName = channel?["name"]?.ToString();
                            var names = recipients.Where(x => x["channel_id"]?.ToString() == channelId).Select(x => x["username"]?.ToString()).ToList();
                            index[channelId] = guildName is not null ? $"{channelName} in {guildName}"
                                : names.Count > 0 ? $"Direct Message with {string.Join(", ", names)}" : channelName;
                            AddJson($"Messages/c{channelId}/channel.json", new
                            {
                                id = channelId, type = channel?["type"], name = channelName,
                                guild = guildName is null ? null : new { id = channel?["guild_id"]?.ToString(), name = guildName }
                            });
                            AddJson($"Messages/c{channelId}/messages.json", list.Select(m => new
                            {
                                ID = m["id"], Timestamp = m["timestamp"], Contents = m["content"] ?? "",
                                Attachments = attachmentText.GetValueOrDefault(m["id"]?.ToString() ?? "") ?? ""
                            }).Reverse());
                        }
                        AddJson("Messages/index.json", index);
                    }
                    if (backends.Contains("Activities"))
                    {
                        // Session activity snapshots (presence activity objects the account broadcast).
                        var sessions = await HarvestRows(db, """
                            SELECT session_id,status,activities,client_info,CONVERT(varchar(33),last_seen,126)+'Z' AS last_seen
                            FROM dbo.sessions WHERE user_id=@u ORDER BY last_seen DESC;
                            """, ct, ("u", userId));
                        AddJson("Activities/sessions.json", sessions.Select(s => new
                        {
                            session_id = s["session_id"], status = s["status"],
                            activities = s["activities"] is string raw ? JsonSerializer.Deserialize<JsonElement>(raw) : (JsonElement?)null,
                            client_info = s["client_info"], last_seen = s["last_seen"],
                        }));
                    }
                    if (backends.Contains("Analytics"))
                    {
                        var analytics = await HarvestRows(db, """
                            SELECT
                              (SELECT COUNT(*) FROM dbo.messages WHERE author_id=@u) AS message_count,
                              (SELECT COUNT(*) FROM dbo.members WHERE id=@u) AS guild_count,
                              (SELECT COUNT(*) FROM dbo.relationships WHERE from_id=@u) AS relationship_count,
                              (SELECT COUNT(*) FROM dbo.attachments a JOIN dbo.messages m ON m.id=a.message_id WHERE m.author_id=@u) AS attachment_count;
                            """, ct, ("u", userId));
                        AddJson("Analytics/summary.json", analytics.FirstOrDefault() ?? new Dictionary<string, object?>());
                    }
                    if (backends.Contains("Zendesk")) AddJson("Zendesk/tickets.json", Array.Empty<object>());
                }
                zip = memory.ToArray();
            }
            var key = $"harvests/{AccountSql.Id(userId)}/{AccountSql.Id(jobId)}.zip";
            var media = new MediaStore(services.GetRequiredService<IConfiguration>(), services.GetRequiredService<IHostEnvironment>().ContentRootPath);
            await media.Write(key, zip, ct);
            // completed_at is the server clock (SYSUTCDATETIME()), matching the requested_at default so
            // the two timestamps never disagree by the client's clock skew.
            await using var update = AccountSql.Command(db, "UPDATE dbo.harvest_jobs SET status='completed', file_key=@key, completed_at=SYSUTCDATETIME() WHERE id=@id;",
                null, ("key", key), ("id", jobId));
            await update.ExecuteNonQueryAsync(ct);
        }
        catch
        {
            try
            {
                await using var db = await services.GetRequiredService<SpacebarDatabase>().OpenAsync(CancellationToken.None);
                // Same server clock as the completion write above.
                await using var fail = AccountSql.Command(db, "UPDATE dbo.harvest_jobs SET status='failed', completed_at=SYSUTCDATETIME() WHERE id=@id;", null, ("id", jobId));
                await fail.ExecuteNonQueryAsync(CancellationToken.None);
            }
            catch { /* best effort: leave the job 'pending' for the next poll rather than throw from a background task */ }
        }
    }

    private static async Task<IResult> GetDataPackage(string token, SpacebarDatabase database, IConfiguration config, IHostEnvironment env, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var secret = await SignedTicket.Secret(db, null, "security_accountTicketKey", ct);
        var claims = SignedTicket.Read(secret, "harvest", token);
        if (claims is null || !claims.TryGetValue("uid", out var uidText) || !claims.TryGetValue("hid", out var hidText) ||
            !long.TryParse(uidText, out var uid) || !long.TryParse(hidText, out var hid))
            return Error(404, 0, "Unknown data package");

        // Plain autocommit lookup on the caller's connection.
        string? key;
        await using (var ef = EfAccountReads.Bound(db))
            key = await EfAccountReads.CompletedHarvestKey(ef, hid, uid, ct);
        if (key is null) return Error(404, 0, "Unknown data package");

        var media = new MediaStore(config, env.ContentRootPath);
        var file = await media.OpenAsync(key, false, ct);
        if (file is null) return Error(404, 0, "Unknown data package");
        return Results.File(file, "application/zip", $"package-{hidText}.zip");
    }
}
