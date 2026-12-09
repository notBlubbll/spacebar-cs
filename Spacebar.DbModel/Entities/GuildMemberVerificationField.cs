// SPDX-License-Identifier: AGPL-3.0-or-later
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.guild_member_verification_fields (Sql/0073_schema_gap_closure.sql).
// The typed shape of one entry in guilds.member_verification.form_fields;
// discord-oss defines it at src/schemas/api/guilds/GuildManagement.ts:197-219.
[Table("guild_member_verification_fields", Schema = "dbo")]
public sealed class GuildMemberVerificationField
{
    [Column("guild_id")] public long GuildId { get; set; }
    [Column("position")] public int Position { get; set; }
    [Column("field_type")] public string FieldType { get; set; } = string.Empty;
    [Column("label")] public string Label { get; set; } = string.Empty;
    [Column("description")] public string? Description { get; set; }
    [Column("automations")] public string? Automations { get; set; }
    [Column("required")] public bool Required { get; set; }
    [Column("values")] public string? Values { get; set; }
    [Column("choices")] public string? Choices { get; set; }
    [Column("placeholder")] public string? Placeholder { get; set; }
}
