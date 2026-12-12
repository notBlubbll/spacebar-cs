// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577:
//   src/api/routes/guilds/#guild_id/requests/{@me,#request_id,index,id/#request_id,users/#user_id}.ts
//   src/api/routes/join-requests/#request_id/index.ts
//   src/api/util/utility/joinRequests.ts
// "Apply to join" / Membership Screening with manual approval: guilds whose features
// include MEMBER_VERIFICATION_GATE_ENABLED + MEMBER_VERIFICATION_MANUAL_APPROVAL route
// invite-joins through a verification form + moderator approval instead of admitting the
// member outright (gated from Community/Invites.cs JoinInvite; see IsApplyGuild/StartJoinRequest).
//
// Simplifications vs. upstream, documented in .opencode-findings/join-requests-implementation.md:
// form_fields/form_responses are validated by ValidateFormResponses (joinRequests.ts) before a
// SUBMITTED request is stored, and member-verification PATCH bodies are bound to
// GuildMemberVerificationModifySchema in ContractRoutes; the self/moderator GUILD_JOIN_REQUEST_*
// events follow upstream's four-way self/moderator x create/update split; the approved-user GUILD_CREATE
// uses the same flat guild projection as GuildEndpoints.LoadGuild without the related
// roles/emojis/channels/members (those follow on the user's next normal guild fetch/gateway resync).
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    // discord-oss src/api/util/utility/joinRequests.ts: APPLICATION_BYPASS_INVITE_FLAG lets a
    // specific invite skip the apply gate even on a MEMBER_VERIFICATION guild.
    internal const long ApplicationBypassInviteFlag = 1L << 3;

    // pages/resources/invite.mdx Invite Flags (discord-userdoccers#541): the invite has a Target
    // Users job (Community/InviteTargetUsers.cs exposes its job-status object).
    internal const long HasTargetUsersJobStatusInviteFlag = 1L << 4;

    internal static bool IsApplyGuild(IEnumerable<string?> features) =>
        features.Contains("MEMBER_VERIFICATION_GATE_ENABLED") && features.Contains("MEMBER_VERIFICATION_MANUAL_APPROVAL");

    private static bool IsApplyGuild(string? featuresJson)
    {
        if (string.IsNullOrEmpty(featuresJson)) return false;
        var features = JsonSerializer.Deserialize<string[]>(featuresJson) ?? [];
        return IsApplyGuild(features);
    }

    public static void MapJoinRequests(this WebApplication app)
    {
        const string me = GuildPath + "/requests/@me";
        const string requests = GuildPath + "/requests";
        Map(app, "GET", me, GetOwnRequest);
        Map(app, "GET", me + "/cooldown", _ => Task.FromResult(Results.Json(new { cooldown = 0 })));
        Map(app, "PUT", me, SubmitOwnRequest);
        Map(app, "POST", me, ResetOrWithdrawOwnRequest);
        Map(app, "POST", me + "/ack", r => AckByGuildUser(r, r.Guild, r.User));
        Map(app, "DELETE", me, WithdrawOwnRequest);
        Map(app, "GET", requests, ListRequests);
        Map(app, "PATCH", requests, BulkActionRequests);
        Map(app, "PATCH", requests + "/{requestId:long}", ActionRequestByIdOrUser);
        Map(app, "POST", requests + "/{requestId:long}/ack", AckRequestRoute);
        Map(app, "PATCH", requests + "/id/{requestId:long}", ActionRequestById);
        Map(app, "GET", requests + "/users/{userId}", RequestsForUser);
        Map(app, "GET", "/api/join-requests/{requestId:long}", GetGlobalRequest);
        Map(app, "POST", "/api/join-requests/{requestId:long}/interview", OpenInterview);
    }

    private static GuildError UnknownJoinRequest() => new(404, 10075, "Unknown Guild Join Request");

    private const string JoinRequestFields = """
        SELECT id,guild_id,user_id,application_status,form_responses,created_at,actioned_at,actioned_by_id,rejection_reason,last_seen,interview_channel_id
        FROM dbo.join_requests
        """;

    // EF twin of JoinRequestFields. Cell conversions match GuildStore.Rows (snowflake columns to
    // strings, timestamps stamped UTC, form_responses left as text because it is not a JsonField).
    private static GuildRow JoinRequestRow(Data.Entities.JoinRequest j) => EfGuildReads.Row(
        ("id", (object?)j.Id), ("guild_id", (object?)j.GuildId), ("user_id", (object?)j.UserId),
        ("application_status", (object?)j.ApplicationStatus), ("form_responses", (object?)j.FormResponses),
        ("created_at", (object?)j.CreatedAt), ("actioned_at", (object?)j.ActionedAt),
        ("actioned_by_id", (object?)j.ActionedById), ("rejection_reason", (object?)j.RejectionReason),
        ("last_seen", (object?)j.LastSeen), ("interview_channel_id", (object?)j.InterviewChannelId));

    private static async Task<GuildRow?> FindRequestByGuildUser(GuildRequest r, long guild, long user)
    {
        await using var ctx = GuildEfWrites.Bound(r);
        var row = await ctx.JoinRequests.AsNoTracking()
            .FirstOrDefaultAsync(j => j.GuildId == guild && j.UserId == user, r.Http.RequestAborted);
        return row == null ? null : JoinRequestRow(row);
    }

    private static async Task<GuildRow?> FindRequestByGuildId(GuildRequest r, long guild, long id)
    {
        await using var ctx = GuildEfWrites.Bound(r);
        var row = await ctx.JoinRequests.AsNoTracking()
            .FirstOrDefaultAsync(j => j.GuildId == guild && j.Id == id, r.Http.RequestAborted);
        return row == null ? null : JoinRequestRow(row);
    }

    private static async Task<GuildRow?> FindRequestById(GuildRequest r, long id)
    {
        await using var ctx = GuildEfWrites.Bound(r);
        var row = await ctx.JoinRequests.AsNoTracking().FirstOrDefaultAsync(j => j.Id == id, r.Http.RequestAborted);
        return row == null ? null : JoinRequestRow(row);
    }

    private static async Task<long> InsertStartedRequest(GuildRequest r, long guild, long user)
    {
        long id = r.Next();
        await r.Db.Write("""
            INSERT dbo.join_requests (id,guild_id,user_id,application_status,form_responses,created_at)
            VALUES (@id,@g,@u,'STARTED',N'[]',SYSUTCDATETIME())
            """, ("id", id), ("g", guild), ("u", user));
        return id;
    }

    // created_at/actioned_at/last_seen use the app clock (DateTime.UtcNow) in place of SYSUTCDATETIME().
    // unverified: not the SQL Server clock; local contracts compare shape, not tick equality.
    private static async Task ResetRequestToStarted(GuildRequest r, long id)
    {
        var now = DateTime.UtcNow;
        await using var ctx = GuildEfWrites.Bound(r);
        await ctx.JoinRequests.Where(j => j.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.ApplicationStatus, "STARTED")
            .SetProperty(j => j.FormResponses, "[]")
            .SetProperty(j => j.CreatedAt, now)
            .SetProperty(j => j.ActionedAt, (DateTime?)null)
            .SetProperty(j => j.ActionedById, (long?)null)
            .SetProperty(j => j.RejectionReason, (string?)null)
            .SetProperty(j => j.LastSeen, (DateTime?)null), r.Http.RequestAborted);
    }

    private static async Task SetRequestSubmitted(GuildRequest r, long id, string formResponsesJson)
    {
        await using var ctx = GuildEfWrites.Bound(r);
        await ctx.JoinRequests.Where(j => j.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.ApplicationStatus, "SUBMITTED")
            .SetProperty(j => j.FormResponses, formResponsesJson), r.Http.RequestAborted);
    }

    private static async Task SetRequestActioned(GuildRequest r, long id, string status, long moderator, string? reason)
    {
        var now = DateTime.UtcNow;
        await using var ctx = GuildEfWrites.Bound(r);
        await ctx.JoinRequests.Where(j => j.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.ApplicationStatus, status)
            .SetProperty(j => j.ActionedAt, (DateTime?)now)
            .SetProperty(j => j.ActionedById, (long?)moderator)
            .SetProperty(j => j.RejectionReason, reason)
            .SetProperty(j => j.LastSeen, (DateTime?)null), r.Http.RequestAborted);
    }

    private static async Task SetRequestLastSeen(GuildRequest r, long id)
    {
        var now = DateTime.UtcNow;
        await using var ctx = GuildEfWrites.Bound(r);
        await ctx.JoinRequests.Where(j => j.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.LastSeen, (DateTime?)now), r.Http.RequestAborted);
    }

    private static async Task DeleteJoinRequestRow(GuildRequest r, long id)
    {
        await using var ctx = GuildEfWrites.Bound(r);
        await ctx.JoinRequests.Where(j => j.Id == id).ExecuteDeleteAsync(r.Http.RequestAborted);
    }

    // Upstream's actioned_at in toJSON() is not the row's real id: it is a freshly-derived
    // snowflake-shaped number built from the actioned_at timestamp (no discriminator bits).
    private const long DiscordEpoch = 1420070400000L;

    private static async Task<Dictionary<string, object?>> JoinRequestJson(GuildRequest r, GuildRow request, bool moderatorScope)
    {
        long userId = request.Id("user_id");
        var user = await PublicUser(r, userId);
        JsonElement? actionedByUser = request["actioned_by_id"] is string actionedBy ? await PublicUser(r, long.Parse(actionedBy, CultureInfo.InvariantCulture)) : null;
        string? actionedSnowflake = request["actioned_at"] is DateTime actionedAt
            ? ((new DateTimeOffset(DateTime.SpecifyKind(actionedAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds() - DiscordEpoch) << 22).ToString(CultureInfo.InvariantCulture)
            : null;
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = Snow(request.Id()),
            ["join_request_id"] = Snow(request.Id()),
            ["created_at"] = request["created_at"],
            ["application_status"] = request["application_status"],
            ["guild_id"] = Snow(request.Id("guild_id")),
            ["user_id"] = Snow(userId),
            ["last_seen"] = request["last_seen"],
            ["rejection_reason"] = request["rejection_reason"],
            ["interview_channel_id"] = request["interview_channel_id"] is string ic ? ic : null,
            ["actioned_at"] = actionedSnowflake,
            ["form_responses"] = JsonSerializer.Deserialize<JsonElement>((string?)request["form_responses"] ?? "[]"),
            ["user"] = user,
        };
        if (moderatorScope)
        {
            payload["reviewed_at"] = request["actioned_at"];
            payload["actioned_by_user"] = actionedByUser;
        }
        return payload;
    }

    private static async Task<List<long>> ModeratorAudience(GuildRequest r, long gid)
    {
        var members = await r.Audience(gid);
        var moderators = new List<long>(members.Count);
        foreach (long id in members)
            if (((await ChannelAccess.GuildAsync(r.Db, id, gid))?.Bits & GuildPerm.Kick) != 0) moderators.Add(id);
        return moderators;
    }

    // Mirrors joinRequests.ts emitJoinRequest(event, request, moderatorEvent = event): the
    // applicant always gets the self-scoped payload under `selfEvent`; moderators get the
    // moderator-scoped payload under `moderatorEvent` once the request has left STARTED (a draft
    // nobody else can see yet). The two names can differ: submitting a STARTED request is the
    // applicant's UPDATE but the moderators' first CREATE, which is upstream's four-way split.
    private static async Task EmitJoinRequest(GuildRequest r, long gid, GuildRow request, string selfEvent, string? moderatorEvent = null)
    {
        long userId = request.Id("user_id");
        string status = (string?)request["application_status"] ?? "STARTED";
        // joinRequests.ts emitJoinRequest payloads are the envelope {guild_id,status,request},
        // not the bare request row: the self and moderator views differ only inside `request`.
        r.Emit([userId], selfEvent, new { guild_id = Snow(gid), status, request = await JoinRequestJson(r, request, moderatorScope: false) });
        if (status != "STARTED")
            r.Emit(await ModeratorAudience(r, gid), moderatorEvent ?? selfEvent,
                new { guild_id = Snow(gid), status, request = await JoinRequestJson(r, request, moderatorScope: true) });
    }

    private sealed record FormFieldError(string Code, string Message);

    // discord-oss src/api/util/utility/joinRequests.ts:95-126 validateFormResponses. Each configured
    // field is answered by the submitted entry with the same field_type+label, else by its index.
    // TERMS accepts only boolean true; MULTIPLE_CHOICE only an in-range integer index into
    // choices (falling back to values); everything else must be a string, trimmed, at most 1000
    // code units for PARAGRAPH and 150 otherwise. Required fields with no usable answer fail with
    // BASE_TYPE_REQUIRED, over-long text with BASE_TYPE_MAX_LENGTH, both keyed
    // "form_fields.<configured index>.response".
    private static (JsonArray Responses, Dictionary<string, FormFieldError> Errors) ValidateFormResponses(
        JsonElement fields, JsonElement submitted)
    {
        var responses = new JsonArray();
        var errors = new Dictionary<string, FormFieldError>(StringComparer.Ordinal);
        if (fields.ValueKind != JsonValueKind.Array) return (responses, errors);
        var answers = submitted.ValueKind == JsonValueKind.Array
            ? submitted.EnumerateArray().ToArray() : Array.Empty<JsonElement>();
        int index = 0;
        foreach (var field in fields.EnumerateArray())
        {
            string fieldType = FieldString(field, "field_type");
            string label = FieldString(field, "label");
            JsonElement? answer = null;
            foreach (var candidate in answers)
                if (candidate.ValueKind == JsonValueKind.Object &&
                    FieldString(candidate, "field_type") == fieldType && FieldString(candidate, "label") == label)
                {
                    answer = candidate;
                    break;
                }
            if (answer == null && index < answers.Length) answer = answers[index];
            JsonElement raw = default;
            bool hasRaw = answer is { } chosen && chosen.ValueKind == JsonValueKind.Object &&
                chosen.TryGetProperty("response", out raw);
            JsonNode? response;
            if (!hasRaw || raw.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ||
                raw.ValueKind == JsonValueKind.String && raw.GetString() == "")
                response = null;
            else if (fieldType == "TERMS")
                response = raw.ValueKind == JsonValueKind.True ? JsonValue.Create(true) : null;
            else if (fieldType == "MULTIPLE_CHOICE")
            {
                int count = 0;
                if (field.TryGetProperty("choices", out var choices) && choices.ValueKind != JsonValueKind.Null)
                    count = choices.ValueKind == JsonValueKind.Array ? choices.GetArrayLength() : 0;
                else if (field.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Array)
                    count = values.GetArrayLength();
                response = raw.ValueKind == JsonValueKind.Number && raw.TryGetDouble(out var number) &&
                    double.IsInteger(number) && number >= 0 && number < count ? JsonValue.Create((int)number) : null;
            }
            else if (raw.ValueKind != JsonValueKind.String)
                response = null;
            else
            {
                string text = raw.GetString()!;
                int max = fieldType == "PARAGRAPH" ? 1000 : 150;
                if (text.Length > max)
                    errors.TryAdd($"form_fields.{index}.response",
                        new("BASE_TYPE_MAX_LENGTH", $"Must be {max} or fewer in length."));
                string trimmed = text.Trim();
                response = trimmed.Length > 0 ? JsonValue.Create(trimmed) : null;
            }
            if (field.ValueKind == JsonValueKind.Object && field.TryGetProperty("required", out var required) &&
                required.ValueKind == JsonValueKind.True && response == null)
                errors.TryAdd($"form_fields.{index}.response", new("BASE_TYPE_REQUIRED", "This field is required"));
            var result = field.ValueKind == JsonValueKind.Object ? JsonNode.Parse(field.GetRawText())!.AsObject() : new JsonObject();
            result["response"] = response;
            responses.Add(result);
            index++;
        }
        return (responses, errors);
    }

    private static string FieldString(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.String ? property.GetString()! : "";

    // FieldError (src/util/util/FieldError.ts) as serialized by the API ErrorHandler.
    private static IResult FormFieldErrors(GuildRequest r, Dictionary<string, FormFieldError> errors) =>
        Results.Json(new
        {
            code = 50035,
            message = "Invalid Form Body",
            errors = errors.ToDictionary(e => e.Key,
                e => new { _errors = new[] { new { code = e.Value.Code, message = e.Value.Message } } }),
            request = SpacebarHttp.RequestLine(r.Http.Request)
        }, statusCode: 400);

    private static string? Truncate(string? value, int max) => string.IsNullOrEmpty(value) ? null : value.Length > max ? value[..max] : value;

    private static async Task<IResult> GetOwnRequest(GuildRequest r)
    {
        var request = await FindRequestByGuildUser(r, r.Guild, r.User) ?? throw UnknownJoinRequest();
        return Results.Json(await JoinRequestJson(r, request, moderatorScope: false));
    }

    private static async Task<IResult> SubmitOwnRequest(GuildRequest r)
    {
        long gid = r.Guild;
        var body = await r.Body();
        Only(body, "form_fields");
        string formJson = body.TryGetProperty("form_fields", out var fields) && fields.ValueKind == JsonValueKind.Array ? fields.GetRawText() : "[]";
        string? features;
        bool banned;
        await using (var ctx = GuildEfWrites.Bound(r))
        {
            features = await ctx.Guilds.AsNoTracking().Where(g => g.Id == gid).Select(g => (string?)g.Features).FirstOrDefaultAsync(r.Http.RequestAborted);
            banned = await ctx.Bans.AsNoTracking().AnyAsync(b => b.GuildId == gid && b.UserId == r.User, r.Http.RequestAborted);
        }
        if (features == null) throw GuildError.Guild();
        if (banned) throw new GuildError(403, 40007, "The user is banned from this guild");

        if (!IsApplyGuild(features))
        {
            // Not an apply-gated guild: PUT just clears the member-verification "pending" flag
            // (discord-oss's member-verification.ts fallback path), matching @me.ts's non-apply branch.
            await r.Db.Update("members", new Dictionary<string, object?> { ["pending"] = false }, "id=@u AND guild_id=@g", ("u", r.User), ("g", gid));
            var updated = await MemberRow(r, gid, r.User);
            r.Emit(await r.Audience(gid), "GUILD_MEMBER_UPDATE", updated);
            // discord-oss requests/@me.ts: an omitted form_fields falls back to the stored
            // member-verification form fields (form_responses: body.form_fields ?? ... ?? []).
            string fallbackFormResponses = formJson;
            if (!body.TryGetProperty("form_fields", out _))
                fallbackFormResponses = (await r.Db.Scalar("SELECT JSON_QUERY(member_verification,'$.form_fields') FROM dbo.guilds WHERE id=@g", ("g", gid))) as string ?? "[]";
            long syntheticId = r.Next();
            return Results.Json(new
            {
                id = Snow(syntheticId),
                join_request_id = Snow(syntheticId),
                created_at = DateTime.UtcNow,
                application_status = "APPROVED",
                guild_id = Snow(gid),
                user_id = Snow(r.User),
                form_responses = JsonSerializer.Deserialize<JsonElement>(fallbackFormResponses),
                last_seen = (DateTime?)null,
                actioned_at = Snow(syntheticId),
                actioned_by_user = (object?)null,
                rejection_reason = (string?)null,
                interview_channel_id = (string?)null,
                user = updated["user"],
            });
        }

        // discord-oss joinRequests.ts submitJoinRequest validates the answers against the stored
        // member-verification form before any request-state check, and persists the normalized
        // [{...field, response}] list. The route itself has no requestBody schema upstream
        // (requests/@me.ts uses route({})), so this lives in the handler.
        string memberVerification = (await r.Db.Scalar("SELECT member_verification FROM dbo.guilds WHERE id=@g", ("g", gid))) as string ?? "{}";
        JsonElement configuredFields = default;
        using (var document = JsonDocument.Parse(memberVerification))
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("form_fields", out var configured) && configured.ValueKind == JsonValueKind.Array)
                configuredFields = configured.Clone();
        var (formResponses, formErrors) = ValidateFormResponses(configuredFields,
            body.TryGetProperty("form_fields", out var submittedFields) ? submittedFields : default);
        if (formErrors.Count > 0) return FormFieldErrors(r, formErrors);
        formJson = formResponses.ToJsonString();

        var existing = await FindRequestByGuildUser(r, gid, r.User);
        bool isMember;
        await using (var ctx = GuildEfWrites.Bound(r))
            isMember = await ctx.Members.AsNoTracking().AnyAsync(m => m.Id == r.User && m.GuildId == gid, r.Http.RequestAborted);
        if (existing == null && !isMember) throw UnknownJoinRequest();
        if (existing != null && (string?)existing["application_status"] == "APPROVED" && isMember)
            return Results.Json(await JoinRequestJson(r, existing, moderatorScope: false));
        if (existing != null && (string?)existing["application_status"] == "REJECTED")
            throw new GuildError(403, 150023, "Your application was rejected, reset it before applying again");

        bool wasSubmitted = existing != null && (string?)existing["application_status"] == "SUBMITTED";
        long requestId = existing?.Id() ?? await InsertStartedRequest(r, gid, r.User);
        await SetRequestSubmitted(r, requestId, formJson);
        var saved = await FindRequestById(r, requestId) ?? throw UnknownJoinRequest();
        await EmitJoinRequest(r, gid, saved,
            existing == null ? "GUILD_JOIN_REQUEST_CREATE" : "GUILD_JOIN_REQUEST_UPDATE",
            wasSubmitted ? "GUILD_JOIN_REQUEST_UPDATE" : "GUILD_JOIN_REQUEST_CREATE");
        return Results.Json(await JoinRequestJson(r, saved, moderatorScope: false));
    }

    private static async Task<IResult> ResetOrWithdrawOwnRequest(GuildRequest r)
    {
        long gid = r.Guild;
        var existing = await FindRequestByGuildUser(r, gid, r.User) ?? throw UnknownJoinRequest();
        string? features;
        await using (var ctx = GuildEfWrites.Bound(r))
            features = await ctx.Guilds.AsNoTracking().Where(g => g.Id == gid).Select(g => (string?)g.Features).FirstOrDefaultAsync(r.Http.RequestAborted);
        if (features == null) throw GuildError.Guild();
        if (!IsApplyGuild(features))
        {
            await DeleteJoinRequestRow(r, existing.Id());
            r.Emit([r.User], "GUILD_JOIN_REQUEST_DELETE", new { guild_id = Snow(gid), id = Snow(existing.Id()), user_id = Snow(r.User) });
            return Results.NoContent();
        }
        await ResetRequestToStarted(r, existing.Id());
        var saved = await FindRequestById(r, existing.Id()) ?? throw UnknownJoinRequest();
        await EmitJoinRequest(r, gid, saved, "GUILD_JOIN_REQUEST_CREATE");
        return Results.Json(await JoinRequestJson(r, saved, moderatorScope: false));
    }

    private static async Task<IResult> WithdrawOwnRequest(GuildRequest r)
    {
        long gid = r.Guild;
        var existing = await FindRequestByGuildUser(r, gid, r.User);
        if (existing != null)
        {
            await DeleteJoinRequestRow(r, existing.Id());
            var data = new { guild_id = Snow(gid), id = Snow(existing.Id()), user_id = Snow(r.User) };
            r.Emit([r.User], "GUILD_JOIN_REQUEST_DELETE", data);
            if ((string?)existing["application_status"] != "STARTED") r.Emit(await ModeratorAudience(r, gid), "GUILD_JOIN_REQUEST_DELETE", data);
        }
        return Results.NoContent();
    }

    private static async Task<IResult> AckByGuildUser(GuildRequest r, long gid, long user)
    {
        var existing = await FindRequestByGuildUser(r, gid, user) ?? throw UnknownJoinRequest();
        if ((string?)existing["application_status"] == "APPROVED" && existing["last_seen"] == null)
        {
            await SetRequestLastSeen(r, existing.Id());
            var saved = await FindRequestById(r, existing.Id()) ?? existing;
            // joinRequests.ts ackJoinRequest uses the same {guild_id,status,request} envelope.
            r.Emit([user], "GUILD_JOIN_REQUEST_UPDATE", new
            {
                guild_id = Snow(gid), status = (string?)saved["application_status"] ?? "APPROVED",
                request = await JoinRequestJson(r, saved, moderatorScope: false)
            });
        }
        return Results.NoContent();
    }

    private static async Task<IResult> AckRequestRoute(GuildRequest r)
    {
        long gid = r.Guild;
        string requestParam = r.Route("requestId");
        if (requestParam != r.User.ToString(CultureInfo.InvariantCulture))
        {
            var found = await FindRequestByGuildId(r, gid, Id(requestParam, "request_id")) ?? throw UnknownJoinRequest();
            if (found.Id("user_id") != r.User) throw GuildError.Denied();
        }
        return await AckByGuildUser(r, gid, r.User);
    }

    // discord-oss requests/index.ts: Number.parseInt(String(limit ?? "100"), 10) || 100, clamped 1..100.
    // Reimplement JS parseInt's leading-whitespace/sign/digit-prefix behavior (not int.TryParse's
    // whole-string rule) so "5abc" is 5, "abc"/"0" fall back to 100, and "-3" clamps to 1.
    private static int JoinRequestLimit(string? raw)
    {
        string text = (raw ?? "100").TrimStart();
        int index = 0, sign = 1;
        if (index < text.Length && text[index] is '+' or '-') { if (text[index] == '-') sign = -1; index++; }
        int start = index;
        while (index < text.Length && char.IsAsciiDigit(text[index])) index++;
        if (index == start) return 100;
        long value = long.TryParse(text[start..index], NumberStyles.None, CultureInfo.InvariantCulture, out long parsed) ? parsed * sign : (sign < 0 ? long.MinValue : long.MaxValue);
        return value == 0 ? 100 : (int)Math.Clamp(value, 1, 100);
    }

    private static bool IsSnowflake(string? value) =>
        value is { Length: >= 1 and <= 20 } && value.All(char.IsAsciiDigit);

    private static async Task<IResult> ListRequests(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Kick);
        var query = r.Http.Request.Query;
        string status = query.ContainsKey("status") ? query["status"].ToString() : "SUBMITTED";
        if (status is not ("SUBMITTED" or "REJECTED" or "APPROVED")) throw GuildError.Invalid("status");
        int limit = JoinRequestLimit(query.ContainsKey("limit") ? query["limit"].ToString() : null);
        string? before = query.ContainsKey("before") ? query["before"].ToString() : null;
        string? after = query.ContainsKey("after") ? query["after"].ToString() : null;
        var args = new List<(string, object?)> { ("g", gid), ("status", status), ("limit", limit) };
        string filter = "guild_id=@g AND application_status=@status", order = "ORDER BY id DESC";
        // Upstream only applies a filter for a snowflake, but the order still flips on any truthy after.
        if (IsSnowflake(before)) { args.Add(("before", long.Parse(before!, CultureInfo.InvariantCulture))); filter += " AND id<@before"; }
        if (IsSnowflake(after)) { args.Add(("after", long.Parse(after!, CultureInfo.InvariantCulture))); filter += " AND id>@after"; }
        if (!string.IsNullOrEmpty(after)) order = "ORDER BY id ASC";
        var rows = await r.Db.Rows(JoinRequestFields + $" WHERE {filter} {order} OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY", args.ToArray());
        long total;
        await using (var ctx = GuildEfWrites.Bound(r))
            total = await ctx.JoinRequests.AsNoTracking().LongCountAsync(j => j.GuildId == gid && j.ApplicationStatus == status, r.Http.RequestAborted);
        var items = new List<object>(rows.Count);
        foreach (var row in rows) items.Add(await JoinRequestJson(r, row, moderatorScope: true));
        return Results.Json(new { guild_join_requests = items, total, limit });
    }

    private static (string action, string? reason) ParseJoinRequestAction(JsonElement body)
    {
        Only(body, "action", "rejection_reason");
        if (!body.TryGetProperty("action", out var actionProp)) throw GuildError.Invalid("action");
        string action = String(actionProp, "action", 1, 20);
        if (action is not ("APPROVED" or "REJECTED")) throw GuildError.Invalid("action");
        string? reason = body.TryGetProperty("rejection_reason", out var reasonProp) && reasonProp.ValueKind == JsonValueKind.String ? reasonProp.GetString() : null;
        return (action, reason);
    }

    private static async Task<IResult> BulkActionRequests(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Kick);
        // discord-oss GuildJoinRequestBulkActionSchema is exactly { action: "APPROVED" | "REJECTED" };
        // the per-request route is the only one that accepts a rejection_reason.
        var body = await r.Body();
        Only(body, "action");
        if (!body.TryGetProperty("action", out var actionProp)) throw GuildError.Invalid("action");
        string action = String(actionProp, "action", 1, 20);
        if (action is not ("APPROVED" or "REJECTED")) throw GuildError.Invalid("action");
        List<GuildRow> rows;
        await using (var ctx = GuildEfWrites.Bound(r))
        {
            var found = await ctx.JoinRequests.AsNoTracking()
                .Where(j => j.GuildId == gid && j.ApplicationStatus == "SUBMITTED").ToListAsync(r.Http.RequestAborted);
            rows = found.Select(JoinRequestRow).ToList();
        }
        foreach (var row in rows)
        {
            try { await ApplyJoinRequestAction(r, gid, row, action, null); }
            catch (GuildError) { /* discord-oss bulkActionJoinRequests: best-effort, one bad row doesn't stop the batch */ }
        }
        return Results.NoContent();
    }

    // AddMember (GuildMembers.cs) always targets r.User; approval must seat an arbitrary target
    // user, so this duplicates that insert shape (joined_at/deaf/mute/pending/bio/flags/settings,
    // the @everyone member_roles row, and the member_count increment) for a caller-supplied user id.
    private static Task InsertApprovedMember(GuildRequest r, long gid, long userId) => r.Db.Write("""
        INSERT dbo.members(id,guild_id,joined_at,deaf,mute,pending,bio,flags,settings)
          SELECT @u,id,SYSUTCDATETIME(),0,0,0,N'',0,
            JSON_MODIFY(N'{"guild_id":null,"mute_config":null,"mute_scheduled_events":false,"flags":0,"hide_muted_channels":false,"notify_highlights":0,"channel_overrides":{},"message_notifications":1,"mobile_push":true,"muted":false,"suppress_everyone":false,"suppress_roles":false,"version":0}',
               '$.message_notifications',COALESCE(default_message_notifications,1)) FROM dbo.guilds WHERE id=@g;
        INSERT dbo.member_roles([index],role_id) SELECT [index],@g FROM dbo.members WHERE guild_id=@g AND id=@u;
        UPDATE dbo.guilds SET member_count=COALESCE(member_count,0)+1 WHERE id=@g
        """, ("g", gid), ("u", userId));

    // Scoped GUILD_CREATE twin of GuildEndpoints.LoadGuild for an arbitrary (just-approved)
    // target user instead of r.User; deliberately flat (no roles/emojis/stickers/channels) per
    // the file-header simplification note.
    // EF twin of SELECT {GuildFields},m.joined_at ... WHERE g.id=@g AND m.id=@u. Column order matches
    // GuildFields so GUILD_CREATE JSON key order stays the same as GuildStore.Rows.
    private static async Task<GuildRow?> LoadGuildFor(GuildRequest r, long gid, long userId)
    {
        await using var ctx = GuildEfWrites.Bound(r);
        var row = await ctx.Guilds.AsNoTracking().Where(g => g.Id == gid)
            .Join(ctx.Members.AsNoTracking().Where(m => m.Id == userId), g => g.Id, m => m.GuildId, (g, m) => new { g, m })
            .Select(x => new
            {
                x.g.Id, x.g.Name, x.g.OwnerId, x.g.Icon, x.g.Banner, x.g.Splash, x.g.DiscoverySplash,
                x.g.Description, x.g.Features, x.g.Region, x.g.AfkChannelId, x.g.AfkTimeout,
                x.g.VerificationLevel, x.g.DefaultMessageNotifications, x.g.ExplicitContentFilter,
                x.g.SystemChannelId, x.g.SystemChannelFlags, x.g.RulesChannelId, x.g.PublicUpdatesChannelId,
                x.g.PreferredLocale, x.g.MaxMembers, x.g.MaxPresences, x.g.MaxVideoChannelUsers,
                x.g.MemberCount, x.g.Large, x.g.MfaLevel, x.g.PremiumTier, x.g.PremiumSubscriptionCount,
                x.g.PremiumProgressBarEnabled, x.g.NsfwLevel, x.g.WidgetChannelId, x.g.WidgetEnabled,
                x.g.WelcomeScreen, x.g.HomeHeader, x.m.JoinedAt
            })
            .FirstOrDefaultAsync(r.Http.RequestAborted);
        return row == null ? null : EfGuildReads.Row(
            ("id", (object?)row.Id), ("name", (object?)row.Name), ("owner_id", (object?)row.OwnerId),
            ("icon", (object?)row.Icon), ("banner", (object?)row.Banner), ("splash", (object?)row.Splash),
            ("discovery_splash", (object?)row.DiscoverySplash), ("description", (object?)row.Description),
            ("features", (object?)row.Features), ("region", (object?)row.Region),
            ("afk_channel_id", (object?)row.AfkChannelId), ("afk_timeout", (object?)row.AfkTimeout),
            ("verification_level", (object?)row.VerificationLevel),
            ("default_message_notifications", (object?)row.DefaultMessageNotifications),
            ("explicit_content_filter", (object?)row.ExplicitContentFilter),
            ("system_channel_id", (object?)row.SystemChannelId),
            ("system_channel_flags", (object?)row.SystemChannelFlags),
            ("rules_channel_id", (object?)row.RulesChannelId),
            ("public_updates_channel_id", (object?)row.PublicUpdatesChannelId),
            ("preferred_locale", (object?)row.PreferredLocale), ("max_members", (object?)row.MaxMembers),
            ("max_presences", (object?)row.MaxPresences),
            ("max_video_channel_users", (object?)row.MaxVideoChannelUsers),
            ("member_count", (object?)row.MemberCount), ("large", (object?)row.Large),
            ("mfa_level", (object?)row.MfaLevel), ("premium_tier", (object?)row.PremiumTier),
            ("premium_subscription_count", (object?)row.PremiumSubscriptionCount),
            ("premium_progress_bar_enabled", (object?)row.PremiumProgressBarEnabled),
            ("nsfw_level", (object?)row.NsfwLevel), ("widget_channel_id", (object?)row.WidgetChannelId),
            ("widget_enabled", (object?)row.WidgetEnabled), ("welcome_screen", (object?)row.WelcomeScreen),
            ("home_header", (object?)row.HomeHeader), ("joined_at", (object?)row.JoinedAt));
    }

    // Mirrors joinRequests.ts actionJoinRequest: STARTED cannot be actioned; APPROVED seats the
    // member (or just clears a pre-existing pending flag); REJECTED removes a pending member, if any.
    private static async Task ApplyJoinRequestAction(GuildRequest r, long gid, GuildRow request, string action, string? rejectionReason)
    {
        if ((string?)request["application_status"] == "STARTED") throw new GuildError(400, 150023, "This application has not been submitted yet");
        long requestId = request.Id(), userId = request.Id("user_id");
        bool? memberPending;
        await using (var ctx = GuildEfWrites.Bound(r))
            memberPending = await ctx.Members.AsNoTracking().Where(m => m.Id == userId && m.GuildId == gid)
                .Select(m => (bool?)m.Pending).FirstOrDefaultAsync(r.Http.RequestAborted);
        bool memberExists = memberPending != null;
        if (action == "APPROVED")
        {
            if (memberExists && memberPending is true)
            {
                await r.Db.Update("members", new Dictionary<string, object?> { ["pending"] = false }, "id=@u AND guild_id=@g", ("u", userId), ("g", gid));
                r.Emit(await r.Audience(gid), "GUILD_MEMBER_UPDATE", await MemberRow(r, gid, userId));
            }
            else if (!memberExists)
            {
                bool banned;
                await using (var ctx = GuildEfWrites.Bound(r))
                    banned = await ctx.Bans.AsNoTracking().AnyAsync(b => b.GuildId == gid && b.UserId == userId, r.Http.RequestAborted);
                if (banned) throw new GuildError(400, 150023, "This user is banned from the server");
                await InsertApprovedMember(r, gid, userId);
                r.Emit(await r.Audience(gid), "GUILD_MEMBER_ADD", await MemberRow(r, gid, userId));
                if (await LoadGuildFor(r, gid, userId) is { } guildRow) r.Emit([userId], "GUILD_CREATE", guildRow);
            }
        }
        else if (memberExists && memberPending is true)
        {
            await r.Db.Write("DELETE FROM dbo.members WHERE guild_id=@g AND id=@u; UPDATE dbo.guilds SET member_count=CASE WHEN member_count>0 THEN member_count-1 ELSE 0 END WHERE id=@g", ("g", gid), ("u", userId));
            r.Emit([userId], "GUILD_DELETE", new { id = Snow(gid) });
            r.Emit(await r.Audience(gid), "GUILD_MEMBER_REMOVE", new { guild_id = Snow(gid), user = await PublicUser(r, userId) });
        }
        await SetRequestActioned(r, requestId, action, r.User, action == "REJECTED" ? Truncate(rejectionReason, 160) : null);
        var saved = await FindRequestById(r, requestId) ?? request;
        await EmitJoinRequest(r, gid, saved, "GUILD_JOIN_REQUEST_UPDATE");
    }

    private static async Task<IResult> ActionRequestByIdOrUser(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Kick);
        long requestId = r.Id("requestId");
        var (action, reason) = ParseJoinRequestAction(await r.Body());
        var request = await FindRequestByGuildId(r, gid, requestId) ?? await FindRequestByGuildUser(r, gid, requestId) ?? throw UnknownJoinRequest();
        await ApplyJoinRequestAction(r, gid, request, action, reason);
        var saved = await FindRequestById(r, request.Id()) ?? request;
        return Results.Json(await JoinRequestJson(r, saved, moderatorScope: true));
    }

    private static async Task<IResult> ActionRequestById(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Kick);
        long requestId = r.Id("requestId");
        var (action, reason) = ParseJoinRequestAction(await r.Body());
        var request = await FindRequestByGuildId(r, gid, requestId) ?? throw UnknownJoinRequest();
        await ApplyJoinRequestAction(r, gid, request, action, reason);
        var saved = await FindRequestById(r, request.Id()) ?? request;
        return Results.Json(await JoinRequestJson(r, saved, moderatorScope: true));
    }

    private static async Task<IResult> RequestsForUser(GuildRequest r)
    {
        long gid = r.Guild;
        string param = r.Route("userId");
        long target = param == "@me" ? r.User : Id(param, "userId");
        bool self = target == r.User;
        if (!self) await r.Authority(gid, GuildPerm.Kick);
        // EF twin of JoinRequestFields WHERE guild_id=@g AND user_id=@u AND application_status<>'STARTED' ORDER BY id DESC.
        List<GuildRow> rows;
        await using (var ctx = GuildEfWrites.Bound(r))
        {
            var found = await ctx.JoinRequests.AsNoTracking()
                .Where(j => j.GuildId == gid && j.UserId == target && j.ApplicationStatus != "STARTED")
                .OrderByDescending(j => j.Id)
                .ToListAsync(r.Http.RequestAborted);
            rows = found.Select(JoinRequestRow).ToList();
        }
        var items = new List<object>(rows.Count);
        foreach (var row in rows) items.Add(await JoinRequestJson(r, row, moderatorScope: !self));
        return Results.Json(items);
    }

    private static async Task<IResult> GetGlobalRequest(GuildRequest r)
    {
        long requestId = r.Id("requestId");
        var request = await FindRequestById(r, requestId) ?? throw UnknownJoinRequest();
        long userId = request.Id("user_id"), gid = request.Id("guild_id");
        if (userId == r.User) return Results.Json(await JoinRequestJson(r, request, moderatorScope: false));
        var authority = await ChannelAccess.GuildAsync(r.Db, r.User, gid);
        if (authority == null || (authority.Bits & GuildPerm.Kick) == 0) throw UnknownJoinRequest();
        return Results.Json(await JoinRequestJson(r, request, moderatorScope: true));
    }

    // discord-oss joinRequests.ts openInterview: the moderator<->applicant interview DM channel
    // reuses the join request's own id as its channel id, so there's exactly one per request.
    private static async Task<IResult> OpenInterview(GuildRequest r)
    {
        long requestId = r.Id("requestId");
        var request = await FindRequestById(r, requestId) ?? throw UnknownJoinRequest();
        long gid = request.Id("guild_id"), userId = request.Id("user_id");
        var authority = await ChannelAccess.GuildAsync(r.Db, r.User, gid);
        if (authority == null || (authority.Bits & GuildPerm.Kick) == 0) throw GuildError.Denied();

        long channelId = requestId;
        // EF twin of SELECT user_id FROM dbo.recipients WHERE channel_id=@c (no ORDER BY).
        async Task<List<long>> InterviewRecipients()
        {
            await using var ctx = GuildEfWrites.Bound(r);
            return await ctx.Recipients.AsNoTracking().Where(x => x.ChannelId == channelId)
                .Select(x => x.UserId).ToListAsync(r.Http.RequestAborted);
        }
        var recipients = await InterviewRecipients();
        if (recipients.Count == 0)
        {
            string? guildName;
            await using (var ctx = GuildEfWrites.Bound(r))
                guildName = await ctx.Guilds.AsNoTracking().Where(g => g.Id == gid).Select(g => g.Name).FirstOrDefaultAsync(r.Http.RequestAborted);
            guildName ??= "";
            await r.Db.Write("INSERT dbo.channels (id,created_at,type,name,owner_id,flags,nsfw) VALUES(@c,SYSUTCDATETIME(),3,@name,@owner,@flags,0)",
                ("c", channelId), ("name", guildName), ("owner", r.User), ("flags", 1 << 16));
            await r.Db.Write("INSERT dbo.recipients (id,channel_id,user_id,closed) VALUES (@r1,@c,@u1,0),(@r2,@c,@u2,0)",
                ("r1", r.Next()), ("c", channelId), ("u1", userId), ("r2", r.Next()), ("u2", r.User));
            recipients = await InterviewRecipients();
        }
        else if (!recipients.Contains(r.User))
        {
            await r.Db.Write("INSERT dbo.recipients (id,channel_id,user_id,closed) VALUES (@id,@c,@u,0)", ("id", r.Next()), ("c", channelId), ("u", r.User));
            recipients = await InterviewRecipients();
        }

        // EF twin of SELECT id,type,name,owner_id,flags FROM dbo.channels WHERE id=@c.
        GuildRow channelRow;
        await using (var ctx = GuildEfWrites.Bound(r))
        {
            var found = await ctx.Channels.AsNoTracking().Where(c => c.Id == channelId)
                .Select(c => new { c.Id, c.Type, c.Name, c.OwnerId, c.Flags })
                .SingleAsync(r.Http.RequestAborted);
            channelRow = EfGuildReads.Row(
                ("id", (object?)found.Id), ("type", (object?)found.Type), ("name", (object?)found.Name),
                ("owner_id", (object?)found.OwnerId), ("flags", (object?)found.Flags));
        }
        var recipientUsers = new List<object>(recipients.Count);
        foreach (var recipientId in recipients) recipientUsers.Add(await PublicUser(r, recipientId));
        object channelJson = new
        {
            id = Snow(channelId), type = 3, name = channelRow["name"], owner_id = channelRow["owner_id"], flags = channelRow["flags"],
            recipients = recipientUsers,
        };

        if (request["interview_channel_id"] == null)
        {
            await using (var ctx = GuildEfWrites.Bound(r))
                await ctx.JoinRequests.Where(j => j.Id == requestId)
                    .ExecuteUpdateAsync(s => s.SetProperty(j => j.InterviewChannelId, (long?)channelId), r.Http.RequestAborted);
            var saved = await FindRequestById(r, requestId) ?? request;
            await EmitJoinRequest(r, gid, saved, "GUILD_JOIN_REQUEST_UPDATE");
        }
        r.Emit([userId, r.User], "CHANNEL_CREATE", channelJson);
        return Results.Json(channelJson);
    }

    // Called from Community/Invites.cs JoinInvite, which builds an ad-hoc GuildRequest on the
    // invite connection. GuildEfWrites.Bound reads that store's connection and transaction, so the
    // helpers above stay inside the caller's transaction instead of opening a second connection.
    internal static async Task<object> StartJoinRequest(GuildRequest join, long guild, bool reset = false)
    {
        var existing = await FindRequestByGuildUser(join, guild, join.User);
        if (existing != null && (string?)existing["application_status"] != "APPROVED" && !reset)
            return await JoinRequestJson(join, existing, moderatorScope: false);
        if (existing != null && (string?)existing["application_status"] != "STARTED")
            // joinRequests.ts startJoinRequest addresses the delete to the guild (moderators),
            // not to the applicant: only the stale moderator-side view has to be invalidated.
            join.Emit(await ModeratorAudience(join, guild), "GUILD_JOIN_REQUEST_DELETE", new { guild_id = Snow(guild), id = Snow(existing.Id()), user_id = Snow(join.User) });
        long requestId = existing?.Id() ?? await InsertStartedRequest(join, guild, join.User);
        if (existing != null) await ResetRequestToStarted(join, requestId);
        var saved = await FindRequestById(join, requestId) ?? throw UnknownJoinRequest();
        var json = await JoinRequestJson(join, saved, moderatorScope: false);
        join.Emit([join.User], "GUILD_JOIN_REQUEST_CREATE",
            new { guild_id = Snow(guild), status = (string?)saved["application_status"] ?? "STARTED", request = json });
        return json;
    }
}
