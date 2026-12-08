-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Spacebar (fb69198aa297df1a01f4a6a50ff2d10e62523b85). See Database/README.md.

-- The five PostgreSQL sequences start at 1. Snowflake IDs are supplied by callers.
CREATE SEQUENCE dbo.[categories_id_seq] AS smallint START WITH 1 INCREMENT BY 1 MINVALUE 1 NO CYCLE NO CACHE;
CREATE SEQUENCE dbo.[members_index_seq] AS int START WITH 1 INCREMENT BY 1 MINVALUE 1 NO CYCLE NO CACHE;
CREATE SEQUENCE dbo.[migrations_id_seq] AS int START WITH 1 INCREMENT BY 1 MINVALUE 1 NO CYCLE NO CACHE;
CREATE SEQUENCE dbo.[thread_members_index_seq] AS int START WITH 1 INCREMENT BY 1 MINVALUE 1 NO CYCLE NO CACHE;
CREATE SEQUENCE dbo.[user_settings_index_seq] AS int START WITH 1 INCREMENT BY 1 MINVALUE 1 NO CYCLE NO CACHE;
GO

CREATE TABLE dbo.[application_commands] (
    [id] bigint NOT NULL,
    [type] int NOT NULL CONSTRAINT [df_application_commands_type] DEFAULT (1),
    [application_id] bigint NOT NULL,
    [guild_id] bigint NULL,
    [name] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [name_localizations] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_application_commands_name_localizations] CHECK (ISJSON([name_localizations], VALUE) = 1),
    [description] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [description_localizations] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_application_commands_description_localizations] CHECK (ISJSON([description_localizations], VALUE) = 1),
    [options] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_application_commands_options] DEFAULT (N'[]') CONSTRAINT [ck_application_commands_options] CHECK (ISJSON([options], VALUE) = 1),
    [default_member_permissions] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [dm_permission] bit NOT NULL CONSTRAINT [df_application_commands_dm_permission] DEFAULT (1),
    [permissions] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_application_commands_permissions] CHECK (ISJSON([permissions], VALUE) = 1),
    [nsfw] bit NOT NULL CONSTRAINT [df_application_commands_nsfw] DEFAULT (0),
    [integration_types] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_application_commands_integration_types] CHECK (ISJSON([integration_types], VALUE) = 1),
    [global_popularity_rank] int NOT NULL CONSTRAINT [df_application_commands_global_popularity_rank] DEFAULT (0),
    [contexts] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_application_commands_contexts] CHECK (ISJSON([contexts], VALUE) = 1),
    [version] bigint NOT NULL CONSTRAINT [df_application_commands_version] DEFAULT (0),
    [handler] int NOT NULL CONSTRAINT [df_application_commands_handler] DEFAULT (0),
    CONSTRAINT [pk_application_commands] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[applications] (
    [id] bigint NOT NULL,
    [name] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [icon] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [description] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [summary] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [type] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_applications_type] CHECK (ISJSON([type], VALUE) = 1),
    [hook] bit NOT NULL,
    [bot_public] bit NOT NULL,
    [bot_require_code_grant] bit NOT NULL,
    [verify_key] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [flags] int NOT NULL,
    [redirect_uris] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_applications_redirect_uris] CHECK (ISJSON([redirect_uris], ARRAY) = 1),
    [rpc_application_state] int NULL,
    [store_application_state] int NULL,
    [verification_state] int NULL,
    [interactions_endpoint_url] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [integration_public] bit NULL,
    [integration_require_code_grant] bit NULL,
    [discoverability_state] int NULL,
    [discovery_eligibility_flags] int NULL,
    [tags] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_applications_tags] CHECK (ISJSON([tags], ARRAY) = 1),
    [cover_image] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [install_params] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_applications_install_params] CHECK (ISJSON([install_params], VALUE) = 1),
    [terms_of_service_url] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [privacy_policy_url] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [owner_id] bigint NOT NULL,
    [bot_user_id] bigint NULL,
    [team_id] bigint NULL,
    [guild_id] bigint NULL,
    [custom_install_url] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    CONSTRAINT [pk_applications] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[attachments] (
    [id] bigint NOT NULL,
    [filename] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [size] int NOT NULL,
    [height] int NULL,
    [width] int NULL,
    [content_type] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [message_id] bigint NULL,
    [channel_id] bigint NULL,
    [description] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [flags] smallint NULL,
    [content_scan_version] smallint NULL,
    [placeholder_version] smallint NULL,
    [placeholder] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [duration_secs] float(53) NULL,
    [waveform] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [title] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [clip_created_at] datetime2(6) NULL,
    CONSTRAINT [pk_attachments] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[audit_logs] (
    [id] bigint NOT NULL,
    [user_id] bigint NULL,
    [action_type] int NOT NULL,
    [options] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_audit_logs_options] CHECK (ISJSON([options], VALUE) = 1),
    [changes] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_audit_logs_changes] CHECK (ISJSON([changes], VALUE) = 1),
    [reason] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [target_id] bigint NULL,
    [guild_id] nvarchar(850) COLLATE Latin1_General_100_BIN2 NULL,
    CONSTRAINT [pk_audit_logs] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[automod_rules] (
    [id] bigint NOT NULL,
    [enabled] bit NOT NULL,
    [event_type] int NOT NULL,
    [exempt_channels] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_automod_rules_exempt_channels] CHECK (ISJSON([exempt_channels], ARRAY) = 1),
    [exempt_roles] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_automod_rules_exempt_roles] CHECK (ISJSON([exempt_roles], ARRAY) = 1),
    [guild_id] bigint NOT NULL,
    [name] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [position] int NOT NULL,
    [trigger_type] int NOT NULL,
    [trigger_metadata] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_automod_rules_trigger_metadata] CHECK (ISJSON([trigger_metadata], VALUE) = 1),
    [actions] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_automod_rules_actions] CHECK (ISJSON([actions], VALUE) = 1),
    [creator_id] bigint NULL,
    CONSTRAINT [pk_automod_rules] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[avatar_decorations] (
    [id] bigint NOT NULL,
    [asset] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [approved] bit NOT NULL CONSTRAINT [df_avatar_decorations_approved] DEFAULT (0),
    [uploader_id] bigint NULL,
    [public] bit NOT NULL CONSTRAINT [df_avatar_decorations_public] DEFAULT (0),
    [allowed_user_ids] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_avatar_decorations_allowed_user_ids] CHECK (ISJSON([allowed_user_ids], ARRAY) = 1),
    [allowed_guild_ids] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_avatar_decorations_allowed_guild_ids] CHECK (ISJSON([allowed_guild_ids], ARRAY) = 1),
    [allowed_role_ids] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_avatar_decorations_allowed_role_ids] CHECK (ISJSON([allowed_role_ids], ARRAY) = 1),
    CONSTRAINT [pk_avatar_decorations] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[backup_codes] (
    [id] bigint NOT NULL,
    [code] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [consumed] bit NOT NULL,
    [expired] bit NOT NULL,
    [user_id] bigint NULL,
    CONSTRAINT [pk_backup_codes] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[badges] (
    [id] nvarchar(850) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [description] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [icon] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [link] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    CONSTRAINT [pk_badges] PRIMARY KEY NONCLUSTERED ([id])
);

CREATE TABLE dbo.[bans] (
    [id] bigint NOT NULL,
    [user_id] bigint NULL,
    [guild_id] bigint NULL,
    [executor_id] bigint NULL,
    [ip] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [reason] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    CONSTRAINT [pk_bans] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[categories] (
    [id] smallint NOT NULL CONSTRAINT [df_categories_id] DEFAULT (NEXT VALUE FOR dbo.[categories_id_seq]),
    [name] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [localizations] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_categories_localizations] CHECK (ISJSON([localizations], VALUE) = 1),
    [is_primary] bit NULL,
    [icon] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    CONSTRAINT [pk_categories] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[channels] (
    [id] bigint NOT NULL,
    [created_at] datetime2(6) NOT NULL,
    [name] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [icon] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [type] int NOT NULL,
    [last_message_id] bigint NULL,
    [guild_id] bigint NULL,
    [parent_id] bigint NULL,
    [owner_id] bigint NULL,
    [default_auto_archive_duration] int NULL,
    [permission_overwrites] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_channels_permission_overwrites] CHECK (ISJSON([permission_overwrites], VALUE) = 1),
    [video_quality_mode] int NULL,
    [bitrate] int NULL,
    [user_limit] int NULL,
    [nsfw] bit NOT NULL,
    [rate_limit_per_user] int NULL,
    [topic] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [retention_policy_id] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [flags] int NOT NULL,
    [default_thread_rate_limit_per_user] int NULL,
    [thread_metadata] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_channels_thread_metadata] CHECK (ISJSON([thread_metadata], VALUE) = 1),
    [member_count] int NULL,
    [message_count] int NULL,
    [total_message_sent] int NULL,
    [applied_tags] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_channels_applied_tags] CHECK (ISJSON([applied_tags], ARRAY) = 1),
    [last_pin_timestamp] datetime2(6) NULL,
    [status] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    CONSTRAINT [pk_channels] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[client_release] (
    [id] bigint NOT NULL,
    [name] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [pub_date] datetime2(6) NOT NULL,
    [url] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [platform] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [enabled] bit NOT NULL,
    [notes] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    CONSTRAINT [pk_client_release] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[cloud_attachments] (
    [id] bigint NOT NULL,
    [user_id] bigint NULL,
    [channel_id] bigint NULL,
    [upload_filename] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [user_attachment_id] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [user_filename] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [user_file_size] int NULL,
    [user_original_content_type] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [user_is_clip] bit NULL,
    [size] int NULL,
    [height] int NULL,
    [width] int NULL,
    [content_type] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    CONSTRAINT [pk_cloud_attachments] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[config] (
    [key] nvarchar(850) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [value] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_config_value] CHECK (ISJSON([value], VALUE) = 1),
    CONSTRAINT [pk_config] PRIMARY KEY NONCLUSTERED ([key])
);

CREATE TABLE dbo.[connected_accounts] (
    [id] bigint NOT NULL,
    [external_id] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [user_id] bigint NULL,
    [friend_sync] bit NOT NULL,
    [name] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [revoked] bit NOT NULL,
    [show_activity] int NOT NULL,
    [type] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [verified] bit NOT NULL,
    [visibility] int NOT NULL,
    [integrations] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_connected_accounts_integrations] CHECK (ISJSON([integrations], ARRAY) = 1),
    [metadata] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_connected_accounts_metadata] CHECK (ISJSON([metadata], VALUE) = 1),
    [metadata_visibility] int NOT NULL,
    [two_way_link] bit NOT NULL,
    [token_data] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_connected_accounts_token_data] CHECK (ISJSON([token_data], VALUE) = 1),
    CONSTRAINT [pk_connected_accounts] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[connection_config] (
    [key] nvarchar(850) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [value] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_connection_config_value] CHECK (ISJSON([value], VALUE) = 1),
    CONSTRAINT [pk_connection_config] PRIMARY KEY NONCLUSTERED ([key])
);

