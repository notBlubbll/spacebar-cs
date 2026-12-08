-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss 5ca66ac3 encrypted message envelopes (src/database/entities/Message.ts encrypted?:
-- E2eeEnvelope) so report intake can run openEnvelope (src/api/util/utility/reports.ts): the
-- Ed25519 signature over the canonical signed array and AES-256-GCM of the ciphertext.
--
-- dbo.status_metrics stays the per-component uptime table from 0005. API response-time buckets
-- (src/database/entities/StatusMetric.ts: bucket_at, requests, median_ms) are a different row
-- shape, so they live in dbo.api_response_metrics instead of being forced onto that table.
--
-- Idempotent: every statement is guarded. No secrets.

IF COL_LENGTH(N'dbo.messages', N'encrypted') IS NULL
    ALTER TABLE dbo.messages ADD encrypted nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'ck_messages_encrypted' AND parent_object_id = OBJECT_ID(N'dbo.messages'))
    ALTER TABLE dbo.messages ADD CONSTRAINT ck_messages_encrypted CHECK (encrypted IS NULL OR ISJSON(encrypted, OBJECT) = 1);
GO

IF OBJECT_ID(N'dbo.api_response_metrics', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.api_response_metrics (
        id bigint NOT NULL CONSTRAINT pk_api_response_metrics PRIMARY KEY,
        bucket_at datetime2(6) NOT NULL,
        requests int NOT NULL,
        median_ms int NOT NULL
    );
    CREATE INDEX ix_api_response_metrics_bucket_at ON dbo.api_response_metrics (bucket_at);
END
GO
