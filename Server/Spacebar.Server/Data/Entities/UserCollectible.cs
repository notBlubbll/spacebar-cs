using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.user_collectibles (Database/0005_discord_oss_features.sql).
// Inventory of free shop items; composite PK ([user_id], [sku_id]).
[Table("user_collectibles", Schema = "dbo")]
public class UserCollectible
{
    [Column("user_id")]
    public long UserId { get; set; }

    [Column("sku_id")]
    [MaxLength(255)]
    public string SkuId { get; set; } = string.Empty;

    [Column("item_type")]
    [MaxLength(50)]
    public string ItemType { get; set; } = string.Empty;

    [Column("purchased_at")]
    public DateTime PurchasedAt { get; set; }
}