CREATE TABLE dbo.[embed_cache] (
    [id] bigint NOT NULL,
    [url] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [embed] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_embed_cache_embed] CHECK (ISJSON([embed], VALUE) = 1),
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_embed_cache_created_at] DEFAULT (SYSUTCDATETIME()),
    [embeds] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_embed_cache_embeds] CHECK (ISJSON([embeds], VALUE) = 1),
    CONSTRAINT [pk_embed_cache] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[emojis] (
    [id] bigint NOT NULL,
    [animated] bit NOT NULL,
    [available] bit NOT NULL,
    [guild_id] bigint NULL,
    [user_id] bigint NULL,
    [managed] bit NOT NULL,
    [name] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [require_colons] bit NOT NULL,
    [roles] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_emojis_roles] CHECK (ISJSON([roles], ARRAY) = 1),
    [groups] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_emojis_groups] CHECK (ISJSON([groups], ARRAY) = 1),
    [application_id] bigint NULL,
    CONSTRAINT [pk_emojis] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[guilds] (
    [id] bigint NOT NULL,
    [afk_channel_id] bigint NULL,
    [afk_timeout] int NULL,
    [banner] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [default_message_notifications] int NULL,
    [description] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [discovery_splash] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [explicit_content_filter] int NULL,
    [features] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_guilds_features] CHECK (ISJSON([features], ARRAY) = 1),
    [primary_category_id] smallint NULL,
    [icon] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [large] bit NOT NULL,
    [max_members] int NULL,
    [max_presences] int NULL,
    [max_video_channel_users] int NULL,
    [member_count] int NULL,
    [presence_count] int NULL,
    [template_id] bigint NULL,
    [mfa_level] int NULL,
    [name] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [owner_id] bigint NULL,
    [preferred_locale] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [premium_subscription_count] int NULL,
    [premium_tier] int NOT NULL,
    [public_updates_channel_id] bigint NULL,
    [rules_channel_id] bigint NULL,
    [region] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [splash] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [system_channel_id] bigint NULL,
    [system_channel_flags] int NULL,
    [unavailable] bit NOT NULL,
    [verification_level] int NULL,
    [welcome_screen] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_guilds_welcome_screen] CHECK (ISJSON([welcome_screen], VALUE) = 1),
    [widget_channel_id] bigint NULL,
    [widget_enabled] bit NOT NULL,
    [nsfw_level] int NULL,
    [nsfw] bit NOT NULL,
    [parent] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [premium_progress_bar_enabled] bit NULL,
    [channel_ordering] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_guilds_channel_ordering] CHECK (ISJSON([channel_ordering], ARRAY) = 1),
    [discovery_weight] int NOT NULL CONSTRAINT [df_guilds_discovery_weight] DEFAULT (0),
    [discovery_excluded] bit NOT NULL CONSTRAINT [df_guilds_discovery_excluded] DEFAULT (0),
    CONSTRAINT [pk_guilds] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[instance_bans] (
    [id] bigint NOT NULL,
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_instance_bans_created_at] DEFAULT (SYSUTCDATETIME()),
    [reason] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [user_id] bigint NULL,
    [fingerprint] nvarchar(850) COLLATE Latin1_General_100_BIN2 NULL,
    [ip_address] nvarchar(850) COLLATE Latin1_General_100_BIN2 NULL,
    [is_from_other_instance_ban] bit NOT NULL CONSTRAINT [df_instance_bans_is_from_other_instance_ban] DEFAULT (0),
    [origin_instance_ban_id] bigint NULL,
    [is_allowlisted] bit NOT NULL CONSTRAINT [df_instance_bans_is_allowlisted] DEFAULT (0),
    CONSTRAINT [pk_instance_bans] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[invites] (
    [code] nvarchar(850) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [temporary] bit NOT NULL,
    [uses] int NOT NULL,
    [max_uses] int NOT NULL,
    [max_age] int NOT NULL,
    [created_at] datetime2(6) NOT NULL,
    [expires_at] datetime2(6) NULL,
    [guild_id] bigint NULL,
    [channel_id] bigint NULL,
    [inviter_id] bigint NULL,
    [target_user_id] bigint NULL,
    [target_user_type] int NULL,
    [vanity_url] bit NULL,
    [flags] int NOT NULL,
    CONSTRAINT [pk_invites] PRIMARY KEY NONCLUSTERED ([code])
);

