// SPDX-License-Identifier: AGPL-3.0-or-later
// Local OpenID4VP / mDL age seam. Ported from discord-oss e9d908f3
// api/util/utility/googleWalletAge.ts (challenge, session transcript, DCQL request, age rules)
// and the @auth0/mdl checks that file calls: COSE_Sign1 issuer auth, device authentication
// over the OpenID4VP session transcript, IssuerSignedItem SHA-256 digests, and age_over_*/birth_date.
// No network call is made. Certificate and key paths come from configuration; the optional local
// presenter (Spacebar:GoogleWallet:LocalStub) mints a credential with the configured issuer key
// so tests can exercise the same verifier. That presenter is a backdoor if left enabled.
using System.Formats.Cbor;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Spacebar.Server;

internal static class WalletAge
{
    internal sealed class UnavailableException(string message) : Exception(message);
    internal sealed class RejectedException(string message) : Exception(message);

    internal readonly record struct Session(string Protocol, string Request, string Nonce);

    private const string Protocol = "openid4vp-v1-signed";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private const int ChallengeCap = 1000;

    private static readonly (string Id, string DocType, string Namespace)[] Documents =
    [
        ("mdl", "org.iso.18013.5.1.mDL", "org.iso.18013.5.1"),
        ("photo_id", "org.iso.23220.photoid.1", "org.iso.23220.1"),
        ("google_id", "com.google.wallet.idcard.1", "org.iso.18013.5.1"),
    ];

    private sealed class Challenge(string nonce, DateTimeOffset expires, string origin, int minimum, ECDiffieHellman key, byte[] thumbprint) : IDisposable
    {
        internal string Nonce = nonce;
        internal DateTimeOffset Expires = expires;
        internal string Origin = origin;
        internal int Minimum = minimum;
        internal ECDiffieHellman Key = key;
        internal byte[] Thumbprint = thumbprint;
        public void Dispose() => Key.Dispose();
    }

    private static readonly Lock Gate = new();
    private static readonly Dictionary<long, Challenge> Challenges = [];

