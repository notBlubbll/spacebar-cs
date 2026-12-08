-- SPDX-License-Identifier: AGPL-3.0-or-later
-- dbo.audit_logs.target_id is polymorphic: a user id for account actions, a role, channel,
-- message or guild id for everything else (upstream AuditLog.target_id is a plain nullable
-- column with no FK). 0001_schema.sql created two foreign keys on it --
-- fk_audit_log_guild_id (dropped by 0038) and fk_audit_log_target_user_id -- so any role,
-- channel or message-targeted audit row failed with SQL 547 and surfaced as
-- "409 Conflicting guild operation". Keep only the actor FK on user_id.
IF EXISTS (SELECT 1 FROM sys.foreign_keys WHERE [name] = N'fk_audit_log_target_user_id' AND [parent_object_id] = OBJECT_ID(N'dbo.audit_logs'))
    ALTER TABLE dbo.[audit_logs] DROP CONSTRAINT [fk_audit_log_target_user_id];
GO
