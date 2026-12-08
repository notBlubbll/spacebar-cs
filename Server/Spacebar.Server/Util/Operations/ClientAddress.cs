// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.WebUtilities;
using System.Security.Cryptography;
using System.Text;

namespace Spacebar.Server;

// Ported from discord-oss src/gateway/util/ClientAddress.ts, src/util/util/networking/Cloudflare.ts,
// src/api/middlewares/RateLimit.ts addressBucket/addressExecutor and src/util/util/IpHash.ts.
// Resolves the client address only from a trusted proxy chain, groups IPv6 by /64 and keys
// anonymous executors by a keyed hash so no plaintext address is persisted.
internal static class ClientAddress
{
    private static readonly (string Network, int Prefix)[] Loopback = [("127.0.0.0", 8), ("::1", 128)];
    private static readonly (string Network, int Prefix)[] LinkLocal = [("169.254.0.0", 16), ("fe80::", 10)];
    private static readonly (string Network, int Prefix)[] UniqueLocal = [("10.0.0.0", 8), ("172.16.0.0", 12), ("192.168.0.0", 16), ("fc00::", 7)];

    private static readonly (string Network, int Prefix)[] Cloudflare =
    [
        ("173.245.48.0", 20), ("103.21.244.0", 22), ("103.22.200.0", 22), ("103.31.4.0", 22), ("141.101.64.0", 18), ("108.162.192.0", 18),
        ("190.93.240.0", 20), ("188.114.96.0", 20), ("197.234.240.0", 22), ("198.41.128.0", 17), ("162.158.0.0", 15), ("104.16.0.0", 13),
        ("104.24.0.0", 14), ("172.64.0.0", 13), ("131.0.72.0", 22),
        ("2400:cb00::", 32), ("2606:4700::", 32), ("2803:f800::", 32), ("2405:b500::", 32), ("2405:8100::", 32), ("2a06:98c0::", 29), ("2c0f:f248::", 32),
    ];

    internal const string DefaultTrustedProxies = "loopback, linklocal, uniquelocal";
    internal const string HashPrefix = "iph1_";
    internal const int HashLength = 43; // base64url SHA-256 without padding

    private readonly record struct Trust(IPAddress[] Addresses, (byte[] Network, byte[] Mask)[] Ranges, bool Everything);

    private static Trust? everything;
    private static readonly Dictionary<string, Trust> cache = new(StringComparer.Ordinal);
    private static readonly Lock gate = new();

    // A secret makes the persisted executor id unkeyed-guessable. All processes sharing a
    // database must share the secret, so it is an operator setting with a process-local fallback.
    private static byte[]? secret;
    private static readonly Lock secretGate = new();
    private static readonly Dictionary<string, string> hashes = new(StringComparer.Ordinal);

    /// <summary>The effective proxy trust list: a configured value, or upstream's default.</summary>
    internal static string TrustedProxies(string? configured) => string.IsNullOrWhiteSpace(configured) ? DefaultTrustedProxies : configured.Trim();

    /// <summary>
    /// Whether every comma-separated entry is one of the names loopback, linklocal and uniquelocal,
    /// or an address with an optional CIDR prefix. An empty value picks the default list.
    /// </summary>
    internal static bool ValidTrustedProxies(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return true;
        if (spec.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var entry in spec.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (entry is "loopback" or "linklocal" or "uniquelocal") continue;
            var parts = entry.ToLowerInvariant().Split('/');
            if (Parse(parts[0]) is not { } network) return false;
            if (parts.Length > 2) return false;
            if (parts.Length == 2 && (!int.TryParse(parts[1], out int prefix) || prefix < 0 || prefix > network.GetAddressBytes().Length * 8)) return false;
        }
        return true;
    }

    /// <summary>Express-style "trust proxy" check, including the names loopback, linklocal and uniquelocal.</summary>
    internal static bool IsTrustedProxy(IPAddress? peer, string? trustedProxies)
    {
        if (peer is null) return false;
        var trust = Resolve(TrustedProxies(trustedProxies));
        if (trust.Everything) return true;
        var plain = Unmap(peer);
        return trust.Ranges.Any(range => Matches(plain.GetAddressBytes(), range));
    }

    /// <summary>Whether a peer address belongs to a published Cloudflare range.</summary>
    internal static bool IsCloudflareAddress(IPAddress? address)
    {
        if (address is null) return false;
        var bytes = Unmap(address).GetAddressBytes();
        return Cloudflare.Select(range => Mask(Parse(range.Network)!.GetAddressBytes(), range.Prefix)).Any(range => Matches(bytes, range));
    }

    /// <summary>
    /// The client address for a request. A forwarded header is honoured only when the direct peer is a
    /// trusted proxy or Cloudflare; otherwise the peer address itself is used. With X-Forwarded-For the
    /// right-most untrusted entry is used, because that is the one the trusted proxy appended.
    /// </summary>
    internal static IPAddress Resolve(HttpContext http, string? trustedProxies, string? forwardedFor)
    {
        var peer = http.Connection.RemoteIpAddress is null ? IPAddress.Loopback : Unmap(http.Connection.RemoteIpAddress);
        var header = string.IsNullOrWhiteSpace(forwardedFor) ? "X-Forwarded-For" : forwardedFor.Trim();
        if (!IsTrustedProxy(http.Connection.RemoteIpAddress, trustedProxies) && !IsCloudflareAddress(http.Connection.RemoteIpAddress))
            return BehindCloudflare(peer, http.Request.Headers, "CF-Connecting-IP");
        string? value = http.Request.Headers[header].ToString();
        var parts = string.IsNullOrWhiteSpace(value) ? [] : value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        IPAddress? address;
        if (header.Equals("X-Forwarded-For", StringComparison.OrdinalIgnoreCase))
        {
            // Walk right to left past every trusted hop. The first untrusted entry is the one the
            // outermost trusted proxy observed, so a client-forged prefix is never selected.
            address = peer;
            foreach (var part in parts.Reverse())
            {
                var hop = Parse(part);
                if (hop is null || !IsRoutable(hop)) break;
                address = hop;
                if (!IsTrustedProxy(hop, trustedProxies)) break;
            }
            return BehindCloudflare(address, http.Request.Headers, "CF-Connecting-IP");
        }
        // Single-value headers (CF-Connecting-IP, True-Client-IP, ...) carry one address from the proxy.
        address = parts.Length > 0 ? Parse(parts[0]) : null;
        return address is not null && IsRoutable(address) ? address : BehindCloudflare(peer, http.Request.Headers, "CF-Connecting-IP");
    }

