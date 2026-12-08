using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Spacebar.Server.Data;

// DI wiring for the EF Core layer. The connection-string resolution mirrors
// SpacebarDatabase.cs (ConnectionStrings__Spacebar, dedicated non-system catalog).
public static class SpacebarDataRegistration
{
    public static void AddSpacebarEfCore(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<SpacebarDbContext>(options =>
            options.UseSqlServer(ResolveConnectionString(configuration)).UseSqlJson());
    }

    private static string ResolveConnectionString(IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Spacebar");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("Set ConnectionStrings__Spacebar to the SQL Server application database.");

        var options = new SqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(options.InitialCatalog) ||
            SystemCatalogs.Contains(options.InitialCatalog))
            throw new InvalidOperationException("Specify a dedicated SQL Server application database using Initial Catalog.");

        return options.ConnectionString;
    }

    private static readonly HashSet<string> SystemCatalogs = new(StringComparer.OrdinalIgnoreCase)
    {
        "master", "model", "msdb", "tempdb"
    };
}
