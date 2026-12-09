using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

// Database-first DbContext over the 18 core Spacebar tables. The physical schema
// lives in Database/0001..0006 and is managed outside EF: no EnsureCreated and no
// EF migrations here. Columns are mapped with [Table]/[Column] on the entities;
// only key/value-generation concerns need fluent configuration.
//
// `partial`: entity coverage for the remaining ~45 tables is added by separate,
// per-area partial class files (Data/SpacebarDbContext.*.cs), each contributing its
// own DbSets and its own uniquely-named OnModelCreating hook below. This lets
// independent batches extend the context with zero merge collisions on this file.
public partial class SpacebarDbContext(DbContextOptions<SpacebarDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();

    public DbSet<Guild> Guilds => Set<Guild>();

    public DbSet<Channel> Channels => Set<Channel>();

    public DbSet<Member> Members => Set<Member>();

    public DbSet<Role> Roles => Set<Role>();

    public DbSet<Message> Messages => Set<Message>();

    public DbSet<VoiceState> VoiceStates => Set<VoiceState>();

    public DbSet<Session> Sessions => Set<Session>();

    public DbSet<Invite> Invites => Set<Invite>();

    public DbSet<Emoji> Emojis => Set<Emoji>();

    public DbSet<Sticker> Stickers => Set<Sticker>();

    public DbSet<Webhook> Webhooks => Set<Webhook>();

    public DbSet<Relationship> Relationships => Set<Relationship>();

    public DbSet<Ban> Bans => Set<Ban>();

    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

    public DbSet<SavedMessage> SavedMessages => Set<SavedMessage>();

    public DbSet<ScheduledMessage> ScheduledMessages => Set<ScheduledMessage>();

    public DbSet<SoundboardSound> SoundboardSounds => Set<SoundboardSound>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Exact primary keys from Database/*.sql. None of these tables has a composite
        // PK: dbo.members keys on the sequence-backed [index], dbo.invites on [code],
        // dbo.sessions on [session_id]; every other table on bigint [id]. Composite
        // unique indexes in the schema (e.g. relationships(from_id, to_id),
        // members(id, guild_id)) are deliberately not modeled as keys.
        modelBuilder.Entity<User>().HasKey(u => u.Id);
        modelBuilder.Entity<Guild>().HasKey(g => g.Id);
        modelBuilder.Entity<Channel>().HasKey(c => c.Id);
        modelBuilder.Entity<Member>().HasKey(m => m.Index);
        modelBuilder.Entity<Role>().HasKey(r => r.Id);
        modelBuilder.Entity<Message>().HasKey(m => m.Id);
        modelBuilder.Entity<VoiceState>().HasKey(v => v.Id);
        modelBuilder.Entity<Session>().HasKey(s => s.SessionId);
        modelBuilder.Entity<Invite>().HasKey(i => i.Code);
        modelBuilder.Entity<Emoji>().HasKey(e => e.Id);
        modelBuilder.Entity<Sticker>().HasKey(s => s.Id);
        modelBuilder.Entity<Webhook>().HasKey(w => w.Id);
        modelBuilder.Entity<Relationship>().HasKey(r => r.Id);
        modelBuilder.Entity<Ban>().HasKey(b => b.Id);
        modelBuilder.Entity<AuditLog>().HasKey(a => a.Id);
        modelBuilder.Entity<SavedMessage>().HasKey(s => s.Id);
        modelBuilder.Entity<ScheduledMessage>().HasKey(s => s.Id);
        modelBuilder.Entity<SoundboardSound>().HasKey(s => s.Id);

        // String keys: pin the real column width (nvarchar(850)), otherwise EF would
        // assume nvarchar(450) and compare against the narrower type.
        modelBuilder.Entity<Session>().Property(s => s.SessionId).HasMaxLength(850);
        modelBuilder.Entity<Invite>().Property(i => i.Code).HasMaxLength(850);

        // Snowflake ids are supplied by callers; the tables are not IDENTITY, so EF
        // must never expect DB-generated values for these keys.
        modelBuilder.Entity<User>().Property(u => u.Id).ValueGeneratedNever();
        modelBuilder.Entity<Guild>().Property(g => g.Id).ValueGeneratedNever();
        modelBuilder.Entity<Channel>().Property(c => c.Id).ValueGeneratedNever();
        modelBuilder.Entity<Role>().Property(r => r.Id).ValueGeneratedNever();
        modelBuilder.Entity<Message>().Property(m => m.Id).ValueGeneratedNever();
        modelBuilder.Entity<VoiceState>().Property(v => v.Id).ValueGeneratedNever();
        modelBuilder.Entity<Emoji>().Property(e => e.Id).ValueGeneratedNever();
        modelBuilder.Entity<Sticker>().Property(s => s.Id).ValueGeneratedNever();
        modelBuilder.Entity<Webhook>().Property(w => w.Id).ValueGeneratedNever();
        modelBuilder.Entity<Relationship>().Property(r => r.Id).ValueGeneratedNever();
        modelBuilder.Entity<Ban>().Property(b => b.Id).ValueGeneratedNever();
        modelBuilder.Entity<AuditLog>().Property(a => a.Id).ValueGeneratedNever();
        modelBuilder.Entity<SavedMessage>().Property(s => s.Id).ValueGeneratedNever();
        modelBuilder.Entity<ScheduledMessage>().Property(s => s.Id).ValueGeneratedNever();
        modelBuilder.Entity<SoundboardSound>().Property(s => s.Id).ValueGeneratedNever();

        // members.[index] is filled by the NEXT VALUE FOR default in 0001_schema.sql.
        modelBuilder.Entity<Member>().Property(m => m.Index)
            .ValueGeneratedOnAdd()
            .HasDefaultValueSql("NEXT VALUE FOR dbo.[members_index_seq]");

        // Each partial file below implements exactly one of these hooks with its own
        // DbSets' fluent configuration (keys, max lengths, ValueGeneratedNever). A
        // hook with nothing to configure yet is simply not implemented anywhere —
        // the `partial void` with no body costs nothing and compiles clean.
        OnModelCreatingApplications(modelBuilder);
        OnModelCreatingCommunityAndGuilds(modelBuilder);
        OnModelCreatingSecurity(modelBuilder);
        OnModelCreatingProtocolAndAdmin(modelBuilder);
        OnModelCreatingMediaGatewayAccounts(modelBuilder);
        OnModelCreatingOAuth(modelBuilder);
        OnModelCreatingScheduledEvents(modelBuilder);
        OnModelCreatingStageInstances(modelBuilder);
        OnModelCreatingE2eeRest(modelBuilder);
        OnModelCreatingJoinRequests(modelBuilder);
        // These three hooks shipped (SpacebarDbContext.Onboarding/Push/SpaceHome.cs) without this
        // half of the two-line wiring their own file comments call out as "parent-owned"; without
        // a defining declaration anywhere the implementing partial fails to compile at all
        // (CS0759), which blocked every DbContext build, so the declarations + calls are added here
        // alongside the join-requests wiring rather than left broken.
        OnModelCreatingOnboarding(modelBuilder);
        OnModelCreatingPush(modelBuilder);
        OnModelCreatingSpaceHome(modelBuilder);
        OnModelCreatingCalls(modelBuilder);
        OnModelCreatingAccountsAppsExtra(modelBuilder);
        // Auth remainder (RemoteAuth/auth hardening/username availability) shipped
        // (Data/SpacebarDbContext.AuthRemainder.cs) with its own DbSets; same two-line
        // wiring requirement called out for the other hooks above.
        OnModelCreatingAuthRemainder(modelBuilder);
        // Threads/mentions/avatars/DMs/ignore shipped (Data/SpacebarDbContext.ChatAccountsExtra.cs)
        // with its own DbSets; same two-line wiring requirement called out above.
        OnModelCreatingChatAccountsExtra(modelBuilder);
        // Admin API (automod admin/reports admin/IP bans) shipped (Data/SpacebarDbContext.AdminAutomod.cs)
        // with its own DbSets but needs this call to apply their HasKey/ValueGeneratedNever
        // configuration -- same two-line wiring requirement called out for Onboarding/Push/SpaceHome above.
        OnModelCreatingAdminAutomod(modelBuilder);
        // Admin API (users admin violations/invites/badge-overrides/pride-badges/staff-roles/widgets,
        // instance invites) shipped (Data/SpacebarDbContext.AdminUsersAndConfig.cs) with its own DbSets;
        // same two-line wiring requirement called out above.
        OnModelCreatingAdminUsersAndConfig(modelBuilder);
        // Guild misc profile/discovery side table + embedded activities (EmbeddedActivity/
        // ActivityInstance/ActivityInstanceParticipant) shipped (Data/SpacebarDbContext.GuildMiscActivities.cs)
        // with their own DbSets; same two-line wiring requirement called out above.
        OnModelCreatingGuildMiscActivities(modelBuilder);
        OnModelCreatingSchemaGapClosure(modelBuilder);
        OnModelCreatingSqlClock(modelBuilder);
    }

    partial void OnModelCreatingAccountsAppsExtra(ModelBuilder modelBuilder);
    partial void OnModelCreatingApplications(ModelBuilder modelBuilder);
    partial void OnModelCreatingCommunityAndGuilds(ModelBuilder modelBuilder);
    partial void OnModelCreatingSecurity(ModelBuilder modelBuilder);
    partial void OnModelCreatingProtocolAndAdmin(ModelBuilder modelBuilder);
    partial void OnModelCreatingMediaGatewayAccounts(ModelBuilder modelBuilder);
    partial void OnModelCreatingOAuth(ModelBuilder modelBuilder);
    partial void OnModelCreatingScheduledEvents(ModelBuilder modelBuilder);
    partial void OnModelCreatingStageInstances(ModelBuilder modelBuilder);
    partial void OnModelCreatingOnboarding(ModelBuilder modelBuilder);
    partial void OnModelCreatingPush(ModelBuilder modelBuilder);
    partial void OnModelCreatingSpaceHome(ModelBuilder modelBuilder);
    partial void OnModelCreatingE2eeRest(ModelBuilder modelBuilder);
    partial void OnModelCreatingJoinRequests(ModelBuilder modelBuilder);
    partial void OnModelCreatingCalls(ModelBuilder modelBuilder);
    partial void OnModelCreatingAdminAutomod(ModelBuilder modelBuilder);
    partial void OnModelCreatingAdminUsersAndConfig(ModelBuilder modelBuilder);
    partial void OnModelCreatingAuthRemainder(ModelBuilder modelBuilder);
    partial void OnModelCreatingChatAccountsExtra(ModelBuilder modelBuilder);
    partial void OnModelCreatingGuildMiscActivities(ModelBuilder modelBuilder);
    partial void OnModelCreatingSchemaGapClosure(ModelBuilder modelBuilder);
    partial void OnModelCreatingSqlClock(ModelBuilder modelBuilder);
}
