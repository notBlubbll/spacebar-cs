// SPDX-License-Identifier: AGPL-3.0-or-later
// Rows for the background sweep queues. Shapes mirror discord-oss e9d908f3
// src/api/util/handlers/{MessagePurge,AttachmentFiles,ImageFiles,Discovery}.ts and are created by
// Database/0035_background_sweeps.sql (the partial workers' first-tick Ensure remains a fallback).
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server.Data.Entities;

// dbo.message_purges: one row per deleted channel still holding messages.
[Table("message_purges", Schema = "dbo")]
public sealed class MessagePurge
{
    [Column("channel_id"), Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public long ChannelId { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }
}

// dbo.attachment_file_deletes: queue drained by Media/AttachmentFilesSweepWorker.cs.
[Table("attachment_file_deletes", Schema = "dbo")]
public sealed class AttachmentFileDelete
{
    [Column("attachment_id"), Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public long AttachmentId { get; set; }

    [Column("channel_id")]
    public long ChannelId { get; set; }

    [Column("message_id")]
    public long? MessageId { get; set; }

    [Column("filename"), MaxLength(400)]
    public string Filename { get; set; } = string.Empty;

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }
}

// dbo.image_file_deletes: queue drained by Media/ImageFilesSweepWorker.cs.
[Table("image_file_deletes", Schema = "dbo")]
public sealed class ImageFileDelete
{
    [Column("path"), MaxLength(400), Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public string Path { get; set; } = string.Empty;

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }
}

// dbo.discovery_terms: prefix-search index rebuilt by Community/DiscoveryIndexWorker.cs.
// Upstream keeps (term, guild_id, weight) with no primary key; the composite key here is the
// natural uniqueness of one term per guild and lets EF express the delete+insert cycle.
[Table("discovery_terms", Schema = "dbo")]
[PrimaryKey(nameof(GuildId), nameof(Term))]
public sealed class DiscoveryTerm
{
    [Column("term"), MaxLength(128)]
    public string Term { get; set; } = string.Empty;

    [Column("guild_id")]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public long GuildId { get; set; }

    [Column("weight")]
    public int Weight { get; set; }
}
