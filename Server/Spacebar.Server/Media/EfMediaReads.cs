// SPDX-License-Identifier: AGPL-3.0-or-later
// EF Core read probes for the CDN/media surface: pure autocommit reads on tables that
// have entities (dbo.channels, dbo.config, dbo.guilds, dbo.members). The storage tables
// without entities (dbo.attachments, dbo.cloud_attachments, dbo.avatar_decorations) and
// the voice-ticket authentication path stay on the raw SQL layer.
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Spacebar.Server.Data;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

internal static class EfMediaReads
{
    internal static SpacebarDbContext Context(HttpContext http) =>
        http.RequestServices.GetRequiredService<SpacebarDbContext>();

    // AttachmentIndex.List existence gate (was SELECT 1 FROM dbo.channels WHERE id=@ch).
    internal static Task<bool> ChannelExists(SpacebarDbContext ctx, CancellationToken ct, long channelId) =>
        ctx.Channels.AnyAsync(c => c.Id == channelId, ct);

    // VoiceEndpoint.Regions guild VIP probe (was SELECT g.features FROM dbo.guilds g
    // JOIN dbo.members m ON m.guild_id=g.id AND m.id=@user WHERE g.id=@guild). Null
    // result keeps the handler's NotFound mapping identical to the raw scalar.
    internal static async Task<string?> GuildFeatures(SpacebarDbContext ctx, CancellationToken ct, long guildId, long userId) =>
        await ctx.Members.Where(m => m.GuildId == guildId && m.Id == userId)
            .Join(ctx.Guilds.Where(g => g.Id == guildId), m => m.GuildId, g => (long?)g.Id, (m, g) => g.Features)
            .FirstOrDefaultAsync(ct);

    // VoiceEndpoint.Regions region config (was SELECT [key],[value] FROM dbo.config
    // WHERE [key] LIKE N'regions[_]%'); [_] stays a literal-underscore character class
    // in the translated LIKE, matching the raw pattern exactly.
    internal static Task<List<ConfigEntry>> RegionConfig(SpacebarDbContext ctx, CancellationToken ct) =>
        ctx.ConfigEntries.Where(c => EF.Functions.Like(c.Key, "regions[_]%")).ToListAsync(ct);
}
