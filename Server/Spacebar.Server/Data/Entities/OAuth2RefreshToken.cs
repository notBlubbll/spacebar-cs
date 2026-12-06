using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

[Table("oauth2_refresh_tokens", Schema = "dbo")]
public sealed class OAuth2RefreshToken
{
    [Column("token_hash")] public string TokenHash { get; set; } = string.Empty;
    [Column("oauth2_token_id")] public long OAuth2TokenId { get; set; }
    [Column("created_at")] public DateTime CreatedAt { get; set; }
    [Column("consumed_at")] public DateTime? ConsumedAt { get; set; }
    [Column("revoked_at")] public DateTime? RevokedAt { get; set; }
}
