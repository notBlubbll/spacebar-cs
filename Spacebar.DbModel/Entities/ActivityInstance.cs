// SPDX-License-Identifier: AGPL-3.0-or-later
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.activity_instances (Database/0021_guild_misc_activities.sql), a twin of
// discord-oss's ActivityInstance (src/database/voice/ActivityInstances.ts): one row per
// (application_id, channel_id) pair while at least one participant is joined.
[Table("activity_instances", Schema = "dbo")]
public sealed class ActivityInstance
{
    [Column("id")] public long Id { get; set; }
    [Column("application_id")] public long ApplicationId { get; set; }
    [Column("channel_id")] public long ChannelId { get; set; }
    [Column("guild_id")] public long? GuildId { get; set; }
}
