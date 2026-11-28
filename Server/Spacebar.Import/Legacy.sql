-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Derived from Spacebar fb69198aa297df1a01f4a6a50ff2d10e62523b85 by generate.cjs.

-- migration MemberFlags1772404321400
ALTER TABLE "members" ADD "flags" integer NOT NULL DEFAULT '0';
INSERT INTO public.migrations (timestamp,name) VALUES (1772404321400,'MemberFlags1772404321400');

-- migration ChannelStatus1772404321401
ALTER TABLE "channels" ADD "status" text NULL;
INSERT INTO public.migrations (timestamp,name) VALUES (1772404321401,'ChannelStatus1772404321401');

-- migration EmbedCacheCreatedAt1772404321402
ALTER TABLE "embed_cache" ADD "created_at" timestamp with time zone DEFAULT now();
INSERT INTO public.migrations (timestamp,name) VALUES (1772404321402,'EmbedCacheCreatedAt1772404321402');

-- migration EmbedCacheCreatedAt1772404321403
ALTER TABLE "embed_cache" ALTER COLUMN "embed" DROP NOT NULL;
ALTER TABLE "embed_cache" ADD "embeds" text NULL;
INSERT INTO public.migrations (timestamp,name) VALUES (1772404321403,'EmbedCacheCreatedAt1772404321403');

-- migration InstanceBansIndexes1772404321404
CREATE INDEX instance_bans_user_id_idx ON instance_bans USING HASH (user_id);
CREATE INDEX instance_bans_fingerprint_idx ON instance_bans USING HASH (fingerprint);
CREATE INDEX instance_bans_ip_address_idx ON instance_bans USING HASH (ip_address);
REINDEX (VERBOSE) TABLE instance_bans;
COMMIT;
VACUUM (FULL, ANALYZE, VERBOSE) instance_bans;
BEGIN;
INSERT INTO public.migrations (timestamp,name) VALUES (1772404321404,'InstanceBansIndexes1772404321404');

-- migration ReconcileMigrationsAgain1776178641999
ALTER TABLE "webhooks" DROP CONSTRAINT IF EXISTS "fk_d64f38834fa676f6caa4786ddd6";
INSERT INTO public.migrations (timestamp,name) VALUES (1776178641999,'ReconcileMigrationsAgain1776178641999');

-- migration Int8PrimaryKeys1776178642000
ALTER TABLE application_commands ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE attachments ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE audit_logs ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE automod_rules ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE backup_codes ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE badges ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE bans ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE categories ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE client_release ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE cloud_attachments ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE connected_accounts ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE embed_cache ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE emojis ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE notes ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE rate_limits ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE read_states ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE recipients ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE relationships ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE security_keys ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE security_settings ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE stream_sessions ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE tags ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE team_members ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE voice_states ALTER COLUMN id TYPE int8 USING id::int8;
INSERT INTO public.migrations (timestamp,name) VALUES (1776178642000,'Int8PrimaryKeys1776178642000');

-- migration Int8PrimaryKeysApplications1776178642001
ALTER TABLE messages DROP CONSTRAINT "FK_5d3ec1cb962de6488637fd779d6";
ALTER TABLE messages ALTER COLUMN application_id TYPE int8 USING application_id::int8;
ALTER TABLE webhooks DROP CONSTRAINT "FK_c3e5305461931763b56aa905f1c";
ALTER TABLE webhooks ALTER COLUMN application_id TYPE int8 USING application_id::int8;
ALTER TABLE applications ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE webhooks ADD CONSTRAINT "FK_c3e5305461931763b56aa905f1c" FOREIGN KEY (application_id) REFERENCES applications(id);
ALTER TABLE messages ADD CONSTRAINT "FK_5d3ec1cb962de6488637fd779d6" FOREIGN KEY (application_id) REFERENCES applications(id);
INSERT INTO public.migrations (timestamp,name) VALUES (1776178642001,'Int8PrimaryKeysApplications1776178642001');

-- migration Int8PrimaryKeysChannels1776178642002
ALTER TABLE channels DROP CONSTRAINT "FK_3274522d14af40540b1a883fc80";
ALTER TABLE channels ALTER COLUMN parent_id TYPE int8 USING parent_id::int8;
ALTER TABLE cloud_attachments DROP CONSTRAINT "FK_998d5fe91008ba5b09e1322104c";
ALTER TABLE cloud_attachments ALTER COLUMN channel_id TYPE int8 USING channel_id::int8;
ALTER TABLE guilds DROP CONSTRAINT "FK_8d450b016dc8bec35f36729e4b0";
ALTER TABLE guilds ALTER COLUMN public_updates_channel_id TYPE int8 USING public_updates_channel_id::int8;
ALTER TABLE guilds DROP CONSTRAINT "FK_95828668aa333460582e0ca6396";
ALTER TABLE guilds ALTER COLUMN rules_channel_id TYPE int8 USING rules_channel_id::int8;
ALTER TABLE guilds DROP CONSTRAINT "FK_9d1d665379eefde7876a17afa99";
ALTER TABLE guilds ALTER COLUMN widget_channel_id TYPE int8 USING widget_channel_id::int8;
ALTER TABLE guilds DROP CONSTRAINT "FK_cfc3d3ad260f8121c95b31a1fce";
ALTER TABLE guilds ALTER COLUMN system_channel_id TYPE int8 USING system_channel_id::int8;
ALTER TABLE guilds DROP CONSTRAINT "FK_f591a66b8019d87b0fe6c12dad6";
ALTER TABLE guilds ALTER COLUMN afk_channel_id TYPE int8 USING afk_channel_id::int8;
ALTER TABLE invites DROP CONSTRAINT "FK_6a15b051fe5050aa00a4b9ff0f6";
ALTER TABLE invites ALTER COLUMN channel_id TYPE int8 USING channel_id::int8;
ALTER TABLE message_channel_mentions DROP CONSTRAINT "FK_bdb8c09e1464cabf62105bf4b9d";
ALTER TABLE message_channel_mentions ALTER COLUMN "channelsId" TYPE int8 USING "channelsId"::int8;
ALTER TABLE messages DROP CONSTRAINT "FK_86b9109b155eb70c0a2ca3b4b6d";
ALTER TABLE messages ALTER COLUMN "channel_id" TYPE int8 USING "channel_id"::int8;
ALTER TABLE messages DROP CONSTRAINT "FK_bb3af7f695d50083e6523290d41";
ALTER TABLE messages ALTER COLUMN "thread_id" TYPE int8 USING "thread_id"::int8;
ALTER TABLE read_states DROP CONSTRAINT "FK_40da2fca4e0eaf7a23b5bfc5d34";
ALTER TABLE read_states ALTER COLUMN "channel_id" TYPE int8 USING "channel_id"::int8;
ALTER TABLE recipients DROP CONSTRAINT "FK_2f18ee1ba667f233ae86c0ea60e";
ALTER TABLE recipients ALTER COLUMN "channel_id" TYPE int8 USING "channel_id"::int8;
ALTER TABLE streams DROP CONSTRAINT "FK_5101f0cded27ff0aae78fc4eed7";
ALTER TABLE streams ALTER COLUMN "channel_id" TYPE int8 USING "channel_id"::int8;
ALTER TABLE tags DROP CONSTRAINT "FK_2e2df07f6dacc12e1932b361fe4";
ALTER TABLE tags ALTER COLUMN "channel_id" TYPE int8 USING "channel_id"::int8;
ALTER TABLE thread_members DROP CONSTRAINT "FK_cf20e37d71b0e1bf1ab633861c8";
ALTER TABLE thread_members ALTER COLUMN "id" TYPE int8 USING "id"::int8;
ALTER TABLE voice_states DROP CONSTRAINT "FK_9f8d389866b40b6657edd026dd4";
ALTER TABLE voice_states ALTER COLUMN "channel_id" TYPE int8 USING "channel_id"::int8;
ALTER TABLE webhooks DROP CONSTRAINT "FK_4495b7032a33c6b8b605d030398";
ALTER TABLE webhooks ALTER COLUMN "source_channel_id" TYPE int8 USING "source_channel_id"::int8;
ALTER TABLE webhooks DROP CONSTRAINT "FK_df528cf77e82f8032230e7e37d8";
ALTER TABLE webhooks ALTER COLUMN "channel_id" TYPE int8 USING "channel_id"::int8;
ALTER TABLE channels ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE channels ADD CONSTRAINT "FK_3274522d14af40540b1a883fc80" FOREIGN KEY (parent_id) REFERENCES channels(id);
ALTER TABLE cloud_attachments ADD CONSTRAINT "FK_998d5fe91008ba5b09e1322104c" FOREIGN KEY (channel_id) REFERENCES channels(id) ON DELETE SET NULL;
ALTER TABLE guilds ADD CONSTRAINT "FK_8d450b016dc8bec35f36729e4b0" FOREIGN KEY (public_updates_channel_id) REFERENCES channels(id);
ALTER TABLE guilds ADD CONSTRAINT "FK_95828668aa333460582e0ca6396" FOREIGN KEY (rules_channel_id) REFERENCES channels(id);
ALTER TABLE guilds ADD CONSTRAINT "FK_9d1d665379eefde7876a17afa99" FOREIGN KEY (widget_channel_id) REFERENCES channels(id);
ALTER TABLE guilds ADD CONSTRAINT "FK_cfc3d3ad260f8121c95b31a1fce" FOREIGN KEY (system_channel_id) REFERENCES channels(id);
ALTER TABLE guilds ADD CONSTRAINT "FK_f591a66b8019d87b0fe6c12dad6" FOREIGN KEY (afk_channel_id) REFERENCES channels(id);
ALTER TABLE invites ADD CONSTRAINT "FK_6a15b051fe5050aa00a4b9ff0f6" FOREIGN KEY (channel_id) REFERENCES channels(id) ON DELETE CASCADE;
ALTER TABLE message_channel_mentions ADD CONSTRAINT "FK_bdb8c09e1464cabf62105bf4b9d" FOREIGN KEY ("channelsId") REFERENCES channels(id) ON UPDATE CASCADE ON DELETE CASCADE;
ALTER TABLE messages ADD CONSTRAINT "FK_86b9109b155eb70c0a2ca3b4b6d" FOREIGN KEY (channel_id) REFERENCES channels(id) ON DELETE CASCADE;
ALTER TABLE messages ADD CONSTRAINT "FK_bb3af7f695d50083e6523290d41" FOREIGN KEY (thread_id) REFERENCES channels(id) ON DELETE CASCADE;
ALTER TABLE read_states ADD CONSTRAINT "FK_40da2fca4e0eaf7a23b5bfc5d34" FOREIGN KEY (channel_id) REFERENCES channels(id) ON DELETE CASCADE;
ALTER TABLE recipients ADD CONSTRAINT "FK_2f18ee1ba667f233ae86c0ea60e" FOREIGN KEY (channel_id) REFERENCES channels(id) ON DELETE CASCADE;
ALTER TABLE streams ADD CONSTRAINT "FK_5101f0cded27ff0aae78fc4eed7" FOREIGN KEY (channel_id) REFERENCES channels(id) ON DELETE CASCADE;
ALTER TABLE tags ADD CONSTRAINT "FK_2e2df07f6dacc12e1932b361fe4" FOREIGN KEY (channel_id) REFERENCES channels(id) ON DELETE CASCADE;
ALTER TABLE thread_members ADD CONSTRAINT "FK_cf20e37d71b0e1bf1ab633861c8" FOREIGN KEY (id) REFERENCES channels(id) ON DELETE CASCADE;
ALTER TABLE voice_states ADD CONSTRAINT "FK_9f8d389866b40b6657edd026dd4" FOREIGN KEY (channel_id) REFERENCES channels(id) ON DELETE CASCADE;
ALTER TABLE webhooks ADD CONSTRAINT "FK_4495b7032a33c6b8b605d030398" FOREIGN KEY (source_channel_id) REFERENCES channels(id) ON DELETE CASCADE;
ALTER TABLE webhooks ADD CONSTRAINT "FK_df528cf77e82f8032230e7e37d8" FOREIGN KEY (channel_id) REFERENCES channels(id) ON DELETE CASCADE;
INSERT INTO public.migrations (timestamp,name) VALUES (1776178642002,'Int8PrimaryKeysChannels1776178642002');

