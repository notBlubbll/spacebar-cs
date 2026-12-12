// SPDX-License-Identifier: AGPL-3.0-or-later
// Wire behavior: spacebar/server fb69198a, gateway/events/{Connection,Message} and gateway/util/Send.
using System.IO.Compression;
using System.Net.WebSockets;
using System.Text.Json;
using ZstdSharp;

namespace Spacebar.Server;

internal sealed class GatewayCodec : IDisposable
{
    internal const int MaxInbound = 64 * 1024;
    private readonly bool etf;
    private readonly MemoryStream output = new();
    private readonly MemoryStream input = new();
    private readonly ZLibStream? deflate;
    private readonly ZLibStream? inflate;
    private readonly CompressionStream? zstd;
    private readonly Decompressor? unzstd;

    public GatewayCodec(IQueryCollection query)
    {
        string encoding = query["encoding"].ToString();
        if (encoding is not ("" or "json" or "etf")) throw new GatewayError(4002, "Unknown encoding");
        etf = encoding == "etf";
        // The pinned TS gateway reads 'version', not the common client query 'v'.
        if (query["version"].ToString() is not ("" or "8")) throw new GatewayError(4012, "Invalid API version");
        switch (query["compress"].ToString())
        {
            case "": break;
            case "zlib-stream":
                deflate = new(output, CompressionLevel.Fastest, leaveOpen: true);
                inflate = new(input, CompressionMode.Decompress, leaveOpen: true);
                break;
            case "zstd-stream":
                // One stream for the connection: a fresh frame per send leaves the client's streaming
                // decoder waiting for a header it has already consumed, so it never sees READY.
                zstd = new(output, 6, leaveOpen: true);
                unzstd = new();
                break;
            default: throw new GatewayError(4002, "Unknown compression");
        }
    }

    public async ValueTask SendAsync(WebSocket socket, object frame, CancellationToken ct)
    {
        var payload = etf ? GatewayEtf.Encode(JsonSerializer.SerializeToElement(frame)) : JsonSerializer.SerializeToUtf8Bytes(frame);
        ReadOnlyMemory<byte> message = payload;
        if (deflate is not null)
        {
            output.SetLength(0);
            deflate.Write(payload);
            deflate.Flush();
            message = output.GetBuffer().AsMemory(0, checked((int)output.Length));
        }
        else if (zstd is not null)
        {
            output.SetLength(0);
            zstd.Write(payload);
            zstd.Flush();
            message = output.GetBuffer().AsMemory(0, checked((int)output.Length));
        }

        var type = etf || deflate is not null || zstd is not null ? WebSocketMessageType.Binary : WebSocketMessageType.Text;
        await socket.SendAsync(message, type, true, ct);
    }

    public JsonElement Decode(byte[] bytes, WebSocketMessageType type)
    {
        try
        {
            if (bytes.Length == 0) throw new InvalidDataException();
            // Uncompressed client payloads are valid when outbound compression was negotiated.
            if (type == WebSocketMessageType.Text || bytes[0] == '{') return JsonSerializer.Deserialize<JsonElement>(bytes);
            if (etf && bytes[0] == 131) return GatewayEtf.Decode(bytes);
            if (inflate is not null)
            {
                input.SetLength(0);
                input.Write(bytes);
                input.Position = 0;
                var buffer = new byte[MaxInbound + 1];
                var count = inflate.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
                if (count > MaxInbound) throw new InvalidDataException();
                bytes = buffer[..count];
            }
            else if (unzstd is not null)
            {
                var buffer = new byte[MaxInbound];
                bytes = buffer[..unzstd.Unwrap(bytes, buffer.AsSpan())];
            }
            return etf ? GatewayEtf.Decode(bytes) : JsonSerializer.Deserialize<JsonElement>(bytes);
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or ZstdException or ArgumentException or EndOfStreamException or FormatException)
        {
            throw new GatewayError(4002, "Invalid payload");
        }
    }

    public void Dispose()
    {
        deflate?.Dispose();
        inflate?.Dispose();
        zstd?.Dispose();
        unzstd?.Dispose();
        input.Dispose();
        output.Dispose();
    }
}

