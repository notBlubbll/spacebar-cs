// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-userdoccers pages/resources/application.mdx -- fills the Routes documented at
// https://docs.discord.food/resources/application that Spacebar did not serve natively.
//
// Every handler lives on the ApplicationEndpoints partial so it can reuse that file's
// Request/Run session+OAuth plumbing, FindApp/ProjectApp projections and GuildError mapping.
// ApplicationDocGapsEndpoints.Map is the Program.cs entry point.
//
// Routes in this file (docs citations in each section):
//   POST   /applications/{application.id}/request-additional-intents
//   GET    /applications/{application.id}/discoverability-state
//   GET    /activities/{application.id}/test-mode
//   POST   /applications/{application.id}/set-embedded
//   GET    /activities/{application.id}/instances/{channel.id}
//   POST   /applications/{application.id}/proxy-config
//   GET    /applications/{application.id}/assets
//   POST   /applications/{application.id}/assets/upload
//   POST   /applications/{application.id}/assets
//   PATCH  /applications/{application.id}/{application_asset.key}
//   DELETE /applications/{application.id}/{application_asset.key}
//   GET    /guilds/{guild.id}/applications
//   POST   /unverified-applications
//   POST   /unverified-applications/icons
//   GET    /applications/{application.id}/managed-links/
//   POST   /applications/{application.id}/managed-links/
//   GET    /applications/{application.id}/managed-links/{activity_link.id}
//   PATCH  /applications/{application.id}/managed-links/{activity_link.id}
//   DELETE /applications/{application.id}/managed-links/{activity_link.id}
//   POST   /applications/{application.id}/quick-links/
//   GET    /applications/{application.id}/quick-links/{activity_link.id}
//   GET    /applications/{application.id}/verification
//   POST   /applications/{application.id}/auto-verification
//   GET    /social-sdk/releases
//   GET    /social-sdk/releases/{sdk_release.version}
//   POST   /applications/{application.id}/social-sdk/enable
//   GET    /applications/{application.id}/external-identity-provider-configurations
//   PUT    /applications/{application.id}/external-identity-provider-configurations/{identity_provider_type}
//   DELETE /applications/{application.id}/external-identity-provider-configurations/{identity_provider_type}
//   GET    /applications/{application.id}/can-delete
//   POST   /applications/{application.id}/transfer (replaces the unconstrained stub projection)
//
// Persistence: the documented resources below have no native table, so one small side table
// (created lazily like ApplicationMedia.EnsureActivityColumns) holds them as JSON documents.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static class ApplicationDocGapsEndpoints
{
    // Program.cs entry point. The handlers are on the ApplicationEndpoints partial (see above).
    public static void Map(WebApplication app) => ApplicationEndpoints.MapApplicationDocGaps(app);
}

public static partial class ApplicationEndpoints
{
    public static void MapApplicationDocGaps(WebApplication app)
    {
        void Map(string method, string path, Func<Request, Task<IResult>> handler) =>
            app.MapMethods(path, [method], (Func<HttpContext, Task<IResult>>)(context => Run(context, handler)));
        void MapOAuth(string method, string path, string[] scopes, Func<Request, Task<IResult>> handler) =>
            app.MapMethods(path, [method], (Func<HttpContext, Task<IResult>>)(context => Run(context, handler, scopes)));

        Map("POST", App + "/request-additional-intents", DocGapRequestAdditionalIntents);
        Map("GET", App + "/discoverability-state", DocGapDiscoverabilityState);
        Map("GET", "/api/activities/{appId:long}/test-mode", DocGapTestMode);
        Map("POST", App + "/set-embedded", DocGapSetEmbedded);
        Map("GET", "/api/activities/{appId:long}/instances/{channelId:long}", DocGapActivityInstances);
        // The existing ProxyConfig handler already accepts every non-GET method; the docs route is POST.
        Map("POST", App + "/proxy-config", ProxyConfig);
        Map("GET", App + "/assets", DocGapAssets);
        Map("POST", App + "/assets/upload", DocGapAssetUpload);
        Map("POST", App + "/assets", DocGapAssetCreate);
        Map("PATCH", App + "/{key}", DocGapAssetByKey);
        Map("DELETE", App + "/{key}", DocGapAssetByKey);
        Map("GET", "/api/guilds/{guildId:long}/applications", DocGapGuildApplications);
        Map("POST", "/api/unverified-applications", DocGapUnverifiedReport);
        Map("POST", "/api/unverified-applications/icons", DocGapUnverifiedIcon);
        Map("GET", App + "/managed-links", DocGapManagedLinks);
        Map("POST", App + "/managed-links", DocGapManagedLinks);
        Map("GET", App + "/managed-links/{linkId}", DocGapManagedLink);
        Map("PATCH", App + "/managed-links/{linkId}", DocGapManagedLink);
        Map("DELETE", App + "/managed-links/{linkId}", DocGapManagedLink);
        MapOAuth("POST", App + "/quick-links", OAuth2Routes.AllScopes, DocGapQuickLinkCreate);
        // Documented unauthenticated: reads one quick link by composite id, no session needed.
        app.MapGet("/api/applications/{appId:long}/quick-links/{linkId}", DocGapQuickLinkPublic)
            .WithMetadata(new Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute());
        Map("GET", App + "/verification", DocGapVerificationEligibility);
        Map("POST", App + "/auto-verification", DocGapAutoVerification);
        Map("GET", "/api/social-sdk/releases", DocGapSdkReleases);
        Map("GET", "/api/social-sdk/releases/{version}", DocGapSdkRelease);
        Map("POST", App + "/social-sdk/enable", DocGapEnableSocialSdk);
        Map("GET", App + "/external-identity-provider-configurations", DocGapIdentityProviders);
        Map("PUT", App + "/external-identity-provider-configurations/{providerType}", DocGapIdentityProviders);
        Map("DELETE", App + "/external-identity-provider-configurations/{providerType}", DocGapIdentityProviders);
        Map("GET", App + "/can-delete", DocGapCanDelete);
        // More specific than the ApplicationsMissing all-method stub /applications/{id}/transfer,
        // so ASP.NET routing picks this constrained endpoint for numeric application ids.
        Map("POST", App + "/transfer", DocGapTransfer);
    }