-- migration Int8PrimaryKeysGuilds1776178642003
ALTER TABLE applications DROP CONSTRAINT "FK_e5bf78cdbbe9ba91062d74c5aba";
ALTER TABLE applications ALTER COLUMN guild_id TYPE int8 USING guild_id::int8;
ALTER TABLE bans DROP CONSTRAINT "FK_9d3ab7dd180ebdd245cdb66ecad";
ALTER TABLE bans ALTER COLUMN guild_id TYPE int8 USING guild_id::int8;
ALTER TABLE channels DROP CONSTRAINT "FK_c253dafe5f3a03ec00cd8fb4581";
ALTER TABLE channels ALTER COLUMN guild_id TYPE int8 USING guild_id::int8;
ALTER TABLE emojis DROP CONSTRAINT "FK_4b988e0db89d94cebcf07f598cc";
ALTER TABLE emojis ALTER COLUMN guild_id TYPE int8 USING guild_id::int8;
ALTER TABLE invites DROP CONSTRAINT "FK_3f4939aa1461e8af57fea3fb05d";
ALTER TABLE invites ALTER COLUMN guild_id TYPE int8 USING guild_id::int8;
ALTER TABLE members DROP CONSTRAINT "FK_16aceddd5b89825b8ed6029ad1c";
ALTER TABLE members ALTER COLUMN guild_id TYPE int8 USING guild_id::int8;
ALTER TABLE messages DROP CONSTRAINT "FK_b193588441b085352a4c0109423";
ALTER TABLE messages ALTER COLUMN guild_id TYPE int8 USING guild_id::int8;
ALTER TABLE roles DROP CONSTRAINT "FK_c32c1ab1c4dc7dcb0278c4b1b8b";
ALTER TABLE roles ALTER COLUMN guild_id TYPE int8 USING guild_id::int8;
ALTER TABLE stickers DROP CONSTRAINT "FK_193d551d852aca5347ef5c9f205";
ALTER TABLE stickers ALTER COLUMN guild_id TYPE int8 USING guild_id::int8;
ALTER TABLE templates DROP CONSTRAINT "FK_445d00eaaea0e60a017a5ed0c11";
ALTER TABLE templates ALTER COLUMN source_guild_id TYPE int8 USING source_guild_id::int8;
ALTER TABLE voice_states DROP CONSTRAINT "FK_03779ef216d4b0358470d9cb748";
ALTER TABLE voice_states ALTER COLUMN guild_id TYPE int8 USING guild_id::int8;
ALTER TABLE webhooks DROP CONSTRAINT "FK_3a285f4f49c40e0706d3018bc9f";
ALTER TABLE webhooks ALTER COLUMN source_guild_id TYPE int8 USING source_guild_id::int8;
ALTER TABLE webhooks DROP CONSTRAINT "FK_487a7af59d189f744fe394368fc";
ALTER TABLE webhooks ALTER COLUMN guild_id TYPE int8 USING guild_id::int8;
ALTER TABLE guilds ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE public.messages ADD CONSTRAINT "FK_b193588441b085352a4c0109423" FOREIGN KEY (guild_id) REFERENCES guilds(id) ON DELETE CASCADE;
ALTER TABLE public.invites ADD CONSTRAINT "FK_3f4939aa1461e8af57fea3fb05d" FOREIGN KEY (guild_id) REFERENCES guilds(id) ON DELETE CASCADE;
ALTER TABLE public.templates ADD CONSTRAINT "FK_445d00eaaea0e60a017a5ed0c11" FOREIGN KEY (source_guild_id) REFERENCES guilds(id) ON DELETE CASCADE;
ALTER TABLE public.webhooks ADD CONSTRAINT "FK_3a285f4f49c40e0706d3018bc9f" FOREIGN KEY (source_guild_id) REFERENCES guilds(id) ON DELETE CASCADE;
ALTER TABLE public.webhooks ADD CONSTRAINT "FK_487a7af59d189f744fe394368fc" FOREIGN KEY (guild_id) REFERENCES guilds(id) ON DELETE CASCADE;
ALTER TABLE public.members ADD CONSTRAINT "FK_16aceddd5b89825b8ed6029ad1c" FOREIGN KEY (guild_id) REFERENCES guilds(id) ON DELETE CASCADE;
ALTER TABLE public.roles ADD CONSTRAINT "FK_c32c1ab1c4dc7dcb0278c4b1b8b" FOREIGN KEY (guild_id) REFERENCES guilds(id) ON DELETE CASCADE;
ALTER TABLE public.stickers ADD CONSTRAINT "FK_193d551d852aca5347ef5c9f205" FOREIGN KEY (guild_id) REFERENCES guilds(id) ON DELETE CASCADE;
ALTER TABLE public.applications ADD CONSTRAINT "FK_e5bf78cdbbe9ba91062d74c5aba" FOREIGN KEY (guild_id) REFERENCES guilds(id);
ALTER TABLE public.voice_states ADD CONSTRAINT "FK_03779ef216d4b0358470d9cb748" FOREIGN KEY (guild_id) REFERENCES guilds(id) ON DELETE CASCADE;
ALTER TABLE public.bans ADD CONSTRAINT "FK_9d3ab7dd180ebdd245cdb66ecad" FOREIGN KEY (guild_id) REFERENCES guilds(id) ON DELETE CASCADE;
ALTER TABLE public.emojis ADD CONSTRAINT "FK_4b988e0db89d94cebcf07f598cc" FOREIGN KEY (guild_id) REFERENCES guilds(id) ON DELETE CASCADE;
ALTER TABLE public.channels ADD CONSTRAINT "FK_c253dafe5f3a03ec00cd8fb4581" FOREIGN KEY (guild_id) REFERENCES guilds(id) ON DELETE CASCADE;
INSERT INTO public.migrations (timestamp,name) VALUES (1776178642003,'Int8PrimaryKeysGuilds1776178642003');

-- migration Int8PrimaryKeysInstanceBans1776178642004
ALTER TABLE instance_bans DROP CONSTRAINT "FK_0b02d18d0d830f160c921192a30";
ALTER TABLE instance_bans ALTER COLUMN origin_instance_ban_id TYPE int8 USING origin_instance_ban_id::int8;
ALTER TABLE instance_bans ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE instance_bans ADD CONSTRAINT "FK_0b02d18d0d830f160c921192a30" FOREIGN KEY (origin_instance_ban_id) REFERENCES instance_bans(id) ON DELETE SET NULL;
INSERT INTO public.migrations (timestamp,name) VALUES (1776178642004,'Int8PrimaryKeysInstanceBans1776178642004');

-- migration Int8PrimaryKeysMessages1776178642005
ALTER TABLE message_role_mentions DROP CONSTRAINT "FK_a8242cf535337a490b0feaea0b4";
ALTER TABLE message_role_mentions ALTER COLUMN "messagesId" TYPE int8 USING "messagesId"::int8;
ALTER TABLE message_channel_mentions DROP CONSTRAINT "FK_2a27102ecd1d81b4582a4360921";
ALTER TABLE message_channel_mentions ALTER COLUMN "messagesId" TYPE int8 USING "messagesId"::int8;
ALTER TABLE message_user_mentions DROP CONSTRAINT "FK_a343387fc560ef378760681c236";
ALTER TABLE message_user_mentions ALTER COLUMN "messagesId" TYPE int8 USING "messagesId"::int8;
ALTER TABLE message_stickers DROP CONSTRAINT "FK_40bb6f23e7cc133292e92829d28";
ALTER TABLE message_stickers ALTER COLUMN "messagesId" TYPE int8 USING "messagesId"::int8;
ALTER TABLE attachments DROP CONSTRAINT "FK_623e10eec51ada466c5038979e3";
ALTER TABLE attachments ALTER COLUMN message_id TYPE int8 USING message_id::int8;
ALTER TABLE messages DROP CONSTRAINT "FK_61a92bb65b302a76d9c1fcd3174";
ALTER TABLE messages ALTER COLUMN message_reference_id TYPE int8 USING message_reference_id::int8;
ALTER TABLE messages ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE message_role_mentions ADD CONSTRAINT "FK_a8242cf535337a490b0feaea0b4" FOREIGN KEY ("messagesId") REFERENCES messages(id) ON UPDATE CASCADE ON DELETE CASCADE;
ALTER TABLE message_channel_mentions ADD CONSTRAINT "FK_2a27102ecd1d81b4582a4360921" FOREIGN KEY ("messagesId") REFERENCES messages(id) ON UPDATE CASCADE ON DELETE CASCADE;
ALTER TABLE message_user_mentions ADD CONSTRAINT "FK_a343387fc560ef378760681c236" FOREIGN KEY ("messagesId") REFERENCES messages(id) ON UPDATE CASCADE ON DELETE CASCADE;
ALTER TABLE message_stickers ADD CONSTRAINT "FK_40bb6f23e7cc133292e92829d28" FOREIGN KEY ("messagesId") REFERENCES messages(id) ON UPDATE CASCADE ON DELETE CASCADE;
ALTER TABLE attachments ADD CONSTRAINT "FK_623e10eec51ada466c5038979e3" FOREIGN KEY (message_id) REFERENCES messages(id) ON DELETE CASCADE;
ALTER TABLE messages ADD CONSTRAINT "FK_61a92bb65b302a76d9c1fcd3174" FOREIGN KEY (message_reference_id) REFERENCES messages(id) ON DELETE SET NULL;
INSERT INTO public.migrations (timestamp,name) VALUES (1776178642005,'Int8PrimaryKeysMessages1776178642005');

