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

    private static object ProjectHarvest(IConfiguration config, byte[] secret, long userId, long jobId, string status, string backendsJson, DateTimeOffset requestedAt, DateTimeOffset? completedAt) => new
    {
        harvest_id = AccountSql.Id(jobId),
        user_id = AccountSql.Id(userId),
        status,
        backends = JsonSerializer.Deserialize<JsonElement>(backendsJson),
        created_at = requestedAt,
        completed_at = completedAt,
        download_url = status == "completed" ? DownloadUrl(config, secret, userId, jobId) : null,
    };

    private static async Task<IResult> GetHarvest(HttpContext http, SpacebarDatabase database, IConfiguration config, CancellationToken ct)
    {
        var me = Me(http);
        await using var db = await database.OpenAsync(ct);
        // Plain TOP(1) read, newest job first, on the caller's autocommit connection.
        Data.Entities.HarvestJob? job;
        await using (var ef = EfAccountReads.Bound(db))
            job = await EfAccountReads.LatestHarvest(ef, me.UserId, ct);
        if (job is null) return Results.NoContent();
        var jobId = job.Id;
        var status = job.Status;
        var backends = job.Backends;
        var requestedAt = AccountSql.Utc(job.RequestedAt);
        var completedAt = job.CompletedAt is DateTime done ? AccountSql.Utc(done) : (DateTimeOffset?)null;
        var secret = await SignedTicket.Secret(db, null, "security_accountTicketKey", ct);
        return Results.Json(ProjectHarvest(config, secret, me.UserId, jobId, status, backends, requestedAt, completedAt));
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

        return Results.Json(new
        {
            harvest_id = AccountSql.Id(jobId),
            user_id = AccountSql.Id(me.UserId),
            status = "pending",
            backends,
            created_at = DateTimeOffset.UtcNow,
            completed_at = (DateTimeOffset?)null,
            download_url = (string?)null,
        });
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
                    Add("README.txt", "This is your data package.\n\nAccount/user.json has your account details.\n");
                    if (backends.Contains("Account"))
                    {
                        // Plain autocommit account projection on this background connection.
                        (string Username, string Discriminator, string? Email, string? Phone, DateTime CreatedAt)? accountRow;
                        await using (var ef = EfAccountReads.Bound(db))
                            accountRow = await EfAccountReads.HarvestAccount(ef, userId, ct);
                        if (accountRow is { } row)
                        {
                            var account = new
                            {
                                id = AccountSql.Id(userId),
                                username = row.Username,
                                discriminator = row.Discriminator,
                                email = row.Email,
                                phone = row.Phone,
                                created_at = AccountSql.Utc(row.CreatedAt),
                            };
                            Add("Account/user.json", JsonSerializer.Serialize(account, new JsonSerializerOptions { WriteIndented = true }));
                        }
                    }
                    // Analytics/Activities/Messages/Servers/Zendesk: this port does not reproduce those
                    // backends' upstream export formats; record that they were requested so the archive
                    // shape stays honest instead of silently fabricating data for them.
                    foreach (var backend in backends.Where(b => b != "Account"))
                        Add($"{backend}/index.json", "{}\n");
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
