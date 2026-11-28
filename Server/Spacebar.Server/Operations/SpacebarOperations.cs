// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Spacebar.Server;

public static class SpacebarOperations
{
    public static void AddSpacebarOperations(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<OperationRoutes>(_ => new OperationRoutes());
        services.TryAddSingleton<OperationMetrics>();
        services.TryAddSingleton<RateWindows>(sp => new(new RatePolicy(
            sp.GetService<InstanceSettings>()?.PublicSettings ?? sp.GetRequiredService<IConfiguration>()), sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<IRateIdentityReader, SessionRateIdentityReader>();
        services.TryAddSingleton<OperationsMiddleware>();
        // Framework request-start/finish logs contain the raw URL and query. Routing debug
        // logs can contain route values. Operations emits metrics instead of per-request logs.
        services.AddLogging(logging => logging
            .AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.None)
            .AddFilter("Microsoft.AspNetCore.Routing", LogLevel.Warning));
    }

    public static void UseSpacebarOperations(this WebApplication app)
    {
        // Do not resolve the policy at mapping time: imported instance settings are loaded
        // after endpoints are mapped, immediately before RunAsync().
        app.Use((http, next) => http.RequestServices.GetRequiredService<OperationsMiddleware>().Invoke(http, next));
        app.MapGet("/metrics", (HttpContext http, OperationsMiddleware operations) => operations.Scrape(http));
    }
}

internal interface IRateIdentityReader
{
    ValueTask<RateIdentity?> Read(HttpContext http);
}

internal sealed class SessionRateIdentityReader : IRateIdentityReader
{
    public async ValueTask<RateIdentity?> Read(HttpContext http)
    {
        var authorization = http.Request.Headers.Authorization;
        if (authorization.Count != 1 || authorization[0] is not { Length: > 0 and <= 4096 } credential) return null;
        var identity = await http.RequestServices.GetRequiredService<SpacebarSessions>().InspectForRateLimitAsync(
            credential, http.Connection.RemoteIpAddress?.ToString(), SpacebarSessions.RequestFingerprint(http), http.RequestAborted);
        return identity is { } user ? new(user.UserId, user.Rights, user.Bot) : null;
    }
}

internal sealed class OperationsMiddleware(OperationRoutes routes, OperationMetrics metrics, RateWindows windows, IRateIdentityReader identities, TimeProvider clock) : IDisposable
{
    private readonly SemaphoreSlim scrapes = new(1, 1);

    internal async Task Invoke(HttpContext http, RequestDelegate next)
    {
        var ct = http.RequestAborted;
        string method = OperationRoutes.Method(http.Request.Method);
        string label = routes.Label(http);
        var start = clock.GetTimestamp();
        metrics.Begin();
        RateWindows.Admission? admission = null;
        CancellationTokenRegistration cancellation = default;
        int? status = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (windows.Policy.Enabled && method != "OPTIONS" && http.Request.Path.StartsWithSegments("/api"))
            {
                var user = await identities.Read(http);
                ct.ThrowIfCancellationRequested();
                if (user?.Exempt != true)
                {
                    var (scope, major) = OperationRoutes.Classify(http.Request.Path);
                    admission = windows.Begin(http.Connection.RemoteIpAddress, user, method, label, scope, major);
                    if (ct.CanBeCanceled)
                        cancellation = ct.Register(() => windows.Finish(admission, null));
                    var header = admission.Header;
                    var response = http.Response;
                    response.Headers["X-RateLimit-Bucket"] = header.Bucket;
                    response.Headers["X-RateLimit-Limit"] = header.Limit.ToString(CultureInfo.InvariantCulture);
                    response.Headers["X-RateLimit-Remaining"] = header.Remaining.ToString(CultureInfo.InvariantCulture);
                    response.Headers["X-RateLimit-Reset"] = header.ResetMillis.ToString(CultureInfo.InvariantCulture);
                    response.Headers["X-RateLimit-Reset-After"] = header.AfterSeconds.ToString(CultureInfo.InvariantCulture);
                    if (admission.Rejected)
                    {
                        response.StatusCode = StatusCodes.Status429TooManyRequests;
                        response.Headers.RetryAfter = header.AfterSeconds.ToString(CultureInfo.InvariantCulture);
                        if (header.Global) response.Headers["X-RateLimit-Global"] = "true";
                        await response.WriteAsJsonAsync(new { message = "You are being rate limited.", retry_after = header.AfterSeconds, global = header.Global }, ct);
                        status = response.StatusCode;
                        return;
                    }
                }
            }
            await next(http);
            status = http.Response.StatusCode;
        }
        catch
        {
            status = http.Response.HasStarted ? http.Response.StatusCode : StatusCodes.Status500InternalServerError;
            throw;
        }
        finally
        {
            cancellation.Dispose();
            if (ct.IsCancellationRequested) status = null;
            if (admission is not null) windows.Finish(admission, status);
            metrics.Finish(label, method, status, clock.GetElapsedTime(start));
        }
    }

    internal async Task Scrape(HttpContext http)
    {
        if (!await scrapes.WaitAsync(0, http.RequestAborted)) { http.Response.StatusCode = 503; return; }
        try
        {
            http.Response.ContentType = "text/plain; version=0.0.4; charset=utf-8";
            http.Response.Headers.CacheControl = "no-store";
            await http.Response.WriteAsync(metrics.Scrape(http.RequestAborted), http.RequestAborted);
        }
        finally { scrapes.Release(); }
    }

    public void Dispose() => scrapes.Dispose();
}
