// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 src/api/routes/users/@me/avatars/index.ts
// (GET list, DELETE one). Keyed off the existing dbo.users.recent_avatars JSON array column (added by
// Database/0019_chat_accounts_extra.sql; shape [{id,storage_hash,description}], matching
// src/schemas/api/users/User.ts's RecentAvatar) -- no new table. Nothing in this port's profile-update
// path (Accounts/UserEndpoints.cs's PATCH /users/@me, outside this file's ownership) appends to this
// array yet, same not-yet-ported caveat as Database/0019's message_request_timestamp comment: this file
// only implements the read/delete half upstream's own avatars/index.ts implements, so the list reads
// back empty until that future slice starts recording outgoing avatar changes there.
// Same partial class as RelationshipsIgnore.cs, reusing its Me()/Error()/RequireIdentity() instead of
// duplicating them. Not wired from Program.cs by this agent -- see
// .opencode-findings/chat-accounts-extra-implementation.md for the exact app.MapAvatarGallery() line.
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    public static void MapAvatarGallery(this WebApplication app)
    {
        var group = app.MapGroup("/api/users/@me/avatars");
        group.AddEndpointFilter(async (context, next) =>
        {
            try { return await next(context); }
            catch (AccountError e) { return e.Result; }
        });
        group.AddEndpointFilter(RequireIdentity);
        group.MapGet("", GetAvatars);
        group.MapDelete("/{avatarId}", DeleteAvatar);
    }

    private static JsonArray ParseAvatars(string? raw) => raw is null ? [] : (JsonNode.Parse(raw) as JsonArray ?? []);

    private static async Task<IResult> GetAvatars(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        long me = Me(http).UserId;
        await using var db = await database.OpenAsync(ct);
        // Plain autocommit read on the caller's connection.
        string? raw;
        await using (var ef = EfAccountReads.Bound(db))
            raw = await EfAccountReads.RecentAvatars(ef, me, ct);
        return Results.Json(new JsonObject { ["avatars"] = ParseAvatars(raw) });
    }

    private static async Task<IResult> DeleteAvatar(string avatarId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        long me = Me(http).UserId;
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        string? raw;
        await using (var read = AccountSql.Command(db, "SELECT recent_avatars FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id;", tx, ("id", me)))
            raw = await read.ExecuteScalarAsync(ct) as string;
        var avatars = ParseAvatars(raw);
        var kept = new JsonArray(avatars.Where(a => a?["id"]?.ToString() != avatarId).Select(a => a?.DeepClone()).ToArray());
        // Single-statement column write on the caller's connection and transaction (the row is locked above).
        await using (var ef = EfAccountReads.Bound(db, tx))
            await EfAccountReads.SetRecentAvatars(ef, me, kept.ToJsonString(), ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }
}
