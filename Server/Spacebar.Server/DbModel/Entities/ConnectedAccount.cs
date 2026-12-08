using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.connected_accounts (Database/0001_schema.sql). External account
// link; [user_id] is nullable (unclaimed accounts).
[Table("connected_accounts", Schema = "dbo")]
public class ConnectedAccount
{
    [Column("id")]
    public long Id { get; set; }

    [Column("external_id")]
    public string ExternalId { get; set; } = string.Empty;

    [Column("user_id")]
    public long? UserId { get; set; }

    [Column("friend_sync")]
    public bool FriendSync { get; set; }

    [Column("name")]
    public string Name { get; set; } = string.Empty;

    [Column("revoked")]
    public bool Revoked { get; set; }

    [Column("show_activity")]
    public int ShowActivity { get; set; }

    [Column("type")]
    public string Type { get; set; } = string.Empty;

    [Column("verified")]
    public bool Verified { get; set; }

    [Column("visibility")]
    public int Visibility { get; set; }

    [Column("integrations")]
    public string Integrations { get; set; } = string.Empty;

    [Column("metadata")]
    public string? Metadata { get; set; }

    [Column("metadata_visibility")]
    public int MetadataVisibility { get; set; }

    [Column("two_way_link")]
    public bool TwoWayLink { get; set; }

    [Column("token_data")]
    public string? TokenData { get; set; }
}
