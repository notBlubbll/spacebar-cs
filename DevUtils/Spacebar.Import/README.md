# Offline PostgreSQL → SQL Server import

`Spacebar.Import` turns **one full PostgreSQL custom-format archive** into **one new native SQL Server `.bak`**. There is no connection-string argument. The program does not start Spacebar, read `.env`, use an existing PostgreSQL login, attach to an existing SQL Server instance, or restore over a database. An existing output path is an error.

From the repository root, on Windows with .NET 11, PostgreSQL 18 tools (`initdb`, `pg_ctl`, `pg_restore`, `psql`) and SQL Server 2022+ LocalDB (`SqlLocalDB`) on `PATH`:

```powershell
dotnet run --project Server/Spacebar.Import -- D:\backups\spacebar.dump D:\backups\spacebar-new.bak
```

Use a trusted full `pg_dump -Fc` archive from **one consistent backup**, including schema, every table's data, `migrations` and sequence states. A data-only file, collection of separately dumped tables, plain SQL script, `pg_dumpall`, or dump with unsupported objects is not accepted. The tool cannot infer rows or databases omitted before the archive was made. External CDN/blob-store files, signing keys, environment settings, PostgreSQL roles and grants are outside this database artifact. Use the original archive and accompanying media/keys as the source of record.

## What gets published

1. Check the archive table of contents (including a `TABLE DATA` entry for every table and a `SEQUENCE SET` entry for every sequence). Restore it on loopback, under a freshly generated ordinary PostgreSQL database-owner login, in a new private cluster. No input archive SQL is executed on SQL Server. Roles/ACLs/tablespaces/comments aren't imported. Tables from non-public schemas, large objects, views, extensions, custom code/triggers and other unsupported objects stop the import.
2. Match the complete migration ledger **and** PostgreSQL column catalog. The catalog includes original quoted names, actual types/array element types, type modifiers, nullability, primary key positions and defaults. Reject a missing/unknown migration or column rather than guessing from the last timestamp. Check the resulting target against the native schema, including the distinct `sticker_packs.cover_sticker_id` text and `"coverStickerId"` foreign key; see [the storage contract](../Spacebar.Server/Database/README.md).
3. Create a new uniquely named LocalDB instance and a new database using the current Windows user's local instance identity. Apply the **server's own** embedded `DatabaseMigrations.ApplyAsync`. In a single SQL transaction, replace its generated upstream history seed with the actual source ledger (including original IDs), import all source tables with their explicit values, restore the next values of all five sequences, and revalidate every FK with `WITH CHECK CHECK`. The separate native checksum ledger is kept intact. Check constraints and unique indexes remain active. Cyclic/self references need no insert-order guesses.
4. Stream both databases in the same primary-key order and compare **every field of every row** before commit. Strings use ordinal .NET equality (including trailing spaces); floats compare bit patterns. Report each table's checked row and column counts. On failure discard the private work. Create a `COPY_ONLY, CHECKSUM` SQL Server backup, run `RESTORE VERIFYONLY WITH CHECKSUM`, and publish by a non-overwriting same-directory rename.

The output is a native backup of the `Spacebar` database with logical files `Spacebar` and `Spacebar_log`. Restore under a **new** database name using the destination server's own data/log paths (`RESTORE FILELISTONLY`, then `WITH MOVE`). SQL Server cannot restore a backup made by a newer major engine on an older engine; use a compatible LocalDB version. The LocalDB edition's per-database size limit applies to the converted data. Import and verification also require working space for both databases, the local backup, and the output. Scratch files and instances are removed on normal success or handled failure. A hard process/OS kill can leave a `spacebar-import-*` working directory and `SBImport<guid>` instance.

## March and April

| Source tree | Recognized ledger |
| --- | --- |
| March `f5ecdd7f` (`Spacebar/`) | 47, through `LastPinTimestampAsDate1771997061671` |
| April `07bdc337` (`Server/server/`) | 52, through `InstanceBansIndexes1772404321404` |
| Pinned `fb69198a` | 86, through `RoleStickerEmojiGuildIndexes1793720801192` |

Local backups are refused by default. `--upgrade-legacy` explicitly permits **only** the pinned upstream migrations on the private restored copy. It does not waive the fidelity checks:

