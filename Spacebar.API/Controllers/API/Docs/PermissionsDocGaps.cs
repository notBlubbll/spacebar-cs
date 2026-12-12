// SPDX-License-Identifier: AGPL-3.0-or-later
// Docs-gap audit for pages/topics/permissions.mdx
// (https://docs.discord.food/topics/permissions, discord-userdoccers master).
//
// The page defines no HTTP routes: it is the permission bit table, the base/overwrite
// computation pseudocode, implicit permissions, thread inheritance, timeout/quarantine
// masks, discoverable-guild lurker rules and permission syncing. There is therefore no
// Program.cs mapping for this file; it adds the documented reference model and the
// audit of the native server against it:
//
//   * PermissionsDoc     - every documented bit (0..53), the page's ^1^ MFA set, the
//                          timeout/quarantine masks and a direct port of the page's
//                          compute_base_permissions / compute_overwrites pseudocode;
//   * PermissionsDocGaps - the deviations found in the native tree, each pinned to the
//                          server file:line (and contract) that encodes it.
//
// Shared server files are owned by concurrent work, so no native constant is edited
// here: the deviations are recorded and the corrected values live in PermissionsDoc.
// Note: the page's USE_EXTERNAL_SOUNDS row repeats the bit-42 hex value by mistake
// (0x0000040000000000) while naming "(1 << 45)"; 1 << 45 is used below, matching the
// label and the server.
using System.Globalization;

namespace Spacebar.Server;

/// <summary>
/// The permission model documented by pages/topics/permissions.mdx.
/// </summary>
/// <remarks>
/// Bit values are the documented table; <see cref="All"/> is the OR of every documented
/// flag (bits 0..53) returned by the page's ALL for owners/administrators.
/// <see cref="Base"/>, <see cref="Overwrites"/>, <see cref="Implicit"/> and
/// <see cref="Restrict"/> follow the page's pseudocode and its prose sections.
/// </remarks>
public static class PermissionsDoc
{
    // ---- Bitwise Permission Flags (pages/topics/permissions.mdx) -------------------------
    public const ulong CreateInstantInvite = 1UL << 0;
    public const ulong KickMembers = 1UL << 1;
    public const ulong BanMembers = 1UL << 2;
    public const ulong Administrator = 1UL << 3;
    public const ulong ManageChannels = 1UL << 4;
    public const ulong ManageGuild = 1UL << 5;
    public const ulong AddReactions = 1UL << 6;
    public const ulong ViewAuditLog = 1UL << 7;
    public const ulong PrioritySpeaker = 1UL << 8;
    public const ulong Stream = 1UL << 9;
    public const ulong ViewChannel = 1UL << 10;
    public const ulong SendMessages = 1UL << 11;
    public const ulong SendTtsMessages = 1UL << 12;
    public const ulong ManageMessages = 1UL << 13;
    public const ulong EmbedLinks = 1UL << 14;
    public const ulong AttachFiles = 1UL << 15;
    public const ulong ReadMessageHistory = 1UL << 16;
    public const ulong MentionEveryone = 1UL << 17;
    public const ulong UseExternalEmojis = 1UL << 18;
    public const ulong ViewGuildInsights = 1UL << 19;
    public const ulong Connect = 1UL << 20;
    public const ulong Speak = 1UL << 21;
    public const ulong MuteMembers = 1UL << 22;
    public const ulong DeafenMembers = 1UL << 23;
    public const ulong MoveMembers = 1UL << 24;
    public const ulong UseVad = 1UL << 25;
    public const ulong ChangeNickname = 1UL << 26;
    public const ulong ManageNicknames = 1UL << 27;
    public const ulong ManageRoles = 1UL << 28;
    public const ulong ManageWebhooks = 1UL << 29;
    public const ulong ManageExpressions = 1UL << 30;
    public const ulong UseApplicationCommands = 1UL << 31;
    public const ulong RequestToSpeak = 1UL << 32;
    public const ulong ManageEvents = 1UL << 33;
    public const ulong ManageThreads = 1UL << 34;
    public const ulong CreatePublicThreads = 1UL << 35;
    public const ulong CreatePrivateThreads = 1UL << 36;
    public const ulong UseExternalStickers = 1UL << 37;
    public const ulong SendMessagesInThreads = 1UL << 38;
    public const ulong UseEmbeddedActivities = 1UL << 39;
    public const ulong ModerateMembers = 1UL << 40;
    public const ulong ViewCreatorMonetizationAnalytics = 1UL << 41;
    public const ulong UseSoundboard = 1UL << 42;
    public const ulong CreateExpressions = 1UL << 43;
    public const ulong CreateEvents = 1UL << 44;
    public const ulong UseExternalSounds = 1UL << 45;
    public const ulong SendVoiceMessages = 1UL << 46;
    [Obsolete("USE_CLYDE_AI is documented as deprecated.")]
    public const ulong UseClydeAi = 1UL << 47;
    public const ulong SetVoiceChannelStatus = 1UL << 48;
    public const ulong SendPolls = 1UL << 49;
    public const ulong UseExternalApps = 1UL << 50;
    public const ulong PinMessages = 1UL << 51;
    public const ulong BypassSlowmode = 1UL << 52;
    public const ulong ManageOfficialMessages = 1UL << 53;

