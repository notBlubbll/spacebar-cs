// SPDX-License-Identifier: AGPL-3.0-or-later
// Shared with the native HTTP path so gateway visibility and private/public projections cannot diverge.
namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    internal static Task<GuildRow> GatewayGuild(GuildRequest request, long guild) => LoadGuild(request, guild, related: true);
    internal static Task<List<GuildRow>> GatewayChannels(GuildRequest request, long guild) => VisibleChannels(request, guild);

    internal static async Task<GuildRow> ReplicatedGuild(GuildRequest request,long guild)
    {
        var projection = await GatewayGuild(request,guild);
        var visible = await GatewayChannels(request,guild);
        projection["channels"] = visible.Where(c => c.Int("type") is not (10 or 11 or 12));
        projection["threads"] = visible.Where(c => c.Int("type") is 10 or 11 or 12);
        projection["members"] = new[] { await MemberRow(request,guild,request.User) };
        return projection;
    }
}
