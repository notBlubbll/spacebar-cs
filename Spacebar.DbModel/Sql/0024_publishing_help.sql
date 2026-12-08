-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Admin API + public site pages: publishing (blog, What's New changelogs, site images)
-- and the help centre. Pairs with Admin/AdminPublishing.cs, Admin/AdminHelp.cs,
-- Community/PublicBlog.cs and Community/PublicSupport.cs.
--
-- Column-for-column port of discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577
-- src/database/migration/postgres/1793791846213-BlogAndHelpCentre.ts (blog_categories,
-- blog_posts, help_categories, help_sections, help_articles) and .../1794015820347-Changelogs.ts
-- (changelogs), with the same unique slug indexes and the published-date index.
--
-- Deliberate difference from upstream: the upstream migration also calls
-- seedSiteContent() to insert a default welcome post and a ~20-article help centre
-- (src/database/migration/SiteContentSeed.ts). Those rows describe upstream-specific
-- client behaviour (E2EE DMs, recovery codes, home-screen install) that this port's
-- clients do not implement, so they are not seeded; the tables start empty and staff
-- author content through /api/admin/blog/**, /api/admin/help/** and /api/admin/changelogs.
--
-- Cascade notes. help_articles -> help_sections -> help_categories is one linear chain
-- with a single path between any two tables, so SQL Server accepts ON DELETE CASCADE on
-- both links (this is what makes DELETE /api/admin/help/categories/{id} remove the whole
-- subtree, as the upstream handler does explicitly). blog_posts.category_id is
-- ON DELETE SET NULL, exactly like upstream, so deleting a category keeps its posts.

IF OBJECT_ID(N'dbo.blog_categories', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.blog_categories (
        id bigint NOT NULL CONSTRAINT pk_blog_categories PRIMARY KEY,
        name nvarchar(60) COLLATE Latin1_General_100_BIN2 NOT NULL,
        slug varchar(80) COLLATE Latin1_General_100_BIN2 NOT NULL,
        description nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_blog_categories_description DEFAULT (N''),
        position int NOT NULL CONSTRAINT df_blog_categories_position DEFAULT (0),
        created_at datetime2(6) NOT NULL CONSTRAINT df_blog_categories_created_at DEFAULT (SYSUTCDATETIME())
    );
    CREATE UNIQUE INDEX uq_blog_categories_slug ON dbo.blog_categories(slug);
END;
GO

IF OBJECT_ID(N'dbo.blog_posts', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.blog_posts (
        id bigint NOT NULL CONSTRAINT pk_blog_posts PRIMARY KEY,
        title nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        slug varchar(80) COLLATE Latin1_General_100_BIN2 NOT NULL,
        excerpt nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_blog_posts_excerpt DEFAULT (N''),
        body nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_blog_posts_body DEFAULT (N''),
        cover_image varchar(80) COLLATE Latin1_General_100_BIN2 NULL,
        category_id bigint NULL,
        author_name nvarchar(80) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_blog_posts_author_name DEFAULT (N''),
        published bit NOT NULL CONSTRAINT df_blog_posts_published DEFAULT (0),
        published_at datetime2(6) NULL,
        featured bit NOT NULL CONSTRAINT df_blog_posts_featured DEFAULT (0),
        created_at datetime2(6) NOT NULL CONSTRAINT df_blog_posts_created_at DEFAULT (SYSUTCDATETIME()),
        updated_at datetime2(6) NOT NULL CONSTRAINT df_blog_posts_updated_at DEFAULT (SYSUTCDATETIME()),
        -- Posts outlive their category (upstream: onDelete "SET NULL").
        CONSTRAINT fk_blog_posts_category FOREIGN KEY (category_id) REFERENCES dbo.blog_categories(id) ON DELETE SET NULL
    );
    CREATE UNIQUE INDEX uq_blog_posts_slug ON dbo.blog_posts(slug);
    CREATE INDEX idx_blog_posts_published ON dbo.blog_posts(published, published_at) WHERE published = 1;
    CREATE INDEX idx_blog_posts_category_id ON dbo.blog_posts(category_id) WHERE category_id IS NOT NULL;
END;
GO

-- "What's New" entries the client shows on startup. `date` is a YYYY-MM-DD day, not a
-- timestamp, exactly like upstream (ordered and compared as a string).
IF OBJECT_ID(N'dbo.changelogs', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.changelogs (
        id bigint NOT NULL CONSTRAINT pk_changelogs PRIMARY KEY,
        title nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_changelogs_title DEFAULT (N''),
        [date] varchar(10) COLLATE Latin1_General_100_BIN2 NOT NULL,
        body nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_changelogs_body DEFAULT (N''),
        image varchar(80) COLLATE Latin1_General_100_BIN2 NULL,
        youtube_video_id varchar(16) COLLATE Latin1_General_100_BIN2 NULL,
        published bit NOT NULL CONSTRAINT df_changelogs_published DEFAULT (0),
        show_on_startup bit NOT NULL CONSTRAINT df_changelogs_show_on_startup DEFAULT (1),
        created_at datetime2(6) NOT NULL CONSTRAINT df_changelogs_created_at DEFAULT (SYSUTCDATETIME()),
        updated_at datetime2(6) NOT NULL CONSTRAINT df_changelogs_updated_at DEFAULT (SYSUTCDATETIME()),
        -- A real YYYY-MM-DD calendar day. The shape is checked with LEN and NOT LIKE '%[^0-9-]%' (no
        -- reliance on bracket ranges, which do not behave as ranges under this collation), and the value is
        -- verified by round-tripping it through a date conversion: that rejects 2026-02-30, month 13 and
        -- unpadded dates while accepting a real leap day.
        CONSTRAINT ck_changelogs_date CHECK (LEN([date]) = 10 AND [date] NOT LIKE '%[^0-9-]%'
            AND SUBSTRING([date], 5, 1) = '-' AND SUBSTRING([date], 8, 1) = '-' AND ISDATE([date]) = 1
            AND CONVERT(char(10), CONVERT(date, [date], 23), 23) = [date])
    );
    CREATE INDEX idx_changelogs_published ON dbo.changelogs(published, [date]) WHERE published = 1;
END;
GO

IF OBJECT_ID(N'dbo.help_categories', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.help_categories (
        id bigint NOT NULL CONSTRAINT pk_help_categories PRIMARY KEY,
        name nvarchar(80) COLLATE Latin1_General_100_BIN2 NOT NULL,
        slug varchar(80) COLLATE Latin1_General_100_BIN2 NOT NULL,
        description nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_help_categories_description DEFAULT (N''),
        icon nvarchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_help_categories_icon DEFAULT (N''),
        icon_image varchar(80) COLLATE Latin1_General_100_BIN2 NULL,
        position int NOT NULL CONSTRAINT df_help_categories_position DEFAULT (0)
    );
    CREATE UNIQUE INDEX uq_help_categories_slug ON dbo.help_categories(slug);
END;
GO

IF OBJECT_ID(N'dbo.help_sections', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.help_sections (
        id bigint NOT NULL CONSTRAINT pk_help_sections PRIMARY KEY,
        category_id bigint NOT NULL,
        name nvarchar(120) COLLATE Latin1_General_100_BIN2 NOT NULL,
        position int NOT NULL CONSTRAINT df_help_sections_position DEFAULT (0),
        CONSTRAINT fk_help_sections_category FOREIGN KEY (category_id) REFERENCES dbo.help_categories(id) ON DELETE CASCADE
    );
    CREATE INDEX idx_help_sections_category_id ON dbo.help_sections(category_id);
END;
GO

IF OBJECT_ID(N'dbo.help_articles', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.help_articles (
        id bigint NOT NULL CONSTRAINT pk_help_articles PRIMARY KEY,
        section_id bigint NOT NULL,
        title nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        slug varchar(80) COLLATE Latin1_General_100_BIN2 NOT NULL,
        body nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_help_articles_body DEFAULT (N''),
        position int NOT NULL CONSTRAINT df_help_articles_position DEFAULT (0),
        published bit NOT NULL CONSTRAINT df_help_articles_published DEFAULT (0),
        promoted bit NOT NULL CONSTRAINT df_help_articles_promoted DEFAULT (0),
        helpful_yes int NOT NULL CONSTRAINT df_help_articles_helpful_yes DEFAULT (0),
        helpful_no int NOT NULL CONSTRAINT df_help_articles_helpful_no DEFAULT (0),
        created_at datetime2(6) NOT NULL CONSTRAINT df_help_articles_created_at DEFAULT (SYSUTCDATETIME()),
        updated_at datetime2(6) NOT NULL CONSTRAINT df_help_articles_updated_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT fk_help_articles_section FOREIGN KEY (section_id) REFERENCES dbo.help_sections(id) ON DELETE CASCADE
    );
    CREATE UNIQUE INDEX uq_help_articles_slug ON dbo.help_articles(slug);
    CREATE INDEX idx_help_articles_section_id ON dbo.help_articles(section_id);
END;
GO

-- Per-voter counter behind POST /support/articles/{slug}/vote's 30-votes-per-hour limit
-- (upstream routes_toplevel/support.ts uses RateLimit.reserve("help-vote:<hashIp>", ...)). This port has no
-- shared RateLimit table, so the counter gets its own small table. [key] is a SHA-256 of the already-hashed
-- client address and the current hour: no address is stored here. Rows are only ever written when a vote is
-- admitted, and hours older than the live window are pruned on the next admitted vote.
IF OBJECT_ID(N'dbo.help_vote_limits', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.help_vote_limits (
        [key] varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT pk_help_vote_limits PRIMARY KEY,
        [count] int NOT NULL CONSTRAINT df_help_vote_limits_count DEFAULT (0),
        updated_at datetime2(6) NOT NULL CONSTRAINT df_help_vote_limits_updated_at DEFAULT (SYSUTCDATETIME())
    );
END;
GO
