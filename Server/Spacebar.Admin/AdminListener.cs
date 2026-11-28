// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class AdminRegistration
{
    public static void AddSpacebarAdmin(this IServiceCollection services, IConfiguration configuration)
    {
        if (configuration.GetValue<bool>("Spacebar:Admin:Enabled"))
            services.AddHostedService<AdminListener>();
    }
}

// A second Kestrel host shares native SQL, ID generation and committed event delivery,
// but never inherits the public host's listeners, endpoints, forwarded headers, or CORS.
internal sealed class AdminListener(IConfiguration config, SpacebarDatabase database, SpacebarSnowflake ids,
    SpacebarEvents events, ILogger<AdminListener> log) : IHostedService, IAsyncDisposable
{
    private WebApplication? listener;
    private X509Certificate2? serverCertificate;

    public async Task StartAsync(CancellationToken ct)
    {
        var options = config.GetSection("Spacebar:Admin");
        var port = options.GetValue<int>("Port");
        if (port is < 1 or > 65535) throw new InvalidOperationException("Set Spacebar:Admin:Port to a dedicated TCP port.");
        var serverPin = Pin(options["ServerCertificateSha256"]);
        var operators = (options.GetSection("ClientCertificateSha256").Get<string[]>() ?? [])
            .Select(Pin).ToHashSet(StringComparer.Ordinal);
        if (operators.Count == 0 || operators.Contains(serverPin))
            throw new InvalidOperationException("Configure separate server and operator certificate fingerprints.");
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        serverCertificate = store.Certificates.FindByThumbprint(HashAlgorithmName.SHA256, serverPin).SingleOrDefault();
        if (serverCertificate is not { HasPrivateKey: true } || !Usable(serverCertificate, "1.3.6.1.5.5.7.3.1"))
            throw new InvalidOperationException("The configured server-auth certificate with private key must be valid in CurrentUser/My.");

        bool Authorized(X509Certificate2 cert) => Usable(cert, "1.3.6.1.5.5.7.3.2") && operators.Contains(cert.GetCertHashString(HashAlgorithmName.SHA256));
        var builder = WebApplication.CreateEmptyBuilder(new() { EnvironmentName = Environments.Production });
        builder.WebHost.UseKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = 32 * 1024;
            kestrel.Listen(IPAddress.Loopback, port, endpoint => endpoint.UseHttps(https =>
            {
                https.ServerCertificate = serverCertificate;
                https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                // Exact leaf pins are the trust anchors; TLS verifies proof of possession.
                https.ClientCertificateValidation = (cert, _, _) => Authorized(cert);
            }));
        });
        builder.Services.AddRouting();
        builder.Services.AddSingleton(database);
        builder.Services.AddSingleton(ids);
        builder.Services.AddSingleton(events);
        listener = builder.Build();
        listener.Use(async (http, next) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var cert = await http.Connection.GetClientCertificateAsync(http.RequestAborted);
            if (!http.Request.IsHttps || cert is null || !Authorized(cert) ||
                http.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote) ||
                http.Request.Headers.ContainsKey("Origin") || http.Request.Headers.ContainsKey("Sec-Fetch-Site"))
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (!HttpMethods.IsGet(http.Request.Method) && http.Request.Headers["X-Spacebar-Admin-Action"] != "1")
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            try { await next(http); }
            catch (SqlException error) when (!http.Response.HasStarted)
            {
                // SQL errors can contain values from private rows. Only log the number.
                log.LogWarning("Admin database operation failed ({Number})", error.Number);
                http.Response.StatusCode = error.Number is 547 or 2601 or 2627 or 1205 ? 409 : 500;
            }
            catch (BadHttpRequestException error) when (!http.Response.HasStarted) { http.Response.StatusCode = error.StatusCode; }
        });
        AdminRoutes.Map(listener.MapGroup("/_spacebar/admin"));
        await listener.StartAsync(ct);
        log.LogInformation("Admin API listening on https://127.0.0.1:{Port}/_spacebar/admin", port);
    }

    private static string Pin(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit)
        ? value.ToUpperInvariant() : throw new InvalidOperationException("Expected a SHA-256 certificate fingerprint (64 hexadecimal digits).");

    private static bool Usable(X509Certificate2 cert, string purpose) => DateTime.UtcNow >= cert.NotBefore.ToUniversalTime() &&
        DateTime.UtcNow < cert.NotAfter.ToUniversalTime() && cert.Extensions.OfType<X509EnhancedKeyUsageExtension>()
            .Any(eku => eku.EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == purpose));

    public Task StopAsync(CancellationToken ct) => listener?.StopAsync(ct) ?? Task.CompletedTask;
    public async ValueTask DisposeAsync()
    {
        if (listener is not null) await listener.DisposeAsync();
        serverCertificate?.Dispose();
    }
}
