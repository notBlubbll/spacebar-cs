// SPDX-License-Identifier: AGPL-3.0-or-later
// Gateway producers for events whose upstream emission sites sit outside the resource handlers,
// after discord-oss-full 5ca66ac39edc4083cf2c20243ae1d5972e2a2577:
//   src/api/util/handlers/Interaction.ts:489,514 - APPLICATION_COMMAND_AUTOCOMPLETE_RESPONSE,
//     INTERACTION_MODAL_CREATE (user/session-addressed)
//   src/api/util/handlers/ApplicationCommands.ts:162,325 - GUILD_APPLICATION_COMMAND_INDEX_UPDATE,
//     APPLICATION_COMMAND_PERMISSIONS_UPDATE (guild-addressed)
//   src/database/voice/VoiceChannels.ts:38 - VOICE_CHANNEL_START_TIME_UPDATE (guild-addressed)
//   src/database/voice/PrivateCalls.ts:197 - CALL_DELETE (channel-addressed, per participant)
//   src/gateway/util/ThreadSync.ts:54,88 - THREAD_LIST_SYNC, THREAD_MEMBER_LIST_UPDATE (direct
//     gateway sends, not bus events: they take the send callback and the query results)
//   src/util/util/RequiredAction.ts:11 - USER_REQUIRED_ACTION_UPDATE (user-addressed)
//   src/api/routes/guilds/#guild_id/integrations.ts:79 - GUILD_INTEGRATIONS_UPDATE (guild-addressed)
// Each method is a one-line addressing wrapper; the payload shape is the caller's, since every owner
// already holds the handler-scoped projection for its event.
//
// GW-S01 (upstream-dead producer): APPLICATION_COMMAND_CREATE/UPDATE/DELETE are declared in the
// EVENT union (src/util/interfaces/Event.ts:605,610,615; enum :963-965; union :1069-1071) and
// passed through by the gateway listener (src/gateway/listener/listener.ts:703-705), but no
// emitEvent producer exists anywhere in discord-oss e9d908f3 src/ (git grep finds only those
// declarations and listener cases). Native therefore deliberately has no producer for them here;
// the Members-audience routing in Gateway/Replication/GuildAudience.cs:103 and
// ReplicationRouter.cs:103 is listener parity only, retained in case a custom publish ever occurs.
// Do not confuse them with the two producers below that DO have upstream emit sites:
// APPLICATION_COMMAND_PERMISSIONS_UPDATE (ApplicationCommands.ts:325) and
// GUILD_APPLICATION_COMMAND_INDEX_UPDATE (ApplicationCommands.ts:162).
//
// GW-S02 (documented non-gap): no ENTITLEMENT_* gateway event exists upstream. Event.ts has no
// entitlement member (git grep ENTITLEMENT over e9d908f3 src/ finds only UNKNOWN_ENTITLEMENT in
// src/util/util/Constants.ts:385,577), and native publishes no ENTITLEMENT_* event either.
// Entitlement REST routes are Discord-spec surface (SPEC-01/SPEC-10), not gateway dispatches.
using System.Text.Json.Nodes;

namespace Spacebar.Server;

public static class GatewayEventProducers
{
    // ---- user/session-addressed (Applications/Interactions.cs) --------------------------------

    /// <summary>Interaction.ts:489. The autocomplete response goes to the invoking connection when
    /// its session id is known, otherwise to every session of the invoking user.</summary>
    public static void ApplicationCommandAutocompleteResponse(SpacebarEvents events, long userId, string? session, object data)
    {
        if (session is { Length: > 0 }) events.PublishToSession(userId, session, "APPLICATION_COMMAND_AUTOCOMPLETE_RESPONSE", data);
        else events.PublishToUser(userId, "APPLICATION_COMMAND_AUTOCOMPLETE_RESPONSE", data);
    }

    /// <summary>Interaction.ts:514. The modal must appear on the client that opened the interaction,
    /// so the invoking session is addressed when known.</summary>
    public static void InteractionModalCreate(SpacebarEvents events, long userId, string? session, object data)
    {
        if (session is { Length: > 0 }) events.PublishToSession(userId, session, "INTERACTION_MODAL_CREATE", data);
        else events.PublishToUser(userId, "INTERACTION_MODAL_CREATE", data);
    }

