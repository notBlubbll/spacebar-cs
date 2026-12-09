-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Cross-process background-job leases (discord-oss src/api/middlewares/RateLimit.ts and
-- workers/api/src/jobs.ts use pg_try_advisory_xact_lock per job; SQL Server has no session-scoped
-- advisory lock that outlives the transaction, so a row lease carries owner + expiry instead).
-- A worker acquires a lease for one cadence and renews it while it runs; another host sees a live
-- owner and skips. An expired lease (crashed host) can be taken over by the next tick.
IF OBJECT_ID(N'dbo.job_leases', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.job_leases (
        [name] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT pk_job_leases PRIMARY KEY,
        [owner] nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        acquired_at datetime2(6) NOT NULL CONSTRAINT df_job_leases_acquired_at DEFAULT (SYSUTCDATETIME()),
        expires_at datetime2(6) NOT NULL,
        runs bigint NOT NULL CONSTRAINT df_job_leases_runs DEFAULT (0)
    );
    CREATE INDEX ix_job_leases_expires_at ON dbo.job_leases (expires_at);
END
GO
