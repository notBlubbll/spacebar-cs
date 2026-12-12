// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/topics/rate-limits.mdx
// (https://docs.discord.food/topics/rate-limits, discord-userdoccers master).
//
// The rate-limit contract is implemented by Util/Operations/SpacebarOperations.cs
// (OperationsMiddleware) over Util/Operations/RateWindows.cs and RatePolicy.cs. Against the
// page:
//
//   Retry-After             only on 429, seconds until the bucket resets     matches (ceil)
//   X-RateLimit-Global      only on 429 when the limit hit is global         matches
//   X-RateLimit-Limit       requests allowed in the window                    matches
//   X-RateLimit-Remaining   requests left in the window                       matches (0 on 429)
//   X-RateLimit-Reset       epoch seconds, 3 decimals                         matches
//   X-RateLimit-Reset-After seconds left; decimals match millisecond precision  FIXED below
//   X-RateLimit-Bucket      unique limiter id, major parameters excluded     matches
//   X-RateLimit-Scope       only on 429: user | global | shared              user/global, see below
//   429 body                message, retry_after (float seconds), global, code?  FIXED below
//   global limit            50 requests/second per user (or IP)               matches (250/5s)
//   invalid-request limit   10,000 per 10 minutes per IP                      matches (10000/600s)
//
// Two deviations remained:
//   * X-RateLimit-Reset-After was rounded up to a whole second ("N.000"): RateWindows.Header
//     stores ceil(ticks) in RateHeader.AfterSeconds. The doc allows decimals ("can have
//     decimals to match previous millisecond ratelimit precision"), and the reference server
//     sends (reset - now) / 1000 with three decimals.
//   * the 429 body's retry_after was that same ceiled integer ("776") instead of the
//     fractional seconds the doc's examples show ("776.57"). The reference server sends
//     Number(retryAfter.toFixed(3)).
//
// Both are normalized here from X-RateLimit-Reset (the epoch value the middleware already
// emits at millisecond precision), in middleware that wraps OperationsMiddleware: the 429 is
// written by that middleware and never reaches middleware registered after it, so Program.cs
// maps this file before UseSpacebarOperations.
//
// Left as is:
//   * X-RateLimit-Scope only reports user/global, never shared: the reference server only
//     distinguishes global from per-user limits, so there is no shared bucket to report.
//   * the 24 hour ban after 10,000 invalid requests is edge (Cloudflare) behaviour; this
//     server enforces the documented 10,000-per-10-minutes window but keeps no ban state.
//   * 202 unavailable-resource responses are not produced: no endpoint here defers a
//     response to a later request.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Spacebar.Server;

public static class RateLimitsDocGapsEndpoints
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
