using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.thread_members (Database/0001_schema.sql). PK is the sequence-backed
// [index], not (id, member_idx); that pair is only a unique index in the schema.
[Table("thread_members", Schema = "dbo")]
public class ThreadMember
{
    [Column("index")]
    public int Index { get; set; }

    [Column("id")]
    public long Id { get; set; }

    [Column("member_idx")]
    public int MemberIdx { get; set; }

    [Column("join_timestamp")]
    public DateTime JoinTimestamp { get; set; }

    [Column("muted")]
    public bool Muted { get; set; }

    [Column("mute_config")]
    public string? MuteConfig { get; set; }

    [Column("flags")]
    public int Flags { get; set; }

    // Sql/0073_schema_gap_closure.sql. discord-oss ThreadMember.ts:49-51.
    [Column("user_id")]
    public long? UserId { get; set; }
}
