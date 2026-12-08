// SPDX-License-Identifier: AGPL-3.0-or-later
// Source of truth for the discord-oss automod policy catalogue at e9d908f3.
// Guild-rule limits: src/api/util/utility/automod.ts TRIGGERS + validateAutomodRule.
// Keyword presets: the same file's PRESETS table (AutomodKeywordPresetType 1/2/3).
// Instance admin policies: src/api/routes/admin/automod/rules/index.ts RULE_DEFINITIONS
// and src/util/util/AutomodPolicy.ts POLICY_LOG_RULES.
// Guild create/update (Community/Automod.cs) reads the allow-list cap and the field-error
// code constants. AutomodEnforcer reads PresetKeywords. AdminAutomod reads the policy half.
namespace Spacebar.Server;

public static class AutomodPolicyCatalog
{
    public const int MaxTimeoutSeconds = 2419200;
    public const int MaxRuleNameLength = 100;
    public const int MaxCustomMessageLength = 150;
    public const int MaxExemptRoles = 20;
    public const int MaxExemptChannels = 50;
    public const int MaxKeywords = 1000;
    public const int MaxKeywordLength = 60;
    public const int MaxRegexPatterns = 10;
    public const int MaxRegexLength = 260;
    public const int MaxKeywordAllowList = 100;
    public const int MaxPresetAllowList = 1000;
    public const int MaxMentionTotal = 50;
    public const int DefaultMentionTotal = 20;
    public const int MaxKeywordRules = 6;
    public const int MaxExemptIds = 500;
    public const int MaxExemptAccountAgeDays = 3650;

    // Upstream validateAutomodRule throws FieldError 50035 whose leaves use these codes.
    // Native guild routes still return a flat { code: 50035, message } (CommunityEndpoints).
    public const string CodeInvalidTrigger = "AUTO_MODERATION_INVALID_TRIGGER_TYPE";
    public const string CodeInvalidEvent = "AUTO_MODERATION_INVALID_EVENT_TYPE";
    public const string CodeMaxRules = "AUTO_MODERATION_MAX_RULES_OF_TYPE_EXCEEDED";
    public const string CodeInvalidAction = "AUTO_MODERATION_INVALID_ACTION_TYPE";
    public const string CodeInvalidChannel = "AUTO_MODERATION_INVALID_CHANNEL";
    public const string CodeBadLength = "BASE_TYPE_BAD_LENGTH";
    public const string CodeMaxLength = "BASE_TYPE_MAX_LENGTH";
    public const string CodeMinLength = "BASE_TYPE_MIN_LENGTH";
    public const string CodeChoices = "BASE_TYPE_CHOICES";
    public const string CodeNumberMax = "NUMBER_TYPE_MAX";
    public const string CodeNotSnowflake = "NUMBER_TYPE_COERCE";
    public const string CodeRegex = "GENERIC_REGEX_ERROR";

    public const int EventMessageSend = 1;
    public const int EventGuildMember = 2;

    public const int TriggerKeyword = 1;
    public const int TriggerHarmfulLink = 2;
    public const int TriggerSpam = 3;
    public const int TriggerKeywordPreset = 4;
    public const int TriggerMentionSpam = 5;
    public const int TriggerUserProfile = 6;
    public const int TriggerGuildPolicy = 7;
    public const int TriggerApplication = 8;

    public const int ActionBlock = 1;
    public const int ActionAlert = 2;
    public const int ActionTimeout = 3;
    public const int ActionQuarantine = 4;

    public const int PresetProfanity = 1;
    public const int PresetSexualContent = 2;
    public const int PresetSlurs = 3;

    public static readonly string[] SpamActions = ["log", "delete", "timeout", "hold", "suspend", "disable"];

    public static readonly string[] SpamExemptions = ["staff", "bots", "verified", "users", "servers"];
    public static readonly string[] MessageExemptions = ["staff", "bots", "verified", "age", "users", "servers"];

