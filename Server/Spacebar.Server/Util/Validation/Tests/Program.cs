// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Spacebar.Server;

// Optional independent differential pass: pipe the pinned Ajv oracle's JSON lines here.
if (args is ["--oracle-stdin"])
{
    var validator = new RequestSchemas(new ContractRoutes().SchemaNames);
    var names = new HashSet<string>();
    int total = 0, failures = 0;
    while (await Console.In.ReadLineAsync() is { } line)
    {
        using var row = JsonDocument.Parse(line);
        var example = row.RootElement;
        string name = example.GetProperty("schema").GetString()!;
        names.Add(name);
        var input = JsonNode.Parse(example.GetProperty("input").GetRawText());
        var result = validator.Evaluate(name, ref input);
        var valid = example.GetProperty("valid").GetBoolean();
        if (result.IsValid != valid || valid && !JsonNode.DeepEquals(input, JsonNode.Parse(example.GetProperty("normalized").GetRawText())))
        {
            if (++failures <= 10) Console.Error.WriteLine($"{line}\nNative: {result.IsValid}, {input?.ToJsonString()}");
        }
        total++;
    }
    if (total == 0 || failures != 0) throw new Exception($"{failures} differences in {total} Ajv fixture comparisons.");
    Console.WriteLine($"{total} Ajv comparisons passed across {names.Count} request schemas (validity and accepted values).");
    return;
}

var builder = WebApplication.CreateBuilder();
builder.Logging.ClearProviders();
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Services.AddSingleton<SpacebarDatabase>(); // No connection string: unexpected DB access fails the fixture.
builder.Services.AddSingleton<SpacebarSessions>();
await using var app = builder.Build();
app.Use(ApiVersionPath.Normalize);
app.UseRouting();
app.UseSpacebarValidation();
var handled = 0;
async Task<object> Echo(HttpContext http)
{
    handled++;
    using var reader = new StreamReader(http.Request.Body);
    return new { body = await reader.ReadToEndAsync(), type = http.Request.ContentType };
}
app.MapPost("/api/auth/register", (Func<HttpContext,Task<object>>)Echo);
app.MapPost("/api/auth/login", (JsonElement body) => body); // Real minimal-API body binding, after middleware.
app.MapPost("/api/webhooks/{webhookId:long}/{token}", (Func<HttpContext,Task<object>>)Echo);
app.MapPatch("/api/webhooks/{webhookId:long}/{token}", (JsonElement body) => body);
app.MapPatch("/api/users/@me/settings-proto/{version:int}/json", (Func<HttpContext,Task<object>>)Echo);
app.MapPost("/api/channels/{channelId:long}/messages", (Func<HttpContext,Task<object>>)Echo);
app.MapDelete("/api/channels/{channelId:long}/messages/ack", (Func<HttpContext,Task<object>>)Echo);
app.MapDelete("/api/channels/{channelId:long}/attachments/{**upload}", (Func<HttpContext,Task<object>>)Echo);
string[] protectedGets = ["/api/users/@me", "/api/users/@me/channels", "/api/guilds/{id:long}",
    "/api/channels/{id:long}/messages", "/api/auth/whoami", "/api/connections", "/api/policies/stats"];
foreach (var path in protectedGets) app.MapGet(path, () => { handled++; return Results.Ok(); });
app.MapGet("/api/webhooks/{webhookId:long}/{token}", () => { handled++; return Results.NotFound(new { code = 10015 }); });
await app.StartAsync();
using var client = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
int cases = 0;

