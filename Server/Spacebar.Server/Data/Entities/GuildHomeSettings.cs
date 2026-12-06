using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.guild_home_settings (Database/0012_guild_space.sql). One row per guild, keyed on
// guild_id (1:1 with dbo.guilds). discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 "Server Guide"
// home tab: GET/PUT /guilds/:id/new-member-welcome, GET/PATCH /guilds/:id/new-member-actions,
// PUT /guilds/:id/resource-channels/:channel_id.
[Table("guild_home_settings", Schema = "dbo")]
public class GuildHomeSettings
{
    [Column("guild_id")]
    public long GuildId { get; set; }

    [Column("enabled")]
    public bool Enabled { get; set; }

    // JSON object { author_ids: string[], message: string }.
    [Column("welcome_message_json")]
    public string WelcomeMessageJson { get; set; } = "{\"author_ids\":[],\"message\":\"\"}";

    // JSON array of { channel_id, emoji, icon }.
    [Column("new_member_actions_json")]
    public string NewMemberActionsJson { get; set; } = "[]";

    // JSON array of { channel_id, icon, emoji }.
    [Column("resource_channels_json")]
    public string ResourceChannelsJson { get; set; } = "[]";
}

// Mirrors dbo.guild_member_home_actions (Database/0012_guild_space.sql). Tracks, per member, which
// new-member-action channels they have acknowledged (upstream: Member.completed_new_member_actions).
// Composite PK (guild_id, user_id, channel_id); no FK on channel_id (see migration comment).
[Table("guild_member_home_actions", Schema = "dbo")]
public class GuildMemberHomeAction
{
    [Column("guild_id")]
    public long GuildId { get; set; }

    [Column("user_id")]
    public long UserId { get; set; }

    [Column("channel_id")]
    public long ChannelId { get; set; }

    [Column("completed_at")]
    public DateTime CompletedAt { get; set; }
}
