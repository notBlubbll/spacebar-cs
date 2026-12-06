using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

public enum GuildScheduledEventStatus
{
    Scheduled = 1,
    Active = 2,
    Completed = 3,
    Canceled = 4
}

public enum GuildScheduledEventEntityType
{
    StageInstance = 1,
    Voice = 2,
    External = 3
}

public sealed class GuildScheduledEventException
{
    public string EventExceptionId { get; set; } = string.Empty;
    public string EventId { get; set; } = string.Empty;
    public string GuildId { get; set; } = string.Empty;
    public DateTime OriginalScheduledStartTime { get; set; }
    public DateTime? ScheduledStartTime { get; set; }
    public DateTime? ScheduledEndTime { get; set; }
    public bool IsCanceled { get; set; }
}

[Table("guild_scheduled_events", Schema = "dbo")]
public sealed class GuildScheduledEvent
{
    [Column("id")] public long Id { get; set; }
    [Column("guild_id")] public long GuildId { get; set; }
    [Column("channel_id")] public long? ChannelId { get; set; }
    [Column("creator_id")] public long? CreatorId { get; set; }
    [Column("name")] public string Name { get; set; } = string.Empty;
    [Column("description")] public string? Description { get; set; }
    [Column("scheduled_start_time")] public DateTime ScheduledStartTime { get; set; }
    [Column("scheduled_end_time")] public DateTime? ScheduledEndTime { get; set; }
    [Column("privacy_level")] public int PrivacyLevel { get; set; } = 2;
    [Column("status")] public int Status { get; set; } = (int)GuildScheduledEventStatus.Scheduled;
    [Column("entity_type")] public int EntityType { get; set; }
    [Column("entity_id")] public long? EntityId { get; set; }
    [Column("entity_metadata")] public string? EntityMetadata { get; set; }
    [Column("image")] public string? Image { get; set; }
    [Column("recurrence_rule")] public string? RecurrenceRule { get; set; }
    [Column("exceptions")] public string Exceptions { get; set; } = "[]";
    [Column("auto_start")] public bool AutoStart { get; set; }
}
