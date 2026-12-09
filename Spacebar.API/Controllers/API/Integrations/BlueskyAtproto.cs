// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss e9d908f3 src/connections/Bluesky/atproto.ts. Handle resolution, DID documents,
// pushed authorization and DPoP proofs. Every fetch goes through a caller-supplied network
// so the route can refuse the call while externalRequests.thirdParty is off.
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Spacebar.Server;

internal interface IAtprotoNetwork
{
    Task<IReadOnlyList<string>> ResolveTxtAsync(string hostname, CancellationToken ct);
    Task<AtprotoResponse?> FetchAsync(string url, HttpMethod method, IReadOnlyDictionary<string, string>? headers, string? body, CancellationToken ct);
}

internal sealed record AtprotoResponse(int Status, string Body, string? DpopNonce);

internal sealed record DidDocument(string Id, string[] AlsoKnownAs, AtprotoService[] Service);

internal sealed record AtprotoService(string Id, string Type, string Endpoint);

internal sealed record AuthorizationServer(string Issuer, string AuthorizationEndpoint, string TokenEndpoint, string PushedAuthorizationRequestEndpoint);

internal sealed record BlueskyTarget(string? Did, string? Handle);

internal static class BlueskyAtproto
{
    private const string PlcDid = @"^did:plc:[a-z2-7]{24}$";
    private const string WebDid = @"^did:web:([a-z0-9.-]+)$";
    private static readonly System.Text.RegularExpressions.Regex Plc = new(PlcDid, System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex Web = new(WebDid, System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static bool IsAtprotoDid(string value)
    {
        if (Plc.IsMatch(value)) return true;
        var match = Web.Match(value);
        return match.Success && DomainVerification.Normalize(match.Groups[1].Value).Domain is not null;
    }

    internal static BlueskyTarget? NormalizeHandle(string input)
    {
        var value = input.Trim();
        if (value.StartsWith('@')) value = value[1..];
        if (value.StartsWith("at://", StringComparison.Ordinal)) value = value[5..];
        if (IsAtprotoDid(value)) return new(value, null);
        var domain = DomainVerification.Normalize(value).Domain;
        return domain is null ? null : new(null, domain);
    }

    internal static (string Verifier, string Challenge) PkcePair()
    {
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge);
    }

    internal static ECDsa CreateDpopKey() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

    // dpopProof: typ dpop+jwt, alg ES256, public JWK only, htu is origin+pathname (query stripped).
    internal static string DpopProof(ECDsa key, string method, string url, string? nonce, DateTimeOffset now)
    {
        var parameters = key.ExportParameters(false);
        var jwk = new Dictionary<string, string>
        {
            ["kty"] = "EC", ["crv"] = "P-256",
            ["x"] = WebEncoders.Base64UrlEncode(parameters.Q.X!),
            ["y"] = WebEncoders.Base64UrlEncode(parameters.Q.Y!),
        };
        var header = B64(JsonSerializer.Serialize(new Dictionary<string, object> { ["typ"] = "dpop+jwt", ["alg"] = "ES256", ["jwk"] = jwk }));
        var target = new Uri(url);
        var claims = new Dictionary<string, object>
        {
            ["jti"] = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(16)),
            ["htm"] = method,
            ["htu"] = target.GetLeftPart(UriPartial.Authority) + target.AbsolutePath,
            ["iat"] = now.ToUnixTimeSeconds(),
        };
        if (nonce is not null) claims["nonce"] = nonce;
        var payload = B64(JsonSerializer.Serialize(claims));
        var signing = Encoding.ASCII.GetBytes(header + "." + payload);
        var signature = key.SignData(signing, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return header + "." + payload + "." + WebEncoders.Base64UrlEncode(signature);
    }

    internal static async Task<string?> ResolveHandleAsync(IAtprotoNetwork network, string handle, CancellationToken ct)
    {
        IReadOnlyList<string> records;
        try { records = await network.ResolveTxtAsync("_atproto." + handle, ct); }
        catch (Exception e) when (e is SocketException or IOException or OperationCanceledException && !ct.IsCancellationRequested) { records = []; }
        var fromDns = records.Where(record => record.StartsWith("did=", StringComparison.Ordinal)).Select(record => record[4..]).ToArray();
        if (fromDns.Length == 1 && IsAtprotoDid(fromDns[0])) return fromDns[0];
        var response = await network.FetchAsync("https://" + handle + "/.well-known/atproto-did", HttpMethod.Get, new Dictionary<string, string> { ["Accept"] = "text/plain" }, null, ct);
        var did = response is { Status: >= 200 and < 300 } ? response.Body.Trim() : "";
        return IsAtprotoDid(did) ? did : null;
    }

    internal static async Task<DidDocument?> ResolveDidAsync(IAtprotoNetwork network, string did, CancellationToken ct)
    {
        var host = Web.Match(did) is { Success: true } match ? match.Groups[1].Value : null;
        var url = host is not null ? "https://" + host + "/.well-known/did.json" : "https://plc.directory/" + did;
        var document = await ReadJsonAsync(network, url, ct);
        if (document is null || !document.Value.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != did)
            return null;
        var aka = document.Value.TryGetProperty("alsoKnownAs", out var known) && known.ValueKind == JsonValueKind.Array
            ? known.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray()
            : [];
        var services = new List<AtprotoService>();
        if (document.Value.TryGetProperty("service", out var service) && service.ValueKind == JsonValueKind.Array)
            foreach (var entry in service.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var serviceId = entry.TryGetProperty("id", out var sid) && sid.ValueKind == JsonValueKind.String ? sid.GetString() : null;
                var type = entry.TryGetProperty("type", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
                var endpoint = entry.TryGetProperty("serviceEndpoint", out var se) && se.ValueKind == JsonValueKind.String ? se.GetString() : null;
                if (serviceId is not null && type is not null && endpoint is not null) services.Add(new(serviceId, type, endpoint));
            }
        return new(did, aka, services.ToArray());
    }

    internal static string? PdsEndpoint(DidDocument document)
    {
        var service = document.Service.FirstOrDefault(entry =>
            (entry.Id == "#atproto_pds" || entry.Id == document.Id + "#atproto_pds") && entry.Type == "AtprotoPersonalDataServer");
        if (service is null || !Uri.TryCreate(service.Endpoint, UriKind.Absolute, out var url)) return null;
        return url.Scheme == Uri.UriSchemeHttps ? url.GetLeftPart(UriPartial.Authority) : null;
    }

    internal static string? ClaimedHandle(DidDocument document)
    {
        var aka = document.AlsoKnownAs.FirstOrDefault(entry => entry.StartsWith("at://", StringComparison.Ordinal));
        return aka is null ? null : DomainVerification.Normalize(aka[5..]).Domain;
    }

    internal static async Task<AuthorizationServer?> AuthorizationServerForAsync(IAtprotoNetwork network, string pds, CancellationToken ct)
    {
        var resource = await ReadJsonAsync(network, pds + "/.well-known/oauth-protected-resource", ct);
        if (resource is null || !resource.Value.TryGetProperty("authorization_servers", out var servers) || servers.ValueKind != JsonValueKind.Array || servers.GetArrayLength() == 0)
            return null;
        var issuerValue = servers[0];
        if (issuerValue.ValueKind != JsonValueKind.String || issuerValue.GetString() is not { } issuer) return null;
        if (!Uri.TryCreate(issuer, UriKind.Absolute, out var issuerUri) || issuerUri.Scheme != Uri.UriSchemeHttps) return null;
        var metadata = await ReadJsonAsync(network, issuerUri.GetLeftPart(UriPartial.Authority) + "/.well-known/oauth-authorization-server", ct);
        if (metadata is null || !metadata.Value.TryGetProperty("issuer", out var claimed) || claimed.ValueKind != JsonValueKind.String || claimed.GetString() != issuer)
            return null;
        if (metadata.Value.TryGetProperty("dpop_signing_alg_values_supported", out var algs) && algs.ValueKind == JsonValueKind.Array &&
            !algs.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String && item.GetString() == "ES256"))
            return null;
        string? Endpoint(string name) => metadata.Value.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var authorization = Endpoint("authorization_endpoint");
        var token = Endpoint("token_endpoint");
        var pushed = Endpoint("pushed_authorization_request_endpoint");
        foreach (var endpoint in new[] { authorization, token, pushed })
            if (endpoint is null || !Uri.TryCreate(endpoint, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps) return null;
        return new(issuer, authorization!, token!, pushed!);
    }

    // One retry when the authorization server answers 400 use_dpop_nonce and supplies a fresh nonce.
    internal static async Task<(int Status, JsonElement Body, string? Nonce)?> DpopPostAsync(IAtprotoNetwork network, string url, string form, ECDsa key, string? nonce, CancellationToken ct)
    {
        var current = nonce;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var proof = DpopProof(key, "POST", url, current, DateTimeOffset.UtcNow);
            var headers = new Dictionary<string, string>
            {
                ["Content-Type"] = "application/x-www-form-urlencoded",
                ["Accept"] = "application/json",
                ["DPoP"] = proof,
            };
            var response = await network.FetchAsync(url, HttpMethod.Post, headers, form, ct);
            if (response is null) return null;
            var next = response.DpopNonce ?? current;
            JsonElement body;
            try { body = JsonDocument.Parse(string.IsNullOrEmpty(response.Body) ? "{}" : response.Body).RootElement.Clone(); }
            catch (JsonException) { body = JsonDocument.Parse("{}").RootElement.Clone(); }
            var error = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String ? err.GetString() : null;
            if (response.Status == 400 && error == "use_dpop_nonce" && next is not null && next != current)
            {
                current = next;
                continue;
            }
            return (response.Status, body, next);
        }
        return null;
    }

    private static async Task<JsonElement?> ReadJsonAsync(IAtprotoNetwork network, string url, CancellationToken ct)
    {
        var response = await network.FetchAsync(url, HttpMethod.Get, new Dictionary<string, string> { ["Accept"] = "application/json" }, null, ct);
        if (response is not { Status: >= 200 and < 300 }) return null;
        try { return JsonDocument.Parse(response.Body).RootElement.Clone(); }
        catch (JsonException) { return null; }
    }

    private static string B64(string json) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(json));

