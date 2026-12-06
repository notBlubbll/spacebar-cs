-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 auth-hardening / username-availability /
-- RemoteAuth parity slice (missed-routes.md "Auth hardening", "Username availability", and the
-- RemoteAuth gateway-listener row under "Gateway behavior gaps").
--
-- Most of this slice needs NO new storage at all: password/validate is stateless; conditional/
-- passwordless login reuses dbo.security_keys; desktop handoff and SMS MFA reuse the existing
-- dbo.users.data JSON blob + dbo.users.phone/mfa_enabled columns exactly like totp/webauthn already
-- do (see Accounts/AuthHardening.cs); the self-hosted @cap.js-equivalent PoW captcha and the
-- RemoteAuth gateway's fingerprint/login-ticket relay are both deliberately in-memory only (see
-- Accounts/RemoteAuth.cs's RemoteAuthHub and Accounts/AuthHardening.cs's LocalCapChallenges) since
-- every row there is single-instance and seconds-to-minutes lived.
--
-- GET /auth/instance-invite does NOT get its own table here: dbo.instance_invites already belongs
-- to the concurrently-developed admin-API slice (Database/0017_admin_users_config.sql,
-- Data/Entities/InstanceInvite.cs). Accounts/AuthHardening.cs reads that table directly via raw SQL
-- and tolerates it not existing yet (SqlException 208) instead of redefining it here.
--
-- Two tables remain genuinely new and owned by this migration:
--   dbo.passwordless_challenges - WebAuthn assertion state for a USERNAMELESS ("conditional
--     mediation") login ceremony, which by definition starts before any user is known, so it
--     cannot live on a dbo.users row like every other ticket in this codebase does.
--   dbo.account_appeals - one pending appeal message per disabled account (POST /auth/appeal),
--     a deliberately simplified stand-in for discord-oss's much larger automod suspension/appeal
--     workflow, which depends on fields and a moderation queue this port does not have.
IF OBJECT_ID(N'dbo.passwordless_challenges', N'U') IS NULL
CREATE TABLE dbo.[passwordless_challenges] (
    [ticket_hash] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [rp] nvarchar(255) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [origin] nvarchar(255) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [state] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [expires_at] datetime2(6) NOT NULL,
    CONSTRAINT [pk_passwordless_challenges] PRIMARY KEY ([ticket_hash]),
    CONSTRAINT [ck_passwordless_challenges_state_json] CHECK (ISJSON([state], VALUE) = 1)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_passwordless_challenges_expires' AND [object_id] = OBJECT_ID(N'dbo.passwordless_challenges'))
    CREATE INDEX [ix_passwordless_challenges_expires] ON dbo.passwordless_challenges([expires_at]);
GO

IF OBJECT_ID(N'dbo.account_appeals', N'U') IS NULL
CREATE TABLE dbo.[account_appeals] (
    [id] bigint NOT NULL,
    [user_id] bigint NOT NULL,
    [message] nvarchar(1000) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_account_appeals_created_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_account_appeals] PRIMARY KEY ([id]),
    CONSTRAINT [fk_account_appeals_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]) ON DELETE CASCADE
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'uq_account_appeals_user_id' AND [object_id] = OBJECT_ID(N'dbo.account_appeals'))
    CREATE UNIQUE INDEX [uq_account_appeals_user_id] ON dbo.account_appeals([user_id]);
GO
