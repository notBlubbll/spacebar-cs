using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.audit_logs (Database/0001_schema.sql). Note [guild_id] is an
// nvarchar(850) string column in this table, unlike everywhere else.
[Table("audit_logs", Schema = "dbo")]
public class AuditLog
{
    [Column("id")]
    public long Id { get; set; }

    [Column("user_id")]
    public long? UserId { get; set; }

    [Column("action_type")]
    public int ActionType { get; set; }

    [Column("options")]
    public string? Options { get; set; }

    [Column("changes")]
    public string Changes { get; set; } = string.Empty;

    [Column("reason")]
    public string? Reason { get; set; }

    [Column("target_id")]
    public long? TargetId { get; set; }

    [Column("guild_id")]
    public string? GuildId { get; set; }
}