    /// <summary>OR of every documented flag: bits 0..53.</summary>
    public const ulong All = (1UL << 54) - 1;

    /// <summary>
    /// The page's ^1^ footnote set: permissions that require MFA on a guild with
    /// guild-wide MFA enabled (KICK/BAN/ADMINISTRATOR/MANAGE_CHANNELS/MANAGE_GUILD/
    /// MANAGE_MESSAGES/MANAGE_ROLES/MANAGE_WEBHOOKS/MANAGE_EXPRESSIONS/MANAGE_THREADS/
    /// VIEW_CREATOR_MONETIZATION_ANALYTICS). MODERATE_MEMBERS carries ^2^, not ^1^.
    /// </summary>
    public const ulong MfaRequired = KickMembers | BanMembers | Administrator | ManageChannels | ManageGuild |
        ManageMessages | ManageRoles | ManageWebhooks | ManageExpressions | ManageThreads | ViewCreatorMonetizationAnalytics;

    /// <summary>"Permissions For Timed Out/Quarantined Members": timed-out members keep VIEW_CHANNEL and READ_MESSAGE_HISTORY.</summary>
    public const ulong TimedOutMask = ViewChannel | ReadMessageHistory;

    /// <summary>Quarantined members additionally keep CHANGE_NICKNAME.</summary>
    public const ulong QuarantinedMask = TimedOutMask | ChangeNickname;

    // Discord channel types referenced by the page's implicit-permission section.
    public const int GuildVoice = 2;
    public const int GuildStageVoice = 13;

    /// <summary>The documented table, in bit order (kept in sync with the constants above).</summary>
    public static readonly (int Bit, string Name)[] Flags =
    [
        (0, "CREATE_INSTANT_INVITE"), (1, "KICK_MEMBERS"), (2, "BAN_MEMBERS"), (3, "ADMINISTRATOR"),
        (4, "MANAGE_CHANNELS"), (5, "MANAGE_GUILD"), (6, "ADD_REACTIONS"), (7, "VIEW_AUDIT_LOG"),
        (8, "PRIORITY_SPEAKER"), (9, "STREAM"), (10, "VIEW_CHANNEL"), (11, "SEND_MESSAGES"),
        (12, "SEND_TTS_MESSAGES"), (13, "MANAGE_MESSAGES"), (14, "EMBED_LINKS"), (15, "ATTACH_FILES"),
        (16, "READ_MESSAGE_HISTORY"), (17, "MENTION_EVERYONE"), (18, "USE_EXTERNAL_EMOJIS"), (19, "VIEW_GUILD_INSIGHTS"),
        (20, "CONNECT"), (21, "SPEAK"), (22, "MUTE_MEMBERS"), (23, "DEAFEN_MEMBERS"),
        (24, "MOVE_MEMBERS"), (25, "USE_VAD"), (26, "CHANGE_NICKNAME"), (27, "MANAGE_NICKNAMES"),
        (28, "MANAGE_ROLES"), (29, "MANAGE_WEBHOOKS"), (30, "MANAGE_EXPRESSIONS"), (31, "USE_APPLICATION_COMMANDS"),
        (32, "REQUEST_TO_SPEAK"), (33, "MANAGE_EVENTS"), (34, "MANAGE_THREADS"), (35, "CREATE_PUBLIC_THREADS"),
        (36, "CREATE_PRIVATE_THREADS"), (37, "USE_EXTERNAL_STICKERS"), (38, "SEND_MESSAGES_IN_THREADS"), (39, "USE_EMBEDDED_ACTIVITIES"),
        (40, "MODERATE_MEMBERS"), (41, "VIEW_CREATOR_MONETIZATION_ANALYTICS"), (42, "USE_SOUNDBOARD"), (43, "CREATE_EXPRESSIONS"),
        (44, "CREATE_EVENTS"), (45, "USE_EXTERNAL_SOUNDS"), (46, "SEND_VOICE_MESSAGES"), (47, "USE_CLYDE_AI"),
        (48, "SET_VOICE_CHANNEL_STATUS"), (49, "SEND_POLLS"), (50, "USE_EXTERNAL_APPS"), (51, "PIN_MESSAGES"),
        (52, "BYPASS_SLOWMODE"), (53, "MANAGE_OFFICIAL_MESSAGES")
    ];

