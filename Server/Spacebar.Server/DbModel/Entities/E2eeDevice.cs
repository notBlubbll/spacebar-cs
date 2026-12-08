using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.e2ee_devices (Database/0004_e2ee_security.sql). X25519 prekeys per device.
[Table("e2ee_devices", Schema = "dbo")]
public class E2eeDevice
{
    [Column("id")]
    [MaxLength(32)]
    public string Id { get; set; } = string.Empty;

    [Column("user_id")]
    public long UserId { get; set; }

    [Column("name")]
    [MaxLength(64)]
    public string? Name { get; set; }

    [Column("signing_key")]
    [MaxLength(64)]
    public string SigningKey { get; set; } = string.Empty;

    [Column("identity_signature")]
    [MaxLength(128)]
    public string? IdentitySignature { get; set; }

    [Column("status")]
    [MaxLength(16)]
    public string Status { get; set; } = string.Empty;

    [Column("prekey_id")]
    public int PrekeyId { get; set; }

    [Column("prekey_public")]
    [MaxLength(64)]
    public string PrekeyPublic { get; set; } = string.Empty;

    [Column("prekey_signature")]
    [MaxLength(128)]
    public string PrekeySignature { get; set; } = string.Empty;

    [Column("prekey_updated_at")]
    public DateTime PrekeyUpdatedAt { get; set; }

    [Column("session_id")]
    [MaxLength(850)]
    public string? SessionId { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    [Column("revoked_at")]
    public DateTime? RevokedAt { get; set; }
}
