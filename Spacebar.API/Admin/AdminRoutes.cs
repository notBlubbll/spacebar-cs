// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static partial class AdminRoutes
{
    internal static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/ping", () => new { ok = true });
        group.MapGet("/whoami", (HttpContext http) => new { role = "operator", certificate_sha256 = http.Connection.ClientCertificate!.GetCertHashString(HashAlgorithmName.SHA256) });
        void Route(string method, string path, Func<Request, Task<IResult>> action) =>
            group.MapMethods(path, [method], (Func<HttpContext, Task<IResult>>)(http => Run(http, action)));
        Route("GET", "/users", Users);
        Route("GET", "/users/{id:long:min(1)}", Users);
        Route("DELETE", "/users/{id:long:min(1)}", DeleteUser);
        Route("GET", "/guilds", Guilds);
        Route("POST", "/guilds/{id:long:min(1)}/force_join", ForceJoin);
        Route("DELETE", "/channels/{id:long:min(1)}", DeleteChannel);
        Route("GET", "/discovery/guilds", Discovery);
        Route("GET", "/discovery/guilds/{id:long:min(1)}", Discovery);
        Route("PATCH", "/discovery/guilds/{id:long:min(1)}", UpdateDiscovery);
        Route("GET", "/media/sticker", Stickers);
        Route("GET", "/media/user/{id:long:min(1)}/attachments", Attachments);
        Route("GET", "/Configuration", ReadConfiguration);
        Route("POST", "/Configuration", WriteConfiguration);
        // SQL-backed settings are loaded per request by their native consumers.
        group.MapPost("/Configuration/ReloadConfig", () => Results.Ok());
    }

    private static async Task<IResult> Run(HttpContext http, Func<Request, Task<IResult>> action)
    {
        var services = http.RequestServices;
        var ct = http.RequestAborted;
        await using var connection = await services.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        await using var tx = HttpMethods.IsGet(http.Request.Method) ? null :
            (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var request = new Request(http, new GuildStore(connection, tx, ct), services.GetRequiredService<SpacebarSnowflake>());
        try
        {
            var response = await action(request);
            if (response is IStatusCodeHttpResult { StatusCode: >= 400 }) return response;
            if (tx is not null) await tx.CommitAsync(ct);
            var events = services.GetRequiredService<SpacebarEvents>();
            foreach (var (recipient, name, data) in request.Events) events.PublishToUser(recipient, name, data);
            return response;
        }
        catch (AdminError e) { return Results.Json(new { message = e.Message }, statusCode: e.Status); }
        catch (GuildError e) { return e.Result; }
    }

    private sealed class AdminError(int status, string message) : Exception(message) { public int Status { get; } = status; }

    private static readonly JsonSerializerOptions SqlNames = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static readonly JsonSerializerOptions Input = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false };

    private sealed class Request(HttpContext http, GuildStore store, SpacebarSnowflake ids)
    {
        internal GuildStore Db => store;
        internal long Next() => ids.Next();
        internal GuildRequest ForGuild(long subject) => new(http, store, subject, ids);
        internal long? Id => http.Request.RouteValues.TryGetValue("id", out var id) ? long.Parse((string)id!, CultureInfo.InvariantCulture) : null;
        internal List<(long User, string Name, object Data)> Events { get; } = [];
        internal string? Query(string key) => http.Request.Query.TryGetValue(key, out var value)
            ? value.Count == 1 ? value[0] : throw new AdminError(400, $"Duplicate {key}.") : null;
        internal bool Flag(string key) => Query(key) is not { } text ? false : bool.TryParse(text, out var b) ? b : throw new AdminError(400, $"Invalid {key}.");
        internal int Number(string key, int fallback, int min, int max) => Query(key) is not { } text ? fallback :
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max ? n : throw new AdminError(400, $"Invalid {key}.");

        internal async Task<T> Body<T>() where T : class
        {
            if (!http.Request.HasJsonContentType()) throw new AdminError(415, "Expected application/json.");
            try { return await http.Request.ReadFromJsonAsync<T>(Input, http.RequestAborted) ?? throw new AdminError(400, "Expected a JSON object."); }
            catch (JsonException) { throw new AdminError(400, "Invalid JSON body."); }
        }

        // Only server-owned projections, predicates and sort expressions reach SQL text.
        internal async Task<IResult> Projection<T>(string select, string ordering, bool one = false, params (string, object?)[] args)
        {
            var sql = "SELECT (" + select + " ORDER BY " + ordering + " OFFSET @skip ROWS FETCH NEXT @limit ROWS ONLY FOR JSON PATH)";
            var json = (string?)await Db.Scalar(sql, [.. args, ("skip", one ? 0 : Number("skip", 0, 0, int.MaxValue)), ("limit", one ? 1 : Number("limit", 100, 1, 500))]);
            var rows = JsonSerializer.Deserialize<List<T>>(json ?? "[]", SqlNames)!;
            return one ? rows.Count == 0 ? Results.NotFound() : Results.Json(rows[0], Wire) : Results.Json(rows, Wire);
        }
    }
}
