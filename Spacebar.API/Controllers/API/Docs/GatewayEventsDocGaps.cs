// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc-gap record for pages/gateway/gateway-events.mdx
// (https://docs.discord.food/gateway/gateway-events, discord-userdoccers master).
//
// The page documents the Gateway wire protocol, not HTTP routes: 234 event names
// (28 send, 5 receive, 202 dispatch; "Dispatch" itself is the envelope) plus the READY and
// READY_SUPPLEMENTAL structures. There is no RouteHeader block and no route family for this
// file to map, so Map() registers nothing; the audit below and the tables at the bottom are
// the deliverable, in the same spirit as Docs/GatewayOpcodesDocGaps.cs.
//
// Native implementation:
//   * Send/receive opcodes - Gateway/GatewayEndpoints.cs (opcode switch), GatewayMembers.cs
//     (8/12/14), GatewayMemberLists.cs (14/15/37), GatewayThreads.cs, GatewayForumSoundboard.cs
//     (28/31/36/43), GatewayVoice.cs (4/18/19/20), GatewayQosToken.cs (40).
//     Docs/GatewayOpcodesDocGaps.cs records which opcodes are handled, ignored or aliased.
//   * Dispatch events - REST owners publish through SpacebarEvents.PublishToUser /
//     PublishToGuild / PublishToSession (Gateway/SpacebarEvents.cs) or queue on
//     ChatEndpoints.Request (Notify/NotifyUser); Gateway/EventProducers.cs wraps the
//     producers whose upstream emission site is outside a resource handler. The complete
//     discord-oss EVENT-union inventory (117 names, each with its native emitter and
//     handler) is docs/parity/findings/verify-gateway.md, Round 6.
//   * READY - GatewayState.Ready (Gateway/GatewayState.cs) assembles both payloads;
//     GatewayConnection.Dispatch adds _trace. The documented top-level fields Ready() does
//     not assemble are listed in GatewayReadyFields.MissingNatively.
//
// Documented dispatch names with no native producer literal fall into four groups, each of
// which would have to be fixed in a file outside this one:
//   * Gateway-protocol replies with no REST trigger: CHANNEL_SYNC, CHANNEL_MEMBER_COUNT_UPDATE,
//     DELETED_ENTITY_IDS, LAST_MESSAGES, REMOTE_COMMAND, SPEED_TEST_CREATE/SERVER_UPDATE/
//     UPDATE/DELETE, LOBBY_VOICE_STATE_UPDATE, LOBBY_VOICE_SERVER_UPDATE, PASSIVE_UPDATE_V1/V2,
//     CHANNEL_UPDATE_PARTIAL, CHANNEL_UNREAD_UPDATE.
//   * Documented but never emitted upstream (no producer in discord-oss; see the GW-S01/
//     GW-S02 notes in EventProducers.cs and EntitlementDocGaps.cs): ENTITLEMENT_CREATE/
//     UPDATE/DELETE, GIFT_CODE_CREATE/UPDATE, GUILD_SOUNDBOARD_SOUNDS_UPDATE,
//     MESSAGE_REACTION_ADD_MANY.
//   * Produced by another resource page's Docs file, which owns the triggering route:
//     CHANNEL_PINS_ACK / GUILD_FEATURE_ACK / USER_NON_CHANNEL_ACK (Docs/ReadStateDocGaps.cs),
//     USER_SUBSCRIPTIONS_UPDATE (Docs/SubscriptionDocGaps.cs), NOTIFICATION_CENTER_ITEM_*
//     (Docs/NotificationCenterDocGaps.cs), STAGE_INSTANCE_* (Docs/StageInstanceDocGaps.cs),
//     LOBBY_MESSAGE_* (Lobbies/LobbyEndpoints.cs), and the remaining feature families
//     (billing, quests, game servers, powerups, gifts, application identities, ...).
//   * Listed only in the bot intent map (Gateway/GatewayIntents.cs), never emitted:
//     GUILD_AUDIT_LOG_ENTRY_CREATE, INTEGRATION_CREATE/UPDATE/DELETE.
//
// Why no override is registered here: a Docs file can only re-register an existing HTTP
// template at a lower endpoint Order and call the original handler (Docs/ReadStateDocGaps.cs,
// Docs/Pr648DocGaps.cs). The opcode-only events have no template at all, and the REST-owned
// events are already registered by their own page's file - a second Order -1 endpoint for
// the same template is an AmbiguousMatchException, and a second dispatch would duplicate
// events. Protocol behavior is covered by Test/Spacebar.Server/contracts/gateway_*_contract.py.
namespace Spacebar.Server;

public static class GatewayEventsDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // Nothing to map: the page defines no HTTP routes (see the header).
    }
}

