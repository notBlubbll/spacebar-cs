# SQL Server migration and query contract against a disposable LocalDB instance.
#
# Creates a fresh sqllocaldb instance named SpacebarCheck<random> and a SpacebarTest catalog,
# applies the embedded migrations through dotnet Spacebar.Server.dll --migrate, then checks
# that dbo.spacebar_schema_migrations records exactly the ordered Sql/*.sql scripts, that the
# expected tables exist, that Sql/tests/referential_actions.sql succeeds, that representative
# T-SQL (JSON_VALUE, OPENJSON, a filtered index under QUOTED_IDENTIFIER, sp_getapplock, a CTE)
# returns the expected scalars, and that the SqlExtensionsChecks harness exits 0 against the same
# instance.
#
# Never points at a real database. The instance name is generated here. The harness is pointed at
# that instance only and refuses any other server. No password or connection string is written to a
# source file. Stdlib only. LocalDB's service account needs the pyfix ACL shim on PYTHONPATH
# because Python's TemporaryDirectory is otherwise private.
#
# Usage (from the snapshot root, after a normal build):
#   python Test/Spacebar.Server/contracts/sql_contract.py

import os
import re
import subprocess
import tempfile
import time
from pathlib import Path
from uuid import uuid4

ROOT = Path(__file__).absolute().parents[3]
SQL = ROOT / "Spacebar.DbModel" / "Sql"
DLL = Path(os.environ.get(
    "SPACEBAR_SERVER_DLL",
    ROOT / "Spacebar.API" / "bin" / "Debug" / "net11.0" / "Spacebar.Server.dll"))
HARNESS = SQL / "tests" / "SqlExtensionsChecks" / "SqlExtensionsChecks.csproj"
SCRIPT_NAME = re.compile(r"^[0-9]{4}_[a-z0-9_]+\.sql$")
EXPECTED_TABLES = (
    "users", "guilds", "channels", "messages", "audit_logs",
    "e2ee_devices", "store_packs", "store_items", "spacebar_schema_migrations",
    # 0074_schema_gap_closure.sql
    "storage_inventory_runs", "storage_inventory_work", "storage_quota_accounts",
    "storage_quota_objects", "storage_quota_operations",
    "guild_member_verification_fields", "join_request_form_responses",
)

# Columns added by 0074_schema_gap_closure.sql. Kept explicit so a migration that silently
# stops short of one of them fails the contract instead of only the service using it.
EXPECTED_COLUMNS = (
    ("channels", "version"), ("channels", "default_sort_order"),
    ("channels", "default_forum_layout"), ("channels", "default_tag_setting"),
    ("cloud_attachments", "content_hash"), ("emojis", "version"), ("roles", "version"),
    ("guilds", "channels_version"), ("guilds", "vanity_url_code"),
    ("guilds", "member_verification_version"), ("guilds", "member_verification_description"),
    ("members", "onboarding_responses"), ("members", "completed_new_member_actions"),
    ("messages", "soundboard_sounds"), ("messages", "call"),
    ("raid_incidents", "kind"), ("raid_incidents", "user_ids"),
    ("tags", "position"), ("thread_members", "user_id"),
    ("applications", "interactions_private_key"), ("applications", "integration_types_config"),
    ("applications", "widget_config"), ("applications", "widget_public"),
    ("automod_appeals", "restriction_key"), ("user_violations", "appeal_review_messages"),
    ("users", "hide_premium_badge"),
    ("scheduled_messages", "payload"), ("scheduled_messages", "state"),
    ("scheduled_messages", "claim_token"), ("scheduled_messages", "claim_until"),
    ("scheduled_messages", "message_id"),
)


def _sqlcmd(args, attempts=4):
    # LocalDB name resolution occasionally fails for a second right after the instance starts.
    last = None
    for attempt in range(attempts):
        last = subprocess.run(args, capture_output=True, text=True)
        if last.returncode == 0:
            return last
        blob = ((last.stdout or "") + "\n" + (last.stderr or "")).lower()
        transient = any(phrase in blob for phrase in (
            "server is not found", "not found or not accessible", "error locating server",
            "network-related or instance-specific", "login timeout expired", "wait operation timed out"))
        if not transient or attempt + 1 == attempts:
            raise RuntimeError("sqlcmd failed (%s):\n%s\n%s" % (last.returncode, last.stdout, last.stderr))
        time.sleep(1.5 * (attempt + 1))
    raise RuntimeError("sqlcmd failed:\n%s\n%s" % (last.stdout if last else "", last.stderr if last else ""))


def sql(datasource, catalog, query):
    # -I sets QUOTED_IDENTIFIER for the session. The batch goes through a file because sqlcmd
    # re-parses -Q on Windows and treats quotes inside JSON literals as argument boundaries.
    handle = tempfile.NamedTemporaryFile("w", suffix=".sql", delete=False, encoding="utf-8")
    try:
        handle.write(query)
        handle.close()
        result = _sqlcmd([
            "sqlcmd", "-S", datasource, "-d", catalog, "-E", "-C", "-I", "-b", "-l", "60",
            "-y", "8000", "-h", "-1", "-i", handle.name,
        ])
    finally:
        os.remove(handle.name)
    return result.stdout