    // ---- guild-addressed ----------------------------------------------------------------------

    /// <summary>ApplicationCommands.ts:325.</summary>
    public static void ApplicationCommandPermissionsUpdate(SpacebarEvents events, long guildId, object data) =>
        events.PublishToGuild(guildId, "APPLICATION_COMMAND_PERMISSIONS_UPDATE", data);

    /// <summary>ApplicationCommands.ts:162.</summary>
    public static void GuildApplicationCommandIndexUpdate(SpacebarEvents events, long guildId, object data) =>
        events.PublishToGuild(guildId, "GUILD_APPLICATION_COMMAND_INDEX_UPDATE", data);

    /// <summary>VoiceChannels.ts:38. The payload's id is the channel, which is what the audience
    /// rule (GuildAudience.ResourceViewers) re-checks with canSee per receiver. voice_start_time is
    /// unix seconds, or null once the channel is empty (VoiceChannels.startTime).</summary>
    public static void VoiceChannelStartTimeUpdate(SpacebarEvents events, long guildId, long channelId, long? voiceStartTime) =>
        events.PublishToGuild(guildId, "VOICE_CHANNEL_START_TIME_UPDATE", new {
            id = AccountSql.Id(channelId), guild_id = AccountSql.Id(guildId), voice_start_time = voiceStartTime });

    /// <summary>guilds/#guild_id/integrations.ts:79. Guild-addressed so every process fans out to
    /// its own members and the MANAGE_GUILD audience rule applies per receiver.</summary>
    public static void GuildIntegrationsUpdate(SpacebarEvents events, long guildId) =>
        events.PublishToGuild(guildId, "GUILD_INTEGRATIONS_UPDATE", new { guild_id = AccountSql.Id(guildId) });

    // ---- channel-addressed, per participant (Chat/Calls.cs, next to its CALL_UPDATE publish) --

    /// <summary>PrivateCalls.ts:197. A call deletion is addressed to each participant of the channel
    /// individually (the channel row itself may already be gone).</summary>
    public static void CallDelete(SpacebarEvents events, IEnumerable<long> participants, long channelId, long? messageId = null)
    {
        var payload = new { channel_id = AccountSql.Id(channelId), message_id = messageId is long m ? AccountSql.Id(m) : null };
        foreach (long user in participants.Distinct()) events.PublishToUser(user, "CALL_DELETE", payload);
    }

    // ---- direct gateway sends (ThreadSync.ts:54,88 - not bus events) --------------------------

    /// <summary>ThreadSync.ts:54. Takes the gateway send callback and the query results.</summary>
    public static async Task ThreadListSync(Func<string, object, Task> send, long guildId, long[]? channelIds, JsonArray threads, JsonArray members)
    {
        var payload = new Dictionary<string, object?> {
            ["guild_id"] = AccountSql.Id(guildId), ["threads"] = threads, ["members"] = members };
        if (channelIds is { Length: > 0 }) payload["channel_ids"] = channelIds.Select(AccountSql.Id).ToArray();
        await send("THREAD_LIST_SYNC", payload);
    }

    /// <summary>ThreadSync.ts:88. Takes the gateway send callback and the query results.</summary>
    public static async Task ThreadMemberListUpdate(Func<string, object, Task> send, long guildId, long channelId, long threadId, JsonObject member, JsonArray? addedMembers = null)
    {
        var payload = new Dictionary<string, object?> {
            ["guild_id"] = AccountSql.Id(guildId), ["channel_id"] = AccountSql.Id(channelId),
            ["thread_id"] = AccountSql.Id(threadId), ["member"] = member };
        if (addedMembers != null) payload["added_members"] = addedMembers;
        await send("THREAD_MEMBER_LIST_UPDATE", payload);
    }

    // ---- user-addressed (Accounts login flow) -------------------------------------------------

    /// <summary>RequiredAction.ts:8-14. requiredAction(user) is "REQUIRE_VERIFIED_EMAIL" only while
    /// login.requireVerification is on and the user is neither a bot nor verified, otherwise null. The
    /// null is part of the payload: the client uses it to clear a previously shown action.</summary>
    public static void UserRequiredActionUpdate(SpacebarEvents events, long userId, string? requiredAction) =>
        events.PublishToUser(userId, "USER_REQUIRED_ACTION_UPDATE", new { required_action = requiredAction });
}