-- migration Int8PrimaryKeysRoles1776178642006
ALTER TABLE message_role_mentions DROP CONSTRAINT "FK_29d63eb1a458200851bc37d074b";
ALTER TABLE message_role_mentions ALTER COLUMN "rolesId" TYPE int8 USING "rolesId"::int8;
ALTER TABLE member_roles DROP CONSTRAINT "FK_e9080e7a7997a0170026d5139c1";
ALTER TABLE member_roles ALTER COLUMN "role_id" TYPE int8 USING "role_id"::int8;
ALTER TABLE roles ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE public.message_role_mentions ADD CONSTRAINT "FK_29d63eb1a458200851bc37d074b" FOREIGN KEY ("rolesId") REFERENCES roles(id) ON UPDATE CASCADE ON DELETE CASCADE;
ALTER TABLE public.member_roles ADD CONSTRAINT "FK_e9080e7a7997a0170026d5139c1" FOREIGN KEY (role_id) REFERENCES roles(id) ON UPDATE CASCADE ON DELETE CASCADE;
INSERT INTO public.migrations (timestamp,name) VALUES (1776178642006,'Int8PrimaryKeysRoles1776178642006');

-- migration Int8PrimaryKeysStickerPacks1776178642007
ALTER TABLE stickers DROP CONSTRAINT "FK_e7cfa5cefa6661b3fb8fda8ce69";
ALTER TABLE stickers ALTER COLUMN pack_id TYPE int8 USING pack_id::int8;
ALTER TABLE sticker_packs ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE public.stickers ADD CONSTRAINT "FK_e7cfa5cefa6661b3fb8fda8ce69" FOREIGN KEY (pack_id) REFERENCES sticker_packs(id) ON DELETE CASCADE;
INSERT INTO public.migrations (timestamp,name) VALUES (1776178642007,'Int8PrimaryKeysStickerPacks1776178642007');

-- migration Int8PrimaryKeysStickers1776178642008
ALTER TABLE message_stickers DROP CONSTRAINT "FK_e22a70819d07659c7a71c112a1f";
ALTER TABLE message_stickers ALTER COLUMN "stickersId" TYPE int8 USING "stickersId"::int8;
ALTER TABLE sticker_packs DROP CONSTRAINT "FK_448fafba4355ee1c837bbc865f1";
ALTER TABLE sticker_packs ALTER COLUMN "coverStickerId" TYPE int8 USING "coverStickerId"::int8;
ALTER TABLE stickers ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE public.message_stickers ADD CONSTRAINT "FK_e22a70819d07659c7a71c112a1f" FOREIGN KEY ("stickersId") REFERENCES stickers(id) ON UPDATE CASCADE ON DELETE CASCADE;
ALTER TABLE public.sticker_packs ADD CONSTRAINT "FK_448fafba4355ee1c837bbc865f1" FOREIGN KEY ("coverStickerId") REFERENCES stickers (id);
INSERT INTO public.migrations (timestamp,name) VALUES (1776178642008,'Int8PrimaryKeysStickers1776178642008');

-- migration Int8PrimaryKeysStreams1776178642009
ALTER TABLE stream_sessions DROP CONSTRAINT "FK_8b5a028a34dae9ee54af37c9c32";
ALTER TABLE stream_sessions ALTER COLUMN stream_id TYPE int8 USING stream_id::int8;
ALTER TABLE streams ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE public.stream_sessions ADD CONSTRAINT "FK_8b5a028a34dae9ee54af37c9c32" FOREIGN KEY (stream_id) REFERENCES streams(id) ON DELETE CASCADE;
INSERT INTO public.migrations (timestamp,name) VALUES (1776178642009,'Int8PrimaryKeysStreams1776178642009');

-- migration Int8PrimaryKeysTeams1776178642010
ALTER TABLE applications DROP CONSTRAINT "FK_a36ed02953077f408d0f3ebc424";
ALTER TABLE applications ALTER COLUMN team_id TYPE int8 USING team_id::int8;
ALTER TABLE team_members DROP CONSTRAINT "FK_fdad7d5768277e60c40e01cdcea";
ALTER TABLE team_members ALTER COLUMN team_id TYPE int8 USING team_id::int8;
ALTER TABLE teams ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE public.applications ADD CONSTRAINT "FK_a36ed02953077f408d0f3ebc424" FOREIGN KEY (team_id) REFERENCES teams(id) ON DELETE CASCADE;
ALTER TABLE public.team_members ADD CONSTRAINT "FK_fdad7d5768277e60c40e01cdcea" FOREIGN KEY (team_id) REFERENCES teams(id) ON DELETE CASCADE;
INSERT INTO public.migrations (timestamp,name) VALUES (1776178642010,'Int8PrimaryKeysTeams1776178642010');

-- migration Int8PrimaryKeysTemplates1776178642011
ALTER TABLE guilds DROP CONSTRAINT "FK_e2a2f873a64a5cf62526de42325";
ALTER TABLE guilds ALTER COLUMN template_id TYPE int8 USING template_id::int8;
ALTER TABLE templates ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE public.guilds ADD CONSTRAINT "FK_e2a2f873a64a5cf62526de42325" FOREIGN KEY (template_id) REFERENCES templates(id);
INSERT INTO public.migrations (timestamp,name) VALUES (1776178642011,'Int8PrimaryKeysTemplates1776178642011');

