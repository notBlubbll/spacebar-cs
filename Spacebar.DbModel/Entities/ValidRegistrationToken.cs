using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.valid_registration_tokens (Database/0001_schema.sql). String key is
// nvarchar(850) NONCLUSTERED PK.
[Table("valid_registration_tokens", Schema = "dbo")]
public class ValidRegistrationToken
{
    [Column("token")]
    [MaxLength(850)]
    public string Token { get; set; } = string.Empty;

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    [Column("expires_at")]
    public DateTime ExpiresAt { get; set; }
}
