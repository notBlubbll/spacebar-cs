// SPDX-License-Identifier: AGPL-3.0-or-later
// Routing restrictions adapted from fb69198a src/gateway/listener/listener.ts:85-144,193-231,300-352,
// per-event audience from discord-oss 5ca66ac listener.ts:426-443,493-609,617-706 (see GuildAudience.cs).
using System.Text.Json;

namespace Spacebar.Server;

// Which sessions may receive one event. Every guild/channel resource event carries one of these from
// the moment it is queued (or replayed) until it is delivered, and the receiver is re-checked against
// CURRENT membership and permissions at delivery, as upstream re-reads this.permissions[guild_id].
internal sealed record RemoteAccess(long? Guild, long? Channel, ulong Required, AudienceKind Kind = AudienceKind.Members)
{
    internal static RemoteAccess Unrestricted { get; } = new(null, null, 0, AudienceKind.Unrestricted);

    // True for every event name that names a guild or channel resource and is therefore filtered by
    // an access rule. Unknown names are NOT resource events: upstream's default branch sends them,
    // so they are delivered to the addressed recipient without a guild test.
    internal static bool ResourceEvent(string name) => name.StartsWith("MESSAGE_",StringComparison.Ordinal) || name.StartsWith("GUILD_",StringComparison.Ordinal) ||
        name.StartsWith("CHANNEL_",StringComparison.Ordinal) || name.StartsWith("THREAD_",StringComparison.Ordinal) ||
        name is "TYPING_START" or "VOICE_STATE_UPDATE" or "INVITE_CREATE" or "INVITE_DELETE" or "WEBHOOKS_UPDATE" or
        "VOICE_CHANNEL_EFFECT_SEND" or "FORUM_UNREADS" or "SOUNDBOARD_SOUNDS" or "VOICE_CHANNEL_STATUS_UPDATE" or
        "VOICE_CHANNEL_START_TIME_UPDATE" or "STAGE_INSTANCE_CREATE" or "STAGE_INSTANCE_UPDATE" or "STAGE_INSTANCE_DELETE" or
        "AUTO_MODERATION_RULE_CREATE" or "AUTO_MODERATION_RULE_UPDATE" or "AUTO_MODERATION_RULE_DELETE" or
        "AUTO_MODERATION_ACTION_EXECUTION" or "AUTO_MODERATION_MENTION_RAID_DETECTION";

    internal async Task<bool> Allows(GuildStore db, long user)
    {
        if (Channel is long channel && (Kind is AudienceKind.ChannelViewers))
        {
            // Both probes are plain single-table predicates; they share the caller's connection
            // because ChannelAccess.BitsAsync below reads through the same store.
            await using var ef = EfGatewayReads.Bound(db.Connection, db.Transaction);
            if (Guild is long g && !await EfGatewayReads.ChannelBelongsToGuild(ef, db.Token, channel, g)) return false;
            if (Guild == null && await EfGatewayReads.DmClosedToUser(ef, db.Token, channel, user)) return false;
            ulong needed = GuildPerm.View | Required;
            return (await ChannelAccess.BitsAsync(db,user,channel) & needed) == needed;
        }
        // Guild-wide rules are the ported upstream ones (GuildAudience.Allows).
        return await new AudienceRule(Kind,Guild,Channel,Required).Allows(db,user);
    }