async Task<JsonElement> Request(string method, string path, string body, int expected, string mime = "application/json", string? auth = null)
{
    using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = new StringContent(body, Encoding.UTF8, mime) };
    if (auth != null) request.Headers.TryAddWithoutValidation("Authorization", auth);
    using var response = await client.SendAsync(request);
    var actual = await response.Content.ReadAsStringAsync();
    if ((int)response.StatusCode != expected) throw new Exception($"{method} {path}: wanted {expected}, got {(int)response.StatusCode}: {actual[..Math.Min(actual.Length,500)]}");
    cases++;
    using var json = JsonDocument.Parse(actual.Length == 0 ? "null" : actual);
    return json.RootElement.Clone();
}
void Check(bool ok, string label) { if (!ok) throw new Exception(label); }
var login = await Request("POST", "/api/v10/auth/login", """{"login":123456789012345678,"password":true}""", 200);
Check(login.GetProperty("login").GetString()=="123456789012345678" && login.GetProperty("password").GetString()=="true", "coercion / snowflake precision or native binding");
var failure = await Request("POST", "/api/v9/auth/register", "{}", 400);
Check(failure.GetProperty("code").GetInt32()==50035 && failure.GetProperty("errors").GetProperty("").GetProperty("_errors")[0].GetProperty("message").GetString()=="must have required property 'username'", "root error / last required keyword");
failure = await Request("POST", "/api/auth/register", """{"username":"x","consent":"false","extra":1,"email":"a@b"}""", 400);
Check(failure.GetProperty("errors").GetProperty("email").GetProperty("_errors")[0].GetProperty("code").GetString()=="format" && failure.GetProperty("errors").TryGetProperty("username",out _), "length / format errors");
var hook = await Request("POST", "/api/webhooks/1/tok", """{"payload_json":"{\"content\":null,\"tts\":\"true\"}"}""", 200);
Check(hook.GetProperty("body").GetString()=="{\"tts\":true}", "unwrap / recursive strip null / scalar coercion");
await Request("POST", "/api/webhooks/1/tok", """{"applied_tags":[null]}""", 400);
hook = await Request("POST", "/api/webhooks/1/tok", """{"components":[null]}""", 200);
Check(hook.GetProperty("body").GetString()=="{\"components\":[null]}", "sparse untyped array length");
Check((await Request("PATCH", "/api/webhooks/1/tok", "", 200)).GetRawText()=="{}", "empty JSON body binder");
failure = await Request("POST", "/api/auth/login", "{", 400);
Check(failure.GetProperty("message").GetString()=="Error: Invalid JSON body", "upstream BodyParser HTTPError");
await Request("POST", "/api/auth/login", "false", 400);
await Request("POST", "/api/auth/login", new string(' ',10*1024*1024+1), 413);
using (var compressed = new MemoryStream())
{
    using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen:true))
        gzip.Write(Encoding.UTF8.GetBytes("""{"login":"u","password":1}"""));
    using var request = new HttpRequestMessage(HttpMethod.Post,"/api/v6/auth/login") { Content = new ByteArrayContent(compressed.ToArray()) };
    request.Content.Headers.ContentEncoding.Add("gzip"); // Absence of Content-Type defaults to JSON, like BodyParser.
    request.Headers.TransferEncodingChunked = true;
    using var reply = await client.SendAsync(request);
    Check(reply.IsSuccessStatusCode && (await reply.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("password").GetString()=="1", "chunked, gzip, absent media type");
    cases++;
}
int before = handled;
foreach (var method in new[] { "POST", "DELETE" })
{
    var unauth = await Request(method, "/api/v7/channels/1/messages" + (method=="DELETE"?"/ack":""), "{", 400, auth:"invalid");
    Check(unauth.GetProperty("code").GetInt32()==40001, "authentication must precede body errors");
}
await Request("PATCH", "/api/no-such-route", "{", 404);
await Request("PATCH", "/api/auth/register", "{", 405);
foreach (var path in protectedGets)
{
    string versioned = path.Replace("/api/", "/api/v9/").Replace("{id:long}", "1");
    var unauth = await Request("GET", versioned, "", 400);
    Check(unauth.GetProperty("code").GetInt32()==40001 && unauth.GetProperty("message").GetString()=="Unauthorized. Provide a valid token and try again" &&
        unauth.GetProperty("request").GetString()=="GET " + versioned, "measured Route auth shape: " + versioned);
}
Check(handled==before, "unmatched/auth-rejected endpoints executed");
var unknownHook = await Request("GET", "/api/v9/webhooks/1/x", "", 404);
Check(unknownHook.GetProperty("code").GetInt32()==10015 && handled==before+1, "token-scoped webhook did not reach its handler");
var multipart = await Request("POST", "/api/webhooks/1/tok", "raw multipart", 200, "multipart/form-data");
Check(multipart.GetProperty("body").GetString()=="raw multipart", "multipart body changed");
var proto = await Request("POST", "/api/webhooks/1/tok", "raw-protobuf", 200, "application/x-protobuf");
Check(proto.GetProperty("body").GetString()=="raw-protobuf", "protobuf body changed");

var schemas = new RequestSchemas(new ContractRoutes().SchemaNames);
var sourceRoutes = new ContractRoutes();
var messageRoute = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
    .Single(e => e.RoutePattern.RawText=="/api/channels/{channelId:long}/messages");
