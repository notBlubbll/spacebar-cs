// SPDX-License-Identifier: AGPL-3.0-or-later
// Adapted from Spacebar fb69198a src/api/routes/guilds and channels/#channel_id/directory-entries.ts.
using System.Globalization;
using System.Net.Mail;
using System.Resources;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    // The SDK embeds a .resx under its project-relative folder, which moved with the server-cs rebase.
    private static readonly ResourceManager GuildAssets = new("Spacebar.Server.API.Controllers.API.Guilds.GuildAssets", typeof(GuildEndpoints).Assembly);
    private static readonly Lazy<HashSet<string>> EmailProviders = new(() => GuildAsset("EmailProviders").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase));
    private static string GuildAsset(string name) => GuildAssets.GetString(name, CultureInfo.InvariantCulture) ?? throw new InvalidDataException("Missing guild resource: " + name);

    private static void MapGuildExtras(WebApplication app)
    {
        Map(app, "GET", GuildPath + "/welcome-screen", WelcomeScreen);
        Map(app, "PATCH", GuildPath + "/welcome-screen", WelcomeScreen);
        Map(app, "GET", GuildPath + "/widget", WidgetSettings);
        Map(app, "PATCH", GuildPath + "/widget", WidgetSettings);
        Map(app, "GET", GuildPath + "/widget.json", WidgetJson, anonymous: true, transactionalGet: true);
        Map(app, "GET", GuildPath + "/widget.png", WidgetPng, anonymous: true);
        Map(app, "GET", GuildPath + "/shield.svg", Shield, anonymous: true);
        Map(app, "GET", GuildPath + "/profile", GuildEndpoints.ReadMiscProfile);
        // These routes deliberately return fixed/unsupported responses in the pinned upstream handlers.
        Map(app, "GET", GuildPath + "/premium/subscriptions", GuildSubscriptions);
        Map(app, "GET", ChannelPath + "/directory-entries", DirectoryEntriesListing);
        // Integrations list/removal live in Community/GuildIntegrationDirectory.cs (same partial).
        GuildIntegrationDirectory.MapIntegrations(app);
        Map(app, "GET", GuildPath + "/member-verification", GetMemberVerification);
        Map(app, "PATCH", GuildPath + "/member-verification", PatchMemberVerification);
        const string domain = "/api/guilds/automations/email-domain-lookup";
        Map(app, "POST", domain, LookupEmail);
        Map(app, "POST", domain + "/verify-code", LookupEmail);
    }

    // Directory entries are implemented by the shared directory-entry surface in
    // Missing/ChannelsMissing.DirectoryEntries.cs (same partial controller family); this route
    // just hands it the already-open request connection.
    private static Task<IResult> DirectoryEntriesListing(GuildRequest r) =>
        MissingClientRoutes.DirectoryEntriesListing(r.Http, r.Db.Connection, r.User);

    private static Task<IResult> GuildSubscriptions(GuildRequest r) =>
        GuildBoosts.GuildSubscriptions(r.Id("guildId"), r.User, r.Http.RequestServices.GetRequiredService<SpacebarDatabase>(), r.Http.RequestAborted);

    // Surgical addition (documented in .opencode-findings/onboarding-implementation.md, part of the
    // guild-onboarding parity slice): GET already existed here, hardcoded to always 404 (no storage
    // backed it). Database/0011_guild_onboarding.sql adds dbo.guilds.member_verification so GET can
    // return a real stored form once PATCH has configured one; GET still 404s (code 10068, matching
    // the pre-existing fixture test) for guilds that never configured a form.
    // Known simplification vs. upstream: `?with_guild=true` guild-summary enrichment and the
    // apply-guild/join-request interplay (isApplyGuild/bulkActionJoinRequests) are not implemented
    // here -- this server has no join-request gating subsystem (a different, separate parity gap).
    private static async Task<IResult> GetMemberVerification(GuildRequest r)
    {
        long gid = r.Guild;
        // route({}) in upstream: no permission check, so a non-member holding an invite can load the form.
        if (await r.Db.Scalar("SELECT 1 FROM dbo.guilds WHERE id=@g", ("g", gid)) == null) throw GuildError.Guild();
        var raw = await r.Db.Scalar("SELECT member_verification FROM dbo.guilds WHERE id=@g", ("g", gid)) as string;
        // discord-oss member-verification.ts: for an apply guild, a non-member loading the form with an
        // unexpired invite code starts a join request (draft) before the form is even shown.
        var query = r.Http.Request.Query;
        string? inviteCode = query.ContainsKey("invite_code") ? query["invite_code"].ToString() : null;
        if (!string.IsNullOrEmpty(inviteCode) && IsApplyGuild(await r.Db.Scalar("SELECT features FROM dbo.guilds WHERE id=@g", ("g", gid)) as string) &&
            await r.Db.Scalar("SELECT 1 FROM dbo.members WHERE guild_id=@g AND id=@u", ("g", gid), ("u", r.User)) == null &&
            await r.Db.Scalar("SELECT 1 FROM dbo.invites WHERE code=@code AND guild_id=@g AND " + CommunityEndpoints.ActiveInviteSql, ("code", inviteCode), ("g", gid)) != null)
            await StartJoinRequest(r, gid);
        // discord-oss member-verification.ts:30 spreads `guild.member_verification ?? {version:null,
        // form_fields:[], description:null}`, so an unconfigured guild answers 200 with the default
        // document (GET only 404s when the guild itself is unknown).
        var form = raw != null ? JsonNode.Parse(raw)!.AsObject()
            : new JsonObject { ["version"] = null, ["form_fields"] = new JsonArray(), ["description"] = null };
        if (string.Equals(query["with_guild"].ToString(), "true", StringComparison.OrdinalIgnoreCase))
        {
            // discord-oss member-verification.ts spreads guild.toInviteGuild().
            var summary = (await r.Db.Rows("SELECT id,name,icon,splash,banner,description,verification_level,features,vanity_url_code,premium_subscription_count,premium_tier,nsfw,nsfw_level,member_count,presence_count FROM dbo.guilds WHERE id=@g", ("g", gid))).Single();
            var guild = new JsonObject();
            foreach (var (key, column) in new[] { ("id", "id"), ("name", "name"), ("icon", "icon"), ("splash", "splash"), ("banner", "banner"), ("description", "description"), ("verification_level", "verification_level"), ("vanity_url_code", "vanity_url_code"), ("premium_subscription_count", "premium_subscription_count"), ("premium_tier", "premium_tier"), ("nsfw", "nsfw"), ("nsfw_level", "nsfw_level") })
                guild[key] = summary[column] == null ? null : JsonSerializer.SerializeToNode(summary[column]);
            guild["features"] = summary["features"] is JsonElement features ? JsonNode.Parse(features.GetRawText()) : null;
            guild["approximate_member_count"] = summary["member_count"] == null ? null : JsonValue.Create(summary["member_count"]);
            guild["approximate_presence_count"] = summary["presence_count"] == null ? 0 : JsonValue.Create(summary["presence_count"]);
            form["guild"] = guild;
        }
        return Results.Json(form);
    }

    private static JsonObject NormalizeFormField(JsonElement f)
    {
        if (f.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("form_fields");
        // GuildMemberVerificationFormField (src/schemas/api/guilds/GuildManagement.ts:197-225):
        // field_type/label are required strings with only maxLength bounds, "required" is a required
        // boolean, automations is a nullable array of at most 10, values a nullable array of at most
        // 16 strings of 300, choices a nullable array of at most 8 strings of 150, response is
        // unconstrained and placeholder/description are nullable strings of at most 300.
        // additionalProperties is false.
        Only(f, "field_type", "label", "description", "automations", "required", "values", "choices", "response", "placeholder");
        string fieldType = f.TryGetProperty("field_type", out var ft) ? String(ft, "field_type", 0, 32) : throw GuildError.Invalid("field_type");
        string label = f.TryGetProperty("label", out var lbl) ? String(lbl, "label", 0, 300) : throw GuildError.Invalid("label");
        string? description = f.TryGetProperty("description", out var d) && d.ValueKind != JsonValueKind.Null ? String(d, "description", 0, 300) : null;
        bool required = f.TryGetProperty("required", out var req) ? Bool(req, "required") : throw GuildError.Invalid("required");
        var values = new JsonArray();
        if (f.TryGetProperty("values", out var v) && v.ValueKind != JsonValueKind.Null)
        {
            if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() > 16) throw GuildError.Invalid("values");
            foreach (var item in v.EnumerateArray()) values.Add(String(item, "values", 0, 300));
        }
        var choices = new JsonArray();
        if (f.TryGetProperty("choices", out var c) && c.ValueKind != JsonValueKind.Null)
        {
            if (c.ValueKind != JsonValueKind.Array || c.GetArrayLength() > 8) throw GuildError.Invalid("choices");
            foreach (var item in c.EnumerateArray()) choices.Add(String(item, "choices", 0, 150));
        }
        string? placeholder = f.TryGetProperty("placeholder", out var ph) && ph.ValueKind != JsonValueKind.Null ? String(ph, "placeholder", 0, 300) : null;
        JsonNode? automations = null;
        if (f.TryGetProperty("automations", out var auto) && auto.ValueKind != JsonValueKind.Null)
        {
            if (auto.ValueKind != JsonValueKind.Array || auto.GetArrayLength() > 10) throw GuildError.Invalid("automations");
            automations = JsonNode.Parse(auto.GetRawText());
        }
        var field = new JsonObject
        {
            ["field_type"] = fieldType, ["label"] = label, ["description"] = description, ["required"] = required,
            ["values"] = values.Count > 0 ? values : null, ["choices"] = choices.Count > 0 ? choices : null,
            ["placeholder"] = placeholder, ["automations"] = automations,
        };
        if (f.TryGetProperty("response", out var response))
            field["response"] = response.ValueKind == JsonValueKind.Null ? null : JsonNode.Parse(response.GetRawText());
        return field;
    }

    private static async Task<IResult> PatchMemberVerification(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Guild);
        var body = await r.Body();
        Only(body, "enabled", "form_fields", "description", "bulk_action");
        var raw = await r.Db.Scalar("SELECT member_verification FROM dbo.guilds WHERE id=@g", ("g", gid)) as string;
        var existing = raw != null ? JsonNode.Parse(raw)!.AsObject() : null;

        var fields = new JsonArray();
        bool hasFormFields = body.TryGetProperty("form_fields", out var ff);
        if (hasFormFields)
        {
            if (ff.ValueKind != JsonValueKind.Array || ff.GetArrayLength() > 5) throw GuildError.Invalid("form_fields");
            foreach (var f in ff.EnumerateArray()) fields.Add(NormalizeFormField(f));
        }
        else if (existing?["form_fields"] is JsonArray existingFields) fields = existingFields.DeepClone().AsArray();

        string? description = body.TryGetProperty("description", out var d)
            ? (d.ValueKind == JsonValueKind.Null ? null : String(d, "description", 0, 300))
            : existing?["description"]?.GetValue<string>();

        // new Date().toISOString() shape: millisecond precision, trailing Z.
        var form = new JsonObject { ["version"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture), ["form_fields"] = fields, ["description"] = description };

        var featuresJson = (string)(await r.Db.Scalar("SELECT features FROM dbo.guilds WHERE id=@g", ("g", gid)) ?? throw GuildError.Guild());
        var features = JsonSerializer.Deserialize<HashSet<string>>(featuresJson)!;
        bool wasApply = IsApplyGuild(features);
        bool changed = false;
        if (body.TryGetProperty("enabled", out var en))
            changed |= Bool(en, "enabled") ? features.Add("MEMBER_VERIFICATION_GATE_ENABLED") : features.Remove("MEMBER_VERIFICATION_GATE_ENABLED");
        if (hasFormFields)
        {
            bool manual = fields.Any(field => (string?)field!["field_type"] != "TERMS");
            changed |= manual ? features.Add("MEMBER_VERIFICATION_MANUAL_APPROVAL") : features.Remove("MEMBER_VERIFICATION_MANUAL_APPROVAL");
        }

        await r.Db.Write("UPDATE dbo.guilds SET member_verification=@m, features=@f WHERE id=@g", ("g", gid), ("m", form.ToJsonString()), ("f", JsonSerializer.Serialize(features)));

        if (changed)
        {
            var guild = await LoadGuild(r, gid, true);
            guild.Remove("joined_at");
            r.Emit(await r.Audience(gid), "GUILD_UPDATE", guild);
        }
        // discord-oss member-verification.ts: when this edit takes the guild out of "apply" mode, every
        // pending (SUBMITTED) join request is actioned in bulk -- REJECTED only if the body explicitly
        // asks for it, otherwise APPROVED (which seats the applicants). Best-effort per request.
        if (wasApply && !IsApplyGuild(features))
        {
            string action = body.TryGetProperty("bulk_action", out var bulk) && bulk.ValueKind == JsonValueKind.String && bulk.GetString() == "REJECTED" ? "REJECTED" : "APPROVED";
            var pending = await r.Db.Rows(JoinRequestFields + " WHERE guild_id=@g AND application_status='SUBMITTED'", ("g", gid));
            foreach (var request in pending)
            {
                try { await ApplyJoinRequestAction(r, gid, request, action, null); }
                catch (GuildError) { /* upstream bulkActionJoinRequests: one bad row doesn't stop the batch */ }
            }
        }

        return Results.Json(form);
    }

    private static async Task<IResult> LookupEmail(GuildRequest r)
    {
        var body = await r.Body();
        bool verify = r.Http.Request.Path.Value!.TrimEnd('/').EndsWith("/verify-code", StringComparison.OrdinalIgnoreCase);
        if (verify) Only(body, "email", "guild_id", "code"); else Only(body, "email", "allow_multiple_guilds", "use_verification_code", "guild_id");
        if (!body.TryGetProperty("email", out var email)) throw GuildError.Invalid("email");
        string text = String(email, "email", 3, 254);
        if (!MailAddress.TryCreate(text, out var address) || !string.Equals(text, address.Address, StringComparison.Ordinal)) throw GuildError.Invalid("email");
        if (verify)
        {
            if (!body.TryGetProperty("code", out var code) || !body.TryGetProperty("guild_id", out var guild)) throw GuildError.Invalid("code and guild_id");
            String(code, "code", 1, 256); String(guild, "guild_id", 1, 32);
        }
        else
        {
            if (!body.TryGetProperty("allow_multiple_guilds", out var multiple) || !body.TryGetProperty("use_verification_code", out var use)) throw GuildError.Invalid("allow_multiple_guilds and use_verification_code");
            Bool(multiple, "allow_multiple_guilds"); Bool(use, "use_verification_code");
        }
        if (EmailProviders.Value.Contains(address.Host))
            return Results.Json(new { code = 50035, message = "Invalid Form Body", errors = new { name = new { _errors = new[] { new { code = "EMAIL_IS_UNOFFICIAL", message = "That looks like a personal email address. Please use your official student email." } } } } }, statusCode: 400);
        if (verify) throw new GuildError(501, 0, "Not implemented");
        return Results.Json(new { guilds_info = Array.Empty<object>(), has_matching_guild = false });
    }

    private static async Task<IResult> GuildProfile(GuildRequest r)
    {
        var ctx = EfGuildReads.Context(r);
        var g = await ctx.Guilds
            .Where(x => x.Id == r.Guild)
            .Select(x => new { x.Id, x.Name, x.Icon, x.MemberCount, x.Description, x.Banner, x.Features, x.PremiumSubscriptionCount, x.PremiumTier })
            .FirstOrDefaultAsync(r.Http.RequestAborted) ?? throw GuildError.Guild();
        var row = EfGuildReads.Row(
            ("id", (object?)g.Id), ("name", (object?)g.Name), ("icon", (object?)g.Icon),
            ("member_count", (object?)g.MemberCount), ("description", (object?)g.Description),
            ("banner", (object?)g.Banner), ("features", (object?)g.Features),
            ("premium_subscription_count", (object?)g.PremiumSubscriptionCount), ("premium_tier", (object?)g.PremiumTier));
        string name = (string)row["name"]!;
        return Results.Json(new { id = row["id"], name, icon_hash = row["icon"], member_count = row["member_count"], online_count = row["member_count"],
            description = row["description"] ?? "A Spacebar guild", brand_color_primary = "#FF00FF", banner_hash = (string?)null,
            game_application_ids = Array.Empty<string>(), game_activity = new Dictionary<string, object>(), tag = name[..Math.Min(name.Length, 4)].ToUpperInvariant(),
            badge = 0, badge_color_primary = "#FF00FF", badge_color_secondary = "#00FFFF", badge_hash = "", traits = Array.Empty<object>(), features = row["features"],
            visibility = 1, custom_banner_hash = row["banner"], premium_subscription_count = row["premium_subscription_count"] ?? 0, premium_tier = row["premium_tier"] ?? 0 });
    }

    private static async Task<IResult> WelcomeScreen(GuildRequest r)
    {
        long gid = r.Guild;
        bool patch = HttpMethods.IsPatch(r.Http.Request.Method);
        await r.Authority(gid, patch ? GuildPerm.Guild : 0);
        var raw = (!patch
            ? await EfGuildReads.WelcomeScreen(r, gid)
            : await r.Db.Scalar("SELECT welcome_screen FROM dbo.guilds WHERE id=@g", ("g", gid)) as string)
            ?? throw GuildError.Guild();
        var screen = JsonNode.Parse(raw)!.AsObject();
        if (!patch) return Results.Json(screen);
        var body = await r.Body();
        Only(body, "enabled", "description", "welcome_channels");
        if (body.TryGetProperty("enabled", out var e)) screen["enabled"] = Bool(e, "enabled");
        if (body.TryGetProperty("description", out var d)) screen["description"] = String(d, "description", 0, 1000);
        if (body.TryGetProperty("welcome_channels", out var channels))
        {
            if (channels.ValueKind != JsonValueKind.Array || channels.GetArrayLength() > 5) throw GuildError.Invalid("welcome_channels");
            var entries = new JsonArray();
            foreach (var item in channels.EnumerateArray())
            {
                Only(item, "channel_id", "description", "emoji_id", "emoji_name");
                if (!item.TryGetProperty("channel_id", out var id) || !item.TryGetProperty("description", out var desc)) throw GuildError.Invalid("welcome_channels");
                long channel = Id(id, "channel_id");
                if (await r.Db.Scalar("SELECT 1 FROM dbo.channels WHERE id=@c AND guild_id=@g", ("c", channel), ("g", gid)) == null) throw GuildError.Channel();
                var entry = new JsonObject { ["channel_id"] = Snow(channel), ["description"] = String(desc, "description", 0, 140) };
                if (item.TryGetProperty("emoji_id", out var emoji)) entry["emoji_id"] = emoji.ValueKind == JsonValueKind.Null ? null : Snow(Id(emoji, "emoji_id"));
                if (item.TryGetProperty("emoji_name", out var emojiName)) entry["emoji_name"] = emojiName.ValueKind == JsonValueKind.Null ? null : String(emojiName, "emoji_name", 0, 100);
                entries.Add(entry);
            }
            screen["welcome_channels"] = entries;
        }
        await r.Db.Write("UPDATE dbo.guilds SET welcome_screen=@s WHERE id=@g", ("s", screen.ToJsonString()), ("g", gid));
        return Results.Json(screen);
    }

    private static async Task<IResult> WidgetSettings(GuildRequest r)
    {
        long gid = r.Guild;
        if (!HttpMethods.IsPatch(r.Http.Request.Method))
        {
            // discord-oss widget.ts GET is route({}): any authenticated caller may read the
            // settings, only the guild has to exist (no membership probe).
            if (await r.Db.Scalar("SELECT 1 FROM dbo.guilds WHERE id=@g", ("g", gid)) == null) throw GuildError.Guild();
            return Results.Json(await EfGuildReads.WidgetSettings(r, gid));
        }
        await r.Authority(gid, GuildPerm.Guild);
        var body = await r.Body();
        Only(body, "enabled", "channel_id");
        var updates = new Dictionary<string, object?>();
        if (body.TryGetProperty("enabled", out var enabled)) updates["widget_enabled"] = Bool(enabled, "enabled");
        if (body.TryGetProperty("channel_id", out var channel))
        {
            long? id = channel.ValueKind == JsonValueKind.Null ? null : Id(channel, "channel_id");
            if (id != null && await r.Db.Scalar("SELECT 1 FROM dbo.channels WHERE id=@c AND guild_id=@g AND type NOT IN (10,11,12)", ("c", id), ("g", gid)) == null) throw GuildError.Channel();
            updates["widget_channel_id"] = id;
        }
        await r.Db.Update("guilds", updates, "id=@g", ("g", gid));
        // Upstream returns the final stored state, not the request body (channel_id coerced to null).
        // Read back on the request's own connection: the SERIALIZABLE transaction still holds the row.
        var stored = (await r.Db.Rows("SELECT widget_enabled AS enabled,widget_channel_id AS channel_id FROM dbo.guilds WHERE id=@g", ("g", gid))).Single();
        return Results.Json(stored);
    }

    private static async Task<GuildRow> PublicWidget(GuildRequest r, bool lockGuild = false)
    {
        string hint = lockGuild ? " WITH (UPDLOCK)" : "";
        var g = (await r.Db.Rows("SELECT id,name,widget_enabled,widget_channel_id,presence_count,features,icon FROM dbo.guilds" + hint + " WHERE id=@g", ("g", r.Guild))).SingleOrDefault() ?? throw GuildError.Guild();
        if (g["widget_enabled"] is not true) throw new GuildError(400, 50004, "Widget Disabled");
        return g;
    }

    // Upstream getUserPresences(): one presence per user, taken from their most visible session. Hidden
    // (invisible/offline) statuses are never published; only online/idle/dnd/testing count as online.
    private const string MemberPresence = """
        OUTER APPLY (SELECT TOP(1) s.status FROM dbo.sessions s WHERE s.user_id=m.id AND s.is_admin_session=0
            ORDER BY CASE s.status WHEN 'online' THEN 0 WHEN 'idle' THEN 1 WHEN 'dnd' THEN 2 WHEN 'testing' THEN 3 WHEN 'invisible' THEN 4 WHEN 'offline' THEN 5 ELSE 6 END,
                s.last_seen DESC) p
        """;
    private const int WidgetTtlSeconds = 300;
    private static readonly Dictionary<long, (Task<GuildRow> Data, DateTime Expiry, string Settings)> WidgetCache = new();
    private static readonly object WidgetCacheGate = new();

    private static async Task<IResult> WidgetJson(GuildRequest r)
    {
        long gid = r.Guild;
        var g = await PublicWidget(r, true);
        string settings = $"{g["widget_enabled"]}:{g["widget_channel_id"]}:{g["name"]}";
        Task<GuildRow> data;
        DateTime expiry;
        lock (WidgetCacheGate)
        {
            // discord-oss widget.json.ts: 5 minute per-guild cache, invalidated by the widget settings.
            if (!WidgetCache.TryGetValue(gid, out var cached) || cached.Expiry <= DateTime.UtcNow || cached.Settings != settings)
            {
                expiry = DateTime.UtcNow.AddSeconds(WidgetTtlSeconds);
                data = BuildWidget(r, g);
                WidgetCache[gid] = (data, expiry, settings);
            }
            else { data = cached.Data; expiry = cached.Expiry; }
        }
        GuildRow widget;
        try { widget = await data; }
        catch
        {
            lock (WidgetCacheGate) if (WidgetCache.TryGetValue(gid, out var current) && current.Data == data) WidgetCache.Remove(gid);
            throw;
        }
        // The header is the remaining TTL of the entry, not a fresh 300 seconds.
        int remaining = Math.Max(0, (int)(expiry - DateTime.UtcNow).TotalSeconds);
        r.Http.Response.Headers.CacheControl = $"public, max-age={remaining}, s-maxage={remaining}, immutable";
        return Results.Json(widget);
    }

    private static async Task<GuildRow> BuildWidget(GuildRequest r, GuildRow g)
    {
        long gid = r.Guild;
        var widget = new GuildRow { ["id"] = Snow(gid), ["name"] = g["name"] };
        if (g["widget_channel_id"] != null && !((JsonElement)g["features"]!).EnumerateArray().Any(x => x.GetString() == "INVITES_DISABLED"))
        {
            long cid = g.Id("widget_channel_id");
            if (await r.Db.Scalar("SELECT 1 FROM dbo.channels WHERE id=@c AND guild_id=@g", ("c", cid), ("g", gid)) == null) throw GuildError.Channel();
            var existing = await r.Db.Scalar("""
                SELECT TOP(1) code FROM dbo.invites WHERE guild_id=@g AND channel_id=@c AND inviter_id IS NULL AND
                flags=0 AND temporary=0 AND max_uses=0 AND expires_at>SYSUTCDATETIME() ORDER BY created_at DESC
                """, ("g", gid), ("c", cid)) as string;
            if (existing == null)
            {
                existing = RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", 6);
                await r.Db.Write("""
                    INSERT dbo.invites(code,temporary,uses,max_uses,max_age,created_at,expires_at,guild_id,channel_id,flags)
                    VALUES(@code,0,0,0,86400,SYSUTCDATETIME(),DATEADD(day,1,SYSUTCDATETIME()),@g,@c,0)
                    """, ("code", existing), ("g", gid), ("c", cid));
            }
            widget["instant_invite"] = existing;
        }
        var voices = await r.Db.Rows(ChannelSelect + " WHERE c.guild_id=@g AND c.type=2 AND o.position IS NOT NULL ORDER BY position,c.id", ("g", gid));
        var channels = new List<object>();
        if (ulong.TryParse((await r.Db.Scalar("SELECT permissions FROM dbo.roles WHERE guild_id=@g AND id=@g", ("g", gid)))?.ToString(), out ulong everyone))
        {
            foreach (var voice in voices)
            {
                const ulong connect = 1UL << 20;
                if (voice["permission_overwrites"] is JsonElement acl && acl.ValueKind != JsonValueKind.Array) continue;
                var permission = everyone;
                if (voice["permission_overwrites"] is JsonElement overwrites)
                foreach (var entry in overwrites.EnumerateArray())
                {
                    var rule = GuildOverwrite.Parse(entry);
                    if (rule.Type == 0 && rule.Id == Snow(gid)) permission = (permission & ~ulong.Parse(rule.Deny, CultureInfo.InvariantCulture)) | ulong.Parse(rule.Allow, CultureInfo.InvariantCulture);
                }
                if ((permission & (connect | GuildPerm.View)) == (connect | GuildPerm.View)) channels.Add(new { id = voice["id"], name = voice["name"] ?? "Unknown channel", position = voice["position"] });
            }
        }
        widget["channels"] = channels;
        var online = await r.Db.Rows("SELECT m.id,u.username,u.discriminator,m.avatar AS member_avatar,u.avatar,p.status FROM dbo.members m JOIN dbo.users u ON u.id=m.id " + MemberPresence +
            " WHERE m.guild_id=@g AND p.status IN ('online','idle','dnd','testing') ORDER BY m.id", ("g", gid));
        string cdn = r.Http.RequestServices.GetRequiredService<InstanceSettings>().Cdn;
        foreach (var m in online)
        {
            long uid = m.Id();
            // Upstream avatar index: Number((BigInt(id) >> 22n) % 6n) -- the snowflake timestamp, not the raw id.
            long index = (uid >> 22) % 6;
            m["avatar_url"] = m["member_avatar"] is string ma ? $"{cdn}/guilds/{gid}/users/{uid}/avatars/{ma}.png"
                : m["avatar"] is string avatar ? $"{cdn}/avatars/{uid}/{avatar}.png" : $"{cdn}/embed/avatars/{index}.png";
            m.Remove("member_avatar"); m["avatar"] = null;
        }
        if (online.Count > 100) online.RemoveRange(100, online.Count - 100);
        widget["members"] = online;
        widget["member_count"] = await r.Db.Scalar("SELECT COUNT(*) FROM dbo.members WHERE guild_id=@g", ("g", gid));
        widget["presence_count"] = g.Int("presence_count") is > 0 and var count ? count : online.Count;
        return widget;
    }

    private static async Task<int> OnlineCount(GuildRequest r)
    {
        var row = (await r.Db.Rows("SELECT COUNT(online.id) n FROM dbo.members m OUTER APPLY (SELECT TOP(1) s.user_id id FROM dbo.sessions s WHERE s.user_id=m.id AND s.is_admin_session=0 AND s.status IN ('online','idle','dnd','testing')) online WHERE m.guild_id=@g",
            ("g", r.Guild))).Single();
        return row.Int("n");
    }

    private static async Task<IResult> Shield(GuildRequest r)
    {
        await PublicWidget(r);
        int online = await OnlineCount(r);
        // badge-maker 6.0.0 / anafanafo 2.0.0: integer digits are equal-width in 11px Verdana.
        ReadOnlySpan<int> rightWidths = [55, 61, 69, 75, 83, 89, 95, 103, 109, 117];
        string count = online.ToString(CultureInfo.InvariantCulture);
        int right = rightWidths[count.Length - 1], textWidth = right - 10;
        // discord-oss shield.svg.ts: the label is the instance name (instanceName()), message "<n> online".
        // The badge template reserves a fixed 51px label slot (textLength 510 at scale .1), so a longer
        // name is ellipsised to fit exactly like upstream's PNG `fit()` helper does for the guild name.
        string label = FitShieldLabel(r.Http.RequestServices.GetRequiredService<InstanceSettings>().Name);
        var svg = GuildAsset("ShieldSvg").Replace("Spacebar", label, StringComparison.Ordinal)
            .Replace("{online}", count, StringComparison.Ordinal)
            .Replace("{width}", Snow(78 + right), StringComparison.Ordinal).Replace("{right}", Snow(right), StringComparison.Ordinal)
            .Replace("{x}", Snow(820 + 5 * textWidth), StringComparison.Ordinal).Replace("{textLength}", Snow(10 * textWidth), StringComparison.Ordinal)
            .Replace("{logo}", GuildAsset("WhiteLogo"), StringComparison.Ordinal);
        r.Http.Response.Headers.CacheControl = "public, max-age=300, s-maxage=300, immutable";
        return Results.Text(svg, "image/svg+xml; charset=utf-8");
    }

    private static async Task<IResult> WidgetPng(GuildRequest r)
    {
        var g = await PublicWidget(r);
        string style = r.Http.Request.Query["style"].ToString();
        if (style.Length == 0) style = "shield";
        if (style is not ("shield" or "banner1" or "banner2" or "banner3" or "banner4"))
            throw new GuildError(400, 0, "Value must be one of ('shield', 'banner1', 'banner2', 'banner3', 'banner4').");
        // discord-oss widget.png.ts renders from the same data the JSON widget uses: guild name and the
        // real online presence count (Guilds/GuildWidgetRenderer.cs). The guild icon comes from the CDN store.
        byte[]? icon = null;
        // dbo.guilds.icon is null for an icon-less guild, and a null column is absent from the row dictionary.
        if (g.TryGetValue("icon", out var iconValue) && iconValue is string iconHash && iconHash.Length > 0)
        {
            var services = r.Http.RequestServices;
            var store = new MediaStore(services.GetRequiredService<IConfiguration>(), services.GetRequiredService<IWebHostEnvironment>().ContentRootPath);
            await using var file = await store.OpenAsync($"icons/{r.Guild}/{iconHash}", false, r.Http.RequestAborted);
            if (file != null) icon = await MediaStore.ReadBounded(file, int.MaxValue, r.Http.RequestAborted);
        }
        byte[] png = GuildWidgetRenderer.Render(style, (string)g["name"]!, await OnlineCount(r), r.Http.RequestAborted, icon);
        r.Http.Response.Headers.CacheControl = "public, max-age=300";
        return Results.Bytes(png, "image/png");
    }

    // The shield's label slot is 51px wide in an ~8px sans face (about 6.3px per character); keep the
    // label XML-safe and ellipsise anything longer so the fixed-width badge never overflows.
    private static string FitShieldLabel(string name)
    {
        const int max = 8;
        string label = name.Length <= max ? name : name[..(max - 1)] + "…";
        return System.Security.SecurityElement.Escape(label);
    }
}
