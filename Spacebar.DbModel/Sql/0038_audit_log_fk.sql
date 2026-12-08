-- SPDX-License-Identifier: AGPL-3.0-or-later
-- The audit log's target_id is a user id for account-targeted actions (official DMs, reports).
-- 0001_schema.sql also put a foreign key named fk_audit_log_guild_id on target_id -> guilds,
-- which makes a user-targeted row impossible. Keep the correct target-user FK and drop the
-- misnamed guild FK; guild-scoped audit rows are filtered by guild_id in the queries.
IF EXISTS (SELECT 1 FROM sys.foreign_keys WHERE [name] = N'fk_audit_log_guild_id' AND [parent_object_id] = OBJECT_ID(N'dbo.audit_logs'))
    ALTER TABLE dbo.[audit_logs] DROP CONSTRAINT [fk_audit_log_guild_id];
GO
