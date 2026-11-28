using Microsoft.AspNetCore.Routing;
using System.Security.Cryptography;
using Spacebar.Server;

var migrateOnly = args.Contains("--migrate", StringComparer.Ordinal);
var listRoutes = args.Contains("--list-routes", StringComparer.Ordinal);
var builder = WebApplication.CreateBuilder(args.Where(a => a is not "--migrate" and not "--list-routes").ToArray());
UpstreamConfiguration.AddFile(builder.Configuration, builder.Environment.ContentRootPath);
if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]) && string.IsNullOrWhiteSpace(builder.Configuration["HTTP_PORTS"]) && string.IsNullOrWhiteSpace(builder.Configuration["HTTPS_PORTS"]))
    builder.WebHost.UseUrls("http://localhost:3001");
builder.Services.AddSingleton<SpacebarDatabase>();
builder.Services.AddSingleton<SpacebarSnowflake>();
builder.Services.AddSingleton<SpacebarSessions>();
builder.Services.AddSingleton<SpacebarEvents>();
builder.Services.AddGatewayReplication();
builder.Services.AddSingleton<InstanceSettings>();
builder.Services.AddSpacebarIntegrations();
builder.Services.AddCountryLookup();
builder.Services.AddSpacebarOperations();
builder.Services.AddSpacebarPreviews();
builder.Services.AddSpacebarAdmin(builder.Configuration);
var origins = builder.Configuration.GetSection("Spacebar:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
{
    if (origins.Length > 0)
        policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod().AllowCredentials().SetPreflightMaxAge(TimeSpan.FromMinutes(1));
}));

await using var app = builder.Build();
if (migrateOnly || !listRoutes)
{
    var database = app.Services.GetRequiredService<SpacebarDatabase>();
    await DatabaseMigrations.ApplyAsync(database, app.Lifetime.ApplicationStopping);
    if (migrateOnly) return;
    await app.Services.GetRequiredService<InstanceSettings>().LoadIdentityAsync(database, app.Services.GetRequiredService<SpacebarSnowflake>(), app.Lifetime.ApplicationStopping);
}

app.Use(ApiVersionPath.Normalize);
app.UseWebSockets();
app.UseRouting();
app.UseSpacebarOperations();
app.UseCors();
app.Use(async (context, next) =>
{
    if (HttpMethods.IsOptions(context.Request.Method))
    {
        context.Response.StatusCode = StatusCodes.Status204NoContent;
        return;
    }
    if (!context.Request.Cookies.ContainsKey("__sb_sessid"))
    {
        var fingerprint = RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", 32);
        context.Response.Cookies.Append("__sb_sessid", fingerprint, new CookieOptions { Secure = true, HttpOnly = true, SameSite = SameSiteMode.None, Path = "/" });
    }
    await next(context);
});
app.UseStatusCodePages(async status =>
{
    var http = status.HttpContext;
    if (http.Response.StatusCode == 404 && http.GetEndpoint() is null && http.Request.Path.StartsWithSegments("/api"))
        await http.Response.WriteAsJsonAsync(new { message = "Endpoint not found", code = 404, request = $"{http.Request.Method} /{http.Request.QueryString}" });
});
app.UseSpacebarValidation();
app.MapInstance();
app.MapInstancePolicy();
app.MapClientCompatibility();
app.MapUserClient();
app.MapAvatarDecorations();
app.MapTeams();
app.MapReports();
app.MapAccounts();
app.MapSettingsProto();
app.MapGateway();
app.MapGuilds();
app.MapChat();
app.MapMedia();
app.MapApplications();
app.MapPreviews();
app.MapUApiDisclosures();
app.MapCommunity();
app.MapIntegrations();

if (listRoutes)
{
    var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints)
        .OfType<RouteEndpoint>().SelectMany(e =>
            (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["*"])
                .Select(method => $"{method} {e.RoutePattern.RawText}"))
        .Order(StringComparer.Ordinal);
    foreach (var route in routes) Console.WriteLine(route);
    return;
}

await app.RunAsync();