    internal static Session Begin(long violationId, int minimum, string origin, string signingKeyPath, string certificatesPath, string metadata)
    {
        if (violationId <= 0 || string.IsNullOrEmpty(origin)) throw new UnavailableException("Wallet verification is unavailable");
        if (minimum is < 1 or > 99) throw new UnavailableException("Invalid age threshold");
        List<X509Certificate2> chain;
        try { chain = ReadCerts(certificatesPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { throw new UnavailableException("Missing verifier or issuer certificates"); }
        var leaf = chain[0];
        ECDsa signing;
        try { signing = LoadMatchingKey(signingKeyPath, leaf); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { throw new UnavailableException("Invalid verifier certificate"); }
        var now = DateTimeOffset.UtcNow;
        if (now < leaf.NotBefore.ToUniversalTime() || now > leaf.NotAfter.ToUniversalTime())
        {
            signing.Dispose();
            throw new UnavailableException("Invalid verifier certificate");
        }
        var encryption = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        try
        {
            var jwk = PublicJwk(encryption);
            var thumbprint = JwkThumbprint(jwk.X, jwk.Y);
            var nonce = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            var jwt = SignRequest(signing, leaf, chain, origin, metadata, nonce, minimum, jwk, now);
            lock (Gate)
            {
                Prune(now);
                if (Challenges.Count >= ChallengeCap && !Challenges.ContainsKey(violationId)) throw new UnavailableException("Wallet verification is busy");
                if (Challenges.Remove(violationId, out var previous)) previous.Dispose();
                Challenges[violationId] = new(nonce, now.Add(Lifetime), origin, minimum, encryption, thumbprint);
                encryption = null!;
            }
            return new(Protocol, jwt, nonce);
        }
        finally
        {
            signing.Dispose();
            encryption?.Dispose();
            foreach (var cert in chain) cert.Dispose();
        }
    }

    internal static string Present(long violationId, string? nonce, JsonElement stub, int minimum, string issuerKeyPath, string issuerCertPath)
    {
        if (!stub.TryGetProperty("doc", out var docEl) || docEl.ValueKind != JsonValueKind.String) throw new RejectedException("Invalid wallet presentation");
        var doc = docEl.GetString();
        var requested = Documents.FirstOrDefault(d => d.Id == doc);
        if (requested.Id is null) throw new RejectedException("Invalid wallet presentation");
        var tamper = stub.TryGetProperty("tamper", out var tamperEl) && tamperEl.ValueKind == JsonValueKind.String ? tamperEl.GetString() : null;
        bool? ageOver = stub.TryGetProperty("age_over", out var ageEl) && ageEl.ValueKind is JsonValueKind.True or JsonValueKind.False ? ageEl.GetBoolean() : null;
        string? birth = stub.TryGetProperty("birth_date", out var birthEl) && birthEl.ValueKind == JsonValueKind.String ? birthEl.GetString() : null;
        if (ageOver is null && birth is null) throw new RejectedException("Age claim is missing");
        Challenge? challenge;
        lock (Gate) Challenges.TryGetValue(violationId, out challenge);
        if (challenge is null || nonce != challenge.Nonce || challenge.Expires <= DateTimeOffset.UtcNow || challenge.Minimum != minimum)
            throw new RejectedException("Wallet request expired");
        List<X509Certificate2> roots;
        try { roots = ReadCerts(issuerCertPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { throw new RejectedException("Invalid wallet presentation"); }
        var leaf = roots[0];
        ECDsa? issuer = null;
        try { issuer = LoadMatchingKey(issuerKeyPath, leaf); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or UnavailableException) { throw new RejectedException("Invalid wallet presentation"); }
        if (issuer is null) throw new RejectedException("Invalid wallet presentation");
        using var device = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        try
        {
            var itemName = ageOver is not null ? "age_over_" + minimum.ToString(CultureInfo.InvariantCulture) : "birth_date";
            var random = RandomNumberGenerator.GetBytes(16);
            if (tamper == "digest") random[0] ^= 0xFF;
            var item = ageOver is bool disclosed
                ? IssuerItem(0, itemName, w => w.WriteBoolean(disclosed), random)
                : IssuerItem(0, itemName, w => { w.WriteTag((CborTag)1004); w.WriteTextString(birth!); }, random);
            var digest = SHA256.HashData(item);
            if (tamper == "digest")
            {
                random[0] ^= 0xFF;
                item = ageOver is bool flipped
                    ? IssuerItem(0, itemName, w => w.WriteBoolean(flipped), random)
                    : IssuerItem(0, itemName, w => { w.WriteTag((CborTag)1004); w.WriteTextString(birth!); }, random);
            }
            var mso = Mso(requested.DocType, requested.Namespace, digest, device, DateTimeOffset.UtcNow);
            var issuerSig = SignCose(issuer, mso, leaf.RawData, embedPayload: true);
            if (tamper == "issuer") issuerSig.Signature[0] ^= 0xFF;
            var transcript = SessionTranscript(challenge.Origin, challenge.Nonce, challenge.Thumbprint);
            var deviceAuth = DeviceAuthentication(transcript, requested.DocType);
            var deviceSig = SignCose(device, deviceAuth, null, embedPayload: false);
            if (tamper == "device") deviceSig.Signature[0] ^= 0xFF;
            var response = DeviceResponse(requested.DocType, requested.Namespace, item, issuerSig, deviceSig);
            var token = WebEncoders.Base64UrlEncode(response);
            var plaintext = Encoding.UTF8.GetBytes("{\"vp_token\":{\"" + requested.Id + "\":[\"" + token + "\"]}}");
            return Encrypt(plaintext, challenge.Key);
        }
        finally
        {
            issuer?.Dispose();
            foreach (var cert in roots) cert.Dispose();
        }
    }

    internal static bool Verify(long violationId, string? nonce, string? response, int minimum, string issuerRootsPath)
    {
        Challenge? challenge;
        lock (Gate)
        {
            if (!Challenges.Remove(violationId, out challenge)) challenge = null;
        }
        try
        {
            if (challenge is null || nonce != challenge.Nonce || challenge.Expires <= DateTimeOffset.UtcNow || challenge.Minimum != minimum)
                throw new RejectedException("Wallet request expired");
            if (response is not { Length: > 0 and <= 65536 }) throw new RejectedException("Invalid wallet response");
            byte[] plaintext;
            try { plaintext = Decrypt(response, challenge.Key); }
            catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException or InvalidOperationException)
            { throw new RejectedException("Invalid wallet response"); }
            JsonDocument json;
            try { json = JsonDocument.Parse(plaintext); }
            catch (JsonException) { throw new RejectedException("Invalid wallet response"); }
            using (json)
            {
                if (!json.RootElement.TryGetProperty("vp_token", out var vp) || vp.ValueKind != JsonValueKind.Object)
                    throw new RejectedException("Expected one wallet credential");
                string? id = null; string? token = null; var count = 0;
                foreach (var entry in vp.EnumerateObject())
                {
                    count++;
                    id = entry.Name;
                    if (entry.Value.ValueKind != JsonValueKind.Array || entry.Value.GetArrayLength() != 1 || entry.Value[0].ValueKind != JsonValueKind.String)
                        throw new RejectedException("Invalid wallet presentation");
                    token = entry.Value[0].GetString();
                }
                if (count != 1 || id is null || token is null || !TokenText(token)) throw new RejectedException("Invalid wallet presentation");
                var requested = Documents.FirstOrDefault(d => d.Id == id);
                if (requested.Id is null) throw new RejectedException("Invalid wallet presentation");
                byte[] encoded;
                try { encoded = WebEncoders.Base64UrlDecode(token); }
                catch (FormatException) { throw new RejectedException("Invalid wallet presentation"); }
                List<X509Certificate2> roots;
                try { roots = ReadCerts(issuerRootsPath); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { throw new RejectedException("Unexpected wallet document type"); }
                try
                {
                    var claims = VerifyMdoc(encoded, SessionTranscript(challenge.Origin, challenge.Nonce, challenge.Thumbprint), roots, requested.DocType, requested.Namespace);
                    return MeetsAge(claims, challenge.Minimum);
                }
                finally { foreach (var cert in roots) cert.Dispose(); }
            }
        }
        finally { challenge?.Dispose(); }
    }

    private static void Prune(DateTimeOffset now)
    {
        foreach (var (id, challenge) in Challenges.ToArray())
            if (challenge.Expires <= now && Challenges.Remove(id, out var removed)) removed.Dispose();
    }

    private static string SignRequest(ECDsa key, X509Certificate2 leaf, List<X509Certificate2> chain, string origin, string metadata, string nonce, int minimum, (string X, string Y) jwk, DateTimeOffset now)
    {
        var client = "x509_hash:" + WebEncoders.Base64UrlEncode(SHA256.HashData(leaf.RawData));
        var credentials = Documents.Select(doc => new
        {
            id = doc.Id,
            format = "mso_mdoc",
            meta = new { doctype_value = doc.DocType },
            claims = new object[]
            {
                new { id = "age", path = new[] { doc.Namespace, "age_over_" + minimum.ToString(CultureInfo.InvariantCulture) }, intent_to_retain = false },
                new { id = "dob", path = new[] { doc.Namespace, "birth_date" }, intent_to_retain = false },
            },
            claim_sets = new[] { new[] { "age" }, new[] { "dob" } },
        }).ToArray();
        var payload = JsonSerializer.Serialize(new
        {
            client_id = client,
            expected_origins = new[] { origin },
            response_type = "vp_token",
            response_mode = "dc_api.jwt",
            nonce,
            dcql_query = new { credentials, credential_sets = new[] { new { options = credentials.Select(c => new[] { c.id }).ToArray() } } },
            client_metadata = new
            {
                jwks = new { keys = new[] { new { kty = "EC", crv = "P-256", x = jwk.X, y = jwk.Y, use = "enc", alg = "ECDH-ES", kid = "age" } } },
                encrypted_response_enc_values_supported = new[] { "A128GCM" },
                vp_formats_supported = new { mso_mdoc = new { deviceauth_alg_values = new[] { -7 }, issuerauth_alg_values = new[] { -7 } } },
                gw_rp_metadata_bytes = metadata,
            },
            iat = now.ToUnixTimeSeconds(),
            exp = now.Add(Lifetime).ToUnixTimeSeconds(),
        });
        var header = JsonSerializer.Serialize(new
        {
            alg = "ES256",
            typ = "oauth-authz-req+jwt",
            x5c = chain.Select(cert => Convert.ToBase64String(cert.RawData)).ToArray(),
        });
        var input = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(header)) + "." + WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(payload));
        var signature = key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return input + "." + WebEncoders.Base64UrlEncode(signature);
    }

    private static (string X, string Y) PublicJwk(ECDiffieHellman key)
    {
        var point = key.ExportParameters(false).Q;
        return (WebEncoders.Base64UrlEncode(Pad32(point.X)), WebEncoders.Base64UrlEncode(Pad32(point.Y)));
    }

    private static byte[] JwkThumbprint(string x, string y)
    {
        var canonical = "{\"crv\":\"P-256\",\"kty\":\"EC\",\"x\":\"" + x + "\",\"y\":\"" + y + "\"}";
        return SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
    }

    private static byte[] SessionTranscript(string origin, string nonce, byte[] thumbprint)
    {
        var handoverInput = Writer();
        handoverInput.WriteStartArray(3);
        handoverInput.WriteTextString(origin);
        handoverInput.WriteTextString(nonce);
        handoverInput.WriteByteString(thumbprint);
        handoverInput.WriteEndArray();
        var handover = SHA256.HashData(handoverInput.Encode());
        var inner = Writer();
        inner.WriteStartArray(3);
        inner.WriteNull();
        inner.WriteNull();
        inner.WriteStartArray(2);
        inner.WriteTextString("OpenID4VPDCAPIHandover");
        inner.WriteByteString(handover);
        inner.WriteEndArray();
        inner.WriteEndArray();
        return Tag24(inner.Encode());
    }

    private static byte[] DeviceAuthentication(byte[] sessionTranscript, string docType)
    {
        var innerSession = UnwrapTag24(sessionTranscript);
        var namespaces = Tag24(EmptyMap());
        var inner = Writer();
        inner.WriteStartArray(4);
        inner.WriteTextString("DeviceAuthentication");
        inner.WriteEncodedValue(innerSession);
        inner.WriteTextString(docType);
        inner.WriteEncodedValue(namespaces);
        inner.WriteEndArray();
        return Tag24(inner.Encode());
    }

    private static byte[] IssuerItem(int digestId, string name, Action<CborWriter> value, byte[] random)
    {
        var inner = Writer();
        inner.WriteStartMap(4);
        inner.WriteTextString("digestID");
        inner.WriteInt32(digestId);
        inner.WriteTextString("elementIdentifier");
        inner.WriteTextString(name);
        inner.WriteTextString("elementValue");
        value(inner);
        inner.WriteTextString("random");
        inner.WriteByteString(random);
        inner.WriteEndMap();
        return Tag24(inner.Encode());
    }

    private static byte[] Mso(string docType, string ns, byte[] digest, ECDsa device, DateTimeOffset now)
    {
        var point = device.ExportParameters(false).Q;
        var inner = Writer();
        inner.WriteStartMap(6);
        inner.WriteTextString("version"); inner.WriteTextString("1.0");
        inner.WriteTextString("digestAlgorithm"); inner.WriteTextString("SHA-256");
        inner.WriteTextString("docType"); inner.WriteTextString(docType);
        inner.WriteTextString("valueDigests");
        inner.WriteStartMap(1);
        inner.WriteTextString(ns);
        inner.WriteStartMap(1);
        inner.WriteInt32(0);
        inner.WriteByteString(digest);
        inner.WriteEndMap();
        inner.WriteEndMap();
        inner.WriteTextString("deviceKeyInfo");
        inner.WriteStartMap(1);
        inner.WriteTextString("deviceKey");
        WriteCoseKey(inner, Pad32(point.X), Pad32(point.Y));
        inner.WriteEndMap();
        inner.WriteTextString("validityInfo");
        inner.WriteStartMap(3);
        inner.WriteTextString("signed"); WriteEpoch(inner, now);
        inner.WriteTextString("validFrom"); WriteEpoch(inner, now.AddMinutes(-1));
        inner.WriteTextString("validUntil"); WriteEpoch(inner, now.AddDays(1));
        inner.WriteEndMap();
        inner.WriteEndMap();
        return Tag24(inner.Encode());
    }

    private static void WriteCoseKey(CborWriter writer, byte[] x, byte[] y)
    {
        writer.WriteStartMap(5);
        writer.WriteInt32(1); writer.WriteInt32(2);
        writer.WriteInt32(3); writer.WriteInt32(-7);
        writer.WriteInt32(-1); writer.WriteInt32(1);
        writer.WriteInt32(-2); writer.WriteByteString(x);
        writer.WriteInt32(-3); writer.WriteByteString(y);
        writer.WriteEndMap();
    }

    private static void WriteEpoch(CborWriter writer, DateTimeOffset when)
    {
        writer.WriteTag(CborTag.UnixTimeSeconds);
        writer.WriteInt64(when.ToUnixTimeSeconds());
    }

    private readonly record struct Cose(byte[] Protected, byte[]? Payload, byte[] Signature, byte[]? Certificate);

    private static Cose SignCose(ECDsa key, byte[] payload, byte[]? certificate, bool embedPayload)
    {
        var protectedHeader = ProtectedAlg();
        var signature = key.SignData(SigStructure(protectedHeader, payload), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return new(protectedHeader, embedPayload ? payload : null, signature, certificate);
    }

    private static byte[] ProtectedAlg()
    {
        var writer = Writer();
        writer.WriteStartMap(1);
        writer.WriteInt32(1);
        writer.WriteInt32(-7);
        writer.WriteEndMap();
        return writer.Encode();
    }

    private static byte[] SigStructure(byte[] protectedHeader, byte[] payload)
    {
        var writer = Writer();
        writer.WriteStartArray(4);
        writer.WriteTextString("Signature1");
        writer.WriteByteString(protectedHeader);
        writer.WriteByteString([]);
        writer.WriteByteString(payload);
        writer.WriteEndArray();
        return writer.Encode();
    }

    private static void WriteCose(CborWriter writer, Cose cose)
    {
        writer.WriteStartArray(4);
        writer.WriteByteString(cose.Protected);
        writer.WriteStartMap(cose.Certificate is null ? 0 : 1);
        if (cose.Certificate is not null)
        {
            writer.WriteInt32(33);
            writer.WriteByteString(cose.Certificate);
        }
        writer.WriteEndMap();
        if (cose.Payload is null) writer.WriteNull(); else writer.WriteByteString(cose.Payload);
        writer.WriteByteString(cose.Signature);
        writer.WriteEndArray();
    }

    private static byte[] DeviceResponse(string docType, string ns, byte[] item, Cose issuer, Cose device)
    {
        var writer = Writer();
        writer.WriteStartMap(3);
        writer.WriteTextString("version"); writer.WriteTextString("1.0");
        writer.WriteTextString("documents");
        writer.WriteStartArray(1);
        writer.WriteStartMap(3);
        writer.WriteTextString("docType"); writer.WriteTextString(docType);
        writer.WriteTextString("issuerSigned");
        writer.WriteStartMap(2);
        writer.WriteTextString("nameSpaces");
        writer.WriteStartMap(1);
        writer.WriteTextString(ns);
        writer.WriteStartArray(1);
        writer.WriteEncodedValue(item);
        writer.WriteEndArray();
        writer.WriteEndMap();
        writer.WriteTextString("issuerAuth");
        WriteCose(writer, issuer);
        writer.WriteEndMap();
        writer.WriteTextString("deviceSigned");
        writer.WriteStartMap(2);
        writer.WriteTextString("nameSpaces");
        writer.WriteEncodedValue(Tag24(EmptyMap()));
        writer.WriteTextString("deviceAuth");
        writer.WriteStartMap(1);
        writer.WriteTextString("deviceSignature");
        WriteCose(writer, device);
        writer.WriteEndMap();
        writer.WriteEndMap();
        writer.WriteEndMap();
        writer.WriteEndArray();
        writer.WriteTextString("status"); writer.WriteInt32(0);
        writer.WriteEndMap();
        return writer.Encode();
    }

    private static Dictionary<string, CborNode> VerifyMdoc(byte[] encoded, byte[] transcript, List<X509Certificate2> roots, string docType, string ns)
    {
        var reader = new CborReader(encoded, CborConformanceMode.Lax);
        var root = ReadNode(reader, encoded);
        if (reader.BytesRemaining != 0) throw new RejectedException("Unexpected wallet document type");
        var map = Map(root);
        if (Text(Field(map, "version")) != "1.0" || Int(Field(map, "status")) != 0) throw new RejectedException("Unexpected wallet document type");
        var documents = Array(Field(map, "documents"));
        if (documents.Count != 1) throw new RejectedException("Unexpected wallet document type");
        var document = Map(documents[0]);
        if (Text(Field(document, "docType")) != docType) throw new RejectedException("Unexpected wallet document type");
        var issuerSigned = Map(Field(document, "issuerSigned"));
        var names = Map(Field(issuerSigned, "nameSpaces"));
        if (!names.TryGetValue("text:" + ns, out var itemsNode)) throw new RejectedException("Age claim is missing");
        var cose = ReadCose(Field(issuerSigned, "issuerAuth"));
        if (cose.Payload is null || cose.Certificate is null || !Alg256(cose.Protected)) throw new RejectedException("Unexpected wallet document type");
        X509Certificate2 leaf;
        try { leaf = X509CertificateLoader.LoadCertificate(cose.Certificate); }
        catch (CryptographicException) { throw new RejectedException("Unexpected wallet document type"); }
        using (leaf)
        {
            if (!Trusted(leaf, roots) || !HasCountry(leaf)) throw new RejectedException("Unexpected wallet document type");
            using var publicKey = leaf.GetECDsaPublicKey() ?? throw new RejectedException("Unexpected wallet document type");
            if (!publicKey.VerifyData(SigStructure(cose.Protected, cose.Payload), cose.Signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                throw new RejectedException("Unexpected wallet document type");
            var mso = Map(ParseEmbedded(cose.Payload));
            if (Text(Field(mso, "docType")) != docType || Text(Field(mso, "version")) != "1.0" || Text(Field(mso, "digestAlgorithm")) != "SHA-256")
                throw new RejectedException("Unexpected wallet document type");
            if (!Within(Field(mso, "validityInfo"), leaf)) throw new RejectedException("Unexpected wallet document type");
            using var deviceKey = CoseKey(Field(Map(Field(mso, "deviceKeyInfo")), "deviceKey"));
            var digests = DigestMap(Field(Map(Field(mso, "valueDigests")), ns));
            var claims = new Dictionary<string, CborNode>(StringComparer.Ordinal);
            foreach (var item in Array(itemsNode))
            {
                var raw = item.Raw ?? throw new RejectedException("Age claim is missing");
                var hash = SHA256.HashData(raw);
                var decoded = Map(ParseEmbedded(UnwrapTag24(raw)));
                var id = Int(Field(decoded, "digestID"));
                if (!digests.TryGetValue(id, out var expected) || !expected.AsSpan().SequenceEqual(hash)) throw new RejectedException("Age claim is missing");
                claims[Text(Field(decoded, "elementIdentifier"))] = Field(decoded, "elementValue");
            }
            var deviceSigned = Map(Field(document, "deviceSigned"));
            var deviceAuth = Map(Field(deviceSigned, "deviceAuth"));
            var deviceSig = ReadCose(Field(deviceAuth, "deviceSignature"));
            if (deviceSig.Payload is not null || !Alg256(deviceSig.Protected)) throw new RejectedException("Unexpected wallet document type");
            var authentication = DeviceAuthentication(transcript, docType);
            if (!deviceKey.VerifyData(SigStructure(deviceSig.Protected, authentication), deviceSig.Signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                throw new RejectedException("Unexpected wallet document type");
            return claims;
        }
    }

    private static bool MeetsAge(Dictionary<string, CborNode> claims, int minimum)
    {
        var key = "age_over_" + minimum.ToString(CultureInfo.InvariantCulture);
        if (claims.TryGetValue(key, out var disclosed))
        {
            if (disclosed.Kind != NodeKind.Bool) throw new RejectedException("Age claim is missing");
            return disclosed.Bool;
        }
        if (!claims.TryGetValue("birth_date", out var raw)) throw new RejectedException("Age claim is missing");
        var text = BirthText(raw);
        if (text is null || !DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new RejectedException("Invalid birth date");
        if (date > DateOnly.FromDateTime(DateTime.UtcNow)) throw new RejectedException("Invalid birth date");
        try { date = date.AddYears(minimum); }
        catch (ArgumentOutOfRangeException) { throw new RejectedException("Invalid birth date"); }
        return date <= DateOnly.FromDateTime(DateTime.UtcNow);
    }

    private static string? BirthText(CborNode node)
    {
        if (node.Kind == NodeKind.Text && node.Text is { Length: 10 }) return node.Text;
        if (node.Kind == NodeKind.Tag && node.Tag is (CborTag)1004 or CborTag.DateTimeString && node.Child?.Kind == NodeKind.Text) return node.Child.Text;
        return null;
    }

    private static bool Within(CborNode validity, X509Certificate2 leaf)
    {
        var map = Map(validity);
        if (!Epoch(Field(map, "signed"), out var signed) || !Epoch(Field(map, "validFrom"), out var from) || !Epoch(Field(map, "validUntil"), out var until)) return false;
        var now = DateTimeOffset.UtcNow;
        if (now < from || now > until) return false;
        var notBefore = new DateTimeOffset(leaf.NotBefore.ToUniversalTime());
        var notAfter = new DateTimeOffset(leaf.NotAfter.ToUniversalTime());
        return signed >= notBefore && signed <= notAfter;
    }

    private static bool Epoch(CborNode node, out DateTimeOffset when)
    {
        when = default;
        if (node.Kind != NodeKind.Tag || node.Child is null) return false;
        if (node.Tag == CborTag.UnixTimeSeconds && node.Child.Kind == NodeKind.Int)
        {
            when = DateTimeOffset.FromUnixTimeSeconds(node.Child.Int);
            return true;
        }
        if (node.Tag == CborTag.DateTimeString && node.Child.Kind == NodeKind.Text && DateTimeOffset.TryParse(node.Child.Text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out when))
            return true;
        return false;
    }

    private static bool Trusted(X509Certificate2 leaf, List<X509Certificate2> roots)
    {
        var now = DateTime.UtcNow;
        if (now < leaf.NotBefore.ToUniversalTime() || now > leaf.NotAfter.ToUniversalTime()) return false;
        foreach (var root in roots)
            if (root.RawData.AsSpan().SequenceEqual(leaf.RawData)) return true;
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        foreach (var root in roots) chain.ChainPolicy.CustomTrustStore.Add(root);
        return chain.Build(leaf);
    }

    private static bool HasCountry(X509Certificate2 cert)
    {
        foreach (var dn in new[] { cert.SubjectName, cert.IssuerName })
            foreach (var name in dn.EnumerateRelativeDistinguishedNames())
                if (name.GetSingleElementType().Value == "2.5.4.6") return true;
        return false;
    }

    private static ECDsa CoseKey(CborNode node)
    {
        var map = Map(node);
        if (Int(Field(map, 1)) != 2 || Int(Field(map, -1)) != 1) throw new RejectedException("Unexpected wallet document type");
        var x = Bytes(Field(map, -2));
        var y = Bytes(Field(map, -3));
        return ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = Pad32(x), Y = Pad32(y) } });
    }

    private static Dictionary<long, byte[]> DigestMap(CborNode node)
    {
        var result = new Dictionary<long, byte[]>();
        foreach (var (key, value) in Map(node))
        {
            if (!key.StartsWith("int:", StringComparison.Ordinal) || !long.TryParse(key[4..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                throw new RejectedException("Unexpected wallet document type");
            result[id] = Bytes(value);
        }
        return result;
    }

    private static Cose ReadCose(CborNode node)
    {
        var items = Array(node);
        if (items.Count != 4 || items[0].Kind != NodeKind.Bytes || items[1].Kind != NodeKind.Map || items[3].Kind != NodeKind.Bytes)
            throw new RejectedException("Unexpected wallet document type");
        byte[]? certificate = null;
        var unprotected = Map(items[1]);
        if (unprotected.TryGetValue("int:33", out var chain))
        {
            if (chain.Kind == NodeKind.Bytes) certificate = chain.Bytes;
            else if (chain.Kind == NodeKind.Array && Array(chain) is { Count: > 0 } certs && certs[0].Kind == NodeKind.Bytes) certificate = certs[0].Bytes;
        }
        byte[]? payload = items[2].Kind switch
        {
            NodeKind.Null => null,
            NodeKind.Bytes => items[2].Bytes,
            _ => throw new RejectedException("Unexpected wallet document type"),
        };
        return new(items[0].Bytes!, payload, items[3].Bytes!, certificate);
    }

    private static bool Alg256(byte[] protectedHeader)
    {
        var reader = new CborReader(protectedHeader, CborConformanceMode.Lax);
        var map = Map(ReadNode(reader, protectedHeader));
        return Int(Field(map, 1)) == -7;
    }

    private enum NodeKind { Null, Bool, Int, Text, Bytes, Array, Map, Tag }
    private sealed class CborNode
    {
        internal NodeKind Kind;
        internal bool Bool;
        internal long Int;
        internal string? Text;
        internal byte[]? Bytes;
        internal List<CborNode>? Items;
        internal Dictionary<string, CborNode>? Fields;
        internal CborTag Tag;
        internal CborNode? Child;
        internal byte[]? Raw;
    }

    private static CborNode ReadNode(CborReader reader, byte[] source)
    {
        int start = source.Length - reader.BytesRemaining;
        var node = ReadValue(reader, source);
        int end = source.Length - reader.BytesRemaining;
        node.Raw = source[start..end];
        return node;
    }

    private static CborNode ReadValue(CborReader reader, byte[] source) => reader.PeekState() switch
    {
        CborReaderState.Null => ReadNullNode(reader),
        CborReaderState.Boolean => new() { Kind = NodeKind.Bool, Bool = reader.ReadBoolean() },
        CborReaderState.UnsignedInteger or CborReaderState.NegativeInteger => new() { Kind = NodeKind.Int, Int = reader.ReadInt64() },
        CborReaderState.TextString => new() { Kind = NodeKind.Text, Text = reader.ReadTextString() },
        CborReaderState.ByteString => new() { Kind = NodeKind.Bytes, Bytes = reader.ReadByteString() },
        CborReaderState.StartArray => ReadArray(reader, source),
        CborReaderState.StartMap => ReadMap(reader, source),
        CborReaderState.Tag => ReadTag(reader, source),
        _ => throw new RejectedException("Unexpected wallet document type"),
    };

    private static CborNode ReadNullNode(CborReader reader)
    {
        reader.ReadNull();
        return new() { Kind = NodeKind.Null };
    }

    private static CborNode ReadArray(CborReader reader, byte[] source)
    {
        int? length = reader.ReadStartArray();
        var items = new List<CborNode>();
        while (reader.PeekState() != CborReaderState.EndArray) items.Add(ReadNode(reader, source));
        reader.ReadEndArray();
        if (length is int expected && expected != items.Count) throw new RejectedException("Unexpected wallet document type");
        return new() { Kind = NodeKind.Array, Items = items };
    }

    private static CborNode ReadMap(CborReader reader, byte[] source)
    {
        reader.ReadStartMap();
        var fields = new Dictionary<string, CborNode>(StringComparer.Ordinal);
        while (reader.PeekState() != CborReaderState.EndMap)
        {
            var key = ReadValue(reader, source);
            var value = ReadNode(reader, source);
            fields[key.Kind switch
            {
                NodeKind.Text => "text:" + key.Text,
                NodeKind.Int => "int:" + key.Int.ToString(CultureInfo.InvariantCulture),
                _ => throw new RejectedException("Unexpected wallet document type"),
            }] = value;
        }
        reader.ReadEndMap();
        return new() { Kind = NodeKind.Map, Fields = fields };
    }

    private static CborNode ReadTag(CborReader reader, byte[] source)
    {
        var tag = reader.ReadTag();
        return new() { Kind = NodeKind.Tag, Tag = tag, Child = ReadValue(reader, source) };
    }

    private static CborNode ParseEmbedded(byte[] encoded)
    {
        var unwrapped = encoded.Length > 0 && encoded[0] == 0xD8 ? UnwrapTag24(encoded) : encoded;
        var reader = new CborReader(unwrapped, CborConformanceMode.Lax);
        var node = ReadNode(reader, unwrapped);
        if (reader.BytesRemaining != 0) throw new RejectedException("Unexpected wallet document type");
        return node;
    }

    private static Dictionary<string, CborNode> Map(CborNode node) => node.Kind == NodeKind.Map && node.Fields is not null ? node.Fields : throw new RejectedException("Unexpected wallet document type");
    private static List<CborNode> Array(CborNode node) => node.Kind == NodeKind.Array && node.Items is not null ? node.Items : throw new RejectedException("Unexpected wallet document type");
    private static CborNode Field(Dictionary<string, CborNode> map, string name) => map.TryGetValue("text:" + name, out var value) ? value : throw new RejectedException("Unexpected wallet document type");
    private static CborNode Field(Dictionary<string, CborNode> map, int name) => map.TryGetValue("int:" + name.ToString(CultureInfo.InvariantCulture), out var value) ? value : throw new RejectedException("Unexpected wallet document type");
    private static string Text(CborNode node) => node.Kind == NodeKind.Text && node.Text is not null ? node.Text : throw new RejectedException("Unexpected wallet document type");
    private static long Int(CborNode node) => node.Kind == NodeKind.Int ? node.Int : throw new RejectedException("Unexpected wallet document type");
    private static byte[] Bytes(CborNode node) => node.Kind == NodeKind.Bytes && node.Bytes is not null ? node.Bytes : throw new RejectedException("Unexpected wallet document type");

    private static string Encrypt(byte[] plaintext, ECDiffieHellman recipient)
    {
        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var secret = Secret(ephemeral, recipient.PublicKey);
        var headerJson = JsonSerializer.Serialize(new
        {
            alg = "ECDH-ES",
            enc = "A128GCM",
            epk = new { kty = "EC", crv = "P-256", x = PublicJwk(ephemeral).X, y = PublicJwk(ephemeral).Y },
        });
        var header = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson));
        var cek = ConcatKdf(secret, "A128GCM", 16);
        var iv = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plaintext.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(cek, 16)) aes.Encrypt(iv, plaintext, cipher, tag, Encoding.ASCII.GetBytes(header));
        CryptographicOperations.ZeroMemory(cek);
        return header + ".." + WebEncoders.Base64UrlEncode(iv) + "." + WebEncoders.Base64UrlEncode(cipher) + "." + WebEncoders.Base64UrlEncode(tag);
    }

    private static byte[] Decrypt(string compact, ECDiffieHellman recipient)
    {
        var parts = compact.Split('.');
        if (parts.Length != 5 || parts[1].Length != 0) throw new RejectedException("Invalid wallet response");
        var headerBytes = WebEncoders.Base64UrlDecode(parts[0]);
        using var header = JsonDocument.Parse(headerBytes);
        var root = header.RootElement;
        if (root.GetProperty("alg").GetString() != "ECDH-ES" || root.GetProperty("enc").GetString() != "A128GCM") throw new RejectedException("Invalid wallet response");
        var epk = root.GetProperty("epk");
        if (epk.GetProperty("kty").GetString() != "EC" || epk.GetProperty("crv").GetString() != "P-256") throw new RejectedException("Invalid wallet response");
        var x = Pad32(WebEncoders.Base64UrlDecode(epk.GetProperty("x").GetString()!));
        var y = Pad32(WebEncoders.Base64UrlDecode(epk.GetProperty("y").GetString()!));
        using var other = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = x, Y = y } });
        var secret = Secret(recipient, other.PublicKey);
        var cek = ConcatKdf(secret, "A128GCM", 16);
        try
        {
            var iv = WebEncoders.Base64UrlDecode(parts[2]);
            var cipher = WebEncoders.Base64UrlDecode(parts[3]);
            var tag = WebEncoders.Base64UrlDecode(parts[4]);
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(cek, 16);
            aes.Decrypt(iv, cipher, tag, plain, Encoding.ASCII.GetBytes(parts[0]));
            return plain;
        }
        finally { CryptographicOperations.ZeroMemory(cek); }
    }

    private static byte[] Secret(ECDiffieHellman mine, ECDiffieHellmanPublicKey theirs)
    {
        var raw = mine.DeriveRawSecretAgreement(theirs);
        try { return Pad32(raw); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    private static byte[] ConcatKdf(byte[] secret, string algorithm, int bytes)
    {
        var alg = Encoding.ASCII.GetBytes(algorithm);
        var info = new byte[4 + alg.Length + 4 + 4 + 4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(info.AsSpan(0), (uint)alg.Length);
        alg.CopyTo(info.AsSpan(4));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(info.AsSpan(info.Length - 4), (uint)(bytes * 8));
        var input = new byte[4 + secret.Length + info.Length];
        input[3] = 1;
        secret.CopyTo(input.AsSpan(4));
        info.CopyTo(input.AsSpan(4 + secret.Length));
        var hash = SHA256.HashData(input);
        CryptographicOperations.ZeroMemory(input);
        var cek = hash.AsSpan(0, bytes).ToArray();
        CryptographicOperations.ZeroMemory(hash);
        return cek;
    }

    private static List<X509Certificate2> ReadCerts(string path)
    {
        var text = File.ReadAllText(path);
        const string begin = "-----BEGIN CERTIFICATE-----";
        const string end = "-----END CERTIFICATE-----";
        var certs = new List<X509Certificate2>();
        for (var i = 0; (i = text.IndexOf(begin, i, StringComparison.Ordinal)) >= 0;)
        {
            var j = text.IndexOf(end, i, StringComparison.Ordinal);
            if (j < 0) break;
            certs.Add(X509Certificate2.CreateFromPem(text[i..(j + end.Length)]));
            i = j + end.Length;
        }
        if (certs.Count == 0) throw new UnavailableException("Missing verifier or issuer certificates");
        return certs;
    }

    private static ECDsa LoadMatchingKey(string path, X509Certificate2 leaf)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(File.ReadAllText(path));
            using var certKey = leaf.GetECDsaPublicKey() ?? throw new CryptographicException("Certificate has no EC key");
            var certPoint = certKey.ExportParameters(false).Q;
            var keyPoint = key.ExportParameters(false).Q;
            if (!Pad32(certPoint.X).AsSpan().SequenceEqual(Pad32(keyPoint.X)) || !Pad32(certPoint.Y).AsSpan().SequenceEqual(Pad32(keyPoint.Y)))
                throw new CryptographicException("Key does not match certificate");
            return key;
        }
        catch { key.Dispose(); throw; }
    }

    private static byte[] Pad32(byte[]? value)
    {
        if (value is null) throw new RejectedException("Unexpected wallet document type");
        if (value.Length == 32) return value;
        if (value.Length > 32) return value[^32..];
        var padded = new byte[32];
        value.CopyTo(padded.AsSpan(32 - value.Length));
        return padded;
    }

    private static bool TokenText(string value) => value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    private static CborWriter Writer() => new(CborConformanceMode.Lax);
    private static byte[] EmptyMap() { var writer = Writer(); writer.WriteStartMap(0); writer.WriteEndMap(); return writer.Encode(); }
    private static byte[] Tag24(byte[] inner) { var writer = Writer(); writer.WriteTag(CborTag.EncodedCborDataItem); writer.WriteByteString(inner); return writer.Encode(); }

    private static byte[] UnwrapTag24(byte[] tagged)
    {
        var reader = new CborReader(tagged, CborConformanceMode.Lax);
        if (reader.ReadTag() != CborTag.EncodedCborDataItem) throw new RejectedException("Unexpected wallet document type");
        var inner = reader.ReadByteString();
        if (reader.BytesRemaining != 0) throw new RejectedException("Unexpected wallet document type");
        return inner;
    }
}
