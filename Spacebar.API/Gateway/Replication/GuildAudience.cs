// SPDX-License-Identifier: AGPL-3.0-or-later
// Per-event audience rules ported from discord-oss 5ca66ac src/gateway/listener/listener.ts:
//   :426-443 consume        - a guild event is serialised per socket and reconciles membership
//   :493-514                 - subscription management that gates delivery (CHANNEL_CREATE/UPDATE,
//                              THREAD_CREATE, THREAD_MEMBERS_UPDATE require canSee(data.id))
//   :548-609                 - CHANNEL_DELETE / THREAD_DELETE carry no visibility test
//   :617-706 permission      - the per-event right a receiver must hold
// Every receiver is decided from CURRENT SQL state at delivery time, exactly as upstream re-reads
// this.permissions[guild_id] before each guild event.
using System.Text.Json;

namespace Spacebar.Server;

// How a receiver is selected for one event. Values follow listener.ts:617-706 top to bottom.
internal enum AudienceKind
{
    // Not a guild/channel resource event (user, device or session addressed): delivered as addressed.
    Unrestricted,
    // A resource event whose address cannot be trusted: no guild, or envelope/data identifiers that
    // disagree. Never delivered, and never treated as a corrupt resume buffer.
    Unaddressed,
    // default: (listener.ts:687-705) always sent to each member of the guild.
    Members,
    // permission.has(<Required>) on the guild: MANAGE_GUILD, MANAGE_WEBHOOKS, BAN_MEMBERS.
    MembersWithRight,
    // GUILD_JOIN_REQUEST_*: KICK_MEMBERS, but only when the event was addressed with opts.guild_id.
    JoinRequests,
    // Channel events (listener.ts:664-686): the receiver must see data.channel_id; a guild event
    // with no channel needs guild-level VIEW_CHANNEL.
    ChannelViewers,
    // CHANNEL_CREATE/UPDATE, THREAD_CREATE/UPDATE, THREAD_MEMBERS_UPDATE: the receiver must see the
    // channel named by data.id, or its parent when it is a public thread.
    ResourceViewers,
}

internal sealed record AudienceRule(AudienceKind Kind, long? Guild, long? Channel, ulong Required)
{
    internal static AudienceRule Unrestricted { get; } = new(AudienceKind.Unrestricted, null, null, 0);
    internal static AudienceRule Unaddressed { get; } = new(AudienceKind.Unaddressed, null, null, 0);

    private const ulong KickMembers = 1UL << 1, BanMembers = 1UL << 2, ManageGuild = 1UL << 5, ManageWebhooks = 1UL << 29;

    // The address a resource event must resolve to. Returns null when the envelope and its payload
    // disagree (e.g. a guild envelope carrying another guild's guild_id): such a frame is never
    // delivered, whatever the event name is.
    internal static (long? Guild, long? Channel)? Address(ReplicationEnvelope e)
    {
        long? dataGuild = ReplicationEnvelope.Snow(e.Data, "guild_id"), dataChannel = ReplicationEnvelope.Snow(e.Data, "channel_id");
        if (e.Guild.HasValue && dataGuild.HasValue && dataGuild != e.Guild || e.Channel.HasValue && dataChannel.HasValue && e.Channel != dataChannel) return null;
        return (e.Guild ?? dataGuild, e.Channel ?? dataChannel);
    }

