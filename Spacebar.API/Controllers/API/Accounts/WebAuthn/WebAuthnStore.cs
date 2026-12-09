// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    // Identity performs the WebAuthn ceremony. All writes belong to the surrounding Spacebar transaction.
    private sealed class WebAuthnStore(SqlConnection db, SqlTransaction tx, long account, CancellationToken ct) : IUserPasskeyStore<string>
    {
        private readonly string user = AccountSql.Id(account);
        private long row;
        private int previousCounter;
        private string? metadata;
        private UserPasskeyInfo? assertionKey;

        internal UserManager<string> Manager(HttpContext http) => new(this, Options.Create(new IdentityOptions()), new PasswordHasher<string>(),
            [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), http.RequestServices,
            http.RequestServices.GetRequiredService<ILogger<UserManager<string>>>());

        public Task<string?> FindByIdAsync(string id, CancellationToken _) => Task.FromResult(id == user ? user : null);
        public Task<string> GetUserIdAsync(string id, CancellationToken _) => Task.FromResult(id);

        public async Task<IList<UserPasskeyInfo>> GetPasskeysAsync(string id, CancellationToken _)
        {
            if (id != user) throw new InvalidOperationException("Invalid WebAuthn account.");
            await using var cmd = AccountSql.Command(db, "SELECT key_id FROM dbo.security_keys WHERE user_id=@id ORDER BY id;", tx, ("id", account));
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            var keys = new List<UserPasskeyInfo>();
            while (await reader.ReadAsync(ct))
            {
                // For allowCredentials/excludeCredentials Identity needs only descriptors, never key material.
                keys.Add(new(Convert.FromBase64String(reader.GetString(0)), [], DateTimeOffset.UnixEpoch, 0, null, false, false, false, [], []));
            }
            return keys;
        }

        public async Task<string?> FindByPasskeyIdAsync(byte[] credentialId, CancellationToken _)
        {
            // The imported schema has no unique index on key_id. Hold the range through registration's INSERT.
            await using var cmd = AccountSql.Command(db, "SELECT TOP (1) COALESCE(user_id,0) FROM dbo.security_keys WITH (UPDLOCK,HOLDLOCK) WHERE key_id=@key;",
                tx, ("key", Convert.ToBase64String(credentialId)));
            return await cmd.ExecuteScalarAsync(ct) is long owner ? AccountSql.Id(owner) : null;
        }

        internal async Task<bool> LoadAssertionKey(WebAuthnCredential credential)
        {
            // Refuse ambiguous IDs in imported data even when one of the rows happens to belong to this user.
            await using var cmd = AccountSql.Command(db, """
                SELECT TOP (2) k.id,k.user_id,k.public_key,k.counter,JSON_VALUE(u.data,CONCAT('$.webauthn_key_',k.id))
                FROM dbo.security_keys k WITH (HOLDLOCK) LEFT JOIN dbo.users u ON u.id=k.user_id WHERE k.key_id=@key;
                """, tx, ("key", Convert.ToBase64String(credential.Id)));
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct) || reader.IsDBNull(1) || reader.GetInt64(1) != account) return false;
            row = reader.GetInt64(0);
            string pem = reader.GetString(2);
            previousCounter = reader.GetInt32(3);
            metadata = reader.IsDBNull(4) ? null : reader.GetString(4);
            if (await reader.ReadAsync(ct) || WebAuthnKeys.FromPem(pem) is not byte[] cose) return false;
            bool? eligible = metadata switch {
                "native:be" or "legacy:be" => true,
                "native:single" or "legacy:single" => false,
                // TS stored no backup flag. Bootstrap it once from the first *verified* signature's flags.
                null => credential.BackupEligible,
                _ => null
            };
            if (eligible is null) return false;
            if (!credential.CheckUserHandle(user, metadata is null or "legacy:be" or "legacy:single")) return false;
            assertionKey = new(credential.Id, cose, DateTimeOffset.UnixEpoch, unchecked((uint)previousCounter), null,
                false, eligible.Value, false, [], []);
            return true;
        }

        public Task<UserPasskeyInfo?> FindPasskeyAsync(string id, byte[] credentialId, CancellationToken _) =>
            Task.FromResult(id == user && assertionKey is not null && credentialId.AsSpan().SequenceEqual(assertionKey.CredentialId) ? assertionKey : null);

        internal async Task SaveAssertion(UserPasskeyInfo verified)
        {
            // SQL int stores all 32 counter bits; Identity compares them as unsigned (including the zero-counter rule).
            await using var update = AccountSql.Command(db, """
                UPDATE dbo.security_keys SET counter=@counter WHERE user_id=@id AND id=@row AND counter=@previous;
                """, tx, ("id", account), ("row", row), ("previous", previousCounter), ("counter", unchecked((int)verified.SignCount)));
            if (await update.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("The locked WebAuthn key changed during assertion.");
            if (metadata is null)
            {
                await using var pin = AccountSql.Command(db, "UPDATE dbo.users SET data=JSON_MODIFY(data,@keyPath,@metadata) WHERE id=@id;",
                    tx, ("id", account), ("keyPath", WebAuthnMetadata(row)), ("metadata", verified.IsBackupEligible ? "legacy:be" : "legacy:single"));
                await pin.ExecuteNonQueryAsync(ct);
            }
        }

        // IUserStore/IUserPasskeyStore require these members, but the passkey ceremonies never call
        // them: Spacebar owns the user row and the security_keys mutations above. Each one is
        // intentionally unused and throws only if some future Identity infrastructure path calls it.
        public Task<IdentityResult> CreateAsync(string id, CancellationToken _) => throw new NotSupportedException(); // intentionally unused
        public Task<IdentityResult> UpdateAsync(string id, CancellationToken _) => throw new NotSupportedException(); // intentionally unused
        public Task<IdentityResult> DeleteAsync(string id, CancellationToken _) => throw new NotSupportedException(); // intentionally unused
        public Task<string?> FindByNameAsync(string name, CancellationToken _) => throw new NotSupportedException(); // intentionally unused
        public Task<string?> GetUserNameAsync(string id, CancellationToken _) => throw new NotSupportedException(); // intentionally unused
        public Task<string?> GetNormalizedUserNameAsync(string id, CancellationToken _) => throw new NotSupportedException(); // intentionally unused
        public Task SetUserNameAsync(string id, string? name, CancellationToken _) => throw new NotSupportedException(); // intentionally unused
        public Task SetNormalizedUserNameAsync(string id, string? name, CancellationToken _) => throw new NotSupportedException(); // intentionally unused
        public Task AddOrUpdatePasskeyAsync(string id, UserPasskeyInfo key, CancellationToken _) => throw new NotSupportedException(); // intentionally unused
        public Task RemovePasskeyAsync(string id, byte[] credentialId, CancellationToken _) => throw new NotSupportedException(); // intentionally unused
        public void Dispose() { } // The endpoint owns the connection and transaction.
    }
}
