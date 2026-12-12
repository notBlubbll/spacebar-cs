// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord docs parity: pages/topics/errors.mdx
// (https://docs.discord.food/topics/errors, discord-userdoccers master).
//
// The page documents the HTTP status table and the JSON error envelope:
//   { "message": string, "code": int, "errors"?: { [field]: { _errors: [...] } } }
// plus the general JSON error codes (0 Unknown Error, 40001 Unauthorized, 40005 Request entity
// too large, 50013 Missing Permissions, 50035 Invalid Form Body, ...).
//
// Audit of what this server emits (all numeric "code =" literals under Spacebar.API):
//   * Most errors already carry the documented envelope. Many empty error responses do not:
//     Results.NotFound() / Results.StatusCode(413|502|503|504) and ASP.NET's automatic 405
//     produce a status with no body at all, and an unhandled exception produces an empty 500.
//     The middleware below fills exactly those bodies; it never touches a response that already
//     has one, so every existing (contract-pinned) body and code stays byte-for-byte the same.
//   * Deliberately unchanged because contracts pin them:
//       - 40001 is returned with HTTP 400 (docs: 401 for a missing/invalid Authorization
//         header). Pinned by the upstream reference fixture (Test/Spacebar.Server/fixtures/
//         upstream-http.json) and many contracts ("the common middleware's measured 400").
//       - The unknown-route fallback in Program.cs returns {message: "Endpoint not found",
//         code: 404, request: ...}; upstream answers {message: "404: Not Found", code: 0}.
//         Pinned by upstream-http.json.
//       - A few routes use the HTTP status itself as the JSON code (400/403/404, e.g. age
//         wallet's suspended-account 403). Pinned by their contracts.
//
// Only /api paths are normalized; admin pages and CDN/media responses keep their current
// bodies and content types.
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;

namespace Spacebar.Server;

public static class ErrorsDocGapsEndpoints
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
