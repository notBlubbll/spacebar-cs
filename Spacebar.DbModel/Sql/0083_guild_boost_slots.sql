-- Guild Boost slots and their applications. A slot is the user's Boost allowance (Nitro grants
-- one per premium tier, two for full Nitro); guild_id/subscription_id are set while the slot boosts
-- a server. discord-oss has no table for this yet, so the shape follows the client's
-- USER_GUILD_BOOST_SLOTS reads: id, subscription_id, premium_guild_subscription, canceled,
-- cooldown_ends_at.
IF OBJECT_ID(N'dbo.guild_boost_slots', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.guild_boost_slots (
        id bigint NOT NULL CONSTRAINT pk_guild_boost_slots PRIMARY KEY,
        user_id bigint NOT NULL,
        slot_index int NOT NULL,
        subscription_id bigint NULL,
        guild_id bigint NULL,
        canceled bit NOT NULL CONSTRAINT df_guild_boost_slots_canceled DEFAULT (0),
        cooldown_ends_at datetime2(6) NULL,
        created_at datetime2(6) NOT NULL CONSTRAINT df_guild_boost_slots_created DEFAULT (SYSUTCDATETIME())
    );
    CREATE INDEX ix_guild_boost_slots_user ON dbo.guild_boost_slots (user_id, slot_index);
    CREATE INDEX ix_guild_boost_slots_guild ON dbo.guild_boost_slots (guild_id) WHERE guild_id IS NOT NULL;
END
GO
