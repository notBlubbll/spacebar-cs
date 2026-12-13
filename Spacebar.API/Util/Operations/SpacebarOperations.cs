// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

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
        // Before the operations middleware: it writes the 429 itself, and the normalizer fixes
        // X-RateLimit-Reset-After and the fractional retry_after in that body.
        RateLimitHeaders.Map(app);
        // Do not resolve the policy at mapping time: imported instance settings are loaded
        // after endpoints are mapped, immediately before RunAsync().
        app.Use((http, next) => http.RequestServices.GetRequiredService<OperationsMiddleware>().Invoke(http, next));
        // Inside the operations middleware: fills empty error bodies and maps unhandled
        // exceptions to the documented {message, code} envelope.
        ErrorEnvelopes.Map(app);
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

public static class RateLimitHeaders
{
    public static void Map(WebApplication app) =>
        app.Use(async (http, next) => await NormalizeAsync(http, next));

    private static async Task NormalizeAsync(HttpContext http, RequestDelegate next)
    {
        HttpResponse response = http.Response;
        // Only the paths OperationsMiddleware rate limits, and never a websocket upgrade:
        // those own the body feature for the lifetime of the connection.
        bool limited = (http.Request.Path.StartsWithSegments("/api")
                || http.Request.Path.StartsWithSegments("/error-reporting-proxy"))
            && !http.WebSockets.IsWebSocketRequest;
        if (!limited)
        {
            await next(http);
            return;
        }

        // Headers are gone once a body write starts, so fix them as the response starts; the
        // callback sees the headers OperationsMiddleware set before handing the request on.
        response.OnStarting(static state =>
        {
            NormalizeHeaders((HttpResponse)state);
            return Task.CompletedTask;
        }, response);

        Stream original = response.Body;
        var rejected = new RejectedBody(response, original);
        response.Body = rejected;
        bool completed = false;
        try
        {
            await next(http);
            completed = true;
        }
        finally
        {
            response.Body = original;
            if (completed) await rejected.ReleaseAsync(http.RequestAborted);
        }
    }

    private static void NormalizeHeaders(HttpResponse response)
    {
        if (SecondsLeft(response) is not double after) return;
        response.Headers["X-RateLimit-Reset-After"] = after.ToString("F3", CultureInfo.InvariantCulture);
    }

    // Seconds left in the bucket, from the epoch X-RateLimit-Reset the middleware emits.
    private static double? SecondsLeft(HttpResponse response)
    {
        if (!response.Headers.TryGetValue("X-RateLimit-Reset", out var value)
            || !double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double reset)) return null;
        double now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        return Math.Max(0, reset - now);
    }

    // A 429 body is small and is the only body buffered here; every other status passes
    // straight through to the real response stream.
    private sealed class RejectedBody(HttpResponse response, Stream inner) : Stream
    {
        private readonly MemoryStream buffered = new();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        private bool Capturing => response.StatusCode == StatusCodes.Status429TooManyRequests;

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Capturing)
            {
                buffered.Write(buffer.Span);
                return ValueTask.CompletedTask;
            }
            return inner.WriteAsync(buffer, cancellationToken);
        }

        public override void Flush()
        {
            if (!Capturing) inner.Flush();
        }

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            Capturing ? Task.CompletedTask : inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        // Called after the request middleware returns: the 429 headers have not been sent
        // because nothing was written through, so the body can still be rewritten.
        public async Task ReleaseAsync(CancellationToken cancellationToken)
        {
            if (buffered.Length == 0) return;
            byte[] body = buffered.ToArray();
            buffered.SetLength(0);
            if (response.StatusCode == StatusCodes.Status429TooManyRequests)
            {
                body = Rewrite(body, response);
                response.ContentLength = body.Length;
            }
            await inner.WriteAsync(body, cancellationToken);
            await inner.FlushAsync(cancellationToken);
        }

        private static byte[] Rewrite(byte[] body, HttpResponse response)
        {
            try
            {
                if (JsonNode.Parse(body) is JsonObject json
                    && json["retry_after"] is not null
                    && SecondsLeft(response) is double after)
                {
                    json["retry_after"] = JsonValue.Create(Math.Round(after, 3));
                    return Encoding.UTF8.GetBytes(json.ToJsonString());
                }
            }
            catch (JsonException) { }
            return body;
        }
    }
}

public static class ErrorEnvelopes
{
    public static void Map(WebApplication app)
    {
        app.Use(async (http, next) => await Normalize(http, next));
    }

    // Fills empty error bodies and turns unhandled exceptions into the documented 500 envelope.
    private static async Task Normalize(HttpContext http, RequestDelegate next)
    {
        var request = http.Request;
        if (!request.Path.StartsWithSegments("/api")) { await next(http); return; }

        try
        {
            await next(http);
        }
        catch (OperationCanceledException) when (request.HttpContext.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (BadHttpRequestException error) when (!http.Response.HasStarted)
        {
            await Write(http, error.StatusCode, error.Message);
            return;
        }
        // GuildError is an IResult that handlers throw; render its documented status/body.
        catch (GuildError error) when (!http.Response.HasStarted)
        {
            await error.ExecuteAsync(http);
            return;
        }
        catch (Exception error) when (!http.Response.HasStarted)
        {
            if (http.RequestServices.GetService(typeof(ILoggerFactory)) is ILoggerFactory logs)
                logs.CreateLogger("Spacebar.Errors").LogError(error, "Unhandled API exception");
            await Write(http, StatusCodes.Status500InternalServerError, null);
            return;
        }

        var response = http.Response;
        if (response.HasStarted || HttpMethods.IsHead(request.Method)) return;
        // 304 and 204 must stay bodyless; 429 already carries the documented rate-limit body.
        if (response.StatusCode < 400 || response.StatusCode is StatusCodes.Status304NotModified or StatusCodes.Status429TooManyRequests) return;
        // Never append to a response that already produced content.
        if (response.ContentLength is > 0 || !string.IsNullOrEmpty(response.ContentType) || response.Headers.ContentEncoding.Count > 0) return;
        // Program.cs' StatusCodePages fallback owns the unknown-route 404 body (contract-pinned).
        if (response.StatusCode == StatusCodes.Status404NotFound && http.GetEndpoint() is null) return;

        await Write(http, response.StatusCode, null);
    }

    private static Task Write(HttpContext http, int status, string? detail)
    {
        var (code, message) = Envelope(status, detail);
        var response = http.Response;
        response.StatusCode = status;
        response.ContentLength = null;
        response.Headers.Remove("Content-Encoding");
        return response.WriteAsJsonAsync(new { message, code }, cancellationToken: http.RequestAborted);
    }

    // The documented general codes for the envelope a bare HTTP status would carry.
    internal static (int Code, string Message) Envelope(int status, string? detail) => status switch
    {
        400 => (0, detail ?? "400: Bad Request"),
        401 => (40001, "Unauthorized"),
        403 => (50013, "Missing Permissions"),
        404 => (0, detail ?? "404: Not Found"),
        405 => (0, "405: Method Not Allowed"),
        // 40005 Request entity too large is the documented JSON code for a 413.
        413 => (40005, "Request entity too large"),
        415 => (0, detail ?? "415: Unsupported Media Type"),
        500 => (0, "500: Internal Server Error"),
        501 => (0, "501: Not Implemented"),
        502 => (0, "502: Bad Gateway"),
        503 => (0, "503: Service Unavailable"),
        504 => (0, "504: Gateway Timeout"),
        _ => (0, detail ?? $"{status}: {ReasonPhrases.GetReasonPhrase(status)}")
    };
}
