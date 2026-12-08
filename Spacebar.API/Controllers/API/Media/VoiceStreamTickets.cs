// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac src/webrtc/opcodes/Identify.ts lines 35-70: Go Live stream admission.
//
// A viewer who wants to watch a Go Live stream first receives a StreamSession ticket from the
// gateway (STREAM_SERVER_UPDATE, opcodes 18/20 in Gateway/GatewayVoice.cs): one row in
// dbo.stream_sessions keyed by (stream_id, user_id, session_id, token, used=0). Identify with a
// stream id as `server_id` redeems exactly that ticket — once, atomically — and the row is deleted
// when the voice session ends, so a ticket can never be replayed by a second connection.
// No new table is needed: dbo.stream_sessions already carries every field upstream's entity has.
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal sealed partial class VoiceEndpoint
{
    private const ulong StreamPermission = 1UL << 9; // Permissions.STREAM
    private const ulong ConnectPermission = 1UL << 20; // Permissions.CONNECT

    /// <summary>What a redeemed stream ticket says about the room the viewer is entering.</summary>
    private sealed record StreamTicket(long StreamId, long ChannelId, long? GuildId, long OwnerId, long StreamSessionId);

    /// <summary>Identify.ts stream branch: the ticket must be unused, the viewer must still be
    /// allowed to watch (guild membership + VIEW_CHANNEL/CONNECT, or a DM recipient), and the claim
    /// <c>UPDATE ... WHERE used=0</c> must affect exactly one row. Returns null on any failure.</summary>
    private static async Task<StreamTicket?> RedeemStreamTicket(SpacebarDatabase db, Credentials c, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var store = new GuildStore(conn, null, ct);
        long streamSessionId, streamId, channelId, ownerId;
        long? guildId;
        await using (var cmd = MediaAttachments.Command(conn, """
            SELECT ss.id, ss.stream_id, st.channel_id, st.owner_id, ch.guild_id
            FROM dbo.stream_sessions ss
            JOIN dbo.streams st ON st.id = ss.stream_id
            JOIN dbo.channels ch ON ch.id = st.channel_id
            JOIN dbo.users u ON u.id = ss.user_id
            WHERE ss.stream_id=@stream AND ss.user_id=@user AND ss.token COLLATE Latin1_General_100_BIN2=@token AND DATALENGTH(ss.token)=DATALENGTH(@token)
              AND ss.session_id COLLATE Latin1_General_100_BIN2=@session AND DATALENGTH(ss.session_id)=DATALENGTH(@session) AND ss.used=0
              AND u.disabled=0 AND u.deleted=0
              AND NOT EXISTS (SELECT 1 FROM dbo.instance_bans b WHERE b.user_id=ss.user_id AND b.is_allowlisted=0)
            """, null, ("stream", c.Server), ("user", c.User), ("token", c.Token), ("session", c.Session)))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct)) return null;
            streamSessionId = r.GetInt64(0); streamId = r.GetInt64(1); channelId = r.GetInt64(2); ownerId = r.GetInt64(3);
            guildId = r.IsDBNull(4) ? null : r.GetInt64(4);
        }
        if (guildId is long g)
        {
            // Guild stream: must still be a member, with VIEW_CHANNEL + CONNECT (STREAM too for the owner).
            await using var ef = EfMediaReads.Bound(conn);
            if (!await EfMediaReads.IsMember(ef, ct, c.User, g)) return null;
            ulong required = GuildPerm.View | ConnectPermission | (ownerId == c.User ? StreamPermission : 0);
            if ((await ChannelAccess.BitsAsync(store, c.User, channelId) & required) != required) return null;
        }
        else
        {
            await using var ef = EfMediaReads.Bound(conn);
            if (!await EfMediaReads.IsRecipient(ef, ct, channelId, c.User)) return null;
        }
        // Atomic claim: a concurrent second Identify with the same ticket loses here exactly as
        // upstream's `StreamSession.update({ id, used: false }, { used: true })` with `affected !== 1`.
        await using (var claim = EfMediaReads.Bound(conn))
            if (await EfMediaReads.ClaimStreamTicket(claim, ct, streamSessionId) != 1) return null;
        return new(streamId, channelId, guildId, ownerId, streamSessionId);
    }

    /// <summary>Identify.ts sessionCleanups for a stream: delete the redeemed ticket when the voice
    /// session ends so the same (stream, user, session, token) cannot be presented twice.</summary>
    private static Func<Task> ReleaseStreamTicket(SpacebarDatabase db, long streamSessionId) => async () =>
    {
        try
        {
            await using var conn = await db.OpenAsync(CancellationToken.None);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE dbo.stream_sessions WHERE id=@id";
            cmd.Parameters.AddWithValue("@id", streamSessionId);
            await cmd.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch (Exception e) { Console.Error.WriteLine("[WebRTC] could not release stream ticket: " + e.Message); }
    };
}
