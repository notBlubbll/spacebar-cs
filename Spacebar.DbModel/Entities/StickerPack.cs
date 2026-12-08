using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.sticker_packs (Database/0001_schema.sql). The asset/cover sticker
// columns are string snowflakes in the SQL; only cover_sticker_fk_id is bigint.
[Table("sticker_packs", Schema = "dbo")]
public class StickerPack
{
    [Column("id")]
    public long Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = string.Empty;

    [Column("description")]
    public string? Description { get; set; }

    [Column("banner_asset_id")]
    public string? BannerAssetId { get; set; }

    [Column("cover_sticker_id")]
    public string? CoverStickerId { get; set; }

    [Column("cover_sticker_fk_id")]
    public long? CoverStickerFkId { get; set; }
}
