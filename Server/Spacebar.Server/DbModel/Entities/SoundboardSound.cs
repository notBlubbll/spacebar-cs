using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.soundboard_sounds (Database/0006_discord_oss_more.sql);
// audio blobs live in the media store, this row holds only metadata.
[Table("soundboard_sounds", Schema = "dbo")]
public class SoundboardSound
{
    [Column("id")]
    public long Id { get; set; }

    [Column("guild_id")]
    public long GuildId { get; set; }

    [Column("name")]
    public string Name { get; set; } = string.Empty;

    [Column("user_id")]
    public long? UserId { get; set; }

    [Column("volume")]
    public double Volume { get; set; }

    [Column("emoji_id")]
    public long? EmojiId { get; set; }

    [Column("emoji_name")]
    public string? EmojiName { get; set; }

    [Column("available")]
    public bool Available { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }
}
