// SPDX-License-Identifier: AGPL-3.0-or-later
// QoS token wire format: discord_protos.qos_token.v1.QosToken / Claims, documented by
// discord-userdoccers #629 (pages/gateway/qos-token.mdx). IDENTIFY carries the client's
// QosToken (client_provided.is_active); READY returns the gateway-derived QosToken
// (claims, signature, key_id). The payload is opaque to clients, which only store and
// resend it, so the signature is an HMAC over the claims rather than an upstream key.
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;

namespace Spacebar.Server;

internal static class GatewayQosToken
{
    // QosToken: optional ClientProvidedQosData client_provided = 1; optional DerivedQosData derived = 2.
    private const int ClientProvidedField = 1;
    private const int DerivedField = 2;
    // Claims: fixed64 user_id = 1, fixed64 issued_at = 2, bool is_staff = 3,
    // bytes auth_token_hash = 4, fixed64 expires_at = 5.
    private const int ClaimsUserId = 1;
    private const int ClaimsIssuedAt = 2;
    private const int ClaimsIsStaff = 3;
    private const int ClaimsAuthTokenHash = 4;
    private const int ClaimsExpiresAt = 5;
    // The derived token is cached client-side; keep the claims valid for a day.
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    // No configuration or key infrastructure is required to fill the field. The signature is
    // never checked by this gateway, so a per-process key is sufficient and nothing weaker is
    // committed to the repository.
    private static readonly byte[] SigningKey = RandomNumberGenerator.GetBytes(32);
    private static readonly uint KeyId = BitConverter.ToUInt32(SHA256.HashData(SigningKey), 0);

    // QosToken.client_provided.is_active from IDENTIFY. Malformed or absent tokens are ignored:
    // the field is optional telemetry and must never fail an otherwise valid IDENTIFY.
    internal static bool? ClientProvidedActive(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        try
        {
            var outer = new CodedInputStream(Convert.FromBase64String(token));
            bool? active = null;
            uint tag;
            while ((tag = outer.ReadTag()) != 0)
            {
                if (WireFormat.GetTagFieldNumber(tag) == ClientProvidedField && WireFormat.GetTagWireType(tag) == WireFormat.WireType.LengthDelimited)
                {
                    var inner = new CodedInputStream(outer.ReadBytes().ToByteArray());
                    uint field;
                    while ((field = inner.ReadTag()) != 0)
                    {
                        if (WireFormat.GetTagFieldNumber(field) == 1 && WireFormat.GetTagWireType(field) == WireFormat.WireType.Varint) active = inner.ReadBool();
                        else inner.SkipLastField();
                    }
                }
                else outer.SkipLastField();
            }
            return active;
        }
        catch (Exception error) when (error is FormatException or InvalidProtocolBufferException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    // Ready.d.qos_token: QosToken { derived { claims, signature, key_id } }.
    internal static string Derive(long userId, bool isStaff, string authToken, DateTimeOffset now)
    {
        byte[] claims;
        using (var buffer = new MemoryStream())
        {
            using var output = new CodedOutputStream(buffer);
            output.WriteTag(ClaimsUserId, WireFormat.WireType.Fixed64);
            output.WriteFixed64((ulong)userId);
            output.WriteTag(ClaimsIssuedAt, WireFormat.WireType.Fixed64);
            output.WriteFixed64((ulong)now.ToUnixTimeMilliseconds());
            output.WriteTag(ClaimsIsStaff, WireFormat.WireType.Varint);
            output.WriteBool(isStaff);
            output.WriteTag(ClaimsAuthTokenHash, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(SHA256.HashData(Encoding.UTF8.GetBytes(authToken))));
            output.WriteTag(ClaimsExpiresAt, WireFormat.WireType.Fixed64);
            output.WriteFixed64((ulong)now.Add(Lifetime).ToUnixTimeMilliseconds());
            output.Flush();
            claims = buffer.ToArray();
        }

        byte[] derived;
        using (var buffer = new MemoryStream())
        {
            using var output = new CodedOutputStream(buffer);
            output.WriteTag(1, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(claims));
            output.WriteTag(2, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(HMACSHA256.HashData(SigningKey, claims)));
            output.WriteTag(3, WireFormat.WireType.Varint);
            output.WriteUInt32(KeyId);
            output.Flush();
            derived = buffer.ToArray();
        }

        using var token = new MemoryStream();
        using (var output = new CodedOutputStream(token))
        {
            output.WriteTag(DerivedField, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(derived));
            output.Flush();
        }
        return Convert.ToBase64String(token.ToArray());
    }
}
