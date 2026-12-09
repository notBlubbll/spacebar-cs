using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.cloud_attachments (Database/0001_schema.sql).
[Table("cloud_attachments", Schema = "dbo")]
public class CloudAttachment
{
    [Column("id")]
    public long Id { get; set; }

    [Column("user_id")]
    public long? UserId { get; set; }

    [Column("channel_id")]
    public long? ChannelId { get; set; }

    [Column("upload_filename")]
    public string UploadFilename { get; set; } = string.Empty;

    [Column("user_attachment_id")]
    public string? UserAttachmentId { get; set; }

    [Column("user_filename")]
    public string UserFilename { get; set; } = string.Empty;

    [Column("user_file_size")]
    public int? UserFileSize { get; set; }

    [Column("user_original_content_type")]
    public string? UserOriginalContentType { get; set; }

    [Column("user_is_clip")]
    public bool? UserIsClip { get; set; }

    [Column("size")]
    public int? Size { get; set; }

    [Column("height")]
    public int? Height { get; set; }

    [Column("width")]
    public int? Width { get; set; }

    [Column("content_type")]
    public string? ContentType { get; set; }

    // Sql/0073_schema_gap_closure.sql. discord-oss CloudAttachment.ts:57.
    [Column("content_hash")]
    public string? ContentHash { get; set; }
}
