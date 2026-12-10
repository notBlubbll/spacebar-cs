-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Accepted application testers, used by the embedded-activity shelf and launch grants.
-- Upstream: discord-oss e9d908f3 src/database/entities/ApplicationTester.ts and
-- src/api/activities/index.ts (testerApplicationIds/canTestApplication). The native allowlist
-- routes are previews only, so this table has no HTTP writer yet; it is read by
-- Community/EmbeddedActivities.cs and seeded by tests or an operator.
-- Guarded so the file is idempotent on an already-migrated database.

IF OBJECT_ID(N'dbo.application_testers', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.application_testers (
        application_id bigint NOT NULL,
        user_id bigint NOT NULL,
        state int NOT NULL CONSTRAINT df_application_testers_state DEFAULT (2),
        created_at datetime2(6) NOT NULL CONSTRAINT df_application_testers_created_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT pk_application_testers PRIMARY KEY CLUSTERED (application_id, user_id),
        CONSTRAINT fk_application_testers_application_id FOREIGN KEY (application_id)
            REFERENCES dbo.applications (id) ON DELETE CASCADE,
        CONSTRAINT fk_application_testers_user_id FOREIGN KEY (user_id)
            REFERENCES dbo.users (id) ON DELETE CASCADE
    );
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_application_testers_user_id' AND object_id = OBJECT_ID(N'dbo.application_testers'))
    CREATE INDEX ix_application_testers_user_id ON dbo.application_testers (user_id);
GO
-- dbo.application_widget_data is the native storage of discord-oss ApplicationIdentity
-- (0020_accounts_apps_extra.sql cites src/database/entities/ApplicationIdentity.ts). Expose it
-- under the upstream entity name so widget code reads the identity source rather than the
-- storage table; the view stays updatable and keeps the existing widget-data writers working.
IF OBJECT_ID(N'dbo.application_identities', N'V') IS NULL
    EXEC(N'CREATE VIEW dbo.application_identities AS
        SELECT application_id, user_id, username, data, updated_at FROM dbo.application_widget_data');
GO
