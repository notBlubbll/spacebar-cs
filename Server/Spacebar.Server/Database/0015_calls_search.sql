-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 DM/group-DM call ring state.
-- Upstream keeps ring timeouts purely in-process (src/database/voice/PrivateCalls.ts); there is no
-- upstream "PrivateCalls" table to mirror 1:1 (see Data/Entities/PrivateCall.cs for the full rationale).
-- This table persists just that ring-timeout map per channel so POST .../call/ring, POST
-- .../call/stop-ringing and the CALL_CONNECT (op 13) gateway opcode agree on state across requests/
-- restarts. The messages/search/tabs surface (Chat/SearchTabs.cs) adds no new tables: it reuses
-- dbo.messages via the same predicates as the existing GET .../messages/search route.
IF OBJECT_ID(N'dbo.private_calls', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.private_calls (
        channel_id bigint NOT NULL CONSTRAINT pk_private_calls PRIMARY KEY,
        region nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_private_calls_region DEFAULT (N'spacebar'),
        ringing nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_private_calls_ringing DEFAULT (N'{}'),
        updated_at datetime2(6) NOT NULL CONSTRAINT df_private_calls_updated_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT ck_private_calls_ringing_json CHECK (ISJSON(ringing) = 1),
        CONSTRAINT fk_private_calls_channel FOREIGN KEY (channel_id) REFERENCES dbo.channels(id) ON DELETE CASCADE
    );
END;