CREATE TABLE dbo.[member_roles] (
    [index] int NOT NULL,
    [role_id] bigint NOT NULL,
    CONSTRAINT [pk_member_roles] PRIMARY KEY ([index], [role_id])
);

CREATE TABLE dbo.[members] (
    [index] int NOT NULL CONSTRAINT [df_members_index] DEFAULT (NEXT VALUE FOR dbo.[members_index_seq]),
    [id] bigint NOT NULL,
    [guild_id] bigint NOT NULL,
    [nick] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [joined_at] datetime2(6) NOT NULL,
    [premium_since] bigint NULL,
    [deaf] bit NOT NULL,
    [mute] bit NOT NULL,
    [pending] bit NOT NULL,
    [settings] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_members_settings] CHECK (ISJSON([settings], VALUE) = 1),
    [last_message_id] bigint NULL,
    [joined_by] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [avatar] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [banner] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [bio] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [theme_colors] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_members_theme_colors] CHECK (ISJSON([theme_colors], ARRAY) = 1),
    [pronouns] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [communication_disabled_until] datetime2(6) NULL,
    [avatar_decoration_data] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_members_avatar_decoration_data] CHECK (ISJSON([avatar_decoration_data], VALUE) = 1),
    [display_name_styles] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_members_display_name_styles] CHECK (ISJSON([display_name_styles], VALUE) = 1),
    [collectibles] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_members_collectibles] CHECK (ISJSON([collectibles], VALUE) = 1),
    [flags] int NOT NULL CONSTRAINT [df_members_flags] DEFAULT (0),
    CONSTRAINT [pk_members] PRIMARY KEY ([index])
);

CREATE TABLE dbo.[message_channel_mentions] (
    [message_id] bigint NOT NULL,
    [channel_id] bigint NOT NULL,
    CONSTRAINT [pk_message_channel_mentions] PRIMARY KEY ([message_id], [channel_id])
);

CREATE TABLE dbo.[message_role_mentions] (
    [message_id] bigint NOT NULL,
    [role_id] bigint NOT NULL,
    CONSTRAINT [pk_message_role_mentions] PRIMARY KEY ([message_id], [role_id])
);

CREATE TABLE dbo.[message_stickers] (
    [message_id] bigint NOT NULL,
    [sticker_id] bigint NOT NULL,
    CONSTRAINT [pk_message_stickers] PRIMARY KEY ([message_id], [sticker_id])
);

CREATE TABLE dbo.[message_user_mentions] (
    [message_id] bigint NOT NULL,
    [user_id] bigint NOT NULL,
    CONSTRAINT [pk_message_user_mentions] PRIMARY KEY ([message_id], [user_id])
);

