namespace Spacebar.Server;

// Adapted from spacebarchat/server-cs, Spacebar.Util/Rewrites/ApiVersionRewriteRule.cs.
// The TypeScript server registers only these five aliases. Replace one complete path
// segment, leaving e.g. an attachment name or query containing '/api/v9/' untouched.
internal static class ApiVersionPath
{
    private static readonly PathString[] Prefixes = ["/api/v6", "/api/v7", "/api/v8", "/api/v9", "/api/v10"];

    public static async Task Normalize(HttpContext context, RequestDelegate next)
    {
        var original = context.Request.Path;
        foreach (var prefix in Prefixes)
        {
            if (!original.StartsWithSegments(prefix, out var suffix)) continue;
            context.Request.Path = new PathString("/api").Add(suffix);
            break;
        }
        try { await next(context); }
        finally { context.Request.Path = original; }
    }
}
