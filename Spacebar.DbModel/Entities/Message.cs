using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.messages (Database/0001_schema.sql).
[Table("messages", Schema = "dbo")]
public class Message
{
    [Column("id")]
    public long Id { get; set; }

    [Column("channel_id")]
    public long? ChannelId { get; set; }

    [Column("guild_id")]
    public long? GuildId { get; set; }

    [Column("author_id")]
    public long? AuthorId { get; set; }

    [Column("member_id")]
    public long? MemberId { get; set; }

    [Column("webhook_id")]
    public long? WebhookId { get; set; }

    [Column("application_id")]
    public long? ApplicationId { get; set; }

    [Column("content")]
    public string? Content { get; set; }

    [Column("timestamp")]
    public DateTime Timestamp { get; set; }

    [Column("edited_timestamp")]
    public DateTime? EditedTimestamp { get; set; }

    [Column("tts")]
    public bool? Tts { get; set; }

    [Column("mention_everyone")]
    public bool? MentionEveryone { get; set; }

    [Column("embeds")]
    public string Embeds { get; set; } = string.Empty;

    [Column("reactions")]
    public string Reactions { get; set; } = string.Empty;

    [Column("nonce")]
    public string? Nonce { get; set; }

    [Column("type")]
    public int Type { get; set; }

    [Column("activity")]
    public string? Activity { get; set; }

    [Column("message_reference")]
    public string? MessageReference { get; set; }

    [Column("interaction")]
    public string? Interaction { get; set; }

    [Column("components")]
    public string? Components { get; set; }

    [Column("message_reference_id")]
    public long? MessageReferenceId { get; set; }

    [Column("flags")]
    public int Flags { get; set; }

    [Column("poll")]
    public string? Poll { get; set; }

    [Column("username")]
    public string? Username { get; set; }

    [Column("avatar")]
    public string? Avatar { get; set; }

    [Column("pinned_at")]
    public DateTime? PinnedAt { get; set; }

    [Column("interaction_metadata")]
    public string? InteractionMetadata { get; set; }

    [Column("message_snapshots")]
    public string MessageSnapshots { get; set; } = string.Empty;

    [Column("thread_id")]
    public long? ThreadId { get; set; }

    // discord-oss 5ca66ac3 Message.encrypted (E2eeEnvelope JSON). Null for plaintext rows.
    // Database/0037_encrypted_reports.sql.
    [Column("encrypted")]
    public string? Encrypted { get; set; }

    // Sql/0073_schema_gap_closure.sql. discord-oss Message.ts:305-309.
    [Column("soundboard_sounds")]
    public string? SoundboardSounds { get; set; }

    [Column("call")]
    public string? Call { get; set; }
}
