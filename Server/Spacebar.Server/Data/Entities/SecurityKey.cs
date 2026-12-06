using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.security_keys (Database/0001_schema.sql).
[Table("security_keys", Schema = "dbo")]
public class SecurityKey
{
    [Column("id")]
    public long Id { get; set; }

    [Column("user_id")]
    public long? UserId { get; set; }

    [Column("key_id")]
    public string KeyId { get; set; } = string.Empty;

    [Column("public_key")]
    public string PublicKey { get; set; } = string.Empty;

    [Column("counter")]
    public int Counter { get; set; }

    [Column("name")]
    public string Name { get; set; } = string.Empty;
}
