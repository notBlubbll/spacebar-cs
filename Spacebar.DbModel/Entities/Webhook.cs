using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.webhooks (Database/0001_schema.sql).
[Table("webhooks", Schema = "dbo")]
public class Webhook
{
    [Column("id")]
    public long Id { get; set; }

    [Column("type")]
    public int Type { get; set; }

    [Column("name")]
    public string? Name { get; set; }

    [Column("avatar")]
    public string? Avatar { get; set; }

    [Column("token")]
    public string? Token { get; set; }

    [Column("guild_id")]
    public long? GuildId { get; set; }

    [Column("channel_id")]
    public long? ChannelId { get; set; }

    [Column("application_id")]
    public long? ApplicationId { get; set; }

    [Column("user_id")]
    public long? UserId { get; set; }

    [Column("source_guild_id")]
    public long? SourceGuildId { get; set; }

    [Column("source_channel_id")]
    public long? SourceChannelId { get; set; }
}
