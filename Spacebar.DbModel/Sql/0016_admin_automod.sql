-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Admin API surface: automod admin (settings/rules/raids/actions/appeals/quarantine/
-- join-requests/names/ip-caps/scam-list/stats/test), reports admin (queue + violation),
-- and IP bans. Pairs with Community/AdminAutomod.cs.
--
-- Reuses existing tables rather than duplicating them: dbo.instance_automod_config
-- (settings JSON, 0004_e2ee_security.sql) backs GET/PATCH .../automod/settings and
-- .../automod/rules via the live InstanceAutomod.AutomodConfig/RaidProtection.RaidConfig
-- shapes; dbo.raid_incidents/dbo.guild_raid_state (0004) back .../automod/raids; and
-- dbo.instance_bans (0001_schema.sql, already carries ip_address/fingerprint/
-- is_from_other_instance_ban/origin_instance_ban_id/is_allowlisted) backs the whole
-- ips/ip-bans surface -- no new IP-ban table. dbo.sessions.last_seen_ip (0001) backs
-- ip-caps/ips address listings (plain-text match: Accounts/AccountEndpoints.cs's
-- Ip(HttpContext) stores RemoteIpAddress.ToString(), not a hash, so these admin
-- endpoints group by exact string equality rather than upstream's /64 CIDR grouping;
-- this is a deliberate, documented scope reduction -- see
-- .opencode-findings/admin-automod-implementation.md).
--
-- New tables below are additive only and intentionally carry no FOREIGN KEY to
-- dbo.users (matching dbo.instance_automod_log's own precedent in 0004): extending
-- dbo.tr_users_delete for three more moderation-audit tables is unwarranted risk for
-- an admin-surface addition, and losing attribution on a deleted user's rows is
-- acceptable for this audit/appeal trail (same tradeoff instance_automod_log already
-- made for its own user_id).

-- NOTE: every column named `rule` is bracketed. `rule` is a T-SQL keyword that this SQL
-- Server build rejects as a bare column name in CREATE TABLE and ALTER TABLE ... ADD, even
-- though dbo.instance_automod_log (0004) itself was created with it before the behaviour
-- changed. dbo.automod_appeals.rule and the 0016 additions to instance_automod_log keep the
-- same column name as the C# code in Community/AdminAutomod.cs expects.

-- Report queue: a report submitted through the existing (still-stub) POST
-- /api/reporting/:type validator, or inserted directly by a future producer, enters
-- here; the admin surface below reads/updates it. No existing table maps to this.
IF OBJECT_ID(N'dbo.reports', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.reports (
        id bigint NOT NULL CONSTRAINT pk_reports PRIMARY KEY,
        type nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
        status nvarchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_reports_status DEFAULT (N'open'),
        reporter_id bigint NULL,
        reported_user_id bigint NULL,
        guild_id bigint NULL,
        channel_id bigint NULL,
        message_id bigint NULL,
        reason nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
        snapshot nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL
            CONSTRAINT ck_reports_snapshot CHECK (snapshot IS NULL OR ISJSON(snapshot, VALUE) = 1),
        created_at datetime2(6) NOT NULL CONSTRAINT df_reports_created_at DEFAULT (SYSUTCDATETIME()),
        resolved_by bigint NULL,
        resolved_at datetime2(6) NULL,
        resolution_note nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
        violation_id bigint NULL,
        CONSTRAINT ck_reports_status CHECK (status IN (N'open', N'resolved', N'dismissed'))
    );
    CREATE INDEX idx_reports_status_created_at ON dbo.reports(status, created_at DESC);
    CREATE INDEX idx_reports_reported_user_id ON dbo.reports(reported_user_id) WHERE reported_user_id IS NOT NULL;
    CREATE INDEX idx_reports_message_id ON dbo.reports(message_id) WHERE message_id IS NOT NULL;
END;
GO

-- Appeals against an automod action/restriction (suspension, hold, disable). Decided
-- through POST .../automod/appeals/:id; a pending (user_id, restriction) pair is kept
-- unique the same way upstream's AutomodAppeal.restriction_key does.
IF OBJECT_ID(N'dbo.automod_appeals', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.automod_appeals (
        id bigint NOT NULL CONSTRAINT pk_automod_appeals PRIMARY KEY,
        user_id bigint NOT NULL,
        username nvarchar(256) COLLATE Latin1_General_100_BIN2 NULL,
        restriction nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
        action_id bigint NULL,
        [rule] nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        reason nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
        message nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
        status nvarchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_automod_appeals_status DEFAULT (N'pending'),
        resolved_by bigint NULL,
        resolved_at datetime2(6) NULL,
        created_at datetime2(6) NOT NULL CONSTRAINT df_automod_appeals_created_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT ck_automod_appeals_status CHECK (status IN (N'pending', N'accepted', N'denied'))
    );
    CREATE INDEX idx_automod_appeals_status_created_at ON dbo.automod_appeals(status, created_at DESC);
    CREATE INDEX idx_automod_appeals_user_id ON dbo.automod_appeals(user_id);
    CREATE UNIQUE INDEX uq_automod_appeals_pending ON dbo.automod_appeals(user_id, restriction) WHERE status = N'pending';
END;
GO

-- Per-user moderation side-state the admin surface needs but dbo.users does not carry
-- (no suspended_until/join_status/join_reason/quarantine columns there): one row per
-- user that has ever been touched by a raid/automod action, a join-approval decision,
-- or a quarantine clearance. Absence of a row means "untouched" for every feature below.
IF OBJECT_ID(N'dbo.automod_user_state', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.automod_user_state (
        user_id bigint NOT NULL CONSTRAINT pk_automod_user_state PRIMARY KEY,
        suspended_until datetime2(6) NULL,
        quarantine_cleared_at datetime2(6) NULL,
        join_status nvarchar(16) COLLATE Latin1_General_100_BIN2 NULL,
        join_reason nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
        updated_at datetime2(6) NOT NULL CONSTRAINT df_automod_user_state_updated_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT ck_automod_user_state_join_status CHECK (join_status IS NULL OR join_status IN (N'pending', N'approved', N'rejected'))
    );
    CREATE INDEX idx_automod_user_state_join_status ON dbo.automod_user_state(join_status) WHERE join_status IS NOT NULL;
    CREATE INDEX idx_automod_user_state_suspended_until ON dbo.automod_user_state(suspended_until) WHERE suspended_until IS NOT NULL;
END;
GO

-- Extend dbo.instance_automod_log (0004) with the review-queue columns the admin log
-- (GET/confirm/reverse) and raids/reports cross-references need. All nullable/additive;
-- the live InstanceAutomod engine (Security/InstanceAutomod.cs, read-only) never writes
-- these and is unaffected.
-- Identifiers are bracketed because several new columns are reserved words in T-SQL
-- (`rule` is accepted by CREATE TABLE but not by ALTER TABLE ... ADD, and `reversal`/
-- `username`/`term` are safer bracketed as well).
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.instance_automod_log') AND name = 'incident_id')
    ALTER TABLE dbo.instance_automod_log ADD [incident_id] bigint NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.instance_automod_log') AND name = 'username')
    ALTER TABLE dbo.instance_automod_log ADD [username] nvarchar(256) COLLATE Latin1_General_100_BIN2 NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.instance_automod_log') AND name = 'list_id')
    ALTER TABLE dbo.instance_automod_log ADD [list_id] nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.instance_automod_log') AND name = 'list_name')
    ALTER TABLE dbo.instance_automod_log ADD [list_name] nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.instance_automod_log') AND name = 'term')
    ALTER TABLE dbo.instance_automod_log ADD [term] nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.instance_automod_log') AND name = 'excerpt')
    ALTER TABLE dbo.instance_automod_log ADD [excerpt] nvarchar(500) COLLATE Latin1_General_100_BIN2 NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.instance_automod_log') AND name = 'report_id')
    ALTER TABLE dbo.instance_automod_log ADD [report_id] bigint NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.instance_automod_log') AND name = 'violation_id')
    ALTER TABLE dbo.instance_automod_log ADD [violation_id] bigint NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.instance_automod_log') AND name = 'reversal')
    ALTER TABLE dbo.instance_automod_log ADD [reversal] nvarchar(32) COLLATE Latin1_General_100_BIN2 NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.instance_automod_log') AND name = 'confirmed_at')
    ALTER TABLE dbo.instance_automod_log ADD [confirmed_at] datetime2(6) NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.instance_automod_log') AND name = 'confirmed_by')
    ALTER TABLE dbo.instance_automod_log ADD [confirmed_by] bigint NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.instance_automod_log') AND name = 'idx_instance_automod_log_incident_id')
    CREATE INDEX [idx_instance_automod_log_incident_id] ON dbo.instance_automod_log([incident_id]) WHERE [incident_id] IS NOT NULL;
GO
