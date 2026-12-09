// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss src/util/util/SpamDetector.ts (e9d908f3).
// Times are Unix epoch milliseconds, exactly like the upstream Date.now() arithmetic.
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Spacebar.Server;

/// <summary>
/// Stateful instance-wide spam detector. One shared instance serves the message path, the same
/// way discord-oss exports the singleton from spamGuard.ts.
/// </summary>
public sealed class SpamDetector
{
    public const string RuleEveryoneSpam = "everyone_spam";
    public const string RuleMentionSpam = "mention_spam";
    public const string RuleFlood = "flood";
    public const string RuleDuplicate = "duplicate";
    public const string RuleLinkSpam = "link_spam";
    public const string RuleNewAccountBurst = "new_account_burst";
    public const string RuleDuplicateAttachment = "duplicate_attachment";
    public const string RuleDmSpam = "dm_spam";
    public const string RuleScamLink = "scam_link";

    public static readonly string[] SpamRules =
    [
        RuleEveryoneSpam, RuleMentionSpam, RuleFlood, RuleDuplicate, RuleLinkSpam,
        RuleNewAccountBurst, RuleDuplicateAttachment, RuleDmSpam, RuleScamLink,
    ];

    public static readonly string[] SpamActionOrder = ["log", "delete", "timeout", "hold", "suspend", "disable"];

    public const string ContactDm = "dm";
    public const string ContactFriend = "friend";

    private const long Day = 24 * 60 * 60 * 1000;
    private const int MaxUserEntries = 500;
    private const int MaxContentEntries = 1000;
    private const long SweepEvery = 60_000;
    private const long Hour = 60 * 60 * 1000;

    private readonly Dictionary<string, List<UserEntry>> _users = new();
    private readonly Dictionary<string, List<ContentEntry>> _contents = new();
    private readonly Dictionary<string, List<ContactEntry>> _contacts = new();
    private readonly Dictionary<string, long> _cooldowns = new();
    private long _lastSweep;

    /// <summary>Process-wide detector, mirroring the exported spamDetector singleton.</summary>
    public static SpamDetector Shared { get; } = new();

    public static string StrongerSpamAction(string a, string b) =>
        Array.IndexOf(SpamActionOrder, a) >= Array.IndexOf(SpamActionOrder, b) ? a : b;

    public static string EscalateSpamAction(string action)
    {
        if (action is "disable" or "suspend") return action;
        if (action is "timeout" or "hold") return "suspend";
        var index = Array.IndexOf(SpamActionOrder, action);
        return SpamActionOrder[Math.Min(index + 1, SpamActionOrder.Length - 1)];
    }

    // ------------------------------------------------------------------
    // Content helpers (upstream countSpamMentions / hasEveryoneMention / ...)
    // ------------------------------------------------------------------

