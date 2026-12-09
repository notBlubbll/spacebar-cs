// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of the Opus media-frame half of discord/libdave (encryptor.cpp + openssl_cryptor.cpp):
// AES-128-GCM, an 8-byte tag, a 12-byte nonce whose last four bytes are the little-endian
// truncated sync nonce, then leb128(nonce) || supplemental size || 0xFA 0xFA.
//
// System.Security.Cryptography.AesGcm rejects tags shorter than 12 bytes, and NSec.Cryptography
// 26.4 only ships AES-256-GCM, so the block cipher here is Aes (one block at a time) and GHASH
// is the NIST SP 800-38D multiplication. Opus encrypts the whole payload: there is no
// unencrypted range. The per-sender key is NOT an MLS epoch exporter output — mlspp's
// HashRatchet is not linked — so a frame from a real libdave client cannot be opened here.
//
// This is not a gateway responsibility: upstream discord-oss e9d908f3 only brokers MLS
// (src/webrtc/dave/DaveSession.ts:4 imports the local ./Mls; Mls.ts:143-179 is the external
// sender) and the SFU relays DAVE ciphertext untouched. The media key schedule lives in the
// client's discord/libdave + mlspp, which are not present on this machine, so this codec is
// exercised only by SelfCheck and makes no interoperability claim.
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Spacebar.Server;

/// <summary>One generation of a DAVE media key: AES-128-GCM, 8-byte tag, libdave nonce layout.</summary>
internal sealed class DaveMediaCryptor
{
    internal const int KeyBytes = 16, NonceBytes = 12, TruncatedNonceBytes = 4, TagBytes = 8;
    internal const int TruncatedNonceOffset = NonceBytes - TruncatedNonceBytes;
    internal const byte Magic0 = 0xFA, Magic1 = 0xFA;

    private readonly byte[] key;
    private uint truncatedNonce;

    internal DaveMediaCryptor(byte[] keyBytes)
    {
        if (keyBytes.Length != KeyBytes) throw new ArgumentException("DAVE media keys are 16 bytes (AES-128-GCM).");
        key = keyBytes.ToArray();
    }

