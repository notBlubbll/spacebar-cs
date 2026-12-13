-- Badge directory ids are 32-bit numbers in the client model. Give the Orbs Apprentice badge the
-- fixed directory id 16 (upstream ORBS_BADGE_ID) and repoint owners away from its snowflake id.
SET NOCOUNT ON;

IF NOT EXISTS (SELECT 1 FROM dbo.badges WHERE id = N'16')
    INSERT INTO dbo.badges (id, description, icon, rarity, details)
    VALUES (N'16', N'Orbs Apprentice', N'83d8a1eb09a8d64e59233eec5d4d5c2d', 1, N'Go to Orbs Shop and unlock this badge.');

DECLARE @old nvarchar(850) = (SELECT TOP 1 id FROM dbo.badges WHERE icon = N'83d8a1eb09a8d64e59233eec5d4d5c2d' AND id <> N'16');
IF @old IS NOT NULL
BEGIN
    UPDATE u
    SET badge_ids = (
        SELECT '[' + STRING_AGG('"' + CASE WHEN j.value = @old THEN N'16' ELSE j.value END + '"', ',') + ']'
        FROM OPENJSON(u.badge_ids) j)
    FROM dbo.users u
    WHERE EXISTS (SELECT 1 FROM OPENJSON(u.badge_ids) j WHERE j.value = @old);
    DELETE FROM dbo.badges WHERE id = @old;
END