CREATE TABLE dbo.[messages] (
    [id] bigint NOT NULL,
    [channel_id] bigint NULL,
    [guild_id] bigint NULL,
    [author_id] bigint NULL,
    [member_id] bigint NULL,
    [webhook_id] bigint NULL,
    [application_id] bigint NULL,
    [content] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [timestamp] datetime2(6) NOT NULL CONSTRAINT [df_messages_timestamp] DEFAULT (SYSUTCDATETIME()),
    [edited_timestamp] datetime2(6) NULL,
    [tts] bit NULL,
    [mention_everyone] bit NULL,
    [embeds] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_messages_embeds] CHECK (ISJSON([embeds], VALUE) = 1),
    [reactions] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_messages_reactions] CHECK (ISJSON([reactions], VALUE) = 1),
    [nonce] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [type] int NOT NULL,
    [activity] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_messages_activity] CHECK (ISJSON([activity], VALUE) = 1),
    [message_reference] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_messages_message_reference] CHECK (ISJSON([message_reference], VALUE) = 1),
    [interaction] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_messages_interaction] CHECK (ISJSON([interaction], VALUE) = 1),
    [components] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_messages_components] CHECK (ISJSON([components], VALUE) = 1),
    [message_reference_id] bigint NULL,
    [flags] int NOT NULL CONSTRAINT [df_messages_flags] DEFAULT (0),
    [poll] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_messages_poll] CHECK (ISJSON([poll], VALUE) = 1),
    [username] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [avatar] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [pinned_at] datetime2(6) NULL,
    [interaction_metadata] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_messages_interaction_metadata] CHECK (ISJSON([interaction_metadata], VALUE) = 1),
    [message_snapshots] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_messages_message_snapshots] DEFAULT (N'[]') CONSTRAINT [ck_messages_message_snapshots] CHECK (ISJSON([message_snapshots], VALUE) = 1),
    [thread_id] bigint NULL,
    CONSTRAINT [pk_messages] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[migrations] (
    [id] int NOT NULL CONSTRAINT [df_migrations_id] DEFAULT (NEXT VALUE FOR dbo.[migrations_id_seq]),
    [timestamp] bigint NOT NULL,
    [name] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    CONSTRAINT [pk_migrations] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[notes] (
    [id] bigint NOT NULL,
    [content] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [owner_id] bigint NULL,
    [target_id] bigint NULL,
    CONSTRAINT [pk_notes] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[rate_limits] (
    [id] bigint NOT NULL,
    [executor_id] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [hits] int NOT NULL,
    [blocked] bit NOT NULL,
    [expires_at] datetime2(6) NOT NULL,
    CONSTRAINT [pk_rate_limits] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[read_states] (
    [id] bigint NOT NULL,
    [channel_id] bigint NOT NULL,
    [user_id] bigint NOT NULL,
    [last_message_id] bigint NULL,
    [notifications_cursor] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [last_pin_timestamp] datetime2(6) NULL,
    [mention_count] int NOT NULL CONSTRAINT [df_read_states_mention_count] DEFAULT (0),
    [last_acked_id] bigint NULL,
    [badge_count] int NOT NULL CONSTRAINT [df_read_states_badge_count] DEFAULT (0),
    [read_state_type] int NOT NULL CONSTRAINT [df_read_states_read_state_type] DEFAULT (0),
    [flags] int NOT NULL CONSTRAINT [df_read_states_flags] DEFAULT (0),
    CONSTRAINT [pk_read_states] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[recipients] (
    [id] bigint NOT NULL,
    [channel_id] bigint NOT NULL,
    [user_id] bigint NOT NULL,
    [closed] bit NOT NULL CONSTRAINT [df_recipients_closed] DEFAULT (0),
    CONSTRAINT [pk_recipients] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[relationships] (
    [id] bigint NOT NULL,
    [from_id] bigint NOT NULL,
    [to_id] bigint NOT NULL,
    [nickname] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [type] int NOT NULL,
    [user_ignored] bit NOT NULL CONSTRAINT [df_relationships_user_ignored] DEFAULT (0),
    [note] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [stranger_request] bit NULL,
    [is_spam_request] bit NULL,
    [since] datetime2(6) NULL,
    CONSTRAINT [pk_relationships] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[report_menus] (
    [id] bigint NOT NULL,
    [type] int NOT NULL,
    [variant] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [is_current] bit NOT NULL,
    [inherits] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [content] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_report_menus_content] CHECK (ISJSON([content], VALUE) = 1),
    CONSTRAINT [pk_report_menus] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[roles] (
    [id] bigint NOT NULL,
    [guild_id] bigint NOT NULL,
    [color] int NOT NULL,
    [hoist] bit NOT NULL,
    [managed] bit NOT NULL CONSTRAINT [df_roles_managed] DEFAULT (0),
    [mentionable] bit NOT NULL,
    [name] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [permissions] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [position] int NOT NULL,
    [icon] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [unicode_emoji] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [tags] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_roles_tags] CHECK (ISJSON([tags], VALUE) = 1),
    [flags] int NOT NULL CONSTRAINT [df_roles_flags] DEFAULT (0),
    [colors] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_roles_colors] CHECK (ISJSON([colors], VALUE) = 1),
    CONSTRAINT [pk_roles] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[security_keys] (
    [id] bigint NOT NULL,
    [user_id] bigint NULL,
    [key_id] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [public_key] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [counter] int NOT NULL,
    [name] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    CONSTRAINT [pk_security_keys] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[security_settings] (
    [id] bigint NOT NULL,
    [guild_id] bigint NULL,
    [channel_id] bigint NULL,
    [encryption_permission_mask] int NOT NULL,
    [current_algorithm] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [used_since_message] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [allowed_algorithms] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_security_settings_allowed_algorithms] CHECK (ISJSON([allowed_algorithms], ARRAY) = 1),
    CONSTRAINT [pk_security_settings] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[sessions] (
    [user_id] bigint NOT NULL,
    [session_id] nvarchar(850) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [activities] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_sessions_activities] DEFAULT (N'[]') CONSTRAINT [ck_sessions_activities] CHECK (ISJSON([activities], VALUE) = 1),
    [client_info] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_sessions_client_info] CHECK (ISJSON([client_info], VALUE) = 1),
    [status] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [client_status] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_sessions_client_status] CHECK (ISJSON([client_status], VALUE) = 1),
    [is_admin_session] bit NOT NULL CONSTRAINT [df_sessions_is_admin_session] DEFAULT (0),
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_sessions_created_at] DEFAULT (SYSUTCDATETIME()),
    [last_seen] datetime2(6) NULL,
    [last_seen_ip] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [last_seen_location] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [last_seen_location_info] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_sessions_last_seen_location_info] CHECK (ISJSON([last_seen_location_info], VALUE) = 1),
    [session_nickname] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    CONSTRAINT [pk_sessions] PRIMARY KEY NONCLUSTERED ([session_id])
);

CREATE TABLE dbo.[sticker_packs] (
    [id] bigint NOT NULL,
    [name] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [description] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [banner_asset_id] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [cover_sticker_id] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [cover_sticker_fk_id] bigint NULL,
    CONSTRAINT [pk_sticker_packs] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[stickers] (
    [id] bigint NOT NULL,
    [name] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [description] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [available] bit NULL,
    [tags] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [pack_id] bigint NULL,
    [guild_id] bigint NULL,
    [user_id] bigint NULL,
    [type] int NOT NULL,
    [format_type] int NOT NULL,
    CONSTRAINT [pk_stickers] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[stream_sessions] (
    [id] bigint NOT NULL,
    [stream_id] bigint NOT NULL,
    [user_id] bigint NOT NULL,
    [token] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [session_id] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [used] bit NOT NULL CONSTRAINT [df_stream_sessions_used] DEFAULT (0),
    CONSTRAINT [pk_stream_sessions] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[streams] (
    [id] bigint NOT NULL,
    [owner_id] bigint NOT NULL,
    [channel_id] bigint NOT NULL,
    [endpoint] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    CONSTRAINT [pk_streams] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[tags] (
    [id] bigint NOT NULL,
    [channel_id] bigint NOT NULL,
    [name] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [moderated] bit NOT NULL,
    [emoji_id] bigint NULL,
    [emoji_name] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    CONSTRAINT [pk_tags] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[team_members] (
    [id] bigint NOT NULL,
    [membership_state] int NOT NULL,
    [permissions] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_team_members_permissions] CHECK (ISJSON([permissions], ARRAY) = 1),
    [team_id] bigint NULL,
    [user_id] bigint NULL,
    [role] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    CONSTRAINT [pk_team_members] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[teams] (
    [id] bigint NOT NULL,
    [icon] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [name] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [owner_user_id] bigint NULL,
    CONSTRAINT [pk_teams] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[templates] (
    [id] bigint NOT NULL,
    [code] nvarchar(850) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [name] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [description] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [usage_count] int NULL,
    [creator_id] bigint NULL,
    [created_at] datetime2(6) NOT NULL,
    [updated_at] datetime2(6) NOT NULL,
    [source_guild_id] bigint NULL,
    [serialized_source_guild] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_templates_serialized_source_guild] CHECK (ISJSON([serialized_source_guild], VALUE) = 1),
    CONSTRAINT [pk_templates] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[thread_members] (
    [index] int NOT NULL CONSTRAINT [df_thread_members_index] DEFAULT (NEXT VALUE FOR dbo.[thread_members_index_seq]),
    [id] bigint NOT NULL,
    [member_idx] int NOT NULL,
    [join_timestamp] datetime2(6) NOT NULL,
    [muted] bit NOT NULL,
    [mute_config] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_thread_members_mute_config] CHECK (ISJSON([mute_config], VALUE) = 1),
    [flags] int NOT NULL,
    CONSTRAINT [pk_thread_members] PRIMARY KEY ([index])
);

CREATE TABLE dbo.[user_settings] (
    [index] int NOT NULL CONSTRAINT [df_user_settings_index] DEFAULT (NEXT VALUE FOR dbo.[user_settings_index_seq]),
    [afk_timeout] int NULL,
    [allow_accessibility_detection] bit NULL,
    [animate_emoji] bit NULL,
    [animate_stickers] int NULL,
    [contact_sync_enabled] bit NULL,
    [convert_emoticons] bit NULL,
    [custom_status] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_user_settings_custom_status] CHECK (ISJSON([custom_status], VALUE) = 1),
    [default_guilds_restricted] bit NULL,
    [detect_platform_accounts] bit NULL,
    [developer_mode] bit NULL,
    [disable_games_tab] bit NULL,
    [enable_tts_command] bit NULL,
    [explicit_content_filter] int NULL,
    [friend_source_flags] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_user_settings_friend_source_flags] CHECK (ISJSON([friend_source_flags], VALUE) = 1),
    [gateway_connected] bit NULL,
    [gif_auto_play] bit NULL,
    [guild_folders] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_user_settings_guild_folders] CHECK (ISJSON([guild_folders], VALUE) = 1),
    [guild_positions] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_user_settings_guild_positions] CHECK (ISJSON([guild_positions], VALUE) = 1),
    [inline_attachment_media] bit NULL,
    [inline_embed_media] bit NULL,
    [locale] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [message_display_compact] bit NULL,
    [native_phone_integration_enabled] bit NULL,
    [render_embeds] bit NULL,
    [render_reactions] bit NULL,
    [restricted_guilds] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_user_settings_restricted_guilds] CHECK (ISJSON([restricted_guilds], VALUE) = 1),
    [show_current_game] bit NULL,
    [status] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [stream_notifications_enabled] bit NULL,
    [theme] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [timezone_offset] int NULL,
    [friend_discovery_flags] int NULL,
    [view_nsfw_guilds] bit NULL,
    CONSTRAINT [pk_user_settings] PRIMARY KEY ([index])
);

CREATE TABLE dbo.[user_settings_protos] (
    [user_id] bigint NOT NULL,
    [user_settings] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_user_settings_protos_user_settings] CHECK (ISJSON([user_settings], VALUE) = 1),
    [frecency_settings] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_user_settings_protos_frecency_settings] CHECK (ISJSON([frecency_settings], VALUE) = 1),
    CONSTRAINT [pk_user_settings_protos] PRIMARY KEY ([user_id])
);

