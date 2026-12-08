using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.e2ee_message_backup_keys (Database/0014_e2ee_rest.sql). Per-message
// encrypted key backups for /users/@me/e2ee/backup/keys(+/query), composite-keyed
// on (user_id, message_id). Distinct from E2eeBackupKey/dbo.e2ee_backup_keys
// (Database/0004_e2ee_security.sql), an already-shipped table with the same
// upstream name but a different column set/purpose -- see the note in
// Database/0014_e2ee_rest.sql.
[Table("e2ee_message_backup_keys", Schema = "dbo")]
public class E2eeMessageBackupKey
{
    [Column("user_id")]
    public long UserId { get; set; }

    [Column("message_id")]
    public long MessageId { get; set; }

    [Column("enc")]
    [MaxLength(64)]
    public string Enc { get; set; } = string.Empty;

    [Column("wrapped")]
    [MaxLength(256)]
    public string Wrapped { get; set; } = string.Empty;

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }
}
