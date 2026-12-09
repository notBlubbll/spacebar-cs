// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss e9d908f3d373fe4b18621e6862300739814c600c
// src/api/util/handlers/Discovery.ts reindexDiscovery + src/util/util/DiscoverySearch.ts, and the
// "discovery-index" row in workers/api/src/jobs.ts: every ten minutes, 15s slice, 500 guilds per
// batch. Terms are (re)built for every locally discoverable guild and written to
// dbo.discovery_terms (Database/0035_background_sweeps.sql); unchanged term sets are skipped.
//
// Native adaptations: guild.discovery_metadata lives on dbo.guild_misc_profiles.discovery_metadata
// and secondary categories in guild_misc_profiles.discovery_category_ids (GuildMiscExtra.cs), so
// those two JSON documents feed the same document the upstream function reads from Guild.
// The native /discoverable-guilds search still scans dbo.guilds directly (Community/Discovery.cs:52,
// Guilds/GuildClientRemainder.cs:68); this worker populates the upstream index without changing that
// already-ported behaviour. One in-process gate stands in for the upstream job lease.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static class DiscoveryIndexWorkerRegistration
{
    public static IServiceCollection AddDiscoveryIndexWorker(this IServiceCollection services)
    {
        services.AddHostedService<DiscoveryIndexWorker>();
        return services;
    }

    internal static void Register(WebApplication app) => SweepHosting.Start<DiscoveryIndexWorker>(app);
}

