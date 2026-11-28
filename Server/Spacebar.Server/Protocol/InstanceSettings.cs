using System.Data;
using System.Globalization;
using System.Text.Json;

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
        await using var read = db.CreateCommand();
        read.CommandText = """
            SELECT [key],[value] FROM dbo.config WHERE [key] LIKE N'general[_]%' OR [key] LIKE N'limits[_]%'
                OR [key] LIKE N'api_activeVersions[_]%' OR [key] LIKE N'guild_autoJoin_guilds[_]%'
                OR [key] IN (N'api_activeVersions',N'api_defaultVersion',N'api_endpointPublic',N'cdn_endpointPublic',N'gateway_endpointPublic',N'admin_endpointPublic',
                             N'register_disabled',N'register_dateOfBirth_required',N'register_email_required',N'register_password_required',N'register_requireInvite',
                             N'register_allowNewRegistration',N'register_allowMultipleAccounts',N'guild_autoJoin_canLeave',N'guild_autoJoin_guilds',N'email_provider',N'security_statsWorldReadable');
            """;
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        await using var rows = await read.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
        {
            if (rows.IsDBNull(1)) continue;
            using var parsed = JsonDocument.Parse(rows.GetString(1));
            UpstreamConfiguration.Flatten(values, "Spacebar:" + rows.GetString(0).Replace('_', ':'), parsed.RootElement);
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
