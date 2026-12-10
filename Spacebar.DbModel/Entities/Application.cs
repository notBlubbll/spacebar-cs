using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.applications (Database/0001_schema.sql).
[Table("applications", Schema = "dbo")]
public class Application
{
    [Column("id")]
    public long Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = string.Empty;

    [Column("icon")]
    public string? Icon { get; set; }

    [Column("description")]
    public string? Description { get; set; }

    [Column("summary")]
    public string? Summary { get; set; }

    [Column("type")]
    public string? Type { get; set; }

    [Column("hook")]
    public bool Hook { get; set; }

    [Column("bot_public")]
    public bool BotPublic { get; set; }

    [Column("bot_require_code_grant")]
    public bool BotRequireCodeGrant { get; set; }

    [Column("verify_key")]
    public string VerifyKey { get; set; } = string.Empty;

    [Column("flags")]
    public int Flags { get; set; }

    [Column("redirect_uris")]
    public string? RedirectUris { get; set; }

    [Column("rpc_application_state")]
    public int? RpcApplicationState { get; set; }

    [Column("store_application_state")]
    public int? StoreApplicationState { get; set; }

    [Column("verification_state")]
    public int? VerificationState { get; set; }

    [Column("interactions_endpoint_url")]
    public string? InteractionsEndpointUrl { get; set; }

    [Column("integration_public")]
    public bool? IntegrationPublic { get; set; }

    [Column("integration_require_code_grant")]
    public bool? IntegrationRequireCodeGrant { get; set; }

    [Column("discoverability_state")]
    public int? DiscoverabilityState { get; set; }

    [Column("discovery_eligibility_flags")]
    public int? DiscoveryEligibilityFlags { get; set; }

    [Column("tags")]
    public string? Tags { get; set; }

    [Column("cover_image")]
    public string? CoverImage { get; set; }

    [Column("install_params")]
    public string? InstallParams { get; set; }

    [Column("terms_of_service_url")]
    public string? TermsOfServiceUrl { get; set; }

    [Column("privacy_policy_url")]
    public string? PrivacyPolicyUrl { get; set; }

    [Column("owner_id")]
    public long OwnerId { get; set; }

    [Column("bot_user_id")]
    public long? BotUserId { get; set; }

    [Column("team_id")]
    public long? TeamId { get; set; }

    [Column("guild_id")]
    public long? GuildId { get; set; }

    [Column("custom_install_url")]
    public string? CustomInstallUrl { get; set; }

    // 0007_oauth2.sql. Nullable; omitted inserts stay NULL.
    [Column("client_secret_hash")]
    public string? ClientSecretHash { get; set; }

    // 0034_application_assets.sql. Nullable JSON list; omitted inserts stay NULL.
    [Column("assets")]
    public string? Assets { get; set; }

    // Sql/0073_schema_gap_closure.sql. discord-oss Application.ts:73,130,152-156.
    [Column("interactions_private_key")]
    public string? InteractionsPrivateKey { get; set; }

    [Column("integration_types_config")]
    public string? IntegrationTypesConfig { get; set; }

    [Column("widget_config")]
    public string? WidgetConfig { get; set; }

    [Column("widget_public")]
    public bool WidgetPublic { get; set; }

    // 0081_application_spec_fields.sql. Nullable; omitted inserts stay NULL.
    [Column("max_participants")]
    public int? MaxParticipants { get; set; }

    [Column("role_connections_verification_url")]
    public string? RoleConnectionsVerificationUrl { get; set; }
}