    // listener.ts:617-706, same order, plus the subscription-management cases that return before Send.
    internal static AudienceRule For(string name, JsonElement data, long? guild, long? channel, bool addressedToGuild)
    {
        switch (name)
        {
            case "INVITE_CREATE": case "INVITE_DELETE": case "GUILD_INTEGRATIONS_UPDATE":
            case "AUTO_MODERATION_RULE_CREATE": case "AUTO_MODERATION_RULE_UPDATE": case "AUTO_MODERATION_RULE_DELETE":
            case "AUTO_MODERATION_ACTION_EXECUTION": case "AUTO_MODERATION_MENTION_RAID_DETECTION":
                return new(AudienceKind.MembersWithRight, guild, null, ManageGuild);
            case "WEBHOOKS_UPDATE":
                return new(AudienceKind.MembersWithRight, guild, null, ManageWebhooks);
            // GUILD_MEMBER_ADD / REMOVE / UPDATE (listener.ts:631-634): sent to every member.
            case "PRESENCE_UPDATE":
                return new(AudienceKind.Members, guild, null, 0);
            case "GUILD_BAN_ADD": case "GUILD_BAN_REMOVE":
                return new(AudienceKind.MembersWithRight, guild, null, BanMembers);
            case "GUILD_JOIN_REQUEST_CREATE": case "GUILD_JOIN_REQUEST_UPDATE": case "GUILD_JOIN_REQUEST_DELETE":
                // `if (opts.guild_id && !permission.has("KICK_MEMBERS")) return;` - only an event that was
                // explicitly guild-addressed is right-gated; one addressed to a channel is not.
                return addressedToGuild ? new(AudienceKind.JoinRequests, guild, null, KickMembers) : new(AudienceKind.Members, guild, null, 0);
            case "VOICE_CHANNEL_STATUS_UPDATE": case "VOICE_CHANNEL_START_TIME_UPDATE":
                // `if (!guild_id || !canSee(this, guild_id, data?.id)) return;`
                return new(AudienceKind.ResourceViewers, guild, ReplicationEnvelope.Snow(data, "id") ?? channel, 0);
            case "GUILD_ROOM_UPDATE": case "GUILD_ROOM_DISCONNECT":
            {
                // e9d908f3 listener.ts:664-667: if (!guild_id || !opts.channel_id || !canSee(this, guild_id, opts.channel_id)) return;
                var room = ReplicationEnvelope.Snow(data, "channel_id") ?? ReplicationEnvelope.Snow(data, "room_id") ?? channel;
                if (guild == null || room == null) return Unaddressed;
                return new(AudienceKind.ChannelViewers, guild, room, 0);
            }
            case "GUILD_SCHEDULED_EVENT_CREATE": case "GUILD_SCHEDULED_EVENT_UPDATE": case "GUILD_SCHEDULED_EVENT_DELETE":
            // e9d908f3 scheduled-events.ts:408,428,443 emit exception events with only guild_id in
            // the address, so listener.ts falls through to the default "every guild member" branch.
            case "GUILD_SCHEDULED_EVENT_EXCEPTION_CREATE": case "GUILD_SCHEDULED_EVENT_EXCEPTION_UPDATE": case "GUILD_SCHEDULED_EVENT_EXCEPTION_DELETE":
            case "STAGE_INSTANCE_CREATE": case "STAGE_INSTANCE_UPDATE": case "STAGE_INSTANCE_DELETE":
            case "VOICE_STATE_UPDATE": case "MESSAGE_CREATE": case "MESSAGE_DELETE": case "MESSAGE_DELETE_BULK":
            case "MESSAGE_UPDATE": case "CHANNEL_PINS_UPDATE": case "MESSAGE_REACTION_ADD": case "MESSAGE_REACTION_REMOVE":
            case "MESSAGE_REACTION_REMOVE_ALL": case "MESSAGE_REACTION_REMOVE_EMOJI": case "TYPING_START":
                // `if (channel_id ? !canSee(this, guild_id, channel_id) : !permission.has("VIEW_CHANNEL")) return;`
                return new(AudienceKind.ChannelViewers, guild, channel, 0);
            case "CHANNEL_CREATE": case "CHANNEL_UPDATE": case "THREAD_CREATE": case "THREAD_UPDATE": case "THREAD_MEMBERS_UPDATE":
                return new(AudienceKind.ResourceViewers, guild, ReplicationEnvelope.Snow(data, "id") ?? channel, 0);
            case "CHANNEL_DELETE": case "THREAD_DELETE":
                // A deletion is announced to every member; upstream applies no visibility test here.
                return new(AudienceKind.Members, guild, null, 0);
            case "GUILD_CREATE": case "GUILD_UPDATE": case "GUILD_DELETE":
            case "GUILD_ROLE_CREATE": case "GUILD_ROLE_UPDATE": case "GUILD_ROLE_DELETE":
            case "GUILD_EMOJIS_UPDATE": case "GUILD_STICKERS_UPDATE": case "GUILD_SOUNDBOARD_SOUND_CREATE":
            case "GUILD_SOUNDBOARD_SOUND_UPDATE": case "GUILD_SOUNDBOARD_SOUND_DELETE":
            case "GUILD_APPLICATION_COMMAND_INDEX_UPDATE": case "APPLICATION_COMMAND_PERMISSIONS_UPDATE":
            case "APPLICATION_COMMAND_CREATE": case "APPLICATION_COMMAND_UPDATE": case "APPLICATION_COMMAND_DELETE":
            case "GUILD_MEMBER_ADD": case "GUILD_MEMBER_REMOVE": case "GUILD_MEMBER_UPDATE":
            case "GUILD_PRUNE_UPDATE": case "GUILD_BULK_BAN_UPDATE": case "EMBEDDED_ACTIVITY_UPDATE_V2":
            case "GUILD_RAID_ALERT": case "GUILD_RAID_ALERT_CLEARED": case "THREAD_LIST_SYNC":
                // listener.ts:687-705 default: always sent. (GUILD_RAID_ALERT* is a native extension with
                // no upstream producer, so the default branch is the one that governs it.)
                return new(AudienceKind.Members, guild, null, 0);
            default:
                // Not a guild resource event at all (user, device or session addressed): the address alone
                // decides the recipient, as for USER_UPDATE, SESSIONS_REPLACE, INTERACTION_* upstream.
                return Unrestricted;
        }
    }

