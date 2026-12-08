// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace Spacebar.Server;

// Ported from discord-oss src/util/util/IpHash.ts and src/util/util/IpGroups.ts.
// hashIp is HMAC-SHA256 of the address; hashIpGroup is HMAC-SHA256 of the IPv4 address or the IPv6 /64.
// Both use the operator secret ClientAddress already loads (Spacebar:Security:IpHashSecret). The digest is
// iph1_ plus unpadded base64url, which is what sessions and registration rows persist.
internal static class IpIdentity
{
    internal const string Prefix = "iph1_";
    private const int DigestChars = 43;

    private static readonly Dictionary<string, string> cache = new(StringComparer.Ordinal);
    private static readonly Lock gate = new();

    internal static bool IsHash(string? value) =>
        value is { Length: 48 } && value.StartsWith(Prefix, StringComparison.Ordinal) && value[Prefix.Length..].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>First 10 digest characters, upstream ipFingerprint. Null unless the value is already an iph1_ hash.</summary>
    internal static string? Fingerprint(string? hash) => IsHash(hash) ? hash![Prefix.Length..(Prefix.Length + 10)] : null;

    /// <summary>hashIp. An existing iph1_ value is returned unchanged. Anything that is not an IP hashes to null.</summary>
    internal static string? Hash(IConfiguration configuration, string? address)
    {
        if (IsHash(address)) return address;
        var plain = Plain(address);
        return plain is null ? null : Keyed(configuration, plain);
    }

    /// <summary>hashIpGroup. IPv4 groups are the address itself, so the group hash equals Hash. IPv6 groups are the /64.</summary>
    internal static string? HashGroup(IConfiguration configuration, string? address)
    {
        var key = GroupKey(address);
        return key is null ? null : Keyed(configuration, key);
    }

    internal static string? Plain(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim().Split('%')[0];
        if (!IPAddress.TryParse(text, out var address)) return null;
        address = ClientAddress.Unmap(address);
        if (address.AddressFamily == AddressFamily.InterNetwork) return address.ToString();
        if (address.AddressFamily == AddressFamily.InterNetworkV6) return address.ToString().ToLowerInvariant();
        return null;
    }

    internal static string? GroupKey(string? value)
    {
        var plain = Plain(value);
        if (plain is null || !IPAddress.TryParse(plain, out var address)) return null;
        // Same /64 (IPv6) or exact address (IPv4) key the rate-limit executor already uses.
        return ClientAddress.Bucket(address);
    }

    private static string Keyed(IConfiguration configuration, string key)
    {
        lock (gate)
        {
            if (cache.TryGetValue(key, out var cached)) return cached;
            var digest = HMACSHA256.HashData(ClientAddress.Secret(configuration), Encoding.UTF8.GetBytes(key));
            var hash = Prefix + WebEncoders.Base64UrlEncode(digest);
            if (hash.Length != Prefix.Length + DigestChars) throw new InvalidOperationException("IP identity digest was not 32 bytes.");
            if (cache.Count >= 4096) cache.Clear();
            cache[key] = hash;
            return hash;
        }
    }
}