def scalar(datasource, catalog, query):
    lines = [line.strip() for line in sql(datasource, catalog, query).splitlines() if line.strip()]
    if len(lines) != 1:
        raise AssertionError("expected one scalar, got %r" % (lines,))
    return lines[0]

def main():
    if not DLL.is_file():
        raise FileNotFoundError(DLL)
    scripts = sorted(path.name for path in SQL.glob("[0-9][0-9][0-9][0-9]_*.sql"))
    if not scripts or any(not SCRIPT_NAME.match(name) for name in scripts):
        raise AssertionError("migration filenames are not the expected NNNN_name.sql set: %s" % (scripts,))
    if len({name[:4] for name in scripts}) != len(scripts):
        raise AssertionError("duplicate migration numbers: %s" % (scripts,))

    instance = "SpacebarCheck" + uuid4().hex[:12]
    if not instance.startswith("SpacebarCheck") or ";" in instance:
        raise AssertionError(instance)
    datasource = "(localdb)\\" + instance
    # SpacebarTest is the catalog every other contract migrates. The harness is given only the
    # instance name and creates its own SpacebarCheck* catalog beside it.
    catalog = "SpacebarTest"
    connection = (
        "Server=%s;Initial Catalog=%s;Integrated Security=true;TrustServerCertificate=true" % (datasource, catalog)
    )
    checks = 0
    with tempfile.TemporaryDirectory(prefix="spacebar-sql-contract-") as directory:
        # Python's private DACL hides TemporaryDirectory from LocalDB's service account.
        subprocess.run(["icacls", directory, "/inheritance:e"], check=False, capture_output=True)
        subprocess.run(["sqllocaldb", "create", instance, "-s"], check=True)
        try:
            path = str(Path(directory)).replace("'", "''")
            _sqlcmd([
                "sqlcmd", "-S", datasource, "-E", "-C", "-b", "-l", "60", "-Q",
                "CREATE DATABASE [%s] ON (NAME=N'%s', FILENAME=N'%s\\data.mdf') "
                "LOG ON (NAME=N'%s_log', FILENAME=N'%s\\log.ldf');" % (catalog, catalog, path, catalog, path),
            ])

            env = {k: v for k, v in os.environ.items()
                   if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            env["ConnectionStrings__Spacebar"] = connection
            migrated = subprocess.run(
                ["dotnet", str(DLL), "--migrate"], env=env, cwd=directory, capture_output=True, text=True)
            if migrated.returncode != 0:
                raise AssertionError("--migrate exited %s:\n%s\n%s" % (migrated.returncode, migrated.stdout, migrated.stderr))
            checks += 1

            recorded = [line.strip() for line in sql(
                datasource, catalog,
                "SET NOCOUNT ON; SELECT [name] FROM dbo.spacebar_schema_migrations ORDER BY [name];",
            ).splitlines() if line.strip()]
            if recorded != scripts:
                missing = [name for name in scripts if name not in recorded]
                extra = [name for name in recorded if name not in scripts]
                raise AssertionError("spacebar_schema_migrations mismatch\nmissing=%s\nextra=%s\nrecorded=%s" % (missing, extra, recorded))
            checks += 1

            present = {line.strip() for line in sql(
                datasource, catalog,
                "SET NOCOUNT ON; SELECT t.name FROM sys.tables t "
                "JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name = N'dbo';",
            ).splitlines() if line.strip()}
            missing_tables = [name for name in EXPECTED_TABLES if name not in present]
            if missing_tables:
                raise AssertionError("schema is missing tables: %s" % (missing_tables,))
            checks += 1

            columns = {tuple(line.strip().split(".", 1)) for line in sql(
                datasource, catalog,
                "SET NOCOUNT ON; SELECT t.name + N'.' + c.name FROM sys.columns c "
                "JOIN sys.tables t ON t.object_id = c.object_id "
                "JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name = N'dbo';",
            ).splitlines() if line.strip()}
            missing_columns = ["%s.%s" % (table, column) for table, column in EXPECTED_COLUMNS
                               if (table, column) not in columns]
            if missing_columns:
                raise AssertionError("schema is missing columns: %s" % (missing_columns,))
            checks += 1

            # 0074 is guard-only, so applying the script directly a second and third time must be
            # a no-op that still exits 0. This catches a guard that only works on a fresh catalog.
            for _ in range(2):
                again = subprocess.run([
                    "sqlcmd", "-S", datasource, "-d", catalog, "-E", "-C", "-I", "-b", "-l", "60",
                    "-i", str(SQL / "0074_schema_gap_closure.sql"),
                ], capture_output=True, text=True)
                if again.returncode != 0:
                    raise AssertionError("0074 re-apply failed (%s):\n%s\n%s" % (again.returncode, again.stdout, again.stderr))
            checks += 1

            actions = subprocess.run([
                "sqlcmd", "-S", datasource, "-d", catalog, "-E", "-C", "-I", "-b", "-l", "60",
                "-i", str(SQL / "tests" / "referential_actions.sql"),
            ], capture_output=True, text=True)
            if actions.returncode != 0 or "Referential action fixtures passed." not in (actions.stdout or ""):
                raise AssertionError("referential_actions.sql failed (%s):\n%s\n%s" % (actions.returncode, actions.stdout, actions.stderr))
            checks += 1

            checks += representative_queries(datasource, catalog)

            harness_env = dict(os.environ)
            harness_env.pop("SQL_EXTENSIONS_DATASOURCE", None)
            harness = subprocess.run(
                ["dotnet", "run", "--project", str(HARNESS), "-c", "Debug", "--", "--datasource", datasource],
                env=harness_env, capture_output=True, text=True)
            if harness.returncode != 0:
                tail = ((harness.stdout or "") + "\n" + (harness.stderr or ""))[-6000:]
                raise AssertionError("SqlExtensionsChecks exited %s:\n%s" % (harness.returncode, tail))
            checks += 1
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False, capture_output=True)
            deleted = subprocess.run(["sqllocaldb", "delete", instance], capture_output=True, text=True)
            if deleted.returncode != 0:
                time.sleep(1)
                subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False, capture_output=True)
                subprocess.run(["sqllocaldb", "delete", instance], check=False, capture_output=True)

    print("PASS: %s sql migration/query checks" % checks)

