// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar protocol: Copyright (C) Spacebar and Spacebar Contributors.
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Spacebar.Server;

public static class IntegrationEndpoints
{
    public static void AddSpacebarIntegrations(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ConnectionState>();
        services.AddSingleton<IntegrationSettings>();
        services.AddHostedService<IntegrationDefaults>();
        services.AddSingleton<KlipyGifs>();
        services.AddHttpClient(ProviderHttp.ClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Spacebar-Server/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
          .RemoveAllLoggers(); // Facebook and Klipy require a credential in the request URI.
    }

    public static void MapIntegrations(this WebApplication app)
    {
        UserConnectionEndpoints.Map(app);
        // client-metadata.json.ts authentication:"never". Only Bluesky publishes a document; every other name is unknown.
        app.MapGet("/api/connections/{connection_name}/client-metadata.json", ClientMetadata);
        app.MapGet("/api/connections", async (IntegrationSettings settings, CancellationToken ct) =>
            (await settings.ConnectionsAsync(ct)).ToDictionary(x => x.Key, x => new { enabled = x.Value.Available }))
            .AddEndpointFilter(InstanceEndpoints.RequireSession);
        app.MapGet("/api/connections/{connection_name}/authorize", AuthorizeAsync).AddEndpointFilter(InstanceEndpoints.RequireSession);
        app.MapPost("/api/connections/{connection_name}/callback", CallbackAsync);
        // discord-oss refresh.ts answers 204 under an explicit TODO and never exchanges a token.
        app.MapPost("/api/connections/{connection_name}/{connection_id}/refresh", () => Results.NoContent())
            .AddEndpointFilter(InstanceEndpoints.RequireSession);

        foreach (var operation in new[] { "search", "trending", "trending-gifs" })
            app.MapGet("/api/gifs/" + operation, (KlipyGifs gifs, HttpRequest request, CancellationToken ct) => gifs.ResultsAsync(operation, request, ct))
                .AddEndpointFilter(InstanceEndpoints.RequireSession);
        app.MapGet("/_spacebar/api/v1/integrations/gif", (KlipyGifs gifs, CancellationToken ct) => gifs.DiscoverAsync(ct));
        AdminInstanceIntegrations.Map(app);
    }

    private static async Task<IResult> ClientMetadata(string connection_name, HttpContext http, IntegrationSettings settings, SpacebarDatabase database, InstanceSettings instance, CancellationToken ct)
    {
        // Bluesky.isAvailable is false while third-party requests are off (ConnectionLoader) or the provider is disabled.
        if (connection_name != "bluesky" || !await settings.ThirdPartyAsync(ct)) return Error(http.Request, 400, 10017, "Unknown connection");
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, "SELECT [value] FROM dbo.connection_config WHERE [key]=N'bluesky_enabled';", null);
        var stored = await cmd.ExecuteScalarAsync(ct) as string;
        if (stored is not null && stored.Contains("false", StringComparison.OrdinalIgnoreCase))
            return Error(http.Request, 400, 10017, "Unknown connection");
        var (origin, _) = await settings.ConnectionOriginAsync(ct);
        if (origin is null) return Error(http.Request, 400, 10017, "Unknown connection");
        var api = instance.Api.TrimEnd('/');
        var baseUrl = api.StartsWith("https://", StringComparison.Ordinal) ? api : origin + "/api/v9";
        var metadata = baseUrl + "/connections/bluesky/client-metadata.json";
        var redirect = origin + "/connections/bluesky/callback";
        var host = new Uri(origin).Host;
        var loopback = host is "localhost" or "127.0.0.1" or "[::1]";
        if (loopback) redirect = new UriBuilder(redirect) { Host = "127.0.0.1" }.Uri.AbsoluteUri;
        var clientId = loopback ? "http://localhost?redirect_uri=" + Uri.EscapeDataString(redirect) + "&scope=atproto" : metadata;
        http.Response.Headers.CacheControl = "public, max-age=300";
        return Results.Ok(new
        {
            client_id = clientId, client_name = instance.Name, client_uri = origin, application_type = "web",
            grant_types = new[] { "authorization_code" }, response_types = new[] { "code" }, redirect_uris = new[] { redirect },
            scope = "atproto", token_endpoint_auth_method = "none", dpop_bound_access_tokens = true,
        });
    }

