// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss e9d908f3d373fe4b18621e6862300739814c600c
// src/api/util/handlers/ImageFiles.ts (sweepImageFiles and queueImageFileDeletes) and the
// "image-files" row in workers/api/src/jobs.ts: every minute, 10s slice, batches of 200, 30s grace.
// A queued path is removed from MediaStore only when no table or JSON document still references it;
// the queue row is always dropped on success and its created_at is bumped on failure. Unrecognized
// paths are kept (upstream referenced() returns null, not false).
//
// Native reference columns differ where the schema differs: guild-space banners live on
// dbo.guild_space_settings.custom_banner_hash (upstream guilds.profile/guild_space) and image-text
// widgets on guild_space_settings.widgets_json. JSON checks stay raw T-SQL (OPENJSON/JSON_VALUE is
// irreducible); plain column checks use EF DbSets.
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data;

namespace Spacebar.Server;

public static class ImageFilesSweepWorkerRegistration
{
    public static IServiceCollection AddImageFilesSweepWorker(this IServiceCollection services)
    {
        services.AddHostedService<ImageFilesSweepWorker>();
        return services;
    }

    internal static void Register(WebApplication app) => SweepHosting.Start<ImageFilesSweepWorker>(app);
}

public sealed class ImageFilesSweepWorker(
    IConfiguration configuration,
    JobLease leases,
    IHostEnvironment environment,
    IServiceScopeFactory scopes,
    ILogger<ImageFilesSweepWorker> logger) : BackgroundService
{
    private const int Batch = 200;
    private const int GraceSeconds = 30;
    private static readonly TimeSpan Slice = TimeSpan.FromSeconds(10);
    private static readonly Regex HashPattern = new("^[A-Za-z0-9_-]{1,128}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private int gate;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            do
            {
                try { await Sweep(stoppingToken); }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(error, "Image file sweep failed"); }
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
            await using var lease = await leases.TryAcquireAsync("image-files", TimeSpan.FromMinutes(1), ct);
            if (lease is null) return;
            // Upstream queues paths from update/delete triggers on every image column; ensure them
            // so the queue is fed by real changes instead of only by tests.
            using (var scope = scopes.CreateScope())
            {
                var ef = scope.ServiceProvider.GetRequiredService<SpacebarDbContext>();
                var connection = (SqlConnection)ef.Database.GetDbConnection();
                await ef.Database.OpenConnectionAsync(ct);
                await SweepProducers.EnsureImage(connection, logger, ct);
            }
            var store = new MediaStore(configuration, environment.ContentRootPath);
            var until = DateTime.UtcNow + Slice;
            while (!ct.IsCancellationRequested && DateTime.UtcNow < until)
            {
                if (await SweepBatch(store, until, ct) < Batch) return;
            }
        }
        finally { Interlocked.Exchange(ref gate, 0); }
    }

    private async Task<int> SweepBatch(MediaStore store, DateTime until, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var ef = scope.ServiceProvider.GetRequiredService<SpacebarDbContext>();
        var cutoff = DateTime.UtcNow.AddSeconds(-GraceSeconds);
        var queued = await ef.ImageFileDeletes.AsNoTracking()
            .Where(file => file.CreatedAt <= cutoff)
            .OrderBy(file => file.CreatedAt).ThenBy(file => file.Path)
            .Take(Batch)
            .Select(file => file.Path)
            .ToListAsync(ct);
        foreach (var path in queued)
        {
            if (ct.IsCancellationRequested || DateTime.UtcNow >= until) return 0;
            try
            {
                if (await Referenced(ef, path, ct) == false)
                    await store.DeleteAsync(path, ct);
                await ef.ImageFileDeletes.Where(file => file.Path == path).ExecuteDeleteAsync(ct);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(error, "Couldn't delete {Path}", path);
                try
                {
                    await ef.ImageFileDeletes.Where(file => file.Path == path)
                        .ExecuteUpdateAsync(set => set.SetProperty(file => file.CreatedAt, DateTime.UtcNow), ct);
                }
                catch (Exception nested) when (!ct.IsCancellationRequested) { logger.LogWarning(nested, "Couldn't reschedule {Path}", path); }
            }
        }
        return queued.Count;
    }

    // Mirrors ImageFiles.ts REFERENCES: null means "not one of ours", which the caller must not delete.
    private static async Task<bool?> Referenced(SpacebarDbContext ef, string path, CancellationToken ct)
    {
        string[] parts = path.Split('/');
        if (parts.Length == 3 && parts[0] == "avatars" && IsId(parts[1]) && IsHash(parts[2]))
        {
            long id = long.Parse(parts[1], CultureInfo.InvariantCulture);
            string hash = parts[2];
            if (await ef.Users.AnyAsync(user => user.Id == id && user.Avatar == hash, ct)) return true;
            if (await ef.Webhooks.AnyAsync(webhook => webhook.Id == id && webhook.Avatar == hash, ct)) return true;
            if (await ef.Messages.AnyAsync(message => message.AuthorId == id && message.Avatar == hash, ct)) return true;
            if (await JsonExists(ef, """
                SELECT TOP (1) 1 FROM dbo.users
                WHERE id=@id AND ISJSON(recent_avatars)=1
                  AND EXISTS (SELECT 1 FROM OPENJSON(recent_avatars) entry
                              WHERE JSON_VALUE(entry.value,'$.storage_hash')=@hash);
                """, ct, ("id", id), ("hash", hash))) return true;
            return await JsonExists(ef, """
                SELECT TOP (1) 1 FROM dbo.reports
                WHERE ISJSON(snapshot)=1
                  AND JSON_VALUE(snapshot,'$.author.id')=CONVERT(nvarchar(32),@id)
                  AND JSON_VALUE(snapshot,'$.author.avatar')=@hash;
                """, ct, ("id", id), ("hash", hash));
        }
        if (parts.Length == 3 && parts[0] == "banners" && IsId(parts[1]) && IsHash(parts[2]))
        {
            long id = long.Parse(parts[1], CultureInfo.InvariantCulture);
            string hash = parts[2];
            return await ef.Users.AnyAsync(user => user.Id == id && user.Banner == hash, ct)
                || await ef.Guilds.AnyAsync(guild => guild.Id == id && guild.Banner == hash, ct);
        }
        if (parts.Length == 3 && parts[0] == "icons" && IsId(parts[1]) && IsHash(parts[2]))
        {
            long id = long.Parse(parts[1], CultureInfo.InvariantCulture);
            return await ef.Guilds.AnyAsync(guild => guild.Id == id && guild.Icon == parts[2], ct);
        }
        if (parts.Length == 3 && parts[0] == "splashes" && IsId(parts[1]) && IsHash(parts[2]))
        {
            long id = long.Parse(parts[1], CultureInfo.InvariantCulture);
            return await ef.Guilds.AnyAsync(guild => guild.Id == id && guild.Splash == parts[2], ct);
        }
        if (parts.Length == 3 && parts[0] == "discovery-splashes" && IsId(parts[1]) && IsHash(parts[2]))
        {
            long id = long.Parse(parts[1], CultureInfo.InvariantCulture);
            return await ef.Guilds.AnyAsync(guild => guild.Id == id && guild.DiscoverySplash == parts[2], ct);
        }
        if (parts.Length == 3 && parts[0] == "home-headers" && IsId(parts[1]) && IsHash(parts[2]))
        {
            long id = long.Parse(parts[1], CultureInfo.InvariantCulture);
            return await ef.Guilds.AnyAsync(guild => guild.Id == id && guild.HomeHeader == parts[2], ct);
        }
        if (parts.Length == 4 && parts[0] == "guild-space" && parts[2] == "banner" && IsId(parts[1]) && IsHash(parts[3]))
        {
            long id = long.Parse(parts[1], CultureInfo.InvariantCulture);
            string hash = parts[3];
            // Upstream: guilds.profile.custom_banner_hash OR guilds.guild_space.custom_banner_hash.
            // Native keeps the profile value on dbo.guilds.discovery_splash (GuildMiscExtra.cs:41)
            // and the guild-space value on guild_space_settings.custom_banner_hash.
            return await ef.Guilds.AnyAsync(guild => guild.Id == id && guild.DiscoverySplash == hash, ct)
                || await ef.GuildSpaceSettings.AnyAsync(space => space.GuildId == id && space.CustomBannerHash == hash, ct);
        }
        if (parts.Length == 5 && parts[0] == "guild-space" && parts[2] == "image-text-widget" && IsId(parts[1]) && IsId(parts[3]) && IsHash(parts[4]))
        {
            long id = long.Parse(parts[1], CultureInfo.InvariantCulture);
            string widget = parts[3];
            return await JsonExists(ef, """
                SELECT TOP (1) 1 FROM dbo.guild_space_settings
                WHERE guild_id=@id AND ISJSON(widgets_json)=1
                  AND EXISTS (SELECT 1 FROM OPENJSON(widgets_json) entry
                              WHERE JSON_VALUE(entry.value,'$.id')=@widget
                                AND JSON_VALUE(entry.value,'$.config.image_hash')=@hash);
                """, ct, ("id", id), ("widget", widget), ("hash", parts[4]));
        }
        if (parts.Length == 3 && parts[0] == "channel-icons" && IsId(parts[1]) && IsHash(parts[2]))
        {
            long id = long.Parse(parts[1], CultureInfo.InvariantCulture);
            return await ef.Channels.AnyAsync(channel => channel.Id == id && channel.Icon == parts[2], ct);
        }
        if (parts.Length == 3 && parts[0] == "role-icons" && IsId(parts[1]) && parts[2].EndsWith(".png", StringComparison.Ordinal) && IsHash(parts[2][..^4]))
        {
            long id = long.Parse(parts[1], CultureInfo.InvariantCulture);
            string roleHash = parts[2][..^4];
            return await ef.Roles.AnyAsync(role => role.Id == id && role.Icon == roleHash, ct);
        }
        if (parts.Length == 3 && parts[0] == "app-icons" && IsId(parts[1]) && IsHash(parts[2]))
        {
            long id = long.Parse(parts[1], CultureInfo.InvariantCulture);
            string hash = parts[2];
            if (await ef.Applications.AnyAsync(application => application.Id == id && (application.Icon == hash || application.CoverImage == hash), ct)) return true;
            // dbo.custom_games has no entity in this port (Community/Games.cs reads it raw).
            return await JsonExists(ef, """
                SELECT TOP (1) 1 FROM dbo.custom_games
                WHERE id=@id AND (icon_hash=@hash OR cover_image_hash=@hash);
                """, ct, ("id", id), ("hash", hash));
        }
        if (parts.Length == 3 && parts[0] == "guild-events" && IsId(parts[1]) && IsHash(parts[2]))
        {
            long id = long.Parse(parts[1], CultureInfo.InvariantCulture);
            return await ef.GuildScheduledEvents.AnyAsync(guildEvent => guildEvent.Id == id && guildEvent.Image == parts[2], ct);
        }
        if (parts.Length == 6 && parts[0] == "guilds" && parts[2] == "users" && parts[4] == "avatars" && IsId(parts[1]) && IsId(parts[3]) && IsHash(parts[5]))
        {
            long guild = long.Parse(parts[1], CultureInfo.InvariantCulture);
            long user = long.Parse(parts[3], CultureInfo.InvariantCulture);
            string hash = parts[5];
            return await ef.Members.AnyAsync(member => member.GuildId == guild && member.Id == user && (member.Avatar == hash || member.Banner == hash), ct);
        }
        return null;
    }

    private static bool IsId(string value) =>
        value.Length is > 0 and <= 19 && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    private static bool IsHash(string value) => HashPattern.IsMatch(value);

    private static async Task<bool> JsonExists(SpacebarDbContext ef, string sql, CancellationToken ct, params (string Name, object? Value)[] args)
    {
        var connection = (SqlConnection)ef.Database.GetDbConnection();
        await ef.Database.OpenConnectionAsync(ct);
        await using var command = AccountSql.Command(connection, sql, null, args);
        var found = await command.ExecuteScalarAsync(ct);
        return found is not null and not DBNull;
    }
}
