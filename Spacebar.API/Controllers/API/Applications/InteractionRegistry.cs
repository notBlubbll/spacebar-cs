// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    private sealed record Invocation(long Id, long User, long App, long Bot, long? Guild, long Channel, int Type,
        long? Command, int CommandType, string Name, long? Message, string? Nonce, int FocusedType = 0, string? SessionId = null);

    // A still-live interaction token, readable by the webhook message routes after the callback was
    // acknowledged. Mirrors PendingInteraction in src/util/imports/Interactions.ts.
    internal sealed record Followup(long Id, long App, long Bot, long User, long? Guild, long Channel,
        bool Acknowledged, long? ResponseMessageId, bool ResponseLoading, bool ResponseEphemeral, long? SourceMessageId,
        string? ModalComponents);

    // Shared with the webhook message routes (WebhookMessages.cs); one host per process.
    private static InteractionRegistry? Registry;

    // As in fb69198a, outstanding interactions live on the gateway process, not in long-lived sessions.
    // A valid capability is usable once for the callback. After it is acknowledged the token stays
    // resolvable for the follow-up window so /webhooks/{app}/{token}(/messages/{id}) can read, edit and
    // delete the response and its follow-ups.
    private sealed class InteractionRegistry(SpacebarEvents gateway) : IDisposable
    {
        private sealed class Entry(Invocation invocation, byte[] secret)
        {
            internal readonly Invocation Invocation = invocation;
            internal readonly byte[] Secret = secret;
            internal long? Started;
            internal bool Claimed;
            internal bool Acknowledged;
            internal long? ResponseMessageId;
            internal bool ResponseLoading;
            internal bool ResponseEphemeral;
            internal string? ModalComponents;
            internal Timer? Timeout;
        }
        private readonly Lock sync = new();
        private readonly Dictionary<long, Entry> entries = [];
        private static readonly TimeSpan Window = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan FollowupLifetime = TimeSpan.FromMinutes(15);

        internal string Reserve(Request r, Invocation invocation)
        {
            var entry = new Entry(invocation, RandomNumberGenerator.GetBytes(24));
            lock (sync)
            {
                if (entries.Count >= 4096 || entries.Values.Count(e => e.Invocation.User == invocation.User) >= 32) throw new GuildError(429, 0, "Too many pending interactions");
                entries.Add(invocation.Id, entry);
            }
            r.RolledBack = () => { lock (sync) Remove(entry); };
            r.Committed = () =>
            {
                lock (sync)
                {
                    entry.Started = Stopwatch.GetTimestamp();
                    entry.Timeout = new Timer(_ => Expire(entry), null, Window, Timeout.InfiniteTimeSpan);
                }
            };
            return WebEncoders.Base64UrlEncode(entry.Secret);
        }
        private static GuildError Unknown() => new(404, 10062, "Unknown interaction");

        // Resolve a token presented on the webhook message routes. applicationId is the {webhook_id}
        // path segment; the secret is the {webhook_token}. Upstream getInteractionByToken matches the
        // token and application id regardless of acknowledgement (the execute route checks that).
        internal Followup? Find(long applicationId, string token)
        {
            if (token.Length is 0 or > 256) return null;
            byte[] presented;
            try { presented = WebEncoders.Base64UrlDecode(token); }
            catch (FormatException) { return null; }
            lock (sync)
            {
                foreach (var entry in entries.Values)
                {
                    if (entry.Invocation.App != applicationId || !CryptographicOperations.FixedTimeEquals(entry.Secret, presented)) continue;
                    return Project(entry);
                }
            }
            return null;
        }

        // A modal submission references the modal interaction by id (data.id), not by token.
        internal Followup? FindById(long id)
        {
            lock (sync) return entries.TryGetValue(id, out var entry) ? Project(entry) : null;
        }

        private static Followup Project(Entry entry) => new(entry.Invocation.Id, entry.Invocation.App, entry.Invocation.Bot,
            entry.Invocation.User, entry.Invocation.Guild, entry.Invocation.Channel, entry.Acknowledged,
            entry.ResponseMessageId, entry.ResponseLoading, entry.ResponseEphemeral, entry.Invocation.Message,
            entry.ModalComponents);

        // Stores the modal sent by a type-9 callback so the matching type-5 submission can validate against it.
        internal void Modal(long id, string components)
        {
            lock (sync) if (entries.TryGetValue(id, out var entry)) entry.ModalComponents = components;
        }

        // Records the message the callback produced so @original and follow-ups can resolve it.
        internal void Response(long id, long? messageId, bool ephemeral, bool loading)
        {
            lock (sync)
                if (entries.TryGetValue(id, out var entry))
                {
                    entry.ResponseMessageId = messageId;
                    entry.ResponseEphemeral = ephemeral;
                    entry.ResponseLoading = loading;
                }
        }
        internal void Loading(long id, bool loading)
        {
            lock (sync) if (entries.TryGetValue(id, out var entry)) entry.ResponseLoading = loading;
        }

        internal Invocation Claim(Request r, long id, string token)
        {
            if (token.Length != 32 || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))) throw Unknown();
            var presented = WebEncoders.Base64UrlDecode(token);
            lock (sync)
            {
                if (!entries.TryGetValue(id, out var e) || e.Started is not long started || e.Claimed || e.Acknowledged || Stopwatch.GetElapsedTime(started) >= Window || !CryptographicOperations.FixedTimeEquals(e.Secret, presented)) throw Unknown();
                e.Claimed = true;
                r.Committed = () =>
                {
                    lock (sync)
                    {
                        // Keep the token for follow-ups after the callback is acknowledged.
                        e.Acknowledged = true;
                        e.Claimed = false;
                        e.Timeout?.Dispose();
                        e.Timeout = new Timer(_ => ExpireFollowup(e), null, FollowupLifetime, Timeout.InfiniteTimeSpan);
                    }
                };
                r.RolledBack = () =>
                {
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
                if (e.Claimed || e.Acknowledged || !Remove(e)) return;
            }
            gateway.PublishToUser(e.Invocation.User, "INTERACTION_FAILURE", new { id = Snow(e.Invocation.Id), nonce = e.Invocation.Nonce, reason_code = 2 });
        }
        private void ExpireFollowup(Entry e)
        {
            lock (sync)
            {
                if (!e.Acknowledged) return;
                Remove(e);
            }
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
