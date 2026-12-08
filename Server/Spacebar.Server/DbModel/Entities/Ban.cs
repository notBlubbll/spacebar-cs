using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.bans (Database/0001_schema.sql).
[Table("bans", Schema = "dbo")]
public class Ban
{
    [Column("id")]
    public long Id { get; set; }

    [Column("user_id")]
    public long? UserId { get; set; }

    [Column("guild_id")]
    public long? GuildId { get; set; }

    [Column("executor_id")]
    public long? ExecutorId { get; set; }

    [Column("ip")]
    public string? Ip { get; set; }

    [Column("reason")]
    public string? Reason { get; set; }
}