    // Exact PRESETS lists from automod.ts. Wildcards are part of the value.
    public static readonly IReadOnlyDictionary<int, string[]> PresetKeywords = new Dictionary<int, string[]>
    {
        [PresetProfanity] =
        [
            "fuck*", "*fucker*", "*fucking*", "shit*", "bullshit", "bitch*", "cunt*", "asshole*", "bastard*",
            "dickhead*", "motherfuck*", "wanker*", "twat*", "piss off", "prick", "douche*", "jackass", "dumbass",
        ],
        [PresetSexualContent] =
        [
            "porn*", "nudes", "send nudes", "hentai", "blowjob*", "handjob*", "cumshot*", "dildo*", "onlyfans",
            "xxx", "milf*", "orgasm*", "masturbat*", "jerk off", "nsfw pics", "sex chat", "sexting", "camgirl*",
        ],
        [PresetSlurs] =
        [
            "nigger*", "nigga*", "faggot*", "fag", "fags", "retard", "retards", "tranny*", "kike*", "spic",
            "spics", "chink*", "gook*", "wetback*", "raghead*", "towelhead*", "coon", "coons", "dyke*",
        ],
    };

    public sealed record TriggerSpec(
        int Type, string Name, bool Defined, int? EventType, int? Max, int[] Actions,
        int? KeywordFilterCount, int? AllowListCount, bool MetadataRequired, bool ActionsOptional);

    public static readonly TriggerSpec[] Triggers =
    [
        new(TriggerKeyword, "keyword", true, EventMessageSend, MaxKeywordRules, [ActionBlock, ActionAlert, ActionTimeout], MaxKeywords, MaxKeywordAllowList, true, false),
        new(TriggerHarmfulLink, "harmful_link", false, null, null, [], null, null, false, false),
        new(TriggerSpam, "spam", true, EventMessageSend, 1, [ActionBlock, ActionAlert], null, null, false, false),
        new(TriggerKeywordPreset, "keyword_preset", true, EventMessageSend, 1, [ActionBlock, ActionAlert], null, MaxPresetAllowList, true, false),
        new(TriggerMentionSpam, "mention_spam", true, EventMessageSend, 1, [ActionBlock, ActionAlert, ActionTimeout], null, null, true, false),
        new(TriggerUserProfile, "user_profile", true, EventGuildMember, 1, [ActionQuarantine, ActionAlert], MaxKeywords, MaxKeywordAllowList, true, false),
        new(TriggerGuildPolicy, "guild_policy", false, null, null, [], null, null, false, false),
        new(TriggerApplication, "application", true, EventMessageSend, 1, [], null, null, true, true),
    ];

    public sealed record InstancePolicy(
        string Key, string[] LogRules, string Section, string[]? Actions, string[] Exemptions,
        string? EngineSection, bool HasHolder, bool HolderEnabled, string? DefaultAction,
        bool ExemptStaff, bool ExemptBots);

