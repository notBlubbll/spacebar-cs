using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.sessions (Database/0001_schema.sql). PK is the opaque [session_id] string.
[Table("sessions", Schema = "dbo")]
public class Session
{
    [Column("user_id")]
    public long UserId { get; set; }

    [Column("session_id")]
    public string SessionId { get; set; } = string.Empty;

    [Column("activities")]
    public string Activities { get; set; } = string.Empty;

    [Column("client_info")]
    public string ClientInfo { get; set; } = string.Empty;

    [Column("status")]
    public string Status { get; set; } = string.Empty;

    [Column("client_status")]
    public string ClientStatus { get; set; } = string.Empty;

    [Column("is_admin_session")]
    public bool IsAdminSession { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    [Column("last_seen")]
    public DateTime? LastSeen { get; set; }

    [Column("last_seen_ip")]
    public string? LastSeenIp { get; set; }

    [Column("last_seen_location")]
    public string? LastSeenLocation { get; set; }

    [Column("last_seen_location_info")]
    public string? LastSeenLocationInfo { get; set; }

    [Column("session_nickname")]
    public string? SessionNickname { get; set; }
}