```powershell
dotnet run --project Server/Spacebar.Import -- D:\backups\april.dump D:\backups\april-ported.bak --upgrade-legacy
```

The upgrader reports affected field names and row counts and refuses non-null `attachments.url` / `proxy_url`, populated `security_settings.allowed_algorithms`, discarded `read_states.last_message_id` sentinels, non-canonical numeric identifiers, duplicate JSON object keys, malformed JSON, and array strings whose actual elements would be changed by upstream's punctuation removal. In particular, the legacy attachment URL columns were required, so a standard legacy archive containing attachments will be refused: the pinned schema has no place for those two stored URLs. Preserve those records in the original archive; no flag silently discards them. The original source files are never changed. Older, partially migrated, `DB_SYNC`-only, or modified data layouts require separate reconciliation. Errors during application of upstream constraints/casts stop the import. Upstream March→April runs `VACUUM` across a commit boundary; that occurs only in disposable PostgreSQL. The SQL Server data transaction never partially publishes an upgrade.

`jsonb` uses PostgreSQL's stored JSON representation, including exact decimal numerals. A legacy text→`jsonb` migration normalizes whitespace, key order and number formatting. Existing text and text-backed JSON remain exactly as read. Empty strings, SQL NULL, JSON `null`, empty arrays and null array elements remain distinct. Standard arrays become JSON arrays in their stored order (int8 numbers are emitted as exact decimal tokens); multidimensional or non-1-based arrays are rejected. `timestamptz` is projected in UTC; `timestamp without time zone` preserves its wall-clock fields interpreted as UTC. Dates outside years 1–9999, infinity and non-finite floats cannot be represented. Values rejected by the native schema (e.g. a key too long for `nvarchar(850)`, or distinct source keys differing only in trailing spaces) fail the whole load. Binary `bytea` maps to `varbinary`; this particular pinned catalog has no `bytea` columns. Password hashes/keys remain opaque within the stored JSON or text; no rehashing, case folding, token regeneration or base64 decoding occurs.

## Reproduce with synthetic data

The three fixture runs passed on PostgreSQL 18.2 and SQL Server 2025 LocalDB 17.0.4065.4. March and April applied 39 and 34 migrations respectively; each converted 90 synthetic rows. The pinned fixture converted 95 rows. Each run checked all 54 tables / 569 columns and 94 foreign keys, then **restored** the published backup into a second fresh instance. Restored-value assertions covered the account password hash, mixed-case email, Unicode, trailing spaces, 64-bit rights and array IDs, and the next history-sequence value. The pinned fixture also checked a real cyclic reference and a timezone-normalized microsecond timestamp. Negative fixtures confirmed no overwrite, no implicit legacy upgrade, and no published output for lossy attachment removal or a non-1-based array.

`generate.cjs` is a development tool for Node 24+ and a local Git checkout containing the three exact revisions. It reads immutable Git blobs; it invokes migration `up()` methods against a query collector, not a server or database. `bundle` regenerates `Legacy.sql` and `PinnedHistory.tsv`; the three version modes generate a **disposable test fixture** from each revision's actual initial DDL and migrations. The production importer requires neither Node nor the checkout. From the repo root:

```powershell
$upstream = 'D:\src\spacebar-server'
$work = New-Item -ItemType Directory (Join-Path $env:TEMP ('sb-fixture-' + [guid]::NewGuid().ToString('N')))
foreach ($version in 'march','april','current') {
    $sql = Join-Path $work.FullName "$version.sql"
    node Server/Spacebar.Import/generate.cjs $upstream $version $sql
    if ($LASTEXITCODE) { throw 'Fixture generation failed' }
    dotnet run --project Server/Spacebar.Import/Tests/Smoke.csproj -- $sql $version
    if ($LASTEXITCODE) { throw "Import test failed: $version" }
}
```

The optional third smoke-test argument writes a **new** catalog reference file from the freshly bootstrapped synthetic cluster instead of running an import. The reference inputs and emitted schema SQL derive from Spacebar under AGPL-3.0-or-later; see [COPYING](../Spacebar.Server/COPYING).
