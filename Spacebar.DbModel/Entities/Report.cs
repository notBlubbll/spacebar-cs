using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.reports (Database/0016_admin_automod.sql). The admin report queue:
// GET/PATCH /api/admin/reports(/:id) and POST /api/admin/reports/:id/violation in
// Community/AdminAutomod.cs read and write this table via raw SQL; this DbSet exists
// so the shared SpacebarDbContext model stays valid (every DbSet needs an explicit key).
[Table("reports", Schema = "dbo")]
public class Report
{
    [Column("id")]
    public long Id { get; set; }

    [Column("type")]
    [MaxLength(32)]
    public string Type { get; set; } = string.Empty;

    [Column("status")]
    [MaxLength(16)]
    public string Status { get; set; } = "open";

    [Column("reporter_id")]
    public long? ReporterId { get; set; }

    [Column("reported_user_id")]
    public long? ReportedUserId { get; set; }

    [Column("guild_id")]
    public long? GuildId { get; set; }

    [Column("channel_id")]
    public long? ChannelId { get; set; }

    [Column("message_id")]
    public long? MessageId { get; set; }

    [Column("reason")]
    public string? Reason { get; set; }

    [Column("snapshot")]
    public string? Snapshot { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    [Column("resolved_by")]
    public long? ResolvedBy { get; set; }

    [Column("resolved_at")]
    public DateTime? ResolvedAt { get; set; }

    [Column("resolution_note")]
    public string? ResolutionNote { get; set; }

    [Column("violation_id")]
    public long? ViolationId { get; set; }
}
