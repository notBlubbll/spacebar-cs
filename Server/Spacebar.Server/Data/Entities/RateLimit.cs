using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.rate_limits (Database/0001_schema.sql).
[Table("rate_limits", Schema = "dbo")]
public class RateLimit
{
    [Column("id")]
    public long Id { get; set; }

    [Column("executor_id")]
    public string ExecutorId { get; set; } = string.Empty;

    [Column("hits")]
    public int Hits { get; set; }

    [Column("blocked")]
    public bool Blocked { get; set; }

    [Column("expires_at")]
    public DateTime ExpiresAt { get; set; }
}