/// <summary>The event names of pages/gateway/gateway-events.mdx, as documented.</summary>
public static class GatewayEventNames
{
    /// <summary>Send Events table, in page order. These are opcode labels; the wire carries opcodes, not names.</summary>
    public static readonly string[] Send =
    [
        "Identify", "Resume", "Heartbeat",
        "QoS Heartbeat", "Update Time Spent Session ID", "Update Presence",
        "Update Voice State", "Ping Voice Server", "Create Stream",
        "Watch Stream", "Set Stream Paused", "Delete Stream",
        "Ping Stream Server", "Update Lobby Voice States", "Ping Lobby Voice Server",
        "Request Guild Members", "Request Call Connect", "Remote Command",
        "Get Deleted Entity IDs Not Matching Hash", "Request Soundboard Sounds", "Create Speed Test",
        "Delete Speed Test", "Request Last Messages", "Search Recent Members",
        "Resync Guild Channels", "Request Channel Statuses", "Request Channel Member Count",
        "Request Channel Info",
    ];

    /// <summary>Receive Events table, in page order, minus the Dispatch envelope row.</summary>
    public static readonly string[] Receive =
    [
        "Hello", "Heartbeat ACK", "Reconnect",
        "Invalid Session",
    ];

    /// <summary>Dispatch Events table, in page order and deduplicated: the documented `t` values.</summary>
    public static readonly string[] Dispatch =
    [
        "Ready", "Ready Supplemental", "Resumed",
        "Rate Limited", "Remote Command", "Activity Invite Create",
        "Auth Session Change", "Authenticator Create", "Authenticator Update",
        "Authenticator Delete", "Application Command Permissions Update", "Auto Moderation Rule Create",
        "Auto Moderation Rule Update", "Auto Moderation Rule Delete", "Auto Moderation Action Execution",
        "Auto Moderation Mention Raid Detection", "Billing Popup Bridge Callback", "Call Create",
        "Call Update", "Call Delete", "Channel Create",
        "Channel Update", "Channel Delete", "Channel Sync",
        "Channel Update Partial", "Channel Statuses", "Channel Info",
        "Channel Member Count Update", "Channel Unread Update", "Channel Pins Update",
        "Channel Pins Ack", "Channel Recipient Add", "Channel Recipient Remove",
        "Console Command Update", "Conversation Summary Update", "Creator Monetization Restrictions Update",
        "Deleted Entity IDs", "DM Settings Upsell Show", "Thread Create",
        "Thread Update", "Thread Delete", "Thread List Sync",
        "Thread Member Update", "Thread Members Update", "Embedded Activity Update V2",
        "Entitlement Create", "Entitlement Update", "Entitlement Delete",
        "Experiment Session Override Create", "Experiment Session Override Delete", "Friend Suggestion Create",
        "Friend Suggestion Delete", "Game Server Create", "Game Server Update",
        "Game Server Delete", "Gift Code Create", "Gift Code Update",
        "Guild Create", "Guild Update", "Guild Delete",
        "Guild Application Command Index Update", "Guild Applied Boosts Update", "Guild Audit Log Entry Create",
        "Guild Ban Add", "Guild Ban Remove", "Guild Bulk Ban Update",
        "Guild Directory Entry Create", "Guild Directory Entry Update", "Guild Directory Entry Delete",
        "Guild Emojis Update", "Guild Stickers Update", "Guild Feature Ack",
        "Guild Join Request Create", "Guild Join Request Update", "Guild Join Request Delete",
        "Guild Member Add", "Guild Member Update", "Guild Member Remove",
        "Guild Members Chunk", "Guild Official Game Applications Update", "Guild Powerup Entitlements Create",
        "Guild Powerup Entitlements Delete", "Guild Role Create", "Guild Role Update",
        "Guild Role Delete", "Guild Scheduled Event Create", "Guild Scheduled Event Update",
        "Guild Scheduled Event Delete", "Guild Scheduled Event Exception Create", "Guild Scheduled Event Exception Update",
        "Guild Scheduled Event Exception Delete", "Guild Scheduled Event Exceptions Delete", "Guild Scheduled Event User Add",
        "Guild Scheduled Event User Remove", "Guild Soundboard Sound Create", "Guild Soundboard Sound Update",
        "Guild Soundboard Sound Delete", "Guild Soundboard Sounds Update", "Soundboard Sounds",
        "Guild Integrations Update", "Integration Create", "Integration Update",
        "Integration Delete", "Interaction Create", "Interaction Failure",
        "Interaction Success", "Application Command Autocomplete Response", "Interaction Modal Create",
        "Interaction IFrame Modal Create", "Social Layer SKU Purchase Eligibility Response", "Invite Create",
        "Invite Delete", "Message Create", "Message Update",
        "Message Delete", "Message Delete Bulk", "Message Ack",
        "Message Poll Vote Add", "Message Poll Vote Remove", "Message Reaction Add",
        "Message Reaction Add Many", "Message Reaction Remove", "Message Reaction Remove All",
        "Message Reaction Remove Emoji", "Reaction Notification Sent", "Recent Mention Delete",
        "Last Messages", "Notification Center Item Create", "Notification Center Item Delete",
        "Notification Center Items Ack", "Notification Center Item Completed", "Notification Settings Update",
        "OAuth2 Token Create", "OAuth2 Token Delete", "OAuth2 Token Revoke",
        "Payment Update", "Presence Update", "Quests User Status Update",
        "Quests User Completion Update", "Relationship Add", "Relationship Update",
        "Relationship Remove", "Game Invite Create", "Game Invite Delete",
        "Game Invite Delete Many", "Game Relationship Add", "Game Relationship Remove",
        "Lobby Create", "Lobby Update", "Lobby Delete",
        "Lobby Member Add", "Lobby Member Update", "Lobby Member Remove",
        "Lobby Message Create", "Lobby Message Update", "Lobby Message Delete",
        "Lobby Voice State Update", "Lobby Voice Server Update", "Passive Update V1",
        "Passive Update V2", "Saved Message Create", "Saved Message Delete",
        "Sessions Replace", "Stage Instance Create", "Stage Instance Update",
        "Stage Instance Delete", "Stream Create", "Stream Server Update",
        "Stream Update", "Stream Delete", "Speed Test Create",
        "Speed Test Server Update", "Speed Test Update", "Speed Test Delete",
        "Typing Start", "User Update", "User Application Update",
        "User Application Remove", "User Application Identity Update", "User Application Identity Remove",
        "User Connections Update", "User Guild Settings Update", "User Merge Operation Completed",
        "User Non Channel Ack", "User Note Update", "User Payment Browser Checkout Done",
        "User Payment Client Add", "User Payment Sources Update", "User Subscriptions Update",
        "User Premium Guild Subscription Slot Create", "User Premium Guild Subscription Slot Update", "User Premium Guild Subscription Slot Delete",
        "User Required Action Update", "User Settings Update", "Audio Settings Update",
        "Voice State Update", "Voice Server Update", "Voice Channel Effect Send",
        "Voice Channel Start Time Update", "Voice Channel Status Update", "Virtual Currency Balance Update",
        "Webhooks Update",
    ];