    private static IPAddress? BehindCloudflare(IPAddress peer, IHeaderDictionary headers, string name)
    {
        if (!IsCloudflareAddress(peer)) return peer;
        string? connecting = headers[name].ToString();
        return connecting is { Length: > 0 } && Parse(connecting.Split(',')[0].Trim()) is { } address && IsRoutable(address) ? address : peer;
    }

    private static bool IsRoutable(IPAddress address) => address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6;

    private static IPAddress? Parse(string text) => IPAddress.TryParse(text.Split('%')[0], out var address) ? Unmap(address) : null;

    internal static IPAddress Unmap(IPAddress? address)
    {
        if (address is null) return null;
        if (address.IsIPv4MappedToIPv6) return address.MapToIPv4();
        return address;
    }

    /// <summary>
    /// IPv6 addresses share one bucket per /64 (a single subscriber normally holds a whole /64).
    /// IPv4 addresses and IPv4-mapped literals keep their exact address.
    /// </summary>
    internal static string Bucket(IPAddress? address)
    {
        var plain = Unmap(address) ?? IPAddress.Loopback;
        if (plain.AddressFamily != AddressFamily.InterNetworkV6 || plain.IsIPv4MappedToIPv6) return plain.ToString();
        var bytes = plain.GetAddressBytes();
        var network = new byte[16];
        Array.Copy(bytes, network, 8); // the first four groups: 64 bits
        return new IPAddress(network, 0).ToString() + "/64";
    }

    /// <summary>The executor id for an anonymous client: HMAC-SHA256 of its bucket, base64url, with a prefix.</summary>
    internal static string Executor(IPAddress? address, byte[] hashSecret)
    {
        var bucket = Bucket(address);
        lock (secretGate)
        {
            if (hashes.TryGetValue(bucket, out var cached)) return cached;
            var hash = HMACSHA256.HashData(hashSecret, Encoding.UTF8.GetBytes(bucket));
            var value = HashPrefix + WebEncoders.Base64UrlEncode(hash);
            if (hashes.Count >= 4096) hashes.Clear();
            hashes[bucket] = value;
            return value;
        }
    }

    /// <summary>
    /// The hash secret. Operators share one across processes with Spacebar:Security:IpHashSecret (at least 32
    /// characters, as upstream's IP_HASH_SECRET); otherwise each process derives its own, which keeps single
    /// process behaviour correct but lets a shared window split across processes.
    /// </summary>
    internal static byte[] Secret(IConfiguration configuration)
    {
        lock (secretGate)
        {
            if (secret is not null) return secret;
            var configured = configuration["Spacebar:Security:IpHashSecret"]?.Trim();
            if (configured is { Length: >= 32 }) return secret = Encoding.UTF8.GetBytes(configured);
            return secret = RandomNumberGenerator.GetBytes(32);
        }
    }

    private static Trust Resolve(string spec)
    {
        lock (gate) return cache.TryGetValue(spec, out var trust) ? trust : cache[spec] = Build(spec);
    }

    private static Trust Build(string spec)
    {
        if (spec.Equals("true", StringComparison.OrdinalIgnoreCase)) return new([], [], true);
        var ranges = new List<(byte[] Network, byte[] Mask)>();
        foreach (var entry in spec.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(e => e.ToLowerInvariant()))
        {
            var named = entry == "loopback" ? Loopback : entry == "linklocal" ? LinkLocal : entry == "uniquelocal" ? UniqueLocal : null;
            if (named is not null)
            {
                ranges.AddRange(named.Select(range => Mask(Bytes(range.Network), range.Prefix)));
                continue;
            }
            var parts = entry.Split('/');
            var network = Parse(parts[0]);
            if (network is null) continue; // an unparseable entry trusts nothing, as Express does
            if (parts.Length == 1) ranges.Add(Mask(network.GetAddressBytes(), network.GetAddressBytes().Length * 8));
            else if (parts.Length == 2 && int.TryParse(parts[1], out int prefix) && prefix >= 0 && prefix <= network.GetAddressBytes().Length * 8)
                ranges.Add(Mask(network.GetAddressBytes(), prefix));
        }
        return new([], ranges.ToArray(), false);
    }

    private static (byte[] Network, byte[] Mask) Mask(byte[] network, int prefix)
    {
        var mask = new byte[network.Length];
        for (int i = 0; i < network.Length; i++) mask[i] = (byte)(prefix >= (i + 1) * 8 ? 255 : prefix <= i * 8 ? 0 : 256 - 1 << (8 - (prefix - i * 8)));
        return (network, mask);
    }

    private static bool Matches(byte[] address, (byte[] Network, byte[] Mask) range) =>
        address.Length == range.Network.Length && Enumerable.Range(0, address.Length).All(i => (address[i] & range.Mask[i]) == (range.Network[i] & range.Mask[i]));

    private static byte[] Bytes(string network) => IPAddress.Parse(network).GetAddressBytes();
}
