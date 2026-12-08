using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Spacebar.Import;

// Private processes only. None of these methods accepts a connection string, instance, user or password.
internal sealed class Scratch : IDisposable
{
    internal readonly string Root = Directory.CreateTempSubdirectory("spacebar-import-").FullName;
    private readonly string adminPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly string archivePassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly string instance = "SBImport" + Guid.NewGuid().ToString("N");
    private string PgData => Path.Combine(Root, "pg");
    private int port;
    private bool pgStarted, sqlCreated;

    private ProcessStartInfo StartInfo(string tool, IEnumerable<string> args, string? password, bool redirect)
    {
        var start = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            WorkingDirectory = Root,
            RedirectStandardInput = redirect,
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect,
            CreateNoWindow = true
        };
        if (redirect)
        {
            start.StandardOutputEncoding = new UTF8Encoding(false, true); start.StandardInputEncoding = new UTF8Encoding(false); start.StandardErrorEncoding = Encoding.UTF8;
        }
        foreach (var arg in args) start.ArgumentList.Add(arg);
        foreach (var key in start.Environment.Keys.ToArray())
            if (key.StartsWith("PG", StringComparison.OrdinalIgnoreCase) || key.StartsWith("SQLCMD", StringComparison.OrdinalIgnoreCase)
                || key.Equals("DATABASE", StringComparison.OrdinalIgnoreCase) || key.StartsWith("ConnectionStrings", StringComparison.OrdinalIgnoreCase))
                start.Environment.Remove(key);
        start.Environment["PGPASSFILE"] = Path.Combine(Root, "no-password-file");
        start.Environment["PGSYSCONFDIR"] = Root;
        start.Environment["PGCLIENTENCODING"] = "UTF8";
        start.Environment["PGSSLMODE"] = "disable";
        start.Environment["PGGSSENCMODE"] = "disable";
        start.Environment["PGOPTIONS"] = "-c timezone=UTC -c datestyle=ISO,YMD -c extra_float_digits=3 -c bytea_output=hex";
        if (password != null) start.Environment["PGPASSWORD"] = password;
        return start;
    }

    private IEnumerable<string> Lines(string tool, IEnumerable<string> args, string? input = null, string? password = null)
    {
        var start = StartInfo(tool, args, password, redirect: true);
        using var process = Process.Start(start) ?? throw new IOException($"Could not start {tool}.");
        var errors = process.StandardError.ReadToEndAsync();
        var write = Task.Run(async () =>
        {
            try { if (input != null) await process.StandardInput.WriteAsync(input); }
            finally { process.StandardInput.Close(); }
        });
        try
        {
            while (process.StandardOutput.ReadLine() is { } line) yield return line;
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                // PG's DETAIL/CONTEXT lines may contain complete records, including hashes.
                var stderr = errors.GetAwaiter().GetResult().Split('\n', StringSplitOptions.RemoveEmptyEntries);
                var reason = stderr.FirstOrDefault(s => s.Contains("ERROR:") || s.Contains("error:") || s.Contains("FATAL:")) ?? stderr.FirstOrDefault();
                throw new InvalidOperationException($"{tool} exited {process.ExitCode}: {reason?.Trim()}");
            }
            write.GetAwaiter().GetResult();
        }
        finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(); } }
    }

    private void Run(string tool, params string[] args) => Lines(tool, args).Count();

    // A Windows daemon can inherit a copy of the launcher's pipe handles. Waiting for pipe EOF would
    // then wait for the server itself to stop. Wait only for its synchronous launcher (-w for pg_ctl).
    private void StartDaemon(string tool, params string[] args)
    {
        using var process = Process.Start(StartInfo(tool, args, null, redirect: false)) ?? throw new IOException("Could not start " + tool);
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException($"{tool} startup exited {process.ExitCode}.");
    }

    internal HashSet<string> CheckArchive(string path)
    {
        var tables = new HashSet<string>(StringComparer.Ordinal);
        var data = new HashSet<string>(StringComparer.Ordinal);
        var seq = new HashSet<string>(StringComparer.Ordinal);
        var seqSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in Lines("pg_restore", ["--list", path]))
        {
            if (line.StartsWith(';') || string.IsNullOrWhiteSpace(line)) continue;
            var match = Regex.Match(line, @"^\d+; \d+ \d+ (.+)$");
            string entry = match.Groups[1].Value;
            if (Regex.IsMatch(entry, @"^(SCHEMA - public |COMMENT - SCHEMA public |(ACL|COMMENT) public |ACL - SCHEMA public )")) continue;
            var item = Regex.Match(entry, @"^(TABLE DATA|TABLE|SEQUENCE SET|SEQUENCE OWNED BY|SEQUENCE|FK CONSTRAINT|CONSTRAINT|INDEX|DEFAULT) public ([\w]+) ");
            if (!item.Success) throw new InvalidDataException($"Unsupported archive object: {entry}. Only the complete standard public schema is supported.");
            string name = item.Groups[2].Value;
            var set = item.Groups[1].Value switch { "TABLE DATA" => data, "TABLE" => tables, "SEQUENCE" => seq, "SEQUENCE SET" => seqSet, _ => null };
            if (set != null && !set.Add(name)) throw new InvalidDataException($"Duplicate archive object: {entry}.");
        }
        SameNames("TABLE/TABLE DATA", tables, data);
        SameNames("SEQUENCE/SEQUENCE SET", seq, seqSet);
        if (!tables.Contains("migrations")) throw new InvalidDataException("Expected a full pg_dump custom archive including public.migrations.");
        return tables;
    }

    internal static void SameNames(string what, IEnumerable<string> expected, IEnumerable<string> actual)
    {
        var missing = expected.Except(actual, StringComparer.Ordinal).Order().ToArray();
        var extra = actual.Except(expected, StringComparer.Ordinal).Order().ToArray();
        if (missing.Length + extra.Length != 0)
            throw new InvalidDataException($"{what} mismatch. Missing: [{string.Join(", ", missing)}]; unexpected: [{string.Join(", ", extra)}].");
    }

    internal void StartPostgres()
    {
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start(); port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        string pwfile = Path.Combine(Root, "bootstrap-password");
        File.WriteAllText(pwfile, adminPassword + "\n", new UTF8Encoding(false));
        try { Run("initdb", "-D", PgData, "-U", "scratch_admin", "--pwfile=" + pwfile, "--encoding=UTF8", "--no-locale", "-A", "scram-sha-256"); }
        finally { File.Delete(pwfile); }
        StartDaemon("pg_ctl", "-D", PgData, "-l", Path.Combine(Root, "postgres.log"), "-o", $"-h 127.0.0.1 -p {port}", "-w", "start");
        pgStarted = true;
        Query($"CREATE ROLE archive_reader LOGIN PASSWORD '{archivePassword}'; CREATE DATABASE spacebar OWNER archive_reader;", admin: true).Count();
    }

    private string[] PgArgs(bool admin) => ["-h", "127.0.0.1", "-p", port.ToString(), "-U", admin ? "scratch_admin" : "archive_reader", "-d", admin ? "postgres" : "spacebar", "-w"];
    internal IEnumerable<string> Query(string sql, bool admin = false) => Lines("psql", [.. PgArgs(admin), "-qAtX", "-v", "ON_ERROR_STOP=1", "-f", "-"], sql + "\n", admin ? adminPassword : archivePassword);
    internal void Restore(string archive) => Lines("pg_restore", [.. PgArgs(false), "--single-transaction", "--no-owner", "--no-acl", "--no-tablespaces", "--no-comments", "--no-security-labels", archive], password: archivePassword).Count();

    // Used only by the regression fixture builder: it cannot reach a caller-supplied database.
    internal void Dump(string path) => Lines("pg_dump", [.. PgArgs(false), "--format=custom", "--file", path], password: archivePassword).Count();

    internal string ConnectionString(string catalog) => new SqlConnectionStringBuilder
    {
        DataSource = @"(localdb)\" + instance,
        InitialCatalog = catalog,
        IntegratedSecurity = true,
        Encrypt = false,
        Pooling = false,
        ConnectTimeout = 30,
        ApplicationName = "Spacebar offline import"
    }.ConnectionString;
    internal SqlConnection NewSqlDatabase()
    {
        if (Lines("SqlLocalDB", ["info"]).Contains(instance, StringComparer.OrdinalIgnoreCase)) throw new IOException("Scratch instance name collision.");
        Run("SqlLocalDB", "create", instance); sqlCreated = true;
        StartDaemon("SqlLocalDB", "start", instance);
        using (var master = new SqlConnection(ConnectionString("master")))
        {
            master.Open(); using var cmd = master.CreateCommand();
            string file = Path.Combine(Root, "Spacebar").Replace("'", "''");
            cmd.CommandText = $"CREATE DATABASE [Spacebar] ON (NAME=Spacebar,FILENAME=N'{file}.mdf') LOG ON (NAME=Spacebar_log,FILENAME=N'{file}.ldf') COLLATE Latin1_General_100_BIN2;";
            cmd.ExecuteNonQuery();
        }
        var db = new SqlConnection(ConnectionString("Spacebar")); db.Open(); return db;
    }

    public void Dispose()
    {
        // Clean both engines independently, including after a partially failed startup. Do not hide
        // an import error (or report a published backup as failed) if a local cleanup command fails.
        bool stopped = true;
        if (sqlCreated)
        {
            try { Run("SqlLocalDB", "stop", instance, "-k"); Run("SqlLocalDB", "delete", instance); }
            catch (Exception error) { stopped = false; Console.Error.WriteLine($"Cleanup: {instance}: {error.Message}"); }
        }
        if (pgStarted || File.Exists(Path.Combine(PgData, "postmaster.pid")))
        {
            try { Run("pg_ctl", "-D", PgData, "-m", "fast", "-w", "stop"); }
            catch (Exception error) { stopped = false; Console.Error.WriteLine($"Cleanup: {PgData}: {error.Message}"); }
        }
        if (stopped)
        {
            try { Directory.Delete(Root, recursive: true); return; }
            catch (IOException error) { Console.Error.WriteLine("Cleanup: " + error.Message); }
        }
        Console.Error.WriteLine("Scratch files retained at " + Root);
    }
}