internal sealed class GatewayError(int code, string reason) : Exception(reason)
{
    public int Code { get; } = code;
}

// Doc-gap coverage note for pages/gateway/gateway-events.mdx, as changed by discord-userdoccers
// PR #633 "Miscellaneous Additions" (consolidated from Docs/Pr633DocGaps.cs).
//
// The PR is docs-only: it adds index rows for Initial Guild, State Update, Presences Replace,
// Lobby Member Connect, Lobby Member Disconnect, User Settings Proto Update and Voice State
// Update Batch, and writes new sections for State Update, Presences Replace and Voice State
// Update Batch. It adds no RouteHeader block and no HTTP route: every added item is a Gateway
// dispatch, so no routes were mapped for it (same shape as the other helper-only doc gaps).
//
// Per-event status on this server:
//
//   USER_SETTINGS_PROTO_UPDATE - implemented.
//     SettingsProtoEndpoints.cs (PATCH settings-proto and PATCH settings) publishes
//     { settings: { proto, type }, json_settings: { proto, type }, partial: false } to every
//     session of the user, and Accounts/UserSettings.cs (AnnounceSettings) does the same for the
//     settings routes. The documented fields settings and partial are present; json_settings is
//     an extra field.
//
//   VOICE_STATE_UPDATE_BATCH - skipped.
//     Only the single VOICE_STATE_UPDATE is produced (Gateway/GatewayVoice.cs,
//     Guilds/GuildMembers.cs, Media/StageVoice.cs, Media/StageInstances.cs,
//     Community/ScheduledEventsEndpoints.cs). No producer emits the documented
//     { voice_states: [...] } batch.
//
//   PRESENCES_REPLACE - skipped.
//     Presence fan-out only sends PRESENCE_UPDATE (Gateway/SpacebarEvents.cs,
//     PublishPresence/DeliverPresence). The documented post-outage bulk replace is not emitted.
//
//   INITIAL_GUILD - skipped.
//     READY carries the guild list inline (Gateway/GatewayState.cs) and no dispatch named
//     INITIAL_GUILD exists. initial_guild_id (client state) is not parsed anywhere.
//
//   STATE_UPDATE - skipped.
//     Apex assignments are computed on demand and served in READY (Gateway/GatewayState.cs) and
//     GET /api/apex/experiments (Community/AdminUsersAndConfig.cs, shared ApexExperiments). No
//     STATE_UPDATE dispatch is emitted when assignments change; the docs mark it "Possibly sent".
//
//   LOBBY_MEMBER_CONNECT / LOBBY_MEMBER_DISCONNECT - skipped.
//     Lobby membership changes emit LOBBY_MEMBER_ADD / LOBBY_MEMBER_UPDATE / LOBBY_MEMBER_REMOVE
//     instead (Lobbies/LobbyEndpoints.cs).
// 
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

/// <summary>Gateway opcodes from pages/gateway/opcodes-and-close-codes.mdx.</summary>
public static class GatewayOpcodes
{
    public static string? Name(int opcode) => opcode switch
    {
        0 => "Dispatch",
        1 => "Heartbeat",
        2 => "Identify",
        3 => "Presence Update",
        4 => "Voice State Update",
        5 => "Voice Server Ping",
        6 => "Resume",
        7 => "Reconnect",
        8 => "Request Guild Members",
        9 => "Invalid Session",
        10 => "Hello",
        11 => "Heartbeat ACK",
        12 => "Guild Sync",
        13 => "Call Connect",
        14 => "Guild Subscriptions",
        15 => "Lobby Connect",
        16 => "Lobby Disconnect",
        17 => "Lobby Voice States",
        18 => "Stream Create",
        19 => "Stream Delete",
        20 => "Stream Watch",
        21 => "Stream Ping",
        22 => "Stream Set Paused",
        23 => "LFG Subscriptions",
        24 => "Request Guild Application Commands",
        25 => "Embedded Activity Create",
        26 => "Embedded Activity Delete",
        27 => "Embedded Activity Update",
        28 => "Request Forum Unreads",
        29 => "Remote Command",
        30 => "Request Deleted Entity IDs",
        31 => "Request Soundboard Sounds",
        32 => "Speed Test Create",
        33 => "Speed Test Delete",
        34 => "Request Last Messages",
        35 => "Search Recent Members",
        36 => "Request Channel Statuses",
        37 => "Guild Subscriptions Bulk",
        38 => "Guild Channels Resync",
        39 => "Request Channel Member Count",
        40 => "QoS Heartbeat",
        41 => "Update Time Spent Session ID",
        42 => "Lobby Voice Server Ping",
        43 => "Request Channel Info",
        _ => null
    };
}

