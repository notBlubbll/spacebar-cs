using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.relationships (Database/0001_schema.sql). PK is bigint [id];
// (from_id, to_id) is only a unique index, not the primary key.
[Table("relationships", Schema = "dbo")]
public class Relationship
{
    [Column("id")]
    public long Id { get; set; }

    [Column("from_id")]
    public long FromId { get; set; }

    [Column("to_id")]
    public long ToId { get; set; }

    [Column("nickname")]
    public string? Nickname { get; set; }

    [Column("type")]
    public int Type { get; set; }

    [Column("user_ignored")]
    public bool UserIgnored { get; set; }

    [Column("note")]
    public string? Note { get; set; }

    [Column("stranger_request")]
    public bool? StrangerRequest { get; set; }

    [Column("is_spam_request")]
    public bool? IsSpamRequest { get; set; }

    [Column("since")]
    public DateTime? Since { get; set; }
}