    // ---- shared plumbing ----------------------------------------------------------------------

    // Lazy side table for documented application resources without a native table. Same pattern
    // as ApplicationMedia.EnsureActivityColumns: creation is idempotent and runs in-transaction.
    private static Task<int> DocGapEnsureState(Request r) => r.Db.Write("""
        IF OBJECT_ID(N'dbo.application_doc_state', N'U') IS NULL
        BEGIN
            BEGIN TRY
                CREATE TABLE dbo.application_doc_state (
                    application_id bigint NOT NULL,
                    kind nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    item_key nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    value nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    updated_at datetime2(7) NOT NULL CONSTRAINT df_application_doc_state_updated_at DEFAULT (SYSUTCDATETIME()),
                    CONSTRAINT pk_application_doc_state PRIMARY KEY (application_id, kind, item_key)
                );
            END TRY
            BEGIN CATCH
                IF OBJECT_ID(N'dbo.application_doc_state', N'U') IS NULL THROW;
            END CATCH
        END
        """);

    private static async Task<List<GuildRow>> DocGapStateRows(Request r, long appId, string kind) =>
        await r.Db.Rows("SELECT item_key,value,updated_at FROM dbo.application_doc_state WHERE application_id=@a AND kind=@k ORDER BY item_key",
            ("a", appId), ("k", kind));

    private static async Task<GuildRow?> DocGapStateRow(Request r, long appId, string kind, string key) =>
        (await r.Db.Rows("SELECT item_key,value,updated_at FROM dbo.application_doc_state WHERE application_id=@a AND kind=@k AND item_key=@i",
            ("a", appId), ("k", kind), ("i", key))).SingleOrDefault();

    private static async Task DocGapStatePut(Request r, long appId, string kind, string key, string json) =>
        await r.Db.Write("""
            UPDATE dbo.application_doc_state SET value=@v, updated_at=SYSUTCDATETIME()
            WHERE application_id=@a AND kind=@k AND item_key=@i;
            IF @@ROWCOUNT=0 INSERT INTO dbo.application_doc_state (application_id,kind,item_key,value)
            VALUES (@a,@k,@i,@v);
            """, ("a", appId), ("k", kind), ("i", key), ("v", json));

    private static async Task DocGapStateDelete(Request r, long appId, string kind, string key) =>
        await r.Db.Write("DELETE FROM dbo.application_doc_state WHERE application_id=@a AND kind=@k AND item_key=@i",
            ("a", appId), ("k", kind), ("i", key));

    private static JsonElement DocGapValue(GuildRow row) => JsonSerializer.Deserialize<JsonElement>((string)row["value"]!);

    private static string? DocGapOptionalText(JsonElement obj, string field, int min, int max) =>
        obj.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.Null
            ? GuildInput.String(value, field, min, max) : null;

    private static string DocGapVisibility(JsonElement body)
    {
        if (!body.TryGetProperty("visibility", out var value) || value.ValueKind == JsonValueKind.Null) return "private";
        string visibility = GuildInput.String(value, "visibility", 1, 10);
        return visibility is "public" or "private" ? visibility : throw GuildError.Invalid("visibility");
    }

    private static async Task<bool> DocGapTeamMember(Request r, long teamId, long userId) =>
        await r.Db.Scalar("SELECT 1 FROM dbo.team_members WHERE team_id=@t AND user_id=@u AND membership_state=2",
            ("t", teamId), ("u", userId)) != null;

    // Owner, accepted member of the owning team, or (unless ownerOnly) the application's bot.
    private static async Task<GuildRow> DocGapApp(Request r, bool ownerOnly = true)
    {
        var app = await FindApp(r, r.Id("appId"));
        if (r.OAuth is { } oauth)
        {
            if (oauth.ApplicationId != app.Id()) throw new GuildError(403, 50001, "Missing Access");
            return app;
        }
        if (app.Id("owner_id") == r.User) return app;
        if (app["team_id"] is not null && await DocGapTeamMember(r, app.Id("team_id"), r.User)) return app;
        if (!ownerOnly && app["bot_user_id"] is not null && app.Id("bot_user_id") == r.User) return app;
        throw AppDenied();
    }

    private static async Task<(string Hash, string Mime)> DocGapImage(Request r, string category, long id, JsonElement value)
    {
        string mime = "image/png";
        if (value.ValueKind == JsonValueKind.String && value.GetString() is { } text && text.StartsWith("data:image/", StringComparison.Ordinal))
        {
            int semicolon = text.IndexOf(';', 5);
            if (semicolon > 5) mime = text[5..semicolon];
        }
        string hash = await Image(r, category, id, value) ?? throw GuildError.Invalid("image");
        return (hash, mime);
    }

    // ---- POST /applications/{application.id}/request-additional-intents -----------------------

