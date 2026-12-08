-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Guild depth slice (discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577):
--   * dbo.guilds.home_header -- Guild.home_header (src/database/entities/Guild.ts), written by
--     PATCH /api/guilds/{guild_id} the way upstream's handleFile(`/home-headers/...`) does.
--   * dbo.guilds.theme -- Guild.theme JSONB ({preset_id, custom_user_theme_settings, enabled}),
--     read/written by GET/PATCH /api/guilds/{guild_id}/theme (routes/guilds/#guild_id/theme.ts).
--   * dbo.guild_insights_daily -- the per-day metric store behind GuildInsights.report
--     (src/database/insights/GuildInsights.ts + migration 1791448273615-GuildInsights.ts). The
--     existing dbo.guild_insights_rollup (0006) keeps only joins/leaves/messages/voice_minutes per
--     guild-day, which cannot answer joins-by-source, joins-by-invite-link, leavers-by-tenure,
--     visitors/communicators/voice users, membership or retention.
--
-- Everything is additive and guarded with IF NOT EXISTS / IF COL_LENGTH, matching 0016's style.
IF COL_LENGTH('dbo.guilds', 'home_header') IS NULL
    ALTER TABLE dbo.guilds ADD [home_header] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL;
GO

IF COL_LENGTH('dbo.guilds', 'theme') IS NULL
    ALTER TABLE dbo.guilds ADD [theme] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL
        CONSTRAINT [ck_guilds_theme] CHECK ([theme] IS NULL OR ISJSON([theme], VALUE) = 1);
GO

-- Channel.default_reaction_emoji (src/database/entities/Channel.ts), written by PATCH /api/channels/{id}
-- on forum/media channels (routes/channels/#channel_id/index.ts normalizeDefaultReaction).
IF COL_LENGTH('dbo.channels', 'default_reaction_emoji') IS NULL
    ALTER TABLE dbo.channels ADD [default_reaction_emoji] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL
        CONSTRAINT [ck_channels_default_reaction_emoji] CHECK ([default_reaction_emoji] IS NULL OR ISJSON([default_reaction_emoji], VALUE) = 1);
GO

IF OBJECT_ID(N'dbo.guild_insights_daily', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.guild_insights_daily (
        guild_id bigint NOT NULL,
        day date NOT NULL,
        metric varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [key] varchar(255) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_guild_insights_daily_key DEFAULT (''),
        value bigint NOT NULL CONSTRAINT df_guild_insights_daily_value DEFAULT (0),
        CONSTRAINT pk_guild_insights_daily PRIMARY KEY (guild_id, day, metric, [key]),
        CONSTRAINT fk_guild_insights_daily_guild FOREIGN KEY (guild_id) REFERENCES dbo.guilds(id) ON DELETE CASCADE
    );
    CREATE INDEX ix_guild_insights_daily_day ON dbo.guild_insights_daily(day);
END;
GO

-- Activity journal for the distinct-count metrics (visitors, communicators, voice users):
-- one row per (guild, day, channel, user) with a bit mask of what that user did that day.
-- VISITED = 1 (open/read a channel), VOICE = 2 (joined voice).
IF OBJECT_ID(N'dbo.guild_insights_activity', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.guild_insights_activity (
        guild_id bigint NOT NULL,
        day date NOT NULL,
        channel_id bigint NOT NULL,
        user_id bigint NOT NULL,
        kinds int NOT NULL CONSTRAINT df_guild_insights_activity_kinds DEFAULT (0),
        CONSTRAINT pk_guild_insights_activity PRIMARY KEY (guild_id, day, channel_id, user_id),
        CONSTRAINT fk_guild_insights_activity_guild FOREIGN KEY (guild_id) REFERENCES dbo.guilds(id) ON DELETE CASCADE
    );
    CREATE INDEX ix_guild_insights_activity_day ON dbo.guild_insights_activity(day);
END;
GO

-- Rollup ledger: one row per day whose metrics have been folded into guild_insights_daily.
IF OBJECT_ID(N'dbo.guild_insights_rollups', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.guild_insights_rollups (
        day date NOT NULL,
        rolled_up_at datetime2(6) NOT NULL CONSTRAINT df_guild_insights_rollups_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT pk_guild_insights_rollups PRIMARY KEY (day)
    );
END;
GO
