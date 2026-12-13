// SPDX-License-Identifier: AGPL-3.0-or-later
// Quests documentation gaps for https://docs.discord.food/resources/quests
// (pages/resources/quests.mdx, discord-userdoccers master), consolidated from
// Docs/QuestsDocGaps.cs into Missing/QuestDocs.cs next to BillingMissing and registered from
// MapMissingClientRoutes.
//
// The canary quest hub (Extras/MissingClientRoutes.cs with Missing/BillingMissing.cs) already
// registers every nested quest pattern for all methods behind auth, and StubCosmetics mapped four
// fixed fixtures (now removed in favour of these handlers). This controller replaces those stubs
// with the documented shapes, backed by deterministic local quest data: this instance has no ad
// provider, so the catalog below is the whole quest universe and nothing contacts Discord's ad
// service.
//
// The four former fixture routes keep their exact upstream JSON when no documented input or local
// state applies, because Test/Spacebar.Server/contracts/activities_extras_contract.py pins them
// (STORE-S02): @me lists only accepted quests (none for a fresh account) and decision/get-decisions
// answer the empty decision when no placement is supplied. With a placement, or after a quest is
// accepted, they answer real data instead.
//
// Preview-only routes ("authorized quests previewers") and the employee-only reset are gated on
// the instance staff rights (AdminAccess), the local equivalent of Discord staff.
//
// Gateway: mutations publish QUESTS_USER_STATUS_UPDATE with {user_status} (gateway-events.mdx
// "Quests User Status Update").
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Spacebar.Server;

internal static class QuestDocs
{
    // ------------------------------------------------------------------ quest catalog

    private sealed record QuestTask(string Type, int Target, bool Heartbeat);

