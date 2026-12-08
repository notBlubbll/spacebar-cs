// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

// SpacebarDatabase stays in Spacebar.Util.Db, which references this project, so the migration
// entry point cannot take that concrete type. Callers pass the same OpenAsync implementation.
public interface ISpacebarDatabase
{
    Task<SqlConnection> OpenAsync(CancellationToken cancellationToken);
}

public static partial class DatabaseMigrations
{
    public static async Task ApplyAsync(ISpacebarDatabase database, CancellationToken cancellationToken)
    {
        var assembly = typeof(DatabaseMigrations).Assembly;
        var prefix = typeof(DatabaseMigrations).Namespace + ".Database.";
        var scripts = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(".sql", StringComparison.Ordinal))
            .Select(name => name[prefix.Length..])
            .Order(StringComparer.Ordinal)
            .ToArray();

        if (scripts.Length == 0 || scripts.Any(name => !ScriptName().IsMatch(name)) ||
            scripts.Select(name => name[..4]).Distinct().Count() != scripts.Length)
            throw new InvalidOperationException("Missing or incorrectly numbered embedded database migrations.");

        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = 120;
        command.CommandText = """
            SET XACT_ABORT ON;
            SET ANSI_NULLS ON;
            SET ANSI_PADDING ON;
            SET ANSI_WARNINGS ON;
            SET ARITHABORT ON;
            SET CONCAT_NULL_YIELDS_NULL ON;
            SET QUOTED_IDENTIFIER ON;
            SET NUMERIC_ROUNDABORT OFF;

            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource = N'Spacebar.Server.DatabaseMigrations',
                @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 60000, @DbPrincipal = 'public';
            IF @result < 0 THROW 51000, 'Could not acquire the Spacebar database migration lock.', 1;

            IF OBJECT_ID(N'dbo.spacebar_schema_migrations', N'U') IS NULL
                CREATE TABLE dbo.spacebar_schema_migrations (
                    [name] nvarchar(255) COLLATE Latin1_General_100_BIN2 NOT NULL PRIMARY KEY,
                    [sha256] binary(32) NOT NULL,
                    [applied_at] datetime2(6) NOT NULL DEFAULT SYSUTCDATETIME()
                );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);

        var applied = new List<(string Name, byte[] Hash)>();
        command.CommandText = "SELECT [name], [sha256] FROM dbo.spacebar_schema_migrations ORDER BY [name];";
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                applied.Add((reader.GetString(0), reader.GetFieldValue<byte[]>(1)));

        if (!applied.Select(m => m.Name).SequenceEqual(scripts.Take(applied.Count), StringComparer.Ordinal))
            throw new InvalidOperationException("The database migration history is not a prefix of this server's migrations.");

        for (int i = 0; i < scripts.Length; i++)
        {
            var name = scripts[i];
            using var resource = assembly.GetManifestResourceStream(prefix + name)!;
            using var reader = new StreamReader(resource, Encoding.UTF8);
            var sql = (await reader.ReadToEndAsync(cancellationToken)).ReplaceLineEndings("\n");
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sql));
            if (i < applied.Count)
            {
                if (!hash.AsSpan().SequenceEqual(applied[i].Hash))
                    throw new InvalidOperationException($"Applied database migration {name} differs from its embedded contents.");
                continue;
            }

            var batchNumber = 0;
            foreach (var batch in BatchSeparator().Split(sql))
            {
                if (string.IsNullOrWhiteSpace(batch)) continue;
                batchNumber++;
                command.CommandText = batch;
                try
                {
                    await command.ExecuteNonQueryAsync(cancellationToken);
                }
                catch (SqlException e)
                {
                    throw new InvalidOperationException($"Database migration {name}, batch {batchNumber} failed: {e.Message}", e);
                }
            }

            command.CommandText = "INSERT INTO dbo.spacebar_schema_migrations ([name], [sha256]) VALUES (@name, @hash);";
            command.Parameters.Add("@name", SqlDbType.NVarChar, 255).Value = name;
            command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = hash;
            await command.ExecuteNonQueryAsync(cancellationToken);
            command.Parameters.Clear();
        }

        await transaction.CommitAsync(cancellationToken);
    }

    [GeneratedRegex(@"^[0-9]{4}_[a-z0-9_]+\.sql$", RegexOptions.CultureInvariant)]
    private static partial Regex ScriptName();

    // Repository-owned scripts use bare GO on its own line between SQL Server batches.
    [GeneratedRegex(@"^[\t ]*GO[\t ]*$", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BatchSeparator();
}
