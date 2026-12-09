// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss e9d908f3 src/api/util/utility/e2eeRecovery.ts: the server-escrowed backup
// secret. The secret is sealed with AES-256-GCM under an instance master key, and a
// candidate secret is only accepted when its AEAD tags open the identity and backup-key
// boxes stored on the backup row and the identity signature over the backup key checks.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NSec.Cryptography;

namespace Spacebar.Server;

internal static class E2eeRecovery
{
    private static readonly Regex Base64Url = new("^[A-Za-z0-9_-]+$", RegexOptions.Compiled);
    private static readonly byte[] ZeroSalt = new byte[32];

    // E2EE_RECOVERY_MASTER_KEY is upstream's override (e2eeRecovery.ts keyMaterial). Without
    // it the escrow routes stay unavailable rather than inventing a key on disk.
    internal static bool Configured => MasterKey() is not null;

    private static byte[]? MasterKey()
    {
        var value = Environment.GetEnvironmentVariable("E2EE_RECOVERY_MASTER_KEY");
        if (string.IsNullOrWhiteSpace(value)) return null;
        return KeyMaterial(value.Trim());
    }

    private static byte[]? KeyMaterial(string value)
    {
        if (value.Length == 64 && value.All(Uri.IsHexDigit))
        {
            try { return Convert.FromHexString(value); } catch (FormatException) { return null; }
        }
        return Decode(value, 32);
    }

    private static byte[]? Decode(string? value, int? length = null)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 32768 || !Base64Url.IsMatch(value)) return null;
        try
        {
            var padded = value.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight((padded.Length + 3) / 4 * 4, '=');
            var bytes = Convert.FromBase64String(padded);
            if (length is int expected && bytes.Length != expected) return null;
            return Encode(bytes) == value ? bytes : null;
        }
        catch (FormatException) { return null; }
    }

    internal static string Encode(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Aad(long userId, string identityKey, string backupPublicKey) =>
        Encoding.UTF8.GetBytes($"fosscord-e2ee/v1/server-recovery-secret\n{userId.ToString(CultureInfo.InvariantCulture)}\n{identityKey}\n{backupPublicKey}");

    private static byte[] Encrypt(byte[] key, byte[] plaintext, byte[] binding)
    {
        var iv = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plaintext.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, 16)) aes.Encrypt(iv, plaintext, cipher, tag, binding);
        return [.. iv, .. cipher, .. tag];
    }

    private static byte[]? Decrypt(byte[] key, byte[] box, byte[] binding)
    {
        if (box.Length < 28) return null;
        try
        {
            var plain = new byte[box.Length - 28];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(box.AsSpan(0, 12), box.AsSpan(12, box.Length - 28), box.AsSpan(box.Length - 16), plain, binding);
            return plain;
        }
        catch (CryptographicException) { return null; }
    }

    internal static string? Seal(long userId, string identityKey, string backupPublicKey, string secret)
    {
        var key = MasterKey();
        var bytes = Decode(secret, 32);
        if (key is null || bytes is null) return null;
        try { return "v1." + Encode(Encrypt(key, bytes, Aad(userId, identityKey, backupPublicKey))); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static string? Open(long userId, string identityKey, string backupPublicKey, string sealedValue)
    {
        var key = MasterKey();
        if (key is null || !sealedValue.StartsWith("v1.", StringComparison.Ordinal) || sealedValue.Length > 128) return null;
        var box = Decode(sealedValue[3..]);
        if (box is null) return null;
        var plain = Decrypt(key, box, Aad(userId, identityKey, backupPublicKey));
        if (plain is not { Length: 32 } bytes) return null;
        try { return Encode(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    // e2eeRecovery.ts validateBackupSecret: both boxes are AES-256-GCM under
    // HKDF-SHA256(secret, 32 zero bytes, "fosscord-e2ee/v1/backup/<label>"), with the
    // label and user id as AAD. The derived public keys must match the stored ones and
    // the identity key must sign the stored backup key.
    internal static bool ValidateBackupSecret(long userId, string identityKey, string backupPublicKey,
        string wrappedIdentity, string wrappedBackupKey, string backupKeySignature, string secret)
    {
        var bytes = Decode(secret, 32);
        if (bytes is null) return false;
        try
        {
            var identity = PrivateKeyFromBox(bytes, userId, "identity", wrappedIdentity, "Ed25519", identityKey);
            if (identity is null) return false;
            var backup = PrivateKeyFromBox(bytes, userId, "backup-key", wrappedBackupKey, "X25519", backupPublicKey);
            if (backup is null) return false;
            return E2eeEndpoints.VerifyEd25519(
                Encode(identity),
                $"fosscord-e2ee/v1/backup-key\n{userId.ToString(CultureInfo.InvariantCulture)}\n{backupPublicKey}",
                backupKeySignature);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static byte[]? PrivateKeyFromBox(byte[] secret, long userId, string label, string box, string curve, string expectedPublic)
    {
        var derived = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, ZeroSalt,
            Encoding.UTF8.GetBytes("fosscord-e2ee/v1/backup/" + label));
        try
        {
            var binding = Encoding.UTF8.GetBytes($"{label}\n{userId.ToString(CultureInfo.InvariantCulture)}");
            var boxBytes = Decode(box);
            if (boxBytes is null) return null;
            var plain = Decrypt(derived, boxBytes, binding);
            if (plain is null) return null;
            try
            {
                using var document = JsonDocument.Parse(plain);
                var root = document.RootElement;
                if (root.GetProperty("kty").GetString() != "OKP" || root.GetProperty("crv").GetString() != curve) return null;
                var x = Decode(root.GetProperty("x").GetString(), 32);
                var d = Decode(root.GetProperty("d").GetString(), 32);
                var expected = Decode(expectedPublic, 32);
                if (x is null || d is null || expected is null) return null;
                var actual = PublicFromPrivate(curve, d);
                if (actual is null) return null;
                return CryptographicOperations.FixedTimeEquals(actual, x) && CryptographicOperations.FixedTimeEquals(actual, expected) ? actual : null;
            }
            catch (JsonException) { return null; }
            catch (KeyNotFoundException) { return null; }
            catch (InvalidOperationException) { return null; }
            finally { if (plain is not null) CryptographicOperations.ZeroMemory(plain); }
        }
        finally { CryptographicOperations.ZeroMemory(derived); }
    }

    private static byte[]? PublicFromPrivate(string curve, byte[] privateKey)
    {
        try
        {
            if (curve == "Ed25519")
            {
                using var key = Key.Import(SignatureAlgorithm.Ed25519, privateKey, KeyBlobFormat.RawPrivateKey);
                return key.PublicKey.Export(KeyBlobFormat.RawPublicKey);
            }
            using var agreement = Key.Import(KeyAgreementAlgorithm.X25519, privateKey, KeyBlobFormat.RawPrivateKey);
            return agreement.PublicKey.Export(KeyBlobFormat.RawPublicKey);
        }
        catch (CryptographicException) { return null; }
        catch (ArgumentException) { return null; }
    }

    internal static string RecoveryProof(long userId, string identityKey, int version, string deviceId, string secret)
    {
        var bytes = Decode(secret, 32) ?? throw new FormatException("backup_secret");
        try
        {
            var digest = Encode(SHA256.HashData(bytes));
            return $"fosscord-e2ee/v1/server-recovery\n{userId.ToString(CultureInfo.InvariantCulture)}\n{identityKey}\n{version.ToString(CultureInfo.InvariantCulture)}\n{deviceId}\n{digest}";
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
