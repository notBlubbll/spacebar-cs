// SPDX-License-Identifier: AGPL-3.0-or-later
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.activity_instance_participants (Database/0021_guild_misc_activities.sql),
// a twin of discord-oss's ActivityInstanceParticipant. Keyed on a surrogate bigint [id]
// (matching the repo's established convention for composite-business-key tables, see
// GuildScheduledEventUser) with a unique (instance_id,user_id) index as the real key.
[Table("activity_instance_participants", Schema = "dbo")]
public sealed class ActivityInstanceParticipant
{
    [Column("id")] public long Id { get; set; }
    [Column("instance_id")] public long InstanceId { get; set; }
    [Column("user_id")] public long UserId { get; set; }
    [Column("session_id"), MaxLength(128)] public string SessionId { get; set; } = "";
    [Column("nonce"), MaxLength(128)] public string? Nonce { get; set; }
    [Column("joined_at", TypeName = "datetime2(6)")] public DateTime JoinedAt { get; set; }
}