    private static async Task<IResult> DocGapRequestAdditionalIntents(Request r)
    {
        var app = await DocGapApp(r);
        var body = await r.Body();
        GuildInput.Only(body, "application_description", "intents_flags_requested",
            "intents_gateway_presence_use_case_description", "intents_gateway_presence_use_case_supplemental_material_description",
            "intents_gateway_presence_store_off_platform", "intents_gateway_presence_retention",
            "intents_gateway_presence_encrypted", "intents_gateway_presence_opt_out_stored", "intents_gateway_presence_contact_deletion",
            "intents_gateway_guild_members_use_case_description", "intents_gateway_guild_members_use_case_supplemental_material_description",
            "intents_gateway_guild_members_store_off_platform", "intents_gateway_guild_members_retention",
            "intents_gateway_guild_members_encrypted", "intents_gateway_guild_members_contact_deletion",
            "intents_gateway_message_content_use_case_description", "intents_gateway_message_content_use_case_supplemental_material_description",
            "intents_gateway_message_content_store_off_platform", "intents_gateway_message_content_retention",
            "intents_gateway_message_content_encrypted", "intents_gateway_message_content_opt_out_stored",
            "intents_gateway_message_content_ai_training", "intents_gateway_message_content_privacy_policy_public",
            "intents_gateway_message_content_privacy_policy_location", "intents_gateway_message_content_privacy_policy_example",
            "intents_gateway_message_content_contact_deletion");
        string description = RequiredText(body, "application_description", 50, 2000);
        const int presence = 1 << 12, members = 1 << 14, content = 1 << 18, supported = presence | members | content;
        int requested = body.TryGetProperty("intents_flags_requested", out var flags) && flags.ValueKind != JsonValueKind.Null
            ? GuildInput.Number(flags, "intents_flags_requested", 0, int.MaxValue) : 0;
        if ((requested & ~supported) != 0) throw GuildError.Invalid("intents_flags_requested");
        // Text lengths: use-case 50-2000, supplemental 5-2000, data-handling 25-2000.
        foreach (var (field, min, max) in new[] {
            ("intents_gateway_presence_use_case_description", 50, 2000),
            ("intents_gateway_presence_use_case_supplemental_material_description", 5, 2000),
            ("intents_gateway_presence_contact_deletion", 25, 2000),
            ("intents_gateway_guild_members_use_case_description", 50, 2000),
            ("intents_gateway_guild_members_use_case_supplemental_material_description", 5, 2000),
            ("intents_gateway_guild_members_contact_deletion", 25, 2000),
            ("intents_gateway_message_content_use_case_description", 50, 2000),
            ("intents_gateway_message_content_use_case_supplemental_material_description", 5, 2000),
            ("intents_gateway_message_content_privacy_policy_location", 25, 2000),
            ("intents_gateway_message_content_privacy_policy_example", 25, 2000),
            ("intents_gateway_message_content_contact_deletion", 25, 2000) })
            DocGapOptionalText(body, field, min, max);
        foreach (var prop in body.EnumerateObject())
            if (prop.Name.Contains("store_off_platform", StringComparison.Ordinal) || prop.Name.Contains("retention", StringComparison.Ordinal) ||
                prop.Name.Contains("encrypted", StringComparison.Ordinal) || prop.Name.Contains("opt_out_stored", StringComparison.Ordinal) ||
                prop.Name.Contains("ai_training", StringComparison.Ordinal) || prop.Name.Contains("privacy_policy_public", StringComparison.Ordinal))
                if (prop.Value.ValueKind != JsonValueKind.Null) GuildInput.Bool(prop.Value, prop.Name);
        await DocGapEnsureState(r);
        await DocGapStatePut(r, app.Id(), "intent_request", "latest", JsonSerializer.Serialize(new {
            application_description = description,
            intents_flags_requested = requested,
            request = JsonSerializer.Deserialize<JsonElement>(body.GetRawText()),
            requested_at = DateTime.UtcNow,
        }));
        return Results.NoContent();
    }

    // ---- GET /applications/{application.id}/discoverability-state -----------------------------

    private static async Task<IResult> DocGapDiscoverabilityState(Request r)
    {
        var app = await DocGapApp(r);
        var row = (await r.Db.Rows("SELECT discoverability_state,discovery_eligibility_flags FROM dbo.applications WHERE id=@id",
            ("id", app.Id()))).Single();
        var locale = await Locale(r);
        var bad = (await r.Db.Rows($"SELECT {CommandFields} FROM dbo.application_commands c WHERE c.application_id=@a AND c.guild_id IS NULL AND c.nsfw=1 ORDER BY c.id",
            ("a", app.Id()))).Select(command => (object)ProjectCommand(command, locale)).ToArray();
        return Results.Json(new {
            discoverability_state = row["discoverability_state"],
            discovery_eligibility_flags = row["discovery_eligibility_flags"],
            bad_commands = bad,
        });
    }

    // ---- GET /activities/{application.id}/test-mode -------------------------------------------

    private static async Task<IResult> DocGapTestMode(Request r)
    {
        await DocGapApp(r);
        return Results.NoContent();
    }

    // ---- POST /applications/{application.id}/set-embedded -------------------------------------

    private static async Task<IResult> DocGapSetEmbedded(Request r)
    {
        var app = await DocGapApp(r);
        var body = await r.Body();
        GuildInput.Only(body, "embedded");
        bool embedded = GuildInput.Bool(body.TryGetProperty("embedded", out var value) ? value : throw GuildError.Invalid("embedded"), "embedded");
        // Application Flags: 1 << 17 EMBEDDED (pages/resources/application.mdx#application-flags).
        const int embeddedBit = 1 << 17;
        int flags = embedded ? app.Int("flags") | embeddedBit : app.Int("flags") & ~embeddedBit;
        await r.Db.Update("applications", new Dictionary<string, object?> { ["flags"] = flags }, "id=@id", ("id", app.Id()));
        if (embedded) await EnableApplicationActivity(r, app.Id());
        return Results.NoContent();
    }

    // ---- GET /activities/{application.id}/instances/{channel.id} ------------------------------
    // Deprecated in the docs, replaced by Get Embedded Activity Instance.

