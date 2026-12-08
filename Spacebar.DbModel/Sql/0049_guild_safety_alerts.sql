-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss Guild.safety_alerts_channel_id (src/database/entities/Guild.ts): the channel where
-- Discord posts raid/security alerts. bigint snowflake, nullable. Idempotent: a database that
-- already has the column is unchanged. No FK is added on purpose -- channel deletion clears the
-- reference in application code, and a guild-owned channel FK would add a delete-order hazard
-- that the other guild channel references already work around in 0002_delete_actions.sql.

IF COL_LENGTH(N'dbo.guilds', N'safety_alerts_channel_id') IS NULL
    ALTER TABLE dbo.guilds ADD safety_alerts_channel_id bigint NULL;
GO
