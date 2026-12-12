// SPDX-License-Identifier: AGPL-3.0-or-later
// Consolidated into Community/Games.Docs.cs from Docs/GameDocGaps.cs; registered from MapGames.
// Discord API docs: https://docs.discord.food/resources/game (discord-userdoccers pages/resources/game.mdx)
//
// RouteHeader blocks on that page and where they are served:
//   GET    /api/games/{game.id}                              this file
//   GET    /api/applications/{application.id}/game-claims    this file
//   GET    /api/applications/{application.id}/game-claims/{game_claim.id}  this file
//   PUT    /api/applications/{application.id}/game-claims/{game.id}        this file
//   PATCH  /api/applications/{application.id}/game-claims/{game_claim.id}  this file
//   DELETE /api/applications/{application.id}/game-claims/{game_claim.id}  this file
//   GET    /api/applications/non-games/detectable             hub stub replaced here
//   GET    /api/games/detectable                              Community/Games.cs
//   GET    /api/games/detectable/exclusions                   StubCosmetics.cs fixture
//   GET    /api/games                                        Community/Games.cs
//   GET    /api/games/{game.id}/announcements                 StubCosmetics.cs fixture
//
// A game claim is a developer's request to own a game profile. No game_claims table
// exists in this tree, so claims are kept as JSON documents in dbo.config under
// game_claim_{application_id}_{game_id}. The claim id is the game id: the documented
// Game Claim Object has no separate id field, and the create route addresses it by
// {game.id}. Invite verification is local and deterministic: invite_proof is the code
// the developer echoes back as verification_code (no code is ever sent anywhere), so
// a matching code moves the claim to verification_passed and a wrong one to
// failed_verification_code_invalid.
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static class GameDocs
{
    private const string ClaimPrefix = "game_claim_";

    private static readonly Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> Guard = async (context, next) =>
    {
        try { return await next(context); }
        catch (GuildError error) { return error.Result; }
        catch (JsonException) { return Results.Json(new { code = 50035, message = "Invalid JSON body" }, statusCode: 400); }
        catch (SqlException error) when (error.Number is 1205 or 2601 or 2627)
        {
            return Results.Json(new { code = 0, message = "Conflicting change; retry" }, statusCode: 409);
        }
    };

    public static void Map(RouteGroupBuilder api)
    {
        // games.mdx Get Game. The literal catalog routes (/games/detectable, /games/search, ...)
        // keep precedence over this parameter route in ASP.NET routing.
        api.MapGet("/games/{gameId}", (Delegate)GetGame)
            .AddEndpointFilter(InstanceEndpoints.RequireSession)
            .AddEndpointFilter(Guard);

        var claims = api.MapGroup("/applications/{applicationId:long}/game-claims")
            .AddEndpointFilter(InstanceEndpoints.RequireSession)
            .AddEndpointFilter(Guard);
        claims.MapGet("", (Delegate)ListGameClaims);
        claims.MapGet("/{claimId:long}", (Delegate)GetGameClaim);
        claims.MapPut("/{gameId:long}", (Delegate)CreateGameClaim);
        claims.MapPatch("/{claimId:long}", (Delegate)ModifyGameClaim);
        claims.MapDelete("/{claimId:long}", (Delegate)DeleteGameClaim);

        // The hub already maps this pattern (Missing/ApplicationsMissing.cs returns []);
        // replacing the handler keeps a single route registration while serving the
        // documented detectable-application list. The hub still owns the auth gate.
        MissingClientRoutes.Handle("/api/applications/non-games/detectable", NonGameDetectable);
    }

    // ---- GET /games/{game.id} ----------------------------------------------------------------

    // games.mdx Game Object: the detectable application fields plus supplemental game data,
    // genres, platforms, websites, companies, screenshot hashes/urls, trailers and l30_rank.
    // The shared catalog (Community/Games.cs: custom games + the committed sample, or the
    // remote discord.com list when externalRequests.discordGames is on) is the local source.
    private static async Task<IResult> GetGame(HttpContext http, string gameId)
    {
        var withSupplemental = QueryBool(http, "with_supplemental_data", true);
        var application = await CommunityEndpoints.GameAsPublicApplication(http, gameId, http.RequestAborted)
            ?? throw new GuildError(404, 10002, "Unknown Application");
        return Results.Json(GameObject(application, withSupplemental));
    }

    private static Dictionary<string, object?> GameObject(Dictionary<string, object?> application, bool supplemental)
    {
        var game = new Dictionary<string, object?>
        {
            ["id"] = application.GetValueOrDefault("id"),
            ["name"] = application.GetValueOrDefault("name"),
            ["icon_hash"] = application.GetValueOrDefault("icon"),
            ["cover_image_hash"] = application.GetValueOrDefault("cover_image"),
            ["aliases"] = application.GetValueOrDefault("aliases") ?? Array.Empty<string>(),
            ["executables"] = GameExecutables(application.GetValueOrDefault("executables")),
            ["themes"] = application.GetValueOrDefault("themes") ?? Array.Empty<string>(),
            ["hook"] = application.GetValueOrDefault("hook") ?? false,
            ["overlay"] = application.GetValueOrDefault("overlay") ?? false,
            ["overlay_methods"] = application.GetValueOrDefault("overlay_methods"),
            ["overlay_warn"] = application.GetValueOrDefault("overlay_warn") ?? false,
            ["overlay_compatibility_hook"] = application.GetValueOrDefault("overlay_compatibility_hook") ?? false,
            ["linked_applications"] = Array.Empty<object>(),
            ["genres"] = Array.Empty<int>(),
            ["platforms"] = Array.Empty<int>(),
            ["websites"] = Array.Empty<object>(),
            ["companies"] = Array.Empty<object>(),
            ["screenshot_hashes"] = Array.Empty<string>(),
            ["screenshot_urls"] = Array.Empty<string>(),
            ["trailers"] = Array.Empty<object>(),
            ["l30_rank"] = 0,
            // Newer Game Object fields. The catalog has no review/OpenCritic/Steam provider, so
            // those stay null; media values carry hashes (the documented "hash" value type)
            // because this handler has no CDN URL context.
            ["description"] = application.GetValueOrDefault("description"),
            ["third_party_skus"] = application.GetValueOrDefault("third_party_skus") ?? Array.Empty<object>(),
            ["first_release_date"] = null,
            ["steam_release_status"] = null,
            ["reviews"] = null,
            ["opencritic_url"] = null,
            ["game_flags"] = 0,
            ["media"] = GameMedia(application),
        };
        if (application.GetValueOrDefault("content_classification") is JsonElement classification) game["content_classification"] = classification;
        if (supplemental) game["supplemental_game_data"] = SupplementalGameData(application);
        return game;
    }

    // Game Media Structure / Game Media Value: icon and cover as {type:"hash", value:hash}.
    private static Dictionary<string, object?> GameMedia(Dictionary<string, object?> application)
    {
        var media = new Dictionary<string, object?>();
        if (application.GetValueOrDefault("icon") is string icon && icon.Length > 0)
            media["icon"] = new Dictionary<string, object?> { ["type"] = "hash", ["value"] = icon };
        if (application.GetValueOrDefault("cover_image") is string cover && cover.Length > 0)
            media["cover"] = new Dictionary<string, object?> { ["type"] = "hash", ["value"] = cover };
        return media;
    }

    // Application Executable Structure: os, name, is_launcher. The catalog stores the raw
    // upstream entries; unknown fields (arguments) are dropped and a missing is_launcher is false.
    private static object[] GameExecutables(object? value)
    {
        if (value is not JsonElement[] executables) return [];
        var list = new List<object>();
        foreach (var executable in executables)
        {
            if (executable.ValueKind != JsonValueKind.Object) continue;
            if (!executable.TryGetProperty("os", out var os) || os.ValueKind != JsonValueKind.String) continue;
            if (!executable.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String) continue;
            list.Add(new Dictionary<string, object?>
            {
                ["os"] = os.GetString(),
                ["name"] = name.GetString(),
                ["is_launcher"] = executable.TryGetProperty("is_launcher", out var launcher) && launcher.ValueKind == JsonValueKind.True,
            });
        }
        return list.ToArray();
    }

    // Game Data Structure. No IGDB/Steam/OpenCritic provider is configured on this instance,
    // so the required identity fields are filled from the catalog entry and the
    // provider-backed fields stay null or empty.
    private static Dictionary<string, object?> SupplementalGameData(Dictionary<string, object?> application) => new()
    {
        ["application_id"] = application.GetValueOrDefault("id"),
        ["igdb_game_id"] = null,
        ["name"] = application.GetValueOrDefault("name"),
        ["summary"] = null,
        ["summary_localized"] = null,
        ["websites"] = Array.Empty<object>(),
        ["themes"] = Array.Empty<int>(),
        ["genres"] = Array.Empty<int>(),
        ["platforms"] = Array.Empty<int>(),
        ["artwork_urls"] = Array.Empty<string>(),
        ["screenshot_urls"] = Array.Empty<string>(),
        ["icon_hash"] = application.GetValueOrDefault("icon"),
        ["cover_image_url"] = null,
        ["first_release_date"] = null,
        ["publisher_names"] = Array.Empty<string>(),
        ["developer_names"] = Array.Empty<string>(),
        ["trailers"] = Array.Empty<object>(),
        ["shop_collection_ids"] = Array.Empty<string>(),
        ["l30_rank"] = 0,
        ["game_flags"] = 0,
    };

    private static bool QueryBool(HttpContext http, string name, bool fallback)
    {
        if (!http.Request.Query.TryGetValue(name, out var values) || values.Count == 0) return fallback;
        return values.ToString() switch
        {
            "true" => true,
            "false" => false,
            _ => throw GuildError.Invalid(name),
        };
    }

    // ---- GET /applications/non-games/detectable ----------------------------------------------

    // Local deterministic sample of non-game rich-presence applications, in the documented
    // Detectable Application shape. Discord curates the live list; this instance has no copy,
    // so the fixture (same approach as the games catalog) answers instead.
    private static Task<IResult> NonGameDetectable(HttpContext http) => Task.FromResult(Results.Json(NonGameApplications));

    private static Dictionary<string, object?> Executable(string os, string name) => new()
    {
        ["os"] = os, ["name"] = name, ["is_launcher"] = false,
    };

    private static readonly object[] NonGameApplications =
    [
        new Dictionary<string, object?>
        {
            ["id"] = "900000000000000101", ["name"] = "Spotify",
            ["icon_hash"] = null, ["cover_image_hash"] = null, ["aliases"] = new[] { "Spotify" },
            ["executables"] = new object[] { Executable("win32", "Spotify.exe"), Executable("darwin", "Spotify.app") },
            ["themes"] = Array.Empty<string>(), ["hook"] = true, ["overlay"] = false, ["overlay_methods"] = 0,
            ["overlay_warn"] = false, ["overlay_compatibility_hook"] = false, ["linked_applications"] = Array.Empty<object>(),
        },
        new Dictionary<string, object?>
        {
            ["id"] = "900000000000000102", ["name"] = "Visual Studio Code",
            ["icon_hash"] = null, ["cover_image_hash"] = null, ["aliases"] = new[] { "VS Code", "Code" },
            ["executables"] = new object[] { Executable("win32", "Code.exe"), Executable("linux", "code") },
            ["themes"] = Array.Empty<string>(), ["hook"] = true, ["overlay"] = false, ["overlay_methods"] = 0,
            ["overlay_warn"] = false, ["overlay_compatibility_hook"] = false, ["linked_applications"] = Array.Empty<object>(),
        },
        new Dictionary<string, object?>
        {
            ["id"] = "900000000000000103", ["name"] = "Google Chrome",
            ["icon_hash"] = null, ["cover_image_hash"] = null, ["aliases"] = new[] { "Chrome" },
            ["executables"] = new object[] { Executable("win32", "chrome.exe"), Executable("darwin", "Google Chrome.app") },
            ["themes"] = Array.Empty<string>(), ["hook"] = false, ["overlay"] = false, ["overlay_methods"] = 0,
            ["overlay_warn"] = false, ["overlay_compatibility_hook"] = false, ["linked_applications"] = Array.Empty<object>(),
        },
    ];

    // ---- game claims -------------------------------------------------------------------------

    private static async Task<IResult> ListGameClaims(HttpContext http, long applicationId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await AuthorizeApplication(db, http, applicationId, ct);
        await using var command = AccountSql.Command(db,
            "SELECT [value] FROM dbo.config WHERE [key] LIKE @prefix ORDER BY [key]", null,
            ("prefix", ClaimPrefix + Snow(applicationId) + "[_]%"));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var claims = new List<object>();
        while (await reader.ReadAsync(ct))
        {
            if (reader.IsDBNull(0)) continue;
            if (ParseClaim(reader.GetString(0)) is { } claim) claims.Add(claim.ToJson());
        }
        return Results.Json(claims);
    }

    private static async Task<IResult> GetGameClaim(HttpContext http, long applicationId, long claimId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await AuthorizeApplication(db, http, applicationId, ct);
        var claim = await ReadClaim(db, null, ClaimKey(applicationId, claimId), ct) ?? throw UnknownClaim();
        return Results.Json(claim.ToJson());
    }

    // Query String Params: verification_code (max 8), reset_verification,
    // resend_verification_code, full_name (max 100), business_email (max 320),
    // business_role (max 100), business_website (max 256).
    private static async Task<IResult> CreateGameClaim(HttpContext http, long applicationId, long gameId, SpacebarDatabase database, CancellationToken ct)
    {
        var verificationCode = QueryText(http, "verification_code", 8);
        var resetVerification = QueryFlag(http, "reset_verification");
        var resendVerification = QueryFlag(http, "resend_verification_code");
        var fullName = QueryText(http, "full_name", 100);
        var businessEmail = QueryText(http, "business_email", 320);
        var businessRole = QueryText(http, "business_role", 100);
        var businessWebsite = QueryText(http, "business_website", 256);

        await using var db = await database.OpenAsync(ct);
        await AuthorizeApplication(db, http, applicationId, ct);
        await using var transaction = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var key = ClaimKey(applicationId, gameId);
        var claim = await ReadClaim(db, transaction, key, ct) ?? new Claim
        {
            GameId = Snow(gameId), ApplicationId = Snow(applicationId),
            ClaimStatus = "awaiting_verification_code", InviteProof = NewInviteProof(), UpdatedAt = Now(),
        };
        if (resetVerification)
        {
            claim.InviteProof = NewInviteProof();
            claim.ClaimStatus = "awaiting_verification_code";
        }
        if (verificationCode is not null)
            claim.ClaimStatus = string.Equals(verificationCode, claim.InviteProof, StringComparison.OrdinalIgnoreCase)
                ? "verification_passed"
                : "failed_verification_code_invalid";
        // The instance has no code delivery (no official guild is linked), so a resend only
        // re-arms verification; invite_proof in the response is the code to echo back.
        if (resendVerification) claim.ClaimStatus = "awaiting_verification_code";
        if (fullName is not null) claim.FullName = fullName;
        if (businessEmail is not null) claim.BusinessEmail = businessEmail;
        if (businessRole is not null) claim.BusinessRole = businessRole;
        if (businessWebsite is not null) claim.BusinessWebsite = businessWebsite;
        claim.UpdatedAt = Now();
        await WriteClaim(db, transaction, key, claim, ct);
        var guildId = await AnnouncementGuild(db, transaction, claim, ct);
        await transaction.CommitAsync(ct);
        if (guildId is long guild) PublishOfficialGameUpdate(http, guild, claim.GameId);
        return Results.Json(claim.ToJson());
    }

    // JSON Params: announcements_channel_id (?snowflake). Unknown channel is 10003, the
    // same error the other channel-scoped routes use. Setting the channel fires the
    // Guild Official Game Applications Update event for that guild.
    private static async Task<IResult> ModifyGameClaim(HttpContext http, long applicationId, long claimId, SpacebarDatabase database, CancellationToken ct)
    {
        var body = await OptionalBody(http, ct);
        GuildInput.Only(body, "announcements_channel_id");
        long? channelId = null;
        var clearChannel = false;
        if (body.TryGetProperty("announcements_channel_id", out var channel))
        {
            if (channel.ValueKind == JsonValueKind.Null) clearChannel = true;
            else channelId = GuildInput.Id(channel, "announcements_channel_id");
        }

        await using var db = await database.OpenAsync(ct);
        await AuthorizeApplication(db, http, applicationId, ct);
        await using var transaction = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var key = ClaimKey(applicationId, claimId);
        var claim = await ReadClaim(db, transaction, key, ct) ?? throw UnknownClaim();
        long? guildId = null;
        if (channelId is long id)
        {
            await using var lookup = AccountSql.Command(db, "SELECT guild_id FROM dbo.channels WHERE id=@id", transaction, ("id", id));
            var value = await lookup.ExecuteScalarAsync(ct);
            if (value is null) throw GuildError.Channel();
            if (value is long guild) guildId = guild;
            claim.AnnouncementsChannelId = Snow(id);
        }
        else if (clearChannel) claim.AnnouncementsChannelId = null;
        claim.UpdatedAt = Now();
        await WriteClaim(db, transaction, key, claim, ct);
        await transaction.CommitAsync(ct);
        if (guildId is long target) PublishOfficialGameUpdate(http, target, claim.GameId);
        return Results.Json(claim.ToJson());
    }

    private static async Task<IResult> DeleteGameClaim(HttpContext http, long applicationId, long claimId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await AuthorizeApplication(db, http, applicationId, ct);
        await using var command = AccountSql.Command(db,
            "DELETE FROM dbo.config WHERE [key]=@key AND DATALENGTH([key])=DATALENGTH(@key)", null,
            ("key", ClaimKey(applicationId, claimId)));
        await command.ExecuteNonQueryAsync(ct);
        return Results.NoContent();
    }

    // The application owner (or its bot user) may manage claims, matching
    // ApplicationEndpoints.AuthorizedApp.
    private static async Task AuthorizeApplication(SqlConnection db, HttpContext http, long applicationId, CancellationToken ct)
    {
        var userId = ClientCompatibility.UserId(http);
        await using var command = AccountSql.Command(db, "SELECT owner_id, bot_user_id FROM dbo.applications WHERE id=@id", null, ("id", applicationId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new GuildError(404, 10002, "Unknown Application");
        var owner = reader.GetInt64(0);
        var bot = reader.IsDBNull(1) ? (long?)null : reader.GetInt64(1);
        if (owner != userId && bot != userId)
            throw new GuildError(400, 20012, "You are not authorized to perform this action on this application");
    }

    // ---- claim storage (dbo.config) ----------------------------------------------------------

    private sealed class Claim
    {
        internal required string GameId { get; init; }
        internal required string ApplicationId { get; init; }
        internal required string ClaimStatus { get; set; }
        internal required string InviteProof { get; set; }
        internal required string UpdatedAt { get; set; }
        internal JsonElement ThirdPartyUrls { get; set; } = JsonSerializer.SerializeToElement(Array.Empty<object>());
        internal string? AnnouncementsChannelId { get; set; }
        internal string? FullName { get; set; }
        internal string? BusinessEmail { get; set; }
        internal string? BusinessRole { get; set; }
        internal string? BusinessWebsite { get; set; }

        // Documented Game Claim Object (plus id, the key the routes address it by, and
        // announcements_channel_id, the only writable field).
        internal Dictionary<string, object?> ToJson() => new()
        {
            ["id"] = GameId,
            ["game_id"] = GameId,
            ["application_id"] = ApplicationId,
            ["claim_status"] = ClaimStatus,
            ["third_party_urls"] = ThirdPartyUrls,
            ["updated_at"] = UpdatedAt,
            ["invite_proof"] = InviteProof,
            ["announcements_channel_id"] = AnnouncementsChannelId,
        };

        // Applicant details are stored with the claim but are not part of the documented object.
        internal string ToStorageJson()
        {
            var stored = ToJson();
            stored["full_name"] = FullName;
            stored["business_email"] = BusinessEmail;
            stored["business_role"] = BusinessRole;
            stored["business_website"] = BusinessWebsite;
            return JsonSerializer.Serialize(stored);
        }
    }

    private static string ClaimKey(long applicationId, long claimId) =>
        ClaimPrefix + Snow(applicationId) + "_" + Snow(claimId);

    private static string Snow(long id) => id.ToString(CultureInfo.InvariantCulture);
    private static string Now() => DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    // verification_code is max 8 characters, so the proof is 8 hex characters.
    private static string NewInviteProof() => Convert.ToHexString(RandomNumberGenerator.GetBytes(4));

    private static string? QueryText(HttpContext http, string name, int max)
    {
        if (!http.Request.Query.TryGetValue(name, out var values)) return null;
        var text = values.ToString();
        if (text.Length > max) throw GuildError.Invalid(name);
        return text;
    }

    private static bool QueryFlag(HttpContext http, string name)
    {
        if (!http.Request.Query.TryGetValue(name, out var values)) return false;
        return values.ToString() switch
        {
            "true" => true,
            "false" => false,
            _ => throw GuildError.Invalid(name),
        };
    }

    private static async Task<JsonElement> OptionalBody(HttpContext http, CancellationToken ct)
    {
        if (http.Request.ContentLength is null or 0 && !http.Request.Headers.ContainsKey("Transfer-Encoding"))
            return JsonSerializer.SerializeToElement(new { });
        using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("body");
        return document.RootElement.Clone();
    }

    private static async Task<Claim?> ReadClaim(SqlConnection db, SqlTransaction? transaction, string key, CancellationToken ct)
    {
        var sql = transaction is null
            ? "SELECT [value] FROM dbo.config WHERE [key]=@key AND DATALENGTH([key])=DATALENGTH(@key)"
            : "SELECT [value] FROM dbo.config WITH (UPDLOCK, HOLDLOCK) WHERE [key]=@key AND DATALENGTH([key])=DATALENGTH(@key)";
        await using var command = AccountSql.Command(db, sql, transaction, ("key", key));
        return await command.ExecuteScalarAsync(ct) is string json ? ParseClaim(json) : null;
    }

    private static async Task WriteClaim(SqlConnection db, SqlTransaction transaction, string key, Claim claim, CancellationToken ct)
    {
        await using var command = AccountSql.Command(db, """
            UPDATE dbo.config WITH (UPDLOCK, HOLDLOCK) SET [value]=@value
            WHERE [key]=@key AND DATALENGTH([key])=DATALENGTH(@key);
            IF @@ROWCOUNT=0 INSERT dbo.config ([key], [value]) VALUES (@key, @value);
            """, transaction, ("key", key), ("value", claim.ToStorageJson()));
        await command.ExecuteNonQueryAsync(ct);
    }

    private static Claim? ParseClaim(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            string Text(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
            string? NullableText(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var claim = new Claim
            {
                GameId = Text("game_id"), ApplicationId = Text("application_id"),
                ClaimStatus = Text("claim_status"), InviteProof = Text("invite_proof"), UpdatedAt = Text("updated_at"),
                AnnouncementsChannelId = NullableText("announcements_channel_id"),
                FullName = NullableText("full_name"), BusinessEmail = NullableText("business_email"),
                BusinessRole = NullableText("business_role"), BusinessWebsite = NullableText("business_website"),
            };
            if (claim.GameId.Length == 0 || claim.ApplicationId.Length == 0) return null;
            if (root.TryGetProperty("third_party_urls", out var urls) && urls.ValueKind == JsonValueKind.Array) claim.ThirdPartyUrls = urls.Clone();
            return claim;
        }
        catch (JsonException) { return null; }
    }

    private static GuildError UnknownClaim() => new(404, 10002, "Unknown Game Claim");

    // Guild Official Game Applications Update: {guild_id, game_application_ids}.
    private static void PublishOfficialGameUpdate(HttpContext http, long guildId, string gameId) =>
        http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToGuild(guildId, "GUILD_OFFICIAL_GAME_APPLICATIONS_UPDATE", new
        {
            guild_id = Snow(guildId),
            game_application_ids = new[] { gameId },
        });

    private static async Task<long?> AnnouncementGuild(SqlConnection db, SqlTransaction transaction, Claim claim, CancellationToken ct)
    {
        if (claim.AnnouncementsChannelId is not string text || !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var channelId)) return null;
        await using var command = AccountSql.Command(db, "SELECT guild_id FROM dbo.channels WHERE id=@id", transaction, ("id", channelId));
        return await command.ExecuteScalarAsync(ct) is long guildId ? guildId : null;
    }
}
