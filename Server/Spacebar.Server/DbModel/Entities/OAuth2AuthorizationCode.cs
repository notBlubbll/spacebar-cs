using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

[Table("oauth2_authorization_codes", Schema = "dbo")]
public sealed class OAuth2AuthorizationCode
{
    [Column("code_hash")] public string CodeHash { get; set; } = string.Empty;
    [Column("user_id")] public long UserId { get; set; }
    [Column("application_id")] public long ApplicationId { get; set; }
    [Column("authorization_id")] public long AuthorizationId { get; set; }
    [Column("scopes")] public string Scopes { get; set; } = "[]";
    [Column("redirect_uri")] public string RedirectUri { get; set; } = string.Empty;
    [Column("code_challenge")] public string? CodeChallenge { get; set; }
    [Column("guild_id")] public long? GuildId { get; set; }
    [Column("expires_at")] public DateTime ExpiresAt { get; set; }
    [Column("consumed_at")] public DateTime? ConsumedAt { get; set; }
    [Column("created_at")] public DateTime CreatedAt { get; set; }
}