public sealed class DiscoveryIndexWorker(
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    JobLease leases,
    ILogger<DiscoveryIndexWorker> logger) : BackgroundService
{
    private const int Batch = 500;
    private const int MaxTerms = 120;
    private const int MaxKeywords = 10;
    private const int MaxCategories = 5;
    private static readonly TimeSpan Slice = TimeSpan.FromSeconds(15);
    private int gate;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            do
            {
                try { await Sweep(stoppingToken); }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(error, "Discovery index refresh failed"); }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task Sweep(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref gate, 1) == 1) return;
        try
        {
            await using var lease = await leases.TryAcquireAsync("discovery-index", TimeSpan.FromMinutes(10), ct);
            if (lease is null) return;
            using var scope = scopes.CreateScope();
            var ef = scope.ServiceProvider.GetRequiredService<SpacebarDbContext>();
            bool showAll = await ShowAllGuilds(ef, ct);
            long after = 0;
            int changed = 0;
            var until = DateTime.UtcNow + Slice;
            while (!ct.IsCancellationRequested && DateTime.UtcNow < until)
            {
                var guilds = await ef.Guilds.AsNoTracking()
                    .Where(guild => guild.Id > after)
                    .OrderBy(guild => guild.Id)
                    .Take(Batch)
                    .Select(guild => new { guild.Id, guild.Name, guild.Description, guild.Features, guild.DiscoveryExcluded, guild.PrimaryCategoryId })
                    .ToListAsync(ct);
                if (guilds.Count == 0) break;
                long[] ids = guilds.Select(guild => guild.Id).ToArray();
                var profiles = await ef.GuildMiscProfiles.AsNoTracking()
                    .Where(profile => ids.Contains(profile.GuildId))
                    .Select(profile => new { profile.GuildId, profile.DiscoveryMetadata, profile.DiscoveryCategoryIds })
                    .ToDictionaryAsync(profile => profile.GuildId, ct);
                foreach (var guild in guilds)
                {
                    if (ct.IsCancellationRequested) return;
                    profiles.TryGetValue(guild.Id, out var profile);
                    changed += await Sync(ef, new GuildRow(
                        guild.Id, guild.Name, guild.Description, guild.Features, guild.DiscoveryExcluded,
                        guild.PrimaryCategoryId, profile?.DiscoveryMetadata ?? "{}", profile?.DiscoveryCategoryIds ?? "[]"), showAll, ct);
                }
                after = guilds[^1].Id;
                if (guilds.Count < Batch) break;
            }
            if (changed > 0) logger.LogInformation("Indexed {Count} servers for search", changed);
        }
        finally { Interlocked.Exchange(ref gate, 0); }
    }

    private static async Task<int> Sync(SpacebarDbContext ef, GuildRow guild, bool showAll, CancellationToken ct)
    {
        var terms = Terms(guild, showAll);
        var stored = (await ef.DiscoveryTerms.AsNoTracking()
            .Where(term => term.GuildId == guild.Id)
            .Select(term => new { term.Term, term.Weight })
            .ToListAsync(ct))
            .Select(term => (term.Term, term.Weight)).ToList();
        if (SameTerms(terms, stored)) return 0;
        await using var tx = await ef.Database.BeginTransactionAsync(ct);
        await ef.DiscoveryTerms.Where(term => term.GuildId == guild.Id).ExecuteDeleteAsync(ct);
        ef.DiscoveryTerms.AddRange(terms.Select(term => new DiscoveryTerm { GuildId = guild.Id, Term = term.Term, Weight = term.Weight }));
        await ef.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return 1;
    }

    private static bool SameTerms(List<(string Term, int Weight)> terms, List<(string Term, int Weight)> stored)
    {
        if (terms.Count != stored.Count) return false;
        var weights = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var term in stored) weights[term.Term] = term.Weight;
        return terms.All(term => weights.TryGetValue(term.Term, out int weight) && weight == term.Weight);
    }

    private async Task<bool> ShowAllGuilds(SpacebarDbContext ef, CancellationToken ct)
    {
        if (configuration.GetValue<bool?>("Spacebar:guild:discovery:showAllGuilds") is bool configured) return configured;
        string? value = await ef.ConfigEntries.AsNoTracking()
            .Where(entry => entry.Key == "guild_discovery_showAllGuilds")
            .Select(entry => entry.Value)
            .FirstOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(value)) return false;
        try
        {
            using var document = JsonDocument.Parse(value);
            return document.RootElement.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }
    }

    private static List<(string Term, int Weight)> Terms(GuildRow guild, bool showAll)
    {
        var features = ParseStringArray(guild.Features);
        if (guild.DiscoveryExcluded || (!showAll && !features.Contains("DISCOVERABLE", StringComparer.Ordinal))) return [];
        var terms = new Dictionary<string, int>(StringComparer.Ordinal);
        void Add(string term, int weight)
        {
            if (!terms.TryGetValue(term, out int previous) || previous < weight) terms[term] = weight;
        }
        string? exact = ExactTerm(guild.Name);
        if (exact != null) Add(exact, 4);
        foreach (string word in Words(guild.Name)) Add(word, 3);
        foreach (string keyword in Keywords(guild.Metadata).SelectMany(Words)) Add(keyword, 2);
        // discoveryTerms slices the description by UTF-16 code units (String.slice), not code points.
        string description = guild.Description ?? string.Empty;
        foreach (string word in Words(description.Length > 1000 ? description[..1000] : description)) Add(word, 1);
        var categories = CategoryIds(guild.PrimaryCategoryId, guild.CategoryIds)
            .Select(id => "#" + id.ToString(CultureInfo.InvariantCulture)).ToList();
        var ordered = terms.OrderByDescending(pair => pair.Value)
            .Take(Math.Max(0, MaxTerms - categories.Count))
            .Select(pair => (pair.Key, pair.Value)).ToList();
        ordered.AddRange(categories.Select(category => (category, 0)));
        return ordered;
    }

    private static string? ExactTerm(string name)
    {
        var words = Words(name).ToList();
        return words.Count == 0 ? null : "=" + Truncate(string.Join(' ', words), 96);
    }

    private static IEnumerable<string> Words(string? text)
    {
        if (string.IsNullOrEmpty(text)) yield break;
        var normalized = text.Normalize(NormalizationForm.FormKD);
        var builder = new StringBuilder(normalized.Length);
        foreach (var rune in normalized.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark) continue;
            if (Rune.IsLetterOrDigit(rune)) builder.Append(Rune.ToLowerInvariant(rune).ToString());
            else if (builder.Length > 0)
            {
                yield return Truncate(builder.ToString(), 32);
                builder.Clear();
            }
        }
        if (builder.Length > 0) yield return Truncate(builder.ToString(), 32);
    }

    private static List<string> Keywords(string metadata)
    {
        try
        {
            using var document = JsonDocument.Parse(metadata);
            if (!document.RootElement.TryGetProperty("keywords", out var array) || array.ValueKind != JsonValueKind.Array) return [];
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var keywords = new List<string>();
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) continue;
                string keyword = Truncate(Regex.Replace(item.GetString()!.Trim(), @"\s+", " "), 30);
                if (keyword.Length == 0 || !seen.Add(keyword)) continue;
                keywords.Add(keyword);
                if (keywords.Count == MaxKeywords) break;
            }
            return keywords;
        }
        catch (JsonException) { return []; }
    }

    private static List<int> CategoryIds(short? primary, string raw)
    {
        var ids = new List<int>();
        if (primary is short value) ids.Add(value);
        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return ids.Take(MaxCategories).ToList();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                int id;
                if (item.ValueKind == JsonValueKind.Number) { if (!item.TryGetInt32(out id)) continue; }
                else if (item.ValueKind == JsonValueKind.String) { if (!int.TryParse(item.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out id)) continue; }
                else continue;
                if (id is < 0 or > 32767 || ids.Contains(id)) continue;
                ids.Add(id);
                if (ids.Count == MaxCategories) break;
            }
        }
        catch (JsonException) { }
        return ids.Take(MaxCategories).ToList();
    }

    private static List<string> ParseStringArray(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return [];
            return document.RootElement.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!)
                .ToList();
        }
        catch (JsonException) { return []; }
    }

    private static string Truncate(string value, int max) =>
        string.Concat(value.EnumerateRunes().Take(max).Select(rune => rune.ToString()));

    private sealed record GuildRow(
        long Id, string Name, string? Description, string Features, bool DiscoveryExcluded,
        short? PrimaryCategoryId, string Metadata, string CategoryIds);
}
