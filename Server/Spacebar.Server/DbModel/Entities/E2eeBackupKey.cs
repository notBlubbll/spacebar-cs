using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.e2ee_backup_keys (Database/0004_e2ee_security.sql). Additional recipient keys for backup decryption.
[Table("e2ee_backup_keys", Schema = "dbo")]
public class E2eeBackupKey
{
    [Column("id")]
    public long Id { get; set; }

    [Column("user_id")]
    public long UserId { get; set; }

    [Column("public_key")]
    [MaxLength(64)]
    public string PublicKey { get; set; } = string.Empty;

    [Column("wrapped_key")]
    [MaxLength(1024)]
    public string WrappedKey { get; set; } = string.Empty;

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }
}
