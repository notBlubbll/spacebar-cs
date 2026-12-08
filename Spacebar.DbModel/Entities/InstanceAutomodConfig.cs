using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.instance_automod_config (Database/0004_e2ee_security.sql). Single-row instance-wide config.
[Table("instance_automod_config", Schema = "dbo")]
public class InstanceAutomodConfig
{
    [Column("id")]
    public int Id { get; set; }

    [Column("settings")]
    public string Settings { get; set; } = string.Empty;

    [Column("updated_at")]
    public DateTime UpdatedAt { get; set; }
}
