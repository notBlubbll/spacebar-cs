// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord-OSS friend invite links and the clan badge placeholder endpoint.
// Ported from discord-oss src/api/util/utility/friendInvites.ts, users/@me/invites.ts
// and src/cdn/routes/clan-badges.ts.
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static class FriendInviteEndpoints
{
    private const int Friend = 1, Blocked = 2;
    private const int FriendInviteMaxAgeSeconds = 7 * 24 * 60 * 60, FriendInviteMaxUses = 5, FriendInviteActiveLimit = 5;
    private const string CodeAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
    // api.MapGroup("/api") below already applies the /api prefix.
    private const string FriendRoute = "/users/@me/friend-invites";
    private const string InviteAliasRoute = "/users/@me/invites";

    public static void MapFriendInvites(this WebApplication app)
    {
        var api = app.MapGroup("/api").AddEndpointFilter(InstanceEndpoints.RequireSession);
        api.MapMethods(FriendRoute, ["GET", "DELETE"], (Func<HttpContext, SpacebarDatabase, CancellationToken, Task<IResult>>)ListOrRevoke);
        api.MapPost(FriendRoute, (Func<HttpContext, SpacebarDatabase, CancellationToken, Task<IResult>>)Create);
        // Upstream spells the same routes /users/@me/invites (users/@me/invites.ts); both paths run the one implementation above.
        api.MapMethods(InviteAliasRoute, ["GET", "DELETE"], (Func<HttpContext, SpacebarDatabase, CancellationToken, Task<IResult>>)ListOrRevoke);
        api.MapPost(InviteAliasRoute, (Func<HttpContext, SpacebarDatabase, CancellationToken, Task<IResult>>)Create);
        api.MapPost("/friend-invites/{code}", (Func<HttpContext, string, SpacebarDatabase, SpacebarSnowflake, SpacebarEvents, IConfiguration, CancellationToken, Task<IResult>>)Accept);
        app.MapMethods("/clan-badges/{guildId:long}/{hash}", MediaEndpoints.ReadMethods,
            (Func<HttpContext, long, string, Task<IResult>>)ClanBadge);
    }

    private static IResult Error(int status, int code, string message) => Results.Json(new { code, message }, statusCode: status);

    private static string Iso(object? value) => AccountSql.Utc(value).ToString("O");

    private static async Task<IResult> ListOrRevoke(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        long self = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        if (HttpMethods.IsDelete(http.Request.Method))
        {
            // pages/resources/invite.mdx: DELETE /users/@me/invites returns the revoked friend
            // invite objects, not an empty array.
            var revoked = new List<object>();
            await using (var select = db.CreateCommand())
            {
                select.CommandText = """
                    SELECT code,uses,max_uses,expires_at,created_at FROM dbo.friend_invites
                    WHERE user_id=@user ORDER BY created_at DESC
                    """;
                select.Parameters.Add("@user", SqlDbType.BigInt).Value = self;
                await using var inviteReader = await select.ExecuteReaderAsync(ct);
                while (await inviteReader.ReadAsync(ct))
                    revoked.Add(new
                    {
                        code = inviteReader.GetString(0), type = 2, channel = (string?)null,
                        uses = inviteReader.GetInt32(1), max_uses = inviteReader.GetInt32(2),
                        max_age = FriendInviteMaxAgeSeconds, temporary = false,
                        expires_at = Iso(inviteReader.GetValue(3)), created_at = Iso(inviteReader.GetValue(4)),
                    });
            }
            await using var wipe = db.CreateCommand();
            wipe.CommandText = "DELETE FROM dbo.friend_invites WHERE user_id=@user";
            wipe.Parameters.Add("@user", SqlDbType.BigInt).Value = self;
            await wipe.ExecuteNonQueryAsync(ct);
            return Results.Json(revoked);
        }
        // Expired codes prune lazily on the read, matching upstream listFriendInvites.
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT code,uses,max_uses,expires_at,created_at FROM dbo.friend_invites
            WHERE user_id=@user AND uses<max_uses AND expires_at>SYSUTCDATETIME() ORDER BY created_at DESC
            """;
        cmd.Parameters.Add("@user", SqlDbType.BigInt).Value = self;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var invites = new List<object>();
        while (await reader.ReadAsync(ct))
            invites.Add(new
            {
                code = reader.GetString(0), type = 2, uses = reader.GetInt32(1), max_uses = reader.GetInt32(2),
                max_age = FriendInviteMaxAgeSeconds, temporary = false,
                expires_at = Iso(reader.GetValue(3)), created_at = Iso(reader.GetValue(4)),
            });
        return Results.Json(invites);
    }

    private static async Task<IResult> Create(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        long self = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        if (await EfProtocolReads.Bot(EfProtocolReads.Context(http), self, ct)) return Error(403, 0, "Bot prohibited endpoint");
        // Keep only the most recent active codes, retiring the oldest.
        await using var retire = db.CreateCommand();
        retire.CommandText = """
            DELETE FROM dbo.friend_invites WHERE code IN (
                SELECT code FROM dbo.friend_invites
                WHERE user_id=@user AND uses<max_uses AND expires_at>SYSUTCDATETIME()
                ORDER BY created_at DESC OFFSET @keep ROWS
            )
            """;
        retire.Parameters.Add("@user", SqlDbType.BigInt).Value = self;
        retire.Parameters.Add("@keep", SqlDbType.Int).Value = FriendInviteActiveLimit - 1;
        await retire.ExecuteNonQueryAsync(ct);

        string code;
        do
        {
            var bytes = RandomNumberGenerator.GetBytes(10);
            code = new string(bytes.Select(b => CodeAlphabet[b % CodeAlphabet.Length]).ToArray());
        }
        while (await ExistsCode(db, code, ct));
        await using var insert = db.CreateCommand();
        insert.CommandText = """
            INSERT INTO dbo.friend_invites (code,user_id,uses,max_uses,expires_at,created_at)
            VALUES (@code,@user,0,@max,DATEADD(second,@age,SYSUTCDATETIME()),SYSUTCDATETIME());
            SELECT uses,max_uses,expires_at,created_at FROM dbo.friend_invites WHERE code=@code;
            """;
        insert.Parameters.Add("@code", SqlDbType.NVarChar, 16).Value = code;
        insert.Parameters.Add("@user", SqlDbType.BigInt).Value = self;
        insert.Parameters.Add("@max", SqlDbType.Int).Value = FriendInviteMaxUses;
        insert.Parameters.Add("@age", SqlDbType.Int).Value = FriendInviteMaxAgeSeconds;
        await using var reader = await insert.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return Results.Json(new
        {
            code, type = 2, uses = reader.GetInt32(0), max_uses = reader.GetInt32(1),
            max_age = FriendInviteMaxAgeSeconds, temporary = false,
            expires_at = Iso(reader.GetValue(2)), created_at = Iso(reader.GetValue(3)),
        }, statusCode: 201);
    }

    private static async Task<bool> ExistsCode(SqlConnection db, string code, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM dbo.friend_invites WITH (UPDLOCK,HOLDLOCK) WHERE code=@code";
        cmd.Parameters.Add("@code", SqlDbType.NVarChar, 16).Value = code;
        return await cmd.ExecuteScalarAsync(ct) != null;
    }

    private static async Task<IResult> Accept(HttpContext http, string code, SpacebarDatabase database,
        SpacebarSnowflake snowflakes, SpacebarEvents events, IConfiguration config, CancellationToken ct)
    {
        long self = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        await using var lookup = db.CreateCommand();
        lookup.CommandText = "SELECT user_id,uses,max_uses,expires_at FROM dbo.friend_invites WITH (UPDLOCK,HOLDLOCK) WHERE code=@code";
        lookup.Parameters.Add("@code", SqlDbType.NVarChar, 16).Value = code;
        long owner;
        await using (var reader = await lookup.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return Error(404, 10006, "Unknown Invite");
            owner = reader.GetInt64(0);
            if (reader.GetInt32(1) >= reader.GetInt32(2) || AccountSql.Utc(reader.GetValue(3)) <= DateTimeOffset.UtcNow)
                return Error(404, 10006, "Unknown Invite");
        }
        if (owner == self) return Error(400, 80003, "Cannot send friend request to self");
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        // Lock the two account rows in ascending order, the same convention as the relationship endpoints.
        foreach (long uid in new[] { Math.Min(self, owner), Math.Max(self, owner) })
        {
            await using var exists = db.CreateCommand();
            exists.Transaction = tx;
            exists.CommandText = "SELECT 1 FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id AND disabled=0 AND deleted=0";
            exists.Parameters.Add("@id", SqlDbType.BigInt).Value = uid;
            if (await exists.ExecuteScalarAsync(ct) == null) return Error(404, 10013, "Unknown User");
        }
        int own = await RelationshipType(db, tx, self, owner, ct), other = await RelationshipType(db, tx, owner, self, ct);
        if (own == Blocked || other == Blocked) return Error(400, 0, "Unable to send friend request to this user");
        bool newFriend = own != Friend || other != Friend;
        if (newFriend)
        {
            int maxFriends = config.GetValue("Spacebar:limits:user:maxFriends", 5000);
            long ownCount = await CountRelationships(db, tx, self, ct), otherCount = await CountRelationships(db, tx, owner, ct);
            if ((own != Friend && ownCount >= maxFriends) || (other != Friend && otherCount >= maxFriends))
                return Error(400, 30002, $"Maximum number of friends reached ({maxFriends})");
            await SetRelationship(db, tx, snowflakes.Next(), self, owner, ct);
            await SetRelationship(db, tx, snowflakes.Next(), owner, self, ct);
        }
        // Consume one use and drop the code once exhausted or expired.
        await using var consume = db.CreateCommand();
        consume.Transaction = tx;
        consume.CommandText = """
            UPDATE dbo.friend_invites SET uses=uses+1 WHERE code=@code;
            DELETE FROM dbo.friend_invites WHERE code=@code AND (uses>=max_uses OR expires_at<=SYSUTCDATETIME());
            SELECT 1;
            """;
        consume.Parameters.Add("@code", SqlDbType.NVarChar, 16).Value = code;
        await consume.ExecuteNonQueryAsync(ct);
        var payloadMine = await RelationshipPayload(db, tx, self, owner, false, ct);
        var payloadTheirs = await RelationshipPayload(db, tx, owner, self, true, ct);
        await tx.CommitAsync(ct);
        if (newFriend)
        {
            events.PublishToUser(self, "RELATIONSHIP_ADD", payloadMine);
            events.PublishToUser(owner, "RELATIONSHIP_ADD", payloadTheirs);
            // friendInvites.ts: presence to both, then openNewFriendDirectMessage (system message + CHANNEL_CREATE).
            await AccountEndpoints.OpenFriendDirectMessageAfterAccept(http, db, events, snowflakes, self, owner, ct);
        }
        return Results.Json(new { code, type = 2, guild_id = (string?)null, new_member = newFriend });
    }

    private static async Task<int> RelationshipType(SqlConnection db, SqlTransaction tx, long from, long to, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT type FROM dbo.relationships WHERE from_id=@from AND to_id=@to";
        cmd.Parameters.Add("@from", SqlDbType.BigInt).Value = from;
        cmd.Parameters.Add("@to", SqlDbType.BigInt).Value = to;
        return await cmd.ExecuteScalarAsync(ct) is int type ? type : 0;
    }

    private static async Task<long> CountRelationships(SqlConnection db, SqlTransaction tx, long from, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT_BIG(*) FROM dbo.relationships WHERE from_id=@from";
        cmd.Parameters.Add("@from", SqlDbType.BigInt).Value = from;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static async Task SetRelationship(SqlConnection db, SqlTransaction tx, long id, long from, long to, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE dbo.relationships SET type=@type,since=SYSUTCDATETIME() WHERE from_id=@from AND to_id=@to;
            IF @@ROWCOUNT=0 INSERT INTO dbo.relationships (id,from_id,to_id,type,user_ignored,since,stranger_request)
                VALUES (@id,@from,@to,@type,0,SYSUTCDATETIME(),0);
            """;
        cmd.Parameters.Add("@id", SqlDbType.BigInt).Value = id;
        cmd.Parameters.Add("@from", SqlDbType.BigInt).Value = from;
        cmd.Parameters.Add("@to", SqlDbType.BigInt).Value = to;
        cmd.Parameters.Add("@type", SqlDbType.Int).Value = Friend;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Same wire shape as Accounts.RelationshipRows: identity columns lifted into a nested user object.
    private static async Task<Dictionary<string, object?>> RelationshipPayload(SqlConnection db, SqlTransaction tx, long from, long to, bool notify, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT r.to_id AS id,r.type,r.nickname,r.note,r.since,r.user_ignored,COALESCE(r.stranger_request,CAST(0 AS bit)) stranger_request,COALESCE(r.is_spam_request,CAST(0 AS bit)) is_spam_request,
              u.username,u.avatar,u.discriminator,u.public_flags,u.bot,u.system,u.accent_color,u.banner,u.avatar_decoration_data
            FROM dbo.relationships r JOIN dbo.users u ON u.id=r.to_id WHERE r.from_id=@from AND r.to_id=@to
            """;
        cmd.Parameters.Add("@from", SqlDbType.BigInt).Value = from;
        cmd.Parameters.Add("@to", SqlDbType.BigInt).Value = to;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return [];
        var row = AccountSql.Row(reader, "avatar_decoration_data");
        var user = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var name in new[] { "username", "avatar", "discriminator", "public_flags", "bot", "system", "accent_color", "banner", "avatar_decoration_data" })
        {
            user[name] = row[name];
            row.Remove(name);
        }
        row["user"] = user;
        if (notify) row["should_notify"] = true;
        return row;
    }

    // ========================================================================
    // Clan badge placeholder: a deterministic raster badge keyed on the guild id.
    // The upstream CDN serves rendered profile badges; serving the placeholder is acceptable here.
    // ========================================================================

    private static Task<IResult> ClanBadge(HttpContext http, long guildId, string hash) =>
        // The real renderer (template SVG + raster formats, profile badge hash/colour lookup) lives with the
        // rest of the CDN asset code.
        CdnAssetRoutes.RenderClanBadge(http, guildId, hash);
}

/// <summary>Tiny dependency-free rasterizer rendering a deterministic checker badge as a PNG.</summary>
internal static class BadgePng
{
    internal static byte[] DrawFlag(string glyph, string primary, string secondary, int size = 64)
    {
        // Deterministic 8x8 checker colored from the guild badge colors; the pattern derives from a glyph hash.
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(glyph));
        const int cells = 8;
        int scale = Math.Max(1, size / cells);
        var raw = new List<byte>(size * (size * 4 + 1));
        for (int y = 0; y < size; y++)
        {
            raw.Add(0); // no filter per scanline
            for (int x = 0; x < size; x++)
            {
                int cx = Math.Min(cells - 1, x / scale), cy = Math.Min(cells - 1, y / scale);
                bool painted = ((hash[(cx * 3 + cy * 7) % hash.Length] >> ((cx + cy) % 5)) & 1) == 1;
                string hex = painted ? primary : secondary;
                raw.Add(Component(hex, 0)); raw.Add(Component(hex, 1));
                raw.Add(Component(hex, 2)); raw.Add(255);
            }
        }
        using var compressed = new MemoryStream();
        compressed.Write([0x78, 0x01]);
        StoreBlocks(compressed, raw.ToArray());
        AddAdler(compressed, raw.ToArray());

        var ihdr = new byte[13];
        WriteBE(ihdr.AsSpan(0, 4), size);
        WriteBE(ihdr.AsSpan(4, 4), size);
        ihdr[8] = 8; ihdr[9] = 6; // 8-bit RGBA
        var output = new List<byte>(256) { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a };
        AppendChunk(output, "IHDR", ihdr);
        AppendChunk(output, "IDAT", compressed.ToArray());
        AppendChunk(output, "IEND", []);
        return output.ToArray();
    }

    private static byte Component(string hex, int component)
    {
        string value = hex.StartsWith('#') ? hex[1..] : hex;
        if (value.Length >= (component + 1) * 2 && int.TryParse(value.Substring(component * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed))
            return (byte)parsed;
        return component switch { 0 => 0x58, 1 => 0x65, _ => 0xf2 };
    }

    private static void WriteBE(Span<byte> span, int value)
    {
        BitConverter.TryWriteBytes(span, value);
        if (BitConverter.IsLittleEndian) span.Reverse();
    }

    private static void AppendChunk(List<byte> output, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> length = stackalloc byte[4];
        BitConverter.TryWriteBytes(length, data.Length);
        if (BitConverter.IsLittleEndian) length.Reverse();
        output.AddRange(length.ToArray());
        var typed = Encoding.ASCII.GetBytes(type);
        output.AddRange(typed);
        output.AddRange(data.ToArray());
        Span<byte> checksum = stackalloc byte[4];
        BitConverter.TryWriteBytes(checksum, Crc32(type, data));
        if (BitConverter.IsLittleEndian) checksum.Reverse();
        output.AddRange(checksum.ToArray());
    }

    private static uint Crc32(string type, ReadOnlySpan<byte> data)
    {
        uint crc = 0xffffffff;
        foreach (var b in Encoding.ASCII.GetBytes(type))
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 1 ? 0xedb88320u : 0u);
        }
        foreach (var b in data)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 1 ? 0xedb88320u : 0u);
        }
        return ~crc;
    }

    // Stored (uncompressed) deflate blocks: valid zlib without a compression dependency.
    private static void StoreBlocks(MemoryStream output, byte[] raw)
    {
        for (int offset = 0; offset < raw.Length;)
        {
            int chunk = Math.Min(65535, raw.Length - offset);
            bool final = offset + chunk >= raw.Length;
            output.WriteByte(final ? (byte)1 : (byte)0);
            output.WriteByte((byte)(chunk & 0xff));
            output.WriteByte((byte)(chunk >> 8));
            output.WriteByte((byte)(~chunk & 0xff));
            output.WriteByte((byte)(((~chunk) >> 8) & 0xff));
            output.Write(raw, offset, chunk);
            offset += chunk;
        }
    }

    private static void AddAdler(MemoryStream output, byte[] raw)
    {
        uint a = 1, b = 0;
        foreach (var value in raw) { a = (a + value) % 65521; b = (b + a) % 65521; }
        Span<byte> bytes = stackalloc byte[4];
        BitConverter.TryWriteBytes(bytes, (b << 16) | a);
        if (BitConverter.IsLittleEndian) bytes.Reverse();
        output.Write(bytes);
    }
}
