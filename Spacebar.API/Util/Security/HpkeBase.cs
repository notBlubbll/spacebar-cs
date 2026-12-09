// SPDX-License-Identifier: AGPL-3.0-or-later
// RFC 9180 HPKE base mode, suite DHKEM(X25519, HKDF-SHA256) / HKDF-SHA256 / AES-256-GCM
// (KEM 0x0020, KDF 0x0001, AEAD 0x0002). discord-oss calls this suite
// "x25519-hpke-aes256gcm-ed25519": client/e2ee/src/crypto.ts hpkeSeal and
// src/api/util/utility/systemEncryption.ts seal a 32-byte content key, so enc is 32 bytes and
// wrapped is 48 (plaintext + the 16-byte AES-GCM tag).
using System.Security.Cryptography;
using System.Text;
using NSec.Cryptography;

namespace Spacebar.Server;

internal static class HpkeBase
{
    private const int ContentKeyBytes = 32;
    internal const int EncBytes = 32;
    internal const int WrappedBytes = ContentKeyBytes + 16;

    private static readonly byte[] HpkeV1 = "HPKE-v1"u8.ToArray();
    private static readonly byte[] KemSuite = Concat("KEM"u8.ToArray(), I2OSP(0x0020, 2));
    private static readonly byte[] HpkeSuite = Concat("HPKE"u8.ToArray(), I2OSP(0x0020, 2), I2OSP(0x0001, 2), I2OSP(0x0002, 2));

    // Node @hpke/core CipherSuite.seal of a 32-byte key, info "fosscord-e2ee/v1/wrap", opened back
    // by this class before any envelope is accepted. The private scalar is the WebCrypto JWK d.
    private const string NodePrivate = "ADqamg1JOUmhKoLW00ZrZsR4yeb_Ls0lNaYCUNY3X2c";
    private const string NodePlaintext = "wE5ZaPm9LA7FkZeEnpDsFijEYFb22D55ruX9D_Xtxbg";
    private const string NodeEnc = "IQNGzhkO84N3P_7uubVntau3rl6DSY8hbkRYN6sVVl8";
    private const string NodeWrapped = "TzIHPGHZ5QaqbJCqhkVi_mYtYy2ePH7KC_LTNIhKBK3HSyvWNmNi5VE5E_DhcDII";
    private const string NodeInfo = "fosscord-e2ee/v1/wrap";
    private const string NodeAad = "fosscord-e2ee/v1/msg\n1\n2\ndevice\nn:nonce\ndevice";

    static HpkeBase()
    {
        var privateKey = Raw(NodePrivate, 32)!;
        var enc = Raw(NodeEnc, 32)!;
        var wrapped = Raw(NodeWrapped, null)!;
        var opened = Open(privateKey, enc, wrapped, NodeInfo, NodeAad);
        var got = opened is null ? "" : Convert.ToBase64String(opened).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        if (got != NodePlaintext)
            throw new InvalidOperationException("HPKE opener rejected the Node @hpke/core vector.");

        // Deterministic accept/reject checks for the AEAD tag and sizes: the same vector with
        // one tag bit flipped, and the ciphertext one byte short, must never open.
        var tampered = (byte[])wrapped.Clone();
        tampered[^1] ^= 0x01;
        if (Open(privateKey, enc, tampered, NodeInfo, NodeAad) is not null)
            throw new InvalidOperationException("HPKE opener accepted a tampered AEAD tag.");
        if (Open(privateKey, enc, wrapped[..^1], NodeInfo, NodeAad) is not null)
            throw new InvalidOperationException("HPKE opener accepted a truncated ciphertext.");
        if (Open(privateKey, enc[..^1], wrapped, NodeInfo, NodeAad) is not null)
            throw new InvalidOperationException("HPKE opener accepted a short enc key.");
    }