CREATE TABLE dbo.[users] (
    [id] bigint NOT NULL,
    [username] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [discriminator] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [avatar] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [accent_color] int NULL,
    [banner] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [theme_colors] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_users_theme_colors] CHECK (ISJSON([theme_colors], ARRAY) = 1),
    [pronouns] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [phone] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [desktop] bit NOT NULL,
    [mobile] bit NOT NULL,
    [premium] bit NOT NULL,
    [premium_type] int NOT NULL,
    [bot] bit NOT NULL,
    [bio] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [system] bit NOT NULL,
    [nsfw_allowed] bit NOT NULL,
    [mfa_enabled] bit NOT NULL,
    [totp_secret] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [totp_last_ticket] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [created_at] datetime2(6) NOT NULL,
    [premium_since] datetime2(6) NULL,
    [verified] bit NOT NULL,
    [disabled] bit NOT NULL,
    [deleted] bit NOT NULL,
    [email] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [flags] bigint NOT NULL,
    [public_flags] bigint NOT NULL,
    [purchased_flags] bigint NOT NULL,
    [premium_usage_flags] int NOT NULL,
    [rights] bigint NOT NULL,
    [data] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_users_data] CHECK (ISJSON([data], VALUE) = 1),
    [fingerprints] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_users_fingerprints] CHECK (ISJSON([fingerprints], ARRAY) = 1),
    [settings_index] int NULL,
    [webauthn_enabled] bit NOT NULL CONSTRAINT [df_users_webauthn_enabled] DEFAULT (0),
    [badge_ids] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_users_badge_ids] CHECK (ISJSON([badge_ids], ARRAY) = 1),
    [avatar_decoration_data] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_users_avatar_decoration_data] CHECK (ISJSON([avatar_decoration_data], VALUE) = 1),
    [display_name_styles] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_users_display_name_styles] CHECK (ISJSON([display_name_styles], VALUE) = 1),
    [collectibles] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_users_collectibles] CHECK (ISJSON([collectibles], VALUE) = 1),
    [primary_guild] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_users_primary_guild] CHECK (ISJSON([primary_guild], VALUE) = 1),
    [avatar_decoration_id] bigint NULL,
    CONSTRAINT [pk_users] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[valid_registration_tokens] (
    [token] nvarchar(850) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [created_at] datetime2(6) NOT NULL,
    [expires_at] datetime2(6) NOT NULL,
    CONSTRAINT [pk_valid_registration_tokens] PRIMARY KEY NONCLUSTERED ([token])
);

CREATE TABLE dbo.[voice_states] (
    [id] bigint NOT NULL,
    [guild_id] bigint NULL,
    [channel_id] bigint NULL,
    [user_id] bigint NULL,
    [session_id] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [token] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [deaf] bit NOT NULL,
    [mute] bit NOT NULL,
    [self_deaf] bit NOT NULL,
    [self_mute] bit NOT NULL,
    [self_stream] bit NULL,
    [self_video] bit NOT NULL,
    [suppress] bit NOT NULL,
    [request_to_speak_timestamp] datetime2(6) NULL,
    CONSTRAINT [pk_voice_states] PRIMARY KEY ([id])
);

CREATE TABLE dbo.[webhooks] (
    [id] bigint NOT NULL,
    [type] int NOT NULL,
    [name] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [avatar] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [token] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [guild_id] bigint NULL,
    [channel_id] bigint NULL,
    [application_id] bigint NULL,
    [user_id] bigint NULL,
    [source_guild_id] bigint NULL,
    [source_channel_id] bigint NULL,
    CONSTRAINT [pk_webhooks] PRIMARY KEY ([id])
);

GO

