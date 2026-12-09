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
        // Every process sharing the database shares the stored windows; the secret makes the
        // anonymous executor ids match across them (ClientAddress.Secret).
        services.TryAddSingleton<StoredRateWindows>(sp => new(sp.GetRequiredService<SpacebarDatabase>()));
        // Cross-process background-job leases (0072_job_leases.sql): one owner per job cadence.
        services.TryAddSingleton<JobLease>();
        services.TryAddSingleton<RateWindows>(sp => new(new RatePolicy(
            sp.GetService<InstanceSettings>()?.PublicSettings ?? sp.GetRequiredService<IConfiguration>()),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<StoredRateWindows>()));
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
        RateLimitPruneWorkerRegistration.Register(app);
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

internal sealed class OperationsMiddleware(OperationRoutes routes, OperationMetrics metrics, RateWindows windows, IRateIdentityReader identities, TimeProvider clock, IConfiguration configuration) : IDisposable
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
            // /error-reporting-proxy is outside /api. Upstream still gives it an anonymous IP bucket.
            if (windows.Policy.Enabled && method != "OPTIONS" && (http.Request.Path.StartsWithSegments("/api") || http.Request.Path.StartsWithSegments("/error-reporting-proxy")))
            {
                var user = await identities.Read(http);
                ct.ThrowIfCancellationRequested();
                if (user?.Exempt != true)
                {
                    var (scope, major, bucket) = OperationRoutes.Classify(http.Request.Path, method);
                    // The client address is the request's own address, never Connection.RemoteIpAddress:
                    // a forwarded header is honoured only from a trusted proxy or Cloudflare, and IPv6
                    // clients share one /64 bucket (Operations/ClientAddress.cs).
                    var address = ClientAddress.Resolve(http, configuration["Spacebar:Security:TrustedProxies"], configuration["Spacebar:Security:ForwardedFor"]);
                    var secret = ClientAddress.Secret(configuration);
                    var ipExecutor = ClientAddress.Executor(address, secret);
                    var executor = user is { } identified ? identified.UserId.ToString(CultureInfo.InvariantCulture) : ipExecutor;
                    admission = await windows.BeginAsync(executor, ipExecutor, method, label, user?.Bot == true, scope, major, bucket, ct);
                    if (ct.CanBeCanceled)
                        cancellation = ct.Register(() => windows.Finish(admission, null));
                    var header = admission.Header;
                    var response = http.Response;
                    response.Headers["X-RateLimit-Bucket"] = header.Bucket;
                    response.Headers["X-RateLimit-Limit"] = header.Limit.ToString(CultureInfo.InvariantCulture);
                    response.Headers["X-RateLimit-Remaining"] = header.Remaining.ToString(CultureInfo.InvariantCulture);
                    response.Headers["X-RateLimit-Reset"] = header.ResetSeconds.ToString("F3", CultureInfo.InvariantCulture);
                    response.Headers["X-RateLimit-Reset-After"] = header.AfterSeconds.ToString("F3", CultureInfo.InvariantCulture);
                    if (admission.Rejected)
                    {
                        long retryAfter = (long)Math.Ceiling(header.AfterSeconds);
                        response.StatusCode = StatusCodes.Status429TooManyRequests;
                        response.Headers["X-RateLimit-Remaining"] = "0";
                        response.Headers["Retry-After"] = retryAfter.ToString(CultureInfo.InvariantCulture);
                        response.Headers["X-RateLimit-Scope"] = header.Global ? "global" : "user";
                        if (header.Global) response.Headers["X-RateLimit-Global"] = "true";
                        await response.WriteAsJsonAsync(new { message = "You are being rate limited.", retry_after = retryAfter, global = header.Global }, ct);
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
            if (admission is not null) await windows.FinishAsync(admission, status, ct);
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