    /// <summary>True when <paramref name="name"/> is one of the documented dispatch names.</summary>
    public static bool IsDocumentedDispatch(string name) => Array.IndexOf(Dispatch, name) >= 0;
}

/// <summary>READY fields from pages/gateway/gateway-events.mdx.</summary>
public static class GatewayReadyFields
{
    /// <summary>The ###### Ready Structure table, in page order.</summary>
    public static readonly string[] Documented =
    [
        "_trace", "v", "user",
        "user_settings", "user_settings_proto", "notification_settings",
        "user_guild_settings", "read_state", "guilds",
        "guild_join_requests", "relationships", "game_relationships",
        "friend_suggestion_count?", "private_channels", "connected_accounts",
        "notes", "presences", "merged_presences",
        "merged_members", "users", "linked_users",
        "application?", "scopes?", "session_id",
        "session_type", "sessions", "static_client_session_id",
        "auth_session_id_hash", "auth_token?", "analytics_token",
        "auth", "required_action?", "country_code",
        "geo_ordered_rtc_regions", "consents", "tutorial",
        "shard?", "resume_gateway_url", "api_code_version",
        "experiments", "guild_experiments", "apex_experiments?",
        "explicit_content_scan_version", "pending_payments?", "av_sf_protocol_floor?",
        "feature_flags?", "lobbies?", "user_application_profiles?",
        "connection_request_data?", "ad_personalization_toggles_disabled", "broadcaster_user_ids",
        "regional_feature_config",
    ];

    /// <summary>
    /// Documented fields that GatewayState.Ready does not assemble (audited against
    /// Gateway/GatewayState.cs). _trace is not listed: GatewayConnection.Dispatch adds it.
    /// Optional and deprecated fields are included; remove a name when Ready() sends it.
    /// </summary>
    public static readonly string[] MissingNatively =
    [
        "notes", "merged_presences", "linked_users",
        "scopes", "static_client_session_id", "auth_token",
        "shard", "explicit_content_scan_version", "pending_payments",
        "av_sf_protocol_floor", "feature_flags", "lobbies",
        "user_application_profiles", "connection_request_data", "ad_personalization_toggles_disabled",
        "broadcaster_user_ids", "regional_feature_config",
    ];
}
