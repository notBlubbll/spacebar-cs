using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.automod_appeals (Database/0016_admin_automod.sql). Appeals against a
// suspension/hold/disable; decided through POST /api/admin/automod/appeals/:id in
// Community/AdminAutomod.cs (raw SQL). DbSet exists for model validity only.
[Table("automod_appeals", Schema = "dbo")]
public class AutomodAppeal
{
    [Column("id")]
    public long Id { get; set; }

    [Column("user_id")]
    public long UserId { get; set; }

    [Column("username")]
    [MaxLength(256)]
    public string? Username { get; set; }

    [Column("restriction")]
    [MaxLength(32)]
    public string Restriction { get; set; } = string.Empty;

    // Sql/0073_schema_gap_closure.sql. discord-oss AutomodAppeal.ts:25.
    [Column("restriction_key")]
    [MaxLength(64)]
    public string RestrictionKey { get; set; } = string.Empty;

    [Column("action_id")]
    public long? ActionId { get; set; }

    [Column("rule")]
    [MaxLength(64)]
    public string? Rule { get; set; }

    [Column("reason")]
    public string? Reason { get; set; }

    [Column("message")]
    public string? Message { get; set; }

    [Column("status")]
    [MaxLength(16)]
    public string Status { get; set; } = "pending";

    [Column("resolved_by")]
    public long? ResolvedBy { get; set; }

    [Column("resolved_at")]
    public DateTime? ResolvedAt { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }
}
