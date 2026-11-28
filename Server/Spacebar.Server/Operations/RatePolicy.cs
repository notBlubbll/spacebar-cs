// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Spacebar.Server;

internal sealed record RateRule(int Count, TimeSpan Window, int? Bot, int? Get, int? Modify)
{
    internal int Limit(string method, bool bot) => method switch
    {
        "GET" or "OPTIONS" or "HEAD" when Get.HasValue => Get.Value,
        "POST" or "DELETE" or "PATCH" or "PUT" when Modify.HasValue => Modify.Value,
        _ when bot && Bot.HasValue => Bot.Value,
        _ => Count
    };
}

internal sealed class RatePolicy
{
    internal bool Enabled { get; }
    internal int Capacity { get; }
    private readonly Dictionary<RateScope, RateRule> rules = [];
    internal RateRule this[RateScope scope] => rules[scope];

    internal RatePolicy(IConfiguration config)
    {
        var rate = config.GetSection("Spacebar:Limits:Rate");
        Enabled = rate.GetValue("Enabled", false);
        Capacity = config.GetValue("Spacebar:Operations:MaxRateBuckets", 16384);
        if (Capacity is < 4 or > 1000000) throw new InvalidDataException("Spacebar:Operations:MaxRateBuckets must be 4–1000000.");
        Add(RateScope.Ip, "Ip", 500, 5);
        Add(RateScope.Global, "Global", 250, 5);
        Add(RateScope.Error, "Error", 10, 5);
        Add(RateScope.Guild, "Routes:Guild", 5, 5);
        Add(RateScope.Webhook, "Routes:Webhook", 10, 5);
        Add(RateScope.Channel, "Routes:Channel", 10, 5);
        Add(RateScope.Login, "Routes:Auth:Login", 5, 60);
        Add(RateScope.Register, "Routes:Auth:Register", 2, 43200);

        void Add(RateScope scope, string name, int count, int seconds)
        {
            var section = rate.GetSection(name);
            int limit = section.GetValue("Count", count);
            int window = section.GetValue("Window", seconds);
            int? bot = section.GetValue<int?>("Bot"), get = section.GetValue<int?>("GET"), modify = section.GetValue<int?>("MODIFY");
            if (limit < 1 || window is < 1 or > 31536000 || bot is <= 0 || get is <= 0 || modify is <= 0)
                throw new InvalidDataException($"Invalid count or window in {section.Path}.");
            rules.Add(scope, new(limit, TimeSpan.FromSeconds(window), bot, get, modify));
        }
    }
}
