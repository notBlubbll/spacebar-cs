using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

[Table("oauth2_tokens", Schema = "dbo")]
public sealed class OAuth2Token
{
    [Column("id")] public long Id { get; set; }
    [Column("user_id")] public long UserId { get; set; }
    [Column("application_id")] public long ApplicationId { get; set; }
    [Column("authorization_id")] public long? AuthorizationId { get; set; }
    [Column("scopes")] public string Scopes { get; set; } = "[]";
    [Column("access_token_hash")] public string AccessTokenHash { get; set; } = string.Empty;
    [Column("refresh_token_hash")] public string? RefreshTokenHash { get; set; }
    [Column("code_hash")] public string? CodeHash { get; set; }
    [Column("expires_at")] public DateTime ExpiresAt { get; set; }
    [Column("created_at")] public DateTime CreatedAt { get; set; }
}
