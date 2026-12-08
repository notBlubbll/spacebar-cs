// SPDX-License-Identifier: AGPL-3.0-or-later
// The single hook for the Discord-OSS ports that do not belong to a feature module:
// the two background workers and the standalone @me endpoint groups. A host may either
// call these hooks or wire the members directly; both orders are safe because
// TryAddEnumerable never registers a hosted service twice, and a duplicate route group
// only shadows handlers identical to the ones already mapped.
//
// Guild-bound features intentionally have no hook here: server themes and insights
// endpoints are mapped inside GuildEndpoints.MapGuilds(), the soundboard and invite
// roles inside CommunityEndpoints.MapCommunity().
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Spacebar.Server;

public static class DiscordOssMoreRegistration
{
    /// <summary>
    /// Registers the scheduled-message sender and the guild insights rollup worker.
    /// Idempotent: calling it after <c>AddHostedService&lt;T&gt;</c> does not duplicate workers.
    /// </summary>
    public static IServiceCollection AddDiscordOssMore(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, ScheduledMessageSendService>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, GuildInsightsRollupService>());
        return services;
    }

    /// <summary>
    /// Maps the Discord-OSS endpoint groups that live outside MapGuilds/MapCommunity:
    /// saved messages/bookmarks, scheduled messages, friend invite links and the
    /// clan badge CDN route.
    /// </summary>
    public static WebApplication MapDiscordOssMore(this WebApplication app)
    {
        app.MapSavedMessages();
        app.MapScheduledMessages();
        app.MapFriendInvites();
        return app;
    }
}
