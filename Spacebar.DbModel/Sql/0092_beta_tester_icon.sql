-- Badge art is fetched from the CDN route, which only resolves 32-hex icon ids (bundled or
-- upstream). Point the Beta Tester badge at the bundled 32-hex copy instead of its name.
SET NOCOUNT ON;

UPDATE dbo.badges SET icon = N'd5c22b3287cb52733f2c72aeb0a958f1' WHERE id = N'12';
