-- Local stores for the achievements directory, the library install flags and user game servers.
-- None of these are provider-backed: rows are created by the instance's own routes.

IF OBJECT_ID('dbo.achievements') IS NULL
CREATE TABLE dbo.achievements (
    id nvarchar(850) NOT NULL CONSTRAINT pk_achievements PRIMARY KEY,
    application_id bigint NULL,
    name nvarchar(256) NOT NULL,
    description nvarchar(max) NOT NULL,
    icon nvarchar(850) NULL,
    points int NOT NULL CONSTRAINT df_achievements_points DEFAULT (0),
    hidden bit NOT NULL CONSTRAINT df_achievements_hidden DEFAULT (0),
    created_at datetime2(6) NOT NULL CONSTRAINT df_achievements_created DEFAULT (SYSUTCDATETIME())
);
GO

IF OBJECT_ID('dbo.user_achievements') IS NULL
CREATE TABLE dbo.user_achievements (
    id nvarchar(850) NOT NULL CONSTRAINT pk_user_achievements PRIMARY KEY,
    user_id bigint NOT NULL,
    achievement_id nvarchar(850) NOT NULL,
    completed_at datetime2(6) NULL,
    claimed_at datetime2(6) NULL,
    acked_at datetime2(6) NULL,
    created_at datetime2(6) NOT NULL CONSTRAINT df_user_achievements_created DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT fk_user_achievements_user FOREIGN KEY (user_id) REFERENCES dbo.users (id) ON DELETE CASCADE,
    CONSTRAINT fk_user_achievements_achievement FOREIGN KEY (achievement_id) REFERENCES dbo.achievements (id) ON DELETE CASCADE
);
GO

IF OBJECT_ID('dbo.user_library') IS NULL
CREATE TABLE dbo.user_library (
    user_id bigint NOT NULL,
    application_id bigint NOT NULL,
    branch_id nvarchar(850) NOT NULL,
    flags int NOT NULL CONSTRAINT df_user_library_flags DEFAULT (0),
    installed bit NOT NULL CONSTRAINT df_user_library_installed DEFAULT (0),
    updated_at datetime2(6) NOT NULL CONSTRAINT df_user_library_updated DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_user_library PRIMARY KEY (user_id, application_id, branch_id),
    CONSTRAINT fk_user_library_user FOREIGN KEY (user_id) REFERENCES dbo.users (id) ON DELETE CASCADE
);
GO

IF OBJECT_ID('dbo.game_servers') IS NULL
CREATE TABLE dbo.game_servers (
    id nvarchar(850) NOT NULL CONSTRAINT pk_game_servers PRIMARY KEY,
    user_id bigint NOT NULL,
    application_id bigint NULL,
    name nvarchar(256) NOT NULL,
    region nvarchar(64) NULL,
    status nvarchar(32) NOT NULL CONSTRAINT df_game_servers_status DEFAULT (N'offline'),
    last_woken_at datetime2(6) NULL,
    created_at datetime2(6) NOT NULL CONSTRAINT df_game_servers_created DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT fk_game_servers_user FOREIGN KEY (user_id) REFERENCES dbo.users (id) ON DELETE CASCADE
);
GO
