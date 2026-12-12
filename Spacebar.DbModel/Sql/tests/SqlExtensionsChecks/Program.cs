// SPDX-License-Identifier: AGPL-3.0-or-later
// Exercises the SQL Server EF extensions against a disposable SpacebarCheck* LocalDB catalog.
// No external test framework: failing checks print FAIL and the process exits non-zero.
using System.Data;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server;
using Spacebar.Server.Data;

int failures = 0;
void Check(bool condition, string what)
{
    if (condition) { Console.WriteLine("ok  " + what); return; }
    failures++;
    Console.Error.WriteLine("FAIL " + what);
}

// --datasource / SQL_EXTENSIONS_DATASOURCE is either a LocalDB server such as
// (localdb)\\SpacebarCheck<random>, or a connection string for a catalog that server already has.
// A bare server makes this process create and drop its own SpacebarCheck* catalog there. A supplied
// catalog (SpacebarTest, or another SpacebarCheck* name) is used as-is and not dropped. With no
// argument the harness still creates a catalog on MSSQLLocalDB, and it refuses any other server.
string? external = ArgumentValue("--datasource") ?? Environment.GetEnvironmentVariable("SQL_EXTENSIONS_DATASOURCE");
bool ownsDatabase;
string name;
string server;
string cs;
if (string.IsNullOrWhiteSpace(external))
{
    ownsDatabase = true;
    name = "SpacebarCheck" + Guid.NewGuid().ToString("N");
    server = "(localdb)\\MSSQLLocalDB";
    SqlIdent.Require(name);
    cs = $"Server={server};Database={name};Integrated Security=true;TrustServerCertificate=true;Encrypt=False";
}
else
{
    var supplied = external.Contains('=', StringComparison.Ordinal)
        ? new SqlConnectionStringBuilder(external)
        : new SqlConnectionStringBuilder { DataSource = external.Trim() };
    server = supplied.DataSource;
    if (string.IsNullOrWhiteSpace(server) || server.Contains(';', StringComparison.Ordinal) ||
        !server.Contains("SpacebarCheck", StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Refusing a datasource that is not a disposable SpacebarCheck LocalDB instance.");
    if (string.IsNullOrWhiteSpace(supplied.InitialCatalog))
    {
        ownsDatabase = true;
        name = "SpacebarCheck" + Guid.NewGuid().ToString("N");
        SqlIdent.Require(name);
        cs = $"Server={server};Database={name};Integrated Security=true;TrustServerCertificate=true;Encrypt=False";
    }
    else
    {
        name = supplied.InitialCatalog;
        var disposableCatalog = name.Equals("SpacebarTest", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("SpacebarCheck", StringComparison.Ordinal);
        if (!disposableCatalog || name.Contains(';', StringComparison.Ordinal))
            throw new InvalidOperationException("Refusing a catalog that is not SpacebarTest or SpacebarCheck*.");
        if (name.StartsWith("SpacebarCheck", StringComparison.Ordinal))
            SqlIdent.Require(name);
        ownsDatabase = false;
        supplied.TrustServerCertificate = true;
        cs = supplied.ConnectionString;
    }
}

try
{
    if (ownsDatabase)
    {
        StartLocalDb(server);
        await CreateDatabase(server, name);
    }

    Check(Throws<ArgumentException>(() => SqlIdent.Quote("widgets; DROP TABLE widgets")), "identifier injection rejected");
    Check(SqlIdent.Quote("dbo", "widgets") == "[dbo].[widgets]", "identifier quoting");
    Check(Throws<ArgumentException>(() => SqlIdent.HintList("DROP")), "unknown table hint rejected");
    Check(SqlIdent.HintList("updlock", "HOLDLOCK", "UPDLOCK") == "UPDLOCK, HOLDLOCK", "hint list normalized");

    var options = new DbContextOptionsBuilder<ProbeContext>().UseSqlServer(cs).UseSqlJson().Options;
    await using (var probe = new ProbeContext(options))
    {
        await probe.Database.ExecuteSqlRawAsync("""
            CREATE TABLE dbo.widgets (
                id bigint NOT NULL CONSTRAINT pk_widgets PRIMARY KEY,
                name nvarchar(100) NOT NULL,
                data nvarchar(max) NULL
            );
            CREATE TABLE dbo.config_probe (
                [key] nvarchar(100) NOT NULL CONSTRAINT pk_config_probe PRIMARY KEY,
                [value] nvarchar(max) NULL
            );
            """);

        var inserted = await probe.Database.InsertOutputAsync<Widget>("widgets",
        [
            new SqlColumn("id", 1L),
            new SqlColumn("name", "Ada"),
            new SqlColumn("data", """{"global_name":"Ada"}"""),
        ]);
        Check(inserted.Count == 1 && inserted[0].Id == 1 && inserted[0].Name == "Ada", "OUTPUT INSERTED.* returned the row");

        var named = await probe.Database.InsertOutputAsync<Widget>("widgets",
        [
            new SqlColumn("id", 2L),
            new SqlColumn("name", "Bea"),
            new SqlColumn("data", """{"global_name":"Bea"}"""),
        ], ["name"]);
        Check(named.Count == 1 && named[0].Name == "Bea" && named[0].Id == 0, "OUTPUT INSERTED.name returned only that column");

        var jsonSql = probe.Widgets.Where(w => EF.Functions.JsonValue(w.Data, "$.global_name") == "Ada").Select(w => w.Id).ToQueryString();
        Check(jsonSql.Contains("JSON_VALUE", StringComparison.OrdinalIgnoreCase), "JSON_VALUE filter SQL: " + OneLine(jsonSql));
        var ada = await probe.Widgets.Where(w => EF.Functions.JsonValue(w.Data, "$.global_name") == "Ada").Select(w => w.Id).ToListAsync();
        Check(ada.Count == 1 && ada[0] == 1, "JSON_VALUE filter executed");

        var projected = await probe.Widgets.Where(w => w.Id == 2).Select(w => EF.Functions.JsonValue(w.Data, "$.global_name")).SingleAsync();
        Check(projected == "Bea", "JSON_VALUE projection executed");

        var like = await probe.Widgets.Where(w => EF.Functions.Like(EF.Functions.JsonValue(w.Data, "$.global_name"), "%da%")).Select(w => w.Id).ToListAsync();
        Check(like.Count == 1 && like[0] == 1, "JSON_VALUE LIKE filter executed");

        var ids = await probe.Database.OpenJsonBigInts("[1,2,3]").ToListAsync();
        Check(ids.SequenceEqual([1L, 2L, 3L]), "OPENJSON bigint SqlQuery");
        var strings = await probe.Database.OpenJsonStrings("""["Ada","Bea"]""").ToListAsync();
        Check(strings.SequenceEqual(["Ada", "Bea"]), "OPENJSON string SqlQuery");

        var shaped = await probe.Database.FromOpenJson<IdName>(
            """[{"id":1,"name":"Ada"},{"id":9,"name":"No"}]""",
            new OpenJsonColumn("id", "bigint", "$.id"),
            new OpenJsonColumn("name", "nvarchar(100)", "$.name")).ToListAsync();
        Check(shaped.Count == 2 && shaped[0].Id == 1 && shaped[1].Name == "No", "OPENJSON WITH SqlQuery");
        Check(Throws<ArgumentException>(() => probe.Database.FromOpenJson<IdName>("[]", new OpenJsonColumn("id", "nvarchar(max); DROP TABLE widgets", "$.id")).ToQueryString()), "OPENJSON type injection rejected");

        var doc = """["Ada"]""";
        var functionSql = probe.Widgets.Where(w => SqlOpenJson.Rows(doc).Any(r => r.Value == w.Name)).Select(w => w.Id).ToQueryString();
        Check(functionSql.Contains("OPENJSON", StringComparison.OrdinalIgnoreCase), "OPENJSON TVF SQL: " + OneLine(functionSql));
        var functionHit = await probe.Widgets.Where(w => SqlOpenJson.Rows(doc).Any(r => r.Value == w.Name)).Select(w => w.Id).ToListAsync();
        Check(functionHit.Count == 1 && functionHit[0] == 1, "OPENJSON TVF composed into Where");

        var hintSql = probe.Widgets.WithHints("UPDLOCK", "HOLDLOCK").Where(w => w.Id == 1).Select(w => w.Name).ToQueryString();
        Check(hintSql.Contains("UPDLOCK", StringComparison.Ordinal) && hintSql.Contains("HOLDLOCK", StringComparison.Ordinal), "table hint SQL: " + OneLine(hintSql));
        await using (var tx = await probe.Database.BeginTransactionAsync())
        {
            var locked = await probe.Widgets.WithHints("UPDLOCK", "HOLDLOCK").Where(w => w.Id == 1).Select(w => w.Name).SingleAsync();
            Check(locked == "Ada", "UPDLOCK HOLDLOCK read");
            await using var other = new ProbeContext(options);
            var blocked = false;
            try
            {
                await other.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 500; SELECT id FROM dbo.widgets WITH (UPDLOCK) WHERE id = 1;");
            }
            catch (Exception ex) when (LockTimeout(ex))
            {
                blocked = true;
            }
            Check(blocked, "second session blocked by UPDLOCK, HOLDLOCK");
            await tx.CommitAsync();
        }

        var dynamic = await probe.Widgets.FromTable("widgets", "dbo").Where(w => w.Name == "Bea").Select(w => w.Id).ToListAsync();
        Check(dynamic.Count == 1 && dynamic[0] == 2, "dynamic table name");
        Check(Throws<ArgumentException>(() => probe.Widgets.FromTable("widgets;drop", "dbo").ToQueryString()), "dynamic table injection rejected");

        var cte = await probe.Database.QueryAsync<Widget>($"""
            WITH src AS (
                SELECT id, name, data FROM {SqlIdent.Quote("dbo", "widgets")} WHERE id = @id
            )
            SELECT id, name, data FROM src
            """, new SqlParameter("@id", SqlDbType.BigInt) { Value = 1L });
        Check(cte.Count == 1 && cte[0].Name == "Ada" && cte[0].Data!.Contains("Ada", StringComparison.Ordinal), "CTE query");

        var updated = await probe.Database.QueryScalarsAsync<long>("""
            UPDATE dbo.widgets SET name = @name
            OUTPUT INSERTED.id
            WHERE id = @id;
            """, new SqlParameter("@name", SqlDbType.NVarChar, 100) { Value = "Ada" }, new SqlParameter("@id", SqlDbType.BigInt) { Value = 1L });
        Check(updated.Count == 1 && updated[0] == 1, "UPDATE OUTPUT INSERTED.id");

        var upserted = await probe.Database.UpsertAsync("config_probe",
            [new SqlColumn("key", "theme")],
            [new SqlColumn("value", "O'Hara; DROP TABLE widgets")]);
        Check(upserted == 1, "upsert insert @@ROWCOUNT");
        var changed = await probe.Database.UpsertAsync("config_probe",
            [new SqlColumn("key", "theme")],
            [new SqlColumn("value", "dark")]);
        Check(changed == 1, "upsert update @@ROWCOUNT");
        var stored = await probe.Config.Where(c => c.Key == "theme").Select(c => c.Value).SingleAsync();
        Check(stored == "dark", "upsert stored the update");

        Check(Throws<InvalidOperationException>(() => probe.Database.AcquireAppLockAsync("zircord-check-tx").GetAwaiter().GetResult()), "transaction applock requires a transaction");
        await using (var tx = await probe.Database.BeginTransactionAsync())
        {
            var code = await probe.Database.AcquireAppLockAsync("zircord-check-tx", AppLockMode.Exclusive, AppLockOwner.Transaction, 1000);
            Check(code >= 0, "transaction applock acquired " + code);
            await using var other = new ProbeContext(options);
            await using var otherTx = await other.Database.BeginTransactionAsync();
            var denied = await other.Database.AcquireAppLockAsync("zircord-check-tx", AppLockMode.Exclusive, AppLockOwner.Transaction, 200);
            Check(denied < 0, "second transaction applock timed out " + denied);
            var released = await probe.Database.ReleaseAppLockAsync("zircord-check-tx", AppLockOwner.Transaction);
            Check(released >= 0, "transaction applock released " + released);
            await tx.CommitAsync();
        }

        var session = await probe.Database.AcquireAppLockAsync("zircord-check-session", AppLockMode.Exclusive, AppLockOwner.Session, 1000);
        Check(session >= 0, "session applock acquired " + session);
        await using (var other = new ProbeContext(options))
        {
            var denied = await other.Database.AcquireAppLockAsync("zircord-check-session", AppLockMode.Exclusive, AppLockOwner.Session, 200);
            Check(denied < 0, "second session applock timed out " + denied);
        }
        var sessionReleased = await probe.Database.ReleaseAppLockAsync("zircord-check-session", AppLockOwner.Session);
        Check(sessionReleased >= 0, "session applock released " + sessionReleased);
    }

    await using (var model = new SpacebarDbContext(new DbContextOptionsBuilder<SpacebarDbContext>().UseSqlServer(cs).UseSqlJson().Options))
    {
        var sql = model.Users.Where(u => EF.Functions.JsonValue(u.Data, "$.global_name") == "Ada").Select(u => u.Id).ToQueryString();
        Check(sql.Contains("JSON_VALUE", StringComparison.OrdinalIgnoreCase), "SpacebarDbContext JSON_VALUE: " + OneLine(sql));
        var open = model.Users.Where(u => SqlOpenJson.Rows("[\"1\"]").Any(r => r.Value == u.Username)).Select(u => u.Id).ToQueryString();
        Check(open.Contains("OPENJSON", StringComparison.OrdinalIgnoreCase), "SpacebarDbContext OPENJSON: " + OneLine(open));
    }
}
catch (Exception ex)
{
    failures++;
    Console.Error.WriteLine("FAIL harness: " + ex);
}
finally
{
    SqlConnection.ClearAllPools();
    if (ownsDatabase)
    {
        try { await DropDatabase(server, name); }
        catch (Exception ex) { Console.Error.WriteLine("drop " + name + " failed: " + ex.Message); }
    }
}

if (failures > 0)
{
    Console.Error.WriteLine(failures + " failed");
    return 1;
}
Console.WriteLine("all checks passed on " + name);
return 0;

static bool Throws<T>(Action action) where T : Exception
{
    try { action(); return false; }
    catch (T) { return true; }
    catch (Exception ex) when (ex.InnerException is T) { return true; }
}

static bool LockTimeout(Exception ex)
{
    for (Exception? cursor = ex; cursor is not null; cursor = cursor.InnerException)
        if (cursor is SqlException sql && sql.Number == 1222) return true;
    return false;
}

static string OneLine(string sql) => sql.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

static string? ArgumentValue(string name)
{
    var args = Environment.GetCommandLineArgs();
    for (var i = 0; i < args.Length; i++)
    {
        if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            return args[i + 1];
        const string prefix = "--datasource=";
        if (name.Equals("--datasource", StringComparison.OrdinalIgnoreCase) &&
            args[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && args[i].Length > prefix.Length)
            return args[i][prefix.Length..];
    }
    return null;
}

static void StartLocalDb(string server)
{
    var instance = server.Replace("(localdb)\\", "", StringComparison.OrdinalIgnoreCase).Trim();
    if (instance.Length == 0 || instance.Contains(' ', StringComparison.Ordinal))
        throw new InvalidOperationException("Not a LocalDB instance: " + server);
    using var process = Process.Start(new ProcessStartInfo("sqllocaldb", "start " + instance)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
    }) ?? throw new InvalidOperationException("Could not start sqllocaldb.");
    if (!process.WaitForExit(30_000)) throw new TimeoutException("sqllocaldb start timed out.");
    if (process.ExitCode != 0) throw new InvalidOperationException("sqllocaldb start " + instance + " exited " + process.ExitCode);
}

static async Task CreateDatabase(string server, string name)
{
    var quoted = SqlIdent.Quote(name);
    await using var master = new SqlConnection($"Server={server};Database=master;Integrated Security=true;TrustServerCertificate=true;Encrypt=False");
    await master.OpenAsync();
    await using var command = master.CreateCommand();
    command.CommandText = "CREATE DATABASE " + quoted;
    await command.ExecuteNonQueryAsync();
}

static async Task DropDatabase(string server, string name)
{
    var quoted = SqlIdent.Quote(name);
    await using var master = new SqlConnection($"Server={server};Database=master;Integrated Security=true;TrustServerCertificate=true;Encrypt=False");
    await master.OpenAsync();
    await using var command = master.CreateCommand();
    command.CommandText = $"IF DB_ID(N'{name}') IS NOT NULL BEGIN ALTER DATABASE {quoted} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {quoted}; END";
    await command.ExecuteNonQueryAsync();
}

sealed class IdName
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
}

[System.ComponentModel.DataAnnotations.Schema.Table("widgets", Schema = "dbo")]
sealed class Widget
{
    [System.ComponentModel.DataAnnotations.Schema.Column("id")]
    public long Id { get; set; }
    [System.ComponentModel.DataAnnotations.Schema.Column("name")]
    public string Name { get; set; } = "";
    [System.ComponentModel.DataAnnotations.Schema.Column("data")]
    public string? Data { get; set; }
}

[System.ComponentModel.DataAnnotations.Schema.Table("config_probe", Schema = "dbo")]
sealed class ConfigProbe
{
    [System.ComponentModel.DataAnnotations.Schema.Column("key")]
    public string Key { get; set; } = "";
    [System.ComponentModel.DataAnnotations.Schema.Column("value")]
    public string? Value { get; set; }
}

sealed class ProbeContext(DbContextOptions<ProbeContext> options) : DbContext(options)
{
    public DbSet<Widget> Widgets => Set<Widget>();
    public DbSet<ConfigProbe> Config => Set<ConfigProbe>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Widget>().HasKey(w => w.Id);
        modelBuilder.Entity<Widget>().Property(w => w.Id).ValueGeneratedNever();
        modelBuilder.Entity<ConfigProbe>().HasKey(c => c.Key);
        modelBuilder.Entity<ConfigProbe>().Property(c => c.Key).HasMaxLength(100);
    }
}