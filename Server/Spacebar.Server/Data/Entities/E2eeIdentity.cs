using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.e2ee_identities (Database/0004_e2ee_security.sql). Ed25519 signing key pairs.
[Table("e2ee_identities", Schema = "dbo")]
public class E2eeIdentity
{
    [Column("user_id")]
    public long UserId { get; set; }

    [Column("public_key")]
    [MaxLength(64)]
    public string PublicKey { get; set; } = string.Empty;

    [Column("previous_key")]
    [MaxLength(64)]
    public string? PreviousKey { get; set; }

    [Column("rotation_signature")]
    [MaxLength(128)]
    public string? RotationSignature { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }
}
