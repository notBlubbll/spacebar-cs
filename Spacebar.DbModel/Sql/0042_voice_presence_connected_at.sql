-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss e9d908f3 VoiceState.connected_at (src/database/entities/VoiceState.ts):
-- unix seconds, bigint, nullable. Opcode 43 voice_start_time is MIN(connected_at) of the
-- channel's occupied rows. Idempotent: a database that already has the column is unchanged.

IF COL_LENGTH(N'dbo.voice_states', N'connected_at') IS NULL
    ALTER TABLE dbo.voice_states ADD connected_at bigint NULL;
GO
