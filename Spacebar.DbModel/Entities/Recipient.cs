using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.recipients (Database/0001_schema.sql). Surrogate bigint [id] PK, not
// a composite (channel_id, user_id) key; distinct from dbo.former_recipients
// (FormerRecipient).
[Table("recipients", Schema = "dbo")]
public class Recipient
{
    [Column("id")]
    public long Id { get; set; }

    [Column("channel_id")]
    public long ChannelId { get; set; }

    [Column("user_id")]
    public long UserId { get; set; }

    [Column("closed")]
    public bool Closed { get; set; }

    // Added by Database/0019_chat_accounts_extra.sql. NULL until a message request is
    // stamped; batch-reject and the consent DELETE clear it back to NULL.
    [Column("message_request_timestamp", TypeName = "datetime2(6)")]
    public DateTime? MessageRequestTimestamp { get; set; }

    // Added by Database/0019_chat_accounts_extra.sql. Per-recipient group-DM warning flag.
    [Column("blocked_user_warning_dismissed")]
    public bool BlockedUserWarningDismissed { get; set; }
}
