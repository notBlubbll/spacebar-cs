// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

// Typed storage-sweep and member-verification tables added by
// Sql/0073_schema_gap_closure.sql. The composite keys mirror the SQL primary keys.
public partial class SpacebarDbContext
{
    public DbSet<StorageInventoryRun> StorageInventoryRuns => Set<StorageInventoryRun>();
    public DbSet<StorageInventoryWork> StorageInventoryWork => Set<StorageInventoryWork>();
    public DbSet<StorageQuotaAccount> StorageQuotaAccounts => Set<StorageQuotaAccount>();
    public DbSet<StorageQuotaObject> StorageQuotaObjects => Set<StorageQuotaObject>();
    public DbSet<StorageQuotaOperation> StorageQuotaOperations => Set<StorageQuotaOperation>();
    public DbSet<GuildMemberVerificationField> GuildMemberVerificationFields => Set<GuildMemberVerificationField>();
    public DbSet<JoinRequestFormResponse> JoinRequestFormResponses => Set<JoinRequestFormResponse>();

    partial void OnModelCreatingSchemaGapClosure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<StorageInventoryRun>().HasKey(x => x.Namespace);
        modelBuilder.Entity<StorageInventoryWork>().HasKey(x => new { x.Namespace, x.Kind, x.Path });
        modelBuilder.Entity<StorageQuotaAccount>().HasKey(x => new { x.Namespace, x.Key });
        modelBuilder.Entity<StorageQuotaObject>().HasKey(x => new { x.Namespace, x.Path });
        modelBuilder.Entity<StorageQuotaOperation>().HasKey(x => new { x.Namespace, x.Id });
        modelBuilder.Entity<GuildMemberVerificationField>().HasKey(x => new { x.GuildId, x.Position });
        modelBuilder.Entity<JoinRequestFormResponse>().HasKey(x => new { x.JoinRequestId, x.Position });

        // These tables carry INSTEAD OF DELETE triggers (0002_delete_actions.sql and later
        // ALTER TRIGGER extensions). Without this annotation EF emits an OUTPUT clause, which
        // SQL Server rejects on a table with enabled triggers; HasTrigger switches it to
        // OUTPUT INTO a table variable.
        modelBuilder.Entity<User>().ToTable("users", "dbo", t => t.HasTrigger("tr_users_delete"));
        modelBuilder.Entity<Channel>().ToTable("channels", "dbo", t => t.HasTrigger("tr_channels_delete"));
        modelBuilder.Entity<Guild>().ToTable("guilds", "dbo", t => t.HasTrigger("tr_guilds_delete"));
        modelBuilder.Entity<Message>().ToTable("messages", "dbo", t => t.HasTrigger("tr_messages_delete"));
        modelBuilder.Entity<AvatarDecoration>().ToTable("avatar_decorations", "dbo", t => t.HasTrigger("tr_avatar_decorations_delete"));
        modelBuilder.Entity<InstanceBan>().ToTable("instance_bans", "dbo", t => t.HasTrigger("tr_instance_bans_delete"));
        // Media-sweep queue producers (Util/Operations/SweepProducers.cs). The same OUTPUT rule
        // applies to any enabled trigger, so these entities need the annotation too.
        modelBuilder.Entity<Attachment>().ToTable("attachments", "dbo", t => t.HasTrigger("trg_attachments_queue_file_delete"));
        modelBuilder.Entity<Member>().ToTable("members", "dbo", t => t.HasTrigger("trg_members_avatar_image_file"));
        modelBuilder.Entity<Role>().ToTable("roles", "dbo", t => t.HasTrigger("trg_roles_icon_image_file"));
        modelBuilder.Entity<Application>().ToTable("applications", "dbo", t => t.HasTrigger("trg_applications_icon_image_file"));
        modelBuilder.Entity<Webhook>().ToTable("webhooks", "dbo", t => t.HasTrigger("trg_webhooks_avatar_image_file"));
        modelBuilder.Entity<GuildScheduledEvent>().ToTable("guild_scheduled_events", "dbo", t => t.HasTrigger("trg_guild_scheduled_events_image_image_file"));
    }
}
