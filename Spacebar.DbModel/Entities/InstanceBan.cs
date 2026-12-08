using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.instance_bans (Database/0001_schema.sql).
[Table("instance_bans", Schema = "dbo")]
public class InstanceBan
{
    [Column("id")]
    public long Id { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    [Column("reason")]
    public string Reason { get; set; } = string.Empty;

    [Column("user_id")]
    public long? UserId { get; set; }

    [Column("fingerprint")]
    public string? Fingerprint { get; set; }

    [Column("ip_address")]
    public string? IpAddress { get; set; }

    [Column("is_from_other_instance_ban")]
    public bool IsFromOtherInstanceBan { get; set; }

    [Column("origin_instance_ban_id")]
    public long? OriginInstanceBanId { get; set; }

    [Column("is_allowlisted")]
    public bool IsAllowlisted { get; set; }
}
