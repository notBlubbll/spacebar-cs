using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public sealed class SpacebarDatabase(IConfiguration configuration) : ISpacebarDatabase
{
    public async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connectionString = configuration.GetConnectionString("Spacebar");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("Set ConnectionStrings__Spacebar to the SQL Server application database.");

        var options = new SqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(options.InitialCatalog) ||
            SystemCatalogs.Contains(options.InitialCatalog))
            throw new InvalidOperationException("Specify a dedicated SQL Server application database using Initial Catalog.");

        var connection = new SqlConnection(options.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static readonly HashSet<string> SystemCatalogs = new(StringComparer.OrdinalIgnoreCase)
    {
        "master", "model", "msdb", "tempdb"
    };
}
