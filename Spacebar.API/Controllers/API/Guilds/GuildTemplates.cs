// SPDX-License-Identifier: AGPL-3.0-or-later
// Adapted from Spacebar fb69198a src/api/routes/guilds/{templates,#guild_id/templates}.
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    private const string TemplateFields = "SELECT id,code,name,description,usage_count,creator_id,created_at,updated_at,source_guild_id,serialized_source_guild AS snapshot FROM dbo.templates";
    private static readonly HttpClient DiscordTemplates = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 1_048_576 };
    private static void MapTemplates(WebApplication app)
    {
        const string templates = GuildPath + "/templates";
        Map(app, "GET", templates, ListTemplates);
        Map(app, "POST", templates, ChangeTemplate);
        Map(app, "PATCH", templates + "/{code}", ChangeTemplate);
        Map(app, "PUT", templates + "/{code}", ChangeTemplate);
        Map(app, "DELETE", templates + "/{code}", ChangeTemplate);
        Map(app, "GET", "/api/guilds/templates/{code}", UseTemplate);
        Map(app, "POST", "/api/guilds/templates/{code}", UseTemplate);
        MapAnonymousTemplateRead(app);
    }

    private static GuildError UnknownTemplate() => new(404, 10057, "Unknown guild template");
    // discord-oss Template.toJSON(): no id, creator included, is_dirty is computed by the callers
    // (withDirty canonicalizes the stored snapshot against a fresh serialization of the guild).
    private static async Task<GuildRow> TemplateProjection(GuildRequest r, GuildRow row, bool anonymous = false)
    {
        string snapshot = (string)row["snapshot"]!;
        long source = row.Id("source_guild_id");
        row["serialized_source_guild"] = JsonSerializer.Deserialize<JsonElement>(snapshot);
        row.Remove("snapshot");
        row.Remove("id");
        row["creator"] = row["creator_id"] is string creator
            ? await EfAccountReads.User(r.Http, Convert.ToInt64(creator, System.Globalization.CultureInfo.InvariantCulture), false, r.Http.RequestAborted)
            : null;
        // is_dirty is documented as nullable; the anonymous read has no session to canonicalize
        // the source guild's live serialization against, so it stays null there.
        row["is_dirty"] = anonymous ? null : Canonical(await TemplateSnapshot(r, source)) != Canonical(snapshot);
        return row;
    }

    private static string Canonical(string json)
    {
        static JsonNode? Sort(JsonNode? node) => node switch
        {
            JsonObject obj => new JsonObject(obj.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Sort(p.Value)))),
            JsonArray array => new JsonArray(array.Select(Sort).ToArray()),
            _ => node?.DeepClone(),
        };
        return Sort(JsonNode.Parse(json))!.ToJsonString();
    }

    private static async Task<IResult> ListTemplates(GuildRequest r)
    {
        // discord-oss templates.ts: route({ permission: "MANAGE_GUILD" }).
        await r.Authority(r.Guild, GuildPerm.Guild);
        var rows = await r.Db.Rows(TemplateFields + " WHERE source_guild_id=@g ORDER BY id", ("g", r.Guild));
        var projected = new List<GuildRow>();
        foreach (var row in rows) projected.Add(await TemplateProjection(r, row));
        return Results.Json(projected);
    }

    private static async Task<string> TemplateSnapshot(GuildRequest r, long gid)
    {
        var guild = (await r.Db.Rows("""
            SELECT id,name,description,region,verification_level,default_message_notifications,explicit_content_filter,
              preferred_locale,afk_timeout,afk_channel_id,system_channel_id,system_channel_flags,rules_channel_id,icon FROM dbo.guilds WHERE id=@g
            """, ("g", gid))).Single();
        guild["roles"] = (await RoleRows(r, gid)).Where(role => !(bool)role["managed"]!).ToList();
        guild["channels"] = (await r.Db.Rows(ChannelSelect + " WHERE c.guild_id=@g AND c.type IN (0,2,4,5,13,15,16) ORDER BY position,c.id", ("g", gid)));
        return JsonSerializer.Serialize(guild);
    }

    private static async Task<IResult> ChangeTemplate(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Guild);
        bool create = HttpMethods.IsPost(r.Http.Request.Method);
        if (create && (!await Setting(r, "templates_enabled", true) || !await Setting(r, "templates_allowTemplateCreation", true))) throw GuildError.Denied();
        string code = create ? RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", 12) : r.Route("code");
        var key = new (string, object?)[] { ("g", gid), ("code", code) };
        const string where = " WHERE source_guild_id=@g AND code=@code";
        if (!create)
        {
            var old = (await r.Db.Rows(TemplateFields + where, key)).SingleOrDefault() ?? throw UnknownTemplate();
            if (HttpMethods.IsDelete(r.Http.Request.Method))
            {
                await r.Db.Write("DELETE FROM dbo.templates" + where, key);
                return Results.Json(await TemplateProjection(r, old));
            }
        }
        if (HttpMethods.IsPut(r.Http.Request.Method))
            await r.Db.Write("UPDATE dbo.templates SET serialized_source_guild=@snapshot,updated_at=SYSUTCDATETIME()" + where,
                ("snapshot", await TemplateSnapshot(r, gid)), ("g", gid), ("code", code));
        else
        {
            var body = await r.Body();
            Only(body, "name", "description");
            var fields = new Dictionary<string, object?>();
            if (body.TryGetProperty("name", out var name)) fields["name"] = String(name, "name", 1, 100);
            if (body.TryGetProperty("description", out var desc)) fields["description"] = desc.ValueKind == JsonValueKind.Null ? null : String(desc, "description", 0, 120);
            if (create)
            {
                if (!fields.ContainsKey("name")) throw GuildError.Invalid("name");
                if (await r.Db.Scalar("SELECT 1 FROM dbo.templates WITH(UPDLOCK,HOLDLOCK) WHERE source_guild_id=@g", ("g", gid)) != null) throw new GuildError(400, 30031, "Template already exists");
                await r.Db.Write("""
                    INSERT dbo.templates(id,code,name,description,usage_count,creator_id,created_at,updated_at,source_guild_id,serialized_source_guild)
                    VALUES(@id,@code,@n,@d,0,@u,SYSUTCDATETIME(),SYSUTCDATETIME(),@g,@s)
                    """, ("id", r.Next()), ("code", code), ("n", fields["name"]), ("d", fields.GetValueOrDefault("description")), ("u", r.User), ("g", gid), ("s", await TemplateSnapshot(r, gid)));
            }
            else
            {
                await r.Db.Update("templates", fields, "source_guild_id=@g AND code=@code", key);
                await r.Db.Write("UPDATE dbo.templates SET updated_at=SYSUTCDATETIME()" + where, key);
            }
        }
        return Results.Json(await TemplateProjection(r, (await r.Db.Rows(TemplateFields + where, key)).Single()));
    }

    private static async Task<JsonElement> ResolveTemplate(GuildRequest r, string code, bool anonymous = false)
    {
        if (!await Setting(r, "templates_enabled", true)) throw GuildError.Denied();
        if (code.StartsWith("discord:", StringComparison.Ordinal))
        {
            if (!await Setting(r, "templates_allowDiscordTemplates", true)) throw GuildError.Denied();
            string key = code[8..];
            if (key.Length is < 1 or > 128 || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))) throw UnknownTemplate();
            try
            {
                using var response = await DiscordTemplates.GetAsync("https://discord.com/api/v9/guilds/templates/" + key, r.Http.RequestAborted);
                if (response.StatusCode == HttpStatusCode.NotFound) throw UnknownTemplate();
                if (!response.IsSuccessStatusCode) throw new GuildError(502, 0, "Template provider unavailable");
                return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(r.Http.RequestAborted));
            }
            catch (HttpRequestException) { throw new GuildError(502, 0, "Template provider unavailable"); }
            catch (OperationCanceledException) when (!r.Http.RequestAborted.IsCancellationRequested) { throw new GuildError(502, 0, "Template provider timed out"); }
        }
        if (code.StartsWith("external:", StringComparison.Ordinal))
        {
            if (!await Setting(r, "templates_allowRaws", true)) throw GuildError.Denied();
            // The upstream GET returns the literal text, not a fetched URL.
            return JsonSerializer.SerializeToElement(code[9..]);
        }
        var row = (await r.Db.Rows(TemplateFields + " WHERE code=@code", ("code", code))).SingleOrDefault() ?? throw UnknownTemplate();
        return JsonSerializer.SerializeToElement(await TemplateProjection(r, row, anonymous));
    }

    private static async Task<IResult> UseTemplate(GuildRequest r)
    {
        string code = r.Route("code");
        var template = await ResolveTemplate(r, code);
        if (HttpMethods.IsGet(r.Http.Request.Method)) return Results.Json(template);
        var body = await r.Body();
        Only(body, "name", "icon");
        if (!body.TryGetProperty("name", out var name)) throw GuildError.Invalid("name");
        if (template.ValueKind == JsonValueKind.String) template = JsonSerializer.Deserialize<JsonElement>(template.GetString()!);
        if (template.ValueKind != JsonValueKind.Object || !template.TryGetProperty("serialized_source_guild", out var source) || source.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("serialized_source_guild");
        string? sourceId = template.TryGetProperty("source_guild_id", out var gid) ? gid.ToString() : source.TryGetProperty("id", out var old) ? old.ToString() : null;
        // GuildTemplateCreateSchema: name has minLength 2 (TemplateCreateSchema is the 1..100 one).
        var definition = new JsonObject { ["name"] = String(name, "name", 2, 100) };
        // templates/index.ts enforceNameAutomod({source:"guild_name"}). The native match covers the
        // instance slur policy; the action/log side of applyAutomodMatch is not modelled here.
        if (await NameBlocked(r, definition["name"]!.GetValue<string>()))
            return Results.Json(new
            {
                code = 50035, message = "Invalid Form Body",
                errors = new { name = new { _errors = new[] { new { code = "NAME_NOT_ALLOWED", message = "Choose a different name. This name is not allowed on this instance." } } } }
            }, statusCode: 400);
        if (body.TryGetProperty("icon", out var icon)) definition["icon"] = JsonNode.Parse(icon.GetRawText());
        if (source.TryGetProperty("region", out var region) && region.ValueKind == JsonValueKind.String) definition["region"] = region.GetString();
        var roles = new JsonArray();
        var roleIds = new HashSet<string> { "0" };
        if (source.TryGetProperty("roles", out var sourceRoles) && sourceRoles.ValueKind == JsonValueKind.Array)
        foreach (var role in sourceRoles.EnumerateArray())
        {
            if (role.TryGetProperty("managed", out var managed) && managed.ValueKind == JsonValueKind.True) continue;
            var copy = Pick(role, "id", "name", "permissions", "color", "colors", "hoist", "mentionable", "unicode_emoji", "position");
            if (copy["id"]?.ToString() == sourceId || copy["name"]?.ToString() == "@everyone") copy["id"] = "0";
            if (copy["id"] is JsonValue roleId) roleIds.Add(roleId.ToString());
            roles.Add(copy);
        }
        definition["roles"] = roles;
        var channels = new JsonArray();
        if (source.TryGetProperty("channels", out var sourceChannels) && sourceChannels.ValueKind == JsonValueKind.Array)
        foreach (var ch in sourceChannels.EnumerateArray())
        {
            if (!ch.TryGetProperty("type", out var type) || type.GetInt32() is not (0 or 2 or 4 or 5 or 13 or 15 or 16)) continue;
            var copy = Pick(ch, "id", "type", "name", "position", "parent_id", "topic", "bitrate", "user_limit", "nsfw", "rate_limit_per_user", "default_auto_archive_duration", "flags");
            if (copy["position"] is JsonValue pos && pos.TryGetValue<int>(out var number) && number < 0) copy.Remove("position");
            var acl = new JsonArray();
            if (ch.TryGetProperty("permission_overwrites", out var entries) && entries.ValueKind == JsonValueKind.Array)
            foreach (var entry in entries.EnumerateArray())
            {
                var id = entry.GetProperty("id").ToString();
                if (id == sourceId) id = "0";
                if (entry.GetProperty("type").GetInt32() != 0 || !roleIds.Contains(id)) continue;
                var overwrite = Pick(entry, "type", "allow", "deny"); overwrite["id"] = id; acl.Add(overwrite);
            }
            copy["permission_overwrites"] = acl;
            channels.Add(copy);
        }
        definition["channels"] = channels;
        foreach (string key in new[] { "system_channel_id", "rules_channel_id" })
            if (source.TryGetProperty(key, out var channelId) && channelId.ValueKind != JsonValueKind.Null) definition[key] = channelId.ToString();
        var created = await CreateGuildFrom(r, JsonSerializer.SerializeToElement(definition));
        // discord-oss utility/guildTemplates.ts applyTemplateSettings: the server-wide settings a template
        // carries, which Guild.createGuild leaves at the instance defaults.
        var settings = new Dictionary<string, object?>();
        foreach (string key in new[] { "verification_level", "default_message_notifications", "explicit_content_filter", "afk_timeout", "system_channel_flags" })
            if (source.TryGetProperty(key, out var number) && number.ValueKind == JsonValueKind.Number && number.TryGetInt32(out var value)) settings[key] = value;
        if (source.TryGetProperty("preferred_locale", out var locale) && locale.ValueKind == JsonValueKind.String && locale.GetString() is { Length: > 0 } preferred) settings["preferred_locale"] = preferred;
        if (source.TryGetProperty("description", out var description) && description.ValueKind == JsonValueKind.String && description.GetString() is { Length: > 0 } text) settings["description"] = text;
        if (settings.Count > 0) await r.Db.Update("guilds", settings, "id=@g", ("g", created.Id()));
        // Re-read so the response reflects the applied settings; CreateGuildFrom already emitted the
        // GUILD_MEMBER_ADD / GUILD_CREATE pair, so this projection emits nothing.
        created = await LoadGuild(r, created.Id(), true);
        var hydratedChannels = await VisibleChannels(r, created.Id());
        created["channels"] = hydratedChannels.Where(x => x.Int("type") is not (10 or 11 or 12)).ToList();
        created["threads"] = hydratedChannels.Where(x => x.Int("type") is 10 or 11 or 12).ToList();
        created["members"] = new[] { await MemberRow(r, created.Id(), r.User) };
        if (!code.Contains(':')) await r.Db.Write("UPDATE dbo.templates SET usage_count=COALESCE(usage_count,0)+1 WHERE code=@code", ("code", code));
        return Results.Json(created, statusCode: 201);
    }

    // discord-oss instanceAutomod.ts instanceAutomodMatch + SlurMatcher.ts matchAutomod for a
    // guild name, then applyAutomodMatch's ledger/account effects. The slur matcher stays the
    // shared InstanceAutomod port; word lists are matched here with the same folding and
    // wildcard/leet term patterns.
    private static async Task<bool> NameBlocked(GuildRequest r, string name)
    {
        if (await r.Db.Scalar("SELECT settings FROM dbo.instance_automod_config WHERE id=1") is not string json || json.Length == 0) return false;
        JsonElement root;
        try { using var document = JsonDocument.Parse(json); root = document.RootElement.Clone(); }
        catch (JsonException) { return false; }

        var slurs = root.TryGetProperty("slurs", out var value) && value.ValueKind == JsonValueKind.Object ? value : default;
        bool slursEnabled = !(slurs.ValueKind == JsonValueKind.Object && slurs.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False);
        bool softA = slurs.ValueKind == JsonValueKind.Object && slurs.TryGetProperty("includeSoftA", out var flag) && flag.ValueKind == JsonValueKind.True;
        string[] allow = StringArray(root, "allowList");
        var match = MatchAutomod(name, slursEnabled, softA, allow, root);
        if (match is null) return false;
        return await ApplyAutomodMatch(r, match, name, root, slurs);
    }

    private sealed record AutomodMatch(string Rule, string Matched, string? Term = null,
        string? ListId = null, string? ListName = null, string? ListAction = null, int? ListSuspendDays = null);

    private sealed record AutomodWordList(string? Id, string? Name, string[] Terms, string? Action, int? SuspendDays);

    private static string[] StringArray(JsonElement node, string name) =>
        node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray() : [];

    private static bool PolicyFlag(JsonElement root, string key, string name, bool fallback)
    {
        if (!root.TryGetProperty("Policies", out var policies) || policies.ValueKind != JsonValueKind.Object) return fallback;
        if (!policies.TryGetProperty(key, out var node) || node.ValueKind != JsonValueKind.Object) return fallback;
        return node.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback;
    }

    private static bool PolicyEnabled(JsonElement root, string key, bool fallback) => PolicyFlag(root, key, "enabled", fallback);

    private static IEnumerable<AutomodWordList> WordLists(JsonElement root)
    {
        if (!root.TryGetProperty("wordLists", out var lists) || lists.ValueKind != JsonValueKind.Array) yield break;
        foreach (var list in lists.EnumerateArray())
        {
            if (list.ValueKind != JsonValueKind.Object) continue;
            string[] terms = StringArray(list, "terms");
            yield return new AutomodWordList(
                list.TryGetProperty("id", out var id) ? id.ToString() : null,
                list.TryGetProperty("name", out var listName) ? listName.ToString() : null,
                terms,
                list.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.String ? action.GetString() : null,
                list.TryGetProperty("suspendDays", out var days) && days.TryGetInt32(out var suspendDays) ? suspendDays : null);
        }
    }

    // SlurMatcher.ts matchAutomod: slurs first, then every configured word list.
    private static AutomodMatch? MatchAutomod(string text, bool slursEnabled, bool softA, string[] allowList, JsonElement root)
    {
        if (slursEnabled)
        {
            bool hard = InstanceAutomod.MatchesSlur(text, allowList, false);
            if (hard || (softA && InstanceAutomod.MatchesSlur(text, allowList, true)))
                return new AutomodMatch(hard ? InstanceAutomod.RuleHardR : InstanceAutomod.RuleSoftA, text);
        }
        if (!PolicyEnabled(root, "wordLists", true)) return null;
        foreach (var list in WordLists(root))
        {
            var found = FindTerm(text, list.Terms, allowList);
            if (found is { } hit) return new AutomodMatch("word", hit.Matched, hit.Term, list.Id, list.Name, list.Action, list.SuspendDays);
        }
        return null;
    }

    private const string TermSeparator = @"[^\p{L}\p{N}]{0,4}";
    private static string RepeatedLetter(string letter) => letter + "(?:" + TermSeparator + letter + ")*";
    private static readonly Dictionary<char, string> TermLeet = new()
    {
        ['a'] = "[a4@]", ['b'] = "[b8]", ['e'] = "[e3]", ['g'] = "[g69]", ['i'] = "[i1!|l]",
        ['l'] = "[l1|]", ['o'] = "[o0]", ['s'] = "[s5$]", ['t'] = "[t7+]", ['z'] = "[z2]",
    };

    // SlurMatcher.ts foldForMatching (the pieces a word-list term needs): NFKC, lower case,
    // marks/format characters dropped, and a run of three or more collapsed to two.
    private static string FoldTerm(string text)
    {
        var decomposed = text.Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormD);
        var builder = new System.Text.StringBuilder(decomposed.Length);
        foreach (var rune in decomposed.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark
                or System.Globalization.UnicodeCategory.EnclosingMark or System.Globalization.UnicodeCategory.Format) continue;
            builder.Append(rune.ToString());
        }
        return Regex.Replace(builder.ToString(), @"(.)\1{2,}", "$1$1");
    }

    // SlurMatcher.ts termPattern: leading/trailing * are wildcards, every letter becomes a
    // repeated leet class separated by up to four non-alphanumerics, and the whole term is
    // bounded unless the corresponding side is a wildcard.
    private static Regex? TermPattern(string term)
    {
        bool prefix = term.StartsWith('*');
        bool suffix = term.EndsWith('*') && term.Length > 1;
        string folded = FoldTerm(term.Trim('*').Trim());
        char[] letters = folded.Where(char.IsLetterOrDigit).ToArray();
        if (letters.Length == 0 || letters.Length > 64) return null;
        string body = string.Join(TermSeparator, letters.Select(letter =>
            RepeatedLetter(TermLeet.TryGetValue(letter, out var leet) ? leet : Regex.Escape(letter.ToString()))));
        string pattern = (prefix ? "" : @"(?<![\p{L}\p{N}])") + body + (suffix ? "" : @"(?![\p{L}\p{N}])");
        return new Regex(pattern, RegexOptions.CultureInvariant);
    }

    private static string WithoutAllowed(string folded, string[] allowList)
    {
        foreach (string entry in allowList)
        {
            string allowed = FoldTerm(entry.Trim());
            if (allowed.Length >= 2) folded = folded.Replace(allowed, new string(' ', allowed.Length), StringComparison.Ordinal);
        }
        return folded;
    }

    private static string SurroundingToken(string folded, Match match)
    {
        string before = Regex.Match(folded[..match.Index], @"[\p{L}\p{N}]*$").Value;
        string after = Regex.Match(folded[(match.Index + match.Length)..], @"^[\p{L}\p{N}]*").Value;
        return (before + match.Value + after).Trim();
    }

    private static (string Term, string Matched)? FindTerm(string text, IReadOnlyList<string> terms, string[] allowList)
    {
        if (terms.Count == 0) return null;
        string folded = WithoutAllowed(FoldTerm(text), allowList);
        foreach (string term in terms)
        {
            var match = TermPattern(term)?.Match(folded);
            if (match is { Success: true }) return (term, SurroundingToken(folded, match));
        }
        return null;
    }

    // Automod.ts matchPlan + applyAutomodMatch, limited to the effects this port stores. A name
    // is refused with "block" unless the policy is a dry run or logs only; a slur whose action is
    // suspend (the default) also suspends the account, exactly like the native verified-report path.
    private static async Task<bool> ApplyAutomodMatch(GuildRequest r, AutomodMatch match, string text, JsonElement root, JsonElement slurs)
    {
        bool isWord = match.Rule == "word";
        string key = isWord ? "wordLists" : "slurs";
        int slurDays = slurs.ValueKind == JsonValueKind.Object && slurs.TryGetProperty("suspendDays", out var slurDaysNode) && slurDaysNode.TryGetInt32(out var configuredDays) ? configuredDays : 7;
        string slurAction = slurs.ValueKind == JsonValueKind.Object && slurs.TryGetProperty("action", out var slurActionNode) && slurActionNode.ValueKind == JsonValueKind.String ? slurActionNode.GetString()! : InstanceAutomod.ActionSuspend;
        string planned = isWord
            ? match.ListAction is null or "name" ? InstanceAutomod.ActionDelete : match.ListAction
            : slurAction;
        int days = isWord ? match.ListSuspendDays ?? slurDays : slurDays;
        bool dryRun = PolicyFlag(root, key, "dryRun", false);
        // Template use has no guild route value (upstream passes guild_id undefined).
        long? guildId = r.Http.Request.RouteValues.ContainsKey("guildId") ? r.Guild : null;

        string action;
        string? wouldAction = null;
        DateTime? suspendedUntil = null;
        if (planned == InstanceAutomod.ActionLog || dryRun)
        {
            action = InstanceAutomod.ActionLog;
            if (dryRun && planned != InstanceAutomod.ActionLog) wouldAction = planned;
        }
        else
        {
            action = "block";
            if (planned == InstanceAutomod.ActionSuspend)
            {
                int clamped = Math.Clamp(days, 1, 365);
                await r.Db.Write("""
                    MERGE dbo.automod_user_state AS target USING (SELECT @id AS user_id) AS source ON target.user_id = source.user_id
                    WHEN MATCHED THEN UPDATE SET suspended_until = DATEADD(DAY, @days, SYSUTCDATETIME()), updated_at = SYSUTCDATETIME()
                    WHEN NOT MATCHED THEN INSERT (user_id, suspended_until) VALUES (@id, DATEADD(DAY, @days, SYSUTCDATETIME()));
                    """, ("id", r.User), ("days", clamped));
                suspendedUntil = DateTime.UtcNow.AddDays(clamped);
                action = InstanceAutomod.ActionSuspend;
            }
            else if (planned == InstanceAutomod.ActionDisable)
            {
                await r.Db.Write("UPDATE dbo.users SET disabled = 1 WHERE id = @id", ("id", r.User));
                action = InstanceAutomod.ActionDisable;
            }
            else if (planned == InstanceAutomod.ActionHold)
            {
                await r.Db.Write("""
                    MERGE dbo.automod_user_state AS target USING (SELECT @id AS user_id) AS source ON target.user_id = source.user_id
                    WHEN MATCHED THEN UPDATE SET join_status = N'pending', updated_at = SYSUTCDATETIME()
                    WHEN NOT MATCHED THEN INSERT (user_id, join_status) VALUES (@id, N'pending');
                    """, ("id", r.User));
                action = InstanceAutomod.ActionHold;
            }
            else if (planned == InstanceAutomod.ActionTimeout && guildId is long timeoutGuild)
            {
                await r.Db.Write("UPDATE dbo.members SET communication_disabled_until = DATEADD(MINUTE, 60, SYSUTCDATETIME()) WHERE id = @id AND guild_id = @guild",
                    ("id", r.User), ("guild", timeoutGuild));
                action = InstanceAutomod.ActionTimeout;
            }
        }

        await r.Db.Write("""
            INSERT dbo.instance_automod_log
                (id, user_id, guild_id, [rule], action, would_action, source, matched_content, list_id, list_name, term, excerpt, suspended_until, created_at)
            VALUES (@id, @user, @guild, @rule, @action, @would, N'guild_name', @content, @listId, @listName, @term, @excerpt, @suspended, SYSUTCDATETIME())
            """, ("id", r.Next()), ("user", r.User), ("guild", (object?)guildId ?? DBNull.Value), ("rule", match.Rule), ("action", action),
            ("would", (object?)wouldAction ?? DBNull.Value), ("content", text.Length > 500 ? text[..500] : text),
            ("listId", (object?)match.ListId ?? DBNull.Value), ("listName", (object?)match.ListName ?? DBNull.Value),
            ("term", (object?)match.Term ?? DBNull.Value), ("excerpt", text.Length > 500 ? text[..500] : text),
            ("suspended", (object?)suspendedUntil ?? DBNull.Value));
        return action != InstanceAutomod.ActionLog;
    }

    private static JsonObject Pick(JsonElement row, params string[] keys)
    {
        if (row.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("template entry");
        var result = new JsonObject();
        foreach (var key in keys)
            if (row.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null) result[key] = JsonNode.Parse(value.GetRawText());
        return result;
    }

    // Anonymous read of GET /api/guilds/templates/{code}: the RouteHeader carries
    // `unauthenticated`, the official OpenAPI security is [{}, BotToken], and OperationRoutes
    // already rate-limits it as an anonymous bucket, but the shared Map() helper always resolves
    // a session first. This middleware answers only anonymous GETs of that exact route and leaves
    // every other request to the authenticated endpoint, so no route is registered twice.
    private const string TemplateReadPath = "/api/guilds/templates";

    private static void MapAnonymousTemplateRead(WebApplication app) => app.Use(async (context, next) =>
    {
        if (HttpMethods.IsGet(context.Request.Method)
            && string.IsNullOrEmpty(context.Request.Headers.Authorization)
            && context.Request.Path.StartsWithSegments(TemplateReadPath, out var remainder)
            && remainder.Value?.Trim('/') is { Length: > 0 } code
            && !code.Contains('/'))
        {
            await GetAnonymousTemplate(context, code);
            return;
        }
        await next(context);
    });

    private static async Task GetAnonymousTemplate(HttpContext http, string code)
    {
        var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
        await using var db = await database.OpenAsync(http.RequestAborted);
        var request = new GuildRequest(http, new GuildStore(db, null, http.RequestAborted), 0L,
            http.RequestServices.GetRequiredService<SpacebarSnowflake>());
        try
        {
            await Results.Json(await ResolveTemplate(request, code, anonymous: true)).ExecuteAsync(http);
        }
        catch (GuildError error) { await error.Result.ExecuteAsync(http); }
        catch (JsonException) { await GuildError.Invalid("JSON").Result.ExecuteAsync(http); }
    }

}
