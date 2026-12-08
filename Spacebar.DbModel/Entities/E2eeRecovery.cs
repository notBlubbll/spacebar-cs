using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.e2ee_recovery (Database/0004_e2ee_security.sql). Server-escrowed backup secret.
[Table("e2ee_recovery", Schema = "dbo")]
public class E2eeRecovery
{
    [Column("user_id")]
    public long UserId { get; set; }

    [Column("identity_key")]
    [MaxLength(64)]
    public string IdentityKey { get; set; } = string.Empty;

    [Column("backup_public_key")]
    [MaxLength(64)]
    public string BackupPublicKey { get; set; } = string.Empty;

    [Column("backup_version")]
    public int BackupVersion { get; set; }

    [Column("encrypted_secret")]
    public string EncryptedSecret { get; set; } = string.Empty;

    [Column("updated_at")]
    public DateTime UpdatedAt { get; set; }
}
