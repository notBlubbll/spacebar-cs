// SPDX-License-Identifier: AGPL-3.0-or-later
// Mirrors dbo.application_command_permissions (Database/0033_application_command_permissions.sql).
// Composite primary key (id, guild_id). Configured with attributes because the parent
// SpacebarDbContext.OnModelCreating cannot grow a new hook for this conversion slice.
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server.Data.Entities;

[Table("application_command_permissions", Schema = "dbo")]
[PrimaryKey(nameof(Id), nameof(GuildId))]
public sealed class ApplicationCommandPermission
{
    [Column("id")]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public long Id { get; set; }

    [Column("guild_id")]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public long GuildId { get; set; }

    [Column("application_id")]
    public long ApplicationId { get; set; }

    [Column("permissions")]
    public string Permissions { get; set; } = "[]";
}