var httpContext = new DefaultHttpContext();
httpContext.SetEndpoint(((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
    .Single(e => e.RoutePattern.RawText=="/api/users/@me/settings-proto/{version:int}/json"));
httpContext.Request.Method = "PATCH";
httpContext.Request.Path = "/api/users/@me/settings-proto/1/json";
Check(sourceRoutes.Match(httpContext) is { Schema: null, RequiredAuth: true }, "settings-proto ignores the schema only");
httpContext.Request.Path = "/api/users/@me/settings-proto/3/json";
Check(sourceRoutes.Match(httpContext) is null, "unsupported settings-proto version picked a contract");
httpContext.SetEndpoint(((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
    .Single(e => e.RoutePattern.RawText=="/api/channels/{channelId:long}/attachments/{**upload}"));
httpContext.Request.Method = "DELETE";
httpContext.Request.Path = "/api/channels/1/attachments/file";
Check(sourceRoutes.Match(httpContext)?.RequiredAuth==true, "dedicated single-segment upload key missed its contract");
httpContext.Request.Path = "/api/channels/1/attachments/file/another";
Check(sourceRoutes.Match(httpContext) is null, "overlong catch-all path acquired upstream credentials policy");
httpContext.SetEndpoint(messageRoute);
httpContext.Request.Method = "POST";
httpContext.Request.Path = "/api/channels/1/messages";
var messageContract = sourceRoutes.Match(httpContext)!;
var prepared = ContractValidation.PrepareJson("""{"content":null,"embeds":[{"title":null}],"components":null}""", messageContract, out var sparse);
Check(prepared is JsonObject messageObject && messageObject.ContainsKey("content") && messageObject.ContainsKey("components") &&
    !prepared["embeds"]![0]!.AsObject().ContainsKey("title"), "stripNulls only descends into embeds/components, preserving null top-level properties");
Check(schemas.Evaluate(messageContract.Schema!, ref prepared, sparse).IsValid, "source message rule");
cases++;
void Schema(string name, string input, bool valid, string? normalized = null)
{
    var node = JsonNode.Parse(input);
    var result = schemas.Evaluate(name, ref node);
    Check(result.IsValid==valid, name + " validity for " + input);
    if (normalized != null) Check(JsonNode.DeepEquals(node, JsonNode.Parse(normalized)), name + " normalized " + node?.ToJsonString());
    cases++;
}
Schema("RoleModifySchema", """{"color":"0x11","hoist":0,"colors":{"primary_color":"1","secondary_color":null}}""",true,
    """{"color":17,"hoist":false,"colors":{"primary_color":1,"secondary_color":null}}""");
Schema("RoleModifySchema", """{"colors":{"extra":true}}""",false);
Schema("RegisterSchema", """{"username":"😀a","consent":"true","email":"alice@example.com"}""",true);
Schema("RegisterSchema", """{"username":"😀","consent":"true"}""",false);
Schema("LoginSchema", """{"login":null,"password":false}""",true, """{"login":"","password":"false"}""");
Schema("MessageCreateSchema", """{"attachments":[{"filename":"f","id":42,"waveform":"YQ=="}]}""",true,
    """{"attachments":[{"filename":"f","id":"42","waveform":"YQ=="}]}""");
Schema("MessageCreateSchema", """{"attachments":[{"filename":"f","id":42,"waveform":"%"}]}""",false);
Schema("MessageCreateSchema", """{"embeds":[null]}""",false);
Schema("BulkApplicationCommandCreateSchema", "{}",false);
Schema("BulkApplicationCommandCreateSchema", "[]",true);
Schema("ApplicationCommandCreateSchema", """{"name":"hi","type":5}""",false);
Schema("ApplicationCommandCreateSchema", """{"name":"hi","type":"4"}""",true,"""{"name":"hi","type":4}""");
Schema("MemberChangeProfileSchema", """{"theme_colors":["1","7"]}""",true,"""{"theme_colors":[1,7]}""");
Schema("MemberChangeProfileSchema", """{"theme_colors":[1]}""",false);
Schema("MemberChangeProfileSchema", """{"theme_colors":[1,2,3]}""",false);
Schema("MessageCreateSchema", """{"attachments":[{"filename":"f","id":"1","clip_created_at":"2023-02-29T08:30:00Z"}]}""",false);
Schema("MessageCreateSchema", """{"attachments":[{"filename":"f","id":"1","clip_created_at":"2024-02-29T08:30:00+05:30"}]}""",true);
await app.StopAsync();
Console.WriteLine($"{cases} validation fixtures passed.");
