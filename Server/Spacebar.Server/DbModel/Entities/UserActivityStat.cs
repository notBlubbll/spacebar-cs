using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.user_activity_stats (Database/0005_discord_oss_features.sql).
// Leveled-badge activity counters; PK doubles as the FK to dbo.users.
[Table("user_activity_stats", Schema = "dbo")]
public class UserActivityStat
{
    [Column("user_id")]
    public long UserId { get; set; }

    [Column("streaming_seconds")]
    public long StreamingSeconds { get; set; }

    [Column("game_time_seconds")]
    public long GameTimeSeconds { get; set; }

    [Column("unique_games")]
    public int UniqueGames { get; set; }

    [Column("tier_unlocks")]
    public string? TierUnlocks { get; set; }

    [Column("updated_at")]
    public DateTime UpdatedAt { get; set; }
}
