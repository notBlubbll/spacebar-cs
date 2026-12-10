// SPDX-License-Identifier: AGPL-3.0-or-later
// Filesystem object layout: spacebarchat/server fb69198a, src/cdn/util/FileStorage.ts.
using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Microsoft.Net.Http.Headers;

namespace Spacebar.Server;

internal sealed class MediaStore
{
    private readonly string root;
    private readonly S3MediaStore? s3;
    private static readonly ConditionalWeakTable<IConfiguration, Lazy<S3MediaStore>> Clients = new();

    internal MediaStore(IConfiguration configuration, string contentRoot)
    {
        var provider = configuration["STORAGE_PROVIDER"];
        if (provider is not (null or "" or "file" or "s3")) throw new InvalidOperationException($"Unsupported CDN storage provider: {provider}");
        if (provider == "s3") s3=Clients.GetValue(configuration, c=>new Lazy<S3MediaStore>(()=>new S3MediaStore(c))).Value;
        root = s3 == null ? Path.GetFullPath(configuration["STORAGE_LOCATION"] ?? "files", contentRoot) : contentRoot;
    }

    internal void Shutdown() => s3?.Dispose();

    internal static bool Safe(string? part)
    {
        if (string.IsNullOrEmpty(part) || part.Length > 255 || part[0] == '.' || part[^1] == '.' ||
            !part.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) return false;
        var stem = part.Split('.')[0].ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL") &&
            !(stem.Length == 4 && char.IsAsciiDigit(stem[3]) && (stem.StartsWith("COM") || stem.StartsWith("LPT")));
    }

    internal static bool Id(string? part) => long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 && part == id.ToString(CultureInfo.InvariantCulture);
    internal static string CleanName(string value) => new(value.Replace(' ', '_').Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_').ToArray());

    internal string PathFor(string key)
    {
        var path = root;
        foreach (var part in key.Split('/'))
        {
            if (!Safe(part)) throw new BadHttpRequestException("Invalid media path.");
            path = Path.Combine(path, part);
            try
            {
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new BadHttpRequestException("Invalid media path.");
            }
            catch (IOException e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        }
        return path;
    }

    internal FileStream? Open(string key, bool first = false) => OpenAsync(key,first,CancellationToken.None).GetAwaiter().GetResult();

    internal Task<FileStream?> OpenAsync(string key,bool first,CancellationToken ct) => s3?.Open(key,first,ct) ?? Task.FromResult(OpenFile(key,first));

    private FileStream? OpenFile(string key, bool first)
    {
        var path = PathFor(key);
        if (Directory.Exists(path))
        {
            if (!first) return null;
            var name = Directory.EnumerateFiles(path).Select(Path.GetFileName).FirstOrDefault(Safe);
            if (name == null) return null;
            path = PathFor(key + "/" + name);
        }
        try { return new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536, true); }
        catch (IOException e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    // Publish only complete uploads. Temporary names are deliberately not valid public keys.
    internal async Task Write(string key, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (s3 != null) { await s3.Write(key,data,ct); return; }
        var path = PathFor(key);
        var parent = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = Path.Combine(parent.FullName, "." + Guid.NewGuid().ToString("N"));
        try { await File.WriteAllBytesAsync(temp, data, ct); File.Move(temp, path, true); }
        finally { File.Delete(temp); }
    }

    internal void Delete(string key)
    {
        if (s3 != null) { s3.Delete(key,CancellationToken.None).GetAwaiter().GetResult(); return; }
        try { File.Delete(PathFor(key)); } catch (DirectoryNotFoundException) { }
    }

    internal Task DeleteAsync(string key,CancellationToken ct)
    {
        if (s3 != null) return s3.Delete(key,ct);
        Delete(key); return Task.CompletedTask;
    }

    internal async Task<bool> CloneAsync(string source,string target,CancellationToken ct)
    {
        if (s3 != null) return await s3.Clone(source,target,ct);
        await using var src = OpenFile(source,false);
        if (src == null) return false;
        var path = PathFor(target);
        var parent = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = Path.Combine(parent.FullName,"." + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var output = new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true))
                await src.CopyToAsync(output,ct);
            File.Move(temp,path,true);
            return true;
        }
        finally { File.Delete(temp); }
    }

    internal static void Limit(HttpRequest request, long max)
    {
        if (request.ContentLength > max) throw new BadHttpRequestException("Upload too large.", 413);
        var feature = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = max;
    }

    internal static async Task<byte[]> ReadBounded(Stream stream, int max, CancellationToken ct)
    {
        using var data = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            int n;
            while ((n = await stream.ReadAsync(buffer.AsMemory(), ct)) != 0)
            {
                if (data.Length + n > max) throw new BadHttpRequestException("Upload too large.", 413);
                data.Write(buffer, 0, n);
            }
            return data.ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static async Task<(string Name, byte[] Bytes)> Multipart(HttpRequest request, int max, CancellationToken ct)
    {
        Limit(request, max + 65536L);
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type) || !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            throw new BadHttpRequestException("Expected multipart/form-data.", 415);
        var boundary = HeaderUtilities.RemoveQuotes(type.Boundary).Value;
        if (string.IsNullOrEmpty(boundary) || boundary.Length > 70) throw new BadHttpRequestException("Invalid multipart boundary.");
        try
        {
            var reader = new MultipartReader(boundary, request.Body);
            var section = await reader.ReadNextSectionAsync(ct);
            var file = section?.AsFileSection();
            if (file?.Name != "file" || file.FileStream == null) throw new BadHttpRequestException("Expected one file field.");
            var bytes = await ReadBounded(file.FileStream, max, ct);
            if (await reader.ReadNextSectionAsync(ct) != null) throw new BadHttpRequestException("Expected one file field.");
            return (file.FileName, bytes);
        }
        catch (InvalidDataException) { throw new BadHttpRequestException("Invalid multipart data."); }
    }
}

internal sealed class CdnPolicy
{
    private readonly Dictionary<string, JsonElement> entries = new(StringComparer.Ordinal);
    private readonly IConfiguration config;
    private CdnPolicy(IConfiguration config) => this.config = config;

