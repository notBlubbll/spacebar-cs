// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class CommunityEndpoints
{
    private const long Kick = 1L << 1, Ban = 1L << 2, ManageChannels = 1L << 4,
        ManageGuild = 1L << 5, ViewAudit = 1L << 7, ManageExpressions = 1L << 30;
    private const string PublicUserFields = "u.id,u.username,u.discriminator,u.avatar,u.bot,u.[system],u.banner,u.accent_color,u.public_flags,u.avatar_decoration_data";
    private static readonly string[] JsonColumns = ["features", "roles", "groups", "user", "guild", "profile", "channel", "inviter", "localizations", "changes", "options", "avatar_decoration_data", "trigger_metadata", "actions", "exempt_roles", "exempt_channels", "primary_category", "colors", "permission_overwrites", "tags_json"];

    public static void MapCommunity(this WebApplication app)
    {
        // Documented invite/game shapes for PR #598 (InviteGameDocs.cs). Middleware, so it is
        // registered before the route tables but only wraps the existing handlers.
        InviteGameDocs.Map(app);
        DiscoveryIndexWorkerRegistration.Register(app);
        var api = app.MapGroup("/api");
        MapInvites(api);
        MapModeration(api);
        MapDiscovery(api);
        MapExpressions(api);
        MapSoundboard(api);
        // Shop, application directory, GIF autocomplete and profile-badge detail
        // (StoreCatalog / ApplicationDirectory / GifsAndBadges). Same partial class.
        MapStoreDirectory(api);
        // docs.discord.food store.mdx routes (Docs/StoreDocGaps.cs consolidated here).
        StoreDocs.Map(app);
        ChatEndpoints.MapThreadRoutes(app);
    }

    private static void Route(RouteGroupBuilder api, string method, string path, Func<Request,Task<IResult>> handler, bool anonymous = false)
    {
        var endpoint = api.MapMethods(path, [method], (Func<HttpContext,Task<IResult>>)(async http =>
        {
            var ct = http.RequestAborted;
            try
            {
                var services = http.RequestServices;
                long? user = anonymous ? null : await services.GetRequiredService<SpacebarSessions>().FindUserAsync(http.Request.Headers.Authorization,ct);
                if (!anonymous && user is null) return SpacebarHttp.Unauthenticated(http.Request);
                await using var db = await services.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
                await using var request = new Request(http, db, user ?? 0);
                return await handler(request);
            }
            catch (Failure e) { return Results.Json(new { code = e.Code, message = e.Message }, statusCode: e.Status); }
            catch (GuildError e) { return e.Result; }
            catch (JsonException) { return Results.Json(new { code = 50035, message = "Invalid JSON body" }, statusCode: 400); }
            catch (BadHttpRequestException e) { return Results.Json(new { code = 50035, message = e.Message }, statusCode: e.StatusCode); }
            catch (InvalidDataException) { return Results.Json(new { code = 50035, message = "Invalid form data" }, statusCode: 400); }
            catch (SqlException e) when (e.Number is 1205 or 2601 or 2627) { return Results.Json(new { code = 0, message = "Conflicting community operation; retry" }, statusCode: 409); }
        }));
        // The contract middleware applies the upstream OpenAPI auth requirement before the
        // handler runs; mark the endpoint anonymous so it skips that check too.
        if (anonymous) endpoint.WithMetadata(new Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute());
    }

    private sealed class Failure(int status, int code, string message) : Exception(message)
    {
        public int Status => status;
        public int Code => code;
    }
    private static Failure Invalid(string message) => new(400, 50035, message);
    private static Failure Forbidden() => new(403, 50013, "Missing Permissions");
    private static Failure Missing(int code, string resource) => new(404, code, "Unknown " + resource);
    private static string Id(long id) => AccountSql.Id(id);
    private static long ParseId(string? text, string name) => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : throw Invalid("Invalid " + name);
    private static string? Text(JsonElement obj, string key, int max, int min = 0, bool required = false)
    {
        if (!obj.TryGetProperty(key, out var v) || v.ValueKind == JsonValueKind.Null)
            return required ? throw Invalid(key + " is required") : null;
        if (v.ValueKind != JsonValueKind.String || v.GetString() is not string text || text.Length < min || text.Length > max) throw Invalid("Invalid " + key);
        return text;
    }
    private static int Number(JsonElement obj, string key, int fallback, int min, int max)
    {
        if (!obj.TryGetProperty(key, out var v)) return fallback;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var n) || n < min || n > max) throw Invalid("Invalid " + key);
        return n;
    }
    private static bool Bool(JsonElement obj, string key, bool fallback)
    {
        if (!obj.TryGetProperty(key, out var v)) return fallback;
        return v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => throw Invalid("Invalid " + key) };
    }
    private static string[] IdArray(JsonElement obj, string key, int max)
    {
        if (!obj.TryGetProperty(key, out var value)) return [];
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > max) throw Invalid("Invalid " + key);
        return value.EnumerateArray().Select(x => Id(ParseId(x.ValueKind == JsonValueKind.String ? x.GetString() : null, key))).Distinct().ToArray();
    }

    private sealed class Request(HttpContext http, SqlConnection db, long user) : IAsyncDisposable
    {
        public HttpContext Http => http;
        public long User => user;
        public SqlConnection Db => db;
        public CancellationToken Ct => http.RequestAborted;
        public SqlTransaction? Tx { get; private set; }
        public string Param(string name) => (string)http.Request.RouteValues[name]!;
        public long Key(string name) => ParseId(Param(name), name);
        public long Guild => Key("guild_id");
        public long Next() => http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next();
        public SpacebarEvents Events => http.RequestServices.GetRequiredService<SpacebarEvents>();
        public string? Query(string name) => http.Request.Query.TryGetValue(name, out var v) ? v.ToString() : null;
        public int QueryInt(string key, int fallback, int min, int max) => Query(key) is not string text ? fallback :
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max ? n : throw Invalid("Invalid " + key);
        public async Task<JsonElement> Body(bool optional = false)
        {
            if (optional && http.Request.ContentLength is null or 0 && !http.Request.Headers.ContainsKey("Transfer-Encoding")) return JsonSerializer.SerializeToElement(new { });
            using var doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: Ct);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw Invalid("Expected a JSON object");
            return doc.RootElement.Clone();
        }
        public async Task Begin() => Tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, Ct);
        public async Task Commit()
        {
            await Tx!.CommitAsync(Ct);
            await Tx.DisposeAsync();
            Tx = null;
        }
        public async ValueTask DisposeAsync() { if (Tx != null) await Tx.DisposeAsync(); }
        public async Task<int> Execute(string sql, params (string,object?)[] args)
        {
            await using var cmd = AccountSql.Command(db, sql, Tx, args);
            return await cmd.ExecuteNonQueryAsync(Ct);
        }
        public async Task<object?> Scalar(string sql, params (string,object?)[] args)
        {
            await using var cmd = AccountSql.Command(db, sql, Tx, args);
            var result = await cmd.ExecuteScalarAsync(Ct);
            return result is DBNull ? null : result;
        }
        public async Task<List<Dictionary<string,object?>>> Rows(string sql, params (string,object?)[] args)
        {
            await using var cmd = AccountSql.Command(db, sql, Tx, args);
            await using var reader = await cmd.ExecuteReaderAsync(Ct);
            var rows = new List<Dictionary<string,object?>>();
            while (await reader.ReadAsync(Ct)) rows.Add(AccountSql.Row(reader, JsonColumns));
            return rows;
        }
        public async Task<bool> HasGuild(long guild, long who, long permission)
        {
            var authority = await ChannelAccess.GuildAsync(new GuildStore(db, Tx, Ct), who, guild);
            return authority != null && (authority.Bits & (ulong)permission) == (ulong)permission;
        }
        public async Task GuildPermission(long guild, long permission)
        {
            if (!await HasGuild(guild, user, permission)) throw Forbidden();
        }
        public async Task ChannelPermission(long channel, ulong permission)
        {
            ulong mask = permission | GuildPerm.View;
            if ((await ChannelAccess.BitsAsync(new GuildStore(db,Tx,Ct), user, channel) & mask) != mask) throw Forbidden();
        }
        public async Task Right(int bit)
        {
            // EF twin of the raw rights probe (SELECT rights FROM dbo.users WHERE id=@u);
            // Bound shares the request's connection and joins its pending SqlTransaction if any.
            await using var ctx = EfCommunityReads.Bound(Db, Tx);
            var data = await ctx.Users.Where(u => u.Id == user).Select(u => u.Rights).FirstOrDefaultAsync(Ct);
            // Same ulong parse as the raw probe: a stored negative/oversized value stays Forbidden.
            if (!ulong.TryParse(data.ToString(CultureInfo.InvariantCulture), out var rights) || (rights & (1UL | 1UL << bit)) == 0) throw Forbidden();
        }
        public async Task<T> Setting<T>(string key, T fallback)
        {
            var section = http.RequestServices.GetRequiredService<IConfiguration>().GetSection("Spacebar:" + key.Replace('_',':'));
            if (section.Value!=null) return section.Get<T>()!;
            var value = await Scalar("SELECT [value] FROM dbo.config WHERE [key]=@key", ("key",key));
            return value is string json ? JsonSerializer.Deserialize<T>(json)! : fallback;
        }
        public async Task Audit(long guild, long? target, int action, string? reason = null, object? options = null, object? changes = null)
        {
            if (http.Request.Headers.TryGetValue("X-Audit-Log-Reason", out var header)) reason = Uri.UnescapeDataString(header.ToString());
            if (reason?.Length > 512) throw Invalid("Audit reason exceeds 512 characters");
            // The pinned upstream schema has *two* FKs on audit_logs.target_id (users and guilds).
            // Preserve arbitrary object targets in the JSON options; the read projection also accepts historical target_id rows.
            await Execute("""
                INSERT dbo.audit_logs (id,guild_id,target_id,user_id,action_type,changes,options,reason)
                VALUES (@id,@g,NULL,@u,@action,@changes,CASE WHEN @t IS NULL THEN @options ELSE JSON_MODIFY(COALESCE(@options,'{}'),'$._target',@t) END,@reason)
                """, ("id",Next()),("g",guild),("t",target?.ToString(CultureInfo.InvariantCulture)),("u",user),("action",action),("changes",JsonSerializer.Serialize(changes ?? Array.Empty<object>())),
                ("options",options is null ? null : JsonSerializer.Serialize(options)),("reason",reason));
        }
        public async Task Publish(long guild, string name, object payload, long permission = 0, long? channel = null)
        {
            // EF twin of the raw recipient probe (SELECT id FROM dbo.members WHERE guild_id=@g);
            // the join permission re-checks stay raw. Bound reuses the request connection and
            // observes its pending transaction (all current callers publish after Commit).
            await using var ctx = EfCommunityReads.Bound(Db, Tx);
            var recipients = await ctx.Members.Where(m => m.GuildId == guild).Select(m => m.Id).ToListAsync(Ct);
            foreach (long recipient in recipients)
            {
                if (permission != 0 && !(channel.HasValue ? await ChannelAccess.HasAsync(db,recipient,channel.Value,(ulong)permission,Ct) : await HasGuild(guild,recipient,permission))) continue;
                Events.PublishToUser(recipient, name, payload);
            }
        }
    }
}