-- B-tree lookups and NULL-distinct uniqueness; preserve the original partial predicates.
CREATE UNIQUE INDEX [rel_2ce5a55796fe4c2f77ece57a64] ON dbo.[applications] ([bot_user_id]) WHERE [bot_user_id] IS NOT NULL;
CREATE INDEX [idx_audit_log_guild_id] ON dbo.[audit_logs] ([guild_id]);
CREATE INDEX [idx_avatar_decoration_uploader_id] ON dbo.[avatar_decorations] ([uploader_id]);
CREATE INDEX [idx_channel_guild_id] ON dbo.[channels] ([guild_id]) WHERE [guild_id] IS NOT NULL;
CREATE INDEX [idx_emoji_guild_id] ON dbo.[emojis] ([guild_id]) WHERE [guild_id] IS NOT NULL;
CREATE INDEX [idx_instance_ban_fingerprint] ON dbo.[instance_bans] ([fingerprint]);
CREATE INDEX [idx_instance_ban_ip_address] ON dbo.[instance_bans] ([ip_address]);
CREATE INDEX [idx_instance_ban_user_id] ON dbo.[instance_bans] ([user_id]);
CREATE UNIQUE INDEX [rel_0b02d18d0d830f160c921192a3] ON dbo.[instance_bans] ([origin_instance_ban_id]) WHERE [origin_instance_ban_id] IS NOT NULL;
CREATE INDEX [idx_5d7ddc8a5f9c167f548625e772] ON dbo.[member_roles] ([index]);
CREATE INDEX [idx_e9080e7a7997a0170026d5139c] ON dbo.[member_roles] ([role_id]);
CREATE UNIQUE INDEX [idx_bb2bf9386ac443afbbbf9f12d3] ON dbo.[members] ([id], [guild_id]);
CREATE INDEX [idx_32f530caa79d0e7d295eb59f62] ON dbo.[message_channel_mentions] ([channel_id]);
CREATE INDEX [idx_900f52a6d0f53bdcb2e9079017] ON dbo.[message_channel_mentions] ([message_id]);
CREATE INDEX [idx_30114cbe788f0affbd8b8bf1f1] ON dbo.[message_role_mentions] ([message_id]);
CREATE INDEX [idx_ce866308ad8ddf9b6abce06b33] ON dbo.[message_role_mentions] ([role_id]);
CREATE INDEX [idx_2b34e1145cafb79c6c5c193d12] ON dbo.[message_stickers] ([sticker_id]);
CREATE INDEX [idx_724f8b11056c706429933bdf87] ON dbo.[message_stickers] ([message_id]);
CREATE INDEX [idx_16395c9069e88c5f93cd658e9a] ON dbo.[message_user_mentions] ([user_id]);
CREATE INDEX [idx_972e8e013af7698f8aa8bc3fc8] ON dbo.[message_user_mentions] ([message_id]);
CREATE INDEX [idx_05535bc695e9f7ee104616459d] ON dbo.[messages] ([author_id]);
CREATE UNIQUE INDEX [idx_3ed7a60fb7dbe04e1ba9332a8b] ON dbo.[messages] ([channel_id], [id]) WHERE [channel_id] IS NOT NULL;
CREATE INDEX [idx_86b9109b155eb70c0a2ca3b4b6] ON dbo.[messages] ([channel_id]);
CREATE UNIQUE INDEX [uq_74e6689b9568cc965b8bfc9150b] ON dbo.[notes] ([owner_id], [target_id]) WHERE [owner_id] IS NOT NULL AND [target_id] IS NOT NULL;
CREATE UNIQUE INDEX [idx_0abf8b443321bd3cf7f81ee17a] ON dbo.[read_states] ([channel_id], [user_id]);
CREATE UNIQUE INDEX [idx_a0b2ff0a598df0b0d055934a17] ON dbo.[relationships] ([from_id], [to_id]);
CREATE INDEX [idx_role_guild_id] ON dbo.[roles] ([guild_id]);
CREATE INDEX [idx_085d540d9f418cfbdc7bd55bb1] ON dbo.[sessions] ([user_id]);
CREATE INDEX [idx_sticker_guild_id] ON dbo.[stickers] ([guild_id]) WHERE [guild_id] IS NOT NULL;
CREATE UNIQUE INDEX [uq_be38737bf339baf63b1daeffb55] ON dbo.[templates] ([code]);
CREATE UNIQUE INDEX [idx_38d4f704373da3f0dc9b352ac9] ON dbo.[thread_members] ([id], [member_idx]);
CREATE UNIQUE INDEX [rel_0c14beb78d8c5ccba66072adbc] ON dbo.[users] ([settings_index]) WHERE [settings_index] IS NOT NULL;
CREATE UNIQUE INDEX [uq_119117c066ad70abbe777d34f40] ON dbo.[users] ([avatar_decoration_id]) WHERE [avatar_decoration_id] IS NOT NULL;
GO

