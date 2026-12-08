-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 guild onboarding contract
-- (src/api/routes/guilds/#guild_id/{onboarding,onboarding-responses}.ts). Upstream stores the
-- GuildOnboarding prompt/option/channel/role graph and GuildOnboardingResponses as JSON blobs
-- directly on the TypeORM Guild/Member entities. dbo.guilds/dbo.members are owned by other
-- modules, so this port keeps the data in two sibling tables instead: one onboarding config row
-- per guild, one response row per (guild, member).
IF OBJECT_ID(N'dbo.guild_onboarding', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.guild_onboarding (
        guild_id bigint NOT NULL CONSTRAINT pk_guild_onboarding PRIMARY KEY,
        prompts nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_guild_onboarding_prompts DEFAULT (N'[]'),
        default_channel_ids nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_guild_onboarding_default_channel_ids DEFAULT (N'[]'),
        enabled bit NOT NULL CONSTRAINT df_guild_onboarding_enabled DEFAULT (0),
        mode int NOT NULL CONSTRAINT df_guild_onboarding_mode DEFAULT (0),
        updated_at datetime2(6) NOT NULL CONSTRAINT df_guild_onboarding_updated_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT fk_guild_onboarding_guild FOREIGN KEY (guild_id) REFERENCES dbo.guilds(id) ON DELETE CASCADE,
        CONSTRAINT ck_guild_onboarding_prompts_json CHECK (ISJSON(prompts, ARRAY) = 1),
        CONSTRAINT ck_guild_onboarding_default_channel_ids_json CHECK (ISJSON(default_channel_ids, ARRAY) = 1),
        CONSTRAINT ck_guild_onboarding_mode CHECK (mode IN (0, 1))
    );
END;
GO

IF OBJECT_ID(N'dbo.guild_onboarding_responses', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.guild_onboarding_responses (
        guild_id bigint NOT NULL,
        user_id bigint NOT NULL,
        responses nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_guild_onboarding_responses_responses DEFAULT (N'[]'),
        prompts_seen nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_guild_onboarding_responses_prompts_seen DEFAULT (N'{}'),
        responses_seen nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_guild_onboarding_responses_responses_seen DEFAULT (N'{}'),
        updated_at datetime2(6) NOT NULL CONSTRAINT df_guild_onboarding_responses_updated_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT pk_guild_onboarding_responses PRIMARY KEY (guild_id, user_id),
        -- Two independent roots (guilds, users), not a second cascade path to the same
        -- descendant: see 0008's/0012's comments on the identical hazard they avoid elsewhere.
        CONSTRAINT fk_guild_onboarding_responses_guild FOREIGN KEY (guild_id) REFERENCES dbo.guilds(id) ON DELETE CASCADE,
        CONSTRAINT fk_guild_onboarding_responses_user FOREIGN KEY (user_id) REFERENCES dbo.users(id) ON DELETE CASCADE,
        CONSTRAINT ck_guild_onboarding_responses_responses_json CHECK (ISJSON(responses, ARRAY) = 1),
        CONSTRAINT ck_guild_onboarding_responses_prompts_seen_json CHECK (ISJSON(prompts_seen, VALUE) = 1),
        CONSTRAINT ck_guild_onboarding_responses_responses_seen_json CHECK (ISJSON(responses_seen, VALUE) = 1)
    );
    CREATE INDEX ix_guild_onboarding_responses_user ON dbo.guild_onboarding_responses(user_id);
END;
GO

-- Surgical addition (documented in .opencode-findings/onboarding-implementation.md): storage for
-- PATCH /guilds/:id/member-verification (GET already existed, hardcoded to 404 when unset; this
-- column lets GET return a real stored form once PATCH has configured one).
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.guilds') AND name = N'member_verification')
BEGIN
    ALTER TABLE dbo.guilds ADD member_verification nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL
        CONSTRAINT ck_guilds_member_verification CHECK (ISJSON(member_verification, VALUE) = 1);
END;
GO