    /// <summary>The access rule for a guild or channel resource event. Null means "this frame is not
    /// deliverable": its address is missing or self-contradictory. Null is never an error - the frame
    /// is skipped and the session carrying it stays usable.</summary>
    internal static RemoteAccess? From(ReplicationEnvelope e)
    {
        if (AudienceRule.Address(e) is not var (guild, channel)) return null;
        bool addressedToGuild = e.Guild.HasValue;
        switch (e.Name)
        {
            case "CHANNEL_CREATE": case "CHANNEL_UPDATE": case "CHANNEL_DELETE":
            case "THREAD_CREATE": case "THREAD_UPDATE": case "THREAD_DELETE":
            case "THREAD_MEMBERS_UPDATE":
            {
                var target = ReplicationEnvelope.Snow(e.Data,"id");
                if (target == null) return null;
                // The event names the channel itself; an explicit channel address must agree with it.
                if (channel.HasValue && channel != target) return null;
                return new(guild,target,0,AudienceKind.ResourceViewers);
            }
            case "MESSAGE_CREATE": case "MESSAGE_UPDATE": case "MESSAGE_DELETE": case "MESSAGE_DELETE_BULK":
            case "MESSAGE_REACTION_ADD": case "MESSAGE_REACTION_REMOVE": case "MESSAGE_REACTION_REMOVE_ALL": case "MESSAGE_REACTION_REMOVE_EMOJI":
            case "CHANNEL_PINS_UPDATE": case "TYPING_START": case "VOICE_STATE_UPDATE": case "VOICE_CHANNEL_EFFECT_SEND":
                return channel == null ? null : new(guild,channel,0,AudienceKind.ChannelViewers);
            case "FORUM_UNREADS":
                // Op 28 (RequestForumUnreads) echoes guild_id/channel_id of the forum itself; replaying it
                // after a membership/permission change re-checks VIEW_CHANNEL (always included by Allows)
                // plus READ_MESSAGE_HISTORY, matching the live request-time check in GatewayForumSoundboard.cs.
                return guild == null || channel == null ? null : new(guild,channel,GuildPerm.History,AudienceKind.ChannelViewers);
            case "SOUNDBOARD_SOUNDS":
                // Op 31 (RequestSoundboardSounds) is guild-scoped only (no channel_id in its payload).
                return guild == null ? null : new(guild,null,0,AudienceKind.Members);
            case "INVITE_CREATE": case "INVITE_DELETE": case "GUILD_INTEGRATIONS_UPDATE":
                return guild == null ? null : new(guild,channel,GuildPerm.Guild,AudienceKind.MembersWithRight);
            case "WEBHOOKS_UPDATE":
                return guild == null ? null : new(guild,channel,1UL << 29,AudienceKind.MembersWithRight);
            case "GUILD_BAN_ADD": case "GUILD_BAN_REMOVE":
                return guild == null ? null : new(guild,channel,1UL << 2,AudienceKind.MembersWithRight);
            case "GUILD_JOIN_REQUEST_CREATE": case "GUILD_JOIN_REQUEST_UPDATE": case "GUILD_JOIN_REQUEST_DELETE":
                // Upstream gates on KICK_MEMBERS only when the event was addressed with opts.guild_id.
                return guild == null ? null : addressedToGuild
                    ? new(guild,channel,1UL << 1,AudienceKind.JoinRequests) : new(guild,channel,0,AudienceKind.Members);
            case "VOICE_CHANNEL_STATUS_UPDATE": case "VOICE_CHANNEL_START_TIME_UPDATE":
                // `if (!guild_id || !canSee(this, guild_id, data?.id)) return;`
                if (guild == null) return null;
                return new(guild,ReplicationEnvelope.Snow(e.Data,"id") ?? channel,0,AudienceKind.ResourceViewers);
            case "GUILD_ROOM_UPDATE": case "GUILD_ROOM_DISCONNECT":
                // listener.ts e9d908f3:664-667. A room event with no guild or channel is not deliverable,
                // but it is also not a corrupt resume buffer: Unrestricted keeps the session usable.
            {
                var room = ReplicationEnvelope.Snow(e.Data,"channel_id") ?? ReplicationEnvelope.Snow(e.Data,"room_id") ?? channel;
                if (guild == null || room == null) return RemoteAccess.Unrestricted;
                return new(guild, room, 0, AudienceKind.ChannelViewers);
            }
            case "GUILD_CREATE": case "GUILD_UPDATE": case "GUILD_DELETE":
            {
                var guildId = ReplicationEnvelope.Snow(e.Data,"id");
                if (guildId == null || guild != null && guild != guildId || channel != null) return null;
                return new(guildId,null,0,AudienceKind.Members);
            }
            case "GUILD_ROLE_CREATE": case "GUILD_ROLE_DELETE": case "GUILD_ROLE_UPDATE":
            case "GUILD_MEMBER_ADD": case "GUILD_MEMBER_REMOVE": case "GUILD_MEMBER_UPDATE": case "GUILD_EMOJIS_UPDATE": case "GUILD_STICKERS_UPDATE":
            case "APPLICATION_COMMAND_CREATE": case "APPLICATION_COMMAND_DELETE": case "APPLICATION_COMMAND_UPDATE": case "PRESENCE_UPDATE":
                return guild == null ? null : new(guild,channel,0,AudienceKind.Members);
            default:
                // Any other guild resource name follows the ported switch ( GuildAudience.For ):
                // a right, a visible channel, or plain membership.
                if (!ResourceEvent(e.Name)) return null;
                var rule = AudienceRule.For(e.Name,e.Data,guild,channel,addressedToGuild);
                return rule.Kind == AudienceKind.Unrestricted || rule.Kind == AudienceKind.Unaddressed ? null
                    : new(rule.Guild,rule.Channel,rule.Required,rule.Kind);
        }
    }

