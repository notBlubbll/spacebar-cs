using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.voice_states (Database/0001_schema.sql).
[Table("voice_states", Schema = "dbo")]
public class VoiceState
{
    [Column("id")]
    public long Id { get; set; }

    [Column("guild_id")]
    public long? GuildId { get; set; }

    [Column("channel_id")]
    public long? ChannelId { get; set; }

    [Column("user_id")]
    public long? UserId { get; set; }

    [Column("session_id")]
    public string SessionId { get; set; } = string.Empty;

    [Column("token")]
    public string? Token { get; set; }

    [Column("deaf")]
    public bool Deaf { get; set; }

    [Column("mute")]
    public bool Mute { get; set; }

    [Column("self_deaf")]
    public bool SelfDeaf { get; set; }

    [Column("self_mute")]
    public bool SelfMute { get; set; }

    [Column("self_stream")]
    public bool? SelfStream { get; set; }

    [Column("self_video")]
    public bool SelfVideo { get; set; }

    [Column("suppress")]
    public bool Suppress { get; set; }

    [Column("request_to_speak_timestamp")]
    public DateTime? RequestToSpeakTimestamp { get; set; }

    // Unix seconds. NULL on a row that still occupies a channel means "started now" for
    // opcode 43; a cleared channel clears this too (VoiceStateUpdate.ts channelChanged).
    [Column("connected_at")]
    public long? ConnectedAt { get; set; }
}
