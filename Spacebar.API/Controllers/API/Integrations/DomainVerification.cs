// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss e9d908f3 src/util/connections/DomainVerification.ts and
// src/api/util/utility/domainConnection.ts. TXT is read from the machine's own resolvers;
// the well-known file is fetched with the same public-address gate as the media proxy.
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static class DomainVerification
{
    internal readonly record struct Name(string? Domain, string? Rejection);

    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "localhost", "local", "localdomain", "internal", "intranet", "lan", "home", "corp", "private",
        "test", "example", "invalid", "onion", "alt", "arpa", "example.com", "example.net", "example.org",
    };

    internal static Name Normalize(string input)
    {
        var trimmed = input.Trim().TrimEnd('.').ToLowerInvariant();
        if (trimmed.Length == 0) return new(null, "syntax");
        if (trimmed.Length > 253 * 4) return new(null, "length");
        if (IPAddress.TryParse(trimmed.Trim('[', ']'), out _)) return new(null, "ip");
        if (trimmed.Any(c => char.IsWhiteSpace(c) || "/\\:@?#%*_".Contains(c))) return new(null, "syntax");
        var last = trimmed.Split('.')[^1];
        if (Regex.IsMatch(last, @"^(?:\d+|0x[0-9a-f]+)$", RegexOptions.CultureInvariant)) return new(null, "ip");
        string ascii;
        try { ascii = new IdnMapping().GetAscii(trimmed); }
        catch (ArgumentException) { return new(null, "syntax"); }
        if (ascii.Length == 0) return new(null, "syntax");
        if (ascii.Length > 253) return new(null, "length");
        var labels = ascii.Split('.');
        if (labels.Length < 2) return new(null, Reserved.Contains(ascii) ? "reserved" : "syntax");
        if (labels.Any(label => label.Length is 0 or > 63)) return new(null, "length");
        if (labels.Any(label => label.StartsWith('-') || label.EndsWith('-') || label.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')))
            return new(null, "syntax");
        var top = labels[^1];
        var puny = top.StartsWith("xn--", StringComparison.Ordinal) && top.Length is > 4 and <= 63 && top[4..].All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
        if (!(top.Length is >= 2 and <= 63 && top.All(char.IsAsciiLetter)) && !puny) return new(null, "syntax");
        if (Reserved.Contains(top) || Reserved.Contains(string.Join('.', labels[^2..]))) return new(null, "reserved");
        return new(ascii, null);
    }

    internal static string RejectionMessage(string rejection) => rejection switch
    {
        "ip" => "Enter a domain name like example.com. IP addresses can't be connected.",
        "length" => "This domain is too long. A domain can have up to 253 characters and 63 between each dot.",
        "reserved" => "This domain only works on private networks, so it can't be verified. Use a public domain.",
        _ => "Enter a domain name like example.com, without http:// or a path.",
    };

    internal static string FailureMessage(string result, string domain, string proof, bool allowHttp)
    {
        var file = (allowHttp ? "http" : "https") + "://" + domain + "/.well-known/discord";
        if (result == "mismatch") return $"The record we found for {domain} doesn't match. Set its value to {proof} exactly, then check again.";
        if (result == "unavailable") return $"We couldn't look up {domain} right now. Make sure its DNS servers are answering, then try again in a few minutes.";
        return $"We couldn't find a TXT record at _discord.{domain} or a file at {file}. New records can take a few minutes to show up.";
    }

    // Stable per database, generated once. Not the JWT PEM (that key stays in the auth store) and never a literal in source.
    internal static async Task<string> ProofAsync(SpacebarDatabase database, long userId, string domain, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var cmd = AccountSql.Command(db, """
            IF NOT EXISTS (SELECT 1 FROM dbo.config WITH (UPDLOCK,HOLDLOCK) WHERE [key]=N'security_domainConnectionSecret')
                INSERT dbo.config([key],[value]) VALUES(N'security_domainConnectionSecret',@value);
            SELECT [value] FROM dbo.config WHERE [key]=N'security_domainConnectionSecret';
            """, tx, ("value", JsonSerializer.Serialize(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)))));
        var stored = (string)(await cmd.ExecuteScalarAsync(ct))!;
        await tx.CommitAsync(ct);
        var secret = Convert.FromBase64String(JsonSerializer.Deserialize<string>(stored)!);
        var mac = HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes($"domain-connection:{userId.ToString(CultureInfo.InvariantCulture)}:{domain}"));
        return "dh=" + Convert.ToHexString(mac)[..40].ToLowerInvariant();
    }

    internal static async Task<string> VerifyAsync(string domain, string proof, bool allowHttp, bool allowPrivate, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var dns = await ResolveTxtAsync("_discord." + domain, budget.Token);
            if (dns.Status == "verified" && dns.Records.Any(record => Matches(record, proof))) return "verified";
            var mismatch = dns.Status == "verified" && dns.Records.Any(LooksLikeProof);
            if (dns.Status == "unavailable") return await FilesAsync(domain, proof, allowHttp, allowPrivate, mismatch, unavailable: true, budget.Token);
            return await FilesAsync(domain, proof, allowHttp, allowPrivate, mismatch, unavailable: false, budget.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return "unavailable"; }
    }

    private static async Task<string> FilesAsync(string domain, string proof, bool allowHttp, bool allowPrivate, bool mismatch, bool unavailable, CancellationToken ct)
    {
        foreach (var scheme in allowHttp ? new[] { "https", "http" } : ["https"])
        {
            var body = await FetchTextAsync($"{scheme}://{domain}/.well-known/discord", allowPrivate, ct);
            if (body is null) continue;
            var lines = body.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length > 64) lines = lines[..64];
            if (lines.Any(line => Matches(line.TrimEnd('\r', '\n'), proof))) return "verified";
            if (lines.Any(line => LooksLikeProof(line.TrimEnd('\r', '\n')))) mismatch = true;
        }
        if (mismatch) return "mismatch";
        return unavailable ? "unavailable" : "missing";
    }

    private static bool Matches(string value, string proof) => value.Trim().Equals(proof, StringComparison.OrdinalIgnoreCase);
    private static bool LooksLikeProof(string value) => value.Trim().StartsWith("dh=", StringComparison.OrdinalIgnoreCase);

    private readonly record struct TxtAnswer(string Status, IReadOnlyList<string> Records);

    private static async Task<TxtAnswer> ResolveTxtAsync(string name, CancellationToken ct)
    {
        var servers = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
            .SelectMany(nic => nic.GetIPProperties().DnsAddresses)
            .Where(ip => ip.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6 && !IPAddress.IsLoopback(ip))
            .Distinct()
            .Take(4)
            .ToArray();
        if (servers.Length == 0) return new("unavailable", []);
        var sawMissing = false;
        foreach (var server in servers)
        {
            for (var attempt = 0; attempt < 2 && !ct.IsCancellationRequested; attempt++)
            {
                try
                {
                    var answer = await QueryAsync(server, name, ct);
                    if (answer.Status == "verified") return answer;
                    if (answer.Status == "missing") sawMissing = true;
                    else if (answer.Status == "unavailable" && attempt == 0) continue;
                    if (answer.Status == "missing") return answer;
                    break;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { break; }
                catch (SocketException) { break; }
            }
        }
        return new(sawMissing ? "missing" : "unavailable", []);
    }

    private static async Task<TxtAnswer> QueryAsync(IPAddress server, string name, CancellationToken ct)
    {
        var id = (ushort)Random.Shared.Next(1, ushort.MaxValue);
        var query = BuildQuery(id, name);
        var payload = await UdpAsync(server, query, ct) ?? await TcpAsync(server, query, ct);
        if (payload is null || payload.Length < 12 || ReadU16(payload, 0) != id) return new("unavailable", []);
        if ((ReadU16(payload, 2) & 0x0200) != 0) payload = await TcpAsync(server, query, ct) ?? payload;
        var flags = ReadU16(payload, 2);
        var rcode = flags & 0x000F;
        if (rcode == 3) return new("missing", []);
        if (rcode != 0) return new("unavailable", []);
        var count = ReadU16(payload, 6);
        var offset = 12;
        SkipName(payload, ref offset);
        offset += 4;
        var records = new List<string>();
        for (var i = 0; i < count && offset + 12 <= payload.Length; i++)
        {
            SkipName(payload, ref offset);
            if (offset + 10 > payload.Length) break;
            var type = ReadU16(payload, offset);
            var length = ReadU16(payload, offset + 8);
            offset += 10;
            if (length < 0 || offset + length > payload.Length) break;
            if (type == 16) records.Add(JoinTxt(payload, offset, length));
            offset += length;
        }
        return new(records.Count == 0 ? "missing" : "verified", records);
    }

    private static byte[] BuildQuery(ushort id, string name)
    {
        using var body = new MemoryStream();
        foreach (var label in name.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            if (bytes.Length is 0 or > 63) throw new InvalidOperationException();
            body.WriteByte((byte)bytes.Length);
            body.Write(bytes);
        }
        body.WriteByte(0);
        var header = new byte[12];
        header[0] = (byte)(id >> 8); header[1] = (byte)id;
        header[2] = 0x01; // recursion desired
        header[5] = 1; // one question
        var question = body.ToArray();
        var packet = new byte[header.Length + question.Length + 4];
        header.CopyTo(packet, 0);
        question.CopyTo(packet, header.Length);
        packet[^3] = 16; // TXT
        packet[^1] = 1; // IN
        return packet;
    }

    private static async Task<byte[]?> UdpAsync(IPAddress server, byte[] query, CancellationToken ct)
    {
        using var udp = new UdpClient(server.AddressFamily);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromSeconds(4));
        await udp.SendAsync(query, new IPEndPoint(server, 53), wait.Token);
        var result = await udp.ReceiveAsync(wait.Token);
        return result.Buffer;
    }

    private static async Task<byte[]?> TcpAsync(IPAddress server, byte[] query, CancellationToken ct)
    {
        using var tcp = new TcpClient(server.AddressFamily);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromSeconds(4));
        await tcp.ConnectAsync(server, 53, wait.Token);
        var stream = tcp.GetStream();
        var length = new byte[] { (byte)(query.Length >> 8), (byte)query.Length };
        await stream.WriteAsync(length, wait.Token);
        await stream.WriteAsync(query, wait.Token);
        await stream.ReadExactlyAsync(length, wait.Token);
        var size = ReadU16(length, 0);
        if (size is < 12 or > 8192) return null;
        var payload = new byte[size];
        await stream.ReadExactlyAsync(payload, wait.Token);
        return payload;
    }

    private static int ReadU16(byte[] buffer, int offset) => (buffer[offset] << 8) | buffer[offset + 1];

    private static void SkipName(byte[] message, ref int offset)
    {
        var jumps = 0;
        while (offset < message.Length)
        {
            var length = message[offset];
            if (length == 0) { offset++; return; }
            if ((length & 0xC0) == 0xC0) { offset += 2; return; }
            if (++jumps > 64 || offset + 1 + length > message.Length) { offset = message.Length; return; }
            offset += 1 + length;
        }
    }

    private static string JoinTxt(byte[] message, int offset, int length)
    {
        var end = offset + length;
        var text = new StringBuilder();
        while (offset < end)
        {
            var size = message[offset++];
            if (size == 0 || offset + size > end) break;
            text.Append(Encoding.UTF8.GetString(message, offset, size));
            offset += size;
        }
        return text.ToString();
    }

    private static async Task<string?> FetchTextAsync(string url, bool allowPrivate, CancellationToken ct)
    {
        using var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None, UseCookies = false, UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            ConnectCallback = (context, token) => ConnectAsync(context, allowPrivate, token),
        }) { Timeout = TimeSpan.FromSeconds(5) };
        try
        {
            using var response = await client.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 4096) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var bytes = await MediaStore.ReadBounded(stream, 4096, ct);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception e) when (e is HttpRequestException or IOException or SocketException or PreviewFailure or BadHttpRequestException) { return null; }
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, bool allowPrivate, CancellationToken ct)
    {
        var peer = context.DnsEndPoint;
        var addresses = await Dns.GetHostAddressesAsync(peer.Host, ct);
        if (!allowPrivate) addresses = PublicPreviewHttp.Vetted(addresses);
        foreach (var ip in addresses)
        {
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try { await socket.ConnectAsync(new IPEndPoint(ip, peer.Port), ct); return new NetworkStream(socket, ownsSocket: true); }
            catch (SocketException) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new PreviewFailure(502);
    }
}
