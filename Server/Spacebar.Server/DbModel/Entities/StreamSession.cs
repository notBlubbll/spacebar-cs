using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.stream_sessions (Database/0001_schema.sql).
[Table("stream_sessions", Schema = "dbo")]
public class StreamSession
{
    [Column("id")]
    public long Id { get; set; }

    [Column("stream_id")]
    public long StreamId { get; set; }

    [Column("user_id")]
    public long UserId { get; set; }

    [Column("token")]
    public string? Token { get; set; }

    [Column("session_id")]
    public string SessionId { get; set; } = string.Empty;

    [Column("used")]
    public bool Used { get; set; }
}
