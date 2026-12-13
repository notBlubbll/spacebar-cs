// SPDX-License-Identifier: AGPL-3.0-or-later
// Canary-client conjure / AI / ads / apex / gravity / orbs-arcade / tutorial / survey routes.
// The generic hub (Extras/MissingClientRoutes.cs) already maps every pattern with auth and a
// default empty shape; this file registers the specific local behavior for the batch.
//
// Provider-backed surfaces return a stable local shape instead of 501 and are marked
// unverified: below because this host has no AI, advertising, attribution or Conjure backend.
// State the client expects to survive a reload (projects, tutorial indicators, survey
// sessions, arcade enrollment/rewards) is persisted as JSON rows in dbo.config, keyed per user.
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{
    // Web defaults keep reads case-insensitive; the client wire format is snake_case.
    private static readonly JsonSerializerOptions ConjureJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };
    private const int FallbackProjectLimit = 10;

    static partial void RegisterConjureMissing()
    {
        // AI (no model provider configured on this host). POST uses the documented handlers
        // from ConjureMissing.AiDocs.cs; every other method keeps the placeholder shape.
        Handle("/api/ai/fix-grammar", http => AiDocPost(http, FixGrammar, AiFixGrammar));
        Handle("/api/ai/summarize-thread/{id}", AiDocSummarizeThread);
        Handle("/api/ai/text-transform", AiTextTransform);
        Handle("/api/ai/title", http => AiDocPost(http, Title, AiTitle));
        Handle("/api/ai/translate", http => AiDocPost(http, Translate, AiTranslate));

        // Ads (no ad / attribution provider configured on this host)
        Handle("/api/ads/creatives/{id}/preview/delivery-state", AdsCreativeDeliveryState);
        Handle("/api/ads/creatives/preview/delivery-state", AdsPreviewDeliveryState);
        Handle("/api/ads/ios-attributions/sign-payload", AdsIosSignPayload);

        // Apex experiments metadata reuses the existing experiments catalog.
        Handle("/api/apex/experiments/metadata", ApexExperimentsMetadata);

        // Conjure projects and their client-side actions.
        Handle("/api/conjure/applications/{id}/channels", ConjureApplicationChannels);
        Handle("/api/conjure/project-limit", ConjureProjectLimitHandler);
        Handle("/api/conjure/projects", ConjureProjectsHandler);
        Handle("/api/conjure/projects/{id}", ConjureProjectHandler);
        Handle("/api/conjure/projects/{id}/install-scope", ConjureInstallScope);
        Handle("/api/conjure/projects/{id}/preview-dm", http => ConjureProjectActionHandler(http, "preview-dm"));
        Handle("/api/conjure/projects/{id}/publish", http => ConjureProjectActionHandler(http, "publish"));
        Handle("/api/conjure/projects/{id}/publish-preview", http => ConjureProjectActionHandler(http, "publish-preview"));
        Handle("/api/conjure/projects/{id}/remix-ticket", http => ConjureProjectActionHandler(http, "remix-ticket"));
        Handle("/api/conjure/projects/{id}/unpublish", http => ConjureProjectActionHandler(http, "unpublish"));
        Handle("/api/conjure/projects/{id}/ws-ticket", http => ConjureProjectActionHandler(http, "ws-ticket"));
        Handle("/api/conjure/users/@me/projects", ConjureMyProjects);
        Handle("/api/conjuring/projects/{id}/ack/{id2}", ConjuringAck);

        // Gravity recommendation surfaces: local empty fixtures (no Gravity service here).
        Handle("/api/gravity-content", GravityContent);
        Handle("/api/gravity-custom-channel-scores", GravityChannelScores);
        Handle("/api/gravity-custom-guild-score", GravityGuildScore);
        Handle("/api/gravity-recommended-guilds", GravityRecommendedGuilds);
        Handle("/api/gravity-topic-guilds", GravityTopicGuilds);

        // Orbs arcade: enrollment/progress plus rewards backed by the store/collectible rows.
        Handle("/api/orbs-arcade/games/{id}/enrollment", OrbsEnrollment);
        Handle("/api/orbs-arcade/games/{id}/reset", OrbsReset);
        Handle("/api/orbs-arcade/games/{id}/rewards/claim", OrbsClaimReward);
        Handle("/api/orbs-arcade/games/@me", OrbsMe);

        // Tutorial indicators and survey sessions persist per user.
        Handle("/api/tutorial/indicators", TutorialIndicatorsHandler);
        Handle("/api/tutorial/indicators/{id}", TutorialIndicatorHandler);
        Handle("/api/tutorial/indicators/suppress", TutorialSuppress);
        Handle("/api/surveys/{id}/session", SurveySessionRoute);
        Handle("/api/surveys/{id}/session/submit", SurveySubmit);
    }

    // =========================================================================================
    // Shared helpers
    // =========================================================================================

    private static Task<SqlConnection> Open(HttpContext http) =>
        http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);

    // MapDefault authenticates before invoking a handler but does not run the session endpoint
    // filter, so it never fills ClientCompatibility's AuthenticatedUser item. Resolve the same
    // session here (the dispatcher already proved it exists) and cache it for the request.
    private static async Task<long> CurrentUser(HttpContext http)
    {
        if (http.Items.TryGetValue(ClientCompatibility.AuthenticatedUser, out var cached) && cached is long id) return id;
        var user = await User(http) ?? throw new InvalidOperationException("Authenticated handler ran without a user.");
        http.Items[ClientCompatibility.AuthenticatedUser] = user;
        return user;
    }

    private static string? RouteValue(HttpContext http, string name) =>
        http.Request.RouteValues.TryGetValue(name, out var value) && value is string text && text.Length is > 0 and <= 128 ? text : null;

    private static bool TrySnowflake(HttpContext http, string name, out long id)
    {
        id = 0;
        var raw = RouteValue(http, name);
        return raw is not null && long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out id);
    }

    private static string Timestamp() => DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static Task<IResult> Ok(object? value) => Task.FromResult<IResult>(Results.Json(value));

    private static IResult InvalidField(string field, string message, string code = "BASE_TYPE_REQUIRED") =>
        Results.Json(new
        {
            code = 50035,
            message = "Invalid Form Body",
            errors = new Dictionary<string, object> { [field] = new { _errors = new[] { new { code, message } } } }
        }, statusCode: 400);

    private static IResult UnknownProject() => Results.Json(new { code = 10002, message = "Unknown Project" }, statusCode: 404);

    private static async Task<JsonElement> ReadBody(HttpContext http)
    {
        if (http.Request.ContentLength == 0) return default;
        try
        {
            using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            return document.RootElement.Clone();
        }
        catch (JsonException) { return default; }
    }

    private static bool TryText(JsonElement body, out string text, params string[] names)
    {
        text = "";
        if (body.ValueKind != JsonValueKind.Object) return false;
        foreach (var name in names)
        {
            if (!body.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) continue;
            var candidate = value.GetString()?.Trim();
            if (string.IsNullOrEmpty(candidate)) continue;
            text = candidate;
            return true;
        }
        return false;
    }

    private static string? OptionalText(JsonElement body, params string[] names)
    {
        if (body.ValueKind != JsonValueKind.Object) return null;
        foreach (var name in names)
        {
            if (body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String) return value.GetString();
        }
        return null;
    }

    private static bool OptionalBool(JsonElement body, string name, bool fallback)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty(name, out var value)) return fallback;
        return value.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => fallback };
    }

    private static async Task<string?> ReadConfig(SqlConnection db, SqlTransaction? tx, string key, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT [value] FROM dbo.config WITH (UPDLOCK,HOLDLOCK) WHERE [key]=@key;", tx, ("key", key));
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    private static async Task WriteConfig(SqlConnection db, SqlTransaction? tx, string key, string json, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            MERGE dbo.config AS t USING (SELECT @key AS [key]) AS s ON t.[key]=s.[key]
            WHEN MATCHED THEN UPDATE SET [value]=@value
            WHEN NOT MATCHED THEN INSERT ([key],[value]) VALUES (@key,@value);
            """, tx, ("key", key), ("value", json));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static T? FromJson<T>(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return default;
        try { return JsonSerializer.Deserialize<T>(raw, ConjureJson); }
        catch (JsonException) { return default; }
    }

    // =========================================================================================
    // AI
    // =========================================================================================

    private static string NormalizeSentence(string text)
    {
        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length == 0) return "";
        var sentence = char.ToUpperInvariant(collapsed[0]) + collapsed[1..];
        return sentence[^1] is '.' or '!' or '?' ? sentence : sentence + ".";
    }

    private static async Task<IResult> AiFixGrammar(HttpContext http)
    {
        var body = await ReadBody(http);
        if (!TryText(body, out var text, "text", "content", "message"))
            return InvalidField("text", "Expected a non-empty string.");
        if (text.Length > 4000) return InvalidField("text", "Must be 4000 characters or fewer.", "BASE_TYPE_MAX_LENGTH");
        // unverified: no model provider is configured; this is a deterministic local normalization.
        return Results.Json(new { text = NormalizeSentence(text) });
    }

    private static async Task<IResult> AiTextTransform(HttpContext http)
    {
        var body = await ReadBody(http);
        if (!TryText(body, out var text, "text", "content", "message"))
            return InvalidField("text", "Expected a non-empty string.");
        var operation = (OptionalText(body, "operation", "transform", "type") ?? "sentence_case").Trim().ToLowerInvariant();
        // unverified: no model provider is configured; the transform is applied locally.
        string transformed = operation switch
        {
            "uppercase" or "upper" => text.ToUpperInvariant(),
            "lowercase" or "lower" => text.ToLowerInvariant(),
            "title" or "title_case" => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(text.ToLowerInvariant()),
            "sentence" or "sentence_case" => NormalizeSentence(text),
            "bullet" or "bullet_list" => "- " + string.Join("\n- ", text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)),
            "reverse" => new string(text.Reverse().ToArray()),
            _ => ""
        };
        if (transformed.Length == 0) return InvalidField("operation", "Unknown text transform.", "BASE_TYPE_CHOICES");
        return Results.Json(new { text = transformed, operation });
    }

    private static async Task<IResult> AiTitle(HttpContext http)
    {
        var body = await ReadBody(http);
        if (!TryText(body, out var text, "text", "content", "message"))
            return InvalidField("text", "Expected a non-empty string.");
        // unverified: no model provider is configured; the first sentence is the local title.
        var first = text.Split(['.', '!', '?', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? text;
        var title = first.Length <= 100 ? first : first[..99].TrimEnd() + "\u2026";
        return Results.Json(new { title });
    }

    private static async Task<IResult> AiTranslate(HttpContext http)
    {
        var body = await ReadBody(http);
        if (!TryText(body, out var text, "text", "content", "message"))
            return InvalidField("text", "Expected a non-empty string.");
        var target = (OptionalText(body, "target_language", "to", "language") ?? "en").Trim();
        if (target.Length is 0 or > 35) return InvalidField("target_language", "Expected a language code.");
        // unverified: no translation provider is configured, so the source text is echoed.
        return Results.Json(new { text, source_language = "en", target_language = target, translated = false });
    }

    private static Task<IResult> AiSummarizeThread(HttpContext http)
    {
        if (!TrySnowflake(http, "id", out _)) return Task.FromResult(InvalidField("thread_id", "Expected a snowflake id."));
        // unverified: no model provider is configured and message bodies are not read; the
        // documented empty summary is returned instead.
        return Ok(new { summary = "", message_count = 0, topics = Array.Empty<string>() });
    }

    // =========================================================================================
    // Ads
    // =========================================================================================

    private static Task<IResult> AdsCreativeDeliveryState(HttpContext http)
    {
        var id = RouteValue(http, "id");
        if (id is null) return Task.FromResult(InvalidField("creative_id", "Expected a creative id."));
        // unverified: no ad delivery provider is configured.
        return Ok(new { creative_id = id, delivery_state = "NOT_DELIVERING", eligible = false, reasons = Array.Empty<string>(), preview = (object?)null });
    }

    private static Task<IResult> AdsPreviewDeliveryState(HttpContext http) =>
        // unverified: no ad delivery provider is configured.
        Ok(new { delivery_state = "NOT_DELIVERING", eligible = false, reasons = Array.Empty<string>(), preview = (object?)null });

    private static async Task<IResult> AdsIosSignPayload(HttpContext http)
    {
        var body = await ReadBody(http);
        var payload = OptionalText(body, "payload") ?? "";
        // unverified: no Apple attribution key is configured; this local digest is not a
        // SKAdNetwork signature and only keeps the client shape stable.
        var signature = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        return Results.Json(new { payload, signature, algorithm = "sha256-local", timestamp = 0, nonce = "" });
    }

    // =========================================================================================
    // Apex
    // =========================================================================================

    private static async Task<IResult> ApexExperimentsMetadata(HttpContext http)
    {
        await using var db = await Open(http);
        // Reuse getApexExperiments: the same catalog READY serves, including defaults,
        // global/user grants and rollout buckets.
        return Results.Json(await AdminUsersAndConfig.ApexExperiments(db, null, await CurrentUser(http), http.RequestAborted));
    }

    // =========================================================================================
    // Conjure
    // =========================================================================================

    private sealed record ConjureProjectRow(string Id, string Name, string Description, string? Icon, string OwnerId,
        string CreatedAt, string UpdatedAt, bool Published, string? PublishedAt, string? ApplicationId, string? RemixedFrom);

    private static string ProjectsKey(long user) => "conjure_projects:" + AccountSql.Id(user);

    private static async Task<List<ConjureProjectRow>> ReadProjects(SqlConnection db, SqlTransaction? tx, long user, CancellationToken ct) =>
        FromJson<List<ConjureProjectRow>>(await ReadConfig(db, tx, ProjectsKey(user), ct)) ?? [];

    private static Task WriteProjects(SqlConnection db, SqlTransaction? tx, long user, List<ConjureProjectRow> projects, CancellationToken ct) =>
        WriteConfig(db, tx, ProjectsKey(user), JsonSerializer.Serialize(projects, ConjureJson), ct);

    private static int IndexOf(List<ConjureProjectRow> projects, long id)
    {
        var text = AccountSql.Id(id);
        return projects.FindIndex(project => project.Id == text);
    }

    private static async Task<IResult> ConjureProjectsHandler(HttpContext http)
    {
        var user = await CurrentUser(http);
        var ct = http.RequestAborted;
        await using var db = await Open(http);
        if (HttpMethods.IsGet(http.Request.Method))
            return Results.Json(await ReadProjects(db, null, user, ct), ConjureJson);
        if (!HttpMethods.IsPost(http.Request.Method)) return Results.StatusCode(405);

        var body = await ReadBody(http);
        if (!TryText(body, out var name, "name", "title")) return InvalidField("name", "Expected a non-empty string.");
        if (name.Length > 100) return InvalidField("name", "Must be 100 characters or fewer.", "BASE_TYPE_MAX_LENGTH");
        var description = OptionalText(body, "description", "summary") ?? "";
        var icon = OptionalText(body, "icon");
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var projects = await ReadProjects(db, tx, user, ct);
        var now = Timestamp();
        var id = AccountSql.Id(http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next());
        var project = new ConjureProjectRow(id, name, description, icon, AccountSql.Id(user), now, now, false, null, null, null);
        projects.Insert(0, project);
        await WriteProjects(db, tx, user, projects, ct);
        await tx.CommitAsync(ct);
        return Results.Json(project, ConjureJson);
    }

    private static async Task<IResult> ConjureMyProjects(HttpContext http)
    {
        await using var db = await Open(http);
        return Results.Json(await ReadProjects(db, null, await CurrentUser(http), http.RequestAborted), ConjureJson);
    }

    private static async Task<IResult> ConjureProjectHandler(HttpContext http)
    {
        if (!TrySnowflake(http, "id", out var id)) return InvalidField("project_id", "Expected a snowflake id.");
        var user = await CurrentUser(http);
        var ct = http.RequestAborted;
        await using var db = await Open(http);
        if (HttpMethods.IsGet(http.Request.Method))
        {
            var projects = await ReadProjects(db, null, user, ct);
            var index = IndexOf(projects, id);
            return index < 0 ? UnknownProject() : Results.Json(projects[index], ConjureJson);
        }
        var update = HttpMethods.IsPatch(http.Request.Method) || HttpMethods.IsPut(http.Request.Method);
        if (!update && !HttpMethods.IsDelete(http.Request.Method))
            return Results.StatusCode(405);
        var body = update ? await ReadBody(http) : default;
        if (update && body.ValueKind != JsonValueKind.Object)
            return InvalidField("body", "Expected a JSON object.");
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var list = await ReadProjects(db, tx, user, ct);
        var at = IndexOf(list, id);
        if (at < 0) return UnknownProject();
        if (HttpMethods.IsDelete(http.Request.Method))
        {
            list.RemoveAt(at);
            await WriteProjects(db, tx, user, list, ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        }
        var current = list[at];
        var name = OptionalText(body, "name", "title");
        if (name is not null && (name.Length is 0 or > 100)) return InvalidField("name", "Must be 1-100 characters.");
        var updated = current with
        {
            Name = name ?? current.Name,
            Description = OptionalText(body, "description", "summary") ?? current.Description,
            Icon = body.TryGetProperty("icon", out _) ? OptionalText(body, "icon") : current.Icon,
            UpdatedAt = Timestamp()
        };
        list[at] = updated;
        await WriteProjects(db, tx, user, list, ct);
        await tx.CommitAsync(ct);
        return Results.Json(updated, ConjureJson);
    }

    private static async Task<IResult> ConjureInstallScope(HttpContext http)
    {
        if (!TrySnowflake(http, "id", out var id)) return InvalidField("project_id", "Expected a snowflake id.");
        var user = await CurrentUser(http);
        var ct = http.RequestAborted;
        await using var db = await Open(http);
        var projects = await ReadProjects(db, null, user, ct);
        if (IndexOf(projects, id) < 0) return UnknownProject();
        var body = await ReadBody(http);
        if (body.ValueKind != JsonValueKind.Object) return InvalidField("body", "Expected a JSON object.");
        string? scope = OptionalText(body, "install_scope");
        if (scope is null) return InvalidField("install_scope", "Expected a non-empty string.");
        string? guild = OptionalText(body, "guild_id");
        if (guild is not null && !long.TryParse(guild, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            return InvalidField("guild_id", "Expected a snowflake id.");
        if (scope == "guild" && guild is null) return InvalidField("guild_id", "This field is required.");
        string key = "conjure_install_scope:" + AccountSql.Id(user) + ":" + AccountSql.Id(id);
        await WriteConfig(db, null, key, JsonSerializer.Serialize(new { install_scope = scope, guild_id = guild }, ConjureJson), ct);
        return Results.Json(new { project_id = AccountSql.Id(id), install_scope = scope, guild_id = guild });
    }

    private static async Task<IResult> ConjureProjectLimitHandler(HttpContext http)
    {
        var user = await CurrentUser(http);
        await using var db = await Open(http);
        var used = (await ReadProjects(db, null, user, http.RequestAborted)).Count;
        var configured = http.RequestServices.GetRequiredService<IConfiguration>().GetValue<int?>("Spacebar:Conjure:ProjectLimit");
        var limit = configured is > 0 ? configured.Value : FallbackProjectLimit;
        return Results.Json(new { limit, used, remaining = Math.Max(0, limit - used) });
    }

    private static Task<IResult> ConjureApplicationChannels(HttpContext http)
    {
        if (!TrySnowflake(http, "id", out _)) return Task.FromResult(InvalidField("application_id", "Expected a snowflake id."));
        // unverified: no Conjure application backend is configured, so no channels are attached.
        return Ok(Array.Empty<object>());
    }

    private static async Task<IResult> ConjureProjectActionHandler(HttpContext http, string action)
    {
        if (!TrySnowflake(http, "id", out var id)) return InvalidField("project_id", "Expected a snowflake id.");
        var user = await CurrentUser(http);
        var ct = http.RequestAborted;
        await using var db = await Open(http);

        if (action is "remix-ticket" or "ws-ticket")
        {
            var projects = await ReadProjects(db, null, user, ct);
            if (IndexOf(projects, id) < 0) return UnknownProject();
            // unverified: no Conjure backend validates this ticket; it is a local opaque value.
            var ticket = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            return Results.Json(new { ticket, kind = action, project_id = AccountSql.Id(id), expires_at = DateTimeOffset.UtcNow.AddMinutes(5).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) });
        }

        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var list = await ReadProjects(db, tx, user, ct);
        var at = IndexOf(list, id);
        if (at < 0) return UnknownProject();
        var project = list[at];
        if (action == "publish" || action == "unpublish")
        {
            var publish = action == "publish";
            project = project with { Published = publish, PublishedAt = publish ? Timestamp() : null, UpdatedAt = Timestamp() };
            list[at] = project;
            await WriteProjects(db, tx, user, list, ct);
            await tx.CommitAsync(ct);
            return Results.Json(project, ConjureJson);
        }
        // unverified: no Conjure backend validates a publish, so the local project is reported valid.
        if (action == "publish-preview")
            return Results.Json(new { project, valid = true, warnings = Array.Empty<string>(), errors = Array.Empty<string>() }, ConjureJson);
        // unverified: no application is attached to the project, so there is no DM to open.
        return Results.Json(new { project_id = project.Id, channel_id = (string?)null, message = (object?)null, preview_url = (string?)null }, ConjureJson);
    }

    private static async Task<IResult> ConjuringAck(HttpContext http)
    {
        if (!TrySnowflake(http, "id", out var projectId) || !TrySnowflake(http, "id2", out var ackId))
            return InvalidField("id", "Expected snowflake ids.");
        var user = await CurrentUser(http);
        var ct = http.RequestAborted;
        await using var db = await Open(http);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var key = "conjure_acks:" + AccountSql.Id(user);
        var acks = FromJson<Dictionary<string, string>>(await ReadConfig(db, tx, key, ct)) ?? [];
        var at = Timestamp();
        acks[AccountSql.Id(projectId) + ":" + AccountSql.Id(ackId)] = at;
        await WriteConfig(db, tx, key, JsonSerializer.Serialize(acks, ConjureJson), ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { project_id = AccountSql.Id(projectId), ack_id = AccountSql.Id(ackId), acknowledged_at = at });
    }

    // =========================================================================================
    // Gravity
    // =========================================================================================

    private static Task<IResult> GravityContent(HttpContext http) =>
        Ok(new { items = Array.Empty<object>(), has_more = false, cursor = (string?)null });

    private static Task<IResult> GravityChannelScores(HttpContext http) => Ok(new { scores = Array.Empty<object>() });

    private static Task<IResult> GravityGuildScore(HttpContext http) => Ok(new { score = 0, rank = (int?)null });

    private static Task<IResult> GravityRecommendedGuilds(HttpContext http) => Ok(Array.Empty<object>());

    private static Task<IResult> GravityTopicGuilds(HttpContext http) => Ok(Array.Empty<object>());

    // =========================================================================================
    // Orbs arcade
    // =========================================================================================

    private sealed record OrbsGameState(bool Enrolled, string? EnrolledAt, int Score, int HighScore, List<string> Claimed);

    private static string OrbsKey(long user) => "orbs_arcade:" + AccountSql.Id(user);

    private static async Task<Dictionary<string, OrbsGameState>> ReadOrbs(SqlConnection db, SqlTransaction? tx, long user, CancellationToken ct) =>
        FromJson<Dictionary<string, OrbsGameState>>(await ReadConfig(db, tx, OrbsKey(user), ct)) ?? [];

    private static Task WriteOrbs(SqlConnection db, SqlTransaction? tx, long user, Dictionary<string, OrbsGameState> states, CancellationToken ct) =>
        WriteConfig(db, tx, OrbsKey(user), JsonSerializer.Serialize(states, ConjureJson), ct);

    private static object OrbsView(string gameId, OrbsGameState state) => new
    {
        game_id = gameId, enrolled = state.Enrolled, enrolled_at = state.EnrolledAt,
        score = state.Score, high_score = state.HighScore, claimed = state.Claimed
    };

    private static async Task<IResult> OrbsEnrollment(HttpContext http)
    {
        var gameId = RouteValue(http, "id");
        if (gameId is null) return InvalidField("game_id", "Expected a game id.");
        var user = await CurrentUser(http);
        var ct = http.RequestAborted;
        await using var db = await Open(http);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var states = await ReadOrbs(db, tx, user, ct);
        var state = states.GetValueOrDefault(gameId) ?? new OrbsGameState(false, null, 0, 0, []);
        if (HttpMethods.IsPost(http.Request.Method) || HttpMethods.IsPut(http.Request.Method) || HttpMethods.IsPatch(http.Request.Method))
            state = state.Enrolled ? state : state with { Enrolled = true, EnrolledAt = Timestamp() };
        states[gameId] = state;
        await WriteOrbs(db, tx, user, states, ct);
        await tx.CommitAsync(ct);
        return Results.Json(OrbsView(gameId, state));
    }

    private static async Task<IResult> OrbsReset(HttpContext http)
    {
        var gameId = RouteValue(http, "id");
        if (gameId is null) return InvalidField("game_id", "Expected a game id.");
        var user = await CurrentUser(http);
        var ct = http.RequestAborted;
        await using var db = await Open(http);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var states = await ReadOrbs(db, tx, user, ct);
        var state = (states.GetValueOrDefault(gameId) ?? new OrbsGameState(false, null, 0, 0, [])) with { Score = 0 };
        states[gameId] = state;
        await WriteOrbs(db, tx, user, states, ct);
        await tx.CommitAsync(ct);
        return Results.Json(OrbsView(gameId, state));
    }

    private static async Task<IResult> OrbsClaimReward(HttpContext http)
    {
        var gameId = RouteValue(http, "id");
        if (gameId is null) return InvalidField("game_id", "Expected a game id.");
        var user = await CurrentUser(http);
        var ct = http.RequestAborted;
        await using var db = await Open(http);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var states = await ReadOrbs(db, tx, user, ct);
        var state = states.GetValueOrDefault(gameId) ?? new OrbsGameState(false, null, 0, 0, []);
        if (!state.Enrolled) state = state with { Enrolled = true, EnrolledAt = Timestamp() };

        // Reuse the store catalogue: the first store item is the local arcade reward.
        string? sku = null, name = null, itemType = null;
        await using (var query = AccountSql.Command(db, "SELECT TOP (1) CONVERT(varchar(20),id), name, type FROM dbo.store_items ORDER BY id;", tx))
        await using (var reader = await query.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                sku = reader.GetString(0);
                name = reader.GetString(1);
                itemType = reader.GetInt32(2) switch { 0 => "avatar_decoration", 2 => "nameplate", _ => "collectible" };
            }
        }

        var claimed = false;
        if (sku is not null && !state.Claimed.Contains(sku, StringComparer.Ordinal))
        {
            await using (var insert = AccountSql.Command(db, """
                INSERT INTO dbo.user_collectibles (user_id, sku_id, item_type, purchased_at)
                SELECT @user, @sku, @type, SYSUTCDATETIME()
                WHERE NOT EXISTS (SELECT 1 FROM dbo.user_collectibles WITH (UPDLOCK, HOLDLOCK) WHERE user_id=@user AND sku_id=@sku);
                """, tx, ("user", user), ("sku", sku), ("type", itemType ?? "collectible")))
                await insert.ExecuteNonQueryAsync(ct);
            state = state with { Claimed = [.. state.Claimed, sku] };
            claimed = true;
        }
        states[gameId] = state;
        await WriteOrbs(db, tx, user, states, ct);
        await tx.CommitAsync(ct);
        return Results.Json(new
        {
            claimed,
            reward = sku is null ? null : new { sku_id = sku, name, item_type = itemType },
            state = OrbsView(gameId, state)
        });
    }

    private static async Task<IResult> OrbsMe(HttpContext http)
    {
        var user = await CurrentUser(http);
        var ct = http.RequestAborted;
        await using var db = await Open(http);
        var states = await ReadOrbs(db, null, user, ct);
        // POST/PUT/PATCH persists one game's local progress; GET lists every arcade game.
        if (!HttpMethods.IsGet(http.Request.Method))
        {
            var body = await ReadBody(http);
            var gameId = OptionalText(body, "game_id", "id");
            if (gameId is null) return InvalidField("game_id", "Expected a game id.");
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            states = await ReadOrbs(db, tx, user, ct);
            var current = states.GetValueOrDefault(gameId) ?? new OrbsGameState(false, null, 0, 0, []);
            var score = body.TryGetProperty("score", out var scoreNode) && scoreNode.TryGetInt32(out var scoreValue) ? scoreValue : current.Score;
            var high = body.TryGetProperty("high_score", out var highNode) && highNode.TryGetInt32(out var highValue) ? highValue : current.HighScore;
            var enrolled = OptionalBool(body, "enrolled", current.Enrolled);
            var claimed = current.Claimed;
            if (body.TryGetProperty("claimed", out var claimedNode) && claimedNode.ValueKind == JsonValueKind.Array)
                claimed = claimedNode.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToList();
            var next = current with
            {
                Enrolled = enrolled,
                EnrolledAt = current.EnrolledAt ?? (enrolled ? Timestamp() : null),
                Score = score,
                HighScore = Math.Max(high, score),
                Claimed = claimed
            };
            states[gameId] = next;
            await WriteOrbs(db, tx, user, states, ct);
            await tx.CommitAsync(ct);
            return Results.Json(OrbsView(gameId, next), ConjureJson);
        }
        var games = new List<object>();
        await using (var packs = AccountSql.Command(db, "SELECT TOP (50) CONVERT(varchar(20),id), name, summary FROM dbo.store_packs ORDER BY position, id;"))
        await using (var reader = await packs.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetString(0);
                var state = states.GetValueOrDefault(id);
                games.Add(new
                {
                    id, name = reader.GetString(1), summary = reader.GetString(2),
                    enrolled = state?.Enrolled ?? false, score = state?.Score ?? 0, high_score = state?.HighScore ?? 0
                });
            }
        var collectibles = new List<object>();
        await using (var owned = AccountSql.Command(db, "SELECT sku_id, item_type, purchased_at FROM dbo.user_collectibles WHERE user_id=@user ORDER BY purchased_at DESC;", null, ("user", user)))
        await using (var reader = await owned.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                collectibles.Add(new { sku_id = reader.GetString(0), item_type = reader.GetString(1), purchased_at = AccountSql.Utc(reader.GetValue(2)) });
        return Results.Json(new { games, collectibles, active_game_id = (string?)null });
    }

    // =========================================================================================
    // Tutorial
    // =========================================================================================

    private sealed record TutorialIndicatorRow(string IndicatorId, bool Seen, bool Dismissed, bool Suppressed, string? UpdatedAt);

    private static string TutorialKey(long user) => "tutorial_indicators:" + AccountSql.Id(user);

    private static async Task<List<TutorialIndicatorRow>> ReadTutorial(SqlConnection db, SqlTransaction? tx, long user, CancellationToken ct) =>
        FromJson<List<TutorialIndicatorRow>>(await ReadConfig(db, tx, TutorialKey(user), ct)) ?? [];

    private static Task WriteTutorial(SqlConnection db, SqlTransaction? tx, long user, List<TutorialIndicatorRow> indicators, CancellationToken ct) =>
        WriteConfig(db, tx, TutorialKey(user), JsonSerializer.Serialize(indicators, ConjureJson), ct);

    private static TutorialIndicatorRow FindIndicator(List<TutorialIndicatorRow> indicators, string id) =>
        indicators.FirstOrDefault(indicator => indicator.IndicatorId == id) ?? new TutorialIndicatorRow(id, false, false, false, null);

    private static async Task<IResult> TutorialIndicatorsHandler(HttpContext http)
    {
        var user = await CurrentUser(http);
        var ct = http.RequestAborted;
        await using var db = await Open(http);
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsPost(http.Request.Method) && !HttpMethods.IsPatch(http.Request.Method))
            return Results.StatusCode(405);
        if (HttpMethods.IsGet(http.Request.Method))
            return Results.Json(new { indicators = await ReadTutorial(db, null, user, ct) }, ConjureJson);

        var body = await ReadBody(http);
        if (!TryText(body, out var id, "indicator_id", "id")) return InvalidField("indicator_id", "Expected a non-empty string.");
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var indicators = await ReadTutorial(db, tx, user, ct);
        var current = FindIndicator(indicators, id);
        var updated = current with
        {
            Seen = OptionalBool(body, "seen", current.Seen),
            Dismissed = OptionalBool(body, "dismissed", current.Dismissed),
            Suppressed = OptionalBool(body, "suppressed", current.Suppressed),
            UpdatedAt = Timestamp()
        };
        indicators.RemoveAll(indicator => indicator.IndicatorId == id);
        indicators.Add(updated);
        await WriteTutorial(db, tx, user, indicators, ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { indicators }, ConjureJson);
    }

    private static async Task<IResult> TutorialIndicatorHandler(HttpContext http)
    {
        var id = RouteValue(http, "id");
        if (id is null) return InvalidField("indicator_id", "Expected a non-empty string.");
        var user = await CurrentUser(http);
        var ct = http.RequestAborted;
        await using var db = await Open(http);
        if (HttpMethods.IsGet(http.Request.Method))
            return Results.Json(FindIndicator(await ReadTutorial(db, null, user, ct), id), ConjureJson);
        var update = HttpMethods.IsPatch(http.Request.Method) || HttpMethods.IsPut(http.Request.Method);
        if (!update && !HttpMethods.IsDelete(http.Request.Method))
            return Results.StatusCode(405);

        var body = update ? await ReadBody(http) : default;
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var indicators = await ReadTutorial(db, tx, user, ct);
        if (HttpMethods.IsDelete(http.Request.Method))
        {
            indicators.RemoveAll(indicator => indicator.IndicatorId == id);
            await WriteTutorial(db, tx, user, indicators, ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        }
        var current = FindIndicator(indicators, id);
        var updated = current with
        {
            Seen = OptionalBool(body, "seen", current.Seen),
            Dismissed = OptionalBool(body, "dismissed", current.Dismissed),
            Suppressed = OptionalBool(body, "suppressed", current.Suppressed),
            UpdatedAt = Timestamp()
        };
        indicators.RemoveAll(indicator => indicator.IndicatorId == id);
        indicators.Add(updated);
        await WriteTutorial(db, tx, user, indicators, ct);
        await tx.CommitAsync(ct);
        return Results.Json(updated, ConjureJson);
    }

    private static async Task<IResult> TutorialSuppress(HttpContext http)
    {
        var user = await CurrentUser(http);
        var ct = http.RequestAborted;
        var body = await ReadBody(http);
        var id = OptionalText(body, "indicator_id", "id");
        var suppress = OptionalBool(body, "suppress", true);
        await using var db = await Open(http);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var indicators = await ReadTutorial(db, tx, user, ct);
        var now = Timestamp();
        if (id is null)
        {
            for (var i = 0; i < indicators.Count; i++)
                indicators[i] = indicators[i] with { Suppressed = suppress, UpdatedAt = now };
        }
        else
        {
            var current = FindIndicator(indicators, id);
            indicators.RemoveAll(indicator => indicator.IndicatorId == id);
            indicators.Add(current with { Suppressed = suppress, UpdatedAt = now });
        }
        await WriteTutorial(db, tx, user, indicators, ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { indicators }, ConjureJson);
    }

    // =========================================================================================
    // Surveys
    // =========================================================================================

    private static string SurveyKey(long user, string surveyId) => "survey_session:" + AccountSql.Id(user) + ":" + surveyId;

    private static async Task<JsonObject?> ReadSurvey(SqlConnection db, SqlTransaction? tx, long user, string surveyId, CancellationToken ct)
    {
        var raw = await ReadConfig(db, tx, SurveyKey(user, surveyId), ct);
        if (string.IsNullOrEmpty(raw)) return null;
        try { return JsonNode.Parse(raw) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static Task WriteSurvey(SqlConnection db, SqlTransaction? tx, long user, string surveyId, JsonObject session, CancellationToken ct) =>
        WriteConfig(db, tx, SurveyKey(user, surveyId), session.ToJsonString(ConjureJson), ct);

    private static JsonObject NewSurvey(HttpContext http, long user, string surveyId) => new()
    {
        ["session_id"] = AccountSql.Id(http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next()),
        ["survey_id"] = surveyId,
        ["user_id"] = AccountSql.Id(user),
        ["started_at"] = Timestamp(),
        ["submitted_at"] = null,
        ["status"] = "open",
        ["responses"] = new JsonArray()
    };

    private static async Task<IResult> SurveySessionRoute(HttpContext http)
    {
        var surveyId = RouteValue(http, "id");
        if (surveyId is null) return InvalidField("survey_id", "Expected a survey id.");
        var user = await CurrentUser(http);
        var ct = http.RequestAborted;
        await using var db = await Open(http);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var session = await ReadSurvey(db, tx, user, surveyId, ct);
        if (session is null)
        {
            session = NewSurvey(http, user, surveyId);
            await WriteSurvey(db, tx, user, surveyId, session, ct);
        }
        await tx.CommitAsync(ct);
        return Results.Json(session);
    }

    private static async Task<IResult> SurveySubmit(HttpContext http)
    {
        var surveyId = RouteValue(http, "id");
        if (surveyId is null) return InvalidField("survey_id", "Expected a survey id.");
        var body = await ReadBody(http);
        JsonNode? responses = null;
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("responses", out var value))
        {
            if (value.ValueKind != JsonValueKind.Array) return InvalidField("responses", "Expected an array.");
            responses = JsonNode.Parse(value.GetRawText());
        }
        else if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("answers", out var answers))
        {
            if (answers.ValueKind != JsonValueKind.Array) return InvalidField("answers", "Expected an array.");
            responses = JsonNode.Parse(answers.GetRawText());
        }
        if (responses is null) return InvalidField("responses", "Expected an array.");

        var user = await CurrentUser(http);
        var ct = http.RequestAborted;
        await using var db = await Open(http);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var session = await ReadSurvey(db, tx, user, surveyId, ct) ?? NewSurvey(http, user, surveyId);
        session["responses"] = responses;
        session["submitted_at"] = Timestamp();
        session["status"] = "submitted";
        await WriteSurvey(db, tx, user, surveyId, session, ct);
        await tx.CommitAsync(ct);
        return Results.Json(session);
    }
}
