// SPDX-License-Identifier: AGPL-3.0-or-later
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.changelogs (Database/0024_publishing_help.sql). The date is a checked
// YYYY-MM-DD varchar, not a datetime, so it stays a string exactly as stored.
[Table("changelogs", Schema = "dbo")]
public sealed class Changelog
{
    [Column("id"), Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public long Id { get; set; }

    [Column("title"), MaxLength(200)]
    public string Title { get; set; } = string.Empty;

    [Column("date"), MaxLength(10)]
    public string Date { get; set; } = string.Empty;

    [Column("body")]
    public string Body { get; set; } = string.Empty;

    [Column("image"), MaxLength(80)]
    public string? Image { get; set; }

    [Column("youtube_video_id"), MaxLength(16)]
    public string? YoutubeVideoId { get; set; }

    [Column("published")]
    public bool Published { get; set; }

    [Column("show_on_startup")]
    public bool ShowOnStartup { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    [Column("updated_at")]
    public DateTime UpdatedAt { get; set; }
}
