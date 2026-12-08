using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.backup_codes (Database/0001_schema.sql).
[Table("backup_codes", Schema = "dbo")]
public class BackupCode
{
    [Column("id")]
    public long Id { get; set; }

    [Column("code")]
    public string Code { get; set; } = string.Empty;

    [Column("consumed")]
    public bool Consumed { get; set; }

    [Column("expired")]
    public bool Expired { get; set; }

    [Column("user_id")]
    public long? UserId { get; set; }
}
