using Microsoft.AspNetCore.Routing;
using System.Security.Cryptography;
using Spacebar.Server;
using Spacebar.Server.Data;
using Spacebar.Server.Pion;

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
builder.Services.AddSpacebarPionSfu(builder.Configuration);
builder.Services.AddSpacebarEfCore(builder.Configuration);
builder.Services.AddStageInstances();
builder.Services.AddScheduledEvents();
// Security services (E2EE, Automod, Raid Protection)
builder.Services.AddSingleton<InstanceAutomod>();
builder.Services.AddSingleton<RaidProtection>();
builder.Services.AddHostedService<RaidProtectionCleanupService>();
// Discord-OSS background workers: scheduled message delivery and guild insight rollups.
builder.Services.AddHostedService<ScheduledMessageSendService>();
builder.Services.AddHostedService<GuildInsightsRollupService>();
builder.Services.AddPushDispatcher();
builder.Services.AddSpacebarVoiceAfkMover();
builder.Services.AddSpacebarVoiceStreamSampler();
builder.Services.AddHostedService<OfficialDeliveryWorker>();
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
// Before the operations middleware: it writes the 429 itself (Docs/RateLimitsDocGaps.cs).
RateLimitsDocGapsEndpoints.Map(app);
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
app.MapMissingClientRoutes();
Pr563DocGapsEndpoints.Map(app);
PromotionDocGapsEndpoints.Map(app);
ChannelDocGapsEndpoints.Map(app);
AiDocGapsEndpoints.Map(app);
DirectoryEntryDocGapsEndpoints.Map(app);
BillingDocGapsEndpoints.Map(app);
PremiumReferralDocGapsEndpoints.Map(app);
SubscriptionDocGapsEndpoints.Map(app);
Pr515DocGapsEndpoints.Map(app);
RelationshipsDocGapsEndpoints.Map(app);
Pr595DocGapsEndpoints.Map(app);
        PaymentDocGapsEndpoints.Map(app);
