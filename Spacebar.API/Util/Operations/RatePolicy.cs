// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Spacebar.Server;

internal readonly record struct RateRule(int Count, TimeSpan Window, int? Bot, int? Get, int? Modify)
{
    // Upstream picks the bot budget first, then a method-specific one (src/api/middlewares/RateLimit.ts:198-201).
    internal int Limit(string method, bool bot) => method switch
    {
        _ when bot && Bot.HasValue => Bot.Value,
        "GET" or "OPTIONS" or "HEAD" when Get.HasValue => Get.Value,
        "POST" or "DELETE" or "PATCH" or "PUT" when Modify.HasValue => Modify.Value,
        _ => Count
    };

    // Upstream persists a limiter's window to SQL once it reaches one minute (PersistedWindow, RateLimit.ts:41).
    internal bool Persisted => Window >= TimeSpan.FromSeconds(60);
}

internal sealed class RatePolicy
{
    internal bool Enabled { get; }
    internal int Capacity { get; }
    private readonly Dictionary<RateScope, RateRule> rules = [];
    internal RateRule this[RateScope scope] => rules[scope];

    // Upstream moves a limiter's window into SQL once it reaches one minute (PersistedWindow,
    // src/api/middlewares/RateLimit.ts:41), and charges a registration only once it completed
    // successfully (success: true, RateLimit.ts:208). Everything else stays in memory.
    internal bool Persisted(RateScope scope) => scope switch
    {
        RateScope.UserProfile or RateScope.Expression or RateScope.Report or RateScope.Stream
            or RateScope.Connection or RateScope.DomainConnection or RateScope.InstanceInvite
            or RateScope.Login or RateScope.Phone or RateScope.Register or RateScope.Identify
            or RateScope.AgeAppealStatus or RateScope.AgeWallet or RateScope.GamesDetectable => true,
        _ => false
    };

    // A success-scoped limiter is checked on the way in and charged on a 2xx completion, so a
    // request that fails (or is abandoned) never spends the caller's registration budget.
    internal bool Deferred(RateScope scope) => scope == RateScope.Register;

    // The limiter id inside a stored window key. It is stable across processes because it comes
    // from the scope names, not from a request.
    internal static string Limiter(RateScope scope) => scope switch
    {
        RateScope.Ip => "ip", RateScope.Global => "global", RateScope.Error => "error",
        RateScope.Guild => "guild", RateScope.GuildCreate => "guildCreate", RateScope.Webhook => "webhook",
        RateScope.Channel => "channel", RateScope.User => "user", RateScope.UserProfile => "userProfile",
        RateScope.Invite => "invite", RateScope.Application => "application", RateScope.Expression => "expression",
        RateScope.Interaction => "interaction", RateScope.Oauth2 => "oauth2", RateScope.Report => "report",
        RateScope.ReadState => "readState", RateScope.Stream => "stream", RateScope.Connection => "connection",
        RateScope.DomainConnection => "domainConnection", RateScope.Attachment => "attachment",
        RateScope.InstanceInvite => "instanceInvite", RateScope.Login => "login", RateScope.Register => "register",
        RateScope.Identify => "identify",
        RateScope.Phone => "phone", RateScope.AgeAppealStatus => "age-appeal-status", RateScope.AgeWallet => "age-wallet",
        RateScope.GamesDetectable => "games/detectable/executables", RateScope.ErrorProxy => "error-reporting-proxy",
        RateScope.Ping => "ping", RateScope.Cap => "auth/cap",
        RateScope.Capacity => "capacity", _ => scope.ToString()
    };