/// <summary>Gateway close event codes from pages/gateway/opcodes-and-close-codes.mdx.</summary>
public static class GatewayCloseCodes
{
    public const int UnknownError = 4000;
    public const int UnknownOpcode = 4001;
    public const int DecodeError = 4002;
    public const int NotAuthenticated = 4003;
    public const int AuthenticationFailed = 4004;
    public const int AlreadyAuthenticated = 4005;
    /// <summary>Deprecated in the doc; still emitted for a removed session.</summary>
    public const int SessionNoLongerValid = 4006;
    public const int InvalidSeq = 4007;
    public const int RateLimited = 4008;
    public const int SessionTimedOut = 4009;
    public const int InvalidShard = 4010;
    public const int ShardingRequired = 4011;
    public const int InvalidApiVersion = 4012;
    public const int InvalidIntents = 4013;
    public const int DisallowedIntents = 4014;
    public const int TooManySessions = 4015;
    public const int ConnectionRequestCanceled = 4016;

    public static string? Name(int code) => code switch
    {
        UnknownError => "Unknown error",
        UnknownOpcode => "Unknown opcode",
        DecodeError => "Decode error",
        NotAuthenticated => "Not authenticated",
        AuthenticationFailed => "Authentication failed",
        AlreadyAuthenticated => "Already authenticated",
        SessionNoLongerValid => "Session no longer valid",
        InvalidSeq => "Invalid seq",
        RateLimited => "Rate limited",
        SessionTimedOut => "Session timed out",
        InvalidShard => "Invalid shard",
        ShardingRequired => "Sharding required",
        InvalidApiVersion => "Invalid API version",
        InvalidIntents => "Invalid intent(s)",
        DisallowedIntents => "Disallowed intent(s)",
        TooManySessions => "Too many sessions",
        ConnectionRequestCanceled => "Connection request canceled",
        _ => null
    };

    public static string? Explain(int code) => code switch
    {
        UnknownError => "We're not sure what went wrong. Try reconnecting?",
        UnknownOpcode => "You sent an invalid Gateway opcode or an invalid payload for an opcode. Don't do that!",
        DecodeError => "You sent an invalid payload. Don't do that!",
        NotAuthenticated => "You sent us a payload prior to identifying, or this session has been invalidated.",
        AuthenticationFailed => "The account token sent with your identify payload is incorrect.",
        AlreadyAuthenticated => "You sent more than one identify payload. Don't do that!",
        SessionNoLongerValid => "Your session is no longer valid.",
        InvalidSeq => "The sequence sent when resuming the session was invalid. Reconnect and start a new session.",
        RateLimited => "Woah nelly! You're sending payloads too quickly. Slow it down! You will be disconnected on receiving this.",
        SessionTimedOut => "Your session timed out. Reconnect and start a new one.",
        InvalidShard => "You sent us an invalid shard when identifying.",
        ShardingRequired => "The session would have handled too many guilds - you are required to shard your connection in order to connect.",
        InvalidApiVersion => "You sent an invalid version for the Gateway.",
        InvalidIntents => "You sent an invalid intent for a Gateway intent. You may have incorrectly calculated the bitwise value.",
        DisallowedIntents => "You sent a disallowed intent for a Gateway intent. You may have tried to specify an intent that you have not enabled or are not approved for.",
        TooManySessions => "You have more than the allowed amount of user account Gateway sessions open.",
        ConnectionRequestCanceled => "Console device connection request was canceled. The Gateway session is no longer needed.",
        _ => null
    };
}