    // listener.ts:452-454: a guild event uses the receiver's guild permission; an event with no guild
    // uses DEFAULT_DM_PERMISSIONS (every DM recipient has VIEW_CHANNEL, so no further test applies).
    // Returns false for a receiver who is not currently a member of the guild.
    internal async Task<bool> Allows(GuildStore db, long user)
    {
        if (Kind == AudienceKind.Unrestricted) return true;
        if (Kind == AudienceKind.Unaddressed || Guild is not long guild) return false;
        GuildAuthority? authority = await ChannelAccess.GuildAsync(db, user, guild);
        if (authority == null) return false;
        ulong guildBits = authority.Bits;
        switch (Kind)
        {
            case AudienceKind.Members:
                return true;
            case AudienceKind.MembersWithRight: case AudienceKind.JoinRequests:
                return (guildBits & Required) == Required;
            case AudienceKind.ChannelViewers:
                if (Channel is long channel) return (await ChannelAccess.BitsAsync(db, user, channel) & GuildPerm.View) != 0;
                return (guildBits & GuildPerm.View) != 0;
            case AudienceKind.ResourceViewers:
                if (Channel is not long target) return (guildBits & GuildPerm.View) != 0;
                // canSee(socket, guild_id, channel_id) (listener.ts:169-175): the channel itself, or a
                // public thread through its parent.
                if ((await ChannelAccess.BitsAsync(db, user, target) & GuildPerm.View) != 0) return true;
                (int Type, long? ParentId)? row;
                await using (var ef = EfGatewayReads.Bound(db.Connection, db.Transaction))
                    row = await EfGatewayReads.ChannelParent(ef, db.Token, target, guild);
                if (row == null || row.Value.ParentId == null || row.Value.Type is not (10 or 11)) return false;
                return (await ChannelAccess.BitsAsync(db, user, row.Value.ParentId.Value) & GuildPerm.View) != 0;
            default:
                return false;
        }
    }

    // Connected local users that may receive a guild-addressed event, in a stable order.
    internal static async Task<List<long>> Receivers(GuildStore db, AudienceRule rule, IReadOnlyCollection<long> connected)
    {
        var result = new List<long>(connected.Count);
        foreach (long user in connected)
            if (await rule.Allows(db, user)) result.Add(user);
        return result;
    }
}
