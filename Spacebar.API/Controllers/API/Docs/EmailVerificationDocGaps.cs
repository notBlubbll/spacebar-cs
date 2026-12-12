// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/topics/email-verification.mdx
// (https://docs.discord.food/topics/email-verification, discord-userdoccers master).
//
// Every RouteHeader on the page already has a native registration:
//   POST /auth/verify                  Accounts/AccountEndpoints.cs VerifyAddress -> AccountRecovery.cs RedeemAction
//   POST /auth/verify/resend           Accounts/AccountEndpoints.cs ResendVerification
//   PUT  /users/@me/email              Accounts/EmailPhoneVerification.cs PutEmail
//   POST /users/@me/email/verify-code  Accounts/EmailPhoneVerification.cs VerifyEmailCode
//
// The one documented difference left is the /auth/verify response footnote:
//   "^1^ A token is not returned if the user has MFA enabled and valid authorization is not provided."
// RedeemAction never looks at the Authorization header, so it answers { user_id } without a token
// whenever the account has MFA/WebAuthn enabled or was already verified. Upstream
// (auth/verify/index.ts) is an optional-authentication route that echoes the caller's own
// Authorization header back as `token` when the redeeming user is the authenticated caller:
//   if (req.user_id === user.id && req.headers.authorization)
//       return res.json({ user_id: user.id, token: req.headers.authorization });
// The middleware below fills exactly that case without touching the existing controller or the
// anonymous response: it buffers /auth/verify responses only when an Authorization header resolves
// to a session, and adds `token` (the caller's header) to a 200 body whose user_id is that caller
// and that does not already carry a token.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Spacebar.Server;

public static class EmailVerificationDocGapsEndpoints
{
    private const string VerifyPath = "/api/auth/verify";

    public static void Map(WebApplication app) => app.Use(async (http, next) => await EchoAuthorizedVerifyToken(http, next));

    private static async Task EchoAuthorizedVerifyToken(HttpContext http, RequestDelegate next)
    {
        var request = http.Request;
        var authorization = request.Headers.Authorization.ToString();
        if (!HttpMethods.IsPost(request.Method) || request.Path.Value?.TrimEnd('/') != VerifyPath || string.IsNullOrWhiteSpace(authorization))
        {
            await next(http);
            return;
        }
        // Optional authentication, like upstream's `authentication: "optional"`: an unusable
        // token simply means the caller is anonymous and gets the existing response unchanged.
        long? caller = await http.RequestServices.GetRequiredService<SpacebarSessions>()
            .FindUserAsync(authorization, http.RequestAborted);
        if (caller is null)
        {
            await next(http);
            return;
        }
        var original = http.Response.Body;
        using var buffer = new MemoryStream();
        http.Response.Body = buffer;
        try
        {
            await next(http);
            buffer.Position = 0;
            JsonNode? payload = null;
            try { payload = await JsonNode.ParseAsync(buffer, cancellationToken: http.RequestAborted); }
            catch (JsonException) { }
            buffer.Position = 0;
            if (http.Response.StatusCode == StatusCodes.Status200OK && payload is JsonObject body
                && body["user_id"] is JsonValue id && id.TryGetValue<string>(out var userId) && userId == AccountSql.Id(caller.Value)
                && !body.ContainsKey("token"))
            {
                body["token"] = authorization;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(body);
                http.Response.ContentLength = bytes.Length;
                await original.WriteAsync(bytes, http.RequestAborted);
            }
            else
            {
                await buffer.CopyToAsync(original, http.RequestAborted);
            }
            await original.FlushAsync(http.RequestAborted);
        }
        finally
        {
            http.Response.Body = original;
        }
    }
}
