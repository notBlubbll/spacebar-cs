// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Formats.Cbor;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private static class WebAuthnKeys
    {
        // The native handler verifies COSE keys. Keep the durable representation compatible with upstream PEMs.
        internal static byte[]? FromPem(string pem)
        {
            if (!PemEncoding.TryFind(pem, out var fields) || !pem.AsSpan(fields.Label).SequenceEqual("PUBLIC KEY")) return null;
            try
            {
                var der = Convert.FromBase64String(pem[fields.Base64Data]);
                var key = PublicKey.CreateFromSubjectPublicKeyInfo(der, out int read);
                if (read != der.Length) return null;
                var writer = new CborWriter(CborConformanceMode.Ctap2Canonical);
                void Integer(int label, int value) { writer.WriteInt32(label); writer.WriteInt32(value); }
                void Bytes(int label, byte[] value) { writer.WriteInt32(label); writer.WriteByteString(value); }
                using var ec = key.GetECDsaPublicKey();
                if (ec is not null)
                {
                    var p = ec.ExportParameters(false);
                    var (curve, algorithm) = p.Curve.Oid.Value switch {
                        "1.2.840.10045.3.1.7" => (1, -7), "1.3.132.0.34" => (2, -35), "1.3.132.0.35" => (3, -36), _ => (0, 0)
                    };
                    if (curve == 0) return null;
                    writer.WriteStartMap(5);
                    Integer(1, 2); Integer(3, algorithm); Integer(-1, curve); Bytes(-2, p.Q.X!); Bytes(-3, p.Q.Y!);
                }
                else
                {
                    using var rsa = key.GetRSAPublicKey();
                    if (rsa is null || rsa.KeySize < 2048) return null;
                    var p = rsa.ExportParameters(false);
                    writer.WriteStartMap(4);
                    Integer(1, 3); Integer(3, -257); Bytes(-1, p.Modulus!); Bytes(-2, p.Exponent!);
                }
                writer.WriteEndMap();
                return writer.Encode();
            }
            catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException) { return null; }
        }

        internal static string? ToPem(byte[] cose)
        {
            var reader = new CborReader(cose, CborConformanceMode.Ctap2Canonical);
            try
            {
                reader.ReadStartMap();
                int Integer(int label)
                {
                    if (reader.ReadInt32() != label) throw new FormatException();
                    return reader.ReadInt32();
                }
                byte[] Bytes(int label)
                {
                    if (reader.ReadInt32() != label) throw new FormatException();
                    return reader.ReadByteString();
                }
                int type = Integer(1), algorithm = Integer(3);
                if (reader.PeekState() == CborReaderState.UnsignedInteger)
                {
                    if (reader.ReadInt32() != 4) return null;
                    reader.SkipValue(); // Optional key_ops already validated by Identity's COSE parser.
                }
                string pem;
                if (type == 2 && algorithm == -7 && Integer(-1) == 1)
                {
                    using var ec = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new() { X = Bytes(-2), Y = Bytes(-3) } });
                    pem = ec.ExportSubjectPublicKeyInfoPem();
                }
                else if (type == 3 && algorithm == -257)
                {
                    using var rsa = RSA.Create(new RSAParameters { Modulus = Bytes(-1), Exponent = Bytes(-2) });
                    if (rsa.KeySize < 2048) return null;
                    pem = rsa.ExportSubjectPublicKeyInfoPem();
                }
                else return null;
                reader.ReadEndMap();
                return reader.BytesRemaining == 0 ? pem : null;
            }
            catch (Exception e) when (e is CborContentException or InvalidOperationException or FormatException or CryptographicException or ArgumentException) { return null; }
        }
    }
}
