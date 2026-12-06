using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<CloudAttachment> CloudAttachments => Set<CloudAttachment>();

    public DbSet<Attachment> Attachments => Set<Attachment>();

    public DbSet<ConnectionConfig> ConnectionConfigs => Set<ConnectionConfig>();

    public DbSet<UserSettingsProto> UserSettingsProtos => Set<UserSettingsProto>();

    public DbSet<RateLimit> RateLimits => Set<RateLimit>();

    public DbSet<BackupCode> BackupCodes => Set<BackupCode>();

    public DbSet<SecurityKey> SecurityKeys => Set<SecurityKey>();

    public DbSet<SecuritySetting> SecuritySettings => Set<SecuritySetting>();

    public DbSet<Note> Notes => Set<Note>();

    public DbSet<UserSetting> UserSettings => Set<UserSetting>();

    public DbSet<ValidRegistrationToken> ValidRegistrationTokens => Set<ValidRegistrationToken>();

    public DbSet<MessageRoleMention> MessageRoleMentions => Set<MessageRoleMention>();

    public DbSet<MessageUserMention> MessageUserMentions => Set<MessageUserMention>();

    public DbSet<MessageChannelMention> MessageChannelMentions => Set<MessageChannelMention>();

    public DbSet<MessageSticker> MessageStickers => Set<MessageSticker>();

    public DbSet<ReadState> ReadStates => Set<ReadState>();

    public DbSet<Recipient> Recipients => Set<Recipient>();

    public DbSet<EmbedCache> EmbedCaches => Set<EmbedCache>();

    public DbSet<StickerPack> StickerPacks => Set<StickerPack>();

    public DbSet<StreamSession> StreamSessions => Set<StreamSession>();

    public DbSet<VoiceStream> VoiceStreams => Set<VoiceStream>();

    public DbSet<ReportMenu> ReportMenus => Set<ReportMenu>();

    public DbSet<ClientRelease> ClientReleases => Set<ClientRelease>();

    public DbSet<InstanceBan> InstanceBans => Set<InstanceBan>();

    partial void OnModelCreatingMediaGatewayAccounts(ModelBuilder modelBuilder)
    {
        // Exact primary keys from Database/0001_schema.sql. Every table here has a
        // declared PK: snowflake/foreign bigint [id] or [user_id], two NONCLUSTERED
        // nvarchar(850) string keys (connection_config.[key],
        // valid_registration_tokens.[token]) and the sequence-backed user_settings.
        // [index]. Four message-auxiliary junction tables have genuine composite
        // PKs; no table here is keyless.
        modelBuilder.Entity<CloudAttachment>().HasKey(c => c.Id);
        modelBuilder.Entity<Attachment>().HasKey(a => a.Id);
        modelBuilder.Entity<UserSettingsProto>().HasKey(u => u.UserId);
        modelBuilder.Entity<RateLimit>().HasKey(r => r.Id);
        modelBuilder.Entity<BackupCode>().HasKey(b => b.Id);
        modelBuilder.Entity<SecurityKey>().HasKey(k => k.Id);
        modelBuilder.Entity<SecuritySetting>().HasKey(s => s.Id);
        modelBuilder.Entity<Note>().HasKey(n => n.Id);
        modelBuilder.Entity<ReadState>().HasKey(r => r.Id);
        modelBuilder.Entity<Recipient>().HasKey(r => r.Id);
        modelBuilder.Entity<EmbedCache>().HasKey(e => e.Id);
        modelBuilder.Entity<StickerPack>().HasKey(sp => sp.Id);
        modelBuilder.Entity<StreamSession>().HasKey(ss => ss.Id);
        modelBuilder.Entity<VoiceStream>().HasKey(vs => vs.Id);
        modelBuilder.Entity<ReportMenu>().HasKey(rm => rm.Id);
        modelBuilder.Entity<ClientRelease>().HasKey(cr => cr.Id);
        modelBuilder.Entity<InstanceBan>().HasKey(ib => ib.Id);
        modelBuilder.Entity<MessageRoleMention>().HasKey(mrm => new { mrm.MessageId, mrm.RoleId });
        modelBuilder.Entity<MessageUserMention>().HasKey(mum => new { mum.MessageId, mum.UserId });
        modelBuilder.Entity<MessageChannelMention>().HasKey(mcm => new { mcm.MessageId, mcm.ChannelId });
        modelBuilder.Entity<MessageSticker>().HasKey(ms => new { ms.MessageId, ms.StickerId });

        // These three keys were missing: EF validates the WHOLE model on first use of
        // the DbContext (not just the entity types a request happens to touch), so an
        // unkeyed entity type anywhere in this file throws for every request, not only
        // ones that read connection_config/valid_registration_tokens/user_settings.
        modelBuilder.Entity<ConnectionConfig>().HasKey(c => c.Key);
        modelBuilder.Entity<ValidRegistrationToken>().HasKey(v => v.Token);
        modelBuilder.Entity<UserSetting>().HasKey(u => u.Index);

        // String keys: pin the real column width (nvarchar(850)), otherwise EF would
        // assume nvarchar(450) and compare against the narrower type.
        modelBuilder.Entity<ConnectionConfig>().Property(c => c.Key).HasMaxLength(850);
        modelBuilder.Entity<ValidRegistrationToken>().Property(v => v.Token).HasMaxLength(850);

        // Snowflake/foreign bigint keys are supplied by callers; none of these tables
        // is IDENTITY, so EF must never expect DB-generated values for these keys.
        modelBuilder.Entity<CloudAttachment>().Property(c => c.Id).ValueGeneratedNever();
        modelBuilder.Entity<Attachment>().Property(a => a.Id).ValueGeneratedNever();
        modelBuilder.Entity<UserSettingsProto>().Property(u => u.UserId).ValueGeneratedNever();
        modelBuilder.Entity<RateLimit>().Property(r => r.Id).ValueGeneratedNever();
        modelBuilder.Entity<BackupCode>().Property(b => b.Id).ValueGeneratedNever();
        modelBuilder.Entity<SecurityKey>().Property(k => k.Id).ValueGeneratedNever();
        modelBuilder.Entity<SecuritySetting>().Property(s => s.Id).ValueGeneratedNever();
        modelBuilder.Entity<Note>().Property(n => n.Id).ValueGeneratedNever();
        modelBuilder.Entity<ReadState>().Property(r => r.Id).ValueGeneratedNever();
        modelBuilder.Entity<Recipient>().Property(r => r.Id).ValueGeneratedNever();
        modelBuilder.Entity<EmbedCache>().Property(e => e.Id).ValueGeneratedNever();
        modelBuilder.Entity<StickerPack>().Property(sp => sp.Id).ValueGeneratedNever();
        modelBuilder.Entity<StreamSession>().Property(ss => ss.Id).ValueGeneratedNever();
        modelBuilder.Entity<VoiceStream>().Property(vs => vs.Id).ValueGeneratedNever();
        modelBuilder.Entity<ReportMenu>().Property(rm => rm.Id).ValueGeneratedNever();
        modelBuilder.Entity<ClientRelease>().Property(cr => cr.Id).ValueGeneratedNever();
        modelBuilder.Entity<InstanceBan>().Property(ib => ib.Id).ValueGeneratedNever();

        // user_settings.[index] is filled by the NEXT VALUE FOR default in
        // 0001_schema.sql, mirroring the members.[index] treatment.
        modelBuilder.Entity<UserSetting>().Property(us => us.Index)
            .ValueGeneratedOnAdd()
            .HasDefaultValueSql("NEXT VALUE FOR dbo.[user_settings_index_seq]");
    }
}
