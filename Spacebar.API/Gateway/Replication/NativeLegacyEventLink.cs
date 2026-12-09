// SPDX-License-Identifier: AGPL-3.0-or-later
// Legacy per-id event transmission, after discord-oss-full 5ca66ac3
//   src/util/util/ipc/Event.ts transmit - the exchange is named by the envelope id
//     (= guild_id || channel_id || user_id || session_id), properties.type = event name
//   src/util/util/ipc/RabbitMQ.ts rabbitListen - one subscription per id with message TTL 5000;
//     the gateway subscribes to the id set of events.ConnectedUsers()
// The native broker replaces the AMQP exchange with topic subscriptions on one WebSocket.
using System.Globalization;
using System.Text.Json;

namespace Spacebar.Server;

internal sealed class NativeLegacyEventLink(Uri broker, string? token, SpacebarDatabase database, SpacebarEvents events,
    Func<ReadOnlyMemory<byte>, CancellationToken, Task> receive, ILogger log) : IGatewayEventLink
{
    private const int MessageTtlMillis = 5000;
    // The subscription id set is re-read on open, whenever the connected-user set changes, and on
    // a 12s cadence. Upstream's legacy listener rebuilds its subscriptions on the same triggers.
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(12);
    private readonly NativeBrokerClient client = new(broker, token, receive, log);
    private readonly HashSet<string> subscribed = new(StringComparer.Ordinal);
    private long[] lastUsers = [];
    private DateTimeOffset lastRefresh = DateTimeOffset.MinValue;

    public Task Lost => client.Lost;

    public async Task Open(CancellationToken ct)
    {
        await client.Open(ct);
        await RefreshSubscriptions(ct, null, wait: true);
    }

    // Called by GatewayReplication.ExecuteAsync on its loop tick: refreshes on open, on a
    // connected user-set change, and on the RefreshInterval cadence; a no-op otherwise.
    internal async Task Maintain(CancellationToken ct)
    {
        long[] users = events.ConnectedUsers();
        bool same = users.Length == lastUsers.Length && users.OrderBy(u => u).SequenceEqual(lastUsers.OrderBy(u => u));
        if (same && DateTimeOffset.UtcNow - lastRefresh < RefreshInterval) return;
        await RefreshSubscriptions(ct, users, wait: false);
    }

    private async Task RefreshSubscriptions(CancellationToken ct, long[]? connectedUsers, bool wait)
    {
        long[] users = connectedUsers ?? events.ConnectedUsers();
        lastUsers = users;
        lastRefresh = DateTimeOffset.UtcNow;
        HashSet<string> ids = new(StringComparer.Ordinal) { ReplicationEnvelope.SyncKey };
        foreach (long user in users) ids.Add(user.ToString(CultureInfo.InvariantCulture));
        await using (var db = await database.OpenAsync(ct))
        {
            var store = new GuildStore(db, null, ct);
            // Device session ids (upstream: dbo.sessions WHERE is_admin_session=0). Not scoped to
            // the connected users so a session row deleted between the DELETE and its
            // SB_SESSION_REMOVE keeps its binding until the next refresh.
            await using (var ef = EfGatewayReads.Bound(db))
                foreach (var session in await EfGatewayReads.DeviceSessionIds(ef, ct)) ids.Add(session);
            if (users.Length > 0)
            {
                string userList = JsonSerializer.Serialize(users);
                foreach (var row in await store.Rows("SELECT DISTINCT guild_id FROM dbo.members WHERE id IN (SELECT id FROM OPENJSON(@ids) WITH(id bigint '$'))", ("ids", userList)))
                    ids.Add(Convert.ToInt64(row["guild_id"], CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
                // Open DM/group channels of connected users (recipients.closed=0).
                foreach (var row in await store.Rows("""
                    SELECT DISTINCT c.id FROM dbo.channels c JOIN dbo.recipients r ON r.channel_id=c.id
                    WHERE c.guild_id IS NULL AND c.type IN (1,3) AND r.closed=0
                      AND r.user_id IN (SELECT id FROM OPENJSON(@ids) WITH(id bigint '$'))
                    """, ("ids", userList)))
                    ids.Add(Convert.ToInt64(row["id"], CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
            }
        }
        if (!wait && ids.SetEquals(subscribed)) return;
        subscribed.Clear();
        subscribed.UnionWith(ids);
        await client.Subscribe(ids, ct, wait);
    }

    public async Task Publish(byte[] bytes, CancellationToken ct)
    {
        string topic;
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (GatewayInput.Property(root, "id") is not { ValueKind: JsonValueKind.String } idValue || idValue.GetString() is not { Length: > 0 and <= 128 } target) return;
            if (GatewayInput.Property(root, "@event") is not { ValueKind: JsonValueKind.Object } payload ||
                GatewayInput.Property(payload, "event") is not { ValueKind: JsonValueKind.String } nameValue || nameValue.GetString() is not { Length: > 0 and <= 80 }) return;
            topic = target;
        }
        catch (JsonException) { return; }
        await client.Publish(topic, MessageTtlMillis, bytes, ct);
    }

    public ValueTask DisposeAsync() => client.DisposeAsync();
}
