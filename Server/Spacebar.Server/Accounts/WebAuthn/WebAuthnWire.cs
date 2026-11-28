// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Formats.Cbor;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private sealed record WebAuthnParty(string Id, string Origin)
    {
        internal static WebAuthnParty From(HttpContext http)
        {
            var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
            var origin = configuration["Spacebar:WebAuthn:Origin"] ?? http.RequestServices.GetRequiredService<InstanceSettings>().PublicOrigin;
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 || uri.Query.Length != 0 ||
                uri.Fragment.Length != 0 || uri.AbsolutePath != "/") throw Unavailable("WebAuthn relying party configuration");
            string host = uri.IdnHost.ToLowerInvariant();
            bool loopback = host == "localhost" || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));
            if (uri.Scheme != "https" && !(uri.Scheme == "http" && loopback)) throw Unavailable("WebAuthn secure origin");
            var rp = (configuration["Spacebar:WebAuthn:RpId"] ?? host).ToLowerInvariant();
            if (rp.Length == 0 || (rp != host && (Uri.CheckHostName(rp) != UriHostNameType.Dns || !rp.Contains('.') ||
                !host.EndsWith("." + rp, StringComparison.Ordinal) || IPAddress.TryParse(host, out _)))) throw Unavailable("WebAuthn relying party configuration");
            return new(rp, uri.GetLeftPart(UriPartial.Authority));
        }

        internal PasskeyHandler<string> Handler(UserManager<string> manager) => new(manager, Options.Create(new IdentityPasskeyOptions {
            ServerDomain = Id, AuthenticatorTimeout = TimeSpan.FromSeconds(60), ChallengeSize = 32,
            UserVerificationRequirement = "preferred", ResidentKeyRequirement = "discouraged", AttestationConveyancePreference = "none",
            // Like fido2-lib, offer ES256 and RS256. The PEM-only Spacebar schema does not record a separate algorithm.
            IsAllowedAlgorithm = alg => alg is -7 or -257,
            ValidateOrigin = context => ValueTask.FromResult(!context.CrossOrigin && context.TopOrigin is null &&
                string.Equals(context.Origin, Origin, StringComparison.Ordinal)),
            VerifyAttestationStatement = context => ValueTask.FromResult(IsNoneAttestation(context.AttestationObject))
        }));

        private static bool IsNoneAttestation(ReadOnlyMemory<byte> attestation)
        {
            // Only privacy-preserving 'none' was requested. Never accept an unverified attestation statement.
            var reader = new CborReader(attestation, CborConformanceMode.Strict);
            if (reader.ReadStartMap() != 3) return false;
            bool none = false, empty = false, data = false;
            for (int i = 0; i < 3; i++)
            {
                switch (reader.ReadTextString())
                {
                    case "fmt": none = reader.ReadTextString() == "none"; break;
                    case "authData": reader.SkipValue(); data = true; break;
                    case "attStmt":
                        if (reader.ReadStartMap() != 0) return false;
                        reader.ReadEndMap(); empty = true; break;
                    default: return false;
                }
            }
            reader.ReadEndMap();
            return none && empty && data && reader.BytesRemaining == 0;
        }
    }

    private static string SpacebarOptions(string optionsJson, bool create)
    {
        // Spacebar clients decode the options envelope's binary fields with ordinary base64 (atob).
        var options = JsonNode.Parse(optionsJson)!.AsObject();
        static void Padded(JsonNode node, string field) => node[field] = Convert.ToBase64String(WebEncoders.Base64UrlDecode((string)node[field]!));
        Padded(options, "challenge");
        if (create) Padded(options["user"]!, "id");
        var descriptors = options[create ? "excludeCredentials" : "allowCredentials"]!.AsArray();
        foreach (var descriptor in descriptors) Padded(descriptor!, "id");
        return new JsonObject { ["publicKey"] = options }.ToJsonString();
    }

    private sealed record WebAuthnCredential(JsonObject Json, byte[] Id, bool? BackupEligible)
    {
        internal static WebAuthnCredential? Parse(string wire, bool create)
        {
            try
            {
                var document = new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 16 };
                if (JsonNode.Parse(wire, documentOptions: document) is not JsonObject json || json["response"] is not JsonObject response) return null;
                var id = Decode((string?)json["rawId"]);
                if (id.Length is 0 or > 1023 || json["id"] is not null && !id.AsSpan().SequenceEqual(Decode((string?)json["id"]))) return null;
                if (json["type"] is not null && (string?)json["type"] != "public-key") return null;
                json["type"] = "public-key";
                json["id"] = WebEncoders.Base64UrlEncode(id);
                json["clientExtensionResults"] ??= new JsonObject();
                if (json["clientExtensionResults"] is not JsonObject) return null;
                byte[] Normalize(string field)
                {
                    var bytes = Decode((string?)response[field]);
                    response[field] = WebEncoders.Base64UrlEncode(bytes);
                    return bytes;
                }
                Normalize("clientDataJSON");
                if (create)
                {
                    Normalize("attestationObject");
                    return new(json, id, null);
                }
                var authData = Normalize("authenticatorData");
                if (authData.Length < 37) return null;
                Normalize("signature");
                if (response["userHandle"] is not null) Normalize("userHandle");
                return new(json, id, (authData[32] & 0x08) != 0);
            }
            catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException or ArgumentException) { return null; }
        }

        internal bool CheckUserHandle(string user, bool imported)
        {
            var response = Json["response"]!;
            if (response["userHandle"] is null) return true; // Allowed for a credential identified by password-first allowCredentials.
            var handle = WebEncoders.Base64UrlDecode((string)response["userHandle"]!);
            var expected = Encoding.UTF8.GetBytes(user);
            if (handle.AsSpan().SequenceEqual(expected)) return true;
            // TS emitted the decimal snowflake directly. Some clients base64-decoded that field as a BufferSource.
            // Only accommodate that specific account's deterministic legacy encoding for an owned imported key.
            if (!imported || user.Length % 4 == 1 || !handle.AsSpan().SequenceEqual(Decode(user))) return false;
            response["userHandle"] = WebEncoders.Base64UrlEncode(expected);
            return true;
        }

        private static byte[] Decode(string? encoded)
        {
            if (string.IsNullOrEmpty(encoded) || encoded.Any(char.IsWhiteSpace)) throw new FormatException();
            var base64 = encoded.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='));
        }
    }
}
