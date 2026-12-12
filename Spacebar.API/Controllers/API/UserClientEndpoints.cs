using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Spacebar.Server;

internal static partial class UserClientEndpoints
{
    internal static void AddCountryLookup(this IServiceCollection services)
    {
        services.AddSingleton<CountryLookup>();
        services.AddHttpClient("spacebar-ipdata", client =>
        {
            // The base address comes from Spacebar:Security:IpDataBaseUrl at request time (see
            // CountryLookup), defaulting to the real host in ScreeningProviders.
            client.Timeout = TimeSpan.FromSeconds(10);
            client.MaxResponseContentBufferSize = 128 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }).RemoveAllLoggers();
    }

    // Both use a snowflake-shaped id so clients treat them as real records; nothing is charged.
    private static object FakeNitro(HttpContext http)
    {
        var now = DateTime.UtcNow;
        // Deterministic id: the client keys the subscription by it, so polling must not mint a
        // new record (and a new identity) on every request.
        long id = ClientCompatibility.UserId(http) * 2 + 1;
        string created = now.AddMonths(-6).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        return new
        {
            id = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            user_id = ClientCompatibility.UserId(http).ToString(System.Globalization.CultureInfo.InvariantCulture),
            // SubscriptionTypes.PREMIUM: the client only reads a record as Nitro when type is 1
            // and it carries an items list with the premium plan.
            type = 1,
            items = new[] { new { plan_id = "511651856145973248", quantity = 1 } },
            sku_id = "521842865731534868",
            plan_id = "511651856145973248",
            payment_source_id = 1422548914485198869L,
            payment_source = (object?)null,
            status = 1,
            currency = "usd",
            created_at = created,
            streak_started_at = created,
            current_period_start = now.AddDays(-7).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
            current_period_end = now.AddDays(23).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
            canceled_at = (string?)null,
        };
    }

    private static object FakePayment(HttpContext http)
    {
        long id = http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next();
        return new
        {
            id = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            amount = 0,
            amount_refunded = 0,
            currency = "usd",
            status = 1,
            description = "Nitro",
            created_at = DateTime.UtcNow.AddDays(-7).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    internal static void MapUserClient(this WebApplication app)
    {
        ScreeningProviders.Configure(app.Configuration);
        var users = app.MapGroup("/api/users/@me").AddEndpointFilter(InstanceEndpoints.RequireSession);
        // /collectibles-purchases is the real list in Community/CollectiblePurchases.cs.
        // Entitlement listings live in Community/Entitlements.cs; the pinned billing/library stubs stay here.
        foreach (var path in new[] { "/activities/statistics/applications", "/library" })
            users.MapGet(path, () => Array.Empty<object>());
        // Free local Nitro (oldcord behaviour): a permanent fake subscription and payment history.
        users.MapGet("/billing/subscriptions", (HttpContext http) => new[] { FakeNitro(http) });
        users.MapGet("/billing/payments", (HttpContext http) => new[] { FakePayment(http) });
        users.MapGet("/affinities/guilds", () => new { guild_affinities = Array.Empty<object>() });
        users.MapGet("/affinities/users", () => new { user_affinities = Array.Empty<object>(), inverse_user_affinities = Array.Empty<object>() });
        users.MapGet("/collectibles-marketing", () => new { marketings = new { } });
        // POST /users/@me/devices is the real registration in Accounts/WebPushDevices.cs, not a 204 stub.
        foreach (var path in new[] { "/billing/country-code", "/billing/location-info" })
            users.MapGet(path, (HttpContext http, CountryLookup lookup) => lookup.GetAsync(http));

        // The upstream billing API exclusively returns this public documentation fixture.
        // Nothing submitted here is read, saved, sent to a gateway, or charged.
        using var stream = typeof(UserClientEndpoints).Assembly.GetManifestResourceStream("Spacebar.Server.API.Resources.Assets.payment-source.json")
            ?? throw new InvalidDataException("Missing upstream example payment source.");
        var example = JsonNode.Parse(stream)!.AsObject();
        var single = example.DeepClone().AsObject();
        // The pinned handler reads req.route.payment_source_id (undefined), so JSON omits it.
        single.Remove("id");
        users.MapMethods("/billing/payment-sources", ["GET", "POST"], () => new[] { example });
        users.MapMethods("/billing/payment-sources/{paymentSourceId}", ["GET", "PATCH"], () => single);
        users.MapDelete("/billing/payment-sources/{paymentSourceId}", () => Results.NoContent());
        MapBillingDocRoutes(users);
    }
}

internal sealed class CountryLookup(IConfiguration configuration, IHttpClientFactory clients, SpacebarDatabase database) : IDisposable
{
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 8192 });

    internal async Task<IResult> GetAsync(HttpContext http)
    {
        var ip = http.Connection.RemoteIpAddress;
        if (ip is null) return Results.Ok(new { });
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var ct = http.RequestAborted;
        var key = configuration["Spacebar:Security:IpDataApiKey"];
        if (key is null)
        {
            await using var db = await database.OpenAsync(ct);
            await using var config = EfProtocolReads.Bound(db);
            var stored = await config.ConfigEntries.AsNoTracking().Where(c => c.Key == "security_ipdataApiKey").Select(c => c.Value).FirstOrDefaultAsync(ct);
            if (stored is not null) key = JsonSerializer.Deserialize<string>(stored);
        }
        if (string.IsNullOrWhiteSpace(key)) return Results.Ok(new { });
        if (!cache.TryGetValue(ip, out string? country))
        {
            using var client = clients.CreateClient("spacebar-ipdata");
            try
            {
                var address = Uri.EscapeDataString(ip.ToString());
                using var response = await client.GetAsync(new Uri(ScreeningProviders.IpData, $"{address}?api-key={Uri.EscapeDataString(key)}"), ct);
                // Upstream CountryLookup answers 200 {} when the provider fails (ACC-S05);
                // only a successful payload may carry a country_code.
                if (!response.IsSuccessStatusCode) return Results.Ok(new { });
                var payload = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                country = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("country_code", out var code) && code.ValueKind == JsonValueKind.String ? code.GetString() : null;
                cache.Set(ip, country, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(12) });
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or JsonException or OperationCanceledException)
            { return Results.Ok(new { }); }
        }
        return country is null ? Results.Ok(new { }) : Results.Ok(new { country_code = country });
    }

    public void Dispose() => cache.Dispose();
}
