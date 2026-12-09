// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 guild onboarding routes:
// src/api/routes/guilds/#guild_id/{onboarding,onboarding-responses}.ts.
//
// This file is intentionally self-contained (its own Map wrapper) rather than an extension of the
// GuildEndpoints partial class, so it can be wired into Program.cs with its own MapOnboarding(app)
// call and never needs a concurrent edit to Guilds/GuildEndpoints.cs or Guilds/GuildRoles.cs. It
// reuses the shared Guilds infrastructure (GuildRequest/GuildStore/GuildError/GuildInput/GuildPerm
// from Guilds/GuildStore.cs + ChannelAccess.cs) and the cross-file-callable internal helper
// GuildEndpoints.ThreadMemberRows (Community/Threads.cs) for the GUILD_MEMBER_UPDATE payload,
// without modifying either of those files.
//
// Known simplifications vs. upstream (documented, not silently dropped):
//  - PUT /onboarding emits GUILD_UPDATE with a bounded guild projection (dbo.guilds scalar
//    fields incl. features) rather than upstream's full guild entity with roles/emojis/stickers.
//  - Field-level validation errors return a single GuildError.Invalid(field) 400 (code 50035)
//    instead of upstream's aggregated multi-field FieldErrors shape; every other handler in this
//    port already does this (see GuildStore.cs/GuildError).
//  - mode is capped to the two known ONBOARDING_MODE values (0 DEFAULT, 1 ADVANCED).
using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static class OnboardingEndpoints
{
    private const string GuildPath = "/api/guilds/{guildId:long}";
    private const long CompletedOnboarding = 1 << 1, StartedOnboarding = 1 << 3;

    public static void MapOnboarding(this WebApplication app)
    {
        Map(app, "GET", GuildPath + "/onboarding", GetOnboarding);
        Map(app, "PUT", GuildPath + "/onboarding", PutOnboarding);
        Map(app, "POST", GuildPath + "/onboarding-responses", PutOnboardingResponses);
        Map(app, "PUT", GuildPath + "/onboarding-responses", PutOnboardingResponses);
    }

    // ------------------------------------------------------------------
    // Request plumbing (mirrors GuildEndpoints.Map / SpaceHomeEndpoints.Map, kept local so this
    // file has no dependency on Guilds/GuildEndpoints.cs internals).
    // ------------------------------------------------------------------

    private static void Map(WebApplication app, string method, string path, Func<GuildRequest, Task<IResult>> handle)
    {
        app.MapMethods(path, [method], async (HttpContext context, SpacebarSessions sessions, SpacebarDatabase database,
            SpacebarSnowflake snowflakes, SpacebarEvents events, CancellationToken ct) =>
        {
            long? user = await sessions.FindUserAsync(context.Request.Headers.Authorization.ToString(), ct);
            if (user == null) return Results.Json(new { code = 0, message = "401: Unauthorized" }, statusCode: 401);
            try
            {
                await using var db = await database.OpenAsync(ct);
                await using var tx = method == "GET" ? null : (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                var request = new GuildRequest(context, new GuildStore(db, tx, ct), user.Value, snowflakes);
                var result = await handle(request);
                if (tx != null) await tx.CommitAsync(ct);
                foreach (var (recipient, name, data) in request.Events) events.PublishToUser(recipient, name, data);
                return result;
            }
            catch (GuildError error) { return error.Result; }
            catch (JsonException) { return GuildError.Invalid("JSON").Result; }
            catch (SqlException ex) when (ex.Number is 1205 or 2601 or 2627 or 547)
            {
                return Results.Json(new { code = 0, message = "Conflicting guild operation" }, statusCode: 409);
            }
        });
    }

    // ------------------------------------------------------------------
    // GET/PUT /guilds/:id/onboarding
    // ------------------------------------------------------------------

    private static async Task<IResult> GetOnboarding(GuildRequest r)
    {
        long gid = r.Guild;
        // discord-oss onboarding.ts GET has no permission middleware: any caller that can see the
        // guild gets the onboarding document (a non-member just has empty responses).
        if (await r.Db.Scalar("SELECT 1 FROM dbo.guilds WHERE id=@g", ("g", gid)) == null) throw GuildError.Guild();
        Data.Entities.GuildOnboarding? guildRow;
        Data.Entities.GuildOnboardingResponse? responseRow;
        await using (var ctx = GuildEfWrites.Bound(r))
        {
            guildRow = await ctx.GuildOnboardings.AsNoTracking().FirstOrDefaultAsync(g => g.GuildId == gid, r.Http.RequestAborted);
            responseRow = await ctx.GuildOnboardingResponses.AsNoTracking()
                .FirstOrDefaultAsync(x => x.GuildId == gid && x.UserId == r.User, r.Http.RequestAborted);
        }
        var result = new JsonObject
        {
            ["guild_id"] = Snow(gid),
            ["prompts"] = guildRow != null ? JsonNode.Parse(guildRow.Prompts) : new JsonArray(),
            ["default_channel_ids"] = guildRow != null ? JsonNode.Parse(guildRow.DefaultChannelIds) : new JsonArray(),
            ["enabled"] = guildRow != null && guildRow.Enabled,
            ["mode"] = guildRow?.Mode ?? 0,
            ["below_requirements"] = false,
            ["responses"] = responseRow != null ? JsonNode.Parse(responseRow.Responses) : new JsonArray(),
            ["onboarding_prompts_seen"] = responseRow != null ? JsonNode.Parse(responseRow.PromptsSeen) : new JsonObject(),
            ["onboarding_responses_seen"] = responseRow != null ? JsonNode.Parse(responseRow.ResponsesSeen) : new JsonObject(),
        };
        return Results.Json(result);
    }

    private static JsonObject NormalizeOption(GuildRequest r, JsonElement o)
    {
        if (o.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("prompts.options");
        Only(o, "id", "channel_ids", "role_ids", "emoji", "emoji_id", "emoji_name", "emoji_animated", "title", "description");
        string id = o.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? String(idEl, "option.id", 1, 20) : Snow(r.Next());
        string title = o.TryGetProperty("title", out var titleEl) ? String(titleEl, "option.title", 1, 50) : throw GuildError.Invalid("option.title");
        string? description = o.TryGetProperty("description", out var descEl) && descEl.ValueKind != JsonValueKind.Null ? String(descEl, "option.description", 0, 100) : null;
        var channelIds = new JsonArray();
        if (o.TryGetProperty("channel_ids", out var cids))
        {
            if (cids.ValueKind != JsonValueKind.Array || cids.GetArrayLength() > 50) throw GuildError.Invalid("option.channel_ids");
            foreach (var c in cids.EnumerateArray()) channelIds.Add(Snow(TextId(c, "channel_ids")));
        }
        var roleIds = new JsonArray();
        if (o.TryGetProperty("role_ids", out var rids))
        {
            if (rids.ValueKind != JsonValueKind.Array || rids.GetArrayLength() > 50) throw GuildError.Invalid("option.role_ids");
            foreach (var rid in rids.EnumerateArray()) roleIds.Add(Snow(TextId(rid, "role_ids")));
        }
        string? emojiId = o.TryGetProperty("emoji_id", out var eid) && eid.ValueKind != JsonValueKind.Null ? Snow(TextId(eid, "emoji_id")) : null;
        string? emojiName = o.TryGetProperty("emoji_name", out var en) && en.ValueKind != JsonValueKind.Null ? String(en, "emoji_name", 1, 32) : null;
        bool? emojiAnimated = o.TryGetProperty("emoji_animated", out var ea) && ea.ValueKind != JsonValueKind.Null ? Bool(ea, "emoji_animated") : null;
        JsonNode? emoji = o.TryGetProperty("emoji", out var emEl) && emEl.ValueKind == JsonValueKind.Object ? JsonNode.Parse(emEl.GetRawText())
            : emojiId != null || emojiName != null ? new JsonObject { ["id"] = emojiId, ["name"] = emojiName, ["animated"] = emojiAnimated } : null;
        return new JsonObject
        {
            ["id"] = id, ["title"] = title, ["description"] = description,
            ["channel_ids"] = channelIds, ["role_ids"] = roleIds,
            ["emoji_id"] = emojiId, ["emoji_name"] = emojiName, ["emoji_animated"] = emojiAnimated,
            ["emoji"] = emoji,
        };
    }

    private static JsonObject NormalizePrompt(GuildRequest r, JsonElement p)
    {
        if (p.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("prompts");
        Only(p, "id", "type", "options", "title", "single_select", "required", "in_onboarding", "disabled");
        string id = p.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? String(idEl, "prompt.id", 1, 20) : Snow(r.Next());
        int type = p.TryGetProperty("type", out var typeEl) ? Number(typeEl, "prompt.type", 0, 4) : throw GuildError.Invalid("prompt.type");
        string title = p.TryGetProperty("title", out var titleEl) ? String(titleEl, "prompt.title", 1, 100) : throw GuildError.Invalid("prompt.title");
        bool singleSelect = p.TryGetProperty("single_select", out var ss) && Bool(ss, "single_select");
        bool required = p.TryGetProperty("required", out var req) && Bool(req, "required");
        bool inOnboarding = p.TryGetProperty("in_onboarding", out var io) && Bool(io, "in_onboarding");
        bool? disabled = p.TryGetProperty("disabled", out var dis) && dis.ValueKind != JsonValueKind.Null ? Bool(dis, "disabled") : null;
        var options = new JsonArray();
        if (p.TryGetProperty("options", out var opts))
        {
            if (opts.ValueKind != JsonValueKind.Array || opts.GetArrayLength() > 50) throw GuildError.Invalid("prompt.options");
            foreach (var o in opts.EnumerateArray()) options.Add(NormalizeOption(r, o));
        }
        var result = new JsonObject
        {
            ["id"] = id, ["type"] = type, ["title"] = title,
            ["single_select"] = singleSelect, ["required"] = required, ["in_onboarding"] = inOnboarding,
            ["options"] = options,
        };
        if (disabled != null) result["disabled"] = disabled;
        return result;
    }

    private static IEnumerable<long> OptionChannelIds(JsonArray prompts) =>
        prompts.SelectMany(p => p!["options"]!.AsArray()).SelectMany(o => o!["channel_ids"]!.AsArray()).Select(c => long.Parse((string)c!));

    private static HashSet<long> GrantedRoles(JsonArray prompts) =>
        prompts.SelectMany(p => p!["options"]!.AsArray()).SelectMany(o => o!["role_ids"]!.AsArray()).Select(c => long.Parse((string)c!)).ToHashSet();

    // Mirrors GuildRoles.CanManageRole(auth, role) (private to the GuildEndpoints partial, so
    // duplicated here rather than edited there): managed roles and @everyone are never grantable
    // through onboarding, and a non-owner can never touch a role at or above their own highest.
    private static void AssertRoleEditable(GuildAuthority auth, GuildRow role)
    {
        if ((bool)role["managed"]! || role.Id() == role.Id("guild_id") || (!auth.Owner && role.Int("position") >= auth.Highest)) throw GuildError.Denied();
    }

    private static async Task<HashSet<long>> ExistingChannelIds(GuildRequest r, long guildId, IEnumerable<long> ids)
    {
        var distinct = ids.Distinct().ToArray();
        if (distinct.Length == 0) return [];
        var rows = await r.Db.Rows("SELECT id FROM dbo.channels WHERE guild_id=@g AND id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@ids))",
            ("g", guildId), ("ids", JsonSerializer.Serialize(distinct)));
        return rows.Select(x => x.Id()).ToHashSet();
    }

    private static async Task<IResult> PutOnboarding(GuildRequest r)
    {
        long gid = r.Guild;
        var auth = await r.Authority(gid, GuildPerm.Guild);
        var body = await r.Body();
        Only(body, "guild_id", "prompts", "default_channel_ids", "enabled", "mode", "below_requirements", "responses", "onboarding_prompts_seen", "onboarding_responses_seen");

        Data.Entities.GuildOnboarding? existingRow;
        await using (var ctx = GuildEfWrites.Bound(r))
            existingRow = await ctx.GuildOnboardings.AsNoTracking().FirstOrDefaultAsync(g => g.GuildId == gid, r.Http.RequestAborted);
        var existingPrompts = existingRow != null ? JsonNode.Parse(existingRow.Prompts)!.AsArray() : [];
        var existingChannels = existingRow != null ? JsonNode.Parse(existingRow.DefaultChannelIds)!.AsArray() : [];

        // Upstream merges the body over the stored onboarding object: a field omitted from the
        // request keeps its current value instead of being reset to the schema default.
        var channelIds = new JsonArray();
        if (body.TryGetProperty("default_channel_ids", out var channels))
        {
            if (channels.ValueKind != JsonValueKind.Array || channels.GetArrayLength() > 500) throw GuildError.Invalid("default_channel_ids");
            foreach (var c in channels.EnumerateArray()) channelIds.Add(Snow(TextId(c, "default_channel_ids")));
        }
        else foreach (var channel in existingChannels) channelIds.Add(channel!.DeepClone());
        var prompts = new JsonArray();
        if (body.TryGetProperty("prompts", out var promptList))
        {
            if (promptList.ValueKind != JsonValueKind.Array || promptList.GetArrayLength() > 15) throw GuildError.Invalid("prompts");
            foreach (var p in promptList.EnumerateArray()) prompts.Add(NormalizePrompt(r, p));
        }
        else foreach (var prompt in existingPrompts) prompts.Add(prompt!.DeepClone());
        bool enabled = body.TryGetProperty("enabled", out var e) ? Bool(e, "enabled") : existingRow != null && existingRow.Enabled;
        int mode = body.TryGetProperty("mode", out var m) ? Number(m, "mode", 0, 1) : existingRow?.Mode ?? 0;

        var referencedChannels = channelIds.Select(c => long.Parse((string)c!)).Concat(OptionChannelIds(prompts)).Distinct().ToArray();
        if (referencedChannels.Length > 0 && (await ExistingChannelIds(r, gid, referencedChannels)).Count != referencedChannels.Length)
            throw GuildError.Channel();

        var existingRoles = GrantedRoles(existingPrompts);
        var newRoles = GrantedRoles(prompts);
        var changedRoles = existingRoles.Union(newRoles).Where(id => existingRoles.Contains(id) != newRoles.Contains(id)).ToArray();
        if (changedRoles.Length > 0)
        {
            var roles = await r.Db.Rows("SELECT id,guild_id,managed,position FROM dbo.roles WHERE guild_id=@g AND id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@ids))",
                ("g", gid), ("ids", JsonSerializer.Serialize(changedRoles)));
            var byId = roles.ToDictionary(x => x.Id());
            foreach (var roleId in changedRoles)
            {
                if (!byId.TryGetValue(roleId, out var role))
                {
                    if (newRoles.Contains(roleId)) throw GuildError.Role();
                    continue;
                }
                AssertRoleEditable(auth, role);
            }
        }

        await r.Db.Write("""
            MERGE dbo.guild_onboarding AS target
            USING (SELECT @g AS guild_id) AS src ON target.guild_id = src.guild_id
            WHEN MATCHED THEN UPDATE SET prompts=@prompts, default_channel_ids=@channels, enabled=@enabled, mode=@mode, updated_at=SYSUTCDATETIME()
            WHEN NOT MATCHED THEN INSERT (guild_id, prompts, default_channel_ids, enabled, mode, updated_at) VALUES (@g, @prompts, @channels, @enabled, @mode, SYSUTCDATETIME());
            """, ("g", gid), ("prompts", prompts.ToJsonString()), ("channels", channelIds.ToJsonString()), ("enabled", enabled), ("mode", mode));

        string? featuresJson;
        await using (var ctx = GuildEfWrites.Bound(r))
            featuresJson = await ctx.Guilds.AsNoTracking().Where(g => g.Id == gid).Select(g => (string?)g.Features).FirstOrDefaultAsync(r.Http.RequestAborted);
        if (featuresJson == null) throw GuildError.Guild();
        var features = JsonSerializer.Deserialize<HashSet<string>>(featuresJson)!;
        var originalFeatures = new HashSet<string>(features);
        if (enabled) { features.Add("GUILD_ONBOARDING"); features.Add("GUILD_ONBOARDING_EVER_ENABLED"); } else features.Remove("GUILD_ONBOARDING");
        if (prompts.Count > 0) features.Add("GUILD_ONBOARDING_HAS_PROMPTS"); else features.Remove("GUILD_ONBOARDING_HAS_PROMPTS");
        bool featuresChanged = features.Count != originalFeatures.Count || features.Any(f => !originalFeatures.Contains(f));
        string featuresStored = JsonSerializer.Serialize(features);
        await using (var ctx = GuildEfWrites.Bound(r))
            await ctx.Guilds.Where(g => g.Id == gid).ExecuteUpdateAsync(s => s.SetProperty(g => g.Features, featuresStored), r.Http.RequestAborted);
        // Upstream guild.save() emits GUILD_UPDATE whenever the feature set changed. Keep the
        // payload bounded (single guilds query) instead of the full related-guild projection.
        if (featuresChanged) r.Emit(await r.Audience(gid), "GUILD_UPDATE", await GuildUpdatePayload(r, gid));

        return Results.Json(new JsonObject
        {
            ["guild_id"] = Snow(gid), ["prompts"] = prompts, ["default_channel_ids"] = channelIds,
            ["enabled"] = enabled, ["mode"] = mode, ["below_requirements"] = false,
        });
    }

    // Upstream Guild.emitUpdate serializes the guild entity (no channels/members). This bounded
    // projection keeps the scalar guild fields, including features, in one query.
    private static async Task<GuildRow> GuildUpdatePayload(GuildRequest r, long gid)
    {
        var rows = await r.Db.Rows("""
            SELECT id,name,icon,banner,splash,discovery_splash,description,features,owner_id,region,
                   afk_channel_id,afk_timeout,verification_level,default_message_notifications,
                   explicit_content_filter,system_channel_id,system_channel_flags,rules_channel_id,
                   public_updates_channel_id,preferred_locale,max_members,max_presences,
                   max_video_channel_users,member_count,large,mfa_level,premium_tier,
                   premium_subscription_count,premium_progress_bar_enabled,nsfw_level,
                   widget_channel_id,widget_enabled
            FROM dbo.guilds WHERE id=@g
            """, ("g", gid));
        return rows.SingleOrDefault() ?? throw GuildError.Guild();
    }

    private static long TextId(JsonElement value, string field)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not string text || text.Length > 20) throw GuildError.Invalid(field);
        return Id(value, field);
    }

    private static GuildError Invalid(string field, string message) => new(400, 50035, $"Invalid form body: {field}: {message}");

    // ------------------------------------------------------------------
    // POST/PUT /guilds/:id/onboarding-responses
    // ------------------------------------------------------------------

    private static JsonObject NormalizeSeenMap(JsonElement body, string field)
    {
        var result = new JsonObject();
        if (!body.TryGetProperty(field, out var seen) || seen.ValueKind == JsonValueKind.Null) return result;
        if (seen.ValueKind != JsonValueKind.Object) throw GuildError.Invalid(field);
        int count = 0;
        foreach (var prop in seen.EnumerateObject())
        {
            if (++count > 750) throw GuildError.Invalid(field);
            if (prop.Name.Length > 20) throw GuildError.Invalid(field);
            result[prop.Name] = prop.Value.ValueKind == JsonValueKind.Number ? JsonValue.Create(prop.Value.GetInt64()) : null;
        }
        return result;
    }

    private static async Task<IResult> PutOnboardingResponses(GuildRequest r)
    {
        long gid = r.Guild;
        var auth = await r.Authority(gid);
        var body = await r.Body();
        Only(body, "onboarding_responses", "onboarding_prompts_seen", "onboarding_responses_seen");

        var responses = new JsonArray();
        if (body.TryGetProperty("onboarding_responses", out var respEl))
        {
            if (respEl.ValueKind != JsonValueKind.Array || respEl.GetArrayLength() > 750) throw GuildError.Invalid("onboarding_responses");
            foreach (var item in respEl.EnumerateArray()) responses.Add(String(item, "onboarding_responses", 0, 20));
        }
        var promptsSeen = NormalizeSeenMap(body, "onboarding_prompts_seen");
        var responsesSeen = NormalizeSeenMap(body, "onboarding_responses_seen");

        string? promptsJson;
        await using (var ctx = GuildEfWrites.Bound(r))
            promptsJson = await ctx.GuildOnboardings.AsNoTracking().Where(g => g.GuildId == gid).Select(g => g.Prompts).FirstOrDefaultAsync(r.Http.RequestAborted);
        var allOptions = promptsJson != null
            ? JsonNode.Parse(promptsJson)!.AsArray().SelectMany(p => p!["options"]!.AsArray()).ToList()
            : [];
        var selectedIds = responses.Select(x => (string)x!).ToHashSet(StringComparer.Ordinal);
        var onboardingRoles = allOptions.SelectMany(o => o!["role_ids"]!.AsArray()).Select(c => long.Parse((string)c!)).Distinct().ToArray();
        var wantedRoles = allOptions.Where(o => selectedIds.Contains((string)o!["id"]!))
            .SelectMany(o => o!["role_ids"]!.AsArray()).Select(c => long.Parse((string)c!)).Distinct().ToArray();

        long idx = auth.MemberIndex;
        if (onboardingRoles.Length > 0)
            await r.Db.Write("DELETE mr FROM dbo.member_roles mr WHERE mr.[index]=@idx AND mr.role_id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@roles))",
                ("idx", idx), ("roles", JsonSerializer.Serialize(onboardingRoles)));
        if (wantedRoles.Length > 0)
            await r.Db.Write("""
                INSERT INTO dbo.member_roles([index],role_id)
                SELECT @idx, rr.id FROM dbo.roles rr
                WHERE rr.guild_id=@g AND rr.managed=0 AND rr.id<>@g AND rr.id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@roles))
                  AND NOT EXISTS (SELECT 1 FROM dbo.member_roles mr2 WHERE mr2.[index]=@idx AND mr2.role_id=rr.id)
                """, ("idx", idx), ("g", gid), ("roles", JsonSerializer.Serialize(wantedRoles)));

        await r.Db.Write("""
            MERGE dbo.guild_onboarding_responses AS target
            USING (SELECT @g AS guild_id, @u AS user_id) AS src ON target.guild_id=src.guild_id AND target.user_id=src.user_id
            WHEN MATCHED THEN UPDATE SET responses=@responses, prompts_seen=@promptsSeen, responses_seen=@responsesSeen, updated_at=SYSUTCDATETIME()
            WHEN NOT MATCHED THEN INSERT (guild_id,user_id,responses,prompts_seen,responses_seen,updated_at) VALUES (@g,@u,@responses,@promptsSeen,@responsesSeen,SYSUTCDATETIME());
            """, ("g", gid), ("u", r.User), ("responses", responses.ToJsonString()), ("promptsSeen", promptsSeen.ToJsonString()), ("responsesSeen", responsesSeen.ToJsonString()));

        int onboardingBits = (int)(CompletedOnboarding | StartedOnboarding);
        await using (var ctx = GuildEfWrites.Bound(r))
            await ctx.Members.Where(m => m.GuildId == gid && m.Id == r.User)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.Flags, m => m.Flags | onboardingBits), r.Http.RequestAborted);

        var memberRow = (await GuildEndpoints.ThreadMemberRows(r, gid, [r.User])).GetValueOrDefault(r.User);
        if (memberRow != null) r.Emit(await r.Audience(gid), "GUILD_MEMBER_UPDATE", memberRow);

        return Results.Json(new JsonObject
        {
            ["guild_id"] = Snow(gid), ["user_id"] = Snow(r.User), ["onboarding_responses"] = responses,
            ["onboarding_prompts_seen"] = promptsSeen, ["onboarding_responses_seen"] = responsesSeen,
        });
    }
}