    /// <summary>A channel permission overwrite (type 0 = role, 1 = member).</summary>
    public readonly record struct Overwrite(long Id, int Type, ulong Allow, ulong Deny);

    /// <summary>
    /// compute_base_permissions: owner gets ALL, otherwise @everyone OR the member's roles,
    /// and ADMINISTRATOR expands to ALL.
    /// </summary>
    public static ulong Base(bool owner, ulong everyone, IEnumerable<ulong> rolePermissions)
    {
        if (owner) return All;
        ulong bits = everyone;
        foreach (ulong permission in rolePermissions) bits |= permission;
        return (bits & Administrator) != 0 ? All : bits;
    }

    /// <summary>
    /// compute_overwrites: ADMINISTRATOR bypasses overwrites; @everyone is applied first,
    /// then all of the member's role overwrites aggregated, then the member overwrite.
    /// Unlike the native server this keeps ADMINISTRATOR in an allow, exactly like the
    /// page's pseudocode (see PermissionsDocGaps for the native mask).
    /// </summary>
    public static ulong Overwrites(ulong baseBits, long guildId, long memberId,
        IReadOnlyCollection<long> memberRoleIds, IEnumerable<Overwrite> overwrites)
    {
        if ((baseBits & Administrator) != 0) return All;
        var list = overwrites as IReadOnlyList<Overwrite> ?? overwrites.ToList();
        ulong bits = baseBits;
        foreach (var overwrite in list)
            if (overwrite.Type == 0 && overwrite.Id == guildId)
                bits = (bits & ~overwrite.Deny) | overwrite.Allow;
        ulong roleAllow = 0, roleDeny = 0;
        foreach (var overwrite in list)
            if (overwrite.Type == 0 && overwrite.Id != guildId && memberRoleIds.Contains(overwrite.Id))
            {
                roleAllow |= overwrite.Allow;
                roleDeny |= overwrite.Deny;
            }
        bits = (bits & ~roleDeny) | roleAllow;
        foreach (var overwrite in list)
            if (overwrite.Type == 1 && overwrite.Id == memberId)
                bits = (bits & ~overwrite.Deny) | overwrite.Allow;
        return bits;
    }

    /// <summary>
    /// Implicit permissions: a missing VIEW_CHANNEL denies everything, and in voice/stage
    /// channels a missing CONNECT denies the other permissions too.
    /// </summary>
    public static ulong Implicit(ulong bits, int channelType)
    {
        if ((bits & ViewChannel) == 0) return 0;
        if (channelType is GuildVoice or GuildStageVoice && (bits & Connect) == 0) return bits & ViewChannel;
        return bits;
    }

    /// <summary>
    /// "Permissions For Timed Out/Quarantined Members": owners and ADMINISTRATOR members are
    /// exempt; timed-out members keep VIEW_CHANNEL|READ_MESSAGE_HISTORY and quarantined
    /// members additionally keep CHANGE_NICKNAME.
    /// </summary>
    public static ulong Restrict(ulong bits, bool owner, bool administrator, bool timedOut, bool quarantined)
    {
        if (owner || administrator) return bits;
        if (timedOut) bits &= TimedOutMask;
        if (quarantined) bits &= QuarantinedMask;
        return bits;
    }