    private static readonly Regex Link = new(@"https?://(?:[^\s/@<>]+@)?([^\s/:?#<>]+)[^\s<>]*", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Invite = new(@"(?:discord(?:app)?\.com/invite|discord\.gg|/invite)/[\w-]{2,}", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Everyone = new(@"(?<![\p{L}\p{N}_.+-])@(?:everyone|here)(?![\p{L}\p{N}_])", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Code = new(@"\`\`\`[\s\S]*?\`\`\`|\`[^\`\n]*\`", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Mention = new(@"<@(?:!|&)?(\d+)>", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string WithoutCode(string content) => Code.Replace(content, " ");

    public static int CountSpamMentions(string content) =>
        Mention.Matches(WithoutCode(content)).Select(m => m.Value.Replace("!", "")).Distinct().Count();

    public static bool HasEveryoneMention(string content) => Everyone.IsMatch(WithoutCode(content));

    public static bool HasInviteLink(string content) => Invite.IsMatch(content);

    public static int CountLinks(string content) => Link.Matches(content).Count;

    public static string LinkHost(string host) => host.ToLowerInvariant().Replace("www.", "").TrimEnd('.');

    public static string WithoutIgnoredLinks(string content, IReadOnlyList<string>? ignored = null)
    {
        if (ignored == null || ignored.Count == 0) return content;
        var hosts = ignored.Select(LinkHost).ToList();
        return Link.Replace(content, match =>
        {
            var host = match.Groups[1].Value;
            var name = LinkHost(host);
            return !Invite.IsMatch(match.Value) && hosts.Any(entry => name == entry || name.EndsWith("." + entry, StringComparison.Ordinal))
                ? " " : match.Value;
        });
    }

    // Upstream spamFingerprint().
    private static readonly Regex FormatChars = new(@"\p{Cf}+", RegexOptions.Compiled);
    private static readonly Regex Emoji = new(@"<a?:(\w+):\d+>", RegexOptions.Compiled);
    private static readonly Regex MentionToken = new(@"<(?:@[!&]?|#)\d+>", RegexOptions.Compiled);
    private static readonly Regex EveryoneToken = new(@"@(?:everyone|here)", RegexOptions.Compiled);
    private static readonly Regex Numbers = new(@"\p{N}+", RegexOptions.Compiled);
    private static readonly Regex NonLetters = new(@"[^\p{L}.]+", RegexOptions.Compiled);
    private static readonly Regex SurroundingDots = new(@"\.(?=\s|$)", RegexOptions.Compiled);
    private static readonly Regex LeadingDots = new(@"(^|\s)\.", RegexOptions.Compiled);
    private static readonly Regex SpacedLetters = new(@"(?<![\p{L}.])\p{L}(?: \p{L}){2,}(?![\p{L}.])", RegexOptions.Compiled);
    private static readonly Regex RepeatedChars = new(@"(.)\1{2,}", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex HasLetter = new(@"\p{L}", RegexOptions.Compiled);

    public static (string Exact, string Loose) SpamFingerprint(string? content)
    {
        var source = (content ?? "").Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var bareSource = EmojiOrMentionReplace(Link.Replace(source, " "));
        var bare = !HasLetter.IsMatch(bareSource);
        var text = FormatChars.Replace(source, "");
        text = Emoji.Replace(text, " $1 ");
        text = MentionToken.Replace(text, " ");
        text = EveryoneToken.Replace(text, " ");
        text = Link.Replace(text, match =>
        {
            var host = match.Groups[1].Value;
            var suffix = bare ? match.Value[(match.Value.IndexOf(host, StringComparison.Ordinal) + host.Length)..].Split('#')[0] : "";
            return $" {LinkHost(host)}{suffix} ";
        });
        text = Numbers.Replace(text, " ");
        text = NonLetters.Replace(text, " ");
        text = SurroundingDots.Replace(text, " ");
        text = LeadingDots.Replace(text, "$1 ");
        text = SpacedLetters.Replace(text, letters => letters.Value.Replace(" ", ""));
        text = RepeatedChars.Replace(text, "$1$1");
        text = Whitespace.Replace(text, " ").Trim();
        var words = text.Split(' ').Where(word => word.Length >= 3).Distinct().OrderBy(word => word, StringComparer.Ordinal).ToList();
        return (text, words.Count >= 3 ? string.Join(" ", words) : "");
    }

    private static string EmojiOrMentionReplace(string value)
    {
        value = Emoji.Replace(value, " ");
        value = MentionToken.Replace(value, " ");
        return EveryoneToken.Replace(value, " ");
    }

    private static bool LooksCoordinated((List<string> Users, List<SpamMessageRef> Messages) group, bool plain) =>
        !plain || group.Messages.Select(m => m.ChannelId).Distinct().Count() > 1 || group.Messages.Count > group.Users.Count;

    // ------------------------------------------------------------------
    // Public state API
    // ------------------------------------------------------------------

    private readonly object _gate = new();

    public void Reset()
    {
        lock (_gate)
        {
            _users.Clear(); _contents.Clear(); _contacts.Clear(); _cooldowns.Clear();
        }
    }

    public (int Users, int Contents, int Contacts, int Cooldowns) Size
    {
        get
        {
            lock (_gate) return (_users.Count, _contents.Count, _contacts.Count, _cooldowns.Count);
        }
    }

    public bool HasContact(string userId, string kind, string targetId)
    {
        lock (_gate)
            return (_contacts.TryGetValue(userId, out var list) ? list : []).Any(entry => entry.Kind == kind && entry.TargetId == targetId);
    }

    public int RecentContacts(string userId, string kind, long windowMs, long now)
    {
        lock (_gate)
            return (_contacts.TryGetValue(userId, out var list) ? list : [])
                .Where(entry => entry.Kind == kind && entry.At >= now - windowMs)
                .Select(entry => entry.TargetId).Distinct().Count();
    }

    public List<SpamHit> Contact(ContactInput input, SpamSettings config)
    {
        lock (_gate)
        {
            var now = input.At;
            Sweep(now, config);
            var dms = config.Dms;
            var entries = (_contacts.TryGetValue(input.UserId, out var existing) ? existing : [])
                .Where(entry => entry.At >= now - Math.Max((long)dms.WindowSeconds * 1000, Hour)).ToList();
            if (!entries.Any(entry => entry.Kind == input.Kind && entry.TargetId == input.TargetId))
                entries.Add(new ContactEntry { At = now, TargetId = input.TargetId, Kind = input.Kind });
            if (entries.Count > MaxUserEntries) entries.RemoveRange(0, entries.Count - MaxUserEntries);
            _contacts[input.UserId] = entries;
            var age = now - input.AccountCreatedAt;
            if (!dms.Enabled || (dms.ExemptAccountAgeDays > 0 && age >= (long)dms.ExemptAccountAgeDays * Day)) return [];
            var limit = input.Kind == ContactDm ? dms.OpenLimit : dms.FriendRequestLimit;
            var targets = RecentContactsUnlocked(input.UserId, input.Kind, (long)dms.WindowSeconds * 1000, now);
            if (limit <= 0 || targets < limit) return [];
            var detail = input.Kind == ContactDm
                ? new Dictionary<string, long> { ["dm_opens"] = targets }
                : new Dictionary<string, long> { ["friend_requests"] = targets };
            return [Hit(RuleDmSpam, dms.Action, [input.UserId], [], detail, now, dms.WindowSeconds)];
        }
    }

    public int RecentSameContent(string userId, string? guildId, string content, long windowMs, long now, string? except = null)
    {
        var (exact, _) = SpamFingerprint(content);
        if (exact.Length == 0) return 0;
        lock (_gate)
            return (_users.TryGetValue(userId, out var list) ? list : [])
                .Count(entry => entry.Id != except && !entry.Edit && entry.At >= now - windowMs &&
                    (entry.GuildId ?? null) == (guildId ?? null) && entry.Exact == exact);
    }

    public void Forget(string userId)
    {
        lock (_gate) _users.Remove(userId);
    }

    /// <summary>
    /// Records one message in the per-user history without running any rule. The guild automod
    /// trigger 3 (spam) uses this before asking <see cref="RecentSameContent"/> how many copies
    /// the author already sent, mirroring how upstream spamGuard fills the detector first.
    /// </summary>
    public void Record(SpamInput input, SpamSettings config)
    {
        lock (_gate)
        {
            var now = input.At;
            Sweep(now, config);
            var content = WithoutIgnoredLinks(input.Content ?? "", input.IgnoredLinkHosts);
            var (exact, loose) = SpamFingerprint(content);
            var entry = new UserEntry
            {
                Id = input.Id, UserId = input.UserId, ChannelId = input.ChannelId, GuildId = input.GuildId,
                At = now, Edit = input.Edit,
                Everyone = !input.Dm && HasEveryoneMention(content) ? (input.CanMentionEveryone ? 2 : 1) : 0,
                Mentions = CountSpamMentions(content),
                Link = CountLinks(content) > 0,
                Invite = HasInviteLink(content),
                Exact = exact, Loose = loose, Substantial = CountLinks(content) > 0 || exact.Length > 0,
                Dm = input.Dm, KnownRecipient = input.KnownRecipient,
                Attachments = (input.Attachments ?? []).Distinct().ToList(),
            };
            var entries = (_users.TryGetValue(input.UserId, out var previous) ? previous : [])
                .Where(item => item.At >= now - Horizon(config)).ToList();
            entries.Add(entry);
            if (entries.Count > MaxUserEntries) entries.RemoveRange(0, entries.Count - MaxUserEntries);
            _users[input.UserId] = entries;
        }
    }

    public List<SpamHit> Inspect(SpamInput input, SpamSettings config)
    {
        lock (_gate)
        {
            var now = input.At;
            Sweep(now, config);
            var content = WithoutIgnoredLinks(input.Content ?? "", input.IgnoredLinkHosts);
            var age = now - input.AccountCreatedAt;
            bool Exempt(int days) => days > 0 && age >= (long)days * Day;
            var (exact, loose) = SpamFingerprint(content);
            var link = CountLinks(content) > 0;
            var entry = new UserEntry
            {
                Id = input.Id,
                UserId = input.UserId,
                ChannelId = input.ChannelId,
                GuildId = input.GuildId,
                At = now,
                Edit = input.Edit,
                Everyone = !input.Dm && HasEveryoneMention(content) ? (input.CanMentionEveryone ? 2 : 1) : 0,
                Mentions = CountSpamMentions(content),
                Link = link,
                Invite = HasInviteLink(content),
                Exact = exact,
                Loose = loose,
                Substantial = link || exact.Length > 0,
                Dm = input.Dm,
                KnownRecipient = input.KnownRecipient,
                Attachments = (input.Attachments ?? []).Distinct().ToList(),
            };

            var horizon = now - Horizon(config);
            var entries = (_users.TryGetValue(input.UserId, out var previous) ? previous : [])
                .Where(item => item.At >= horizon).ToList();
            entries.Add(entry);
            if (entries.Count > MaxUserEntries) entries.RemoveRange(0, entries.Count - MaxUserEntries);
            _users[input.UserId] = entries;

            List<UserEntry> Within(int seconds) => entries.Where(item => item.At >= now - (long)seconds * 1000).ToList();
            List<UserEntry> Posts(int seconds) => Within(seconds).Where(item => !item.Edit).ToList();
            var hits = new List<SpamHit>();
            List<SpamMessageRef> Own(IEnumerable<UserEntry> list) =>
                list.Select(item => new SpamMessageRef { Id = item.Id, UserId = item.UserId, ChannelId = item.ChannelId, GuildId = item.GuildId }).ToList();

            var everyone = config.Everyone;
            if (everyone.Enabled && entry.Everyone != 0 && !Exempt(everyone.ExemptAccountAgeDays))
            {
                if (entry.Everyone == 1)
                {
                    var attempts = Within(everyone.WindowSeconds).Where(item => item.Everyone == 1).ToList();
                    if (attempts.Count >= everyone.UnpermittedLimit)
                        hits.Add(Hit(RuleEveryoneSpam, everyone.Action, [input.UserId], Own(attempts),
                            new Dictionary<string, long> { ["attempts"] = attempts.Count, ["permitted"] = 0 }, now, everyone.WindowSeconds));
                }
                else if (!input.Moderator)
                {
                    var pings = Within(everyone.WindowSeconds).Where(item => item.Everyone == 2).ToList();
                    if (pings.Count >= everyone.PermittedLimit)
                        hits.Add(Hit(RuleEveryoneSpam, everyone.Action, [input.UserId], Own(pings),
                            new Dictionary<string, long> { ["attempts"] = pings.Count, ["permitted"] = 1 }, now, everyone.WindowSeconds));
                }
            }

            var mentions = config.Mentions;
            if (mentions.Enabled && entry.Mentions != 0 && !input.Moderator && !Exempt(mentions.ExemptAccountAgeDays))
            {
                var recent = Within(mentions.WindowSeconds).Where(item => item.Mentions != 0).ToList();
                var total = recent.Sum(item => item.Mentions);
                if (entry.Mentions >= mentions.MessageLimit)
                    hits.Add(Hit(RuleMentionSpam, mentions.Action, [input.UserId], Own([entry]),
                        new Dictionary<string, long> { ["mentions"] = entry.Mentions, ["window_mentions"] = total }, now, mentions.WindowSeconds));
                else if (total >= mentions.WindowLimit)
                    hits.Add(Hit(RuleMentionSpam, mentions.Action, [input.UserId], Own(recent),
                        new Dictionary<string, long> { ["mentions"] = entry.Mentions, ["window_mentions"] = total }, now, mentions.WindowSeconds));
            }

            if (entry.Edit) return Finish(hits);

            var flood = config.Flood;
            if (flood.Enabled && !Exempt(flood.ExemptAccountAgeDays))
            {
                var burstPosts = Posts(flood.WindowSeconds);
                var spread = entry.Dm ? [] : Posts(flood.ChannelWindowSeconds).Where(item => !item.Dm && item.GuildId == entry.GuildId).ToList();
                var channels = spread.Select(item => item.ChannelId).Distinct().Count();
                if (burstPosts.Count >= flood.MessageLimit)
                    hits.Add(Hit(RuleFlood, flood.Action, [input.UserId], Own(burstPosts),
                        new Dictionary<string, long> { ["messages"] = burstPosts.Count, ["channels"] = channels }, now, flood.WindowSeconds));
                else if (!input.Moderator && channels >= flood.ChannelLimit)
                    hits.Add(Hit(RuleFlood, flood.Action, [input.UserId], Own(spread),
                        new Dictionary<string, long> { ["messages"] = spread.Count, ["channels"] = channels }, now, flood.ChannelWindowSeconds));
            }

            var links = config.Links;
            if (links.Enabled && (entry.Link || entry.Invite) && !Exempt(links.ExemptAccountAgeDays))
            {
                var recent = Posts(links.WindowSeconds);
                var invites = recent.Where(item => item.Invite).ToList();
                var linked = recent.Where(item => item.Link || item.Invite).ToList();
                if (entry.Invite && invites.Count >= links.InviteLimit)
                    hits.Add(Hit(RuleLinkSpam, links.Action, [input.UserId], Own(invites),
                        new Dictionary<string, long> { ["invites"] = invites.Count, ["links"] = linked.Count }, now, links.WindowSeconds));
                else if (linked.Count >= links.LinkLimit)
                    hits.Add(Hit(RuleLinkSpam, links.Action, [input.UserId], Own(linked),
                        new Dictionary<string, long> { ["invites"] = invites.Count, ["links"] = linked.Count }, now, links.WindowSeconds));
            }

            var duplicates = config.Duplicates;
            var burstConfig = config.Burst;
            var keys = new List<string>();
            if (entry.Exact.Length != 0) keys.Add("e:" + entry.Exact);
            if (entry.Loose.Length != 0) keys.Add("w:" + entry.Loose);
            var contentWindow = (long)Math.Max(duplicates.WindowSeconds, burstConfig.WindowSeconds) * 1000;
            var groups = keys.Select(key =>
            {
                var list = (_contents.TryGetValue(key, out var stored) ? stored : [])
                    .Where(item => item.At >= now - contentWindow).ToList();
                list.Add(new ContentEntry
                {
                    Id = entry.Id, UserId = entry.UserId, ChannelId = entry.ChannelId, GuildId = entry.GuildId,
                    At = now, AccountCreatedAt = input.AccountCreatedAt,
                });
                if (list.Count > MaxContentEntries) list.RemoveRange(0, list.Count - MaxContentEntries);
                _contents[key] = list;
                return list;
            }).ToList();

            var plain = !entry.Link && !entry.Invite && entry.Mentions == 0 && entry.Everyone == 0;
            var burstHit = burstConfig.Enabled && (entry.Link || entry.Exact.Length >= burstConfig.MinLength)
                ? BurstOf(groups, now, burstConfig, plain) : null;
            if (burstHit is { } burst)
                hits.Add(Hit(RuleNewAccountBurst, burstConfig.Action, burst.Users, burst.Messages,
                    new Dictionary<string, long> { ["accounts"] = burst.Users.Count }, now, burstConfig.WindowSeconds));
            else if (duplicates.Enabled && (entry.Link || entry.Exact.Length >= duplicates.MinLength) && !Exempt(duplicates.ExemptAccountAgeDays))
            {
                var mine = Posts(duplicates.WindowSeconds)
                    .Where(item => item.Exact == entry.Exact || (entry.Loose.Length != 0 && item.Loose == entry.Loose)).ToList();
                var channels = mine.Select(item => item.ChannelId).Distinct().Count();
                var best = BestGroup(groups, now - (long)duplicates.WindowSeconds * 1000, item => !IsOlder(item, now, duplicates.ExemptAccountAgeDays));
                if (best.Users.Count >= duplicates.AccountLimit && LooksCoordinated(best, plain))
                    hits.Add(Hit(RuleDuplicate, duplicates.Action, best.Users, best.Messages,
                        new Dictionary<string, long> { ["accounts"] = best.Users.Count, ["channels"] = channels }, now, duplicates.WindowSeconds));
                else if (!input.Moderator && channels >= duplicates.ChannelLimit)
                    hits.Add(Hit(RuleDuplicate, duplicates.Action, [input.UserId], Own(mine),
                        new Dictionary<string, long> { ["accounts"] = 1, ["channels"] = channels }, now, duplicates.WindowSeconds));
            }

            var attachments = config.Attachments;
            if (attachments.Enabled && entry.Attachments.Count != 0)
            {
                var window = attachments.WindowSeconds;
                var mine = Posts(window);
                (string Hash, int Channels, List<UserEntry> List)? worst = null;
                foreach (var hash in entry.Attachments)
                {
                    var list = mine.Where(item => item.Attachments.Contains(hash)).ToList();
                    var channels = list.Select(item => item.ChannelId).Distinct().Count();
                    if (worst is null || channels > worst.Value.Channels) worst = (hash, channels, list);
                }
                var attachmentGroups = entry.Attachments.Select(hash =>
                {
                    var key = "h:" + hash;
                    var list = (_contents.TryGetValue(key, out var stored) ? stored : [])
                        .Where(item => item.At >= now - (long)window * 1000).ToList();
                    list.Add(new ContentEntry
                    {
                        Id = entry.Id, UserId = entry.UserId, ChannelId = entry.ChannelId, GuildId = entry.GuildId,
                        At = now, AccountCreatedAt = input.AccountCreatedAt,
                    });
                    if (list.Count > MaxContentEntries) list.RemoveRange(0, list.Count - MaxContentEntries);
                    _contents[key] = list;
                    return list;
                }).ToList();
                var best = BestGroup(attachmentGroups, now - (long)window * 1000, item => !IsOlder(item, now, attachments.ExemptAccountAgeDays));
                if (best.Users.Count >= attachments.AccountLimit && best.Users.Contains(input.UserId))
                    hits.Add(Hit(RuleDuplicateAttachment, attachments.Action, best.Users, best.Messages,
                        new Dictionary<string, long> { ["accounts"] = best.Users.Count, ["channels"] = worst?.Channels ?? 1 }, now, window));
                else if (worst is { } w && w.Channels >= attachments.ChannelLimit && !Exempt(attachments.ExemptAccountAgeDays))
                    hits.Add(Hit(RuleDuplicateAttachment, attachments.Action, [input.UserId], Own(w.List),
                        new Dictionary<string, long> { ["accounts"] = 1, ["channels"] = w.Channels }, now, window));
            }

            var dms = config.Dms;
            if (dms.Enabled && entry.Dm && !entry.KnownRecipient && entry.Exact.Length >= dms.MinLength && !Exempt(dms.ExemptAccountAgeDays))
            {
                var same = Posts(dms.WindowSeconds).Where(item => item.Dm && !item.KnownRecipient && item.Exact == entry.Exact).ToList();
                var recipients = same.Select(item => item.ChannelId).Distinct().Count();
                if (dms.SameContentLimit > 0 && recipients >= dms.SameContentLimit)
                    hits.Add(Hit(RuleDmSpam, dms.Action, [input.UserId], Own(same),
                        new Dictionary<string, long> { ["same_dms"] = recipients }, now, dms.WindowSeconds));
            }

            return Finish(hits);
        }
    }

    private (List<string> Users, List<SpamMessageRef> Messages)? BurstOf(List<List<ContentEntry>> groups, long now, SpamBurstSettings config, bool plain)
    {
        if (config.ExemptAccountAgeDays <= 0) return null;
        var best = BestGroup(groups, now - (long)config.WindowSeconds * 1000, item => !IsOlder(item, now, config.ExemptAccountAgeDays));
        return best.Users.Count >= config.AccountLimit && LooksCoordinated(best, plain) ? best : null;
    }

    private static bool IsOlder(ContentEntry item, long now, int days) =>
        days > 0 && now - item.AccountCreatedAt >= (long)days * Day;

    private static (List<string> Users, List<SpamMessageRef> Messages) BestGroup(
        List<List<ContentEntry>> groups, long since, Func<ContentEntry, bool> counts)
    {
        var best = (Users: new List<string>(), Messages: new List<SpamMessageRef>());
        foreach (var group in groups)
        {
            var list = group.Where(item => item.At >= since && counts(item)).ToList();
            var users = list.Select(item => item.UserId).Distinct().ToList();
            if (users.Count > best.Users.Count)
                best = (users, list.Select(item => new SpamMessageRef
                {
                    Id = item.Id, UserId = item.UserId, ChannelId = item.ChannelId, GuildId = item.GuildId,
                }).ToList());
        }
        return best;
    }

    private SpamHit Hit(string rule, string action, List<string> users, List<SpamMessageRef> messages,
        Dictionary<string, long> detail, long now, int windowSeconds)
    {
        var fresh = users.Where(user => !(_cooldowns.TryGetValue(rule + ":" + user, out var until) && until > now)).ToList();
        foreach (var user in fresh) _cooldowns[rule + ":" + user] = now + (long)windowSeconds * 1000;
        var acted = fresh.Count != 0 ? fresh : users;
        return new SpamHit
        {
            Rule = rule,
            Action = action,
            Users = acted,
            Messages = messages.Where(message => acted.Contains(message.UserId)).ToList(),
            Repeat = fresh.Count == 0,
            Detail = detail,
        };
    }

    private static List<SpamHit> Finish(List<SpamHit> hits)
    {
        hits.Sort((a, b) => Array.IndexOf(SpamActionOrder, b.Action) - Array.IndexOf(SpamActionOrder, a.Action));
        return hits;
    }

    private static long Horizon(SpamSettings config) =>
        Math.Max(1, new[]
        {
            config.Everyone.WindowSeconds, config.Mentions.WindowSeconds, config.Flood.WindowSeconds,
            config.Flood.ChannelWindowSeconds, config.Duplicates.WindowSeconds, config.Links.WindowSeconds,
            config.Burst.WindowSeconds, config.Attachments.WindowSeconds, config.Dms.WindowSeconds,
        }.Max()) * 1000;

    private void Sweep(long now, SpamSettings config)
    {
        if (now - _lastSweep < SweepEvery) return;
        _lastSweep = now;
        var horizon = now - Horizon(config);
        foreach (var key in _users.Where(pair => pair.Value.Count == 0 || pair.Value[^1].At < horizon).Select(pair => pair.Key).ToList())
            _users.Remove(key);
        foreach (var key in _contents.Where(pair => pair.Value.Count == 0 || pair.Value[^1].At < horizon).Select(pair => pair.Key).ToList())
            _contents.Remove(key);
        var contactHorizon = now - Math.Max((long)config.Dms.WindowSeconds * 1000, Hour);
        foreach (var key in _contacts.Where(pair => pair.Value.Count == 0 || pair.Value[^1].At < contactHorizon).Select(pair => pair.Key).ToList())
            _contacts.Remove(key);
        foreach (var key in _cooldowns.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToList())
            _cooldowns.Remove(key);
    }

    private int RecentContactsUnlocked(string userId, string kind, long windowMs, long now) =>
        (_contacts.TryGetValue(userId, out var list) ? list : [])
            .Where(entry => entry.Kind == kind && entry.At >= now - windowMs)
            .Select(entry => entry.TargetId).Distinct().Count();

    // ------------------------------------------------------------------
    // Records
    // ------------------------------------------------------------------

    private sealed class UserEntry
    {
        public string Id = "", UserId = "", ChannelId = "";
        public string? GuildId;
        public long At;
        public bool Edit;
        public int Everyone;
        public int Mentions;
        public bool Link;
        public bool Invite;
        public string Exact = "", Loose = "";
        public bool Substantial;
        public bool Dm;
        public bool KnownRecipient;
        public List<string> Attachments = [];
    }

    private sealed class ContactEntry
    {
        public long At;
        public string TargetId = "";
        public string Kind = "";
    }

    private sealed class ContentEntry
    {
        public string Id = "", UserId = "", ChannelId = "";
        public string? GuildId;
        public long At;
        public long AccountCreatedAt;
    }
}

public sealed class ContactInput
{
    public string UserId { get; set; } = "";
    public string TargetId { get; set; } = "";
    public string Kind { get; set; } = SpamDetector.ContactDm;
    public long AccountCreatedAt { get; set; }
    public long At { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public sealed class SpamInput
{
    public string Id { get; set; } = "";
    public string UserId { get; set; } = "";
    public string ChannelId { get; set; } = "";
    public string? GuildId { get; set; }
    public string? Content { get; set; }
    public long At { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long AccountCreatedAt { get; set; }
    public bool CanMentionEveryone { get; set; }
    public bool Moderator { get; set; }
    public bool Dm { get; set; }
    public bool Edit { get; set; }
    public List<string>? Attachments { get; set; }
    public List<string>? IgnoredLinkHosts { get; set; }
    public bool KnownRecipient { get; set; }
}

public sealed class SpamMessageRef
{
    public string Id { get; set; } = "";
    public string UserId { get; set; } = "";
    public string ChannelId { get; set; } = "";
    public string? GuildId { get; set; }
}

public sealed class SpamHit
{
    public string Rule { get; set; } = "";
    public string Action { get; set; } = "";
    public List<string> Users { get; set; } = [];
    public List<SpamMessageRef> Messages { get; set; } = [];
    public bool Repeat { get; set; }
    public Dictionary<string, long> Detail { get; set; } = [];
    public string? Term { get; set; }
    public string? WouldAction { get; set; }
}

// ======================================================================
// Configuration (mirrors AutomodConfiguration.spam, camelCase JSON names)
// ======================================================================

public sealed class SpamSettings
{
    [JsonPropertyName("everyone")] public SpamEveryoneSettings Everyone { get; set; } = new();
    [JsonPropertyName("mentions")] public SpamMentionSettings Mentions { get; set; } = new();
    [JsonPropertyName("flood")] public SpamFloodSettings Flood { get; set; } = new();
    [JsonPropertyName("duplicates")] public SpamDuplicateSettings Duplicates { get; set; } = new();
    [JsonPropertyName("links")] public SpamLinkSettings Links { get; set; } = new();
    [JsonPropertyName("burst")] public SpamBurstSettings Burst { get; set; } = new();
    [JsonPropertyName("attachments")] public SpamAttachmentSettings Attachments { get; set; } = new();
    [JsonPropertyName("dms")] public SpamDmSettings Dms { get; set; } = new();
    [JsonPropertyName("ignoreLinkDomains")] public List<string> IgnoreLinkDomains { get; set; } = ["tenor.com", "giphy.com", "klipy.com"];
    [JsonPropertyName("timeoutMinutes")] public int TimeoutMinutes { get; set; } = 60;
    [JsonPropertyName("suspendHours")] public int SuspendHours { get; set; } = 24;
    [JsonPropertyName("escalateAfterStrikes")] public int EscalateAfterStrikes { get; set; } = 3;
    [JsonPropertyName("strikeWindowHours")] public int StrikeWindowHours { get; set; } = 24;
}

public sealed class SpamEveryoneSettings
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("action")] public string Action { get; set; } = "timeout";
    [JsonPropertyName("windowSeconds")] public int WindowSeconds { get; set; } = 600;
    [JsonPropertyName("unpermittedLimit")] public int UnpermittedLimit { get; set; } = 2;
    [JsonPropertyName("permittedLimit")] public int PermittedLimit { get; set; } = 4;
    [JsonPropertyName("exemptAccountAgeDays")] public int ExemptAccountAgeDays { get; set; }
}

public sealed class SpamMentionSettings
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("action")] public string Action { get; set; } = "timeout";
    [JsonPropertyName("messageLimit")] public int MessageLimit { get; set; } = 10;
    [JsonPropertyName("windowLimit")] public int WindowLimit { get; set; } = 20;
    [JsonPropertyName("windowSeconds")] public int WindowSeconds { get; set; } = 60;
    [JsonPropertyName("exemptAccountAgeDays")] public int ExemptAccountAgeDays { get; set; }
}

public sealed class SpamFloodSettings
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("action")] public string Action { get; set; } = "timeout";
    [JsonPropertyName("messageLimit")] public int MessageLimit { get; set; } = 15;
    [JsonPropertyName("windowSeconds")] public int WindowSeconds { get; set; } = 10;
    [JsonPropertyName("channelLimit")] public int ChannelLimit { get; set; } = 5;
    [JsonPropertyName("channelWindowSeconds")] public int ChannelWindowSeconds { get; set; } = 30;
    [JsonPropertyName("exemptAccountAgeDays")] public int ExemptAccountAgeDays { get; set; }
}

public sealed class SpamDuplicateSettings
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("action")] public string Action { get; set; } = "delete";
    [JsonPropertyName("minLength")] public int MinLength { get; set; } = 30;
    [JsonPropertyName("windowSeconds")] public int WindowSeconds { get; set; } = 120;
    [JsonPropertyName("channelLimit")] public int ChannelLimit { get; set; } = 3;
    [JsonPropertyName("accountLimit")] public int AccountLimit { get; set; } = 5;
    [JsonPropertyName("exemptAccountAgeDays")] public int ExemptAccountAgeDays { get; set; }
}

public sealed class SpamLinkSettings
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("action")] public string Action { get; set; } = "delete";
    [JsonPropertyName("inviteLimit")] public int InviteLimit { get; set; } = 2;
    [JsonPropertyName("linkLimit")] public int LinkLimit { get; set; } = 4;
    [JsonPropertyName("windowSeconds")] public int WindowSeconds { get; set; } = 300;
    [JsonPropertyName("exemptAccountAgeDays")] public int ExemptAccountAgeDays { get; set; } = 7;
}

