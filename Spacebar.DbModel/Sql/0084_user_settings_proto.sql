-- Raw wire bytes for the protobuf user settings documents.
-- discord-protos (https://github.com/discord-userdoccers/discord-protos, harvested at
-- acb08a5ff493369b4e76416d202fe23b6cb94811) defines both message types in
-- discord_protos/discord_users/v1/: PreloadedUserSettings.proto (version 1) and
-- FrecencyUserSettings.proto (version 2). The schemas vendored by this server are the
-- discord-protos 1.2.427 copies pinned by spacebarchat/server@fb69198a.
-- dbo.user_settings_protos keeps the JSON document used by READY and the legacy settings
-- route; this table mirrors the same documents as raw protobuf so unknown fields from a
-- newer client survive GET/PATCH /users/@me/settings-proto/{1,2} with application/x-protobuf.
IF OBJECT_ID(N'dbo.user_settings_proto', N'U') IS NULL
CREATE TABLE dbo.[user_settings_proto] (
    [user_id] bigint NOT NULL,
    [version] int NOT NULL,
    [data] varbinary(max) NOT NULL,
    CONSTRAINT [pk_user_settings_proto] PRIMARY KEY ([user_id], [version]),
    CONSTRAINT [fk_user_settings_proto_user_id_raw] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]) ON DELETE CASCADE
);
