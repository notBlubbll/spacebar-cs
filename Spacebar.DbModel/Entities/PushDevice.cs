using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.push_devices (Database/0013_web_push.sql). Discord-oss src/database/entities/PushDevice.ts,
// scoped to this port's web-push slice: one row per registered push subscription/device token.
// [provider_token_hash] is a DB-only persisted computed column (uniqueness + lookup index); it is not
// mapped here because nothing in the C# layer ever reads or writes it directly.
[Table("push_devices", Schema = "dbo")]
public class PushDevice
{
    [Column("id")]
    public long Id { get; set; }

    [Column("user_id")]
    public long UserId { get; set; }

    [Column("session_id")]
    [MaxLength(850)]
    public string? SessionId { get; set; }

    [Column("provider")]
    [MaxLength(32)]
    public string Provider { get; set; } = string.Empty;

    // The push endpoint URL (provider = "webpush") or an opaque device token (other providers).
    [Column("token")]
    public string Token { get; set; } = string.Empty;

    // JSON {"p256dh":"...","auth":"..."} for provider = "webpush"; null otherwise.
    [Column("keys")]
    public string? Keys { get; set; }

    [Column("voip_provider")]
    [MaxLength(32)]
    public string? VoipProvider { get; set; }

    [Column("voip_token")]
    public string? VoipToken { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }
}
