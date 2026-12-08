using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.attachments (Database/0001_schema.sql).
[Table("attachments", Schema = "dbo")]
public class Attachment
{
    [Column("id")]
    public long Id { get; set; }

    [Column("filename")]
    public string Filename { get; set; } = string.Empty;

    [Column("size")]
    public int Size { get; set; }

    [Column("height")]
    public int? Height { get; set; }

    [Column("width")]
    public int? Width { get; set; }

    [Column("content_type")]
    public string? ContentType { get; set; }

    [Column("message_id")]
    public long? MessageId { get; set; }

    [Column("channel_id")]
    public long? ChannelId { get; set; }

    [Column("description")]
    public string? Description { get; set; }

    [Column("flags")]
    public short? Flags { get; set; }

    [Column("content_scan_version")]
    public short? ContentScanVersion { get; set; }

    [Column("placeholder_version")]
    public short? PlaceholderVersion { get; set; }

    [Column("placeholder")]
    public string? Placeholder { get; set; }

    [Column("duration_secs")]
    public double? DurationSecs { get; set; }

    [Column("waveform")]
    public string? Waveform { get; set; }

    [Column("title")]
    public string? Title { get; set; }

    [Column("clip_created_at")]
    public DateTime? ClipCreatedAt { get; set; }
}