    internal static RemoteAccess? FromDispatch(string name, JsonElement data)
    {
        var envelope = new ReplicationEnvelope("", name, data, ReplicationEnvelope.Snow(data,"guild_id"),
            ReplicationEnvelope.Snow(data,"channel_id"), null, null, null, null, null, null, 0);
        return From(envelope);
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

        if (e.NativeScope is "recipient" or "device" or "guild")
        {
            // recipient/device: a native HTTP writer already computed the exact post-commit audience, and a
            // delete/removal may no longer have a SQL row. Guild: the publishing process resolved nothing -
            // each process fans out to its own connected members and re-checks their rights (below).
            if (e.NativeScope == "guild") { await GuildFanout(e, message, connected, ct); return; }
            events.Deliver(e.DeviceOwner!.Value, e.Session, message);
            return;
        }
        if (e.Guild == null && e.Channel == null && e.Session != null && e.User == null)
        {
            await using var db = await database.OpenAsync(ct);
            var store = new GuildStore(db,null,ct);
            long? owner;
            await using (var ef = EfGatewayReads.Bound(db))
                owner = await EfGatewayReads.SessionOwner(ef, ct, e.Session);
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
        if (access == null) return; // Recognised scope with no provable address, or an unknown broad event: skip, never deliver.
        if (e.Name == "PRESENCE_UPDATE")
        {
            var subject = ReplicationEnvelope.Snow(GatewayInput.Property(e.Data,"user"),"id");
            if (subject == null || e.PublicPresence(subject.Value) is not { } publicPresence) return;
            message = message with { Data = publicPresence, PresenceUser = subject, PresenceGuild = access.Guild };
        }
        message = message with { Access = access };
        await using var connection = await database.OpenAsync(ct);
        var permissions = new GuildStore(connection,null,ct);
        if (message.PresenceUser is long from && access.Guild is long guild)
        {
            await using var ef = EfGatewayReads.Bound(connection);
            if (!await EfGatewayReads.IsMember(ef, ct, guild, from)) return;
        }
        foreach (long user in connected)
            if (await access.Allows(permissions,user)) events.Deliver(user,null,message);
    }

    // A native guild publication (SpacebarEvents.PublishToGuild). Every process that receives it fans
    // out to its own connected members; the per-event audience rule is applied per receiver.
    private async Task GuildFanout(ReplicationEnvelope e, SpacebarEvents.Dispatch message, long[] connected, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var store = new GuildStore(db,null,ct);
        var access = RemoteAccess.From(e);
        if (access == null) return;
        var rule = new AudienceRule(access.Kind, access.Guild, access.Channel, access.Required);
        foreach (long user in await AudienceRule.Receivers(store, rule, connected))
            events.Deliver(user, null, message with { Access = access });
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