-- The explicitly annotated delete actions are implemented by statement-level triggers in 0002.
ALTER TABLE dbo.[applications] ADD CONSTRAINT [fk_application_bot_user_id] FOREIGN KEY ([bot_user_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[applications] ADD CONSTRAINT [fk_application_guild_id] FOREIGN KEY ([guild_id]) REFERENCES dbo.[guilds] ([id]);
ALTER TABLE dbo.[applications] ADD CONSTRAINT [fk_application_owner_id] FOREIGN KEY ([owner_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[applications] ADD CONSTRAINT [fk_application_team_id] FOREIGN KEY ([team_id]) REFERENCES dbo.[teams] ([id]) ON DELETE CASCADE;
ALTER TABLE dbo.[attachments] ADD CONSTRAINT [fk_attachment_channel_id] FOREIGN KEY ([channel_id]) REFERENCES dbo.[channels] ([id]); -- ON DELETE CASCADE: tr_channels_delete
ALTER TABLE dbo.[attachments] ADD CONSTRAINT [fk_attachment_message_id] FOREIGN KEY ([message_id]) REFERENCES dbo.[messages] ([id]) ON DELETE CASCADE;
ALTER TABLE dbo.[audit_logs] ADD CONSTRAINT [fk_audit_log_guild_id] FOREIGN KEY ([target_id]) REFERENCES dbo.[guilds] ([id]);
ALTER TABLE dbo.[audit_logs] ADD CONSTRAINT [fk_audit_log_source_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]);
ALTER TABLE dbo.[audit_logs] ADD CONSTRAINT [fk_audit_log_target_user_id] FOREIGN KEY ([target_id]) REFERENCES dbo.[users] ([id]);
ALTER TABLE dbo.[automod_rules] ADD CONSTRAINT [fk_automod_rule_creator_id] FOREIGN KEY ([creator_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[avatar_decorations] ADD CONSTRAINT [fk_avatar_decoration_uploader_id] FOREIGN KEY ([uploader_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[backup_codes] ADD CONSTRAINT [fk_backup_code_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[bans] ADD CONSTRAINT [fk_ban_executor_id] FOREIGN KEY ([executor_id]) REFERENCES dbo.[users] ([id]);
ALTER TABLE dbo.[bans] ADD CONSTRAINT [fk_ban_guild_id] FOREIGN KEY ([guild_id]) REFERENCES dbo.[guilds] ([id]); -- ON DELETE CASCADE: tr_guilds_delete
ALTER TABLE dbo.[bans] ADD CONSTRAINT [fk_ban_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[channels] ADD CONSTRAINT [fk_channel_guild_id] FOREIGN KEY ([guild_id]) REFERENCES dbo.[guilds] ([id]); -- ON DELETE CASCADE: tr_guilds_delete
ALTER TABLE dbo.[channels] ADD CONSTRAINT [fk_channel_owner_id] FOREIGN KEY ([owner_id]) REFERENCES dbo.[users] ([id]);
ALTER TABLE dbo.[channels] ADD CONSTRAINT [fk_channel_parent_id] FOREIGN KEY ([parent_id]) REFERENCES dbo.[channels] ([id]);
ALTER TABLE dbo.[cloud_attachments] ADD CONSTRAINT [fk_cloud_attachment_channel_id] FOREIGN KEY ([channel_id]) REFERENCES dbo.[channels] ([id]); -- ON DELETE SET NULL: tr_channels_delete
ALTER TABLE dbo.[cloud_attachments] ADD CONSTRAINT [fk_cloud_attachment_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE SET NULL: tr_users_delete
ALTER TABLE dbo.[connected_accounts] ADD CONSTRAINT [fk_connected_account_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[emojis] ADD CONSTRAINT [fk_emoji_application_id] FOREIGN KEY ([application_id]) REFERENCES dbo.[applications] ([id]) ON DELETE CASCADE;
ALTER TABLE dbo.[emojis] ADD CONSTRAINT [fk_emoji_guild_id] FOREIGN KEY ([guild_id]) REFERENCES dbo.[guilds] ([id]); -- ON DELETE CASCADE: tr_guilds_delete
ALTER TABLE dbo.[emojis] ADD CONSTRAINT [fk_emoji_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]);
ALTER TABLE dbo.[guilds] ADD CONSTRAINT [fk_guild_afk_channel_id] FOREIGN KEY ([afk_channel_id]) REFERENCES dbo.[channels] ([id]);
ALTER TABLE dbo.[guilds] ADD CONSTRAINT [fk_guild_owner_id] FOREIGN KEY ([owner_id]) REFERENCES dbo.[users] ([id]);
ALTER TABLE dbo.[guilds] ADD CONSTRAINT [fk_guild_public_updates_channel_id] FOREIGN KEY ([public_updates_channel_id]) REFERENCES dbo.[channels] ([id]);
ALTER TABLE dbo.[guilds] ADD CONSTRAINT [fk_guild_rules_channel_id] FOREIGN KEY ([rules_channel_id]) REFERENCES dbo.[channels] ([id]);
ALTER TABLE dbo.[guilds] ADD CONSTRAINT [fk_guild_system_channel_id] FOREIGN KEY ([system_channel_id]) REFERENCES dbo.[channels] ([id]);
ALTER TABLE dbo.[guilds] ADD CONSTRAINT [fk_guild_template_id] FOREIGN KEY ([template_id]) REFERENCES dbo.[templates] ([id]);
ALTER TABLE dbo.[guilds] ADD CONSTRAINT [fk_guild_widget_channel_id] FOREIGN KEY ([widget_channel_id]) REFERENCES dbo.[channels] ([id]);
ALTER TABLE dbo.[instance_bans] ADD CONSTRAINT [fk_origin_instance_ban_id] FOREIGN KEY ([origin_instance_ban_id]) REFERENCES dbo.[instance_bans] ([id]); -- ON DELETE SET NULL: tr_instance_bans_delete
ALTER TABLE dbo.[invites] ADD CONSTRAINT [fk_invite_channel_id] FOREIGN KEY ([channel_id]) REFERENCES dbo.[channels] ([id]); -- ON DELETE CASCADE: tr_channels_delete
ALTER TABLE dbo.[invites] ADD CONSTRAINT [fk_invite_guild_id] FOREIGN KEY ([guild_id]) REFERENCES dbo.[guilds] ([id]); -- ON DELETE CASCADE: tr_guilds_delete
ALTER TABLE dbo.[invites] ADD CONSTRAINT [fk_invite_inviter_id] FOREIGN KEY ([inviter_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[invites] ADD CONSTRAINT [fk_invite_target_user_id] FOREIGN KEY ([target_user_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[member_roles] ADD CONSTRAINT [fk_member_role_member_index] FOREIGN KEY ([index]) REFERENCES dbo.[members] ([index]) ON DELETE CASCADE ON UPDATE CASCADE;
ALTER TABLE dbo.[member_roles] ADD CONSTRAINT [fk_member_role_role_id] FOREIGN KEY ([role_id]) REFERENCES dbo.[roles] ([id]) ON DELETE CASCADE ON UPDATE CASCADE;
ALTER TABLE dbo.[members] ADD CONSTRAINT [fk_member_guild_id] FOREIGN KEY ([guild_id]) REFERENCES dbo.[guilds] ([id]); -- ON DELETE CASCADE: tr_guilds_delete
ALTER TABLE dbo.[members] ADD CONSTRAINT [fk_member_user_id] FOREIGN KEY ([id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[message_channel_mentions] ADD CONSTRAINT [fk_message_channel_mentions_channel_id] FOREIGN KEY ([channel_id]) REFERENCES dbo.[channels] ([id]) ON UPDATE CASCADE; -- ON DELETE CASCADE: tr_channels_delete
ALTER TABLE dbo.[message_channel_mentions] ADD CONSTRAINT [fk_message_channel_mentions_message_id] FOREIGN KEY ([message_id]) REFERENCES dbo.[messages] ([id]) ON DELETE CASCADE ON UPDATE CASCADE;
ALTER TABLE dbo.[message_role_mentions] ADD CONSTRAINT [fk_message_role_mentions_message_id] FOREIGN KEY ([message_id]) REFERENCES dbo.[messages] ([id]) ON DELETE CASCADE ON UPDATE CASCADE;
ALTER TABLE dbo.[message_role_mentions] ADD CONSTRAINT [fk_message_role_mentions_role_id] FOREIGN KEY ([role_id]) REFERENCES dbo.[roles] ([id]) ON DELETE CASCADE ON UPDATE CASCADE;
ALTER TABLE dbo.[message_stickers] ADD CONSTRAINT [fk_message_stickers_message_id] FOREIGN KEY ([message_id]) REFERENCES dbo.[messages] ([id]) ON DELETE CASCADE ON UPDATE CASCADE;
ALTER TABLE dbo.[message_stickers] ADD CONSTRAINT [fk_message_stickers_sticker_id] FOREIGN KEY ([sticker_id]) REFERENCES dbo.[stickers] ([id]) ON DELETE CASCADE ON UPDATE CASCADE;
ALTER TABLE dbo.[message_user_mentions] ADD CONSTRAINT [fk_message_mentions_message_id] FOREIGN KEY ([message_id]) REFERENCES dbo.[messages] ([id]) ON DELETE CASCADE ON UPDATE CASCADE;
ALTER TABLE dbo.[message_user_mentions] ADD CONSTRAINT [fk_message_mentions_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]) ON UPDATE CASCADE; -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[messages] ADD CONSTRAINT [fk_message_application_id] FOREIGN KEY ([application_id]) REFERENCES dbo.[applications] ([id]);
ALTER TABLE dbo.[messages] ADD CONSTRAINT [fk_message_author_id] FOREIGN KEY ([author_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[messages] ADD CONSTRAINT [fk_message_channel_id] FOREIGN KEY ([channel_id]) REFERENCES dbo.[channels] ([id]); -- ON DELETE CASCADE: tr_channels_delete
ALTER TABLE dbo.[messages] ADD CONSTRAINT [fk_message_guild_id] FOREIGN KEY ([guild_id]) REFERENCES dbo.[guilds] ([id]); -- ON DELETE CASCADE: tr_guilds_delete
ALTER TABLE dbo.[messages] ADD CONSTRAINT [fk_message_member_id] FOREIGN KEY ([member_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[messages] ADD CONSTRAINT [fk_message_message_reference_id] FOREIGN KEY ([message_reference_id]) REFERENCES dbo.[messages] ([id]); -- ON DELETE SET NULL: tr_messages_delete
ALTER TABLE dbo.[messages] ADD CONSTRAINT [fk_message_thread_id] FOREIGN KEY ([thread_id]) REFERENCES dbo.[channels] ([id]); -- ON DELETE CASCADE: tr_channels_delete
ALTER TABLE dbo.[messages] ADD CONSTRAINT [fk_message_webhook_id] FOREIGN KEY ([webhook_id]) REFERENCES dbo.[webhooks] ([id]);
ALTER TABLE dbo.[notes] ADD CONSTRAINT [fk_note_owner_id] FOREIGN KEY ([owner_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[notes] ADD CONSTRAINT [fk_note_target_id] FOREIGN KEY ([target_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[read_states] ADD CONSTRAINT [fk_read_state_channel_id] FOREIGN KEY ([channel_id]) REFERENCES dbo.[channels] ([id]); -- ON DELETE CASCADE: tr_channels_delete
ALTER TABLE dbo.[read_states] ADD CONSTRAINT [fk_read_state_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[recipients] ADD CONSTRAINT [fk_recipient_channel_id] FOREIGN KEY ([channel_id]) REFERENCES dbo.[channels] ([id]); -- ON DELETE CASCADE: tr_channels_delete
ALTER TABLE dbo.[recipients] ADD CONSTRAINT [fk_recipient_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[relationships] ADD CONSTRAINT [fk_relationship_from_id] FOREIGN KEY ([from_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[relationships] ADD CONSTRAINT [fk_relationship_to_id] FOREIGN KEY ([to_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[roles] ADD CONSTRAINT [fk_role_guild_id] FOREIGN KEY ([guild_id]) REFERENCES dbo.[guilds] ([id]); -- ON DELETE CASCADE: tr_guilds_delete
ALTER TABLE dbo.[security_keys] ADD CONSTRAINT [fk_security_key_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[sessions] ADD CONSTRAINT [fk_session_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[sticker_packs] ADD CONSTRAINT [fk_sticker_pack_cover_sticker_id] FOREIGN KEY ([cover_sticker_fk_id]) REFERENCES dbo.[stickers] ([id]);
ALTER TABLE dbo.[stickers] ADD CONSTRAINT [fk_sticker_guild_id] FOREIGN KEY ([guild_id]) REFERENCES dbo.[guilds] ([id]); -- ON DELETE CASCADE: tr_guilds_delete
ALTER TABLE dbo.[stickers] ADD CONSTRAINT [fk_sticker_pack_id] FOREIGN KEY ([pack_id]) REFERENCES dbo.[sticker_packs] ([id]) ON DELETE CASCADE;
ALTER TABLE dbo.[stickers] ADD CONSTRAINT [fk_sticker_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[stream_sessions] ADD CONSTRAINT [fk_stream_session_stream_id] FOREIGN KEY ([stream_id]) REFERENCES dbo.[streams] ([id]) ON DELETE CASCADE;
ALTER TABLE dbo.[stream_sessions] ADD CONSTRAINT [fk_stream_session_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[streams] ADD CONSTRAINT [fk_stream_channel_id] FOREIGN KEY ([channel_id]) REFERENCES dbo.[channels] ([id]); -- ON DELETE CASCADE: tr_channels_delete
ALTER TABLE dbo.[streams] ADD CONSTRAINT [fk_stream_owner_id] FOREIGN KEY ([owner_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[tags] ADD CONSTRAINT [fk_tag_channel_id] FOREIGN KEY ([channel_id]) REFERENCES dbo.[channels] ([id]); -- ON DELETE CASCADE: tr_channels_delete
ALTER TABLE dbo.[team_members] ADD CONSTRAINT [fk_team_member_team_id] FOREIGN KEY ([team_id]) REFERENCES dbo.[teams] ([id]) ON DELETE CASCADE;
ALTER TABLE dbo.[team_members] ADD CONSTRAINT [fk_team_member_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[teams] ADD CONSTRAINT [fk_team_owner_user_id] FOREIGN KEY ([owner_user_id]) REFERENCES dbo.[users] ([id]);
ALTER TABLE dbo.[templates] ADD CONSTRAINT [fk_template_creator_id] FOREIGN KEY ([creator_id]) REFERENCES dbo.[users] ([id]);
ALTER TABLE dbo.[templates] ADD CONSTRAINT [fk_template_source_guild_id] FOREIGN KEY ([source_guild_id]) REFERENCES dbo.[guilds] ([id]); -- ON DELETE CASCADE: tr_guilds_delete
ALTER TABLE dbo.[thread_members] ADD CONSTRAINT [fk_thread_member_channel_id] FOREIGN KEY ([id]) REFERENCES dbo.[channels] ([id]); -- ON DELETE CASCADE: tr_channels_delete
ALTER TABLE dbo.[thread_members] ADD CONSTRAINT [fk_thread_member_member_id] FOREIGN KEY ([member_idx]) REFERENCES dbo.[members] ([index]) ON DELETE CASCADE;
ALTER TABLE dbo.[user_settings_protos] ADD CONSTRAINT [fk_user_settings_proto_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]);
ALTER TABLE dbo.[users] ADD CONSTRAINT [fk_user_avatar_decoration_id] FOREIGN KEY ([avatar_decoration_id]) REFERENCES dbo.[avatar_decorations] ([id]); -- ON DELETE SET NULL: tr_avatar_decorations_delete
ALTER TABLE dbo.[voice_states] ADD CONSTRAINT [fk_voice_state_channel_id] FOREIGN KEY ([channel_id]) REFERENCES dbo.[channels] ([id]); -- ON DELETE CASCADE: tr_channels_delete
ALTER TABLE dbo.[voice_states] ADD CONSTRAINT [fk_voice_state_guild_id] FOREIGN KEY ([guild_id]) REFERENCES dbo.[guilds] ([id]); -- ON DELETE CASCADE: tr_guilds_delete
ALTER TABLE dbo.[voice_states] ADD CONSTRAINT [fk_voice_state_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
ALTER TABLE dbo.[webhooks] ADD CONSTRAINT [fk_webhook_application_id] FOREIGN KEY ([application_id]) REFERENCES dbo.[applications] ([id]) ON DELETE CASCADE;
ALTER TABLE dbo.[webhooks] ADD CONSTRAINT [fk_webhook_channel_id] FOREIGN KEY ([channel_id]) REFERENCES dbo.[channels] ([id]); -- ON DELETE CASCADE: tr_channels_delete
ALTER TABLE dbo.[webhooks] ADD CONSTRAINT [fk_webhook_guild_id] FOREIGN KEY ([guild_id]) REFERENCES dbo.[guilds] ([id]); -- ON DELETE CASCADE: tr_guilds_delete
ALTER TABLE dbo.[webhooks] ADD CONSTRAINT [fk_webhook_source_channel_id] FOREIGN KEY ([source_channel_id]) REFERENCES dbo.[channels] ([id]); -- ON DELETE CASCADE: tr_channels_delete
ALTER TABLE dbo.[webhooks] ADD CONSTRAINT [fk_webhook_source_guild_id] FOREIGN KEY ([source_guild_id]) REFERENCES dbo.[guilds] ([id]); -- ON DELETE CASCADE: tr_guilds_delete
ALTER TABLE dbo.[webhooks] ADD CONSTRAINT [fk_webhook_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]); -- ON DELETE CASCADE: tr_users_delete
