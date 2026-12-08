-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Discord-OSS features: Pride Flags, Badges, Shop, Staff Roles, Status Page

-- Pride badges column on users (JSON array of flag slugs)
IF COL_LENGTH('dbo.users', 'pride_badges') IS NULL
    ALTER TABLE dbo.users ADD [pride_badges] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
        CONSTRAINT [df_users_pride_badges] DEFAULT (N'[]')
        CONSTRAINT [ck_users_pride_badges] CHECK (ISJSON([pride_badges], ARRAY) = 1);
GO

-- Badge system: user activity stats for leveled badges
CREATE TABLE dbo.[user_activity_stats] (
    [user_id] bigint NOT NULL,
    [streaming_seconds] bigint NOT NULL CONSTRAINT [df_user_activity_stats_streaming] DEFAULT (0),
    [game_time_seconds] bigint NOT NULL CONSTRAINT [df_user_activity_stats_game_time] DEFAULT (0),
    [unique_games] int NOT NULL CONSTRAINT [df_user_activity_stats_unique_games] DEFAULT (0),
    [tier_unlocks] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_user_activity_stats_tier_unlocks] CHECK (ISJSON([tier_unlocks], VALUE) = 1),
    [updated_at] datetime2(6) NOT NULL CONSTRAINT [df_user_activity_stats_updated] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_user_activity_stats] PRIMARY KEY ([user_id])
);
GO

-- Badge overrides for admin-set badge rarities and progress
IF COL_LENGTH('dbo.users', 'badge_overrides') IS NULL
    ALTER TABLE dbo.users ADD [badge_overrides] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL
        CONSTRAINT [ck_users_badge_overrides] CHECK (ISJSON([badge_overrides], VALUE) = 1);
GO

-- Staff roles system
CREATE TABLE dbo.[staff_roles] (
    [id] bigint NOT NULL,
    [name] nvarchar(255) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [color] int NULL,
    [rights] bigint NOT NULL CONSTRAINT [df_staff_roles_rights] DEFAULT (0),
    [position] int NOT NULL CONSTRAINT [df_staff_roles_position] DEFAULT (0),
    [show_badge] bit NOT NULL CONSTRAINT [df_staff_roles_show_badge] DEFAULT (0),
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_staff_roles_created_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_staff_roles] PRIMARY KEY ([id])
);
GO

CREATE TABLE dbo.[staff_role_members] (
    [user_id] bigint NOT NULL,
    [role_id] bigint NOT NULL,
    [assigned_by] bigint NULL,
    [assigned_at] datetime2(6) NOT NULL CONSTRAINT [df_staff_role_members_assigned_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_staff_role_members] PRIMARY KEY ([user_id], [role_id]),
    CONSTRAINT [fk_staff_role_members_role] FOREIGN KEY ([role_id]) REFERENCES dbo.staff_roles([id]) ON DELETE CASCADE,
    CONSTRAINT [fk_staff_role_members_user] FOREIGN KEY ([user_id]) REFERENCES dbo.users([id]) ON DELETE CASCADE
);
GO

CREATE TABLE dbo.[staff_audit_log] (
    [id] bigint NOT NULL,
    [actor_id] bigint NOT NULL,
    [action] nvarchar(255) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [area] nvarchar(100) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [action_type] int NOT NULL,
    [target_id] nvarchar(255) COLLATE Latin1_General_100_BIN2 NULL,
    [options] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_staff_audit_log_options] CHECK (ISJSON([options], VALUE) = 1),
    [changes] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_staff_audit_log_changes] CHECK (ISJSON([changes], VALUE) = 1),
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_staff_audit_log_created_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_staff_audit_log] PRIMARY KEY ([id])
);
GO

-- Default staff roles (Admin, Moderator, Support, Read-only)
IF NOT EXISTS (SELECT 1 FROM dbo.staff_roles)
BEGIN
    -- Rights values match discord-oss defaults
    INSERT INTO dbo.staff_roles ([id], [name], [color], [rights], [position], [show_badge])
    VALUES
        (1, N'Admin', 0xED4245, 142426338215592076, 4, 1),
        (2, N'Moderator', 0x5865F2, 15762598695796744, 3, 1),
        (3, N'Support', 0x57F287, 29836347531329536, 2, 1),
        (4, N'Read-only audit', NULL, 81064793292668928, 1, 0);
