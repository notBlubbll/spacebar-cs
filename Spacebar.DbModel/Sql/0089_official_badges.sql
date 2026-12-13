-- Official Discord badge directory (the public-flag legacy badges plus Nitro and Beta Tester),
-- matching upstream's LEGACY_BADGES catalog and its stable directory ids. Icons are the official
-- badge-icon ids; the CDN route serves them from assets/badge-icons or the upstream cache.
SET NOCOUNT ON;

INSERT INTO dbo.badges (id, description, icon, link, rarity, details)
SELECT v.id, v.description, v.icon, NULL, v.rarity, v.details
FROM (VALUES
    (N'1',  N'Nitro',                        N'2ba85e8026a8614b640c2837bcdfe21b', 3, N'Unlocked by subscribing to Nitro.'),
    (N'2',  N'Discord Partner',              N'3f9748e53446a137a052f3454e2de41e', 5, N'Unlocked by being a member of the Partner Program.'),
    (N'3',  N'Moderator Programs Alumni',    N'fee1624003e2fee35cb398e125dc479b', 5, N'Unlocked by completing the Moderator Program.'),
    (N'4',  N'HypeSquad Events',             N'bf01d1073931f921909045f3a39fd264', 5, N'Unlocked by helping at IRL events.'),
    (N'5',  N'HypeSquad Bravery',            N'8a88d63823d8a71cd5e390baa45efa02', 2, N'Unlocked by joining HypeSquad Bravery.'),
    (N'6',  N'HypeSquad Brilliance',         N'011940fd013da3f7fb926e4a1cd2e618', 2, N'Unlocked by joining HypeSquad Brilliance.'),
    (N'7',  N'HypeSquad Balance',            N'3aa41de486fa12454c3761e8e223442e', 2, N'Unlocked by joining HypeSquad Balance.'),
    (N'8',  N'Bug Hunter',                   N'2717692c7dca7289b35297368a940dd0', 5, N'Unlocked by being a valued bug hunter.'),
    (N'9',  N'Golden Bug Hunter',            N'848f79194d4be5ff5f81505cbd0ce1e6', 5, N'Unlocked by being an acclaimed bug hunter.'),
    (N'10', N'Early Verified Bot Developer', N'6df5892e0f35b051f8b61eace34f4967', 5, N'Unlocked by creating a verified bot before 19 August 2020.'),
    (N'11', N'Early Supporter',              N'7060786766c9c840eb3019e725d2b358', 5, N'Unlocked by subscribing to Nitro before 11 October 2018.'),
    (N'12', N'Beta Tester',                  N'beta_tester', 3, N'Unlocked by testing beta builds.'),
    (N'22', N'Discord Staff',                N'5e74e9b61934fc1f67c65515d1f7e60d', 5, N'Unlocked by being a Discord employee.')
) AS v(id, description, icon, rarity, details)
WHERE NOT EXISTS (SELECT 1 FROM dbo.badges b WHERE b.id = v.id);
