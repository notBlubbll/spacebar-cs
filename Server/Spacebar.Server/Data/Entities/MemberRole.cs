using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.member_roles (Database/0001_schema.sql). Genuine composite PK over
// (index, role_id); both columns are FKs cascading from members/roles.
[Table("member_roles", Schema = "dbo")]
public class MemberRole
{
    [Column("index")]
    public int Index { get; set; }

    [Column("role_id")]
    public long RoleId { get; set; }
}
