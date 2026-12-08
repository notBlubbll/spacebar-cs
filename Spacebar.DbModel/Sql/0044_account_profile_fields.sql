-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss 5ca66ac3 typing indicator style (src/database/entities/User.ts typing_indicator_style,
-- written by src/api/util/utility/typingIndicator.ts normalizeTypingIndicatorStyle through
-- PATCH /users/@me). Idempotent. No secrets.

IF COL_LENGTH(N'dbo.users', N'typing_indicator_style') IS NULL
    ALTER TABLE dbo.users ADD typing_indicator_style nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL
        CONSTRAINT ck_users_typing_indicator_style CHECK (typing_indicator_style IS NULL OR ISJSON(typing_indicator_style, OBJECT) = 1);
GO
