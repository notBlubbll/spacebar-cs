// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/topics/captcha-handling.mdx
// (https://docs.discord.food/topics/captcha-handling, discord-userdoccers master).
//
// The page has no RouteHeader blocks: it documents the CAPTCHA protocol shared by every
// challenged endpoint. Two documented behaviours were missing from this port, and both are
// filled here without touching the account controllers:
//
//  1. Solving CAPTCHAs. A retry carries the solution in the X-Captcha-Key header, plus
//     X-Captcha-Session-Id when the challenge returned captcha_session_id and
//     X-Captcha-Rqtoken when it returned captcha_rqtoken. The account routes only read
//     captcha_key from the JSON body, so FoldSolutionHeaders() copies the documented
//     headers into the body of the CAPTCHA-gated auth requests before the existing
//     RequireCaptcha check runs. The deprecated body fields (captcha_key/captcha_rqtoken)
//     keep working unchanged.
//
//  2. The CAPTCHA Response Structure. The existing challenge carries captcha_key,
//     captcha_sitekey and captcha_service only. CompleteChallenge() adds the documented
//     optional fields with locally derived, deterministic values (no live CAPTCHA provider
//     is contacted):
//       captcha_session_id     hCaptcha only, as documented.
//       captcha_rqdata         hCaptcha Enterprise only (see below).
//       captcha_rqtoken        hCaptcha Enterprise only (see below).
//       should_serve_invisible always, currently false.
//     The page says captcha_rqdata, when present, must be passed to the challenge request
//     or the challenge fails, so the hCaptcha Enterprise pair is only emitted when
//     Spacebar:Captcha:Enterprise is enabled; a non-enterprise hCaptcha site rejects it.
//
// The documented identification rule is used verbatim: a challenge is a 400 response whose
// body has a captcha_key field. Both middlewares are scoped to the routes that call
// RequireCaptcha today (POST auth/login, auth/register, auth/forgot, auth/reset).
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Spacebar.Server;

public static class CaptchaDocGapsEndpoints
{
    public static void Map(WebApplication app) => app.Use(Handle);

    private static readonly HashSet<string> ChallengedRoutes = new(StringComparer.OrdinalIgnoreCase)
    {
        "/api/auth/login", "/api/auth/register", "/api/auth/forgot", "/api/auth/reset"
    };

    private static bool IsChallengedRoute(HttpContext http) =>
        HttpMethods.IsPost(http.Request.Method) && ChallengedRoutes.Contains(http.Request.Path.Value ?? "");

    private static async Task Handle(HttpContext http, RequestDelegate next)
    {
        if (!IsChallengedRoute(http))
        {
            await next(http);
            return;
        }
        await FoldSolutionHeaders(http);
        // Buffer the response so a challenge can be completed after the endpoint decided it.
        Stream original = http.Response.Body;
        await using var captured = new MemoryStream();
        http.Response.Body = captured;
        try { await next(http); }
        finally { http.Response.Body = original; }
        await CompleteChallenge(http, captured, original);
    }

    // ---- header solutions ---------------------------------------------------------------

    private static async Task FoldSolutionHeaders(HttpContext http)
    {
        string key = Header(http, "X-Captcha-Key");
        string session = Header(http, "X-Captcha-Session-Id");
        string token = Header(http, "X-Captcha-Rqtoken");
        if (key.Length == 0 && session.Length == 0 && token.Length == 0) return;
        if (!http.Request.HasJsonContentType()) return;
        string raw;
        using (var reader = new StreamReader(http.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true))
            raw = await reader.ReadToEndAsync(http.RequestAborted);
        // Whatever happens next, the handler must still see the original body.
        byte[] original = Encoding.UTF8.GetBytes(raw);
        http.Request.Body = new MemoryStream(original);
        http.Request.ContentLength = original.Length;
        if (raw.Length == 0) return;
        JsonObject? body;
        try { body = JsonNode.Parse(raw) as JsonObject; }
        catch (JsonException) { return; }
        if (body is null) return;
        if (key.Length > 0) body["captcha_key"] = key;
        if (session.Length > 0) body["captcha_session_id"] = session;
        if (token.Length > 0) body["captcha_rqtoken"] = token;
        byte[] rewritten = JsonSerializer.SerializeToUtf8Bytes(body);
        http.Request.Body = new MemoryStream(rewritten);
        http.Request.ContentLength = rewritten.Length;
    }

    private static string Header(HttpContext http, string name) => http.Request.Headers[name].ToString().Trim();

    // ---- CAPTCHA response structure -----------------------------------------------------

    private static async Task CompleteChallenge(HttpContext http, MemoryStream captured, Stream output)
    {
        JsonObject? challenge = null;
        if (http.Response.StatusCode == StatusCodes.Status400BadRequest && captured.Length > 0)
        {
            try { challenge = JsonNode.Parse(captured.ToArray()) as JsonObject; }
            catch (JsonException) { challenge = null; }
        }
        if (challenge is null || !challenge.ContainsKey("captcha_key"))
        {
            captured.Position = 0;
            await captured.CopyToAsync(output);
            return;
        }
        Complete(challenge, http);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(challenge);
        if (!http.Response.HasStarted) http.Response.ContentLength = bytes.Length;
        http.Response.ContentType = "application/json; charset=utf-8";
        await output.WriteAsync(bytes, http.RequestAborted);
    }

    private static void Complete(JsonObject challenge, HttpContext http)
    {
        challenge.TryAdd("should_serve_invisible", false);
        if (Text(challenge, "captcha_service") != "hcaptcha") return;
        string session = SessionId(challenge, http);
        challenge.TryAdd("captcha_session_id", session);
        if (!http.RequestServices.GetRequiredService<IConfiguration>().GetValue("Spacebar:Captcha:Enterprise", false)) return;
        challenge.TryAdd("captcha_rqdata", Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("captcha-rqdata:" + session))));
        challenge.TryAdd("captcha_rqtoken", RqToken(session));
    }

    // Deterministic for the same challenge content, client address and route, so a stub
    // deployment answers reproducibly while each distinct challenge gets its own id.
    private static string SessionId(JsonObject challenge, HttpContext http)
    {
        string keys = challenge["captcha_key"] is JsonArray array
            ? string.Join(",", array.Select(item => item is JsonValue value && value.TryGetValue<string>(out var text) ? text : ""))
            : "";
        string material = string.Join('|', Text(challenge, "captcha_service"), Text(challenge, "captcha_sitekey"), keys,
            http.Connection.RemoteIpAddress?.ToString() ?? "", http.Request.Path.Value ?? "");
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes("captcha-session:" + material));
        return new Guid(digest.AsSpan(0, 16)).ToString();
    }

    private static string RqToken(string session)
    {
        string payload = Base64Url(Encoding.UTF8.GetBytes("{\"session_id\":\"" + session + "\"}"));
        string signature = Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes("captcha-rqtoken:" + session)).AsSpan(0, 16));
        return payload + "." + signature;
    }

    private static string Base64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Text(JsonObject body, string name) =>
        body[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
}