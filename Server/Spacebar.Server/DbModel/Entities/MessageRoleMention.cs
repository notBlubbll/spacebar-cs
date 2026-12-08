using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.message_role_mentions (Database/0001_schema.sql). Genuine composite
// PK over (message_id, role_id).
[Table("message_role_mentions", Schema = "dbo")]
public class MessageRoleMention
{
    [Column("message_id")]
    public long MessageId { get; set; }

    [Column("role_id")]
    public long RoleId { get; set; }
}
