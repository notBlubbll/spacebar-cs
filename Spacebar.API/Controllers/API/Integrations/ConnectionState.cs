// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;

namespace Spacebar.Server;

internal sealed record ConnectionGrant(long UserId, string ClientId, string RedirectUri, string? Verifier, string? Extra = null);

// The browser returns the opaque state to the frontend; the callback does not require a login cookie.
// Store the owner, provider, redirect URI and PKCE verifier server-side, never in that state.
internal sealed class ConnectionState(TimeProvider clock)
{
    private sealed record Pending(string Provider, string State, ConnectionGrant Grant, DateTimeOffset Expires);
    private readonly Lock sync = new();
    private readonly Dictionary<(string Provider, string State), LinkedListNode<Pending>> grants = [];
    private readonly Dictionary<long, int> userCounts = [];
    private readonly LinkedList<Pending> deadlines = new();

    internal string? Issue(string provider, ConnectionGrant grant)
    {
        lock (sync)
        {
            PurgeExpired();
            var count = userCounts.GetValueOrDefault(grant.UserId);
            if (count >= 32 || grants.Count >= 16384) return null;
            var state = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            var pending = new Pending(provider, state, grant, clock.GetUtcNow().AddMinutes(10));
            grants.Add((provider, state), deadlines.AddLast(pending));
            userCounts[grant.UserId] = count + 1;
            return state;
        }
    }

    internal void ReplaceExtra(string provider, string state, string? extra)
    {
        lock (sync)
        {
            if (!grants.TryGetValue((provider, state), out var node)) return;
            node.Value = node.Value with { Grant = node.Value.Grant with { Extra = extra } };
        }
    }

    internal ConnectionGrant? Take(string provider, string state)
    {
        lock (sync)
        {
            PurgeExpired();
            if (!grants.TryGetValue((provider, state), out var pending)) return null;
            Remove(pending);
            return pending.Value.Grant;
        }
    }

    private void PurgeExpired()
    {
        var now = clock.GetUtcNow();
        while (deadlines.First is { } first && first.Value.Expires <= now) Remove(first);
    }

    private void Remove(LinkedListNode<Pending> node)
    {
        var pending = node.Value;
        deadlines.Remove(node);
        grants.Remove((pending.Provider, pending.State));
        if (--userCounts[pending.Grant.UserId] == 0) userCounts.Remove(pending.Grant.UserId);
    }
}
