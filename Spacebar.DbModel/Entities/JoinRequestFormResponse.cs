// SPDX-License-Identifier: AGPL-3.0-or-later
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.join_request_form_responses (Sql/0073_schema_gap_closure.sql).
// The typed shape of one entry in dbo.join_requests.form_responses, the member
// verification answers discord-oss validates in src/api/util/utility/joinRequests.ts.
[Table("join_request_form_responses", Schema = "dbo")]
public sealed class JoinRequestFormResponse
{
    [Column("join_request_id")] public long JoinRequestId { get; set; }
    [Column("position")] public int Position { get; set; }
    [Column("field_type")] public string FieldType { get; set; } = string.Empty;
    [Column("label")] public string Label { get; set; } = string.Empty;
    [Column("required")] public bool Required { get; set; }
    [Column("response")] public string? Response { get; set; }
}
