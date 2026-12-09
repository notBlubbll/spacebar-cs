using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

internal sealed class InstanceSettings(IConfiguration configuration) : IDisposable
{
    private IConfigurationRoot? databaseSettings;
    internal IConfiguration PublicSettings => databaseSettings ?? configuration;
    public string PublicOrigin => Endpoint(PublicSettings["Spacebar:PublicOrigin"] ?? PublicSettings["Spacebar:Api:EndpointPublic"]?.Split("/api/", 2)[0] ?? "http://localhost:3001", "http", "https");
    public string DefaultVersion => PublicSettings["Spacebar:Api:DefaultVersion"] ?? "9";
    public string[] ActiveVersions => PublicSettings.GetSection("Spacebar:Api:ActiveVersions").Get<string[]>() ?? ["6", "7", "8", "9"];
    public string Api => Endpoint(PublicSettings["Spacebar:ApiUrl"] ?? PublicSettings["Spacebar:Api:EndpointPublic"] ?? PublicOrigin + "/api/v" + DefaultVersion, "http", "https");
    public string Cdn => Endpoint(PublicSettings["Spacebar:CdnUrl"] ?? PublicSettings["Spacebar:Cdn:EndpointPublic"] ?? PublicOrigin + "/cdn", "http", "https");
    public string Gateway => Endpoint(PublicSettings["Spacebar:GatewayUrl"] ?? PublicSettings["Spacebar:Gateway:EndpointPublic"] ?? WebSocketOrigin(PublicOrigin) + "/gateway", "ws", "wss");
    public string? Admin => (PublicSettings["Spacebar:AdminUrl"] ?? PublicSettings["Spacebar:Admin:EndpointPublic"]) is { Length: > 0 } url ? Endpoint(url, "http", "https") : null;
    public string? Get(string key) => PublicSettings["Spacebar:General:" + key];
    public string Name => Get("InstanceName") ?? "Spacebar Instance";
    public string Description => Get("InstanceDescription") ?? "This is a Spacebar instance made in the pre-release days";
    public string Id { get; private set; } = "";

    public async Task LoadIdentityAsync(SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var transaction = db.BeginTransaction(IsolationLevel.Serializable);
        await using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            IF NOT EXISTS (SELECT 1 FROM dbo.config WITH (UPDLOCK, HOLDLOCK) WHERE [key] = N'general_instanceId')
                INSERT INTO dbo.config ([key], [value]) VALUES (N'general_instanceId', @value);
            SELECT [value] FROM dbo.config WHERE [key] = N'general_instanceId';
            """;
        var explicitId = configuration["Spacebar:General:InstanceId"];
        var newId = explicitId ?? snowflakes.Next().ToString(CultureInfo.InvariantCulture);
        cmd.Parameters.Add("@value", SqlDbType.NVarChar, 64).Value = JsonSerializer.Serialize(newId);
        var stored = await cmd.ExecuteScalarAsync(ct) as string;
        // TypeORM simple-json serializes the string with quotes; keep the format for imports.
        var id = explicitId ?? (stored is null ? null : JsonSerializer.Deserialize<string>(stored));
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
            throw new InvalidDataException("Invalid general_instanceId in dbo.config.");
        await transaction.CommitAsync(ct);
        Id = id!;
        // Do not hydrate private mail, signing or OAuth credentials into the public instance view.
        // EF twin of the public-settings config read. [_] stays a literal underscore, same as the raw LIKE.
        string[] exact = ["api_activeVersions", "api_defaultVersion", "api_endpointPublic", "cdn_endpointPublic", "gateway_endpointPublic", "admin_endpointPublic",
            "register_disabled", "register_dateOfBirth_required", "register_dateOfBirth_minimum", "register_email_required", "register_password_required", "register_requireInvite",
            "register_allowNewRegistration", "register_allowMultipleAccounts", "register_requireApproval", "register_requireCaptcha",
            "register_joinReason_required", "register_joinReason_minLength", "register_joinReason_maxLength",
            "security_captcha_enabled", "security_captcha_capMode", "security_captcha_sitekey", "security_captcha_secret", "security_captcha_instance",
            "guild_autoJoin_canLeave", "guild_autoJoin_guilds", "email_provider", "security_statsWorldReadable"];
        await using var config = EfProtocolReads.Bound(db);
        var rows = await config.ConfigEntries.AsNoTracking().Where(c => c.Value != null && (
            EF.Functions.Like(c.Key, "general[_]%") || EF.Functions.Like(c.Key, "limits[_]%") || EF.Functions.Like(c.Key, "regions[_]%")
            || EF.Functions.Like(c.Key, "api_activeVersions[_]%") || EF.Functions.Like(c.Key, "guild_autoJoin_guilds[_]%")
            || exact.Contains(c.Key))).Select(c => new { c.Key, c.Value }).ToListAsync(ct);
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            using var parsed = JsonDocument.Parse(row.Value!);
            UpstreamConfiguration.Flatten(values, "Spacebar:" + row.Key.Replace('_', ':'), parsed.RootElement);
        }
        databaseSettings = new ConfigurationBuilder().AddInMemoryCollection(values).AddConfiguration(configuration).Build();
    }

    private static string Endpoint(string url, string scheme, string secureScheme)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != scheme && uri.Scheme != secureScheme) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException($"Expected an absolute {scheme}/{secureScheme} endpoint without user info, query or fragment.");
        return uri.AbsoluteUri.TrimEnd('/');
    }

    private static string WebSocketOrigin(string origin) => "ws" + origin[4..];
    public void Dispose() => (databaseSettings as IDisposable)?.Dispose();
}
