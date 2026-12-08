// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    private sealed record Invocation(long Id, long User, long App, long Bot, long? Guild, long Channel, int Type,
        long? Command, int CommandType, string Name, long? Message, string? Nonce);

    // As in fb69198a, outstanding interactions live on the gateway process, not in long-lived sessions.
    // A valid capability is usable once. A failed body/DB write releases the claim only until its original deadline.
    private sealed class InteractionRegistry(SpacebarEvents gateway) : IDisposable
    {
        private sealed class Entry(Invocation invocation, byte[] secret)
        {
            internal readonly Invocation Invocation = invocation;
            internal readonly byte[] Secret = secret;
            internal long? Started;
            internal bool Claimed;
            internal Timer? Timeout;
        }
        private readonly Lock sync = new();
        private readonly Dictionary<long, Entry> entries = [];
        private static readonly TimeSpan Window = TimeSpan.FromSeconds(3);

        internal string Reserve(Request r, Invocation invocation)
        {
            var entry = new Entry(invocation, RandomNumberGenerator.GetBytes(24));
            lock (sync)
            {
                if (entries.Count >= 4096 || entries.Values.Count(e => e.Invocation.User == invocation.User) >= 32) throw new GuildError(429, 0, "Too many pending interactions");
                entries.Add(invocation.Id, entry);
            }
            r.RolledBack = () => { lock (sync) Remove(entry); };
            r.Committed = () => {
                lock (sync)
                {
                    entry.Started = Stopwatch.GetTimestamp();
                    entry.Timeout = new Timer(_ => Expire(entry), null, Window, Timeout.InfiniteTimeSpan);
                }
            };
            return WebEncoders.Base64UrlEncode(entry.Secret);
        }
        private static GuildError Unknown() => new(404, 10062, "Unknown interaction");
        internal Invocation Claim(Request r, long id, string token)
        {
            if (token.Length != 32 || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))) throw Unknown();
            var presented = WebEncoders.Base64UrlDecode(token);
            lock (sync)
            {
                if (!entries.TryGetValue(id, out var e) || e.Started is not long started || e.Claimed || Stopwatch.GetElapsedTime(started) >= Window || !CryptographicOperations.FixedTimeEquals(e.Secret, presented)) throw Unknown();
                e.Claimed = true;
                r.Committed = () => { lock (sync) Remove(e); };
                r.RolledBack = () => {
                    lock (sync)
                    {
                        // Connection loss during COMMIT is ambiguous: do not permit a second callback write.
                        if (r.CommitStarted) { Remove(e); return; }
                        e.Claimed = false;
                    }
                    if (Stopwatch.GetElapsedTime(started) >= Window) Expire(e);
                };
                return e.Invocation;
            }
        }
        private void Expire(Entry e)
        {
            lock (sync)
            {
                if (e.Claimed || !Remove(e)) return;
            }
            gateway.PublishToUser(e.Invocation.User, "INTERACTION_FAILURE", new { id = Snow(e.Invocation.Id), nonce = e.Invocation.Nonce, reason_code = 2 });
        }
        private bool Remove(Entry e)
        {
            e.Timeout?.Dispose();
            return entries.Remove(e.Invocation.Id);
        }
        public void Dispose()
        {
            lock (sync)
            {
                foreach (var e in entries.Values) e.Timeout?.Dispose();
                entries.Clear();
            }
        }
    }
}