    /// <summary>
    /// RFC 9180 base-mode open. Returns the plaintext, or null when the tag does not check.
    /// Message envelopes cannot use this: the server stores recipient public keys only.
    /// </summary>
    internal static byte[]? Open(byte[] recipientPrivate, byte[] enc, byte[] wrapped, string info, string aad)
    {
        try
        {
            using var skR = Key.Import(KeyAgreementAlgorithm.X25519, recipientPrivate, KeyBlobFormat.RawPrivateKey);
            var pkE = PublicKey.Import(KeyAgreementAlgorithm.X25519, enc, KeyBlobFormat.RawPublicKey);
            var exportable = new SharedSecretCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport };
            using var dh = KeyAgreementAlgorithm.X25519.Agree(skR, pkE, in exportable);
            if (dh is null) return null;
            var kemContext = Concat(enc, skR.PublicKey.Export(KeyBlobFormat.RawPublicKey));
            var shared = ExtractAndExpand(dh.Export(SharedSecretBlobFormat.RawSharedSecret), kemContext);
            var (key, nonce) = KeySchedule(shared, Encoding.UTF8.GetBytes(info));
            using var aeadKey = Key.Import(AeadAlgorithm.Aes256Gcm, key, KeyBlobFormat.RawSymmetricKey);
            var plain = new byte[wrapped.Length - AeadAlgorithm.Aes256Gcm.TagSize];
            return AeadAlgorithm.Aes256Gcm.Decrypt(aeadKey, nonce, Encoding.UTF8.GetBytes(aad), wrapped, plain) ? plain : null;
        }
        catch (CryptographicException) { return null; }
        catch (ArgumentException) { return null; }
        // NSec reports a malformed raw key blob as FormatException, not ArgumentException.
        catch (FormatException) { return null; }
    }

    /// <summary>
    /// What a public-key directory can check of a content-key wrap: the recipient key and enc
    /// are X25519 public keys, and wrapped is the 48-byte ciphertext a 32-byte key seals to.
    /// unverified: the AEAD tag. Confirming the wrap was sealed to this exact public key is
    /// HPKE open, which needs the recipient private key. discord-oss applyE2eeToMessage does not
    /// open it either (src/api/util/utility/e2ee.ts).
    /// </summary>
    internal static bool IsContentKeyWrap(string? recipientPublic, string? enc, string? wrapped)
    {
        if (Raw(recipientPublic, EncBytes) is null || Raw(enc, EncBytes) is not { } encap || Raw(wrapped, WrappedBytes) is null)
            return false;
        try
        {
            PublicKey.Import(KeyAgreementAlgorithm.X25519, encap, KeyBlobFormat.RawPublicKey);
            return true;
        }
        catch (CryptographicException) { return false; }
        catch (ArgumentException) { return false; }
        catch (FormatException) { return false; }
    }

    private static byte[] ExtractAndExpand(byte[] dh, byte[] kemContext)
    {
        var prk = LabeledExtract(KemSuite, [], "eae_prk", dh);
        return LabeledExpand(KemSuite, prk, "shared_secret", kemContext, 32);
    }

    private static (byte[] Key, byte[] Nonce) KeySchedule(byte[] sharedSecret, byte[] info)
    {
        var context = Concat(new byte[] { 0x00 }, LabeledExtract(HpkeSuite, [], "psk_id_hash", []), LabeledExtract(HpkeSuite, [], "info_hash", info));
        var secret = LabeledExtract(HpkeSuite, sharedSecret, "secret", []);
        return (LabeledExpand(HpkeSuite, secret, "key", context, 32), LabeledExpand(HpkeSuite, secret, "base_nonce", context, 12));
    }

    private static byte[] LabeledExtract(byte[] suite, byte[] salt, string label, byte[] ikm) =>
        Hmac(salt, Concat(HpkeV1, suite, Encoding.ASCII.GetBytes(label), ikm));

    private static byte[] LabeledExpand(byte[] suite, byte[] prk, string label, byte[] info, int length)
    {
        var labeled = Concat(I2OSP(length, 2), HpkeV1, suite, Encoding.ASCII.GetBytes(label), info);
        var previous = Array.Empty<byte>();
        var okm = new byte[length];
        int filled = 0;
        for (byte counter = 1; filled < length; counter++)
        {
            previous = Hmac(prk, Concat(previous, labeled, new[] { counter }));
            int take = Math.Min(previous.Length, length - filled);
            previous.AsSpan(0, take).CopyTo(okm.AsSpan(filled));
            filled += take;
        }
        return okm;
    }

    // RFC 5869: an empty salt is HashLen zero bytes. HMACSHA256 rejects a zero-length key.
    private static byte[] Hmac(byte[] key, byte[] data)
    {
        using var hmac = new HMACSHA256(key.Length == 0 ? new byte[32] : key);
        return hmac.ComputeHash(data);
    }

    private static byte[]? Raw(string? value, int? length)
    {
        if (string.IsNullOrEmpty(value)) return null;
        try
        {
            var padded = value.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight((padded.Length + 3) / 4 * 4, '=');
            var bytes = Convert.FromBase64String(padded);
            return length is int expected && bytes.Length != expected ? null : bytes;
        }
        catch (FormatException) { return null; }
    }

    private static byte[] I2OSP(int value, int length)
    {
        var bytes = new byte[length];
        for (int i = length - 1; i >= 0; i--) { bytes[i] = (byte)(value & 0xff); value >>= 8; }
        return bytes;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var output = new byte[parts.Sum(p => p.Length)];
        int at = 0;
        foreach (var part in parts) { part.CopyTo(output, at); at += part.Length; }
        return output;
    }
}