public sealed class SpamBurstSettings
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("action")] public string Action { get; set; } = "suspend";
    [JsonPropertyName("accountLimit")] public int AccountLimit { get; set; } = 4;
    [JsonPropertyName("minLength")] public int MinLength { get; set; } = 10;
    [JsonPropertyName("windowSeconds")] public int WindowSeconds { get; set; } = 300;
    [JsonPropertyName("exemptAccountAgeDays")] public int ExemptAccountAgeDays { get; set; } = 1;
}

public sealed class SpamAttachmentSettings
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("action")] public string Action { get; set; } = "delete";
    [JsonPropertyName("channelLimit")] public int ChannelLimit { get; set; } = 3;
    [JsonPropertyName("accountLimit")] public int AccountLimit { get; set; } = 3;
    [JsonPropertyName("minBytes")] public int MinBytes { get; set; } = 256;
    [JsonPropertyName("windowSeconds")] public int WindowSeconds { get; set; } = 600;
    [JsonPropertyName("exemptAccountAgeDays")] public int ExemptAccountAgeDays { get; set; } = 7;
}

public sealed class SpamDmSettings
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("action")] public string Action { get; set; } = "timeout";
    [JsonPropertyName("openLimit")] public int OpenLimit { get; set; } = 10;
    [JsonPropertyName("friendRequestLimit")] public int FriendRequestLimit { get; set; } = 10;
    [JsonPropertyName("sameContentLimit")] public int SameContentLimit { get; set; } = 4;
    [JsonPropertyName("minLength")] public int MinLength { get; set; } = 8;
    [JsonPropertyName("windowSeconds")] public int WindowSeconds { get; set; } = 600;
    [JsonPropertyName("exemptAccountAgeDays")] public int ExemptAccountAgeDays { get; set; }
    [JsonPropertyName("newAccountHours")] public int NewAccountHours { get; set; } = 72;
    [JsonPropertyName("newAccountDmsPerHour")] public int NewAccountDmsPerHour { get; set; } = 5;
}
