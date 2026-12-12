// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Spacebar.Server;

public static partial class PreviewEndpoints
{
    public static IServiceCollection AddSpacebarPreviews(this IServiceCollection services)
    {
        services.TryAddSingleton<MessagePreviewService>();
        services.AddHostedService(sp => sp.GetRequiredService<MessagePreviewService>());
        services.TryAddSingleton<ImageProxy>();
        // Hosting request-start/finish and routing debug messages include the literal signed URL.
        services.AddLogging(log => log.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics",LogLevel.None)
            .AddFilter("Microsoft.AspNetCore.Routing",LogLevel.Warning));
        return services;
    }

    public static void MapPreviews(this WebApplication app)
    {
        app.MapGet("/imageproxy/{hash}/{size}/{**origin}", (HttpContext http, ImageProxy proxy) => proxy.Handle(http));
        MapUnfurlDocs(app);
    }
}

internal sealed class ImageProxy(MessagePreviewService previews) : IDisposable
{
    private readonly SemaphoreSlim decoding = new(2);

    internal async Task<IResult> Handle(HttpContext http)
    {
        http.Response.Headers.CacheControl="no-store";
        http.Response.Headers.XContentTypeOptions="nosniff";
        http.Response.Headers.ContentSecurityPolicy="default-src 'none'; sandbox";
        if (previews.Policy is not { Enabled:true } policy || previews.Http is not {} client) return Results.StatusCode(403);
        // Signature covers the raw, escaped bytes (including any origin query), not decoded route values.
        string? raw=http.Features.Get<IHttpRequestFeature>()?.RawTarget;
        string prefix=http.Request.PathBase.ToUriComponent()+"/imageproxy/";
        if (raw==null || raw.Length>PreviewPolicy.MaxUrlLength+160 || !raw.StartsWith(prefix,StringComparison.Ordinal)) return Results.StatusCode(403);
        string signed=raw[prefix.Length..];
        int cut=signed.IndexOf('/');
        if (cut!=28 || !policy.ValidSignature(signed[(cut+1)..],signed[..cut])) return Results.Text("Invalid signature",statusCode:403);
        string path=signed[(cut+1)..];
        int slash=path.IndexOf('/');
        if (slash is <3 or >9) return Results.StatusCode(400);
        string[] dims=path[..slash].Split('x');
        if (dims.Length!=2 || !int.TryParse(dims[0],NumberStyles.None,CultureInfo.InvariantCulture,out int w) || !int.TryParse(dims[1],NumberStyles.None,CultureInfo.InvariantCulture,out int h) ||
            w<1 || w>policy.Width || h<1 || h>policy.Height) return Results.StatusCode(400);
        string origin=path[(slash+1)..];
        if (policy.Target("https://"+origin) is not Uri url || origin!=url.IdnHost+url.PathAndQuery) return Results.StatusCode(403);
        if (!decoding.Wait(0)) return Results.StatusCode(429);
        var ct=http.RequestAborted;
        try
        {
            var input=await client.Get(url,true,ct,proxy:true);
            var image=PreviewImage.Scale(input,w,h,ct);
            http.Response.Headers.CacheControl=$"public, max-age={policy.CacheSeconds}";
            return Results.Bytes(image.Bytes,image.Mime);
        }
        catch (PreviewFailure e) { return Results.StatusCode(e.Status); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Results.Text("Request timed out",statusCode:504); }
        catch (HttpRequestException) { return Results.Text("Unable to proxy origin",statusCode:502); }
        catch (IOException) { return Results.Text("Unable to proxy origin",statusCode:502); }
        finally { decoding.Release(); }
    }
    public void Dispose() => decoding.Dispose();
}