Pr577DocGapsEndpoints.Map(app);
app.MapOldcordCompat();
app.MapClientCompatibility();
app.MapUserSafety();
app.MapUserClient();
UserDocGapsEndpoints.Map(app);
app.MapAvatarDecorations();
app.MapPrideFlags();
app.MapBadges();
Pr581DocGapsEndpoints.Map(app);
Pr598DocGapsEndpoints.Map(app);
app.MapStaff();
app.MapStatus();
app.MapAdminAutomod();
app.MapAdminUsersAndConfig();
ExperimentsDocGapsEndpoints.Map(app);
Pr647DocGapsEndpoints.Map(app);
app.MapAdminSystem();
app.MapAdminUserDirectory();
app.MapAdminGuilds();
app.MapOfficialCommunications();
app.MapAdminPublishing();
app.MapAdminHelp();
app.MapPublicBlog();
app.MapPublicSupport();
app.MapTeams();
TeamDocGapsEndpoints.Map(app);
app.MapReports();
ReportsDocGapsEndpoints.Map(app);
app.MapAccounts();
app.MapRemoteAuth();
app.MapRemoteAuthGateway();
app.MapAuthHardening();
app.MapUsernameAvailability();
app.MapSettingsProto();
app.MapGateway();
UsingGatewayDocGapsEndpoints.Map(app);
app.MapGuilds();
GuildDocGapsEndpoints.Map(app);
GuildTemplateDocGapsEndpoints.Map(app);
GuildAnalyticsDocGapsEndpoints.Map(app);
GuildBoosts.Map(app);
app.MapGuildClientRemainder();
app.MapChat();
ReadStateDocGapsEndpoints.Map(app);
Pr648DocGapsEndpoints.Map(app);
app.MapCalls();
app.MapSearchTabs();
app.MapThreadsExtra();
ThreadsDocGapsEndpoints.Map(app);
app.MapMentionsInbox();
app.MapAvatarGallery();
app.MapRelationshipsIgnore();
app.MapDmHelpers();
app.MapMedia();
VoiceConnectionsDocGapsEndpoints.Map(app);
app.MapApplications();
InteractionResponsesDocGapsEndpoints.Map(app);
InteractionResponsesDocGapsEndpoints.Map(app);
app.MapPreviews();
app.MapExternalMedia();
app.MapCdnAvatarMaintenance();
app.MapUApiDisclosures();
app.MapCommunity();
GameDocGapsEndpoints.Map(app);
ApplicationDirectoryDocGapsEndpoints.Map(app);
DiscoveryDocGapsEndpoints.Map(app);
app.MapCollectiblePurchases();
CollectiblesDocGapsEndpoints.Map(app);
app.MapIntegrations();
ConnectedAccountsDocGapsEndpoints.Map(app);
IntegrationDocGapsEndpoints.Map(app);
app.MapE2ee();
app.MapSavedMessages();
app.MapScheduledMessages();
Pr649DocGapsEndpoints.Map(app);
Pr643DocGapsEndpoints.Map(app);
app.MapFriendInvites();
InviteDocGapsEndpoints.Map(app);
ClientDistributionDocGapsEndpoints.Map(app);
app.MapScheduledEvents();
GuildScheduledEventDocGapsEndpoints.Map(app);
app.MapSpaceHome();
app.MapOnboarding();
app.MapJoinRequests();
app.MapWebPushDevices();
PushNotificationsDocGapsEndpoints.Map(app);
app.MapEmbeddedActivities();
Pr626DocGapsEndpoints.Map(app);
app.MapStreamPreviews();
VoiceDocGapsEndpoints.Map(app);
app.MapGuildMiscExtra();
Pr571DocGapsEndpoints.Map(app);
AutoModerationDocGapsEndpoints.Map(app);
app.MapExtras();
app.MapDiscordSpec();
app.MapSlackWebhooks();
app.MapStubCosmetics();
StoreDocGapsEndpoints.Map(app);
app.MapEmailPhoneVerification();
PhoneVerificationDocGapsEndpoints.Map(app);
EmailVerificationDocGapsEndpoints.Map(app);
PhoneVerificationDocGapsEndpoints.Map(app);
app.MapNotificationPrefs();
UserSettingsDocGapsEndpoints.Map(app);
NotificationCenterDocGapsEndpoints.Map(app);
app.MapDataHarvest();
WidgetsDocGapsEndpoints.Map(app);
app.MapApplicationsExtra();
ApplicationDocGapsEndpoints.Map(app);
Pr635DocGapsEndpoints.Map(app);
GameInviteDocGapsEndpoints.Map(app);
FamilyCenterDocGapsEndpoints.Map(app);
EntitlementDocGapsEndpoints.Map(app);
AuditLogDocGapsEndpoints.Map(app);
RpcDocGapsEndpoints.Map(app);
CheckpointDocGapsEndpoints.Map(app);
SafetyHubDocGapsEndpoints.Map(app);
EmojiDocGapsEndpoints.Map(app);
CaptchaDocGapsEndpoints.Map(app);
ApplicationCommandsDocGapsEndpoints.Map(app);
PresenceDocGapsEndpoints.Map(app);
StickerDocGapsEndpoints.Map(app);
QuestsDocGapsEndpoints.Map(app);
Pr621DocGapsEndpoints.Map(app);
CloudUploadsDocGapsEndpoints.Map(app);
ErrorsDocGapsEndpoints.Map(app);
AuthenticationDocGapsEndpoints.Map(app);
Pr633DocGapsEndpoints.Map(app);
MessageDocGapsEndpoints.Map(app);
OAuth2DocGapsEndpoints.Map(app);
Pr628DocGapsEndpoints.Map(app);
StageInstanceDocGapsEndpoints.Map(app);
RemoteAuthDesktopDocGapsEndpoints.Map(app);
RelationshipsDocGapsEndpoints.Map(app);
SoundboardDocGapsEndpoints.Map(app);
AuthenticationDocGapsEndpoints.Map(app);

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

// EF Core builds its full model (now ~85+ mapped entities) lazily on first DbContext use;
// observed cold-build cost is ~16s, which previously landed on whichever request happened to
// be first (looked like a hang against clients/tests with ordinary timeouts). Pay that cost
// once here during startup instead — .Model access alone triggers the build with no DB round trip.
using (var warmup = app.Services.CreateScope())
    _ = warmup.ServiceProvider.GetRequiredService<Spacebar.Server.Data.SpacebarDbContext>().Model;

// discord-oss gateway/Server.ts cleanupOnStartup, before listen. Not ApplicationStarted: that
// races the first IDENTIFY. --list-routes returned above and never reaches this.
await StartupCallState.Wipe(app);

await app.RunAsync();
