// SPDX-License-Identifier: AGPL-3.0-or-later
// Routing restrictions adapted from fb69198a src/gateway/listener/listener.ts:85–144,193–231,300–352.
using System.Text.Json;

namespace Spacebar.Server;

internal sealed record RemoteAccess(long? Guild, long? Channel, ulong Required)
{
    internal static bool ResourceEvent(string name) => name.StartsWith("MESSAGE_",StringComparison.Ordinal) || name.StartsWith("GUILD_",StringComparison.Ordinal) ||
        name.StartsWith("CHANNEL_",StringComparison.Ordinal) || name.StartsWith("THREAD_",StringComparison.Ordinal) ||
        name is "TYPING_START" or "VOICE_STATE_UPDATE" or "INVITE_CREATE" or "INVITE_DELETE" or "WEBHOOKS_UPDATE";

    internal async Task<bool> Allows(GuildStore db, long user)
    {
        if (Channel is long channel)
        {
            if (Guild is long g && await db.Scalar("SELECT 1 FROM dbo.channels WHERE id=@c AND guild_id=@g", ("c",channel),("g",g)) == null) return false;
            if (Guild == null && await db.Scalar("""
                SELECT 1 FROM dbo.channels c WHERE c.id=@c AND c.guild_id IS NULL AND NOT EXISTS
                (SELECT 1 FROM dbo.recipients r WHERE r.channel_id=c.id AND r.user_id=@u AND r.closed=0)
                """, ("c",channel),("u",user)) != null) return false;
            ulong needed = GuildPerm.View | Required;
            return (await ChannelAccess.BitsAsync(db,user,channel) & needed) == needed;
        }
        if (Guild is not long guild) return false;
        return await ChannelAccess.GuildAsync(db,user,guild) is { } auth && (auth.Bits & Required) == Required;
    }

    // User-specific, unknown and internal event types never fall through to guild-wide fanout.
    internal static RemoteAccess? From(ReplicationEnvelope e)
    {
        long? dataGuild = ReplicationEnvelope.Snow(e.Data,"guild_id"), dataChannel = ReplicationEnvelope.Snow(e.Data,"channel_id");
        if (e.Guild.HasValue && dataGuild.HasValue && dataGuild != e.Guild || e.Channel.HasValue && dataChannel.HasValue && e.Channel != dataChannel) return null;
        long? guild = e.Guild ?? dataGuild, channel = e.Channel ?? dataChannel;
        switch (e.Name)
        {
            case "CHANNEL_CREATE": case "CHANNEL_UPDATE": case "CHANNEL_DELETE":
            case "THREAD_CREATE": case "THREAD_UPDATE": case "THREAD_DELETE":
                var target = ReplicationEnvelope.Snow(e.Data,"id");
                if (target == null || channel.HasValue && channel != target) return null;
                return new(guild,target,0);
            case "MESSAGE_CREATE": case "MESSAGE_UPDATE": case "MESSAGE_DELETE": case "MESSAGE_DELETE_BULK":
            case "MESSAGE_REACTION_ADD": case "MESSAGE_REACTION_REMOVE": case "MESSAGE_REACTION_REMOVE_ALL": case "MESSAGE_REACTION_REMOVE_EMOJI":
            case "CHANNEL_PINS_UPDATE": case "TYPING_START": case "VOICE_STATE_UPDATE":
                return channel == null ? null : new(guild,channel,0);
            case "INVITE_CREATE": case "INVITE_DELETE": case "GUILD_INTEGRATIONS_UPDATE":
                return guild == null ? null : new(guild,channel,1UL << 5);
            case "WEBHOOKS_UPDATE": return guild == null ? null : new(guild,channel,1UL << 29);
            case "GUILD_BAN_ADD": case "GUILD_BAN_REMOVE": return guild == null ? null : new(guild,channel,1UL << 2);
            case "GUILD_UPDATE": case "GUILD_CREATE": case "GUILD_DELETE":
                var guildId = ReplicationEnvelope.Snow(e.Data,"id");
                if (guildId == null || guild != null && guild != guildId || channel != null) return null;
                return new(guildId,null,0);
            case "GUILD_ROLE_CREATE": case "GUILD_ROLE_DELETE": case "GUILD_ROLE_UPDATE":
            case "GUILD_MEMBER_ADD": case "GUILD_MEMBER_REMOVE": case "GUILD_MEMBER_UPDATE": case "GUILD_EMOJIS_UPDATE": case "GUILD_STICKERS_UPDATE":
            case "APPLICATION_COMMAND_CREATE": case "APPLICATION_COMMAND_DELETE": case "APPLICATION_COMMAND_UPDATE": case "PRESENCE_UPDATE":
                return guild == null ? null : new(guild,channel,0);
            default: return null;
        }
    }
}

internal sealed class ReplicationRouter(SpacebarEvents events, SpacebarDatabase database, string source)
{
    internal async Task Receive(ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        ReplicationEnvelope? envelope;
        try { envelope = ReplicationEnvelope.Read(body); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or GatewayError) { return; }
        if (envelope == null || envelope.Source == source) return;
        if (envelope.NativeScope == "resync") { events.SignalGap(); return; }
        var connected = events.ConnectedUsers();
        if (connected.Length == 0) return;
        try { await Route(envelope, connected, ct); }
        catch (JsonException) { /* An invalid JSON field does not invalidate the connection or widen its audience. */ }
    }