    public static readonly InstancePolicy[] Policies =
    [
        new("everyoneSpam", ["everyone_spam"], "automod-spam", SpamActions, SpamExemptions, "EveryoneSpam", false, true, null, true, true),
        new("mentionSpam", ["mention_spam"], "automod-spam", SpamActions, SpamExemptions, "MentionSpam", false, true, null, true, true),
        new("flood", ["flood"], "automod-spam", SpamActions, SpamExemptions, "Flood", false, true, null, true, true),
        new("duplicate", ["duplicate"], "automod-spam", SpamActions, SpamExemptions, "Duplicate", false, true, null, true, true),
        new("linkSpam", ["link_spam"], "automod-spam", SpamActions, SpamExemptions, "LinkSpam", false, true, null, true, true),
        new("newAccountBurst", ["new_account_burst"], "automod-spam", SpamActions, SpamExemptions, "NewAccountBurst", false, true, null, true, true),
        new("duplicateAttachment", ["duplicate_attachment"], "automod-spam", SpamActions, SpamExemptions, "DuplicateAttachment", false, true, null, true, true),
        new("dmSpam", ["dm_spam"], "automod-spam", SpamActions, SpamExemptions, "DmSpam", false, true, null, true, true),
        new("scamLink", ["scam_link"], "automod-scam", SpamActions, MessageExemptions, null, true, true, "delete", false, true),
        new("slurs", ["hard_r", "soft_a"], "automod-slurs", SpamActions, MessageExemptions, null, true, true, "suspend", false, false),
        new("wordLists", ["word"], "automod-lists", null, MessageExemptions, null, false, true, null, false, false),
        new("quarantine", ["quarantine"], "automod-quarantine", null, MessageExemptions, null, true, false, null, true, true),
        new("verificationLevel", ["verification_level"], "automod-servers", null, MessageExemptions, null, true, true, null, false, true),
        new("ipAccountLimit", ["ip_account_limit"], "automod-ip-caps", null, ["staff", "age", "users"], null, false, true, null, true, false),
        new("ipLimit", ["ip_limit"], "automod-registration", null, [], null, false, true, null, false, false),
        new("signupBot", ["signup_bot"], "automod-signup-scoring", null, [], null, true, true, null, false, false),
        new("explicitContent", ["explicit_content"], "automod-servers", null, MessageExemptions, null, true, true, null, false, false),
        new("joinRaid", ["join_raid"], "automod-raid-settings", null, MessageExemptions, null, false, true, null, true, false),
        new("mentionRaid", ["mention_raid"], "automod-raid-settings", null, ["users", "servers"], null, false, true, null, true, false),
        new("dmRaid", ["dm_raid"], "automod-raid-settings", null, MessageExemptions, null, false, true, null, true, false),
    ];

    public static InstancePolicy? Find(string? key) => Policies.FirstOrDefault(p => p.Key == key);

    public static object TriggerCatalog() => Triggers.Select(t => new
    {
        type = t.Type,
        name = t.Name,
        defined = t.Defined,
        event_type = t.EventType,
        max = t.Max,
        actions = t.Actions,
        actions_optional = t.ActionsOptional,
        metadata_required = t.MetadataRequired,
        keyword_filter_count = t.KeywordFilterCount,
        keyword_length = t.KeywordFilterCount is null ? (int?)null : MaxKeywordLength,
        regex_count = t.KeywordFilterCount is null ? (int?)null : MaxRegexPatterns,
        regex_length = t.KeywordFilterCount is null ? (int?)null : MaxRegexLength,
        allow_list_count = t.AllowListCount,
        allow_length = t.AllowListCount is null ? (int?)null : MaxKeywordLength,
        mention_min = t.Type == TriggerMentionSpam ? 1 : (int?)null,
        mention_max = t.Type == TriggerMentionSpam ? MaxMentionTotal : (int?)null,
        mention_default = t.Type == TriggerMentionSpam ? DefaultMentionTotal : (int?)null,
        presets = t.Type == TriggerKeywordPreset ? new[] { PresetProfanity, PresetSexualContent, PresetSlurs } : null,
        timeout_max = t.Actions.Contains(ActionTimeout) ? MaxTimeoutSeconds : (int?)null,
        custom_message_max = t.Actions.Contains(ActionBlock) ? MaxCustomMessageLength : (int?)null,
    });

    public static object ErrorCatalog() => new
    {
        invalid_trigger = CodeInvalidTrigger,
        invalid_event = CodeInvalidEvent,
        max_rules = CodeMaxRules,
        invalid_action = CodeInvalidAction,
        invalid_channel = CodeInvalidChannel,
        bad_length = CodeBadLength,
        max_length = CodeMaxLength,
        min_length = CodeMinLength,
        choices = CodeChoices,
        number_max = CodeNumberMax,
        not_snowflake = CodeNotSnowflake,
        regex = CodeRegex,
        form = 50035,
        exempt_roles = MaxExemptRoles,
        exempt_channels = MaxExemptChannels,
        exempt_ids = MaxExemptIds,
        name = MaxRuleNameLength,
    };

    public static Dictionary<string, string[]> PresetCatalog() =>
        PresetKeywords.ToDictionary(p => p.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), p => p.Value.ToArray());

    // Upstream admin exemption ids(): every entry must match /^\d{1,20}$/.
    public static bool Snowflake(string? text) =>
        text is { Length: > 0 and <= 20 } && text.All(static c => c is >= '0' and <= '9');
}