def representative_queries(datasource, catalog):
    # Small T-SQL shapes the migrated schema must actually execute. Each returns one asserted scalar.
    ran = 0

    value = scalar(datasource, catalog, """
        SET NOCOUNT ON;
        DECLARE @doc nvarchar(max) = N'{"global_name":"Ada"}';
        SELECT JSON_VALUE(@doc, '$.global_name');
    """)
    if value != "Ada":
        raise AssertionError("JSON_VALUE returned %r" % (value,))
    ran += 1

    opened = scalar(datasource, catalog, """
        SET NOCOUNT ON;
        SELECT STRING_AGG(CONVERT(varchar(20), CAST([value] AS bigint)), ',') WITHIN GROUP (ORDER BY CAST([key] AS int))
        FROM OPENJSON(N'[1,2,3]');
    """)
    if opened != "1,2,3":
        raise AssertionError("OPENJSON returned %r" % (opened,))
    ran += 1

    # The partial unique index on users.settings_index is created with QUOTED_IDENTIFIER ON, so an
    # insert that supplies the filtered key only succeeds in a session with the same setting (-I).
    filtered = scalar(datasource, catalog, """
        SET NOCOUNT ON;
        SET QUOTED_IDENTIFIER ON;
        INSERT INTO dbo.users (
            id, username, discriminator, desktop, mobile, premium, premium_type, bot, bio, system,
            nsfw_allowed, mfa_enabled, created_at, verified, disabled, deleted, flags, public_flags,
            purchased_flags, premium_usage_flags, rights, data, fingerprints, settings_index)
        VALUES (
            910001, N'probe', N'0001', 0, 0, 0, 0, 0, N'', 0,
            0, 0, SYSUTCDATETIME(), 0, 0, 0, 0, 0,
            0, 0, 0, N'{}', N'[]', 7);
        SELECT COUNT(*) FROM dbo.users WITH (INDEX(rel_0c14beb78d8c5ccba66072adbc)) WHERE settings_index = 7;
    """)
    if filtered != "1":
        raise AssertionError("filtered index insert returned %r" % (filtered,))
    ran += 1

    locked = scalar(datasource, catalog, """
        SET NOCOUNT ON;
        SET XACT_ABORT ON;
        BEGIN TRANSACTION;
        DECLARE @result int;
        EXEC @result = sys.sp_getapplock
            @Resource = N'sql-contract-probe', @LockMode = 'Exclusive', @LockOwner = 'Transaction',
            @LockTimeout = 1000, @DbPrincipal = 'public';
        IF @result < 0 THROW 51000, 'sp_getapplock failed.', 1;
        DECLARE @released int;
        EXEC @released = sys.sp_releaseapplock
            @Resource = N'sql-contract-probe', @LockOwner = 'Transaction', @DbPrincipal = 'public';
        IF @released < 0 THROW 51000, 'sp_releaseapplock failed.', 1;
        COMMIT;
        SELECT CONCAT(CONVERT(varchar(11), @result), ',', CONVERT(varchar(11), @released));
    """)
    if locked != "0,0":
        raise AssertionError("sp_getapplock/release returned %r" % (locked,))
    ran += 1

    folded = scalar(datasource, catalog, """
        SET NOCOUNT ON;
        WITH src AS (
            SELECT CAST([value] AS bigint) AS n FROM OPENJSON(N'[1,2,3]')
        )
        SELECT SUM(n) FROM src;
    """)
    if folded != "6":
        raise AssertionError("CTE returned %r" % (folded,))
    ran += 1

    return ran


if __name__ == "__main__":
    main()