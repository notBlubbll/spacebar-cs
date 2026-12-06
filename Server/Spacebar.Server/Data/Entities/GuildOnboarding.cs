// SPDX-License-Identifier: AGPL-3.0-or-later
// Mirrors dbo.guild_onboarding and dbo.guild_onboarding_responses (Database/0011_guild_onboarding.sql).
// discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 stores GuildOnboarding (prompt/option/channel/role
// graph) and GuildOnboardingResponses as JSON blobs directly on the Guild and Member TypeORM entities. This
// port keeps dbo.guilds/dbo.members untouched (they belong to other modules) and uses these sibling tables
// instead; Guilds/Onboarding.cs is the actual HTTP surface and reads/writes them with the JSON-merge raw SQL
// the project's EF-vs-raw rule calls for, not LINQ. The entities below exist so the tables have an explicit,
// validated key in SpacebarDbContext's model (see SpacebarDbContext.Onboarding.cs for why the usual
// OnModelCreatingOnboarding(modelBuilder) call is not yet wired into SpacebarDbContext.cs, and why that does
// not matter: [PrimaryKey]/[DatabaseGenerated] below configure the key without it).
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server.Data.Entities;

[Table("guild_onboarding", Schema = "dbo")]
[PrimaryKey(nameof(GuildId))]
public class GuildOnboarding
{
    [Column("guild_id")]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public long GuildId { get; set; }

    // JSON array of { id, type, title, single_select, required, in_onboarding, disabled?, options:[...] }.
    [Column("prompts")]
    public string Prompts { get; set; } = "[]";

    // JSON array of channel id strings.
    [Column("default_channel_ids")]
    public string DefaultChannelIds { get; set; } = "[]";

    [Column("enabled")]
    public bool Enabled { get; set; }

    [Column("mode")]
    public int Mode { get; set; }

    [Column("updated_at")]
    public DateTime UpdatedAt { get; set; }
}

// Per-member onboarding progress/answers, keyed by (guild_id, user_id). Kept out of dbo.members (owned by
// another module); the onboarding-responses handler also flips COMPLETED/STARTED bits on members.flags
// directly via raw SQL (no Member.cs entity change needed for that).
[Table("guild_onboarding_responses", Schema = "dbo")]
[PrimaryKey(nameof(GuildId), nameof(UserId))]
public class GuildOnboardingResponse
{
    [Column("guild_id")]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public long GuildId { get; set; }

    [Column("user_id")]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public long UserId { get; set; }

    // JSON array of selected option id strings.
    [Column("responses")]
    public string Responses { get; set; } = "[]";

    // JSON object: prompt id -> seen version (number).
    [Column("prompts_seen")]
    public string PromptsSeen { get; set; } = "{}";

    // JSON object: option id -> seen version (number).
    [Column("responses_seen")]
    public string ResponsesSeen { get; set; } = "{}";

    [Column("updated_at")]
    public DateTime UpdatedAt { get; set; }
}
