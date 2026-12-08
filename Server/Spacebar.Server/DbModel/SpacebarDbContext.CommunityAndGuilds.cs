using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<AutomodRule> AutomodRules => Set<AutomodRule>();
    public DbSet<ThreadMember> ThreadMembers => Set<ThreadMember>();
    public DbSet<Tag> Tags => Set<Tag>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Template> Templates => Set<Template>();
    public DbSet<MemberRole> MemberRoles => Set<MemberRole>();

    partial void OnModelCreatingCommunityAndGuilds(ModelBuilder modelBuilder)
    {
        // Exact primary keys from Database/0001_schema.sql. member_roles has a genuine
        // composite PK (index, role_id); thread_members keys on the sequence-backed
        // [index] like members ((id, member_idx) is only a unique index); categories
        // on the sequence-backed smallint [id]; automod_rules/tags/templates on
        // snowflake bigint [id].
        modelBuilder.Entity<AutomodRule>().HasKey(ar => ar.Id);
        modelBuilder.Entity<ThreadMember>().HasKey(tm => tm.Index);
        modelBuilder.Entity<Tag>().HasKey(t => t.Id);
        modelBuilder.Entity<Category>().HasKey(c => c.Id);
        modelBuilder.Entity<Template>().HasKey(tp => tp.Id);
        modelBuilder.Entity<MemberRole>().HasKey(mr => new { mr.Index, mr.RoleId });

        // Snowflake ids are supplied by callers; the tables are not IDENTITY, so EF
        // must never expect DB-generated values for these keys.
        modelBuilder.Entity<AutomodRule>().Property(ar => ar.Id).ValueGeneratedNever();
        modelBuilder.Entity<Tag>().Property(t => t.Id).ValueGeneratedNever();
        modelBuilder.Entity<Template>().Property(tp => tp.Id).ValueGeneratedNever();

        // These keys are filled by the NEXT VALUE FOR defaults in 0001_schema.sql.
        modelBuilder.Entity<ThreadMember>().Property(tm => tm.Index)
            .ValueGeneratedOnAdd()
            .HasDefaultValueSql("NEXT VALUE FOR dbo.[thread_members_index_seq]");
        modelBuilder.Entity<Category>().Property(c => c.Id)
            .ValueGeneratedOnAdd()
            .HasDefaultValueSql("NEXT VALUE FOR dbo.[categories_id_seq]");

        // Pin the real column width of templates.code (nvarchar(850)); otherwise EF
        // would assume nvarchar(450) and compare against the narrower type.
        modelBuilder.Entity<Template>().Property(tp => tp.Code).HasMaxLength(850);
    }
}
