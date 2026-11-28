using Microsoft.AspNetCore.Http.Features;

namespace Spacebar.Server;

public static class SpacebarHttp
{
    public static string RequestLine(HttpRequest request) => $"{request.Method} {request.HttpContext.Features.Get<IHttpRequestFeature>()?.RawTarget ?? request.Path + request.QueryString}";

    // Measured on server@fb69198a: the common Route middleware (as distinct from
    // individual auth handlers) emits HTTP 400 and Discord code 40001 for missing auth.
    public static IResult Unauthenticated(HttpRequest request) => Results.Json(new
    {
        code = 40001,
        message = "Unauthorized. Provide a valid token and try again",
        request = RequestLine(request)
    }, statusCode: 400);
}
