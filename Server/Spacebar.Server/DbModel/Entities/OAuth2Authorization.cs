using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

[Table("application_authorizations", Schema = "dbo")]
public sealed class OAuth2Authorization
{
    [Column("id")] public long Id { get; set; }
    [Column("user_id")] public long UserId { get; set; }
    [Column("application_id")] public long ApplicationId { get; set; }
    [Column("scopes")] public string Scopes { get; set; } = "[]";
    [Column("integration_type")] public int IntegrationType { get; set; }
    [Column("created_at")] public DateTime CreatedAt { get; set; }
}
