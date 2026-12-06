// SPDX-License-Identifier: AGPL-3.0-or-later
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

[Table("stage_instances", Schema = "dbo")]
public sealed class StageInstance
{
    [Column("id")] public long Id { get; set; }
    [Column("guild_id")] public long GuildId { get; set; }
    [Column("channel_id")] public long ChannelId { get; set; }
    [Column("topic"), MaxLength(120)] public string Topic { get; set; } = "";
    [Column("privacy_level")] public int PrivacyLevel { get; set; } = 2;
    [Column("guild_scheduled_event_id")] public long? GuildScheduledEventId { get; set; }
    [Column("empty_since", TypeName = "datetime2(6)")] public DateTime? EmptySince { get; set; }
}
