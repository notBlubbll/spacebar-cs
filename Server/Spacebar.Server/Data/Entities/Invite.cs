using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.invites (Database/0001_schema.sql, extended by 0006 role_ids). PK is the [code] string.
[Table("invites", Schema = "dbo")]
public class Invite
{
    [Column("code")]
    public string Code { get; set; } = string.Empty;

    [Column("temporary")]
    public bool Temporary { get; set; }

    [Column("uses")]
    public int Uses { get; set; }

    [Column("max_uses")]
    public int MaxUses { get; set; }

    [Column("max_age")]
    public int MaxAge { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    [Column("expires_at")]
    public DateTime? ExpiresAt { get; set; }

    [Column("guild_id")]
    public long? GuildId { get; set; }

    [Column("channel_id")]
    public long? ChannelId { get; set; }

    [Column("inviter_id")]
    public long? InviterId { get; set; }

    [Column("target_user_id")]
    public long? TargetUserId { get; set; }

    [Column("target_user_type")]
    public int? TargetUserType { get; set; }

    [Column("vanity_url")]
    public bool? VanityUrl { get; set; }

    [Column("flags")]
    public int Flags { get; set; }

    [Column("role_ids")]
    public string RoleIds { get; set; } = string.Empty;
}
