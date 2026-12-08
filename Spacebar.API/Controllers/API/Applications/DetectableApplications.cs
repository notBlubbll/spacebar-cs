// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    private static readonly HttpClient Games = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 8 * 1024 * 1024 };
    private static readonly SemaphoreSlim GamesLock = new(1);
    private static byte[]? gamesJson;
    private static DateTimeOffset gamesExpiry;

    private static async Task<IResult> Detectable(HttpContext context)
    {
        var ct = context.RequestAborted;
        await GamesLock.WaitAsync(ct);
        try
        {
            if (gamesJson == null || DateTimeOffset.UtcNow >= gamesExpiry)
            {
                // Fixed public upstream games catalog, never forward a session or follow redirects.
                var data = await Games.GetByteArrayAsync("https://discord.com/api/v10/games/detectable", ct);
                using var document = JsonDocument.Parse(data);
                if (document.RootElement.ValueKind != JsonValueKind.Array) return Results.StatusCode(502);
                gamesJson = data;
                gamesExpiry = DateTimeOffset.UtcNow.AddHours(6);
            }
            var remaining = Math.Max(0, (int)(gamesExpiry - DateTimeOffset.UtcNow).TotalSeconds);
            context.Response.Headers.CacheControl = $"public, max-age={remaining}, s-maxage={remaining}, immutable";
            return Results.Bytes(gamesJson, "application/json");
        }
        catch (HttpRequestException) { return Results.StatusCode(502); }
        catch (JsonException) { return Results.StatusCode(502); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Results.StatusCode(504); }
        finally { GamesLock.Release(); }
    }
}
