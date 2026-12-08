using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.user_settings_protos (Database/0001_schema.sql). One row per user,
// keyed directly on [user_id].
[Table("user_settings_protos", Schema = "dbo")]
public class UserSettingsProto
{
    [Column("user_id")]
    public long UserId { get; set; }

    [Column("user_settings")]
    public string? UserSettings { get; set; }

    [Column("frecency_settings")]
    public string? FrecencySettings { get; set; }
}
