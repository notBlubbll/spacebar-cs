using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.friend_invites (Database/0006_discord_oss_more.sql).
// Shareable friendship links; PK is the [code] string, defaults 5 uses / 7 days.
[Table("friend_invites", Schema = "dbo")]
public class FriendInvite
{
    [Column("code")]
    [MaxLength(16)]
    public string Code { get; set; } = string.Empty;

    [Column("user_id")]
    public long UserId { get; set; }

    [Column("uses")]
    public int Uses { get; set; }

    [Column("max_uses")]
    public int MaxUses { get; set; }

    [Column("expires_at")]
    public DateTime ExpiresAt { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }
}
