using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.e2ee_backups (Database/0004_e2ee_security.sql). Argon2id-encrypted identity key backup.
[Table("e2ee_backups", Schema = "dbo")]
public class E2eeBackup
{
    [Column("user_id")]
    public long UserId { get; set; }

    [Column("mode")]
    [MaxLength(16)]
    public string Mode { get; set; } = string.Empty;

    [Column("kdf")]
    public string Kdf { get; set; } = string.Empty;

    [Column("salt")]
    [MaxLength(32)]
    public string Salt { get; set; } = string.Empty;

    [Column("wrapped_secret")]
    [MaxLength(256)]
    public string? WrappedSecret { get; set; }

    [Column("identity_key")]
    [MaxLength(64)]
    public string IdentityKey { get; set; } = string.Empty;

    [Column("wrapped_identity")]
    [MaxLength(1024)]
    public string WrappedIdentity { get; set; } = string.Empty;

    [Column("backup_public_key")]
    [MaxLength(64)]
    public string BackupPublicKey { get; set; } = string.Empty;

    [Column("backup_key_signature")]
    [MaxLength(128)]
    public string BackupKeySignature { get; set; } = string.Empty;

    [Column("wrapped_backup_key")]
    [MaxLength(1024)]
    public string WrappedBackupKey { get; set; } = string.Empty;

    [Column("version")]
    public int Version { get; set; }

    [Column("trust")]
    public string? Trust { get; set; }

    [Column("trust_version")]
    public int TrustVersion { get; set; }

    [Column("updated_at")]
    public DateTime UpdatedAt { get; set; }
}