    internal static async Task<CdnPolicy> Load(HttpContext ctx, bool forSigning = false)
    {
        var policy = new CdnPolicy(ctx.RequestServices.GetRequiredService<IConfiguration>());
        await using var db = await ctx.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ctx.RequestAborted);
        string[] keys = ["security_requestSignature", "security_cdnSignUrls", "security_cdnSignatureKey", "security_cdnSignatureDuration", "security_cdnSignatureIncludeIp", "security_cdnSignatureIncludeUserAgent", "cdn_maxAttachmentSize", "cdn_endpointPublic"];
        await using (var ef = EfMediaReads.Bound(db))
            foreach (var entry in await EfMediaReads.ConfigValues(ef, ctx.RequestAborted, keys))
                if (entry.Value is not null) policy.entries.Add(entry.Key, JsonSerializer.Deserialize<JsonElement>(entry.Value));
        if ((forSigning || policy.Signed) && policy.Setting("security_cdnSignatureKey") == null)
        {
            // Upstream generates a persistent random signing key on a fresh instance. Serialize first writers across processes.
            await using var tx = db.BeginTransaction(System.Data.IsolationLevel.Serializable);
            await using var initialize = MediaAttachments.Command(db,"""
                IF NOT EXISTS (SELECT 1 FROM dbo.config WITH (UPDLOCK,HOLDLOCK) WHERE [key]='security_cdnSignatureKey')
                  INSERT dbo.config([key],[value]) VALUES('security_cdnSignatureKey',@value);
                SELECT [value] FROM dbo.config WHERE [key]='security_cdnSignatureKey';
                """,tx,("value",JsonSerializer.Serialize(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)))));
            if (await initialize.ExecuteScalarAsync(ctx.RequestAborted) is string stored)
                policy.entries["security_cdnSignatureKey"] = JsonSerializer.Deserialize<JsonElement>(stored);
            await tx.CommitAsync(ctx.RequestAborted);
        }
        return policy;
    }

    // Projection-side load: the caller already has a request connection, possibly inside an
    // ambient transaction, so never open a second one (that would promote to DTC). Reads the same
    // whitelist as Load; a missing signing key is left to Sign's 503 instead of being generated here.
    internal static async Task<CdnPolicy> Load(HttpContext ctx, SqlConnection db, CancellationToken ct)
    {
        var policy = new CdnPolicy(ctx.RequestServices.GetRequiredService<IConfiguration>());
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT [key],[value] FROM dbo.config WHERE [key] LIKE N'security[_]cdn%' OR [key] IN (N'cdn_endpointPublic',N'cdn_maxAttachmentSize')";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            if (!reader.IsDBNull(1)) policy.entries[reader.GetString(0)] = JsonSerializer.Deserialize<JsonElement>(reader.GetString(1));
        return policy;
    }

    private string? Setting(string name) => config["Spacebar:" + name.Replace('_', ':')] ?? (entries.TryGetValue(name, out var val) ? val.ToString() : null);
    private bool Flag(string name, bool fallback) => Setting(name) is { Length: > 0 } val ? bool.Parse(val) : fallback;
    internal int Max => Setting("cdn_maxAttachmentSize") is { } max ? Math.Clamp(int.Parse(max, CultureInfo.InvariantCulture), 1, 100 * 1024 * 1024) : 25 * 1024 * 1024;
    internal string Endpoint(HttpContext ctx) => (config["Spacebar:CdnUrl"] ?? Setting("cdn_endpointPublic") ?? ctx.RequestServices.GetRequiredService<InstanceSettings>().Cdn).TrimEnd('/');
    internal bool Signed => Flag("security_cdnSignUrls", false);

    internal bool Internal(HttpRequest request)
    {
        var expected = Setting("security_requestSignature");
        return !string.IsNullOrEmpty(expected) && request.Headers.TryGetValue("signature", out var got) && got.Count == 1 &&
            CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(got[0]!));
    }

    // fb69198a src/util/Signing.ts and extra/admin-api/Interop/Spacebar.Interop.Cdn.Signing/CdnSigningService.cs.
    internal bool CanReadAttachment(HttpContext ctx)
    {
        if (ctx.Request.Headers.ContainsKey("signature")) return Internal(ctx.Request);
        if (!Signed) return true;
        var key = Setting("security_cdnSignatureKey");
        var issued = ctx.Request.Query["is"].ToString();
        var expires = ctx.Request.Query["ex"].ToString();
        var hm = ctx.Request.Query["hm"].ToString();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (string.IsNullOrEmpty(key) || hm.Length != 64 || !hm.All(char.IsAsciiHexDigit) ||
            !long.TryParse(issued, NumberStyles.AllowHexSpecifier, null, out var i) || i < 0 || i > now ||
            !long.TryParse(expires, NumberStyles.AllowHexSpecifier, null, out var e) || e < now) return false;
        var expected = Hash(ctx, key, ctx.Request.PathBase.Add(ctx.Request.Path).ToUriComponent(), issued, expires);
        return CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(hm));
    }

    private byte[] Hash(HttpContext ctx, string key, string path, string issued, string expires)
    {
        var data = path + issued + expires;
        if (Flag("security_cdnSignatureIncludeIp", true)) data += ctx.Connection.RemoteIpAddress;
        if (Flag("security_cdnSignatureIncludeUserAgent", true)) data += ctx.Request.Headers.UserAgent;
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(data));
    }

    internal string Sign(HttpContext ctx, string url)
    {
        var key = Setting("security_cdnSignatureKey");
        if (string.IsNullOrEmpty(key)) throw new BadHttpRequestException("CDN signing key unavailable.",503);
        var duration = Regex.Match(Setting("security_cdnSignatureDuration") ?? "24h", @"^\s*(\d+(?:\.\d+)?)\s*(ms|milliseconds?|s|seconds?|m|minutes?|h|hours?|d|days?|w|weeks?)?\s*$", RegexOptions.CultureInvariant|RegexOptions.IgnoreCase|RegexOptions.NonBacktracking);
        if (!duration.Success || !decimal.TryParse(duration.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)) throw new BadHttpRequestException("Invalid CDN signature duration.",503);
        var unit = duration.Groups[2].Value.ToLowerInvariant();
        var factor = unit switch { "" or "ms" or "milliseconds" or "millisecond" => 1, _ when unit[0]=='s' => 1000, _ when unit[0]=='m' => 60000, _ when unit[0]=='h' => 3600000, _ when unit[0]=='d' => 86400000, _ => 604800000 };
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (n <= 0 || n >= (long.MaxValue - now) / factor) throw new BadHttpRequestException("Invalid CDN signature duration.",503);
        string issued = now.ToString("x"), expires = (now + (long)(n*factor)).ToString("x");
        var digest = Convert.ToHexStringLower(Hash(ctx,key,new Uri(url).AbsolutePath,issued,expires));
        return $"{url}?ex={expires}&is={issued}&hm={digest}";
    }
}