    private async Task Route(ReplicationEnvelope e, long[] connected, CancellationToken ct)
    {
        var message = new SpacebarEvents.Dispatch(e.Name, e.Data, Transaction: e.Transaction);
        if (e.Name is "READY" or "READY_SUPPLEMENTAL" || e.Name.StartsWith("SB_",StringComparison.Ordinal) && e.Name is not ("SB_SESSION_CLOSE" or "SB_SESSION_REMOVE")) return;
        bool control = e.Name is "SB_SESSION_CLOSE" or "SB_SESSION_REMOVE";
        if (control) message = message with { Data = JsonSerializer.SerializeToElement(e.ReconnectDelay), SessionControl = true };

        if (e.NativeScope is "recipient" or "device")
        {
            // A native HTTP writer already computed the exact post-commit audience. A delete/removal may no longer have a SQL row.
            events.Deliver(e.DeviceOwner!.Value, e.Session, message);
            return;
        }

        if (e.Guild == null && e.Channel == null && e.Session != null && e.User == null)
        {
            await using var db = await database.OpenAsync(ct);
            var store = new GuildStore(db,null,ct);
            var owner = await store.Scalar("SELECT user_id FROM dbo.sessions WHERE session_id=@s AND is_admin_session=0", ("s", e.Session));
            if (owner is long user) await Direct(e,user,message,ct);
            // Upstream SB_SESSION_REMOVE can arrive after DELETE. Match only an already-authenticated socket's exact device ID.
            else if (control) foreach (long candidate in connected) events.Deliver(candidate,e.Session,message);
            return;
        }
        if (e.Guild == null && e.Channel == null && e.User is long target)
        {
            if (e.Name != "PRESENCE_UPDATE") { await Direct(e,target,message,ct); return; }
            long? subject = ReplicationEnvelope.Snow(GatewayInput.Property(e.Data,"user"),"id");
            if (subject == null || e.PublicPresence(subject.Value) is not { } presence) return;
            if (subject != target || e.Session != null)
            {
                events.Deliver(target,e.Session,message with { Data = presence, PresenceUser = subject });
                return;
            }
            await using var db = await database.OpenAsync(ct);
            var audience = await new GuildStore(db,null,ct).Rows(GatewayState.PresenceAudience,("subject",subject.Value));
            events.DeliverPresence(subject.Value,presence,audience.Select(a => a.Id()).ToHashSet(),null,e.Transaction);
            return;
        }
        if (control || e.NativeScope != null || ReplicationEnvelope.HasPrivateData(e.Data)) return;
        var access = RemoteAccess.From(e);
        if (access == null) return;
        if (e.Name == "PRESENCE_UPDATE")
        {
            var subject = ReplicationEnvelope.Snow(GatewayInput.Property(e.Data,"user"),"id");
            if (subject == null || e.PublicPresence(subject.Value) is not { } publicPresence) return;
            message = message with { Data = publicPresence, PresenceUser = subject, PresenceGuild = access.Guild };
        }
        message = message with { Access = access };
        await using var connection = await database.OpenAsync(ct);
        var permissions = new GuildStore(connection,null,ct);
        if (message.PresenceUser is long from && access.Guild is long guild &&
            await permissions.Scalar("SELECT 1 FROM dbo.members WHERE guild_id=@g AND id=@u",("g",guild),("u",from)) == null) return;
        foreach (long user in connected)
            if (await access.Allows(permissions,user)) events.Deliver(user,null,message);
    }

    private async Task Direct(ReplicationEnvelope e, long user, SpacebarEvents.Dispatch message, CancellationToken ct)
    {
        if (e.Name is "GUILD_DELETE" or "CHANNEL_DELETE" or "THREAD_DELETE")
        {
            // Upstream targets former recipients after deleting their membership/channel. Only identifiers are needed.
            if (ReplicationEnvelope.Snow(e.Data,"id") is not long id) return;
            var deleted = new Dictionary<string,object?> { ["id"] = AccountSql.Id(id) };
            if (ReplicationEnvelope.Snow(e.Data,"guild_id") is long gid) deleted["guild_id"] = AccountSql.Id(gid);
            if (GatewayInput.Property(e.Data,"unavailable").ValueKind is JsonValueKind.True or JsonValueKind.False) deleted["unavailable"] = e.Data.GetProperty("unavailable").GetBoolean();
            events.Deliver(user,e.Session,message with { Data = JsonSerializer.SerializeToElement(deleted) });
            return;
        }
        if (RemoteAccess.ResourceEvent(e.Name) && e.Name != "MESSAGE_ACK")
        {
            var access = RemoteAccess.From(e);
            if (access == null || ReplicationEnvelope.HasPrivateData(e.Data)) return;
            await using var db = await database.OpenAsync(ct);
            if (!await access.Allows(new GuildStore(db,null,ct),user)) return;
            message = message with { Access = access };
        }
        events.Deliver(user,e.Session,message);
    }
}
