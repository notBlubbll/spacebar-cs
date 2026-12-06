using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.notes (Database/0001_schema.sql).
[Table("notes", Schema = "dbo")]
public class Note
{
    [Column("id")]
    public long Id { get; set; }

    [Column("content")]
    public string Content { get; set; } = string.Empty;

    [Column("owner_id")]
    public long? OwnerId { get; set; }

    [Column("target_id")]
    public long? TargetId { get; set; }
}
