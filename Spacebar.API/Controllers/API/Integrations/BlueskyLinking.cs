// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss e9d908f3 src/connections/Bluesky/index.ts. Authorize resolves the handle, reads the
// PDS authorization server and pushes the request with a DPoP proof. The callback exchanges the
// code and links the DID. Nothing is fetched while externalRequests.thirdParty is off.
using System.Security.Cryptography;
using System.Text.Json;

namespace Spacebar.Server;

internal static class BlueskyLinking
{
    private const string Scope = "atproto";

    internal static async Task<IResult> AuthorizeAsync(HttpContext http, IntegrationSettings settings, ConnectionState states, SpacebarDatabase database, InstanceSettings instance, IConfiguration configuration, CancellationToken ct)
    {
        if (!await AvailableAsync(settings, database, ct)) return IntegrationEndpoints.DisabledProvider(http.Request);
        var (origin, redirect, clientId) = await IdentityAsync(settings, instance, ct);
        if (origin is null || redirect is null || clientId is null)
            return IntegrationEndpoints.FieldError(http.Request, "provider_id", "This connection has no valid frontend callback configured.");
        var handle = http.Request.Query["handle"].ToString();
        if (handle.Length > 256) handle = handle[..256];
        var target = BlueskyAtproto.NormalizeHandle(handle);
        if (target is null)
            return IntegrationEndpoints.FieldError(http.Request, "handle", "Enter your Bluesky handle, like example.bsky.social.", "BLUESKY_HANDLE_INVALID");
        var network = Network(configuration);
        var did = target.Did ?? await BlueskyAtproto.ResolveHandleAsync(network, target.Handle!, ct);
        if (did is null)
            return IntegrationEndpoints.FieldError(http.Request, "handle", $"We couldn't find a Bluesky account for {target.Handle}. Check the spelling and try again.", "BLUESKY_HANDLE_INVALID");
        var document = await BlueskyAtproto.ResolveDidAsync(network, did, ct);
        var pds = document is null ? null : BlueskyAtproto.PdsEndpoint(document);
        var server = pds is null ? null : await BlueskyAtproto.AuthorizationServerForAsync(network, pds, ct);
        if (server is null)
            return IntegrationEndpoints.FieldError(http.Request, "handle", "We couldn't reach the server that hosts this Bluesky account. Try again in a moment.", "BLUESKY_HANDLE_INVALID");

        using var key = BlueskyAtproto.CreateDpopKey();
        var (verifier, challenge) = BlueskyAtproto.PkcePair();
        var pending = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["verifier"] = verifier, ["key"] = key.ExportECPrivateKeyPem(), ["issuer"] = server.Issuer, ["token"] = server.TokenEndpoint,
        });
        var state = states.Issue("bluesky", new ConnectionGrant(ClientCompatibility.UserId(http), clientId, redirect, verifier, pending));
        if (state is null) return IntegrationEndpoints.Error(http.Request, 429, 0, "Too many pending connection requests.");
        var form = new Dictionary<string, string>
        {
            ["client_id"] = clientId, ["response_type"] = "code", ["redirect_uri"] = redirect,
            ["scope"] = Scope, ["state"] = state, ["code_challenge"] = challenge, ["code_challenge_method"] = "S256",
            ["login_hint"] = target.Handle ?? did,
        };
        var body = string.Join("&", form.Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
        var pushed = await BlueskyAtproto.DpopPostAsync(network, server.PushedAuthorizationRequestEndpoint, body, key, null, ct);
        var requestUri = pushed is { Status: < 300 } result && result.Body.TryGetProperty("request_uri", out var uri) && uri.ValueKind == JsonValueKind.String
            ? uri.GetString() : null;
        if (requestUri is null)
        {
            states.Take("bluesky", state);
            return IntegrationEndpoints.FieldError(http.Request, "handle", "The Bluesky sign in page couldn't be opened. Try again in a moment.", "BLUESKY_HANDLE_INVALID");
        }
        if (pushed?.Nonce is { } nonce)
        {
            var stored = JsonSerializer.Deserialize<Dictionary<string, string>>(pending)!;
            stored["nonce"] = nonce;
            states.ReplaceExtra("bluesky", state, JsonSerializer.Serialize(stored));
        }
        var url = new UriBuilder(server.AuthorizationEndpoint) { Query = "client_id=" + Uri.EscapeDataString(clientId) + "&request_uri=" + Uri.EscapeDataString(requestUri) };
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { url = url.Uri.AbsoluteUri });
    }

    internal static async Task<IResult> CallbackAsync(HttpContext http, IntegrationSettings settings, ConnectionState states,
        SpacebarDatabase database, SpacebarSnowflake snowflakes, SpacebarEvents events, InstanceSettings instance, IConfiguration configuration, CancellationToken ct)
    {
        if (!await AvailableAsync(settings, database, ct)) return IntegrationEndpoints.DisabledProvider(http.Request);
        var (origin, redirect, clientId) = await IdentityAsync(settings, instance, ct);
        if (origin is null || redirect is null || clientId is null) return IntegrationEndpoints.DisabledProvider(http.Request);
        if (!http.Request.HasJsonContentType()) return Results.StatusCode(415);
        JsonElement body;
        try { body = await http.Request.ReadFromJsonAsync<JsonElement>(ct); }
        catch (JsonException) { return IntegrationEndpoints.Error(http.Request, 400, 50109, "The request body contains invalid JSON."); }
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("state", out var stateEl) || stateEl.ValueKind != JsonValueKind.String)
            return IntegrationEndpoints.FieldError(http.Request, "state", "A state is required.");
        // ConnectionCallbackSchema marks friend_sync optional; only a present value is type-checked.
        bool friendSync=false;
        if (body.TryGetProperty("friend_sync", out var sync))
        {
            if (sync.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return IntegrationEndpoints.FieldError(http.Request, "friend_sync", "Expected a boolean.");
            friendSync=sync.GetBoolean();
        }
        var grant = states.Take("bluesky", stateEl.GetString()!);
        if (grant?.Extra is null) return IntegrationEndpoints.Error(http.Request, 400, 50012, "Invalid OAuth2 state");
        var pending = JsonSerializer.Deserialize<Dictionary<string, string>>(grant.Extra);
        if (pending is null || !pending.TryGetValue("issuer", out var issuer) || !pending.TryGetValue("token", out var tokenEndpoint)
            || !pending.TryGetValue("verifier", out var verifier) || !pending.TryGetValue("key", out var pem))
            return IntegrationEndpoints.Error(http.Request, 400, 50012, "Invalid OAuth2 state");
        var code = body.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.String ? codeEl.GetString() : null;
        if (string.IsNullOrEmpty(code)) return IntegrationEndpoints.Error(http.Request, 400, 0, "Bluesky: the sign in was cancelled.");
        var iss = body.TryGetProperty("iss", out var issEl) && issEl.ValueKind == JsonValueKind.String ? issEl.GetString() : null;
        if (iss != issuer) return IntegrationEndpoints.Error(http.Request, 400, 0, "Bluesky: the sign in came back from a different server than expected.");

        using var key = ECDsa.Create();
        try { key.ImportFromPem(pem); }
        catch (CryptographicException) { return IntegrationEndpoints.Error(http.Request, 400, 50012, "Invalid OAuth2 state"); }
        var form = "grant_type=authorization_code&code=" + Uri.EscapeDataString(code) + "&redirect_uri=" + Uri.EscapeDataString(redirect)
            + "&client_id=" + Uri.EscapeDataString(clientId) + "&code_verifier=" + Uri.EscapeDataString(verifier);
        var network = Network(configuration);
        pending.TryGetValue("nonce", out var nonce);
        var token = await BlueskyAtproto.DpopPostAsync(network, tokenEndpoint, form, key, nonce, ct);
        var sub = token is { Status: < 300 } result && result.Body.TryGetProperty("sub", out var subEl) && subEl.ValueKind == JsonValueKind.String ? subEl.GetString() : null;
        var scope = token is { Status: < 300 } scoped && scoped.Body.TryGetProperty("scope", out var scopeEl) && scopeEl.ValueKind == JsonValueKind.String ? scopeEl.GetString() : null;
        if (sub is null || !BlueskyAtproto.IsAtprotoDid(sub) || scope?.Split(' ').Contains(Scope) != true)
            return IntegrationEndpoints.Error(http.Request, 400, 0, "Bluesky: the sign in couldn't be completed. Try connecting again.");
        var document = await BlueskyAtproto.ResolveDidAsync(network, sub, ct);
        var pds = document is null ? null : BlueskyAtproto.PdsEndpoint(document);
        var server = pds is null ? null : await BlueskyAtproto.AuthorizationServerForAsync(network, pds, ct);
        if (document is null || server?.Issuer != issuer)
            return IntegrationEndpoints.Error(http.Request, 400, 0, "Bluesky: the account isn't hosted by the server that signed you in.");
        var claimed = BlueskyAtproto.ClaimedHandle(document);
        var name = claimed is not null && await BlueskyAtproto.ResolveHandleAsync(network, claimed, ct) == sub ? claimed : sub;
        return await StoreAsync(database, snowflakes, events, grant.UserId, sub, name, friendSync, ct);
    }

    // Default is the live network. A contract may point every host at one loopback origin.
    private static IAtprotoNetwork Network(IConfiguration configuration) =>
        configuration["Spacebar:Connections:bluesky:networkOrigin"] is { Length: > 0 } origin
            ? BlueskyAtproto.Stub(origin)
            : BlueskyAtproto.Live(configuration.GetValue("Spacebar:Security:allowPrivateNetworkRequests", false));

    // Bluesky.isAvailable: third-party requests on, an origin to publish, and bluesky_enabled not stored as false.
    // The row is absent until an operator writes it; absence keeps the upstream default of enabled.
    internal static async Task<bool> AvailableAsync(IntegrationSettings settings, SpacebarDatabase database, CancellationToken ct)
    {
        if (!await settings.ThirdPartyAsync(ct)) return false;
        if (await settings.ConnectionOriginAsync(ct) is (null, _)) return false;
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, "SELECT [value] FROM dbo.connection_config WHERE [key]=N'bluesky_enabled';", null);
        var stored = await cmd.ExecuteScalarAsync(ct) as string;
        return stored is null || !stored.Contains("false", StringComparison.OrdinalIgnoreCase);
    }

    // Same client id and loopback redirect as GET /connections/bluesky/client-metadata.json.
    private static async Task<(string? Origin, string? Redirect, string? ClientId)> IdentityAsync(IntegrationSettings settings, InstanceSettings instance, CancellationToken ct)
    {
        var (origin, _) = await settings.ConnectionOriginAsync(ct);
        if (origin is null) return (null, null, null);
        var api = instance.Api.TrimEnd('/');
        var baseUrl = api.StartsWith("https://", StringComparison.Ordinal) ? api : origin + "/api/v9";
        var redirect = origin + "/connections/bluesky/callback";
        var host = new Uri(origin).Host;
        var loopback = host is "localhost" or "127.0.0.1" or "[::1]";
        if (loopback) redirect = new UriBuilder(redirect) { Host = "127.0.0.1" }.Uri.AbsoluteUri;
        var clientId = loopback
            ? "http://localhost?redirect_uri=" + Uri.EscapeDataString(redirect) + "&scope=" + Scope
            : baseUrl + "/connections/bluesky/client-metadata.json";
        return (origin, redirect, clientId);
    }

    private static async Task<IResult> StoreAsync(SpacebarDatabase database, SpacebarSnowflake snowflakes, SpacebarEvents events,
        long userId, string did, string name, bool friendSync, CancellationToken ct)
    {
        var id = snowflakes.Next();
        await using var db = await database.OpenAsync(ct);
        await using var tx = db.BeginTransaction();
        await using var command = AccountSql.Command(db, """
            IF EXISTS (SELECT 1 FROM dbo.users WITH (UPDLOCK, ROWLOCK) WHERE id=@user AND deleted=0 AND disabled=0)
                INSERT INTO dbo.connected_accounts (id,user_id,external_id,type,name,friend_sync,revoked,show_activity,verified,
                                                    visibility,integrations,metadata_visibility,two_way_link)
                OUTPUT inserted.id
                SELECT @id,@user,@external,N'bluesky',@name,@sync,0,0,1,1,N'[]',0,0
                WHERE NOT EXISTS (SELECT 1 FROM dbo.connected_accounts WHERE user_id=@user AND type=N'bluesky' AND external_id=@external);
            """, tx, ("id", id), ("user", userId), ("external", did), ("name", name), ("sync", friendSync));
        var inserted = await command.ExecuteScalarAsync(ct) is long;
        await tx.CommitAsync(ct);
        if (inserted)
            events.PublishToUser(userId, "USER_CONNECTIONS_UPDATE", new
            {
                id = AccountSql.Id(id), user_id = AccountSql.Id(userId), external_id = did, type = "bluesky", name,
                friend_sync = friendSync, verified = true, revoked = false, show_activity = 0,
                visibility = 1, integrations = Array.Empty<string>(), metadata_visibility = 0, two_way_link = false
            });
        return Results.NoContent();
    }
}