    /// <summary>The full documented pipeline: base -> overwrites -> implicit -> timeout/quarantine.</summary>
    public static ulong Compute(bool owner, ulong everyone, IEnumerable<ulong> rolePermissions,
        long guildId, long memberId, IReadOnlyCollection<long> memberRoleIds, IEnumerable<Overwrite> overwrites,
        int channelType, bool timedOut = false, bool quarantined = false)
    {
        ulong baseBits = Base(owner, everyone, rolePermissions);
        ulong bits = Implicit(Overwrites(baseBits, guildId, memberId, memberRoleIds, overwrites), channelType);
        return Restrict(bits, owner, (baseBits & Administrator) != 0, timedOut, quarantined);
    }

    /// <summary>Formats a bitfield the way API v8+ serializes permissions (a decimal string).</summary>
    public static string Serialize(ulong bits) => bits.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Native-server deviations from pages/topics/permissions.mdx. Each entry names the
/// server evidence; <see cref="PermissionsDoc"/> holds the documented value the server
/// does not use.
/// </summary>
public static class PermissionsDocGaps
{
    /// <param name="Id">Stable key for the deviation.</param>
    /// <param name="Summary">What differs.</param>
    /// <param name="Documented">The page's statement.</param>
    /// <param name="Server">Native evidence (file:line / contract).</param>
    /// <param name="Disposition">Why it is or is not changed by this file.</param>
    public sealed record Deviation(string Id, string Summary, string Documented, string Server, string Disposition);

