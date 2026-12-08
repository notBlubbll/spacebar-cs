using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.instance_invites (Database/0017_admin_users_config.sql). discord-oss
// 5ca66ac3 src/database/entities/InstanceInvite.ts: an admin- or member-created
// invite code that is independent of guild invites (gates instance registration,
// tracked separately so staff can see who invited whom). creator_id/revoked_by are
// nullable: the user may later be deleted (see 0017's tr_users_delete extension).
[Table("instance_invites", Schema = "dbo")]
public class InstanceInvite
{
    [Column("code")]
    public string Code { get; set; } = string.Empty;

    [Column("creator_id")]
    public long? CreatorId { get; set; }

    [Column("staff")]
    public bool Staff { get; set; }

    [Column("note")]
    public string? Note { get; set; }

    [Column("max_uses")]
    public int MaxUses { get; set; }

    [Column("uses")]
    public int Uses { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    [Column("expires_at")]
    public DateTime? ExpiresAt { get; set; }

    [Column("revoked_at")]
    public DateTime? RevokedAt { get; set; }

    [Column("revoked_by")]
    public long? RevokedBy { get; set; }
}

// Mirrors dbo.instance_invite_users (Database/0017_admin_users_config.sql). discord-oss
// InstanceInviteUser: one row per user describing which instance invite (if any) they
// joined with and who invited them, plus their personal bonus-invite allowance. Keyed
// on user_id (not a join table): every user has at most one "how they got here" record.
[Table("instance_invite_users", Schema = "dbo")]
public class InstanceInviteUser
{
    [Column("user_id")]
    public long UserId { get; set; }

    [Column("invite_code")]
    public string? InviteCode { get; set; }

    [Column("inviter_id")]
    public long? InviterId { get; set; }

    [Column("joined_at")]
    public DateTime? JoinedAt { get; set; }

    [Column("bonus_invites")]
    public int BonusInvites { get; set; }
}
