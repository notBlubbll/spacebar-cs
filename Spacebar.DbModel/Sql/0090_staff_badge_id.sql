-- The dashboard's staffBadge.ts ensureStaffBadge owns the fixed badge id "1", while upstream's
-- legacy directory numbers staff "22". 0089 seeded "1" as Nitro; make "1" the staff badge and
-- drop the unused "22" row (users granted "22" keep it in badge_ids but it no longer resolves).
SET NOCOUNT ON;

UPDATE dbo.badges
SET description = N'Discord Staff', icon = N'5e74e9b61934fc1f67c65515d1f7e60d', rarity = 5,
    details = N'Unlocked by being a Discord employee.'
WHERE id = N'1';

DELETE b FROM dbo.badges b
WHERE b.id = N'22'
  AND NOT EXISTS (SELECT 1 FROM dbo.users u CROSS APPLY OPENJSON(u.badge_ids) j WHERE j.value = N'22');
