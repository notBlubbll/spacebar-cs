-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Rigel role hoist ordering (rigelchat/server v0.1.0-alpha.12 src/models/role.rs):
-- roles carry an optional hoist_position independent of their permission position.
-- The PATCH/DELETE /guilds/{id}/roles/hoist-positions routes in Guilds/GuildRoles.cs
-- reorder and reset it. Idempotent. No secrets.

IF COL_LENGTH(N'dbo.roles', N'hoist_position') IS NULL
    ALTER TABLE dbo.roles ADD hoist_position int NULL;
GO