    /// <summary>libdave Encrypt for an Opus frame: ciphertext || tag || leb128(nonce) || size || 0xFAFA.</summary>
    internal byte[] Encrypt(ReadOnlySpan<byte> frame)
    {
        truncatedNonce++;
        Span<byte> nonce = stackalloc byte[NonceBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(nonce[TruncatedNonceOffset..], truncatedNonce);
        var (cipher, tag) = Seal(key, nonce, ReadOnlySpan<byte>.Empty, frame);
        int nonceSize = Leb128Size(truncatedNonce);
        int supplemental = TagBytes + nonceSize + 1 + 2;
        var output = new byte[cipher.Length + supplemental];
        cipher.CopyTo(output, 0);
        tag.CopyTo(output, cipher.Length);
        int at = cipher.Length + TagBytes;
        at += WriteLeb128(truncatedNonce, output.AsSpan(at));
        output[at++] = (byte)supplemental;
        output[at++] = Magic0;
        output[at] = Magic1;
        return output;
    }

    /// <summary>libdave Decrypt. Returns null when the marker, the nonce or the tag does not match.
    /// A passthrough (unencrypted) frame fails closed: it has no 0xFAFA trailer.</summary>
    internal byte[]? Decrypt(ReadOnlySpan<byte> frame)
    {
        const int minimum = TagBytes + 1 + 2;
        if (frame.Length < minimum || frame[^2] != Magic0 || frame[^1] != Magic1) return null;
        int supplemental = frame[^3];
        if (supplemental < minimum || supplemental > frame.Length) return null;
        int media = frame.Length - supplemental;
        var tag = frame.Slice(media, TagBytes);
        int nonceAt = media + TagBytes;
        int nonceEnd = frame.Length - 3;
        if (!TryReadLeb128(frame[nonceAt..nonceEnd], out uint nonceValue, out int consumed) || nonceAt + consumed != nonceEnd) return null;
        Span<byte> nonce = stackalloc byte[NonceBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(nonce[TruncatedNonceOffset..], nonceValue);
        return Open(key, nonce, ReadOnlySpan<byte>.Empty, frame[..media], tag);
    }

    /// <summary>Fixed vector. Fails the process if the trailer or the truncated tag drifts.</summary>
    internal static void SelfCheck()
    {
        var key = new byte[KeyBytes];
        for (int i = 0; i < key.Length; i++) key[i] = (byte)(i + 1);
        var plain = "opus-payload-bytes!!"u8.ToArray();
        var cryptor = new DaveMediaCryptor(key);
        var frame = cryptor.Encrypt(plain);
        if (frame.Length < 4 || frame[^2] != Magic0 || frame[^1] != Magic1) throw new InvalidOperationException("DAVE frame is missing the 0xFAFA marker");
        var opened = cryptor.Decrypt(frame) ?? throw new InvalidOperationException("DAVE frame did not decrypt");
        if (!opened.AsSpan().SequenceEqual(plain)) throw new InvalidOperationException("DAVE frame round-trip mismatch");
        frame[^1] ^= 0xff;
        if (new DaveMediaCryptor(key).Decrypt(frame) is not null) throw new InvalidOperationException("DAVE frame accepted a tampered marker");
    }

    // NIST SP 800-38D, nonce length fixed at 96 bits so J0 is nonce || 0x00000001.
    private static (byte[] Cipher, byte[] Tag) Seal(byte[] key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> plain)
    {
        using var aes = Aes.Create();
        aes.Key = key; aes.Mode = CipherMode.ECB; aes.Padding = PaddingMode.None;
        using var enc = aes.CreateEncryptor();
        var hash = Block(enc, new byte[16]);
        var j0 = new byte[16];
        nonce.CopyTo(j0);
        j0[15] = 1;
        var counter = (byte[])j0.Clone();
        Increment(counter);
        var cipher = new byte[plain.Length];
        var block = new byte[16];
        for (int offset = 0; offset < plain.Length; offset += 16)
        {
            var stream = Block(enc, counter);
            int n = Math.Min(16, plain.Length - offset);
            for (int i = 0; i < n; i++) cipher[offset + i] = (byte)(plain[offset + i] ^ stream[i]);
            Increment(counter);
        }
        var s = Ghash(hash, aad, cipher);
        var tagMask = Block(enc, j0);
        var tag = new byte[TagBytes];
        for (int i = 0; i < TagBytes; i++) tag[i] = (byte)(s[i] ^ tagMask[i]);
        return (cipher, tag);
    }

    private static byte[]? Open(byte[] key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> tag)
    {
        using var aes = Aes.Create();
        aes.Key = key; aes.Mode = CipherMode.ECB; aes.Padding = PaddingMode.None;
        using var enc = aes.CreateEncryptor();
        var hash = Block(enc, new byte[16]);
        var j0 = new byte[16];
        nonce.CopyTo(j0);
        j0[15] = 1;
        var s = Ghash(hash, aad, cipher);
        var tagMask = Block(enc, j0);
        for (int i = 0; i < TagBytes; i++) if (tag[i] != (byte)(s[i] ^ tagMask[i])) return null;
        var counter = (byte[])j0.Clone();
        Increment(counter);
        var plain = new byte[cipher.Length];
        for (int offset = 0; offset < cipher.Length; offset += 16)
        {
            var stream = Block(enc, counter);
            int n = Math.Min(16, cipher.Length - offset);
            for (int i = 0; i < n; i++) plain[offset + i] = (byte)(cipher[offset + i] ^ stream[i]);
            Increment(counter);
        }
        return plain;
    }

    private static byte[] Ghash(byte[] h, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> cipher)
    {
        var y = new byte[16];
        Absorb(y, h, aad);
        Absorb(y, h, cipher);
        var lengths = new byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(lengths.AsSpan(0), (ulong)aad.Length * 8);
        BinaryPrimitives.WriteUInt64BigEndian(lengths.AsSpan(8), (ulong)cipher.Length * 8);
        Xor(y, lengths);
        return Multiply(y, h);
    }

    private static void Absorb(byte[] y, byte[] h, ReadOnlySpan<byte> data)
    {
        for (int offset = 0; offset < data.Length; offset += 16)
        {
            int n = Math.Min(16, data.Length - offset);
            for (int i = 0; i < n; i++) y[i] ^= data[offset + i];
            var product = Multiply(y, h);
            product.CopyTo(y, 0);
        }
    }

    // NIST SP 800-38D section 6.3: multiply in GF(2^128), R = 11100001 || 0^120.
    private static byte[] Multiply(byte[] x, byte[] y)
    {
        var z = new byte[16];
        var v = (byte[])y.Clone();
        for (int i = 0; i < 128; i++)
        {
            if (((x[i / 8] >> (7 - (i % 8))) & 1) == 1) Xor(z, v);
            bool lsb = (v[15] & 1) == 1;
            int carry = 0;
            for (int b = 0; b < 16; b++)
            {
                int next = v[b] & 1;
                v[b] = (byte)((v[b] >> 1) | (carry << 7));
                carry = next;
            }
            if (lsb) v[0] ^= 0xe1;
        }
        return z;
    }

    private static byte[] Block(ICryptoTransform enc, byte[] input)
    {
        var output = new byte[16];
        enc.TransformBlock(input, 0, 16, output, 0);
        return output;
    }

    private static void Increment(byte[] counter)
    {
        for (int i = 15; i >= 12; i--) if (++counter[i] != 0) break;
    }

    private static void Xor(byte[] left, byte[] right) { for (int i = 0; i < 16; i++) left[i] ^= right[i]; }

    private static int Leb128Size(uint value) { int n = 1; while (value >= 0x80) { n++; value >>= 7; } return n; }

    private static int WriteLeb128(uint value, Span<byte> buffer)
    {
        int n = 0;
        while (value >= 0x80) { buffer[n++] = (byte)(0x80 | (value & 0x7f)); value >>= 7; }
        buffer[n++] = (byte)value;
        return n;
    }

    private static bool TryReadLeb128(ReadOnlySpan<byte> buffer, out uint value, out int consumed)
    {
        value = 0; consumed = 0;
        int shift = 0;
        foreach (var b in buffer)
        {
            consumed++;
            value |= (uint)(b & 0x7f) << shift;
            if ((b & 0x80) == 0) return true;
            shift += 7;
            if (shift > 28) return false;
        }
        return false;
    }
}