-- migration Int8PrimaryKeysUsers1776178642012
ALTER TABLE applications DROP CONSTRAINT "FK_2ce5a55796fe4c2f77ece57a647";
ALTER TABLE applications ALTER COLUMN bot_user_id TYPE int8 USING bot_user_id::int8;
ALTER TABLE applications DROP CONSTRAINT "FK_e57508958bf92b9d9d25231b5e8";
ALTER TABLE applications ALTER COLUMN owner_id TYPE int8 USING owner_id::int8;
ALTER TABLE audit_logs DROP CONSTRAINT "FK_3cd01cd3ae7aab010310d96ac8e";
ALTER TABLE audit_logs ALTER COLUMN target_id TYPE int8 USING target_id::int8;
ALTER TABLE audit_logs DROP CONSTRAINT "FK_bd2726fd31b35443f2245b93ba0";
ALTER TABLE audit_logs ALTER COLUMN user_id TYPE int8 USING user_id::int8;
ALTER TABLE automod_rules DROP CONSTRAINT "FK_12d3d60b961393d310429c062b7";
ALTER TABLE automod_rules ALTER COLUMN creator_id TYPE int8 USING creator_id::int8;
ALTER TABLE backup_codes DROP CONSTRAINT "FK_70066ea80d2f4b871beda32633b";
ALTER TABLE backup_codes ALTER COLUMN user_id TYPE int8 USING user_id::int8;
ALTER TABLE bans DROP CONSTRAINT "FK_07ad88c86d1f290d46748410d58";
ALTER TABLE bans ALTER COLUMN executor_id TYPE int8 USING executor_id::int8;
ALTER TABLE bans DROP CONSTRAINT "FK_5999e8e449f80a236ff72023559";
ALTER TABLE bans ALTER COLUMN user_id TYPE int8 USING user_id::int8;
ALTER TABLE channels DROP CONSTRAINT "FK_3873ed438575cce703ecff4fc7b";
ALTER TABLE channels ALTER COLUMN owner_id TYPE int8 USING owner_id::int8;
ALTER TABLE cloud_attachments DROP CONSTRAINT "FK_8bf8cc8767e48cb482ff644fce6";
ALTER TABLE cloud_attachments ALTER COLUMN user_id TYPE int8 USING user_id::int8;
ALTER TABLE connected_accounts DROP CONSTRAINT "FK_f47244225a6a1eac04a3463dd90";
ALTER TABLE connected_accounts ALTER COLUMN user_id TYPE int8 USING user_id::int8;
ALTER TABLE emojis DROP CONSTRAINT "FK_fa7ddd5f9a214e28ce596548421";
ALTER TABLE emojis ALTER COLUMN user_id TYPE int8 USING user_id::int8;
ALTER TABLE guilds DROP CONSTRAINT "FK_fc1a451727e3643ca572a3bb394";
ALTER TABLE guilds ALTER COLUMN owner_id TYPE int8 USING owner_id::int8;
ALTER TABLE invites DROP CONSTRAINT "FK_11a0d394f8fc649c19ce5f16b59";
ALTER TABLE invites ALTER COLUMN target_user_id TYPE int8 USING target_user_id::int8;
ALTER TABLE invites DROP CONSTRAINT "FK_15c35422032e0b22b4ada95f48f";
ALTER TABLE invites ALTER COLUMN inviter_id TYPE int8 USING inviter_id::int8;
ALTER TABLE members DROP CONSTRAINT "FK_28b53062261b996d9c99fa12404";
ALTER TABLE members ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE message_user_mentions DROP CONSTRAINT "FK_b831eb18ceebd28976239b1e2f8";
ALTER TABLE message_user_mentions ALTER COLUMN "usersId" TYPE int8 USING "usersId"::int8;
ALTER TABLE messages DROP CONSTRAINT "FK_05535bc695e9f7ee104616459d3";
ALTER TABLE messages ALTER COLUMN author_id TYPE int8 USING author_id::int8;
ALTER TABLE messages DROP CONSTRAINT "FK_b0525304f2262b7014245351c76";
ALTER TABLE messages ALTER COLUMN member_id TYPE int8 USING member_id::int8;
ALTER TABLE notes DROP CONSTRAINT "FK_23e08e5b4481711d573e1abecdc";
ALTER TABLE notes ALTER COLUMN target_id TYPE int8 USING target_id::int8;
ALTER TABLE notes DROP CONSTRAINT "FK_f9e103f8ae67cb1787063597925";
ALTER TABLE notes ALTER COLUMN owner_id TYPE int8 USING owner_id::int8;
ALTER TABLE read_states DROP CONSTRAINT "FK_195f92e4dd1254a4e348c043763";
ALTER TABLE read_states ALTER COLUMN user_id TYPE int8 USING user_id::int8;
ALTER TABLE recipients DROP CONSTRAINT "FK_6157e8b6ba4e6e3089616481fe2";
ALTER TABLE recipients ALTER COLUMN user_id TYPE int8 USING user_id::int8;
ALTER TABLE relationships DROP CONSTRAINT "FK_9af4194bab1250b1c584ae4f1d7";
ALTER TABLE relationships ALTER COLUMN from_id TYPE int8 USING from_id::int8;
ALTER TABLE relationships DROP CONSTRAINT "FK_9c7f6b98a9843b76dce1b0c878b";
ALTER TABLE relationships ALTER COLUMN to_id TYPE int8 USING to_id::int8;
ALTER TABLE security_keys DROP CONSTRAINT "FK_24c97d0771cafedce6d7163eaad";
ALTER TABLE security_keys ALTER COLUMN user_id TYPE int8 USING user_id::int8;
ALTER TABLE sessions DROP CONSTRAINT "FK_085d540d9f418cfbdc7bd55bb19";
ALTER TABLE sessions ALTER COLUMN user_id TYPE int8 USING user_id::int8;
ALTER TABLE stickers DROP CONSTRAINT "FK_8f4ee73f2bb2325ff980502e158";
ALTER TABLE stickers ALTER COLUMN user_id TYPE int8 USING user_id::int8;
ALTER TABLE stream_sessions DROP CONSTRAINT "FK_13ae5c29aff4d0890c54179511a";
ALTER TABLE stream_sessions ALTER COLUMN user_id TYPE int8 USING user_id::int8;
ALTER TABLE streams DROP CONSTRAINT "FK_1b566f9b54d1cda271da53ac82f";
ALTER TABLE streams ALTER COLUMN owner_id TYPE int8 USING owner_id::int8;
ALTER TABLE team_members DROP CONSTRAINT "FK_c2bf4967c8c2a6b845dadfbf3d4";
ALTER TABLE team_members ALTER COLUMN user_id TYPE int8 USING user_id::int8;
ALTER TABLE teams DROP CONSTRAINT "FK_13f00abf7cb6096c43ecaf8c108";
ALTER TABLE teams ALTER COLUMN owner_user_id TYPE int8 USING owner_user_id::int8;
ALTER TABLE templates DROP CONSTRAINT "FK_d7374b7f8f5fbfdececa4fb62e1";
ALTER TABLE templates ALTER COLUMN creator_id TYPE int8 USING creator_id::int8;
ALTER TABLE user_settings_protos DROP CONSTRAINT "FK_8ff3d1961a48b693810c9f99853";
ALTER TABLE user_settings_protos ALTER COLUMN user_id TYPE int8 USING user_id::int8;
ALTER TABLE voice_states DROP CONSTRAINT "FK_5fe1d5f931a67e85039c640001b";
ALTER TABLE voice_states ALTER COLUMN user_id TYPE int8 USING user_id::int8;
ALTER TABLE webhooks DROP CONSTRAINT "FK_0d523f6f997c86e052c49b1455f";
ALTER TABLE webhooks ALTER COLUMN user_id TYPE int8 USING user_id::int8;
ALTER TABLE users ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE public.applications ADD CONSTRAINT "FK_2ce5a55796fe4c2f77ece57a647" FOREIGN KEY (bot_user_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.applications ADD CONSTRAINT "FK_e57508958bf92b9d9d25231b5e8" FOREIGN KEY (owner_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.audit_logs ADD CONSTRAINT "FK_3cd01cd3ae7aab010310d96ac8e" FOREIGN KEY (target_id) REFERENCES users(id);
ALTER TABLE public.audit_logs ADD CONSTRAINT "FK_bd2726fd31b35443f2245b93ba0" FOREIGN KEY (user_id) REFERENCES users(id);
ALTER TABLE public.automod_rules ADD CONSTRAINT "FK_12d3d60b961393d310429c062b7" FOREIGN KEY (creator_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.backup_codes ADD CONSTRAINT "FK_70066ea80d2f4b871beda32633b" FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.bans ADD CONSTRAINT "FK_07ad88c86d1f290d46748410d58" FOREIGN KEY (executor_id) REFERENCES users(id);
ALTER TABLE public.bans ADD CONSTRAINT "FK_5999e8e449f80a236ff72023559" FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.channels ADD CONSTRAINT "FK_3873ed438575cce703ecff4fc7b" FOREIGN KEY (owner_id) REFERENCES users(id);
ALTER TABLE public.cloud_attachments ADD CONSTRAINT "FK_8bf8cc8767e48cb482ff644fce6" FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE SET NULL;
ALTER TABLE public.connected_accounts ADD CONSTRAINT "FK_f47244225a6a1eac04a3463dd90" FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.emojis ADD CONSTRAINT "FK_fa7ddd5f9a214e28ce596548421" FOREIGN KEY (user_id) REFERENCES users(id);
ALTER TABLE public.guilds ADD CONSTRAINT "FK_fc1a451727e3643ca572a3bb394" FOREIGN KEY (owner_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.invites ADD CONSTRAINT "FK_11a0d394f8fc649c19ce5f16b59" FOREIGN KEY (target_user_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.invites ADD CONSTRAINT "FK_15c35422032e0b22b4ada95f48f" FOREIGN KEY (inviter_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.members ADD CONSTRAINT "FK_28b53062261b996d9c99fa12404" FOREIGN KEY (id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.message_user_mentions ADD CONSTRAINT "FK_b831eb18ceebd28976239b1e2f8" FOREIGN KEY ("usersId") REFERENCES users(id) ON UPDATE CASCADE ON DELETE CASCADE;
ALTER TABLE public.messages ADD CONSTRAINT "FK_05535bc695e9f7ee104616459d3" FOREIGN KEY (author_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.messages ADD CONSTRAINT "FK_b0525304f2262b7014245351c76" FOREIGN KEY (member_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.notes ADD CONSTRAINT "FK_23e08e5b4481711d573e1abecdc" FOREIGN KEY (target_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.notes ADD CONSTRAINT "FK_f9e103f8ae67cb1787063597925" FOREIGN KEY (owner_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.read_states ADD CONSTRAINT "FK_195f92e4dd1254a4e348c043763" FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.recipients ADD CONSTRAINT "FK_6157e8b6ba4e6e3089616481fe2" FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.relationships ADD CONSTRAINT "FK_9af4194bab1250b1c584ae4f1d7" FOREIGN KEY (from_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.relationships ADD CONSTRAINT "FK_9c7f6b98a9843b76dce1b0c878b" FOREIGN KEY (to_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.security_keys ADD CONSTRAINT "FK_24c97d0771cafedce6d7163eaad" FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.sessions ADD CONSTRAINT "FK_085d540d9f418cfbdc7bd55bb19" FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.stickers ADD CONSTRAINT "FK_8f4ee73f2bb2325ff980502e158" FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.stream_sessions ADD CONSTRAINT "FK_13ae5c29aff4d0890c54179511a" FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.streams ADD CONSTRAINT "FK_1b566f9b54d1cda271da53ac82f" FOREIGN KEY (owner_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.team_members ADD CONSTRAINT "FK_c2bf4967c8c2a6b845dadfbf3d4" FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.teams ADD CONSTRAINT "FK_13f00abf7cb6096c43ecaf8c108" FOREIGN KEY (owner_user_id) REFERENCES users(id);
ALTER TABLE public.templates ADD CONSTRAINT "FK_d7374b7f8f5fbfdececa4fb62e1" FOREIGN KEY (creator_id) REFERENCES users(id);
ALTER TABLE public.user_settings_protos ADD CONSTRAINT "FK_8ff3d1961a48b693810c9f99853" FOREIGN KEY (user_id) REFERENCES users(id);
ALTER TABLE public.voice_states ADD CONSTRAINT "FK_5fe1d5f931a67e85039c640001b" FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE;
ALTER TABLE public.webhooks ADD CONSTRAINT "FK_0d523f6f997c86e052c49b1455f" FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE;
INSERT INTO public.migrations (timestamp,name) VALUES (1776178642012,'Int8PrimaryKeysUsers1776178642012');

-- migration Int8PrimaryKeysWebhooks1776178642013
ALTER TABLE messages DROP CONSTRAINT "FK_f83c04bcf1df4e5c0e7a52ed348";
ALTER TABLE messages ALTER COLUMN webhook_id TYPE int8 USING webhook_id::int8;
ALTER TABLE webhooks ALTER COLUMN id TYPE int8 USING id::int8;
ALTER TABLE public.messages ADD CONSTRAINT "FK_f83c04bcf1df4e5c0e7a52ed348" FOREIGN KEY (webhook_id) REFERENCES webhooks(id);
INSERT INTO public.migrations (timestamp,name) VALUES (1776178642013,'Int8PrimaryKeysWebhooks1776178642013');

-- migration JsonbForJsonColumns1776204936000
ALTER TABLE application_commands ALTER COLUMN options SET DEFAULT '[]'::jsonb;
ALTER TABLE application_commands ALTER COLUMN contexts TYPE jsonb USING contexts::jsonb;
ALTER TABLE application_commands ALTER COLUMN description_localizations TYPE jsonb USING description_localizations::jsonb;
ALTER TABLE application_commands ALTER COLUMN integration_types TYPE jsonb USING integration_types::jsonb;
ALTER TABLE application_commands ALTER COLUMN options TYPE jsonb USING options::jsonb;
ALTER TABLE application_commands ALTER COLUMN permissions TYPE jsonb USING permissions::jsonb;
ALTER TABLE applications ALTER COLUMN "type" TYPE jsonb USING "type"::jsonb;
ALTER TABLE applications ALTER COLUMN install_params TYPE jsonb USING install_params::jsonb;
ALTER TABLE audit_logs ALTER COLUMN changes TYPE jsonb USING changes::jsonb;
ALTER TABLE audit_logs ALTER COLUMN options TYPE jsonb USING options::jsonb;
ALTER TABLE automod_rules ALTER COLUMN actions TYPE jsonb USING actions::jsonb;
ALTER TABLE automod_rules ALTER COLUMN trigger_metadata TYPE jsonb USING trigger_metadata::jsonb;
ALTER TABLE categories ALTER COLUMN localizations TYPE jsonb USING localizations::jsonb;
ALTER TABLE channels ALTER COLUMN permission_overwrites TYPE jsonb USING permission_overwrites::jsonb;
ALTER TABLE channels ALTER COLUMN thread_metadata TYPE jsonb USING thread_metadata::jsonb;
ALTER TABLE connected_accounts ALTER COLUMN metadata TYPE jsonb USING metadata::jsonb;
ALTER TABLE connected_accounts ALTER COLUMN token_data TYPE jsonb USING token_data::jsonb;
ALTER TABLE embed_cache ALTER COLUMN embed TYPE jsonb USING embed::jsonb;
ALTER TABLE embed_cache ALTER COLUMN embeds TYPE jsonb USING embeds::jsonb;
ALTER TABLE guilds ALTER COLUMN welcome_screen TYPE jsonb USING welcome_screen::jsonb;
ALTER TABLE members ALTER COLUMN avatar_decoration_data TYPE jsonb USING avatar_decoration_data::jsonb;
ALTER TABLE members ALTER COLUMN collectibles TYPE jsonb USING collectibles::jsonb;
ALTER TABLE members ALTER COLUMN display_name_styles TYPE jsonb USING display_name_styles::jsonb;
ALTER TABLE members ALTER COLUMN settings TYPE jsonb USING settings::jsonb;
ALTER TABLE messages ALTER COLUMN message_snapshots SET DEFAULT '[]'::jsonb;
ALTER TABLE messages ALTER COLUMN activity TYPE jsonb USING activity::jsonb;
ALTER TABLE messages ALTER COLUMN components TYPE jsonb USING components::jsonb;
ALTER TABLE messages ALTER COLUMN embeds TYPE jsonb USING embeds::jsonb;
ALTER TABLE messages ALTER COLUMN interaction TYPE jsonb USING interaction::jsonb;
ALTER TABLE messages ALTER COLUMN interaction_metadata TYPE jsonb USING interaction_metadata::jsonb;
ALTER TABLE messages ALTER COLUMN message_reference TYPE jsonb USING message_reference::jsonb;
ALTER TABLE messages ALTER COLUMN message_snapshots TYPE jsonb USING message_snapshots::jsonb;
ALTER TABLE messages ALTER COLUMN poll TYPE jsonb USING poll::jsonb;
ALTER TABLE messages ALTER COLUMN reactions TYPE jsonb USING reactions::jsonb;
ALTER TABLE roles ALTER COLUMN colors TYPE jsonb USING colors::jsonb;
ALTER TABLE roles ALTER COLUMN tags TYPE jsonb USING tags::jsonb;
ALTER TABLE sessions ALTER COLUMN activities SET DEFAULT '[]'::jsonb;
ALTER TABLE sessions ALTER COLUMN activities TYPE jsonb USING activities::jsonb;
ALTER TABLE sessions ALTER COLUMN client_info TYPE jsonb USING client_info::jsonb;
ALTER TABLE sessions ALTER COLUMN client_status TYPE jsonb USING client_status::jsonb;
ALTER TABLE sessions ALTER COLUMN last_seen_location_info TYPE jsonb USING last_seen_location_info::jsonb;
ALTER TABLE templates ALTER COLUMN serialized_source_guild TYPE jsonb USING serialized_source_guild::jsonb;
ALTER TABLE thread_members ALTER COLUMN mute_config TYPE jsonb USING mute_config::jsonb;
ALTER TABLE user_settings ALTER COLUMN custom_status TYPE jsonb USING custom_status::jsonb;
ALTER TABLE user_settings ALTER COLUMN friend_source_flags TYPE jsonb USING friend_source_flags::jsonb;
ALTER TABLE user_settings ALTER COLUMN guild_folders TYPE jsonb USING guild_folders::jsonb;
ALTER TABLE user_settings ALTER COLUMN guild_positions TYPE jsonb USING guild_positions::jsonb;
ALTER TABLE user_settings ALTER COLUMN restricted_guilds TYPE jsonb USING restricted_guilds::jsonb;
ALTER TABLE users ALTER COLUMN avatar_decoration_data TYPE jsonb USING avatar_decoration_data::jsonb;
ALTER TABLE users ALTER COLUMN collectibles TYPE jsonb USING collectibles::jsonb;
ALTER TABLE users ALTER COLUMN data TYPE jsonb USING data::jsonb;
ALTER TABLE users ALTER COLUMN display_name_styles TYPE jsonb USING display_name_styles::jsonb;
ALTER TABLE users ALTER COLUMN primary_guild TYPE jsonb USING primary_guild::jsonb;
INSERT INTO public.migrations (timestamp,name) VALUES (1776204936000,'JsonbForJsonColumns1776204936000');

-- migration DontStoreAttachmentUrls1776270346000
ALTER TABLE attachments ADD channel_id int8 NULL;
ALTER TABLE attachments ADD CONSTRAINT attachments_channels_fk FOREIGN KEY (channel_id) REFERENCES public.channels(id) ON DELETE CASCADE;
UPDATE attachments att SET channel_id = (SELECT channel_id FROM messages WHERE id = att.message_id) WHERE message_id IS NOT NULL;
ALTER TABLE attachments DROP COLUMN url;
ALTER TABLE attachments DROP COLUMN proxy_url;
INSERT INTO public.migrations (timestamp,name) VALUES (1776270346000,'DontStoreAttachmentUrls1776270346000');

-- migration Int8Fixes1776283923000
ALTER TABLE application_commands ALTER COLUMN "version" SET DEFAULT 0::int8;
ALTER TABLE application_commands ALTER COLUMN application_id TYPE int8 USING application_id::int8;
ALTER TABLE application_commands ADD CONSTRAINT application_commands_applications_fk FOREIGN KEY (application_id) REFERENCES applications(id) ON DELETE CASCADE;
ALTER TABLE application_commands ALTER COLUMN version TYPE int8 USING version::int8;
ALTER TABLE automod_rules ALTER COLUMN guild_id TYPE int8 USING guild_id::int8;
ALTER TABLE automod_rules ADD CONSTRAINT automod_rules_guilds_fk FOREIGN KEY (guild_id) REFERENCES guilds(id) ON DELETE CASCADE;
ALTER TABLE channels ALTER COLUMN last_message_id TYPE int8 USING last_message_id::int8;
ALTER TABLE guilds ALTER COLUMN primary_category_id TYPE int8 USING primary_category_id::int8;
ALTER TABLE guilds ADD CONSTRAINT guilds_categories_fk FOREIGN KEY (primary_category_id) REFERENCES categories(id) ON DELETE SET NULL;
ALTER TABLE instance_bans ALTER COLUMN user_id TYPE int8 USING user_id::int8;
ALTER TABLE members ALTER COLUMN last_message_id TYPE int8 USING last_message_id::int8;
UPDATE read_states SET last_message_id = NULL WHERE last_message_id = 'null' OR last_message_id = 'undefined' OR last_message_id ~ 'fake';
ALTER TABLE read_states ALTER COLUMN last_message_id TYPE int8 USING last_message_id::int8;
ALTER TABLE read_states ALTER COLUMN last_acked_id TYPE int8 USING last_acked_id::int8;
ALTER TABLE security_settings ALTER COLUMN guild_id TYPE int8 USING guild_id::int8;
ALTER TABLE security_settings ALTER COLUMN channel_id TYPE int8 USING channel_id::int8;
ALTER TABLE tags ALTER COLUMN emoji_id TYPE int8 USING emoji_id::int8;
INSERT INTO public.migrations (timestamp,name) VALUES (1776283923000,'Int8Fixes1776283923000');

-- migration GuildChannelOrderingAsArray1776450647000
UPDATE guilds SET channel_ordering = REPLACE(channel_ordering, '"', '') WHERE channel_ordering ~ '"';
UPDATE guilds SET channel_ordering = REPLACE(channel_ordering, '[', '') WHERE channel_ordering ~ '\[';
UPDATE guilds SET channel_ordering = REPLACE(channel_ordering, ']', '') WHERE channel_ordering ~ '\]';
ALTER TABLE guilds ALTER COLUMN channel_ordering TYPE int8[] USING string_to_array(channel_ordering, ',')::int8[];
INSERT INTO public.migrations (timestamp,name) VALUES (1776450647000,'GuildChannelOrderingAsArray1776450647000');

-- migration AllSimpleArraysToPgArrays1776450647001
UPDATE applications SET redirect_uris = REPLACE(redirect_uris, '"', '') WHERE redirect_uris ~ '"';
UPDATE applications SET redirect_uris = REPLACE(redirect_uris, '[', '') WHERE redirect_uris ~ '\[';
UPDATE applications SET redirect_uris = REPLACE(redirect_uris, ']', '') WHERE redirect_uris ~ '\]';
ALTER TABLE applications ALTER COLUMN redirect_uris TYPE varchar[] USING string_to_array(redirect_uris, ',')::varchar[];
UPDATE applications SET tags = REPLACE(tags, '"', '') WHERE tags ~ '"';
UPDATE applications SET tags = REPLACE(tags, '[', '') WHERE tags ~ '\[';
UPDATE applications SET tags = REPLACE(tags, ']', '') WHERE tags ~ '\]';
ALTER TABLE applications ALTER COLUMN tags TYPE varchar[] USING string_to_array(tags, ',')::varchar[];
UPDATE automod_rules SET exempt_channels = REPLACE(exempt_channels, '"', '') WHERE exempt_channels ~ '"';
UPDATE automod_rules SET exempt_channels = REPLACE(exempt_channels, '[', '') WHERE exempt_channels ~ '\[';
UPDATE automod_rules SET exempt_channels = REPLACE(exempt_channels, ']', '') WHERE exempt_channels ~ '\]';
ALTER TABLE automod_rules ALTER COLUMN exempt_channels TYPE int8[] USING string_to_array(exempt_channels, ',')::int8[];
UPDATE automod_rules SET exempt_roles = REPLACE(exempt_roles, '"', '') WHERE exempt_roles ~ '"';
UPDATE automod_rules SET exempt_roles = REPLACE(exempt_roles, '[', '') WHERE exempt_roles ~ '\[';
UPDATE automod_rules SET exempt_roles = REPLACE(exempt_roles, ']', '') WHERE exempt_roles ~ '\]';
ALTER TABLE automod_rules ALTER COLUMN exempt_roles TYPE int8[] USING string_to_array(exempt_roles, ',')::int8[];
UPDATE connected_accounts SET integrations = REPLACE(integrations, '"', '') WHERE integrations ~ '"';
UPDATE connected_accounts SET integrations = REPLACE(integrations, '[', '') WHERE integrations ~ '\[';
UPDATE connected_accounts SET integrations = REPLACE(integrations, ']', '') WHERE integrations ~ '\]';
ALTER TABLE connected_accounts ALTER COLUMN integrations TYPE varchar[] USING string_to_array(integrations, ',')::varchar[];
UPDATE emojis SET roles = REPLACE(roles, '"', '') WHERE roles ~ '"';
UPDATE emojis SET roles = REPLACE(roles, '[', '') WHERE roles ~ '\[';
UPDATE emojis SET roles = REPLACE(roles, ']', '') WHERE roles ~ '\]';
ALTER TABLE emojis ALTER COLUMN roles TYPE int8[] USING string_to_array(roles, ',')::int8[];
UPDATE emojis SET groups = REPLACE(groups, '"', '') WHERE groups ~ '"';
UPDATE emojis SET groups = REPLACE(groups, '[', '') WHERE groups ~ '\[';
UPDATE emojis SET groups = REPLACE(groups, ']', '') WHERE groups ~ '\]';
ALTER TABLE emojis ALTER COLUMN groups TYPE int8[] USING string_to_array(groups, ',')::int8[];
UPDATE guilds SET features = REPLACE(features, '"', '') WHERE features ~ '"';
UPDATE guilds SET features = REPLACE(features, '[', '') WHERE features ~ '\[';
UPDATE guilds SET features = REPLACE(features, ']', '') WHERE features ~ '\]';
ALTER TABLE guilds ALTER COLUMN features TYPE varchar[] USING string_to_array(features, ',')::varchar[];
UPDATE members SET theme_colors = REPLACE(theme_colors, '"', '') WHERE theme_colors ~ '"';
UPDATE members SET theme_colors = REPLACE(theme_colors, '[', '') WHERE theme_colors ~ '\[';
UPDATE members SET theme_colors = REPLACE(theme_colors, ']', '') WHERE theme_colors ~ '\]';
ALTER TABLE members ALTER COLUMN theme_colors TYPE int4[] USING string_to_array(theme_colors, ',')::int4[];
UPDATE team_members SET permissions = REPLACE(permissions, '"', '') WHERE permissions ~ '"';
UPDATE team_members SET permissions = REPLACE(permissions, '[', '') WHERE permissions ~ '\[';
UPDATE team_members SET permissions = REPLACE(permissions, ']', '') WHERE permissions ~ '\]';
ALTER TABLE team_members ALTER COLUMN permissions TYPE varchar[] USING string_to_array(permissions, ',')::varchar[];
UPDATE users SET theme_colors = REPLACE(theme_colors, '"', '') WHERE theme_colors ~ '"';
UPDATE users SET theme_colors = REPLACE(theme_colors, '[', '') WHERE theme_colors ~ '\[';
UPDATE users SET theme_colors = REPLACE(theme_colors, ']', '') WHERE theme_colors ~ '\]';
ALTER TABLE users ALTER COLUMN theme_colors TYPE int4[] USING string_to_array(theme_colors, ',')::int4[];
UPDATE users SET fingerprints = REPLACE(fingerprints, '"', '') WHERE fingerprints ~ '"';
UPDATE users SET fingerprints = REPLACE(fingerprints, '[', '') WHERE fingerprints ~ '\[';
UPDATE users SET fingerprints = REPLACE(fingerprints, ']', '') WHERE fingerprints ~ '\]';
ALTER TABLE users ALTER COLUMN fingerprints TYPE varchar[] USING string_to_array(fingerprints, ',')::varchar[];
UPDATE users SET badge_ids = REPLACE(badge_ids, '"', '') WHERE badge_ids ~ '"';
UPDATE users SET badge_ids = REPLACE(badge_ids, '[', '') WHERE badge_ids ~ '\[';
UPDATE users SET badge_ids = REPLACE(badge_ids, ']', '') WHERE badge_ids ~ '\]';
ALTER TABLE users ALTER COLUMN badge_ids TYPE int8[] USING string_to_array(badge_ids, ',')::int8[];
INSERT INTO public.migrations (timestamp,name) VALUES (1776450647001,'AllSimpleArraysToPgArrays1776450647001');

-- migration ApplicationEmojis1782839999040
ALTER TABLE "emojis" ADD "application_id" bigint;
ALTER TABLE "emojis" DROP CONSTRAINT "FK_4b988e0db89d94cebcf07f598cc";
ALTER TABLE "emojis" ALTER COLUMN "guild_id" DROP NOT NULL;
ALTER TABLE "emojis" ADD CONSTRAINT "FK_emoji_guild_id" FOREIGN KEY ("guild_id") REFERENCES "guilds"("id") ON DELETE CASCADE ON UPDATE NO ACTION;
ALTER TABLE "emojis" ADD CONSTRAINT "FK_emoji_application_id" FOREIGN KEY ("application_id") REFERENCES "applications"("id") ON DELETE CASCADE ON UPDATE NO ACTION;
INSERT INTO public.migrations (timestamp,name) VALUES (1782839999040,'ApplicationEmojis1782839999040');

-- migration MoreInt8Fixes1782925307187
ALTER TABLE application_commands ALTER COLUMN guild_id TYPE int8 USING guild_id::int8;
ALTER TABLE application_commands ALTER COLUMN name_localizations TYPE jsonb USING name_localizations::jsonb;
ALTER TABLE badges ALTER COLUMN id TYPE character varying USING id::character varying;
ALTER TABLE categories ALTER COLUMN id TYPE int4 USING id::int4;
INSERT INTO public.migrations (timestamp,name) VALUES (1782925307187,'MoreInt8Fixes1782925307187');

-- migration NameConstraints1782925307188
ALTER TABLE "instance_bans" RENAME CONSTRAINT "FK_0b02d18d0d830f160c921192a30" TO "FK_origin_instance_ban_id";
ALTER TABLE "applications" RENAME CONSTRAINT "FK_2ce5a55796fe4c2f77ece57a647" TO "FK_application_bot_user_id";
ALTER TABLE "applications" RENAME CONSTRAINT "FK_a36ed02953077f408d0f3ebc424" TO "FK_application_team_id";
ALTER TABLE "applications" RENAME CONSTRAINT "FK_e57508958bf92b9d9d25231b5e8" TO "FK_application_owner_id";
ALTER TABLE "applications" RENAME CONSTRAINT "FK_e5bf78cdbbe9ba91062d74c5aba" TO "FK_application_guild_id";
ALTER TABLE "attachments" RENAME CONSTRAINT "FK_623e10eec51ada466c5038979e3" TO "FK_attachment_message_id";
ALTER TABLE "attachments" RENAME CONSTRAINT "attachments_channels_fk" TO "FK_attachment_channel_id";
ALTER TABLE "audit_logs" RENAME CONSTRAINT "FK_3cd01cd3ae7aab010310d96ac8e" TO "FK_audit_log_target_user_id";
ALTER TABLE "audit_logs" RENAME CONSTRAINT "FK_bd2726fd31b35443f2245b93ba0" TO "FK_audit_log_source_user_id";
ALTER TABLE "automod_rules" RENAME CONSTRAINT "FK_12d3d60b961393d310429c062b7" TO "FK_automod_rule_creator_id";
ALTER TABLE "automod_rules" RENAME CONSTRAINT "automod_rules_guilds_fk" TO "FK_automod_rule_guild_id";
ALTER TABLE "bans" RENAME CONSTRAINT "FK_07ad88c86d1f290d46748410d58" TO "FK_ban_executor_id";
ALTER TABLE "bans" RENAME CONSTRAINT "FK_5999e8e449f80a236ff72023559" TO "FK_ban_user_id";
ALTER TABLE "bans" RENAME CONSTRAINT "FK_9d3ab7dd180ebdd245cdb66ecad" TO "FK_ban_guild_id";
ALTER TABLE "channels" RENAME CONSTRAINT "FK_3274522d14af40540b1a883fc80" TO "FK_channel_parent_id";
ALTER TABLE "channels" RENAME CONSTRAINT "FK_3873ed438575cce703ecff4fc7b" TO "FK_channel_owner_id";
ALTER TABLE "channels" RENAME CONSTRAINT "FK_c253dafe5f3a03ec00cd8fb4581" TO "FK_channel_guild_id";
ALTER TABLE "cloud_attachments" RENAME CONSTRAINT "FK_8bf8cc8767e48cb482ff644fce6" TO "FK_cloud_attachment_user_id";
ALTER TABLE "cloud_attachments" RENAME CONSTRAINT "FK_998d5fe91008ba5b09e1322104c" TO "FK_cloud_attachment_channel_id";
ALTER TABLE "connected_accounts" RENAME CONSTRAINT "FK_f47244225a6a1eac04a3463dd90" TO "FK_connected_account_user_id";
ALTER TABLE "emojis" RENAME CONSTRAINT "FK_fa7ddd5f9a214e28ce596548421" TO "FK_emoji_user_id";
ALTER TABLE "guilds" RENAME CONSTRAINT "FK_8d450b016dc8bec35f36729e4b0" TO "FK_guild_public_updates_channel_id";
ALTER TABLE "guilds" RENAME CONSTRAINT "FK_95828668aa333460582e0ca6396" TO "FK_guild_rules_channel_id";
ALTER TABLE "guilds" RENAME CONSTRAINT "FK_9d1d665379eefde7876a17afa99" TO "FK_guild_widget_channel_id";
ALTER TABLE "guilds" RENAME CONSTRAINT "FK_cfc3d3ad260f8121c95b31a1fce" TO "FK_guild_system_channel_id";
ALTER TABLE "guilds" RENAME CONSTRAINT "FK_e2a2f873a64a5cf62526de42325" TO "FK_guild_template_id";
ALTER TABLE "guilds" RENAME CONSTRAINT "FK_f591a66b8019d87b0fe6c12dad6" TO "FK_guild_afk_channel_id";
ALTER TABLE "guilds" RENAME CONSTRAINT "FK_fc1a451727e3643ca572a3bb394" TO "FK_guild_owner_id";
ALTER TABLE "guilds" RENAME CONSTRAINT "guilds_categories_fk" TO "FK_guild_primary_category_id";
ALTER TABLE "invites" RENAME CONSTRAINT "FK_11a0d394f8fc649c19ce5f16b59" TO "FK_invite_target_user_id";
ALTER TABLE "invites" RENAME CONSTRAINT "FK_15c35422032e0b22b4ada95f48f" TO "FK_invite_inviter_id";
ALTER TABLE "invites" RENAME CONSTRAINT "FK_3f4939aa1461e8af57fea3fb05d" TO "FK_invite_guild_id";
ALTER TABLE "invites" RENAME CONSTRAINT "FK_6a15b051fe5050aa00a4b9ff0f6" TO "FK_invite_channel_id";
ALTER TABLE "member_roles" RENAME CONSTRAINT "FK_5d7ddc8a5f9c167f548625e772e" TO "FK_member_role_member_index";
ALTER TABLE "member_roles" RENAME CONSTRAINT "FK_e9080e7a7997a0170026d5139c1" TO "FK_member_role_role_id";
ALTER TABLE "members" RENAME CONSTRAINT "FK_16aceddd5b89825b8ed6029ad1c" TO "FK_member_guild_id";
ALTER TABLE "members" RENAME CONSTRAINT "FK_28b53062261b996d9c99fa12404" TO "FK_member_user_id";
ALTER TABLE "message_channel_mentions" RENAME CONSTRAINT "FK_2a27102ecd1d81b4582a4360921" TO "FK_message_channel_mention_message_id";
ALTER TABLE "message_channel_mentions" RENAME CONSTRAINT "FK_bdb8c09e1464cabf62105bf4b9d" TO "FK_message_channel_mention_channel_id";
ALTER TABLE "message_role_mentions" RENAME CONSTRAINT "FK_a8242cf535337a490b0feaea0b4" TO "FK_message_role_mention_message_id";
ALTER TABLE "message_role_mentions" RENAME CONSTRAINT "FK_29d63eb1a458200851bc37d074b" TO "FK_message_role_mention_role_id";
ALTER TABLE "message_stickers" RENAME CONSTRAINT "FK_40bb6f23e7cc133292e92829d28" TO "FK_message_stickers_message_id";
ALTER TABLE "message_stickers" RENAME CONSTRAINT "FK_e22a70819d07659c7a71c112a1f" TO "FK_message_stickers_sticker_id";
ALTER TABLE "message_user_mentions" RENAME CONSTRAINT "FK_a343387fc560ef378760681c236" TO "FK_message_user_mentions_message_id";
ALTER TABLE "message_user_mentions" RENAME CONSTRAINT "FK_b831eb18ceebd28976239b1e2f8" TO "FK_message_user_mentions_user_id";
ALTER TABLE "messages" RENAME CONSTRAINT "FK_05535bc695e9f7ee104616459d3" TO "FK_message_author_id";
ALTER TABLE "messages" RENAME CONSTRAINT "FK_5d3ec1cb962de6488637fd779d6" TO "FK_message_application_id";
ALTER TABLE "messages" RENAME CONSTRAINT "FK_61a92bb65b302a76d9c1fcd3174" TO "FK_message_message_reference_id";
ALTER TABLE "messages" RENAME CONSTRAINT "FK_86b9109b155eb70c0a2ca3b4b6d" TO "FK_message_channel_id";
ALTER TABLE "messages" RENAME CONSTRAINT "FK_b0525304f2262b7014245351c76" TO "FK_message_member_id";
ALTER TABLE "messages" RENAME CONSTRAINT "FK_b193588441b085352a4c0109423" TO "FK_message_guild_id";
ALTER TABLE "messages" RENAME CONSTRAINT "FK_bb3af7f695d50083e6523290d41" TO "FK_message_thread_id";
ALTER TABLE "messages" RENAME CONSTRAINT "FK_f83c04bcf1df4e5c0e7a52ed348" TO "FK_message_webhook_id";
ALTER TABLE "notes" RENAME CONSTRAINT "FK_23e08e5b4481711d573e1abecdc" TO "FK_note_target_id";
ALTER TABLE "notes" RENAME CONSTRAINT "FK_f9e103f8ae67cb1787063597925" TO "FK_note_owner_id";
ALTER TABLE "read_states" RENAME CONSTRAINT "FK_195f92e4dd1254a4e348c043763" TO "FK_read_state_user_id";
ALTER TABLE "read_states" RENAME CONSTRAINT "FK_40da2fca4e0eaf7a23b5bfc5d34" TO "FK_read_state_channel_id";
ALTER TABLE "recipients" RENAME CONSTRAINT "FK_2f18ee1ba667f233ae86c0ea60e" TO "FK_recipient_channel_id";
ALTER TABLE "recipients" RENAME CONSTRAINT "FK_6157e8b6ba4e6e3089616481fe2" TO "FK_recipient_user_id";
ALTER TABLE "relationships" RENAME CONSTRAINT "FK_9af4194bab1250b1c584ae4f1d7" TO "FK_relationship_from_id";
ALTER TABLE "relationships" RENAME CONSTRAINT "FK_9c7f6b98a9843b76dce1b0c878b" TO "FK_relationship_to_id";
ALTER TABLE "roles" RENAME CONSTRAINT "FK_c32c1ab1c4dc7dcb0278c4b1b8b" TO "FK_role_guild_id";
ALTER TABLE "security_keys" RENAME CONSTRAINT "FK_24c97d0771cafedce6d7163eaad" TO "FK_security_key_user_id";
ALTER TABLE "sessions" RENAME CONSTRAINT "FK_085d540d9f418cfbdc7bd55bb19" TO "FK_session_user_id";
ALTER TABLE "sticker_packs" RENAME CONSTRAINT "FK_448fafba4355ee1c837bbc865f1" TO "FK_sticker_pack_cover_sticker_id";
ALTER TABLE "stickers" RENAME CONSTRAINT "FK_193d551d852aca5347ef5c9f205" TO "FK_sticker_guild_id";
ALTER TABLE "stickers" RENAME CONSTRAINT "FK_8f4ee73f2bb2325ff980502e158" TO "FK_sticker_user_id";
ALTER TABLE "stickers" RENAME CONSTRAINT "FK_e7cfa5cefa6661b3fb8fda8ce69" TO "FK_sticker_pack_id";
ALTER TABLE "stream_sessions" RENAME CONSTRAINT "FK_13ae5c29aff4d0890c54179511a" TO "FK_stream_session_user_id";
ALTER TABLE "stream_sessions" RENAME CONSTRAINT "FK_8b5a028a34dae9ee54af37c9c32" TO "FK_stream_session_stream_id";
ALTER TABLE "streams" RENAME CONSTRAINT "FK_1b566f9b54d1cda271da53ac82f" TO "FK_stream_owner_id";
ALTER TABLE "streams" RENAME CONSTRAINT "FK_5101f0cded27ff0aae78fc4eed7" TO "FK_stream_channel_id";
ALTER TABLE "tags" RENAME CONSTRAINT "FK_2e2df07f6dacc12e1932b361fe4" TO "FK_tag_channel_id";
ALTER TABLE "team_members" RENAME CONSTRAINT "FK_c2bf4967c8c2a6b845dadfbf3d4" TO "FK_team_member_user_id";
ALTER TABLE "team_members" RENAME CONSTRAINT "FK_fdad7d5768277e60c40e01cdcea" TO "FK_team_member_team_id";
ALTER TABLE "teams" RENAME CONSTRAINT "FK_13f00abf7cb6096c43ecaf8c108" TO "FK_team_owner_user_id";
ALTER TABLE "templates" RENAME CONSTRAINT "FK_445d00eaaea0e60a017a5ed0c11" TO "FK_template_source_guild_id";
ALTER TABLE "templates" RENAME CONSTRAINT "FK_d7374b7f8f5fbfdececa4fb62e1" TO "FK_template_creator_id";
ALTER TABLE "thread_members" RENAME CONSTRAINT "FK_4721015b4e24ad29da55dbd2de0" TO "FK_thread_member_member_index";
ALTER TABLE "thread_members" RENAME CONSTRAINT "FK_cf20e37d71b0e1bf1ab633861c8" TO "FK_thread_member_channel_id";
ALTER TABLE "user_settings_protos" RENAME CONSTRAINT "FK_8ff3d1961a48b693810c9f99853" TO "FK_user_settings_proto_user_id";
ALTER TABLE "users" RENAME CONSTRAINT "FK_0c14beb78d8c5ccba66072adbc7" TO "FK_user_settings_index";
ALTER TABLE "voice_states" RENAME CONSTRAINT "FK_03779ef216d4b0358470d9cb748" TO "FK_voice_state_guild_id";
ALTER TABLE "voice_states" RENAME CONSTRAINT "FK_5fe1d5f931a67e85039c640001b" TO "FK_voice_state_user_id";
ALTER TABLE "voice_states" RENAME CONSTRAINT "FK_9f8d389866b40b6657edd026dd4" TO "FK_voice_state_channel_id";
ALTER TABLE "webhooks" RENAME CONSTRAINT "FK_0d523f6f997c86e052c49b1455f" TO "FK_webhook_user_id";
ALTER TABLE "webhooks" RENAME CONSTRAINT "FK_3a285f4f49c40e0706d3018bc9f" TO "FK_webhook_source_guild_id";
ALTER TABLE "webhooks" RENAME CONSTRAINT "FK_4495b7032a33c6b8b605d030398" TO "FK_webhook_source_channel_id";
ALTER TABLE "webhooks" RENAME CONSTRAINT "FK_487a7af59d189f744fe394368fc" TO "FK_webhook_guild_id";
ALTER TABLE "webhooks" RENAME CONSTRAINT "FK_c3e5305461931763b56aa905f1c" TO "FK_webhook_application_id";
ALTER TABLE "webhooks" RENAME CONSTRAINT "FK_df528cf77e82f8032230e7e37d8" TO "FK_webhook_channel_id";
ALTER TABLE "backup_codes" RENAME CONSTRAINT "FK_70066ea80d2f4b871beda32633b" TO "FK_backup_code_user_id";
INSERT INTO public.migrations (timestamp,name) VALUES (1782925307188,'NameConstraints1782925307188');

-- migration NameIndexes1782925307189
ALTER INDEX "instance_bans_fingerprint_idx" RENAME TO "IDX_instance_ban_fingerprint";
ALTER INDEX "instance_bans_ip_address_idx" RENAME TO "IDX_instance_ban_ip_address";
ALTER INDEX "instance_bans_user_id_idx" RENAME TO "IDX_instance_ban_user_id";
INSERT INTO public.migrations (timestamp,name) VALUES (1782925307189,'NameIndexes1782925307189');

-- migration NameJoinTableColumns1782925307190
ALTER TABLE message_channel_mentions RENAME COLUMN "messagesId" TO "message_id";
ALTER TABLE message_channel_mentions RENAME COLUMN "channelsId" TO "channel_id";
ALTER TABLE message_role_mentions RENAME COLUMN "messagesId" TO "message_id";
ALTER TABLE message_role_mentions RENAME COLUMN "rolesId" TO "role_id";
ALTER TABLE message_stickers RENAME COLUMN "messagesId" TO "message_id";
ALTER TABLE message_stickers RENAME COLUMN "stickersId" TO "sticker_id";
ALTER TABLE message_user_mentions RENAME COLUMN "messagesId" TO "message_id";
ALTER TABLE message_user_mentions RENAME COLUMN "usersId" TO "user_id";
INSERT INTO public.migrations (timestamp,name) VALUES (1782925307190,'NameJoinTableColumns1782925307190');

-- migration ReconcileTypeormModels1783086174271
ALTER TABLE "application_commands" DROP CONSTRAINT "application_commands_applications_fk";
ALTER TABLE "automod_rules" DROP CONSTRAINT "FK_automod_rule_guild_id";
ALTER TABLE "webhooks" DROP CONSTRAINT "FK_webhook_application_id";
ALTER TABLE "thread_members" DROP CONSTRAINT "FK_thread_member_member_index";
ALTER TABLE "guilds" DROP CONSTRAINT "FK_guild_primary_category_id";
ALTER TABLE "guilds" DROP CONSTRAINT "FK_guild_owner_id";
ALTER TABLE "message_user_mentions" DROP CONSTRAINT "FK_message_user_mentions_user_id";
ALTER TABLE "message_user_mentions" DROP CONSTRAINT "FK_message_user_mentions_message_id";
ALTER TABLE "message_role_mentions" DROP CONSTRAINT "FK_message_role_mention_role_id";
ALTER TABLE "message_role_mentions" DROP CONSTRAINT "FK_message_role_mention_message_id";
ALTER TABLE "message_channel_mentions" DROP CONSTRAINT "FK_message_channel_mention_channel_id";
ALTER TABLE "message_channel_mentions" DROP CONSTRAINT "FK_message_channel_mention_message_id";
DROP INDEX "public"."IDX_a343387fc560ef378760681c23";
DROP INDEX "public"."IDX_b831eb18ceebd28976239b1e2f";
DROP INDEX "public"."IDX_a8242cf535337a490b0feaea0b";
DROP INDEX "public"."IDX_29d63eb1a458200851bc37d074";
DROP INDEX "public"."IDX_bdb8c09e1464cabf62105bf4b9";
DROP INDEX "public"."IDX_2a27102ecd1d81b4582a436092";
DROP INDEX "public"."IDX_40bb6f23e7cc133292e92829d2";
DROP INDEX "public"."IDX_e22a70819d07659c7a71c112a1";
CREATE TABLE "report_menus" ("id" bigint NOT NULL, "type" integer NOT NULL, "variant" character varying NOT NULL, "isCurrent" boolean NOT NULL, "inherits" character varying, "content" jsonb NOT NULL, CONSTRAINT "PK_1b5d649a189d57579d558ace79f" PRIMARY KEY ("id"));
ALTER TABLE "embed_cache" ALTER COLUMN "created_at" SET NOT NULL;
ALTER TABLE "security_settings" DROP COLUMN "allowed_algorithms";
ALTER TABLE "security_settings" ADD "allowed_algorithms" character varying array NOT NULL;
ALTER TABLE "applications" DROP CONSTRAINT "FK_application_owner_id";
ALTER TABLE "applications" ALTER COLUMN "owner_id" SET NOT NULL;
CREATE INDEX "IDX_972e8e013af7698f8aa8bc3fc8" ON "message_user_mentions"  ("message_id");
CREATE INDEX "IDX_16395c9069e88c5f93cd658e9a" ON "message_user_mentions"  ("user_id");
CREATE INDEX "IDX_30114cbe788f0affbd8b8bf1f1" ON "message_role_mentions"  ("message_id");
CREATE INDEX "IDX_ce866308ad8ddf9b6abce06b33" ON "message_role_mentions"  ("role_id");
CREATE INDEX "IDX_900f52a6d0f53bdcb2e9079017" ON "message_channel_mentions"  ("message_id");
CREATE INDEX "IDX_32f530caa79d0e7d295eb59f62" ON "message_channel_mentions"  ("channel_id");
CREATE INDEX "IDX_724f8b11056c706429933bdf87" ON "message_stickers"  ("message_id");
CREATE INDEX "IDX_2b34e1145cafb79c6c5c193d12" ON "message_stickers"  ("sticker_id");
ALTER TABLE "webhooks" ADD CONSTRAINT "FK_webhook_application_id" FOREIGN KEY ("application_id") REFERENCES "applications"("id") ON DELETE CASCADE ON UPDATE NO ACTION;
ALTER TABLE "thread_members" ADD CONSTRAINT "FK_thread_member_member_id" FOREIGN KEY ("member_idx") REFERENCES "members"("index") ON DELETE CASCADE ON UPDATE NO ACTION;
ALTER TABLE "guilds" ADD CONSTRAINT "FK_guild_owner_id" FOREIGN KEY ("owner_id") REFERENCES "users"("id") ON DELETE NO ACTION ON UPDATE NO ACTION;
ALTER TABLE "applications" ADD CONSTRAINT "FK_application_owner_id" FOREIGN KEY ("owner_id") REFERENCES "users"("id") ON DELETE CASCADE ON UPDATE NO ACTION;
ALTER TABLE "message_user_mentions" ADD CONSTRAINT "FK_message_mentions_message_id" FOREIGN KEY ("message_id") REFERENCES "messages"("id") ON DELETE CASCADE ON UPDATE CASCADE;
ALTER TABLE "message_user_mentions" ADD CONSTRAINT "FK_message_mentions_user_id" FOREIGN KEY ("user_id") REFERENCES "users"("id") ON DELETE CASCADE ON UPDATE CASCADE;
ALTER TABLE "message_role_mentions" ADD CONSTRAINT "FK_message_role_mentions_message_id" FOREIGN KEY ("message_id") REFERENCES "messages"("id") ON DELETE CASCADE ON UPDATE CASCADE;
ALTER TABLE "message_role_mentions" ADD CONSTRAINT "FK_message_role_mentions_role_id" FOREIGN KEY ("role_id") REFERENCES "roles"("id") ON DELETE CASCADE ON UPDATE CASCADE;
ALTER TABLE "message_channel_mentions" ADD CONSTRAINT "FK_message_channel_mentions_message_id" FOREIGN KEY ("message_id") REFERENCES "messages"("id") ON DELETE CASCADE ON UPDATE CASCADE;
ALTER TABLE "message_channel_mentions" ADD CONSTRAINT "FK_message_channel_mentions_channel_id" FOREIGN KEY ("channel_id") REFERENCES "channels"("id") ON DELETE CASCADE ON UPDATE CASCADE;
INSERT INTO public.migrations (timestamp,name) VALUES (1783086174271,'ReconcileTypeormModels1783086174271');

-- migration ReconcileTypeormModels1783086517091
ALTER TABLE "application_commands" ALTER COLUMN "version" SET DEFAULT 0;
INSERT INTO public.migrations (timestamp,name) VALUES (1783086517091,'ReconcileTypeormModels1783086517091');

-- migration Int2CategoryId1786139482251
ALTER TABLE guilds ALTER COLUMN primary_category_id TYPE int2 USING primary_category_id::int2;
CREATE SEQUENCE categories_id_seq AS int2;
ALTER TABLE categories ALTER COLUMN id TYPE int2 USING id::int2;
ALTER TABLE categories ALTER COLUMN id SET NOT NULL;
ALTER TABLE categories ALTER COLUMN id SET DEFAULT nextval('categories_id_seq');
ALTER SEQUENCE categories_id_seq OWNED BY categories.id;
INSERT INTO public.migrations (timestamp,name) VALUES (1786139482251,'Int2CategoryId1786139482251');

-- migration AttachmentMetadata1787497429170
ALTER TABLE "attachments" ADD "description" character varying;
ALTER TABLE "attachments" ADD "flags" smallint;
ALTER TABLE "attachments" ADD "content_scan_version" smallint;
ALTER TABLE "attachments" ADD "placeholder_version" smallint;
ALTER TABLE "attachments" ADD "placeholder" character varying;
ALTER TABLE "attachments" ADD "duration_secs" double precision;
ALTER TABLE "attachments" ADD "waveform" character varying;
ALTER TABLE "attachments" ADD "title" character varying;
ALTER TABLE "attachments" ADD "clip_created_at" TIMESTAMP WITH TIME ZONE;
INSERT INTO public.migrations (timestamp,name) VALUES (1787497429170,'AttachmentMetadata1787497429170');

-- migration AuditLogsByGuild1788342958702
ALTER TABLE "audit_logs" ADD "guild_id" character varying;
CREATE INDEX "IDX_audit_log_guild_id" ON "audit_logs"  ("guild_id");
ALTER TABLE "audit_logs" ADD CONSTRAINT "FK_audit_log_guild_id" FOREIGN KEY ("target_id") REFERENCES "guilds"("id") ON DELETE NO ACTION ON UPDATE NO ACTION;
INSERT INTO public.migrations (timestamp,name) VALUES (1788342958702,'AuditLogsByGuild1788342958702');

-- migration RelationshipSpamAndDateMeta1789700696383
ALTER TABLE "relationships" ADD "user_ignored" boolean NOT NULL DEFAULT false;
ALTER TABLE "relationships" ADD "note" character varying;
ALTER TABLE "relationships" ADD "stranger_request" boolean;
ALTER TABLE "relationships" ADD "is_spam_request" boolean;
ALTER TABLE "relationships" ADD "since" TIMESTAMP WITH TIME ZONE;
INSERT INTO public.migrations (timestamp,name) VALUES (1789700696383,'RelationshipSpamAndDateMeta1789700696383');

-- migration AvatarDecorationsInitial1789832735103
ALTER TABLE "users" DROP CONSTRAINT "FK_user_settings_index";
CREATE TABLE "avatar_decorations" ("id" bigint NOT NULL, "asset" character varying NOT NULL, "approved" boolean NOT NULL DEFAULT false, "uploader_id" bigint, "public" boolean NOT NULL DEFAULT false, "allowed_user_ids" bigint array NOT NULL, "allowed_guild_ids" bigint array NOT NULL, "allowed_role_ids" bigint array NOT NULL, CONSTRAINT "PK_17e3f1b6431fe3f3eca9916f3f6" PRIMARY KEY ("id"));
CREATE INDEX "IDX_avatar_decoration_uploader_id" ON "avatar_decorations"  ("uploader_id");
ALTER TABLE "avatar_decorations" ADD CONSTRAINT "FK_avatar_decoration_uploader_id" FOREIGN KEY ("uploader_id") REFERENCES "users"("id") ON DELETE CASCADE ON UPDATE NO ACTION;
INSERT INTO public.migrations (timestamp,name) VALUES (1789832735103,'AvatarDecorationsInitial1789832735103');

-- migration AvatarDecorationsRelation1790152636577
ALTER TABLE "users" ADD "avatar_decoration_id" bigint;
ALTER TABLE "users" ADD CONSTRAINT "UQ_119117c066ad70abbe777d34f40" UNIQUE ("avatar_decoration_id");
ALTER TABLE "users" ADD CONSTRAINT "FK_user_avatar_decoration_id" FOREIGN KEY ("avatar_decoration_id") REFERENCES "avatar_decorations"("id") ON DELETE SET NULL ON UPDATE NO ACTION;
INSERT INTO public.migrations (timestamp,name) VALUES (1790152636577,'AvatarDecorationsRelation1790152636577');

-- migration RoleStickerEmojiGuildIndexes1793720801192
ALTER TABLE "roles" DROP CONSTRAINT "FK_role_guild_id";
ALTER TABLE "roles" ALTER COLUMN "guild_id" SET NOT NULL;
CREATE INDEX "IDX_role_guild_id" ON "roles"  ("guild_id");
CREATE INDEX "IDX_sticker_guild_id" ON "stickers"  ("guild_id") WHERE guild_id IS NOT NULL;
CREATE INDEX "IDX_emoji_guild_id" ON "emojis"  ("guild_id") WHERE guild_id IS NOT NULL;
CREATE INDEX "IDX_channel_guild_id" ON "channels"  ("guild_id") WHERE guild_id IS NOT NULL;
ALTER TABLE "roles" ADD CONSTRAINT "FK_role_guild_id" FOREIGN KEY ("guild_id") REFERENCES "guilds"("id") ON DELETE CASCADE ON UPDATE NO ACTION;
INSERT INTO public.migrations (timestamp,name) VALUES (1793720801192,'RoleStickerEmojiGuildIndexes1793720801192');
