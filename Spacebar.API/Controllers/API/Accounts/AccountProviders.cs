// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private static readonly HttpClient AccountProvider = new(new ScreeningRedirectHandler {
        InnerHandler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }
    }) { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 64 * 1024 };
    private static readonly MemoryCache Countries = new(new MemoryCacheOptions { SizeLimit = 8192 });

    private static async Task RequireCaptcha(Policy policy, string rule, bool requiredByDefault, JsonElement body, HttpContext http, CancellationToken ct)
    {
        if (!policy.Get(rule, requiredByDefault) || !policy.Get("security_captcha_enabled", false)) return;
        string? service = policy.Get<string?>("security_captcha_service", null);
        string? site = policy.Get<string?>("security_captcha_sitekey", null);
        string? secret = policy.Get<string?>("security_captcha_secret", null);
        string endpoint = service switch {
            "hcaptcha" => "https://api.hcaptcha.com/siteverify", "recaptcha" => "https://www.google.com/recaptcha/api/siteverify", _ => throw Unavailable("CAPTCHA configuration")
        };
        if (string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(site)) throw Unavailable("CAPTCHA configuration");
        AccountError Challenge(string[] codes) => new(Results.Json(new { captcha_key = codes, captcha_sitekey = site, captcha_service = service }, statusCode: 400));
        if (Text(body, "captcha_key", 8192) is not { Length: > 0 } response) throw Challenge(["captcha-required"]);
        var form = new Dictionary<string,string> { ["response"] = response, ["secret"] = secret, ["sitekey"] = site };
        if (Ip(http) is string ip) form["remoteip"] = ip;
        using var data = new FormUrlEncodedContent(form);
        try
        {
            using var answer = await AccountProvider.PostAsync(endpoint, data, ct);
            if (!answer.IsSuccessStatusCode) throw Unavailable("CAPTCHA verification");
            var json = await answer.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (json.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True) return;
            var errors = json.TryGetProperty("error-codes", out var values) && values.ValueKind == JsonValueKind.Array ?
                values.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Take(10).ToArray() : [];
            throw Challenge(errors.Length > 0 ? errors : ["invalid-input-response"]);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || e is OperationCanceledException && !ct.IsCancellationRequested) { throw Unavailable("CAPTCHA verification"); }
    }

    private static async Task<IResult> LocationMetadata(HttpContext http, SpacebarDatabase database, IConfiguration config, CancellationToken ct)
    {
        // discord-oss location-metadata.ts always answers the full shape, defaulting the country
        // to US when no lookup ran or returned nothing.
        var result = new Dictionary<string,object?> {
            ["consent_required"] = false,
            ["country_code"] = "US",
            ["promotional_email_opt_in"] = new { required = false, pre_checked = false }
        };
        var ip = http.Connection.RemoteIpAddress;
        if (ip is null || IPAddress.IsLoopback(ip)) return Results.Json(result);
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db, config, ct);
        if (policy.Get<string?>("security_ipdataApiKey", null) is not { Length: > 0 } key) return Results.Json(result);
        if (!Countries.TryGetValue(ip, out string? country))
        {
            try
            {
                var uri = new Uri(ScreeningProviders.IpData, Uri.EscapeDataString(ip.ToString()) + "?api-key=" + Uri.EscapeDataString(key));
                using var response = await AccountProvider.GetAsync(uri, ct);
                if (response.IsSuccessStatusCode)
                {
                    var lookup = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                    if (lookup.TryGetProperty("country_code", out var code) && code.ValueKind == JsonValueKind.String && code.GetString() is { Length: 2 } value && value.All(char.IsAsciiLetter))
                        country = value.ToUpperInvariant();
                }
            }
            catch (Exception e) when (e is HttpRequestException or JsonException || e is OperationCanceledException && !ct.IsCancellationRequested) { /* Optional upstream field. */ }
            Countries.Set(ip, country, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(country is null ? 1 : 720) });
        }
        if (country is not null) result["country_code"] = country;
        return Results.Json(result);
    }
}

/// <summary>
/// Base addresses for the third-party IP-reputation providers (IPData and AbuseIPDB). The real
/// hosts are the defaults, so nothing changes unless an operator (or a contract test) overrides
/// them. An override must be an absolute http(s) URL; plaintext http is only accepted for a
/// loopback listener, and user info, a query or a fragment is refused, so credentials can never be
/// smuggled into a base address. Configured once from <c>app.Configuration</c> in
/// <c>UserClientEndpoints.MapUserClient</c>; requests to the upstream hosts are then redirected to
/// the configured bases by <see cref="ScreeningRedirectHandler"/>.
/// </summary>
internal static class ScreeningProviders
{
    internal const string IpDataDefault = "https://eu-api.ipdata.co/";
    internal const string AbuseIpDbDefault = "https://api.abuseipdb.com";

    private static Uri ipData = new(IpDataDefault);
    private static Uri abuseIpDb = new(AbuseIpDbDefault);

    internal static Uri IpData => ipData;
    internal static Uri AbuseIpDb => abuseIpDb;

    internal static void Configure(IConfiguration configuration)
    {
        ipData = BaseUrl(configuration["Spacebar:Security:IpDataBaseUrl"], IpDataDefault);
        abuseIpDb = BaseUrl(configuration["Spacebar:Security:AbuseIpDbBaseUrl"], AbuseIpDbDefault);
    }

    private static Uri BaseUrl(string? configured, string fallback)
    {
        var text = string.IsNullOrWhiteSpace(configured) ? fallback : configured.Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) ||
            (url.Scheme != "https" && !(url.Scheme == "http" && url.IsLoopback)) ||
            url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0)
            return new Uri(fallback);
        return url;
    }

    /// <summary>The configured base for a known provider host, or null when the request is not
    /// one of the two screening providers (for example the CAPTCHA endpoints).</summary>
    internal static Uri? Redirect(Uri request)
    {
        Uri? target = request.Host switch
        {
            "eu-api.ipdata.co" => ipData,
            "api.abuseipdb.com" => abuseIpDb,
            _ => null
        };
        return target is null ? null : new Uri(target, request.PathAndQuery);
    }
}

/// <summary>Points the shared screening HttpClient at the configured provider bases without
/// changing any caller (including Authentication.cs's registration screen).</summary>
internal sealed class ScreeningRedirectHandler : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is { } uri && ScreeningProviders.Redirect(uri) is { } target)
            request.RequestUri = target;
        return base.SendAsync(request, cancellationToken);
    }
}
