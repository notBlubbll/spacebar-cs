// SPDX-License-Identifier: AGPL-3.0-or-later
// Adapted from fb69198a src/cdn/util/{Storage,S3Storage}.ts. Never derive the bucket or endpoint from the request.
using System.Net;
using System.Runtime.InteropServices;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace Spacebar.Server;

internal sealed class S3MediaStore : IDisposable
{
    private readonly AmazonS3Client client;
    private readonly string bucket, prefix;

    internal S3MediaStore(IConfiguration configuration)
    {
        string region = configuration["STORAGE_REGION"] ?? throw new InvalidOperationException("S3 requires STORAGE_REGION.");
        bucket = configuration["STORAGE_BUCKET"] ?? throw new InvalidOperationException("S3 requires STORAGE_BUCKET.");
        if (bucket.Length is < 3 or > 63 || !bucket.All(c=>char.IsAsciiLetterOrDigit(c) || c is '-' or '.') || !region.All(c=>char.IsAsciiLetterOrDigit(c) || c=='-')) throw new InvalidOperationException("Invalid configured S3 bucket or region.");
        prefix = (configuration["STORAGE_LOCATION"] ?? "").Trim('/');
        if (prefix.Length != 0)
        {
            if (!prefix.Split('/').All(MediaStore.Safe)) throw new InvalidOperationException("Invalid configured S3 prefix.");
            prefix += "/";
        }
        var endpoint = configuration["STORAGE_ENDPOINT"] ?? $"https://s3.{region}.amazonaws.com";
        if (!Uri.TryCreate(endpoint,UriKind.Absolute,out var uri) || uri.UserInfo.Length!=0 || uri.Fragment.Length!=0 || uri.Query.Length!=0 || uri.Scheme!="https" && !(uri.Scheme=="http" && uri.IsLoopback))
            throw new InvalidOperationException("S3 requires HTTPS (or an HTTP loopback fixture).");
        client = new(new AmazonS3Config { ServiceURL=uri.AbsoluteUri.TrimEnd('/'), AuthenticationRegion=region,
            ForcePathStyle=configuration.GetValue<bool>("STORAGE_FORCE_PATH_STYLE"), Timeout=TimeSpan.FromSeconds(30), MaxErrorRetry=2,
            RequestChecksumCalculation=RequestChecksumCalculation.WHEN_REQUIRED });
    }

    private string Key(string path)
    {
        if (!path.Split('/').All(MediaStore.Safe)) throw new BadHttpRequestException("Invalid media key.");
        return prefix + path;
    }

    internal async Task Write(string path, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        using var input = MemoryMarshal.TryGetArray(data,out var bytes) && bytes.Array != null ? new MemoryStream(bytes.Array,bytes.Offset,bytes.Count,false) : new MemoryStream(data.ToArray(),false);
        await client.PutObjectAsync(new PutObjectRequest { BucketName=bucket, Key=Key(path), InputStream=input, UseChunkEncoding=false },ct);
    }

    internal Task Delete(string path,CancellationToken ct) => client.DeleteObjectAsync(bucket,Key(path),ct);

    internal async Task<bool> Clone(string source,string target,CancellationToken ct)
    {
        try
        {
            await client.CopyObjectAsync(new CopyObjectRequest { SourceBucket=bucket,SourceKey=Key(source),DestinationBucket=bucket,DestinationKey=Key(target) },ct);
            return true;
        }
        catch (AmazonS3Exception e) when (e.StatusCode==HttpStatusCode.NotFound && e.ErrorCode!="NoSuchBucket") { return false; }
        catch (AmazonS3Exception e) when (e.ErrorCode is "NoSuchBucket" or "NotImplemented")
        {
            // Some compatible servers interpret the SDK's percent-encoded CopySource slash as part of the
            // bucket name. Read *only* the same configured source object and PUT to the same configured bucket.
            // A genuinely absent bucket/permission failure propagates from GetObject/PutObject.
            await using var input = await Open(source,false,ct);
            if (input == null) return false;
            await client.PutObjectAsync(new PutObjectRequest { BucketName=bucket,Key=Key(target),InputStream=input,UseChunkEncoding=false },ct);
            return true;
        }
    }

    internal async Task<FileStream?> Open(string path,bool first,CancellationToken ct)
    {
        string key=Key(path);
        GetObjectResponse response;
        try { response = await client.GetObjectAsync(bucket,key,ct); }
        catch (AmazonS3Exception e) when (e.StatusCode==HttpStatusCode.NotFound && e.ErrorCode!="NoSuchBucket")
        {
            if (!first) return null;
            var list = await client.ListObjectsV2Async(new ListObjectsV2Request { BucketName=bucket,Prefix=key+"/",Delimiter="/",MaxKeys=1 },ct);
            var found = list.S3Objects?.FirstOrDefault()?.Key;
            if (found == null || !found.StartsWith(key+"/",StringComparison.Ordinal) || !MediaStore.Safe(found[(key.Length+1)..])) return null;
            try { response = await client.GetObjectAsync(bucket,found,ct); }
            catch (AmazonS3Exception gone) when (gone.StatusCode==HttpStatusCode.NotFound && gone.ErrorCode!="NoSuchBucket") { return null; }
        }
        // ASP.NET range responses and existing file consumers seek; spool without retaining an entire S3 object in RAM.
        using (response)
        {
            var options = new FileStreamOptions { Mode=FileMode.CreateNew,Access=FileAccess.ReadWrite,Share=FileShare.None,Options=FileOptions.Asynchronous|FileOptions.DeleteOnClose };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite;
            var file = new FileStream(Path.Combine(Path.GetTempPath(),Path.GetRandomFileName()),options);
            try { await response.ResponseStream.CopyToAsync(file,ct); file.Position=0; return file; }
            catch { await file.DisposeAsync(); throw; }
        }
    }

    public void Dispose() => client.Dispose();
}
