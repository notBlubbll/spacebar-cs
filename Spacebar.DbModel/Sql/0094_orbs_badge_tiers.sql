-- The Orbs badge is tiered; the client walks the following directory ids after 16.
-- Tiers share the spare Orbs art bundled with the instance.

IF NOT EXISTS (SELECT 1 FROM dbo.badges WHERE id=N'17')
INSERT INTO dbo.badges (id, description, icon, rarity, link)
VALUES (N'17', N'Spend 1,000 Orbs in the Shop.', N'2ba85e8026a8614b640c2837bcdfe21b', 2, NULL);
GO
IF NOT EXISTS (SELECT 1 FROM dbo.badges WHERE id=N'18')
INSERT INTO dbo.badges (id, description, icon, rarity, link)
VALUES (N'18', N'Spend 10,000 Orbs in the Shop.', N'2ba85e8026a8614b640c2837bcdfe21b', 3, NULL);
GO
IF NOT EXISTS (SELECT 1 FROM dbo.badges WHERE id=N'19')
INSERT INTO dbo.badges (id, description, icon, rarity, link)
VALUES (N'19', N'Spend 50,000 Orbs in the Shop.', N'2ba85e8026a8614b640c2837bcdfe21b', 4, NULL);
GO
IF NOT EXISTS (SELECT 1 FROM dbo.badges WHERE id=N'20')
INSERT INTO dbo.badges (id, description, icon, rarity, link)
VALUES (N'20', N'Spend 250,000 Orbs in the Shop.', N'2ba85e8026a8614b640c2837bcdfe21b', 5, NULL);
GO