    internal RatePolicy(IConfiguration config)
    {
        var rate = config.GetSection("Spacebar:Limits:Rate");
        Enabled = rate.GetValue("Enabled", true);
        Capacity = config.GetValue("Spacebar:Operations:MaxRateBuckets", 16384);
        if (Capacity is < 4 or > 1000000) throw new InvalidDataException("Spacebar:Operations:MaxRateBuckets must be 4–1000000.");
        Add(RateScope.Ip, "Ip", 500, 5);
        Add(RateScope.Global, "Global", 250, 5);
        Add(RateScope.Error, "Error", 10000, 600);
        Add(RateScope.Guild, "Routes:Guild", 5, 5, get: 50);
        Add(RateScope.GuildCreate, "Routes:GuildCreate", 10, 3600);
        Add(RateScope.Webhook, "Routes:Webhook", 10, 5);
        Add(RateScope.Channel, "Routes:Channel", 10, 5, get: 50);
        Add(RateScope.User, "Routes:User", 10, 10);
        Add(RateScope.UserProfile, "Routes:UserProfile", 5, 60);
        Add(RateScope.Invite, "Routes:Invite", 5, 10);
        Add(RateScope.Application, "Routes:Application", 10, 10, bot: 50);
        Add(RateScope.Expression, "Routes:Expression", 20, 60);
        Add(RateScope.Interaction, "Routes:Interaction", 10, 5);
        Add(RateScope.Oauth2, "Routes:Oauth2", 5, 10);
        Add(RateScope.Report, "Routes:Report", 5, 60);
        Add(RateScope.ReadState, "Routes:ReadState", 10, 10);
        Add(RateScope.Stream, "Routes:Stream", 10, 60);
        Add(RateScope.Connection, "Routes:Connection", 5, 60);
        Add(RateScope.DomainConnection, "Routes:DomainConnection", 10, 60);
        Add(RateScope.Attachment, "Routes:Attachment", 20, 10);
        Add(RateScope.InstanceInvite, "Routes:InstanceInvite", 10, 60, get: 60);
        Add(RateScope.Login, "Routes:Auth:Login", 5, 60);
        Add(RateScope.Register, "Routes:Auth:Register", 2, 43200);
        Add(RateScope.Phone, "Routes:Auth:Phone", 5, 600);
        // discord-oss gateway identify bucket: 12 requests / 60s, bot 60.
        Add(RateScope.Identify, "Identify", 12, 60, bot: 60);
        // discord-oss anonymousRouteLimits: the suspended age-verification endpoints are exempt
        // from the safety-hub write limiter and carry their own anonymous IP buckets instead.
        Add(RateScope.AgeAppealStatus, "Routes:AgeAppealStatus", 12, 60);
        Add(RateScope.AgeWallet, "Routes:AgeWallet", 12, 300);
        Add(RateScope.GamesDetectable, "Routes:GamesDetectable", 10, 60);
        // discord-oss anonymousRouteLimits: /error-reporting-proxy, onlyIp, 15 requests / 30s. Under a minute, so in memory.
        Add(RateScope.ErrorProxy, "Routes:ErrorProxy", 15, 30);
        // discord-oss anonymousRouteLimits: /- and /ping, onlyIp, 60 requests / 30s.
        Add(RateScope.Ping, "Routes:Ping", 60, 30);
        // discord-oss anonymousRouteLimits: /auth/cap, onlyIp, 60 requests / 30s.
        Add(RateScope.Cap, "Routes:Cap", 60, 30);

        void Add(RateScope scope, string name, int count, int seconds, int? bot = null, int? get = null, int? modify = null)
        {
            var section = rate.GetSection(name);
            int limit = section.GetValue("Count", count);
            int window = section.GetValue("Window", seconds);
            int? botValue = section.GetValue<int?>("Bot") ?? bot;
            int? getValue = section.GetValue<int?>("GET") ?? get;
            int? modifyValue = section.GetValue<int?>("MODIFY") ?? modify;
            if (limit < 1 || window is < 1 or > 31536000 || botValue is <= 0 || getValue is <= 0 || modifyValue is <= 0)
                throw new InvalidDataException($"Invalid count or window in {section.Path}.");
            rules.Add(scope, new(limit, TimeSpan.FromSeconds(window), botValue, getValue, modifyValue));
        }
    }
}