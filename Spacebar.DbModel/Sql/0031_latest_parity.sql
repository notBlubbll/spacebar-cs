-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss post-5ca66ac3 schema:
--   channels.application_id (1798806573256-AppChannels)
--   users.age_restricted_until + user_violations.wallet_age_underage (1798806575913-AgeVerification)
IF COL_LENGTH(N'dbo.channels', N'application_id') IS NULL
BEGIN
    ALTER TABLE dbo.channels ADD application_id bigint NULL;
    ALTER TABLE dbo.channels ADD CONSTRAINT fk_channels_application
        FOREIGN KEY (application_id) REFERENCES dbo.applications(id) ON DELETE SET NULL;
END;

IF COL_LENGTH(N'dbo.users', N'age_restricted_until') IS NULL
    ALTER TABLE dbo.users ADD age_restricted_until datetime2(6) NULL;

IF COL_LENGTH(N'dbo.user_violations', N'wallet_age_underage') IS NULL
    ALTER TABLE dbo.user_violations ADD wallet_age_underage bit NOT NULL
        CONSTRAINT df_user_violations_wallet_age DEFAULT (0);
