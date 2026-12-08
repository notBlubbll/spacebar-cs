using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.security_settings (Database/0001_schema.sql). Surrogate bigint [id]
// PK, with optional per-guild/per-channel targeting columns.
[Table("security_settings", Schema = "dbo")]
public class SecuritySetting
{
    [Column("id")]
    public long Id { get; set; }

    [Column("guild_id")]
    public long? GuildId { get; set; }

    [Column("channel_id")]
    public long? ChannelId { get; set; }

    [Column("encryption_permission_mask")]
    public int EncryptionPermissionMask { get; set; }

    [Column("current_algorithm")]
    public string CurrentAlgorithm { get; set; } = string.Empty;

    [Column("used_since_message")]
    public string? UsedSinceMessage { get; set; }

    [Column("allowed_algorithms")]
    public string AllowedAlgorithms { get; set; } = string.Empty;
}
