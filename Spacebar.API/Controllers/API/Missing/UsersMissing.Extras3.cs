// SPDX-License-Identifier: AGPL-3.0-or-later
// Local behavior for the remaining directory-ish user routes: friend finder, channel/user
// affinities, eligible subscription guilds, contact-sync entries and clip uploads.
using System.Globalization;
using System.Text.Json;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{
    private static async Task<IResult> FindFriends(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var users = new List<object>();
        // People who share the most guilds with the caller, bots and existing friends excluded.
        await using (var cmd = AccountSql.Command(db, """
            SELECT TOP 10 u.id, u.username, u.discriminator, u.avatar, COUNT(*) AS mutual
            FROM dbo.members me
            JOIN dbo.members other ON other.guild_id = me.guild_id AND other.id <> me.id
            JOIN dbo.users u ON u.id = other.id AND u.deleted = 0 AND u.bot = 0
            WHERE me.id = @user
              AND NOT EXISTS (SELECT 1 FROM dbo.relationships r WHERE r.from_id = @user AND r.to_id = u.id AND r.type IN (1, 2, 3, 4))
            GROUP BY u.id, u.username, u.discriminator, u.avatar
            ORDER BY mutual DESC, u.id;
            """, null, ("user", user.Value)))
        await using (var reader = await cmd.ExecuteReaderAsync(http.RequestAborted))
            while (await reader.ReadAsync(http.RequestAborted))
                users.Add(new
                {
                    id = AccountSql.Id(reader.GetInt64(0)),
                    username = reader.GetString(1),
                    discriminator = reader.GetString(2),
                    avatar = reader.IsDBNull(3) ? null : reader.GetString(3),
                    mutual_guilds = reader.GetInt32(4),
                });
        return Results.Json(users);
    }

    private static async Task<IResult> ChannelAffinities(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var rows = new List<object>();
        // Channels the caller reads most, ranked by authored message count.
        await using (var cmd = AccountSql.Command(db, """
            SELECT TOP 25 m.channel_id, COUNT(*) AS messages, MAX(m.[timestamp]) AS last_at
            FROM dbo.messages m
            JOIN dbo.channels c ON c.id = m.channel_id
            WHERE m.author_id = @user
            GROUP BY m.channel_id
            ORDER BY messages DESC, last_at DESC;
            """, null, ("user", user.Value)))
        await using (var reader = await cmd.ExecuteReaderAsync(http.RequestAborted))
            while (await reader.ReadAsync(http.RequestAborted))
                rows.Add(new
                {
                    channel_id = AccountSql.Id(reader.GetInt64(0)),
                    message_count = reader.GetInt32(1),
                    last_message_at = ExtrasStamp(reader.GetDateTime(2)),
                });
        return Results.Json(rows);
    }

    private static async Task<IResult> UserAffinities(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var rows = new List<object>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT TOP 25 m.author_id, COUNT(*) AS messages
            FROM dbo.messages m
            WHERE m.channel_id IN (SELECT channel_id FROM dbo.messages WHERE author_id = @user)
              AND m.author_id <> @user
            GROUP BY m.author_id
            ORDER BY messages DESC;
            """, null, ("user", user.Value)))
        await using (var reader = await cmd.ExecuteReaderAsync(http.RequestAborted))
            while (await reader.ReadAsync(http.RequestAborted))
                rows.Add(new
                {
                    other_user_id = AccountSql.Id(reader.GetInt64(0)),
                    communication_rank = reader.GetInt32(1),
                });
        return Results.Json(rows);
    }

    private static async Task<IResult> EligibleSubscriptionGuilds(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var rows = new List<object>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT g.id, g.name, g.icon
            FROM dbo.members me
            JOIN dbo.guilds g ON g.id = me.guild_id
            WHERE me.id = @user AND g.premium_tier > 0
            ORDER BY g.id;
            """, null, ("user", user.Value)))
        await using (var reader = await cmd.ExecuteReaderAsync(http.RequestAborted))
            while (await reader.ReadAsync(http.RequestAborted))
                rows.Add(new
                {
                    id = AccountSql.Id(reader.GetInt64(0)),
                    name = reader.GetString(1),
                    icon = reader.IsDBNull(2) ? null : reader.GetString(2),
                });
        return Results.Json(rows);
    }

    private static async Task<IResult> UserOfferIds(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ExtrasDb(http);
        var ids = new List<string>();
        // Offer-shaped SKUs: bundles, promos and limited-time products.
        await using (var cmd = AccountSql.Command(db,
            "SELECT DISTINCT id FROM dbo.store_skus WHERE type IN (3, 1000, 3000) ORDER BY id;", null))
        await using (var reader = await cmd.ExecuteReaderAsync(http.RequestAborted))
            while (await reader.ReadAsync(http.RequestAborted)) ids.Add(reader.GetString(0));
        return Results.Json(ids);
    }

    private static async Task<IResult> WidgetClipUpload(HttpContext http)
    {
        var user = await ExtrasUser(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var policy = await CdnPolicy.Load(http);
        string id = http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next().ToString(CultureInfo.InvariantCulture);
        string filename = "clip";
        long size = 0;
        string mime = "application/octet-stream";
        if (http.Request.HasFormContentType)
        {
            var (name, data) = await MediaStore.Multipart(http.Request, policy.Max, http.RequestAborted);
            filename = name;
            size = data.Length;
            mime = MediaContent.Detect(data).Mime;
            await MiscMediaStore(http).Write($"clips/{AccountSql.Id(user.Value)}/{id}/{filename}", data, http.RequestAborted);
        }
        return Results.Json(new
        {
            id,
            filename,
            content_type = mime,
            size,
            upload_filename = $"clips/{AccountSql.Id(user.Value)}/{id}/{filename}",
            url = policy.Endpoint(http) + "/clips/" + AccountSql.Id(user.Value) + "/" + id + "/" + Uri.EscapeDataString(filename),
        });
    }
}
