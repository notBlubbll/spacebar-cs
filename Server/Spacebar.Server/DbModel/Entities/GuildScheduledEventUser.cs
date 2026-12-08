using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

[Table("guild_scheduled_event_users", Schema = "dbo")]
public sealed class GuildScheduledEventUser
{
    [Column("id")] public long Id { get; set; }
    [Column("guild_scheduled_event_id")] public long GuildScheduledEventId { get; set; }
    [Column("user_id")] public long UserId { get; set; }
    [Column("guild_id")] public long GuildId { get; set; }
    [Column("guild_scheduled_event_exception_id")] public long? GuildScheduledEventExceptionId { get; set; }
    [Column("response")] public int Response { get; set; } = 1;
}