    private static async Task<IResult> AuthorizeAsync(string connection_name, HttpContext http, IntegrationSettings settings,
        ConnectionState states, SpacebarDatabase database, InstanceSettings instance, IConfiguration configuration, CancellationToken ct)
    {
        if (connection_name == "bluesky")
            return await BlueskyLinking.AuthorizeAsync(http, settings, states, database, instance, configuration, ct);
        if (connection_name == "lastfm") return await LastFmNowPlaying.AuthorizeAsync(http, settings, states, ct);
        if (!ConnectionProviders.All.TryGetValue(connection_name, out var provider)) return UnknownProvider(http.Request);
        var options = (await settings.ConnectionsAsync(ct))[provider.Id];
        if (!options.Available) return DisabledProvider(http.Request);
        var redirect = await settings.RedirectUriAsync(provider.Id, ct);
        if (redirect is null) return FieldError(http.Request, "provider_id", "This connection has no valid frontend callback configured.");
        var verifier = provider.Id == "twitter" ? WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32)) : null;
        var grant = new ConnectionGrant(ClientCompatibility.UserId(http), options.ClientId!, redirect, verifier);
        var state = states.Issue(provider.Id, grant);
        if (state is null) return Error(http.Request, 429, 0, "Too many pending connection requests.");
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { url = provider.AuthorizationUrl(state, grant) });
    }

    private static async Task<IResult> CallbackAsync(string connection_name, HttpContext http, IntegrationSettings settings,
        ConnectionState states, IHttpClientFactory clients, SpacebarDatabase database, SpacebarSnowflake snowflakes, SpacebarEvents events, InstanceSettings instance, IConfiguration configuration, CancellationToken ct)
    {
        var request = http.Request;
        if (connection_name == "bluesky")
            return await BlueskyLinking.CallbackAsync(http, settings, states, database, snowflakes, events, instance, configuration, ct);
        if (connection_name == "lastfm")
            return await LastFmNowPlaying.CallbackAsync(http, settings, states, clients, database, snowflakes, events, ct);
        if (!ConnectionProviders.All.TryGetValue(connection_name, out var provider)) return UnknownProvider(request);
        var options = (await settings.ConnectionsAsync(ct))[provider.Id];
        if (!options.Available) return DisabledProvider(request);
        if (!request.HasJsonContentType()) return Results.StatusCode(415);
        const int bodyLimit = 32768;
        if (request.ContentLength > bodyLimit) return Results.StatusCode(413);
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size && (size.MaxRequestBodySize is null || size.MaxRequestBodySize > bodyLimit))
            size.MaxRequestBodySize = bodyLimit;
        JsonElement body;
        try { body = await request.ReadFromJsonAsync<JsonElement>(ct); }
        catch (JsonException) { return Error(request, 400, 50109, "The request body contains invalid JSON."); }
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String)
            return FieldError(request, "state", "A state is required.");
        if (!body.TryGetProperty("friend_sync", out var sync) || sync.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return FieldError(request, "friend_sync", "Expected a boolean.");
        if (!body.TryGetProperty("insecure", out var insecure) || insecure.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return FieldError(request, "insecure", "Expected a boolean.");
        if (!body.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.String || code.GetString() is not { Length: > 0 and <= 8192 } authCode)
            return FieldError(request, "code", "An authorization code is required.");
        var grant = states.Take(provider.Id, state.GetString()!);
        if (grant is null || grant.ClientId != options.ClientId) return Error(request, 400, 50012, "Invalid OAuth2 state");

        using var client = clients.CreateClient(ProviderHttp.ClientName);
        ExternalConnection connection;
        try { connection = await provider.ConnectAsync(client, grant, options.ClientSecret!, authCode, ct); }
        catch (ProviderResponseException) { return Error(request, 400, 0, "General error (such as a malformed request body, amongst other things)"); }

        // Serialize link creation on the local user, including concurrent callbacks on different server instances.
        // Duplicate callbacks for an already-linked identity must not reset preferences or emit another event.
        var id = snowflakes.Next();
        var identity = connection.Identity;
        await using var db = await database.OpenAsync(ct);
        await using var tx = db.BeginTransaction();
        await using var command = AccountSql.Command(db, """
            IF EXISTS (SELECT 1 FROM dbo.users WITH (UPDLOCK, ROWLOCK) WHERE id=@user AND deleted=0 AND disabled=0)
                INSERT INTO dbo.connected_accounts (id,user_id,external_id,type,name,friend_sync,revoked,show_activity,verified,
                                                    visibility,integrations,metadata_visibility,two_way_link,token_data)
                OUTPUT inserted.id
                SELECT @id,@user,@external,@provider,@name,@sync,0,0,@verified,0,N'[]',0,0,@token
                WHERE NOT EXISTS (SELECT 1 FROM dbo.connected_accounts WHERE user_id=@user AND type=@provider AND external_id=@external);
            """, tx, ("id", id), ("user", grant.UserId), ("external", identity.Id), ("provider", provider.Id), ("name", identity.Name),
            ("sync", sync.GetBoolean()), ("verified", identity.Verified), ("token", connection.TokenData));
        var inserted = await command.ExecuteScalarAsync(ct) is long;
        await tx.CommitAsync(ct);
        if (inserted)
            events.PublishToUser(grant.UserId, "USER_CONNECTIONS_UPDATE", new
            {
                id = AccountSql.Id(id), user_id = AccountSql.Id(grant.UserId), external_id = identity.Id, type = provider.Id, name = identity.Name,
                friend_sync = sync.GetBoolean(), verified = identity.Verified, revoked = false, show_activity = 0,
                visibility = 0, integrations = Array.Empty<string>(), metadata_visibility = 0, two_way_link = false
            });
        return Results.NoContent();
    }

    private static IResult UnknownProvider(HttpRequest req) => FieldError(req, "provider_id", "This field must be one of (" + string.Join(", ", ConnectionProviders.All.Keys) + ")", "BASE_TYPE_CHOICES");
    internal static IResult DisabledProvider(HttpRequest req) => FieldError(req, "provider_id", "This connection has been disabled server-side.");
    internal static IResult Error(HttpRequest req, int status, int code, string message) => Results.Json(new
    { code, message, request = SpacebarHttp.RequestLine(req) }, statusCode: status);
    internal static IResult FieldError(HttpRequest req, string field, string message, string code = "BASE_TYPE_INVALID") => Results.BadRequest(new
    {
        code = 50035, message = "Invalid Form Body", errors = new Dictionary<string, object> { [field] = new { _errors = new[] { new { code, message } } } },
        request = SpacebarHttp.RequestLine(req)
    });
}