    private static async Task DocGapRequireAppBot(Request r, long appId)
    {
        if (r.User == appId) return;
        await using var ef = EfApplicationReads.Bound(r.Connection, r.Transaction);
        if (!await ef.Applications.AsNoTracking().AnyAsync(a => a.Id == appId && a.BotUserId == r.User, r.Ct))
            throw GuildError.NotMember();
    }

    private static async Task<IResult> DocGapActivityInstances(Request r)
    {
        long appId = r.Id("appId"), channelId = r.Id("channelId");
        await DocGapRequireAppBot(r, appId);
        var rows = await r.Db.Rows("SELECT id,application_id,channel_id,guild_id FROM dbo.activity_instances WHERE application_id=@a AND channel_id=@c ORDER BY id",
            ("a", appId), ("c", channelId));
        var instances = new List<object>(rows.Count);
        foreach (var row in rows)
        {
            long instanceId = row.Id();
            long? guildId = row["guild_id"] == null ? null : row.Id("guild_id");
            string locationId = guildId is long guild ? $"gc-{Snow(guild)}-{Snow(channelId)}" : $"pc-{Snow(channelId)}";
            var users = (await r.Db.Rows("SELECT user_id FROM dbo.activity_instance_participants WHERE instance_id=@i ORDER BY joined_at,id",
                ("i", instanceId))).Select(p => p["user_id"]).ToArray();
            var instance = new Dictionary<string, object?> {
                ["application_id"] = Snow(appId),
                ["instance_id"] = $"i-{Snow(instanceId)}-{locationId}",
                ["channel_id"] = Snow(channelId),
                ["users"] = users,
            };
            if (guildId is long g) instance["guild_id"] = Snow(g);
            instances.Add(instance);
        }
        return Results.Json(new { instances });
    }

    // ---- application assets -------------------------------------------------------------------

    private static object DocGapMetadata(GuildRow? cloud, string mime = "application/octet-stream") => new {
        content_type = cloud?["content_type"] as string ?? mime,
        height = cloud == null ? 0 : Convert.ToInt32(cloud["height"] ?? 0, CultureInfo.InvariantCulture),
        width = cloud == null ? 0 : Convert.ToInt32(cloud["width"] ?? 0, CultureInfo.InvariantCulture),
        is_animated = (cloud?["content_type"] as string)?.EndsWith("gif", StringComparison.OrdinalIgnoreCase) == true,
    };

