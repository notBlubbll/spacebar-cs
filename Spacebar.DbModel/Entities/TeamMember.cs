using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.team_members (Database/0001_schema.sql).
[Table("team_members", Schema = "dbo")]
public class TeamMember
{
    [Column("id")]
    public long Id { get; set; }

    [Column("membership_state")]
    public int MembershipState { get; set; }

    [Column("permissions")]
    public string Permissions { get; set; } = string.Empty;

    [Column("team_id")]
    public long? TeamId { get; set; }

    [Column("user_id")]
    public long? UserId { get; set; }

    [Column("role")]
    public string Role { get; set; } = string.Empty;
}
