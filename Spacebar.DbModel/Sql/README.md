# SQL Server database

The baseline models the **migrated PostgreSQL schema** at [`spacebarchat/server@fb69198`](https://github.com/spacebarchat/server/tree/fb69198aa297df1a01f4a6a50ff2d10e62523b85). It includes 54 upstream tables, 569 columns, 54 primary keys, 33 other indexes, 94 foreign keys and five sequences. Tables are in `dbo`. The native runner adds one table, `dbo.spacebar_schema_migrations`.

## Apply or extend the schema

Use SQL Server 2022 or later; the JSON type checks use the two-argument `ISJSON` function. Supply a connection string with an explicit application database. From the repository root:

```powershell
$env:ConnectionStrings__Spacebar = 'Server=<instance>;Initial Catalog=<database>;Integrated Security=True;Encrypt=True'
dotnet run --project Server/Spacebar.Server -- --migrate
```

`--migrate` uses the same `DatabaseMigrations.ApplyAsync` entry point as normal startup. The database itself must already exist. The migration principal needs permission to create the tables, indexes, constraints, sequences and triggers in `dbo`. No PostgreSQL, Node, external scripts or ORM are needed at runtime.

| Embedded script | Contents |
| --- | --- |
| `0001_schema.sql` | Tables, types, sequences, constraints, indexes and foreign keys. |
| `0002_delete_actions.sql` | Set-based delete behavior for overlapping cascade paths and cyclic references. |
| `0003_source_history.sql` | The 86 named upstream migrations represented by this baseline, in `dbo.migrations`. |

The runner obtains a database-scoped, exclusive, transaction-owned `sp_getapplock` **before** checking history. It applies all pending SQL and its history rows in one transaction. A failure, cancellation before commit, or disconnected session cannot leave partially applied DDL. Concurrent startups wait up to 60 seconds for the lock. A retry verifies the stored SHA-256 checksums and skips applied scripts. Conflicting pre-existing tables make the transaction fail; there is no drop/recreate or automatic adoption of unversioned data. This is a schema migration, not a PostgreSQL data importer.

Add a new `NNNN_description.sql` beside the existing scripts. Use a new, increasing four-digit number and put `GO` alone on a line between batches (not inside literals or comments). Do not edit shipped scripts or issue `BEGIN TRANSACTION` / `COMMIT` in them. The runner rejects a history that is not a prefix of its embedded scripts, including a database from a newer build.

## Storage contract and engine differences

* **IDs and defaults.** PostgreSQL `int8`, `int4`, `int2`, `bool` and `float8` map to `bigint`, `int`, `smallint`, `bit` and `float(53)`. Callers provide snowflakes. The generated columns are `categories.id`, `members.[index]`, `thread_members.[index]`, `user_settings.[index]` and `migrations.id`. Each sequence starts at 1 and accepts explicit column values like PostgreSQL `nextval` defaults. Use `OUTPUT inserted.[index]`, rather than `SCOPE_IDENTITY()`, for a new index. Source: `postgres-initial.ts:267–274,328–335,498–505,581–583`, `1769653303971-ThreadMembers.ts:7–8`, `1786139482251-Int2CategoryId.ts:7–12` (migration filenames below are under `src/database/migration/postgres/`). `badges.id` **is text**: `1782925307187-MoreInt8Fixes.ts:9–11` reverses its earlier int8 conversion.
* **JSON and arrays.** All 52 `jsonb` columns accept any valid JSON value in `nvarchar(max)`, including scalars. The 19 PostgreSQL arrays require a JSON array. For example, `guilds.channel_ordering` is `[]` or a list of snowflakes, never comma-separated text. See `1776204936000-JsonbForJsonColumns.ts`, `1776450647000-GuildChannelOrderingAsArray.ts:7–11` and `1776450647001-AllSimpleArraysToPgArrays.ts:7–27`. Four text-backed fields also require valid JSON: `config.value`, `connection_config.value`, and both settings payloads in `user_settings_protos` (`src/database/entities/{Config,ConnectionConfigEntity}.ts:29`, `UserSettingsProtos.ts:82,95`). SQL NULL and the JSON literal `null` are distinct. SQL Server stores the JSON text supplied; it does not canonicalize objects like `jsonb`. Array element type, rank, lower bounds and rectangularity are not enforced by `ISJSON`; callers must preserve the declared upstream element type and order. For a JSON consumer limited to IEEE doubles, serialize int8 snowflakes as decimal strings.
* **Binary data.** There are no `bytea` columns in the pinned PostgreSQL catalog. WebAuthn credential IDs are base64 strings and public keys are PEM, per `src/api/routes/users/@me/mfa/webauthn/credentials/index.ts:136–143`. Attachment placeholder and waveform are strings (`src/database/entities/Attachment.ts:76–83`); protocol settings are JSON text, not raw protobuf bytes. The native migration digest is an actual `binary(32)`.
* **Time.** All 26 timestamp columns use UTC `datetime2(6)`. Bind UTC `DateTime` values and normalize offset-bearing input before binding; `datetime2` does not store an offset. Read its values as UTC. Source `now()` defaults use `SYSUTCDATETIME()`; unlike PostgreSQL `now()` they observe execution time rather than the start of a transaction. The PostgreSQL timestamp range, infinity values, and arbitrary offsets are not SQL Server storage formats. See `1772404321402-EmbedCacheCreatedAt.ts:7` and `1789700696383-RelationshipSpamAndDateMeta.ts:11` for offset-aware source fields.
* **String comparisons and indexes.** Text uses the case- and accent-sensitive `Latin1_General_100_BIN2` collation independently of the database default. Human-language sorting/case folding must be chosen by the query. Non-indexed text is unbounded `nvarchar(max)`. Indexed text uses `nvarchar(850)` (1,700 bytes), including nonclustered text primary keys. This is a real length limit absent from upstream's unsized `character varying` (e.g. `postgres-initial.ts:136,159,225,407`). SQL Server string equality and uniqueness pad trailing spaces, even for BIN2: they can reject upstream keys differing only by trailing spaces. For an exact comparison of external opaque input, also compare `DATALENGTH`. The three PostgreSQL hash indexes on `instance_bans` are regular nonclustered SQL Server indexes on the same columns (`1772404321404-InstanceBansIndexes.ts:7–9`). The final upstream guild filters are preserved (`1793720801192-RoleStickerEmojiGuildIndexes.ts:7–13`). Nullable unique indexes filter **every** nullable component so multiple NULL-bearing keys remain legal.
* **Foreign keys.** All 94 pairs have enabled, trusted constraints. All ten `ON UPDATE CASCADE` rules are declarative. `0001` annotates every FK whose source delete action is implemented by `0002` rather than by SQL Server's declarative cascade. The six `INSTEAD OF DELETE` triggers operate on the entire `deleted` set. For example, a guild delete must first release that guild's own channel/template references, collect all doomed messages, then remove channels and webhooks; references from surviving rows still reject the delete. A message or ban referencing a deleted message/ban is set to NULL. Use `OUTPUT ... INTO` if capturing deleted rows on a table with a delete trigger. These are database behaviors, not conventions each route must reproduce. The graph derives from `postgres-initial.ts`, the `1776178642...` conversions and the subsequent reconciliation migrations, including `1790152636577-AvatarDecorationsRelation.ts:7–11`.

### Names and source quirks

Five upstream quoted camel-case names use native snake case: `users."settingsIndex"` → `settings_index`; `report_menus."isCurrent"` → `is_current`; `user_settings_protos."userSettings"` / `"frecencySettings"` → `user_settings` / `frecency_settings`; `sticker_packs."coverStickerId"` → `cover_sticker_fk_id`. The last one is **separate** from the pre-existing text `sticker_packs.cover_sticker_id`. The FK belongs to the bigint column (`postgres-initial.ts:418–419`; `1776178642008-Int8PrimaryKeysStickers.ts:20–27`).

`audit_logs.guild_id` is indexed **text**. The FK named `fk_audit_log_guild_id` actually references `guilds.id` from **`target_id`**, which also references `users.id` (`1788342958702-AuditLogsByGuild.ts:7–11`; `src/database/entities/AuditLog.ts:30–46`). `users.settings_index` remains unique when populated but has no FK: `1789832735103-AvatarDecorationsInitial.ts:7` drops it. `1783086174271-ReconcileTypeormModels.ts:7–17` also explicitly drops several initially plausible FKs (including `application_commands.application_id`, `automod_rules.guild_id`, `guilds.primary_category_id`). The native schema follows the resulting catalog.

### Seeds

The upstream initializer runs `postgres-initial.ts` separately and then TypeORM's named migrations (`src/database/Database.ts:183–193`). On an empty database those migrations insert no application rows. `0003` records the corresponding source history, using the declared migration names/timestamps, including the two different names ending in `1760622755598`. It leaves the next history sequence value at 87. SQL defaults such as `sessions.activities = []` (`1763630755675-default-activities-to-empty-array.ts:7–8`) are in `0001`. Dynamic configuration is initialized by the server (`src/util/util/Config.ts:56–65,110`); the upstream default categories initializer itself is a TODO (`src/util/util/Categories.ts:19`). This baseline creates no accounts, guilds, fixed tokens, or shared signing secrets.

## Verification

The initial DDL and all 86 pinned `up()` methods were replayed on an empty isolated PostgreSQL 18.2 cluster. The resulting catalog was compared to an isolated SQL Server 2025 LocalDB instance (17.0.4065.4). All 569 column names, mapped types and nullability flags, 94 FK endpoints/update actions, and 87 ordered index key lists/uniqueness flags matched. Each FK was also exercised with an actual parent update **and** delete (188 cases). Additional fixtures covered overlapped multi-row guild/user deletes, a pack referencing its own cascading sticker, surviving `NO ACTION` references, nullable uniqueness, UTC/JSON defaults and case-sensitive keys. Eight simultaneous first-run calls plus a retry yielded three native history rows and 86 source rows. A deliberately conflicting pre-existing table rolled back the entire install and retained its row; a changed migration checksum was rejected.

To rerun the multi-path regression against a **freshly migrated disposable database**, from the repository root:

```powershell
sqlcmd -S '<disposable-instance>' -d '<empty-migrated-database>' -E -I -b -i Server/Spacebar.Server/Database/tests/referential_actions.sql
```

The fixture creates its rows in a transaction and rolls them back. Files under `tests/` are not embedded migration resources.
