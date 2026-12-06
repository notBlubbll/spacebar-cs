// SPDX-License-Identifier: AGPL-3.0-or-later
// Mirrors discord-oss 5ca66ac3 src/database/entities/GuildJoinRequest.ts (table
// "guild_join_requests" there; dbo.join_requests here per our snake_case/short-name
// convention). application_status cycles STARTED -> SUBMITTED -> APPROVED|REJECTED.
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

[Table("join_requests", Schema = "dbo")]
public sealed class JoinRequest
{
    [Column("id")] public long Id { get; set; }
    [Column("guild_id")] public long GuildId { get; set; }
    [Column("user_id")] public long UserId { get; set; }
    [Column("application_status")] public string ApplicationStatus { get; set; } = "STARTED";
    [Column("form_responses")] public string FormResponses { get; set; } = "[]";
    [Column("created_at", TypeName = "datetime2(6)")] public DateTime CreatedAt { get; set; }
    [Column("actioned_at", TypeName = "datetime2(6)")] public DateTime? ActionedAt { get; set; }
    [Column("actioned_by_id")] public long? ActionedById { get; set; }
    [Column("rejection_reason")] public string? RejectionReason { get; set; }
    [Column("last_seen", TypeName = "datetime2(6)")] public DateTime? LastSeen { get; set; }
    [Column("interview_channel_id")] public long? InterviewChannelId { get; set; }
}
