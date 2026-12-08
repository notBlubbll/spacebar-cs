using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.teams (Database/0001_schema.sql).
[Table("teams", Schema = "dbo")]
public class Team
{
    [Column("id")]
    public long Id { get; set; }

    [Column("icon")]
    public string? Icon { get; set; }

    [Column("name")]
    public string Name { get; set; } = string.Empty;

    [Column("owner_user_id")]
    public long? OwnerUserId { get; set; }
}