END;
GO

-- Status page system
CREATE TABLE dbo.[status_components] (
    [id] nvarchar(255) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [name] nvarchar(255) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [description] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [status] nvarchar(50) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_status_components_status] DEFAULT (N'operational'),
    [position] int NOT NULL CONSTRAINT [df_status_components_position] DEFAULT (0),
    [group_id] nvarchar(255) COLLATE Latin1_General_100_BIN2 NULL,
    [updated_at] datetime2(6) NOT NULL CONSTRAINT [df_status_components_updated_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_status_components] PRIMARY KEY ([id]),
    CONSTRAINT [ck_status_components_status] CHECK ([status] IN (N'operational', N'degraded_performance', N'partial_outage', N'major_outage', N'under_maintenance'))
);
GO

CREATE TABLE dbo.[status_incidents] (
    [id] nvarchar(255) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [name] nvarchar(500) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [impact] nvarchar(50) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_status_incidents_impact] DEFAULT (N'none'),
    [status] nvarchar(50) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_status_incidents_status] DEFAULT (N'investigating'),
    [updates] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_status_incidents_updates] DEFAULT (N'[]') CONSTRAINT [ck_status_incidents_updates] CHECK (ISJSON([updates], ARRAY) = 1),
    [component_ids] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_status_incidents_component_ids] DEFAULT (N'[]') CONSTRAINT [ck_status_incidents_component_ids] CHECK (ISJSON([component_ids], ARRAY) = 1),
    [scheduled_for] datetime2(6) NULL,
    [scheduled_until] datetime2(6) NULL,
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_status_incidents_created_at] DEFAULT (SYSUTCDATETIME()),
    [updated_at] datetime2(6) NOT NULL CONSTRAINT [df_status_incidents_updated_at] DEFAULT (SYSUTCDATETIME()),
    [resolved_at] datetime2(6) NULL,
    CONSTRAINT [pk_status_incidents] PRIMARY KEY ([id]),
    CONSTRAINT [ck_status_incidents_impact] CHECK ([impact] IN (N'none', N'minor', N'major', N'critical', N'maintenance')),
    CONSTRAINT [ck_status_incidents_status] CHECK ([status] IN (N'investigating', N'identified', N'monitoring', N'resolved', N'scheduled', N'in_progress', N'verifying', N'completed'))
);
GO

CREATE INDEX [ix_status_incidents_status] ON dbo.status_incidents([status]);
GO

-- Status metrics table for uptime tracking
CREATE TABLE dbo.[status_metrics] (
    [id] bigint NOT NULL,
    [component_id] nvarchar(255) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [metric_type] nvarchar(50) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [value] float NOT NULL,
    [recorded_at] datetime2(6) NOT NULL CONSTRAINT [df_status_metrics_recorded_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_status_metrics] PRIMARY KEY ([id]),
    CONSTRAINT [fk_status_metrics_component] FOREIGN KEY ([component_id]) REFERENCES dbo.status_components([id]) ON DELETE CASCADE
);
GO

-- Default status components
IF NOT EXISTS (SELECT 1 FROM dbo.status_components)
BEGIN
    INSERT INTO dbo.status_components ([id], [name], [description], [position])
    VALUES
        (N'api', N'API', N'Discord API endpoints', 1),
        (N'gateway', N'Gateway', N'WebSocket gateway connections', 2),
        (N'cdn', N'Media Proxy', N'Image and file hosting', 3),
        (N'voice', N'Voice', N'Voice and video connections', 4),
        (N'push', N'Push Notifications', N'Mobile push notifications', 5);
END;
GO

-- Shop/collectibles: user collectibles inventory (all free)
CREATE TABLE dbo.[user_collectibles] (
    [user_id] bigint NOT NULL,
    [sku_id] nvarchar(255) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [item_type] nvarchar(50) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [purchased_at] datetime2(6) NOT NULL CONSTRAINT [df_user_collectibles_purchased_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_user_collectibles] PRIMARY KEY ([user_id], [sku_id]),
    CONSTRAINT [fk_user_collectibles_user] FOREIGN KEY ([user_id]) REFERENCES dbo.users([id]) ON DELETE CASCADE
);
GO
