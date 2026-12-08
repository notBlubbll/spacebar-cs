-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Rate policy parity (pairs with Operations/StoredRateWindows.cs, Protocol/InstanceSettingsModel.cs).
--
-- dbo.rate_limits (0001_schema.sql) keys its rows by a bigint id, while upstream's limiter keys a
-- window by a string "<executor>:<limiter>:<bucket>" (src/api/middlewares/RateLimit.ts:196). That
-- table cannot hold those keys, so shared windows get their own table. One row per key; the
-- atomic increment lives in StoredRateWindows.Hit (raw T-SQL MERGE ... OUTPUT).
IF OBJECT_ID(N'dbo.rate_windows', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.rate_windows (
        [key] nvarchar(400) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT pk_rate_windows PRIMARY KEY,
        executor_id nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        hits int NOT NULL,
        blocked bit NOT NULL,
        expires_at datetime2(6) NOT NULL
    );
    CREATE INDEX ix_rate_windows_expires_at ON dbo.rate_windows (expires_at);
END;
GO