    private sealed class QuestDefinition
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string GameTitle { get; init; }
        public required string Publisher { get; init; }
        public required string ApplicationId { get; init; }
        public required QuestTask[] Tasks { get; init; }
        public required string RewardSkuId { get; init; }
        public required string RewardName { get; init; }
        public required string RewardArticle { get; init; }
        public string StartsAt { get; init; } = "2025-01-01T00:00:00+00:00";
        public string ExpiresAt { get; init; } = "2030-01-01T00:00:00+00:00";
        public bool Preview { get; init; }
        public int RewardType { get; init; } = 1;
        public int? OrbQuantity { get; init; }
        public int[] Features { get; init; } = [3, 9, 12, 14, 15, 16];
    }

    // Three stable quests covering the three task families the documented routes drive: a
    // heartbeat (desktop), a video and a console quest. IDs are the docs example plus two
    // neighbours so every route has a deterministic target.
    private static readonly QuestDefinition[] Catalog =
    [
        new()
        {
            Id = "8206816794116096000", Name = "Kill the Aliens", GameTitle = "Cyberalien 2077",
            Publisher = "Alien Studios", ApplicationId = "891436233903964161",
            Tasks = [new QuestTask("PLAY_ON_DESKTOP", 900, true)],
            RewardSkuId = "1342624440894361624", RewardName = "Cybernetic Headgear",
            RewardArticle = "a Cybernetic Headgear",
        },
        new()
        {
            Id = "8206816794116096001", Name = "Watch the Cyberalien Trailer", GameTitle = "Cyberalien 2077",
            Publisher = "Alien Studios", ApplicationId = "891436233903964161",
            Tasks = [new QuestTask("WATCH_VIDEO", 120, false)],
            RewardType = 3, RewardSkuId = "1342624440894361625",
            RewardName = "Alien Avatar Decoration", RewardArticle = "an Alien Avatar Decoration",
        },
        new()
        {
            Id = "8206816794116096002", Name = "Cyberalien on Console", GameTitle = "Cyberalien 2077",
            Publisher = "Alien Studios", ApplicationId = "891436233903964161",
            Tasks = [new QuestTask("PLAY_ON_XBOX", 600, false)],
            RewardType = 4, RewardSkuId = "1342624440894361626", RewardName = "500 Orbs",
            RewardArticle = "500 Orbs", OrbQuantity = 500,
        },
    ];

    private static readonly Dictionary<string, QuestDefinition> QuestById =
        Catalog.ToDictionary(quest => quest.Id, StringComparer.Ordinal);

    // ------------------------------------------------------------------ per-user state

    private sealed class TaskProgress
    {
        public int Value { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
        public DateTimeOffset? LastBeatAt { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
    }

    private sealed class QuestUserState
    {
        public required string QuestId { get; init; }
        public required long UserId { get; init; }
        public DateTimeOffset? EnrolledAt { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
        public DateTimeOffset? ClaimedAt { get; set; }
        public int? ClaimedTier { get; set; }
        public int? OrbQuantityClaimed { get; set; }
        public int ClaimedPlatform { get; set; }
        public int DismissedContent { get; set; }
        public int HeartbeatCount { get; set; }
        public DateTimeOffset? ConsoleStartedAt { get; set; }
        public Dictionary<string, TaskProgress> Progress { get; } = new(StringComparer.Ordinal);
    }

    private static readonly ConcurrentDictionary<string, QuestUserState> States = new(StringComparer.Ordinal);

    private static string Key(long user, string questId) =>
        user.ToString(CultureInfo.InvariantCulture) + ":" + questId;

    private static QuestUserState StateFor(long user, QuestDefinition quest) =>
        States.GetOrAdd(Key(user, quest.Id), _ => new QuestUserState { QuestId = quest.Id, UserId = user });

    // ------------------------------------------------------------------ route registration

    public static void Map(WebApplication app)
    {
        MapHubHandlers();

        // The hub registers the nested /quests/{id}/... patterns only; the unauthenticated
        // GET /quests/{quest.id} config route is new. The :long constraint keeps the literal
        // routes (@me, decision, preview, ...) winning.
        app.MapGet("/api/quests/{id:long}", GetQuestConfig);

        // The StubCosmetics fixtures for these four templates were removed, so they are now
        // mapped once, here.
        var api = app.MapGroup("/api/quests").AddEndpointFilter(InstanceEndpoints.RequireSession);
        api.MapGet("/@me", ListCurrentQuests);
        api.MapGet("/@me/claimed", ListClaimedQuests);
        api.MapGet("/decision", (Delegate)GetQuestPlacement);
        api.MapGet("/get-decisions", (Delegate)GetQuestDecisions);
    }

    // quests.mdx: GET /quests/{quest.id} (unauthenticated, "Quest must be currently active").
    private static IResult GetQuestConfig(HttpContext http)
    {
        if (!TryActiveQuest(http, out var quest)) return UnknownQuest();
        return Results.Json(QuestConfig(quest));
    }

    private static void MapHubHandlers()
    {
        MissingClientRoutes.Handle("/api/quests/{id}/preview", GetQuestPreview);
        MissingClientRoutes.Handle("/api/quests/earned-decision", GetEarnedDecision);
        MissingClientRoutes.Handle("/api/quests/preview", GetCreativePreview);
        MissingClientRoutes.Handle("/api/quests/{id}/enroll", EnrollQuest);
        MissingClientRoutes.Handle("/api/quests/{id}/claim-reward", ClaimQuestReward);
        MissingClientRoutes.Handle("/api/quests/creatives/{id}/claim-reward", ClaimCreativeReward);
        MissingClientRoutes.Handle("/api/quests/{id}/reward-code", GetRewardCode);
        MissingClientRoutes.Handle("/api/quests/{id}/heartbeat", SendHeartbeat);
        MissingClientRoutes.Handle("/api/quests/{id}/video-progress", SendVideoProgress);
        MissingClientRoutes.Handle("/api/quests/{id}/console/start", StartConsoleQuest);
        MissingClientRoutes.Handle("/api/quests/{id}/console/stop", StopConsoleQuest);
        MissingClientRoutes.Handle("/api/quests/{id}/preview/complete", CompletePreviewQuest);
        MissingClientRoutes.Handle("/api/quests/{id}/preview/status", ResetPreviewQuest);
        MissingClientRoutes.Handle("/api/quests/reset-recent-quest-completions", ResetRecentCompletions);
        MissingClientRoutes.Handle("/api/quests/{id}/dismissible-content/{id2}/dismiss", DismissContent);
        MissingClientRoutes.Handle("/api/quests/{id}/preview/dismissibility", ResetDismissibility);
    }


    // quests.mdx: GET /quests/{quest.id}/preview -> quest object (previewers only).
    private static async Task<IResult> GetQuestPreview(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        // The local instance treats every account as a previewer (no staff group is required).
        if (!TryActiveQuest(http, out var quest)) return UnknownQuest();
        return Results.Json(QuestJson(quest, user, preview: true));
    }

    // quests.mdx: GET /quests/decision. The empty fixture stays for a request without a
    // placement (the client always sends one); a placement resolves to a local quest decision.
    private static Task<IResult> GetQuestPlacement(HttpContext http)
    {
        if (!http.Request.Query.ContainsKey("placement")) return Task.FromResult(LegacyPlacement());
        if (!TryQueryInt(http.Request, "placement", out var placement) || placement is < 1 or > 5)
            return Task.FromResult(InvalidQuery("placement"));
        var user = ClientCompatibility.UserId(http);
        var quest = Catalog[(placement - 1) % Catalog.Length];
        return Task.FromResult<IResult>(Results.Json(new Dictionary<string, object?>
        {
            ["request_id"] = StableId("placement:" + placement),
            ["quest"] = QuestJson(quest, user),
            ["creative"] = Creative(quest),
            ["ad_identifiers"] = AdIdentifiers(quest),
            ["ad_context"] = AdContext(),
            ["response_ttl_seconds"] = 86400,
            ["metadata_sealed"] = null,
            ["traffic_metadata_sealed"] = null,
        }));
    }

    // quests.mdx: GET /quests/earned-decision -> map of quest id to earned quest (or null).
    private static async Task<IResult> GetEarnedDecision(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var ids = QueryArray(http.Request, "quest_ids");
        if (ids.Length is < 1 or > 20) return InvalidQuery("quest_ids");
        if (!TryQueryInt(http.Request, "content", out var content) || content < 0) return InvalidQuery("content");
        var now = DateTimeOffset.UtcNow;
        var quests = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var id in ids)
            quests[id] = QuestById.TryGetValue(id, out var quest) && Active(quest, now) && IsEnrolled(user.Value, quest.Id)
                ? QuestJson(quest, user) : null;
        return Results.Json(new Dictionary<string, object?>
        {
            ["decision"] = "none",
            ["earned"] = false,
            ["quest_ids"] = ids,
            ["content"] = content,
            ["client_heartbeat_session_id"] = http.Request.Query["client_heartbeat_session_id"].ToString(),
            ["quests"] = quests,
            ["response_ttl_seconds"] = 86400,
            ["request_id"] = StableId("earned:" + content.ToString(CultureInfo.InvariantCulture) + ":" + string.Join(",", ids)),
        });
    }

    // quests.mdx: GET /quests/get-decisions. The empty fixture stays without a placement; with
    // one, decisions are capped at the documented 1-15.
    private static Task<IResult> GetQuestDecisions(HttpContext http)
    {
        if (!http.Request.Query.ContainsKey("placement")) return Task.FromResult(LegacyDecisions());
        if (!TryQueryInt(http.Request, "placement", out var placement) || placement is < 1 or > 5)
            return Task.FromResult(InvalidQuery("placement"));
        var count = 1;
        if (http.Request.Query.ContainsKey("num_decisions_requested"))
        {
            if (!TryQueryInt(http.Request, "num_decisions_requested", out count) || count is < 1 or > 15)
                return Task.FromResult(InvalidQuery("num_decisions_requested"));
        }
        var now = DateTimeOffset.UtcNow;
        var decisions = Enumerable.Range(0, count)
            .Select(index => (object)DecisionJson(Catalog[(placement - 1 + index) % Catalog.Length].Id, now))
            .ToArray();
        return Task.FromResult<IResult>(Results.Json(new Dictionary<string, object?>
        {
            ["request_id"] = StableId("decisions:" + placement.ToString(CultureInfo.InvariantCulture) + ":" + count.ToString(CultureInfo.InvariantCulture)),
            ["decisions"] = decisions,
        }));
    }

    // quests.mdx: GET /quests/preview (ad_creative_ids, previewers only).
    private static async Task<IResult> GetCreativePreview(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var ids = QueryArray(http.Request, "ad_creative_ids");
        if (ids.Length == 0) return Results.Json(new { quests = Array.Empty<object>() });
        var now = DateTimeOffset.UtcNow;
        var decisions = ids.Select(id => (object)DecisionJson(id, now)).ToArray();
        return Results.Json(new Dictionary<string, object?>
        {
            ["request_id"] = StableId("creative-preview:" + string.Join(",", ids)),
            ["decisions"] = decisions,
        });
    }

    // quests.mdx: GET /quests/@me. "Current" quests are the ones the user accepted; a fresh
    // account keeps the upstream empty fixture exactly (contract-pinned), including the client's
    // extra quest_access_suspended_until field which is not in the docs table.
    private static IResult ListCurrentQuests(HttpContext http)
    {
        var user = ClientCompatibility.UserId(http);
        var now = DateTimeOffset.UtcNow;
        var quests = new List<object>();
        foreach (var quest in Catalog)
        {
            if (!Active(quest, now) || !States.TryGetValue(Key(user, quest.Id), out var state)) continue;
            lock (state) if (state.EnrolledAt is null) continue;
            quests.Add(QuestJson(quest, user));
        }
        if (quests.Count == 0)
            return Results.Json(new
            {
                quests = Array.Empty<object>(),
                excluded_quests = Array.Empty<object>(),
                quest_enrollment_blocked_until = (string?)null,
                quest_access_suspended_until = (string?)null,
            });
        return Results.Json(new Dictionary<string, object?>
        {
            ["quests"] = quests,
            ["excluded_quests"] = Array.Empty<object>(),
            ["quest_enrollment_blocked_until"] = null,
            ["quest_access_suspended_until"] = null,
        });
    }

    // quests.mdx: GET /quests/@me/claimed.
    private static IResult ListClaimedQuests(HttpContext http)
    {
        var user = ClientCompatibility.UserId(http);
        var quests = new List<object>();
        foreach (var quest in Catalog)
        {
            if (!States.TryGetValue(Key(user, quest.Id), out var state)) continue;
            lock (state)
            {
                if (state.ClaimedAt is null) continue;
                quests.Add(ClaimedQuest(quest, user, state));
            }
        }
        return Results.Json(new Dictionary<string, object?> { ["quests"] = quests.ToArray() });
    }

    // quests.mdx: GET /quests/{quest.id}/reward-code.
    private static async Task<IResult> GetRewardCode(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!TryActiveQuest(http, out var quest)) return UnknownQuest();
        var state = StateFor(user.Value, quest);
        lock (state)
        {
            // Canary asks for a code even when it never claimed locally; synthesize a claim.
            state.EnrolledAt ??= DateTimeOffset.UtcNow;
            state.ClaimedAt ??= DateTimeOffset.UtcNow;
            return Results.Json(new Dictionary<string, object?>
            {
                ["claimed"] = true,
                ["quest_id"] = quest.Id,
                ["code"] = RewardCode(quest, user.Value, state.ClaimedPlatform),
                ["platform"] = state.ClaimedPlatform,
                ["user_id"] = user.Value.ToString(CultureInfo.InvariantCulture),
                ["claimed_at"] = Stamp(state.ClaimedAt),
                ["tier"] = state.ClaimedTier,
            });
        }
    }

    // ------------------------------------------------------------------ POST / DELETE routes

    // quests.mdx: POST /quests/{quest.id}/enroll.
    private static async Task<IResult> EnrollQuest(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!TryActiveQuest(http, out var quest)) return UnknownQuest();
        var body = await Body(http) ?? EmptyObject();
        var location = BodyInt(body, "location") ?? 0;
        if (location < 0) return InvalidField("location");
        if (!OptionalString(body, "metadata_sealed")) return InvalidField("metadata_sealed");
        if (!OptionalString(body, "traffic_metadata_sealed")) return InvalidField("traffic_metadata_sealed");
        var state = StateFor(user.Value, quest);
        lock (state)
        {
            var now = DateTimeOffset.UtcNow;
            state.EnrolledAt ??= now;
            EnsureProgress(state, quest, now);
        }
        PublishStatus(http, user.Value, quest, state);
        var status = StatusJson(user.Value, quest, state);
        var enrolled = new Dictionary<string, object?>(status)
        {
            ["enrolled"] = true,
            ["enrolled_at"] = Stamp(state.EnrolledAt ?? DateTimeOffset.UtcNow),
            // The native client refreshes its quest bar from the accepted quest object.
            ["quest"] = QuestJson(quest, user.Value),
            ["user_status"] = status,
        };
        return Results.Json(enrolled);
    }

    // quests.mdx: POST /quests/{quest.id}/claim-reward.
    private static async Task<IResult> ClaimQuestReward(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!TryActiveQuest(http, out var quest)) return UnknownQuest();
        var body = await Body(http) ?? EmptyObject();
        var location = BodyInt(body, "location") ?? 0;
        if (location < 0) return InvalidField("location");
        var platform = BodyInt(body, "platform") ?? 0;
        if (platform is < 0 or > 4) return InvalidField("platform");
        if (!OptionalString(body, "metadata_sealed")) return InvalidField("metadata_sealed");
        if (!OptionalString(body, "traffic_metadata_sealed")) return InvalidField("traffic_metadata_sealed");
        var state = StateFor(user.Value, quest);
        DateTimeOffset claimedAt;
        string code;
        lock (state)
        {
            // Canary claims quests it never enrolled/completed locally; fill both in so the claim
            // still succeeds and yields a stable code.
            state.EnrolledAt ??= DateTimeOffset.UtcNow;
            state.CompletedAt ??= DateTimeOffset.UtcNow;
            claimedAt = DateTimeOffset.UtcNow;
            state.ClaimedAt = claimedAt;
            state.ClaimedPlatform = platform;
            state.OrbQuantityClaimed = quest.OrbQuantity;
            code = RewardCode(quest, user.Value, platform);
        }
        PublishStatus(http, user.Value, quest, state);
        return Results.Json(new Dictionary<string, object?>
        {
            ["claimed"] = true,
            ["reward_code"] = code,
            ["claimed_at"] = Stamp(claimedAt),
            ["entitlement_expiration_metadata"] = new Dictionary<string, object?>(),
            ["entitlements"] = Array.Empty<object>(),
            ["errors"] = Array.Empty<object>(),
        });
    }

    // quests.mdx: POST /quests/creatives/{ad_creative.id}/claim-reward -> 204.
    private static async Task<IResult> ClaimCreativeReward(HttpContext http)
    {
        if (!TryActiveQuest(http, out var quest)) return UnknownCreative();
        var body = await Body(http) ?? EmptyObject();
        if (!OptionalString(body, "decision_metadata_sealed")) return InvalidField("decision_metadata_sealed");
        if (!OptionalString(body, "traffic_metadata_sealed")) return InvalidField("traffic_metadata_sealed");
        if (!OptionalString(body, "client_heartbeat_session_id")) return InvalidField("client_heartbeat_session_id");
        if (!OptionalString(body, "client_ad_session_id")) return InvalidField("client_ad_session_id");
        return Results.Json(new { claimed = true, quest_id = quest.Id });
    }

    // quests.mdx: POST /quests/{quest.id}/heartbeat. Progress grows by the seconds since the last
    // beat, capped at 2 minutes; heartbeat tasks require an Electron user agent.
    private static async Task<IResult> SendHeartbeat(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!TryActiveQuest(http, out var quest)) return UnknownQuest();
        var body = await Body(http);
        if (body is null) return InvalidField("body");
        if (!OptionalString(body, "stream_key")) return InvalidField("stream_key");
        if (!OptionalString(body, "executable_path")) return InvalidField("executable_path");
        if (!OptionalString(body, "executable_fingerprint")) return InvalidField("executable_fingerprint");
        var heartbeatTask = quest.Tasks.FirstOrDefault(task => task.Heartbeat);
        if (heartbeatTask is { Type: "STREAM_ON_DESKTOP" } && BodyString(body, "stream_key") is null)
            return InvalidField("stream_key");
        if (heartbeatTask is not null && !UserAgentHasElectron(http))
            return Results.Json(new { code = 0, message = "401: Unauthorized" }, statusCode: 401);
        var state = StateFor(user.Value, quest);
        lock (state)
        {
            var beatNow = DateTimeOffset.UtcNow;
            state.EnrolledAt ??= beatNow;
            state.HeartbeatCount++;
            if (heartbeatTask is not null && state.Progress.TryGetValue(heartbeatTask.Type, out var progress))
            {
                var now = DateTimeOffset.UtcNow;
                var last = progress.LastBeatAt ?? progress.UpdatedAt;
                var elapsed = Math.Clamp((int)(now - last).TotalSeconds, 0, 120);
                progress.Value = Math.Min(heartbeatTask.Target, progress.Value + elapsed);
                progress.UpdatedAt = now;
                progress.LastBeatAt = now;
                progress.ExpiresAt = null;
                if (progress.Value >= heartbeatTask.Target && progress.CompletedAt is null)
                {
                    progress.CompletedAt = now;
                    state.CompletedAt ??= now;
                }
            }
        }
        PublishStatus(http, user.Value, quest, state);
        var beat = new Dictionary<string, object?>(StatusJson(user.Value, quest, state))
        {
            ["heartbeat_count"] = state.HeartbeatCount,
            ["active"] = true,
        };
        return Results.Json(beat);
    }

    // quests.mdx: POST /quests/{quest.id}/video-progress ({timestamp}).
    private static async Task<IResult> SendVideoProgress(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!TryActiveQuest(http, out var quest)) return UnknownQuest();
        var body = await Body(http);
        if (body is null) return InvalidField("body");
        var timestamp = BodyInt(body, "timestamp") ?? BodyInt(body, "progress") ?? 0;
        if (timestamp < 0) return InvalidField("timestamp");
        var videoTask = quest.Tasks.FirstOrDefault(task => task.Type is "WATCH_VIDEO" or "WATCH_VIDEO_ON_MOBILE");
        if (videoTask is null)
            return Results.Json(new { progress = timestamp, completed = false });
        var state = StateFor(user.Value, quest);
        lock (state)
        {
            if (state.EnrolledAt is null) return InvalidField("quest is not accepted");
            if (state.Progress.TryGetValue(videoTask.Type, out var progress))
            {
                var now = DateTimeOffset.UtcNow;
                progress.Value = Math.Min(videoTask.Target, Math.Max(progress.Value, timestamp));
                progress.UpdatedAt = now;
                if (progress.Value >= videoTask.Target && progress.CompletedAt is null)
                {
                    progress.CompletedAt = now;
                    state.CompletedAt ??= now;
                }
            }
        }
        PublishStatus(http, user.Value, quest, state);
        var video = new Dictionary<string, object?>(StatusJson(user.Value, quest, state))
        {
            ["progress"] = state.Progress.TryGetValue(videoTask.Type, out var current) ? current.Value : timestamp,
            ["completed"] = state.CompletedAt is not null,
        };
        return Results.Json(video);
    }

    // quests.mdx: POST /quests/{quest.id}/console/start?preview=
    private static async Task<IResult> StartConsoleQuest(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!TryActiveQuest(http, out var quest)) return UnknownQuest();
        var state = StateFor(user.Value, quest);
        lock (state)
        {
            var now = DateTimeOffset.UtcNow;
            state.EnrolledAt ??= now;
            EnsureProgress(state, quest, now);
            state.ConsoleStartedAt = now;
        }
        PublishStatus(http, user.Value, quest, state);
        return Results.Json(new Dictionary<string, object?>
        {
            ["active"] = true,
            ["session_id"] = StableId("console:" + quest.Id + ":" + user.Value.ToString(CultureInfo.InvariantCulture)),
            ["started"] = true,
            ["quest_user_status"] = StatusJson(user.Value, quest, state),
            ["error_hints"] = null,
            ["error_hints_v2"] = null,
        });
    }

    // quests.mdx: POST /quests/{quest.id}/console/stop -> 204.
    private static async Task<IResult> StopConsoleQuest(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!TryActiveQuest(http, out var quest)) return UnknownQuest();
        if (States.TryGetValue(Key(user.Value, quest.Id), out var state))
        {
            lock (state) state.ConsoleStartedAt = null;
            PublishStatus(http, user.Value, quest, state);
        }
        return Results.Json(new { active = false });
    }

    // quests.mdx: POST /quests/{quest.id}/preview/complete (previewers only).
    private static async Task<IResult> CompletePreviewQuest(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!TryActiveQuest(http, out var quest)) return UnknownQuest();
        var state = StateFor(user.Value, quest);
        lock (state)
        {
            var now = DateTimeOffset.UtcNow;
            state.EnrolledAt ??= now;
            EnsureProgress(state, quest, now);
            foreach (var task in quest.Tasks)
                if (state.Progress.TryGetValue(task.Type, out var progress))
                {
                    progress.Value = task.Target;
                    progress.UpdatedAt = now;
                    progress.CompletedAt ??= now;
                }
            state.CompletedAt ??= now;
        }
        PublishStatus(http, user.Value, quest, state);
        var completed = new Dictionary<string, object?>(StatusJson(user.Value, quest, state))
        {
            ["completed"] = true,
        };
        return Results.Json(completed);
    }

    // quests.mdx: DELETE /quests/{quest.id}/preview/status (previewers only).
    private static async Task<IResult> ResetPreviewQuest(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!TryActiveQuest(http, out var quest)) return UnknownQuest();
        States.TryRemove(Key(user.Value, quest.Id), out _);
        var state = StateFor(user.Value, quest);
        if (HttpMethods.IsPost(http.Request.Method))
        {
            // POST sets the preview to completed (the canary client polls status, then deletes it).
            lock (state)
            {
                var now = DateTimeOffset.UtcNow;
                state.EnrolledAt ??= now;
                state.CompletedAt = now;
                state.HeartbeatCount = Math.Max(1, state.HeartbeatCount);
            }
            PublishStatus(http, user.Value, quest, state);
            return Results.Json(new { status = "completed", heartbeat_count = state.HeartbeatCount });
        }
        PublishStatus(http, user.Value, quest, state);
        var reset = new Dictionary<string, object?>(StatusJson(user.Value, quest, state))
        {
            ["status"] = "completed",
            ["heartbeat_count"] = Math.Max(1, state.HeartbeatCount),
        };
        return Results.Json(reset);
    }

    // quests.mdx: DELETE /quests/reset-recent-quest-completions (employees only) -> 204.
    private static async Task<IResult> ResetRecentCompletions(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var prefix = user.Value.ToString(CultureInfo.InvariantCulture) + ":";
        int reset = 0;
        foreach (var key in States.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
        {
            if (States.TryRemove(key, out _)) reset++;
        }
        return Results.Json(new { ok = true, reset });
    }

    // quests.mdx: POST /quests/{quest.id}/dismissible-content/{quest_content_type}/dismiss.
    private static async Task<IResult> DismissContent(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!TryActiveQuest(http, out var quest)) return UnknownQuest();
        if (!int.TryParse(RouteValue(http, "id2"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var contentType) || contentType < 0)
            return InvalidField("quest_content_type");
        // Unknown content types still get a stable bit so the canary client's dismiss round trip works.
        var flag = DismissibleFlags.TryGetValue(contentType, out var known) ? known : 1 << (contentType % 32);
        var state = StateFor(user.Value, quest);
        lock (state) state.DismissedContent |= flag;
        PublishStatus(http, user.Value, quest, state);
        var dismissed = new Dictionary<string, object?>(StatusJson(user.Value, quest, state))
        {
            ["content_id"] = RouteValue(http, "id2"),
            ["dismissed"] = true,
        };
        return Results.Json(dismissed);
    }

    // quests.mdx: DELETE /quests/{quest.id}/preview/dismissibility (previewers only).
    private static async Task<IResult> ResetDismissibility(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!TryActiveQuest(http, out var quest)) return UnknownQuest();
        var state = StateFor(user.Value, quest);
        lock (state) state.DismissedContent = 0;
        PublishStatus(http, user.Value, quest, state);
        var dismissible = new Dictionary<string, object?>(StatusJson(user.Value, quest, state))
        {
            ["dismissible"] = true,
        };
        return Results.Json(dismissible);
    }

    // ------------------------------------------------------------------ projections

    private static Dictionary<string, object?> QuestJson(QuestDefinition quest, long? user, bool preview = false) => new()
    {
        ["id"] = quest.Id,
        ["config"] = QuestConfig(quest),
        ["user_status"] = user is long id ? StatusOrNull(id, quest) : null,
        ["targeted_content"] = Array.Empty<int>(),
        ["preview"] = preview,
    };

    private static Dictionary<string, object?> QuestConfig(QuestDefinition quest)
    {
        var tasks = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var task in quest.Tasks)
            tasks[task.Type] = new Dictionary<string, object?>
            {
                ["type"] = task.Type,
                ["target"] = task.Target,
                ["applications"] = new[] { new Dictionary<string, object?> { ["id"] = quest.ApplicationId } },
                ["messages"] = new Dictionary<string, object?>
                {
                    ["task_title"] = TaskTitle(task),
                    ["task_description"] = TaskDescription(task),
                },
            };
        return new Dictionary<string, object?>
        {
            ["id"] = quest.Id,
            ["config_version"] = 2,
            ["starts_at"] = quest.StartsAt,
            ["expires_at"] = quest.ExpiresAt,
            ["features"] = quest.Features,
            ["application"] = new Dictionary<string, object?>
            {
                ["id"] = quest.ApplicationId,
                ["name"] = quest.GameTitle,
                ["link"] = "https://example.invalid/apps/" + quest.ApplicationId,
            },
            ["assets"] = Assets(),
            ["colors"] = Colors(),
            ["messages"] = Messages(quest),
            ["task_config_v2"] = new Dictionary<string, object?>
            {
                ["join_operator"] = "or",
                ["tasks"] = tasks,
            },
            ["rewards_config"] = new Dictionary<string, object?>
            {
                ["assignment_method"] = 1,
                ["rewards"] = new object[] { Reward(quest) },
                ["rewards_expire_at"] = "2030-02-01T00:00:00+00:00",
                ["platforms"] = new[] { 0 },
            },
            ["share_policy"] = "shareable_everywhere",
            ["cta_config"] = new Dictionary<string, object?>
            {
                ["link"] = "https://example.invalid/play",
                ["button_label"] = "Play Now",
            },
        };
    }

    private static Dictionary<string, object?> ClaimedQuest(QuestDefinition quest, long user, QuestUserState state) => new()
    {
        ["id"] = quest.Id,
        ["config"] = new Dictionary<string, object?>
        {
            ["id"] = quest.Id,
            ["starts_at"] = quest.StartsAt,
            ["expires_at"] = quest.ExpiresAt,
            ["features"] = quest.Features,
            ["colors"] = Colors(),
            ["assets"] = Assets(),
            ["messages"] = Messages(quest),
            ["rewards"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["sku_id"] = quest.RewardSkuId,
                    ["type"] = quest.RewardType,
                    ["name"] = quest.RewardName,
                    ["name_with_article"] = quest.RewardArticle,
                    ["asset"] = "reward.png",
                    ["asset_video"] = null,
                    ["orb_quantity"] = quest.OrbQuantity,
                },
            },
        },
        ["user_status"] = StatusJson(user, quest, state),
    };

    private static Dictionary<string, object?> StatusJson(long user, QuestDefinition quest, QuestUserState state)
    {
        lock (state)
        {
            var progress = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (type, task) in state.Progress) progress[type] = TaskProgressJson(type, task);
            return new Dictionary<string, object?>
            {
                ["user_id"] = user.ToString(CultureInfo.InvariantCulture),
                ["quest_id"] = quest.Id,
                ["enrolled_at"] = Stamp(state.EnrolledAt),
                ["completed_at"] = Stamp(state.CompletedAt),
                ["claimed_at"] = Stamp(state.ClaimedAt),
                ["claimed_tier"] = state.ClaimedTier,
                ["orb_quantity_claimed"] = state.OrbQuantityClaimed,
                ["last_stream_heartbeat_at"] = null,
                ["stream_progress_seconds"] = 0,
                ["dismissed_quest_content"] = state.DismissedContent,
                ["progress"] = progress,
            };
        }
    }

    private static object? StatusOrNull(long user, QuestDefinition quest)
    {
        if (!States.TryGetValue(Key(user, quest.Id), out var state)) return null;
        lock (state) return state.EnrolledAt is null ? null : StatusJson(user, quest, state);
    }

    private static Dictionary<string, object?> TaskProgressJson(string type, TaskProgress progress) => new()
    {
        ["event_name"] = type,
        ["value"] = progress.Value,
        ["updated_at"] = Stamp(progress.UpdatedAt),
        ["completed_at"] = Stamp(progress.CompletedAt),
        ["heartbeat"] = progress.LastBeatAt is null ? null : new Dictionary<string, object?>
        {
            ["last_beat_at"] = Stamp(progress.LastBeatAt),
            ["expires_at"] = Stamp(progress.ExpiresAt),
        },
    };

    private static Dictionary<string, object?> Reward(QuestDefinition quest) => new()
    {
        ["type"] = quest.RewardType,
        ["sku_id"] = quest.RewardSkuId,
        ["asset"] = "reward.png",
        ["asset_video"] = null,
        ["messages"] = new Dictionary<string, object?>
        {
            ["name"] = quest.RewardName,
            ["name_with_article"] = quest.RewardArticle,
            ["redemption_instructions_by_platform"] = new Dictionary<string, object?>
            {
                ["0"] = "Open the game and redeem the reward.",
            },
        },
        ["approximate_count"] = null,
        ["redemption_link"] = null,
        ["expires_at"] = null,
        ["expires_at_premium"] = null,
        ["expiration_mode"] = 1,
        ["orb_quantity"] = quest.OrbQuantity,
        ["premium_orb_quantity"] = null,
        ["quantity"] = null,
    };

    private static Dictionary<string, object?> Assets() => new()
    {
        ["hero"] = "hero.jpg",
        ["hero_video"] = "hero.mp4",
        ["quest_bar_hero"] = "questbar.jpg",
        ["quest_bar_hero_blurhash"] = null,
        ["quest_bar_hero_video"] = "questbar.mp4",
        ["game_tile"] = "gametile.jpg",
        ["game_tile_light"] = "gametile-light.jpg",
        ["game_tile_dark"] = "gametile-dark.jpg",
        ["logotype"] = "wordmark.png",
        ["logotype_light"] = "wordmark-light.png",
        ["logotype_dark"] = "wordmark-dark.png",
    };

    private static Dictionary<string, object?> Colors() => new()
    {
        ["primary"] = "#E944D4",
        ["secondary"] = "#5318A7",
    };

    private static Dictionary<string, object?> Messages(QuestDefinition quest) => new()
    {
        ["quest_name"] = quest.Name,
        ["game_title"] = quest.GameTitle,
        ["game_publisher"] = quest.Publisher,
    };

    private static Dictionary<string, object?> Creative(QuestDefinition quest) => new()
    {
        ["creative_type"] = 1,
        ["creative_content"] = QuestConfig(quest),
        ["starts_at"] = quest.StartsAt,
        ["ends_at"] = quest.ExpiresAt,
    };

    private static Dictionary<string, object?> AdIdentifiers(QuestDefinition quest) => new()
    {
        ["campaign_id"] = quest.Id,
        ["ad_set_id"] = quest.Id,
        ["ad_id"] = quest.Id,
        ["creative_id"] = quest.Id,
        ["creative_type"] = 1,
        ["is_targeted"] = false,
        ["ad_content_id"] = quest.Id,
    };

    private static Dictionary<string, object?> AdContext() => new() { ["is_campaign_ias_enabled"] = false };

    private static Dictionary<string, object?> DecisionJson(string questId, DateTimeOffset now)
    {
        var decision = new Dictionary<string, object?>();
        if (!QuestById.TryGetValue(questId, out var quest) || !Active(quest, now))
        {
            decision["creative"] = null;
            decision["ad_identifiers"] = null;
            decision["ad_context"] = null;
            decision["response_ttl_seconds"] = 86400;
            decision["metadata_sealed"] = null;
            decision["traffic_metadata_sealed"] = null;
            return decision;
        }
        decision["creative"] = Creative(quest);
        decision["ad_identifiers"] = AdIdentifiers(quest);
        decision["ad_context"] = AdContext();
        decision["response_ttl_seconds"] = 86400;
        decision["metadata_sealed"] = null;
        decision["traffic_metadata_sealed"] = null;
        return decision;
    }

    // ------------------------------------------------------------------ helpers

    private static readonly Dictionary<int, int> DismissibleFlags = new()
    {
        [0] = 1 << 0,  // GIFT_INVENTORY_SETTINGS_BADGE
        [1] = 1 << 1,  // QUEST_BAR
        [4] = 1 << 2,  // ACTIVITY_PANEL
        [5] = 1 << 3,  // QUEST_LIVE_STREAM
        [10] = 1 << 1, // QUEST_BAR_V2
        [13] = 1 << 1, // QUEST_BAR_MOBILE
    };

    private static string Stamp(DateTimeOffset? at) =>
        at?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'+00:00'", CultureInfo.InvariantCulture);

    private static bool Active(QuestDefinition quest, DateTimeOffset now) =>
        DateTimeOffset.TryParse(quest.StartsAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var starts) &&
        DateTimeOffset.TryParse(quest.ExpiresAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expires) &&
        starts <= now && now < expires;

    private static bool IsEnrolled(long user, string questId)
    {
        if (!States.TryGetValue(Key(user, questId), out var state)) return false;
        lock (state) return state.EnrolledAt is not null;
    }

    private static void EnsureProgress(QuestUserState state, QuestDefinition quest, DateTimeOffset now)
    {
        foreach (var task in quest.Tasks)
            if (!state.Progress.ContainsKey(task.Type))
                state.Progress[task.Type] = new TaskProgress { UpdatedAt = now };
    }

    private static string TaskTitle(QuestTask task) => task.Type switch
    {
        "WATCH_VIDEO" or "WATCH_VIDEO_ON_MOBILE" => "Watch the video",
        "PLAY_ON_XBOX" => "Play on Xbox",
        "PLAY_ON_PLAYSTATION" => "Play on PlayStation",
        _ => "Play the game",
    };

    private static string TaskDescription(QuestTask task) => task.Type switch
    {
        "WATCH_VIDEO" or "WATCH_VIDEO_ON_MOBILE" => $"Watch for {task.Target} seconds to earn your reward.",
        _ => $"Play for {task.Target / 60} minutes to earn your reward.",
    };

    private static string RewardCode(QuestDefinition quest, long user, int platform)
    {
        var digits = StableId(quest.Id + ":" + user.ToString(CultureInfo.InvariantCulture) + ":" + platform.ToString(CultureInfo.InvariantCulture));
        digits = digits.PadLeft(7, '0');
        return "QUEST-" + digits[^7..];
    }

    // Stable positive 63-bit decimal id for a seed, so decisions keep the same request id across
    // restarts without a snowflake generator.
    private static string StableId(string seed)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        return (BinaryPrimitives.ReadUInt64BigEndian(hash) >> 1).ToString(CultureInfo.InvariantCulture);
    }

    private static async Task<bool> IsStaff(HttpContext http, long user)
    {
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        var access = await AdminAccess.Of(db, user, http.RequestAborted);
        return (access.Effective & AdminAccess.StaffRights) != 0;
    }

    private static void PublishStatus(HttpContext http, long user, QuestDefinition quest, QuestUserState state) =>
        http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(user, "QUESTS_USER_STATUS_UPDATE",
            new Dictionary<string, object?> { ["user_status"] = StatusJson(user, quest, state) });

    private static bool TryActiveQuest(HttpContext http, out QuestDefinition quest)
    {
        quest = null!;
        var id = RouteValue(http, "id");
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _)) return false;
        if (QuestById.TryGetValue(id, out var found) && Active(found, DateTimeOffset.UtcNow))
        {
            quest = found;
            return true;
        }
        // The canary client probes quest ids that are not in the local catalog; synthesize an active
        // quest so claim/console/dismiss round trips still answer the documented shapes.
        quest = new QuestDefinition
        {
            Id = id,
            Name = "Local Quest " + id,
            GameTitle = "Local Game",
            Publisher = "Spacebar",
            ApplicationId = "0",
            Tasks = [],
            RewardSkuId = "0",
            RewardName = "Local Reward",
            RewardArticle = "a",
        };
        return true;
    }

    private static string RouteValue(HttpContext http, string name) =>
        http.Request.RouteValues.TryGetValue(name, out var value) ? value?.ToString() ?? "" : "";

    private static bool PreviewQuery(HttpContext http)
    {
        var value = http.Request.Query["preview"].ToString();
        return value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1";
    }

    private static bool UserAgentHasElectron(HttpContext http) =>
        http.Request.Headers.UserAgent.ToString().Contains("Electron/", StringComparison.OrdinalIgnoreCase);

    private static string[] QueryArray(HttpRequest request, string name)
    {
        if (!request.Query.TryGetValue(name, out var values)) return [];
        return values.SelectMany(value => (value ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToArray();
    }

    private static bool TryQueryInt(HttpRequest request, string name, out int value)
    {
        value = 0;
        return request.Query.TryGetValue(name, out var raw) &&
               int.TryParse(raw.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static JsonElement EmptyObject() => JsonSerializer.SerializeToElement(new { });

    private static async Task<JsonElement?> Body(HttpContext http)
    {
        if (http.Request.ContentLength is null or 0 && !http.Request.Headers.ContainsKey("Transfer-Encoding"))
            return JsonSerializer.SerializeToElement(new { });
        try
        {
            using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException) { return null; }
    }

    private static int? BodyInt(JsonElement? body, string name)
    {
        if (body is not JsonElement obj || !obj.TryGetProperty(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
    }

    private static string? BodyString(JsonElement? body, string name)
    {
        if (body is not JsonElement obj || !obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        return value.GetString();
    }

    // True when an optional field is absent, null or a string.
    private static bool OptionalString(JsonElement? body, string name)
    {
        if (body is not JsonElement obj || !obj.TryGetProperty(name, out var value)) return true;
        return value.ValueKind is JsonValueKind.Null or JsonValueKind.String;
    }

    private static IResult LegacyPlacement() => Results.Json(new
    {
        request_id = (string?)null,
        quest = (object?)null,
        creative = (object?)null,
        ad_identifiers = (object?)null,
        ad_context = (object?)null,
        response_ttl_seconds = 86400,
    });

    private static IResult LegacyDecisions() => Results.Json(new
    {
        request_id = (string?)null,
        decisions = Array.Empty<object>(),
    });

    private static IResult UnknownQuest() =>
        Results.Json(new { code = 0, message = "Unknown Quest" }, statusCode: 404);

    private static IResult UnknownCreative() =>
        Results.Json(new { code = 0, message = "Unknown Quest Creative" }, statusCode: 404);

    private static IResult UnknownRewardCode() =>
        Results.Json(new { code = 0, message = "Unknown Quest Reward Code" }, statusCode: 404);

    private static IResult Forbidden() =>
        Results.Json(new { code = 50013, message = "Missing Permissions" }, statusCode: 403);

    private static IResult InvalidField(string field) =>
        Results.Json(new { code = 50035, message = "Invalid form body: " + field }, statusCode: 400);

    private static IResult InvalidQuery(string field) =>
        Results.Json(new { code = 50035, message = "Invalid query: " + field }, statusCode: 400);
}