    private static Dictionary<string, object?> DocGapAssetShape(string assetId, string key, object metadata, string visibility) => new() {
        ["asset_id"] = assetId,
        ["asset_type"] = "image",
        ["key"] = key,
        ["metadata"] = metadata,
        ["updated_at"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
        ["visibility"] = visibility,
    };

    private static async Task<GuildRow?> DocGapCloudUpload(Request r, string uploadFilename) =>
        (await r.Db.Rows("SELECT content_type,height,width,size FROM dbo.cloud_attachments WHERE upload_filename=@p AND user_id=@u",
            ("p", uploadFilename), ("u", r.User))).SingleOrDefault();

    // docs: GET /applications/{application.id}/assets (supportsBot)
    private static async Task<IResult> DocGapAssets(Request r)
    {
        var app = await DocGapApp(r, false);
        await DocGapEnsureState(r);
        var rows = await DocGapStateRows(r, app.Id(), "asset");
        return Results.Json(rows.Select(row => DocGapValue(row)).ToArray());
    }

    // docs: POST /applications/{application.id}/assets/upload (supportsBot) -- cloud upload reservation.
    private static async Task<IResult> DocGapAssetUpload(Request r)
    {
        var app = await DocGapApp(r, false);
        var body = await r.Body();
        GuildInput.Only(body, "filename", "file_size");
        string filename = RequiredText(body, "filename", 1, 1024);
        int size = GuildInput.Number(body.TryGetProperty("file_size", out var sizeValue) ? sizeValue : throw GuildError.Invalid("file_size"), "file_size", 0, int.MaxValue);
        string clean = MediaStore.CleanName(filename);
        if (!MediaStore.Safe(clean)) throw GuildError.Invalid("filename");
        var policy = await CdnPolicy.Load(r.Http, r.Connection, r.Ct);
        string batch = "CLOUD_" + Snow(r.User) + "_" + RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", 128);
        string clientId = Snow(r.Next());
        string path = $"{Snow(app.Id())}/{batch}/{clientId}/{clean}";
        await using var ef = EfApplicationReads.Bound(r.Connection, r.Transaction);
        ef.CloudAttachments.Add(new CloudAttachment {
            Id = r.Next(), UserId = r.User, ChannelId = app.Id(), UploadFilename = path,
            UserAttachmentId = clientId, UserFilename = clean, UserFileSize = size,
        });
        await ef.SaveChangesAsync(r.Ct);
        // Cloud Attachment Object (pages/topics/cloud-uploads.mdx): upload_url + upload_filename.
        return Results.Json(new[] { new { upload_url = policy.Endpoint(r.Http) + "/attachments/" + path, upload_filename = path } });
    }

    // docs: POST /applications/{application.id}/assets (supportsBot)
    private static async Task<IResult> DocGapAssetCreate(Request r)
    {
        var app = await DocGapApp(r, false);
        var body = await r.Body();
        GuildInput.Only(body, "key", "uploaded_filename", "visibility");
        string key = RequiredText(body, "key", 1, 256).Trim();
        if (key.Length == 0 || key.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))) throw GuildError.Invalid("key");
        string uploaded = RequiredText(body, "uploaded_filename", 1, 1024);
        string visibility = DocGapVisibility(body);
        await DocGapEnsureState(r);
        if (await DocGapStateRow(r, app.Id(), "asset", key) != null) throw GuildError.Invalid("key");
        var cloud = await DocGapCloudUpload(r, uploaded);
        var asset = DocGapAssetShape(Snow(r.Next()), key, DocGapMetadata(cloud), visibility);
        await DocGapStatePut(r, app.Id(), "asset", key, JsonSerializer.Serialize(asset));
        return Results.Json(asset);
    }

    // docs: PATCH|DELETE /applications/{application.id}/{application_asset.key} (supportsBot)
    private static async Task<IResult> DocGapAssetByKey(Request r)
    {
        var app = await DocGapApp(r, false);
        string key = (string)r.Http.Request.RouteValues["key"]!;
        await DocGapEnsureState(r);
        var row = await DocGapStateRow(r, app.Id(), "asset", key) ?? throw new GuildError(404, 0, "Unknown Asset");
        if (r.Method == "DELETE")
        {
            await DocGapStateDelete(r, app.Id(), "asset", key);
            return Results.NoContent();
        }
        var body = await r.Body();
        GuildInput.Only(body, "uploaded_filename", "visibility");
        var asset = JsonSerializer.Deserialize<Dictionary<string, object?>>((string)row["value"]!)!;
        if (body.TryGetProperty("visibility", out _)) asset["visibility"] = DocGapVisibility(body);
        if (body.TryGetProperty("uploaded_filename", out var uploaded) && uploaded.ValueKind != JsonValueKind.Null)
        {
            string uploadFilename = GuildInput.String(uploaded, "uploaded_filename", 1, 1024);
            asset["metadata"] = DocGapMetadata(await DocGapCloudUpload(r, uploadFilename));
        }
        asset["updated_at"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        await DocGapStatePut(r, app.Id(), "asset", key, JsonSerializer.Serialize(asset));
        return Results.Json(asset);
    }

    // ---- GET /guilds/{guild.id}/applications ---------------------------------------------------

    private static async Task<object?> DocGapTeam(Request r, long teamId)
    {
        var rows = await r.Db.Rows("""
            SELECT CONVERT(varchar(20),t.id) AS id,t.icon,t.name,CONVERT(varchar(20),t.owner_user_id) AS owner_user_id,
                JSON_QUERY((SELECT CONVERT(varchar(20),m.id) AS id,m.membership_state,JSON_QUERY(m.permissions) AS permissions,
                                   m.role,CONVERT(varchar(20),m.team_id) AS team_id,CONVERT(varchar(20),m.user_id) AS user_id
                            FROM dbo.team_members m WHERE m.team_id=t.id ORDER BY m.id FOR JSON PATH, INCLUDE_NULL_VALUES)) AS members
            FROM dbo.teams t WHERE t.id=@t
            """, ("t", teamId));
        if (rows.Count == 0) return null;
        var row = rows.Single();
        return new {
            id = row["id"], icon = row["icon"], name = row["name"], owner_user_id = row["owner_user_id"],
            members = row["members"] is string json ? JsonSerializer.Deserialize<JsonElement>(json) : (object?)null,
        };
    }

    private static async Task<IResult> DocGapGuildApplications(Request r)
    {
        long guildId = r.Id("guildId");
        await r.Guild.Authority(guildId, GuildPerm.Guild);
        var query = r.Http.Request.Query;
        int? type = null;
        if (query.TryGetValue("type", out var typeText) && typeText.ToString() is { Length: > 0 } rawType)
            // Application Type (discord-userdoccers#635): only documented values filter.
            type = int.TryParse(rawType, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedType) && ApplicationTypes.IsKnown(parsedType)
                ? parsedType : throw GuildError.Invalid("type");
        if (query.TryGetValue("channel_id", out var channelText) && channelText.ToString() is { Length: > 0 } rawChannel)
            GuildInput.Id(rawChannel, "channel_id");
        bool includeTeam = query.TryGetValue("include_team", out var teamText) && teamText.ToString() is "true" or "1";
        var ids = await r.Db.Rows("""
            SELECT id FROM dbo.applications
            WHERE guild_id=@g AND (@t IS NULL OR TRY_CONVERT(int,type)=@t)
            ORDER BY id
            """, ("g", guildId), ("t", type));
        var result = new List<object>(ids.Count);
        foreach (var row in ids)
        {
            var app = await FindApp(r, row.Id());
            var projected = await ProjectApp(r, app);
            if (includeTeam && app["team_id"] is not null &&
                (app.Id("owner_id") == r.User || await DocGapTeamMember(r, app.Id("team_id"), r.User)))
                projected["team"] = await DocGapTeam(r, app.Id("team_id"));
            result.Add(projected);
        }
        return Results.Json(result);
    }

    // ---- unverified applications --------------------------------------------------------------

    // docs: POST /unverified-applications
    private static async Task<IResult> DocGapUnverifiedReport(Request r)
    {
        var body = await r.Body();
        GuildInput.Only(body, "report_version", "name", "icon", "os", "executable", "publisher", "distributor_application");
        if (body.TryGetProperty("report_version", out var version) && version.ValueKind != JsonValueKind.Null)
            GuildInput.Number(version, "report_version", 0, int.MaxValue);
        string name = RequiredText(body, "name", 2, 100);
        string icon = RequiredText(body, "icon", 32, 32);
        if (!icon.All(Uri.IsHexDigit)) throw GuildError.Invalid("icon");
        string os = RequiredText(body, "os", 2, 10);
        if (os is not ("win32" or "darwin" or "linux")) throw GuildError.Invalid("os");
        string? executable = DocGapOptionalText(body, "executable", 0, 1024);
        string? publisher = DocGapOptionalText(body, "publisher", 2, 100);
        string? distributor = null, sku = null;
        if (body.TryGetProperty("distributor_application", out var distributorApp) && distributorApp.ValueKind != JsonValueKind.Null)
        {
            GuildInput.Only(distributorApp, "distributor", "sku");
            distributor = RequiredText(distributorApp, "distributor", 1, 100);
            sku = DocGapOptionalText(distributorApp, "sku", 1, 256);
        }
        string hash = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(
            $"{name.ToLowerInvariant()}|{os}|{executable?.ToLowerInvariant()}")));
        await DocGapEnsureState(r);
        await DocGapStatePut(r, 0, "unverified_application", hash, JsonSerializer.Serialize(new {
            name, os, executable, publisher,
            distributor_application = distributor == null ? null : new { distributor, sku },
            icon = icon.ToLowerInvariant(), reported_by = Snow(r.User), reported_at = DateTime.UtcNow,
        }));
        bool iconKnown = await DocGapStateRow(r, 0, "unverified_icon", hash) != null;
        // Application Missing Data Type: icon is missing until Upload Unverified Application Icon runs.
        return Results.Json(new { name, hash, missing_data = iconKnown ? Array.Empty<string>() : new[] { "icon" } });
    }

    // docs: POST /unverified-applications/icons
    private static async Task<IResult> DocGapUnverifiedIcon(Request r)
    {
        var body = await r.Body();
        GuildInput.Only(body, "application_name", "application_hash", "icon");
        string name = RequiredText(body, "application_name", 1, 100);
        string hash = RequiredText(body, "application_hash", 1, 64);
        if (!body.TryGetProperty("icon", out var icon)) throw GuildError.Invalid("icon");
        var (iconHash, _) = await DocGapImage(r, "unverified-app-icons", r.Next(), icon);
        await DocGapEnsureState(r);
        await DocGapStatePut(r, 0, "unverified_icon", hash, JsonSerializer.Serialize(new {
            application_name = name, icon_hash = iconHash, uploaded_at = DateTime.UtcNow,
        }));
        return Results.NoContent();
    }

    // ---- activity links (managed + quick) -----------------------------------------------------

    private static async Task<string> DocGapLinkImage(Request r, long appId, JsonElement body, bool managed)
    {
        if (!body.TryGetProperty("image", out var image)) throw GuildError.Invalid("image");
        var (hash, mime) = await DocGapImage(r, "app-assets", appId, image);
        var asset = DocGapAssetShape(Snow(r.Next()), hash, DocGapMetadata(null, mime), "public");
        await DocGapStatePut(r, appId, "asset", hash, JsonSerializer.Serialize(asset));
        return managed ? (string)asset["asset_id"]! : hash;
    }

    private static async Task<(string Title, string Description, string? CustomId)> DocGapLinkInput(Request r, JsonElement body)
    {
        GuildInput.Only(body, "custom_id", "description", "image", "title");
        string title = RequiredText(body, "title", 1, 32);
        string description = RequiredText(body, "description", 1, 64);
        string? customId = DocGapOptionalText(body, "custom_id", 1, 256);
        return (title, description, customId);
    }

    // docs: GET|POST /applications/{application.id}/managed-links/
    private static async Task<IResult> DocGapManagedLinks(Request r)
    {
        var app = await DocGapApp(r);
        await DocGapEnsureState(r);
        if (r.Method == "GET")
            return Results.Json((await DocGapStateRows(r, app.Id(), "managed_link")).Select(row => DocGapValue(row)).ToArray());
        var body = await r.Body();
        var (title, description, customId) = await DocGapLinkInput(r, body);
        string assetId = await DocGapLinkImage(r, app.Id(), body, managed: true);
        string linkId = "0-" + Snow(r.Next());
        var link = new Dictionary<string, object?> {
            ["application_id"] = Snow(app.Id()), ["link_id"] = linkId, ["asset_id"] = assetId,
            ["title"] = title, ["description"] = description, ["custom_id"] = customId, ["primary_cta"] = null,
        };
        await DocGapStatePut(r, app.Id(), "managed_link", linkId, JsonSerializer.Serialize(link));
        return Results.Json(link);
    }

    // docs: GET|PATCH|DELETE /applications/{application.id}/managed-links/{activity_link.id}
    private static async Task<IResult> DocGapManagedLink(Request r)
    {
        var app = await DocGapApp(r);
        await DocGapEnsureState(r);
        string linkId = (string)r.Http.Request.RouteValues["linkId"]!;
        var row = await DocGapStateRow(r, app.Id(), "managed_link", linkId) ?? throw new GuildError(404, 0, "Unknown Activity Link");
        if (r.Method == "GET") return Results.Json(DocGapValue(row));
        if (r.Method == "DELETE")
        {
            await DocGapStateDelete(r, app.Id(), "managed_link", linkId);
            return Results.NoContent();
        }
        var body = await r.Body();
        GuildInput.Only(body, "custom_id", "description", "image", "title");
        var link = JsonSerializer.Deserialize<Dictionary<string, object?>>((string)row["value"]!)!;
        if (body.TryGetProperty("title", out _)) link["title"] = RequiredText(body, "title", 1, 32);
        if (body.TryGetProperty("description", out _)) link["description"] = RequiredText(body, "description", 1, 64);
        if (body.TryGetProperty("custom_id", out var customId)) link["custom_id"] = customId.ValueKind == JsonValueKind.Null ? null : GuildInput.String(customId, "custom_id", 1, 256);
        if (body.TryGetProperty("image", out _)) link["asset_id"] = await DocGapLinkImage(r, app.Id(), body, managed: true);
        await DocGapStatePut(r, app.Id(), "managed_link", linkId, JsonSerializer.Serialize(link));
        return Results.Json(link);
    }

    // docs: POST /applications/{application.id}/quick-links/ (supportsOAuth2, supportsBot)
    private static async Task<IResult> DocGapQuickLinkCreate(Request r)
    {
        var app = await DocGapApp(r, false);
        var body = await r.Body();
        var (title, description, customId) = await DocGapLinkInput(r, body);
        string assetPath = await DocGapLinkImage(r, app.Id(), body, managed: false);
        string linkId = "1-" + Snow(r.Next());
        var link = new Dictionary<string, object?> {
            ["application_id"] = Snow(app.Id()), ["link_id"] = linkId, ["asset_path"] = assetPath,
            ["title"] = title, ["description"] = description, ["custom_id"] = customId, ["primary_cta"] = null,
        };
        await DocGapEnsureState(r);
        await DocGapStatePut(r, app.Id(), "quick_link", linkId, JsonSerializer.Serialize(link));
        return Results.Json(link);
    }

    // docs: GET /applications/{application.id}/quick-links/{activity_link.id} (unauthenticated)
    private static async Task<IResult> DocGapQuickLinkPublic(HttpContext http, long appId, string linkId)
    {
        var ct = http.RequestAborted;
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            IF OBJECT_ID(N'dbo.application_doc_state', N'U') IS NOT NULL
            BEGIN
                SELECT TOP (1) value FROM dbo.application_doc_state
                WHERE application_id=@a AND kind=N'quick_link' AND item_key=@i;
            END
            """;
        cmd.Parameters.AddWithValue("@a", appId);
        cmd.Parameters.AddWithValue("@i", linkId);
        if (await cmd.ExecuteScalarAsync(ct) is not string json)
            return Results.Json(new { code = 10002, message = "Unknown Application" }, statusCode: 404);
        return Results.Content(json, "application/json");
    }

    // ---- verification -------------------------------------------------------------------------

    private static async Task<GuildRow> DocGapVerificationRow(Request r, long appId) =>
        (await r.Db.Rows("""
            SELECT team_id,terms_of_service_url,privacy_policy_url,redirect_uris,custom_install_url,
                   install_params,integration_types_config,verification_state
            FROM dbo.applications WHERE id=@id
            """, ("id", appId))).SingleOrDefault() ?? throw UnknownApp();

    private static void DocGapRequireVerifiable(GuildRow app)
    {
        if (app["team_id"] == null) throw new GuildError(400, 0, "Application must belong to a team to be verified");
        if (app["terms_of_service_url"] is not string { Length: > 0 } || app["privacy_policy_url"] is not string { Length: > 0 })
            throw new GuildError(400, 0, "Application must have a Terms of Service and Privacy Policy URL to be verified");
        bool install = app["custom_install_url"] is string { Length: > 0 } ||
            app["redirect_uris"] is string redirects && redirects.Length > 2 ||
            app["install_params"] is string paramsJson && paramsJson.Length > 2 ||
            app["integration_types_config"] is string config && config.Length > 2;
        if (!install) throw new GuildError(400, 0, "Application must have an install link to be verified");
    }

    // docs: GET /applications/{application.id}/verification (deprecated)
    private static async Task<IResult> DocGapVerificationEligibility(Request r)
    {
        var app = await DocGapApp(r);
        DocGapRequireVerifiable(await DocGapVerificationRow(r, app.Id()));
        return Results.NoContent();
    }

    // docs: POST /applications/{application.id}/auto-verification
    private static async Task<IResult> DocGapAutoVerification(Request r)
    {
        var app = await DocGapApp(r);
        DocGapRequireVerifiable(await DocGapVerificationRow(r, app.Id()));
        // Application Verification State: 6 APPROVED_AUTOMATICALLY (pages/resources/application.mdx).
        await r.Db.Write("UPDATE dbo.applications SET verification_state=6 WHERE id=@id", ("id", app.Id()));
        return Results.NoContent();
    }

    // ---- social SDK ---------------------------------------------------------------------------

    private static async Task<JsonElement> DocGapReleaseCatalog(Request r)
    {
        var raw = await r.Db.Scalar("SELECT [value] FROM dbo.config WHERE [key]=N'social_sdk_releases'");
        if (raw is not string json) return JsonSerializer.SerializeToElement(Array.Empty<object>());
        try { return JsonSerializer.Deserialize<JsonElement>(json); }
        catch (JsonException) { return JsonSerializer.SerializeToElement(Array.Empty<object>()); }
    }

    private static List<Dictionary<string, JsonElement>> DocGapReleaseList(JsonElement catalog) =>
        catalog.ValueKind == JsonValueKind.Array
            ? catalog.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object)
                .Select(item => item.EnumerateObject().ToDictionary(prop => prop.Name, prop => prop.Value.Clone())).ToList()
            : [];

    // docs: GET /social-sdk/releases
    private static async Task<IResult> DocGapSdkReleases(Request r)
    {
        var releases = DocGapReleaseList(await DocGapReleaseCatalog(r));
        string latest = releases.OrderByDescending(release =>
            release.TryGetValue("release_date_time", out var date) ? date.ToString() : "").Select(release =>
            release.TryGetValue("version", out var version) ? version.ToString() : "").FirstOrDefault() ?? "";
        var listed = releases.Select(release => {
            release.Remove("artifacts");
            return release;
        }).ToArray();
        return Results.Json(new { releases = listed, latest_version = latest });
    }

    // docs: GET /social-sdk/releases/{sdk_release.version}
    private static async Task<IResult> DocGapSdkRelease(Request r)
    {
        string version = (string)r.Http.Request.RouteValues["version"]!;
        var release = DocGapReleaseList(await DocGapReleaseCatalog(r))
            .FirstOrDefault(item => item.TryGetValue("version", out var value) && value.ToString() == version)
            ?? throw new GuildError(404, 0, "Unknown SDK Release");
        return Results.Json(release);
    }

    // docs: POST /applications/{application.id}/social-sdk/enable
    private static async Task<IResult> DocGapEnableSocialSdk(Request r)
    {
        var app = await DocGapApp(r);
        var body = await r.Body();
        GuildInput.Only(body, "name", "business_email", "game_or_studio_name", "game_or_studio_url", "email_updates_consent");
        string name = RequiredText(body, "name", 1, 100);
        string email = RequiredText(body, "business_email", 3, 320);
        if (!email.Contains('@')) throw GuildError.Invalid("business_email");
        string? studio = DocGapOptionalText(body, "game_or_studio_name", 0, 100);
        string? url = DocGapOptionalText(body, "game_or_studio_url", 0, 512);
        bool consent = body.TryGetProperty("email_updates_consent", out var consentValue) && consentValue.ValueKind != JsonValueKind.Null &&
            GuildInput.Bool(consentValue, "email_updates_consent");
        await DocGapEnsureState(r);
        await DocGapStatePut(r, app.Id(), "social_sdk", "enable", JsonSerializer.Serialize(new {
            name, business_email = email, game_or_studio_name = studio, game_or_studio_url = url,
            email_updates_consent = consent, enabled_at = DateTime.UtcNow,
        }));
        // Application Flags: 1 << 10 SOCIAL_LAYER_INTEGRATION_LIMITED.
        await r.Db.Write("UPDATE dbo.applications SET flags=flags | @bit WHERE id=@id", ("bit", 1 << 10), ("id", app.Id()));
        return Results.NoContent();
    }

    // ---- external identity providers -----------------------------------------------------------

    private static readonly string[] DocGapProviderTypes =
        ["OIDC", "EPIC_ONLINE_SERVICES", "STEAM", "UNITY", "APPLE", "PLAYSTATION_NETWORK"];

    // docs: GET|PUT|DELETE /applications/{application.id}/external-identity-provider-configurations[/{identity_provider_type}]
    private static async Task<IResult> DocGapIdentityProviders(Request r)
    {
        var app = await DocGapApp(r);
        await DocGapEnsureState(r);
        if (r.Method == "GET")
            return Results.Json((await DocGapStateRows(r, app.Id(), "identity_provider")).Select(row => DocGapValue(row)).ToArray());
        string type = ((string)r.Http.Request.RouteValues["providerType"]!).ToUpperInvariant();
        if (!DocGapProviderTypes.Contains(type)) throw GuildError.Invalid("identity_provider_type");
        if (r.Method == "DELETE")
        {
            await DocGapStateDelete(r, app.Id(), "identity_provider", type);
            return Results.NoContent();
        }
        var body = await r.Body();
        GuildInput.Only(body, "clients", "oidc_issuer_url");
        if (!body.TryGetProperty("clients", out var clientsValue) || clientsValue.ValueKind != JsonValueKind.Array || clientsValue.GetArrayLength() == 0)
            throw GuildError.Invalid("clients");
        var clients = new List<Dictionary<string, object?>>();
        foreach (var client in clientsValue.EnumerateArray())
        {
            GuildInput.Only(client, "id", "oidc_issuer_url", "description", "environment");
            clients.Add(new Dictionary<string, object?> {
                ["id"] = RequiredText(client, "id", 1, 255),
                ["oidc_issuer_url"] = DocGapOptionalText(client, "oidc_issuer_url", 0, 2048),
                ["description"] = DocGapOptionalText(client, "description", 0, 250),
                ["environment"] = DocGapOptionalText(client, "environment", 0, 100),
            });
        }
        var config = new Dictionary<string, object?> {
            ["application_id"] = Snow(app.Id()),
            ["provider_type"] = type,
            ["client_id"] = clients[0]["id"],
            ["oidc_issuer_url"] = DocGapOptionalText(body, "oidc_issuer_url", 0, 2048),
            ["clients"] = clients,
        };
        await DocGapStatePut(r, app.Id(), "identity_provider", type, JsonSerializer.Serialize(config));
        return Results.Json(config);
    }

    // ---- GET /applications/{application.id}/can-delete -----------------------------------------

    private static async Task<IResult> DocGapCanDelete(Request r)
    {
        var app = await DocGapApp(r);
        long users = app["bot_user_id"] == null ? 0 :
            Convert.ToInt64(await r.Db.Scalar("SELECT COUNT(*) FROM dbo.members WHERE id=@b", ("b", app.Id("bot_user_id"))), CultureInfo.InvariantCulture);
        // Application Undeletable Reason: 1 USER_THRESHOLD_EXCEEDED (over 500 active users).
        if (users > 500) return Results.Json(new { deletable = false, reason = 1 });
        return Results.Json(new { deletable = true, reason = (int?)null });
    }

    // ---- POST /applications/{application.id}/transfer -----------------------------------------

    private static async Task<IResult> DocGapTransfer(Request r)
    {
        var app = await DocGapApp(r);
        var body = await r.Body();
        await CheckMfa(r, body);
        GuildInput.Only(body, "team_id", "code");
        long teamId = GuildInput.Id(body.TryGetProperty("team_id", out var teamValue) ? teamValue : throw GuildError.Invalid("team_id"), "team_id");
        var team = (await r.Db.Rows("SELECT owner_user_id FROM dbo.teams WHERE id=@t", ("t", teamId))).SingleOrDefault()
            ?? throw new GuildError(404, 10004, "Unknown Team");
        long teamOwner = team.Id("owner_user_id");
        if (r.User != teamOwner)
        {
            var role = await r.Db.Scalar("SELECT role FROM dbo.team_members WHERE team_id=@t AND user_id=@u AND membership_state=2",
                ("t", teamId), ("u", r.User));
            if (role as string != "admin") throw new GuildError(403, 50001, "Missing Access");
        }
        await r.Db.Write("UPDATE dbo.applications SET team_id=@t, owner_id=@o WHERE id=@id",
            ("t", teamId), ("o", teamOwner), ("id", app.Id()));
        return Results.Json(await ProjectApp(r, await FindApp(r, app.Id())));
    }
}
