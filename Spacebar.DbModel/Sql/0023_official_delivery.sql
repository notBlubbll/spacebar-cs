-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Admin API: official communications (announcements + official-account conversations).
-- Pairs with Admin/OfficialCommunications.cs and Admin/OfficialDeliveryWorker.cs.
--
-- Upstream discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 keeps a staff
-- announcement in "announcements" (src/database/migration/postgres/
-- 1791060000001-AppealsAndAnnouncements.ts plus the durable/attachment_count columns
-- added by 1791805000427-AnnouncementDelivery.ts) and queues one row per recipient in
-- "announcement_deliveries" (src/database/entities/AnnouncementDelivery.ts), which a
-- 5-second worker drains through sendSystemDM. It also records each delivered DM in
-- "announcement_messages" (src/database/entities/AnnouncementMessage.ts) so that
-- deleting an announcement can take the messages back.
--
-- Scope difference from upstream (deliberate, documented in
-- .opencode-findings/admin-content-implementation.md): upstream seals the attachments
-- into an encrypted on-disk spool keyed to the official account's E2EE identity and
-- delivers every DM as an E2EE payload whose plaintext only the recipient's browsers
-- hold (src/api/util/utility/systemEncryption.ts). This port's DM pipeline is not
-- end-to-end encrypted, so announcements here are delivered as ordinary system-DM
-- messages and no attachment spool is written; `attachment_count` is still stored so
-- the API shape matches.
--
-- Neither table carries a FOREIGN KEY to dbo.users. announcement_deliveries has two
-- such keys upstream (announcement_id -> announcements ON DELETE CASCADE and user_id ->
-- users ON DELETE CASCADE). A second cascading path from dbo.users into a table that
-- already cascades from dbo.users is rejected by SQL Server ("may cause cycles or
-- multiple cascade paths"), the same restriction Database/0010_join_requests.sql hit.
-- Rather than add one cascading and one bare key, both references are left unenforced
-- exactly like the moderation-audit tables in Database/0016_admin_automod.sql: the
-- delivery worker already treats a missing announcement or recipient as a terminal
-- "failed" row, and DELETE /announcements/{id} removes both tables' rows itself.

-- Staff announcements the official account sends (upstream src/database/entities/Announcement.ts: created by
-- migration 1791060000001-AppealsAndAnnouncements.ts, with durable/attachment_count from 1791805000427).
-- `title` is kept for parity: only announcements sent before they became plain messages have one.
IF OBJECT_ID(N'dbo.announcements', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.announcements (
        id bigint NOT NULL CONSTRAINT pk_announcements PRIMARY KEY,
        title nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
        body nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
        audience varchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
        sent_by bigint NULL,
        recipient_count int NOT NULL CONSTRAINT df_announcements_recipient_count DEFAULT (0),
        attachment_count int NOT NULL CONSTRAINT df_announcements_attachment_count DEFAULT (0),
        durable bit NOT NULL CONSTRAINT df_announcements_durable DEFAULT (0),
        created_at datetime2(6) NOT NULL CONSTRAINT df_announcements_created_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT ck_announcements_audience CHECK (audience IN ('everyone', 'staff', 'selected'))
    );
    CREATE INDEX idx_announcements_created_at ON dbo.announcements(created_at DESC);
END;
GO

-- One row per (announcement, recipient) that still has to receive the announcement DM.
-- status: queued -> delivering -> delivered | failed; "queued" is also where a
-- transient failure returns to (bounded by `attempts`).
IF OBJECT_ID(N'dbo.announcement_deliveries', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.announcement_deliveries (
        announcement_id bigint NOT NULL,
        user_id bigint NOT NULL,
        status varchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL
            CONSTRAINT df_announcement_deliveries_status DEFAULT ('queued'),
        attempts int NOT NULL CONSTRAINT df_announcement_deliveries_attempts DEFAULT (0),
        next_retry_at datetime2(6) NOT NULL CONSTRAINT df_announcement_deliveries_next_retry_at DEFAULT (SYSUTCDATETIME()),
        last_error nvarchar(256) COLLATE Latin1_General_100_BIN2 NULL,
        lease_token varchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        message_id bigint NULL,
        updated_at datetime2(6) NOT NULL CONSTRAINT df_announcement_deliveries_updated_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT pk_announcement_deliveries PRIMARY KEY (announcement_id, user_id),
        CONSTRAINT ck_announcement_deliveries_status CHECK (status IN ('queued', 'delivering', 'delivered', 'failed'))
    );
    CREATE INDEX idx_announcement_deliveries_ready ON dbo.announcement_deliveries(status, next_retry_at) WHERE status IN ('queued', 'delivering');
    CREATE INDEX idx_announcement_deliveries_user ON dbo.announcement_deliveries(user_id);
END;
GO

-- Each DM an announcement was delivered as, so DELETE /announcements/{id} can take the messages back
-- (upstream src/database/entities/AnnouncementMessage.ts). Keyed on message_id like upstream.
IF OBJECT_ID(N'dbo.announcement_messages', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.announcement_messages (
        message_id bigint NOT NULL CONSTRAINT pk_announcement_messages PRIMARY KEY,
        channel_id bigint NOT NULL,
        user_id bigint NOT NULL,
        announcement_id bigint NOT NULL
    );
    CREATE INDEX idx_announcement_messages_announcement_id ON dbo.announcement_messages(announcement_id);
END;
GO
