// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 src/api/routes/users/@me/relationships.ts:180-247
// (PUT/DELETE .../relationships/:user_id/ignore). Same partial class as RelationshipEndpoints.cs, so this
// reuses its RelationshipRows()/Me()/Error()/Friend-Blocked-Incoming-Outgoing instead of duplicating them.
// A standalone route group (RelationshipEndpoints.MapAccounts's own "auth" RouteGroupBuilder is local to
// that method) with its own session-identity filter, same shape as Accounts/WebPushDevices.cs's. Not wired
// from Program.cs by this agent -- see .opencode-findings/chat-accounts-extra-implementation.md for the
// exact app.MapRelationshipsIgnore() line.
using System.Data;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    public static void MapRelationshipsIgnore(this WebApplication app)
    {
        var group = app.MapGroup("/api/users/@me/relationships");
        group.AddEndpointFilter(async (context, next) =>
        {
            try { return await next(context); }
            catch (AccountError e) { return e.Result; }
            catch (SqlException e) when (e.Number == 1205) { return Error(409, 0, "Concurrent update. Retry the request."); }
        });
        group.AddEndpointFilter(RequireIdentity);
        group.MapPut("/{userId:long}/ignore", PutIgnore);
        group.MapDelete("/{userId:long}/ignore", DeleteIgnore);
    }

    // Shared by every standalone (non-MapAccounts-group) route file this slice adds: same
    // session-identity resolution as AccountEndpoints.MapAccounts' own "auth" filter, duplicated here
    // because that RouteGroupBuilder is local to MapAccounts and this file registers its own group.
    private static async ValueTask<object?> RequireIdentity(Microsoft.AspNetCore.Http.EndpointFilterInvocationContext context, Microsoft.AspNetCore.Http.EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var sessions = http.RequestServices.GetRequiredService<SpacebarSessions>();
        var identity = await sessions.AuthenticateAsync(http.Request.Headers.Authorization.ToString(), Ip(http), Fingerprint(http), http.RequestAborted);
        if (identity is null) return SpacebarHttp.Unauthenticated(http.Request);
        http.Items[typeof(SpacebarSessions.Identity)] = identity;
        return await next(context);
    }

    // PUT .../ignore: set user_ignored on the existing from_id->to_id relationship row, or create a
    // bare type=NONE(0) row carrying only the ignore flag if none exists yet.
    private static async Task<IResult> PutIgnore(long userId, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        long self = Me(http).UserId;
        if (self == userId) return Error(400, 50007, "You can't ignore yourself.");
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await using (var check = AccountSql.Command(db, "SELECT id FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id;", tx, ("id", userId)))
            if (await check.ExecuteScalarAsync(ct) is null) return Error(404, 10013, "Unknown User");
        bool existed;
        await using (var probe = AccountSql.Command(db, "SELECT 1 FROM dbo.relationships WITH (UPDLOCK,HOLDLOCK) WHERE from_id=@from AND to_id=@to;", tx, ("from", self), ("to", userId)))
            existed = await probe.ExecuteScalarAsync(ct) is not null;
        await using (var cmd = AccountSql.Command(db, """
            UPDATE dbo.relationships SET user_ignored=1 WHERE from_id=@from AND to_id=@to;
            IF @@ROWCOUNT=0 INSERT INTO dbo.relationships (id,from_id,to_id,type,user_ignored,since) VALUES (@id,@from,@to,0,1,SYSUTCDATETIME());
            """, tx, ("id", snowflakes.Next()), ("from", self), ("to", userId)))
            await cmd.ExecuteNonQueryAsync(ct);
        var relation = (await RelationshipRows(db, self, userId, tx, ct)).Single();
        await tx.CommitAsync(ct);
        var gateway = http.RequestServices.GetRequiredService<SpacebarEvents>();
        if (existed) gateway.PublishToUser(self, "RELATIONSHIP_UPDATE", relation);
        else
        {
            relation["should_notify"] = false;
            gateway.PublishToUser(self, "RELATIONSHIP_ADD", relation);
        }
        return Results.NoContent();
    }

    // DELETE .../ignore: clear the flag; drop the row entirely if it was carrying nothing but the
    // ignore flag (type=NONE), otherwise keep whatever friend/block/request state it still has.
    private static async Task<IResult> DeleteIgnore(long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        long self = Me(http).UserId;
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        var existing = (await RelationshipRows(db, self, userId, tx, ct)).SingleOrDefault();
        if (existing == null || existing["user_ignored"] is not true)
        {
            await tx.CommitAsync(ct);
            return Results.NoContent();
        }
        var gateway = http.RequestServices.GetRequiredService<SpacebarEvents>();
        if (Convert.ToInt32(existing["type"]) == 0)
        {
            await using var del = AccountSql.Command(db, "DELETE dbo.relationships WHERE from_id=@from AND to_id=@to;", tx, ("from", self), ("to", userId));
            await del.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            existing["user_ignored"] = false;
            gateway.PublishToUser(self, "RELATIONSHIP_REMOVE", existing.Where(p => p.Key is "id" or "nickname" or "type" or "user_ignored" or "since" or "stranger_request").ToDictionary());
        }
        else
        {
            // Single-statement flag clear on the caller's connection and transaction; the readback
            // below stays raw so it sees the uncommitted row.
            await using (var ef = EfAccountReads.Bound(db, tx))
                await EfAccountReads.ClearIgnored(ef, self, userId, ct);
            var relation = (await RelationshipRows(db, self, userId, tx, ct)).Single();
            await tx.CommitAsync(ct);
            gateway.PublishToUser(self, "RELATIONSHIP_UPDATE", relation);
        }
        return Results.NoContent();
    }
}