    // The live network. DNS uses the machine's resolvers (same as DomainVerification). HTTP refuses
    // private and loopback addresses unless the operator waived that, and never follows redirects.
    internal static IAtprotoNetwork Live(bool allowPrivate) => new LiveNetwork(allowPrivate);

    // Contract network: every absolute URL is sent to one loopback origin with the original host
    // kept as the first path segment (https://pds.test/x -> {origin}/pds.test/x). Only used when
    // Spacebar:Connections:bluesky:networkOrigin is set; the default stays Live.
    internal static IAtprotoNetwork Stub(string origin) => new StubNetwork(origin);

    private sealed class StubNetwork(string origin) : IAtprotoNetwork
    {
        public Task<IReadOnlyList<string>> ResolveTxtAsync(string hostname, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);

        public async Task<AtprotoResponse?> FetchAsync(string url, HttpMethod method, IReadOnlyDictionary<string, string>? headers, string? body, CancellationToken ct)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
            using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
                { Timeout = TimeSpan.FromSeconds(10) };
            using var request = new HttpRequestMessage(method, origin.TrimEnd('/') + "/" + uri.Host + uri.PathAndQuery);
            if (headers is not null)
                foreach (var (name, value) in headers)
                    if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
                    else if (!request.Headers.TryAddWithoutValidation(name, value)) return null;
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded");
            try
            {
                using var response = await client.SendAsync(request, ct);
                var text = await response.Content.ReadAsStringAsync(ct);
                var nonce = response.Headers.TryGetValues("DPoP-Nonce", out var values) ? values.FirstOrDefault() : null;
                return new((int)response.StatusCode, text, nonce);
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested) { return null; }
        }
    }

    private sealed class LiveNetwork(bool allowPrivate) : IAtprotoNetwork
    {
        public async Task<IReadOnlyList<string>> ResolveTxtAsync(string hostname, CancellationToken ct)
        {
            var servers = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(nic => nic.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
                .SelectMany(nic => nic.GetIPProperties().DnsAddresses)
                .Where(ip => ip.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6 && !IPAddress.IsLoopback(ip))
                .Distinct().Take(4).ToArray();
            if (servers.Length == 0) return [];
            foreach (var server in servers)
            {
                try
                {
                    var answer = await QueryAsync(server, hostname, ct);
                    if (answer.Count > 0) return answer;
                }
                catch (Exception e) when (e is SocketException or IOException or OperationCanceledException && !ct.IsCancellationRequested) { }
            }
            return [];
        }

        public async Task<AtprotoResponse?> FetchAsync(string url, HttpMethod method, IReadOnlyDictionary<string, string>? headers, string? body, CancellationToken ct)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
            using var client = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None, UseCookies = false, UseProxy = false,
                ConnectTimeout = TimeSpan.FromSeconds(4),
                ConnectCallback = (context, token) => ConnectAsync(context, allowPrivate, token),
            }) { Timeout = TimeSpan.FromSeconds(10) };
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.UserAgent.ParseAdd("instance-connections");
            if (headers is not null)
                foreach (var (name, value) in headers)
                    if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
                    else if (!request.Headers.TryAddWithoutValidation(name, value)) return null;
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded");
            try
            {
                using var response = await client.SendAsync(request, ct);
                if (response.Content.Headers.ContentLength > 256 * 1024) return null;
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                var bytes = await MediaStore.ReadBounded(stream, 256 * 1024, ct);
                var nonce = response.Headers.TryGetValues("DPoP-Nonce", out var values) ? values.FirstOrDefault() : null;
                return new((int)response.StatusCode, Encoding.UTF8.GetString(bytes), nonce);
            }
            catch (Exception e) when (e is HttpRequestException or IOException or SocketException or PreviewFailure or OperationCanceledException && !ct.IsCancellationRequested)
            {
                return null;
            }
        }

        private static async Task<List<string>> QueryAsync(IPAddress server, string name, CancellationToken ct)
        {
            var id = (ushort)Random.Shared.Next(1, ushort.MaxValue);
            var query = BuildQuery(id, name);
            using var udp = new UdpClient(server.AddressFamily);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromSeconds(4));
            await udp.SendAsync(query, new IPEndPoint(server, 53), wait.Token);
            var result = await udp.ReceiveAsync(wait.Token);
            var payload = result.Buffer;
            if (payload.Length < 12 || ((payload[0] << 8) | payload[1]) != id || (payload[3] & 0x0F) != 0) return [];
            var count = (payload[6] << 8) | payload[7];
            var offset = 12;
            SkipName(payload, ref offset);
            offset += 4;
            var records = new List<string>();
            for (var i = 0; i < count && offset + 12 <= payload.Length; i++)
            {
                SkipName(payload, ref offset);
                if (offset + 10 > payload.Length) break;
                var type = (payload[offset] << 8) | payload[offset + 1];
                var length = (payload[offset + 8] << 8) | payload[offset + 9];
                offset += 10;
                if (offset + length > payload.Length) break;
                if (type == 16) records.Add(JoinTxt(payload, offset, length));
                offset += length;
            }
            return records;
        }

        private static byte[] BuildQuery(ushort id, string name)
        {
            using var body = new MemoryStream();
            foreach (var label in name.Split('.', StringSplitOptions.RemoveEmptyEntries))
            {
                var bytes = Encoding.ASCII.GetBytes(label);
                body.WriteByte((byte)bytes.Length);
                body.Write(bytes);
            }
            body.WriteByte(0);
            var header = new byte[12];
            header[0] = (byte)(id >> 8); header[1] = (byte)id; header[2] = 0x01; header[5] = 1;
            var question = body.ToArray();
            var packet = new byte[header.Length + question.Length + 4];
            header.CopyTo(packet, 0);
            question.CopyTo(packet, header.Length);
            packet[^3] = 16; packet[^1] = 1;
            return packet;
        }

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
}
