using System.Data;
using Microsoft.Data.SqlClient;
using Spacebar.Server;

namespace Spacebar.Import;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length is < 2 or > 3 || (args.Length == 3 && args[2] != "--upgrade-legacy"))
        {
            Console.Error.WriteLine("Usage: Spacebar.Import FULL_ARCHIVE.dump NEW_BACKUP.bak [--upgrade-legacy]"); return 2;
        }
        try { Import(args[0], args[1], args.Length == 3); return 0; }
        catch (Exception e) { Console.Error.WriteLine("Import failed: " + e.Message); return 1; }
    }

    internal static void Import(string input, string output, bool upgradeLegacy)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The offline target requires Windows SQL Server LocalDB 2022+.");
        string source = Path.GetFullPath(input), destination = Path.GetFullPath(output);
        if (File.Exists(destination) || Directory.Exists(destination)) throw new IOException("Will not overwrite: " + destination);
        if (!Directory.Exists(Path.GetDirectoryName(destination))) throw new DirectoryNotFoundException(Path.GetDirectoryName(destination));
        using var guard = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> magic = stackalloc byte[5]; guard.ReadExactly(magic);
        if (!magic.SequenceEqual("PGDMP"u8)) throw new InvalidDataException("Expected a full pg_dump --format=custom archive (PGDMP).");

        using var scratch = new Scratch();
        var archiveTables = scratch.CheckArchive(source);
        scratch.StartPostgres(); scratch.Restore(source);
        Scratch.SameNames("restored archive tables", archiveTables, scratch.Query("SELECT tablename FROM pg_tables WHERE schemaname='public';"));
        History.Prepare(scratch, upgradeLegacy);
        using var db = scratch.NewSqlDatabase();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Spacebar"] = scratch.ConnectionString("Spacebar") }).Build();
        DatabaseMigrations.ApplyAsync(new SpacebarDatabase(config), CancellationToken.None).GetAwaiter().GetResult();
        using (var tx = db.BeginTransaction(IsolationLevel.Serializable))
        {
            new Transfer(scratch, db, tx).Run(); tx.Commit();
        }
        string backup = Path.Combine(scratch.Root, "verified.bak");
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandTimeout = 0;
            cmd.Parameters.Add("@file", SqlDbType.NVarChar, 4000).Value = backup;
            cmd.CommandText = "BACKUP DATABASE [Spacebar] TO DISK=@file WITH COPY_ONLY, CHECKSUM;"; cmd.ExecuteNonQuery();
            cmd.CommandText = "RESTORE VERIFYONLY FROM DISK=@file WITH CHECKSUM;"; cmd.ExecuteNonQuery();
        }
        // Same-directory rename is atomic even if the requested output is on another volume.
        string partial = destination + "." + Guid.NewGuid().ToString("N") + ".partial";
        bool owned = false;
        try
        {
            using (var writer = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = true; using var reader = File.OpenRead(backup); reader.CopyTo(writer); writer.Flush(flushToDisk: true);
            }
            File.Move(partial, destination, overwrite: false); owned = false;
        }
        finally { if (owned) File.Delete(partial); }
        Console.WriteLine("Published SQL Server backup: " + destination);
    }
}
