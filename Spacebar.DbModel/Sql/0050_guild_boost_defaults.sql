-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Backfill for guilds created before boost defaults were persisted. discord-oss
-- Guild.applyBoostPerks (src/database/entities/Guild.ts:421) presents every guild as
-- premium tier 3 with at least GuildBoostCount (33) subscriptions and the GuildBoostFeatures
-- set; Guild.createGuild stores those defaults for new rows. Older native rows kept the
-- original all-zero state, so this migration brings them to the same shape.
--
-- Why the backfill is safe:
--  * The WHERE clause only matches rows that still have the old state: premium_tier = 0,
--    premium_subscription_count = 0 (or NULL) and premium_progress_bar_enabled unset/false.
--    A row already written by guild create (tier 3 / count 33) is never touched, so running
--    this file again -- or on a fresh database -- is a no-op.
--  * premium_tier / premium_subscription_count are display metadata; entitlements and
--    boost grants live in their own tables, so no access decision changes.
--  * premium_progress_bar_enabled becomes the upstream Guild entity default (false).
--  * features is merged by value: existing entries keep their order, duplicates collapse,
--    and only boost features that are missing are appended in the canonical order.

DECLARE @boost nvarchar(max) = N'["ANIMATED_BANNER","ANIMATED_ICON","BANNER","INVITE_SPLASH","ROLE_ICONS","VANITY_URL","PREMIUM_TIER_3_OVERRIDE","ENHANCED_ROLE_COLORS","GUILD_TAGS","GUILD_TAGS_BADGE_PACK_PETS","GUILD_TAGS_BADGE_PACK_FLEX","GUILD_TAGS_BADGE_PACK_PLANT","GUILD_TAGS_BADGE_PACK_CREEPY_CRAWLIES","GUILD_THEME"]';

UPDATE g
SET premium_tier = 3,
    premium_subscription_count = 33,
    premium_progress_bar_enabled = 0,
    features = (
        SELECT '[' + STRING_AGG('"' + STRING_ESCAPE(merged.value, 'json') + '"', ',') WITHIN GROUP (ORDER BY merged.ord) + ']'
        FROM (
            SELECT value, MIN(ord) ord FROM (
                SELECT value, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) ord FROM OPENJSON(g.features)
                UNION ALL
                SELECT value, 100000 + [key] FROM OPENJSON(@boost)
            ) terms GROUP BY value
        ) merged
    )
FROM dbo.guilds g
WHERE g.premium_tier = 0
  AND ISNULL(g.premium_subscription_count, 0) = 0
  AND ISNULL(g.premium_progress_bar_enabled, 0) = 0;
GO