    /// <summary>The audit. Constant-driven rows disappear when the native constant is corrected.</summary>
    public static IReadOnlyList<Deviation> Audit()
    {
        var deviations = new List<Deviation>();

        if (GuildPerm.All != PermissionsDoc.All)
            deviations.Add(new("all-mask",
                $"GuildPerm.All covers bits 0..52 only; MANAGE_OFFICIAL_MESSAGES (1 << 53) is missing from every administrator/owner grant ({GuildPerm.All}).",
                "Bit 53 is a documented permission and compute_base_permissions returns ALL for owners/administrators.",
                "Controllers/API/Guilds/ChannelAccess.cs:20 'All = (1UL << 53) - 1'; Controllers/Admin/AdminGuildResources.cs:435 'AllowedPermissions = (1UL << 53) - 1'; pinned by Test/Spacebar.Server/contracts/app_channels_contract.py:183 and admin_surface_contract.py:575.",
                "Not edited: shared files are owned by concurrent work and the contracts pin bits 0..52 (discord-oss ALL_PERMISSIONS also stops at 52). Corrected value: PermissionsDoc.All."));

        ulong missingMfa = PermissionsDoc.MfaRequired & ~GuildPerm.Elevated;
        ulong extraMfa = GuildPerm.Elevated & ~PermissionsDoc.MfaRequired;
        if (missingMfa != 0 || extraMfa != 0)
            deviations.Add(new("mfa-set",
                $"MFA-required set differs: missing {Describe(missingMfa)}, extra {Describe(extraMfa)}.",
                "The ^1^ footnote marks KICK/BAN/ADMINISTRATOR/MANAGE_CHANNELS/MANAGE_GUILD/MANAGE_MESSAGES/MANAGE_ROLES/MANAGE_WEBHOOKS/MANAGE_EXPRESSIONS/MANAGE_THREADS/VIEW_CREATOR_MONETIZATION_ANALYTICS; MODERATE_MEMBERS is ^2^ (timeout), not MFA.",
                "Controllers/API/Guilds/ChannelAccess.cs:22 'Elevated'; Controllers/API/Guilds/GuildStore.cs:195-197 GuildMfa.RequireAsync; Missing/GuildsMissing.cs:311-312 requires MFA for MODERATE_MEMBERS.",
                "Not edited (shared constant). Corrected set: PermissionsDoc.MfaRequired."));

        if (PermissionsDocProbe.NativeMoveMembers != PermissionsDoc.MoveMembers)
            deviations.Add(new("move-members-bit",
                "MOVE_MEMBERS is declared as 1 << 25 (USE_VAD) instead of 1 << 24.",
                "MOVE_MEMBERS = 0x0000000001000000 (1 << 24).",
                "Controllers/API/Guilds/GuildClientRemainder.cs:21 'MoveMembers = 1UL << 25' (currently unused beyond the declaration, so no runtime effect yet).",
                "Not edited (shared file). Corrected value: PermissionsDoc.MoveMembers."));

        deviations.Add(new("timeout-admin-exemption",
            "The timeout/quarantine restriction also applies to ADMINISTRATOR members (only the owner is exempt).",
            "Timed out members lose all permissions except VIEW_CHANNEL and READ_MESSAGE_HISTORY; owners and users with ADMINISTRATOR are exempt.",
            "Controllers/API/Guilds/ChannelAccess.cs:137-139 sets Restriction = VIEW_CHANNEL|READ_MESSAGE_HISTORY for every non-owner; line 29 'Bits => Base & Restriction'.",
            "Not edited (shared file). Corrected helper: PermissionsDoc.Restrict."));

        deviations.Add(new("admin-flag-names",
            "The admin role-permission table names bits 30, 43 and 47..53 with non-Discord names (and claims 54 bits while allowing only 53).",
            "Documented names: MANAGE_EXPRESSIONS(30), CREATE_EXPRESSIONS(43), USE_CLYDE_AI(47, deprecated), SET_VOICE_CHANNEL_STATUS(48), SEND_POLLS(49), USE_EXTERNAL_APPS(50), PIN_MESSAGES(51), BYPASS_SLOWMODE(52), MANAGE_OFFICIAL_MESSAGES(53).",
            "Controllers/Admin/AdminGuildResources.cs:417-431 (MANAGE_GUILD_EXPRESSIONS, CREATE_GUILD_EXPRESSIONS, SEND_POLLS at 47, USE_EXTERNAL_APPS at 48, PIN_MESSAGES at 49, BYPASS_SLOWMODE at 50, SUMMON_FIRST_YEEKS at 51, SEND_BIRTHDAY at 52, VIEW_MONETIZATION_ANALYTICS at 53).",
            "Not edited (private table, cosmetic admin response). Corrected table: PermissionsDoc.Flags."));

        deviations.Add(new("overwrite-admin-allow",
            "A channel overwrite allow is masked with ~ADMINISTRATOR, so an overwrite can never grant ADMINISTRATOR.",
            "compute_overwrites applies 'permissions |= overwrite.allow' without masking; discord-oss's Permissions constructor would expand an allowed ADMINISTRATOR bit to ALL.",
            "Controllers/API/Guilds/ChannelAccess.cs:244 '(bucket.allow & ~GuildPerm.Admin)'; pinned by app_channels_contract.py:146-148.",
            "Not edited (shared file, contract-pinned). PermissionsDoc.Overwrites follows the page; keeping ADMINISTRATOR guild-level is defensible."));

        deviations.Add(new("connect-implicit",
            "The generic permission gate requires VIEW_CHANNEL for every check but does not apply the CONNECT implicit denial for voice/stage channels.",
            "For voice and stage channels, denying CONNECT also implicitly denies other permissions such as MANAGE_CHANNELS.",
            "Controllers/API/Guilds/ChannelAccess.cs:88,95 'required = permission | GuildPerm.View'; CONNECT is checked ad hoc in GuildSpecRoutes.cs:135,154-157 and Media/StageVoice.cs:56-57.",
            "Not edited. Documented by PermissionsDoc.Implicit."));

        deviations.Add(new("lurker-stage",
            "A discoverable-guild lurker only ever gets VIEW_CHANNEL|READ_MESSAGE_HISTORY; the stage-channel extras are not granted.",
            "While lurking a discoverable guild with an active public stage instance, non-members also inherit CONNECT, REQUEST_TO_SPEAK, SPEAK and USE_VAD in the stage channel.",
            "Controllers/API/Guilds/ChannelAccess.cs:175 'new GuildAuthority(..., GuildPerm.View | GuildPerm.History)'.",
            "Not edited (shared file); stage instance state is not consulted by the permission probe."));

        return deviations;
    }

    private static string Describe(ulong bits) =>
        bits == 0 ? "none" : string.Join("|", PermissionsDoc.Flags.Where(f => (bits & (1UL << f.Bit)) != 0).Select(f => f.Name));
}

/// <summary>
/// Read-only probe of native constants that are private to their own class. Each value
/// restates the declaration it points at; the audit row disappears once they agree.
/// </summary>
public static class PermissionsDocProbe
{
    // GuildClientRemainder.cs:21 (private const).
    public const ulong NativeMoveMembers = 1UL << 25;
}
