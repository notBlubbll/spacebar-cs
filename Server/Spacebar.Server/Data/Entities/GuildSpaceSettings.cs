using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.guild_space_settings (Database/0012_guild_space.sql). One row per guild, keyed on
// guild_id (1:1 with dbo.guilds, same shape as GuildRaidState). discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577
// "guild_space" widget board: PUT/GET /guilds/:id/space, GET/PATCH /guilds/:id/space/settings.
[Table("guild_space_settings", Schema = "dbo")]
public class GuildSpaceSettings
{
    [Column("guild_id")]
    public long GuildId { get; set; }

    [Column("enabled")]
    public bool Enabled { get; set; } = true;

    // 0 = draft, 1 = published (GuildSpacePublishStatus upstream).
    [Column("publish_status")]
    public int PublishStatus { get; set; }

    // Never populated: upstream auto-creates a "server-hub" channel for the whiteboard widget
    // (ensureGuildSpaceChannel); that channel-creation wiring is out of scope for this slice.
    [Column("channel_id")]
    public long? ChannelId { get; set; }

    [Column("custom_banner_hash")]
    public string? CustomBannerHash { get; set; }

    // JSON array of GuildSpaceStoredWidget (id, type, position{column,order}, config).
    [Column("widgets_json")]
    public string WidgetsJson { get; set; } = "[]";
}
