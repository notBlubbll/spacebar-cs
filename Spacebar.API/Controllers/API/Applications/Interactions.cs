// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    private const ulong UseCommands = 1UL << 31, Send = 1UL << 11, SendInThreads = 1UL << 38;
    private sealed record InteractionContext(long App, long Bot, long Actor, long Channel, long? Guild, GuildRow Room, ulong ActorBits, ulong BotBits);
    private static async Task<InteractionContext> InteractionAccess(Request r, long actor, long appId, long channel, long? guild)
    {
        var app = await FindApp(r, appId);
        if (app["bot_user_id"] == null) throw BotAbsent();
        long bot = app.Id("bot_user_id");
        if (!await EfApplicationReads.UserUsable(r.Http, bot, true, r.Ct) ||
            !await EfApplicationReads.UserUsable(r.Http, actor, false, r.Ct)) throw GuildError.Denied();
        var room = await EfApplicationReads.InteractionRoomRow(r.Http, channel, r.Ct);
        long? actualGuild = room["guild_id"] == null ? null : room.Id("guild_id");
        if (actualGuild != guild || room.Int("type") is not (0 or 1 or 2 or 5 or 10 or 11 or 12)) throw GuildError.Channel();
        var actorBits = await ChannelAccess.BitsAsync(r.Db, actor, channel);
        var botBits = await ChannelAccess.BitsAsync(r.Db, bot, channel);
        ulong required = GuildPerm.View | (guild != null ? UseCommands : 0UL);
        if ((actorBits & required) != required || (botBits & GuildPerm.View) == 0) throw GuildError.Denied();
        return new(appId, bot, actor, channel, guild, room, actorBits, botBits);
    }

    private static async Task<GuildRow> InvocableCommand(Request r, InteractionContext c, long id)
    {
        await using var commands = EfApplicationReads.Bound(r.Connection, r.Transaction);
        var found = await commands.ApplicationCommands.AsNoTracking().FirstOrDefaultAsync(cmd => cmd.ApplicationId == c.App && cmd.Id == id && (cmd.GuildId == null || cmd.GuildId == c.Guild), r.Ct);
        var cmd = found == null ? throw new GuildError(404, 10063, "Unknown application command") : EfApplicationReads.CommandRow(found);
        ParseColumns(cmd,"contexts","options","permissions","integration_types");
        bool guild = c.Guild != null;
        if (!guild && cmd["dm_permission"] is false || cmd["contexts"] is JsonElement contexts && !contexts.EnumerateArray().Any(x => x.GetInt32() == (guild ? 0 : 1))) throw GuildError.Denied();
        if (guild && cmd["integration_types"] is JsonElement types && !types.EnumerateArray().Any(x => x.GetInt32() == 0)) throw GuildError.Denied();
        if (cmd["nsfw"] is true && (c.Room["nsfw"] is not true || !await EfApplicationReads.NsfwAllowed(r.Http, c.Actor, r.Ct))) throw GuildError.Denied();
        if (guild && (c.ActorBits & GuildPerm.Admin) == 0)
        {
            // e9d908f interactions/index.ts:162-175: the permission-overwrite table decides access
            // first (a deny wins), and default_member_permissions is only consulted when no
            // overwrite gave an explicit decision. Upstream never reads the imported permissions
            // column when invoking a command, so the old blanket denial is gone.
            var access = await CanUseCommand(r, cmd, c);
            if (!access.Allowed) throw GuildError.Denied();
            if (!access.Explicit && cmd["default_member_permissions"] is string p && (!ulong.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var bits) || bits == 0 || (c.ActorBits & bits) != bits)) throw GuildError.Denied();
        }
        return cmd;
    }

    // e9d908f canUseCommand (ApplicationCommands.ts:227): resolve the overwrite table for this
    // command. The application-wide row (id = application id) applies first and the command's own
    // row (id = command id) overrides the same type:id pair. A channel overwrite (type 3) matches
    // the channel id or the all-channels sentinel (guild id - 1); type 2 is the viewing user; type 1
    // is a role, and the guild-id role row is @everyone. An explicit user/role decision wins, then
    // @everyone, otherwise the command is allowed.
    private static async Task<(bool Allowed, bool Explicit)> CanUseCommand(Request r, GuildRow cmd, InteractionContext c)
    {
        await using var overwritesEf = EfApplicationReads.Bound(r.Connection, r.Transaction);
        long commandId = cmd.Id();
        var rows = (await overwritesEf.ApplicationCommandPermissions.AsNoTracking()
            .Where(p => p.GuildId == c.Guild && (p.Id == commandId || p.Id == c.App))
            .Select(p => new { p.Id, p.Permissions }).ToListAsync(r.Ct))
            .Select(p => EfGuildReads.Row(("id", (object?)p.Id), ("permissions", (object?)p.Permissions))).ToList();
        if (rows.Count == 0) return (true, false);
        var overwrites = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var row in rows.OrderBy(row => row.Id() == c.App ? 0 : 1))
        {
            if (row["permissions"] is not string json) continue;
            var list = JsonSerializer.Deserialize<JsonElement>(json);
            if (list.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!item.TryGetProperty("type", out var kind) || !kind.TryGetInt32(out int type) || type is < 1 or > 3) continue;
                if (!item.TryGetProperty("permission", out var allow) || allow.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) continue;
                if (!item.TryGetProperty("id", out var target)) continue;
                string id = target.ValueKind == JsonValueKind.String ? target.GetString()! : target.ValueKind == JsonValueKind.Number ? target.GetRawText() : "";
                if (id.Length != 0) overwrites[$"{type}:{id}"] = allow.GetBoolean();
            }
        }
        bool? channel = overwrites.TryGetValue($"3:{c.Channel}", out var here) ? here
            : overwrites.TryGetValue($"3:{c.Guild!.Value - 1}", out var everywhere) ? everywhere : null;
        bool? user = overwrites.TryGetValue($"2:{c.Actor}", out var mine) ? mine : null;
        var member = await InteractionMember(r, c.Guild.Value, c.Actor);
        var roles = member["roles"] is object[] assigned ? assigned.OfType<string>().ToHashSet(StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
        var granted = overwrites.Where(x => x.Key.StartsWith("1:", StringComparison.Ordinal) && x.Key != $"1:{c.Guild}" && roles.Contains(x.Key[2..]))
            .Select(x => x.Value).ToList();
        bool? decided = user ?? (granted.Count > 0 ? granted.Any(x => x) : null);
        bool memberAllow = decided ?? (overwrites.TryGetValue($"1:{c.Guild}", out var everyone) ? everyone : true);
        return ((channel ?? true) && memberAllow, decided == true);
    }

    private static async Task<GuildRow> InteractionMember(Request r, long guild, long user)
    {
        // EF reads the members probe (pre-write in every call path); the dbo.member_roles
        // probe has no entity and stays raw.
        var member = await EfApplicationReads.InteractionMemberRow(r.Http, guild, user, r.Ct) ?? throw GuildError.NotMember();
        member["roles"] = (await r.Db.Rows("SELECT mr.role_id FROM dbo.member_roles mr JOIN dbo.roles role ON role.id=mr.role_id WHERE mr.[index]=@i AND role.guild_id=@g ORDER BY mr.role_id", ("i", member["index"]), ("g", guild))).Select(x => x["role_id"]).ToArray();
        member.Remove("index");
        return member;
    }

    private static async Task<GuildRow> InteractionMessage(Request r, InteractionContext c, long id, bool owned)
    {
        if ((c.ActorBits & GuildPerm.History) == 0 || (c.BotBits & GuildPerm.History) == 0) throw GuildError.Denied();
        var row = (await r.Db.Rows($"""
            SELECT {MessageFields} FROM dbo.messages WHERE id=@id AND channel_id=@c AND (guild_id=@g OR guild_id IS NULL AND @g IS NULL)
            AND ((flags & 64)=0 OR application_id=@app AND JSON_VALUE(interaction_metadata,'$.user_id')=@actor)
            AND (@owned=0 OR (author_id=@bot AND (application_id IS NULL OR application_id=@app)) OR
                 (application_id=@app AND webhook_id IN (SELECT id FROM dbo.webhooks WHERE application_id=@app)))
            """, ("id", id), ("c", c.Channel), ("g", c.Guild), ("app", c.App), ("actor", Snow(c.Actor)), ("bot", c.Bot), ("owned", owned))).SingleOrDefault() ?? throw new GuildError(404, 10008, "Unknown Message");
        var hook = row["webhook_id"] == null ? null : await ReadHook(r, row.Id("webhook_id"));
        return await ProjectMessage(r, row, hook);
    }

    private static async Task<IResult> StartInteraction(Request r, InteractionRegistry registry)
    {
        var body = await r.Body();
        InteractionRequestErrors(body);
        GuildInput.Only(body,"type","application_id","guild_id","channel_id","message_id","message_flags","session_id","data","files","nonce","analytics_location","section_name","source");
        var type = body.TryGetProperty("type", out var t) ? GuildInput.Number(t,"type",1,5) : throw GuildError.Invalid("type");
        long? guild = body.TryGetProperty("guild_id", out var g) && g.ValueKind != JsonValueKind.Null ? GuildInput.Id(g,"guild_id") : null;
        long? message = body.TryGetProperty("message_id", out var m) ? GuildInput.Id(m,"message_id") : null;
        string? nonce = body.TryGetProperty("nonce", out var n) ? GuildInput.String(n,"nonce",0,128) : null;
        string? sessionId = body.TryGetProperty("session_id", out var sessionValue) && sessionValue.ValueKind == JsonValueKind.String ? sessionValue.GetString() : null;
        var scope = await InteractionAccess(r, r.User, GuildInput.Id(RequiredText(body,"application_id",1,20),"application_id"), GuildInput.Id(RequiredText(body,"channel_id",1,20),"channel_id"), guild);
        var data = body.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : JsonSerializer.SerializeToElement(new { });
        if (body.TryGetProperty("files", out var files) && (files.ValueKind != JsonValueKind.Array || files.GetArrayLength() != 0)) throw Unsupported("Interaction file uploads");
        var id = r.Next();
        var payload = new Dictionary<string,object?> { ["id"]=Snow(id), ["type"]=type, ["version"]=1, ["application_id"]=Snow(scope.App), ["channel_id"]=Snow(scope.Channel), ["channel"]=scope.Room,
            ["app_permissions"]=scope.BotBits.ToString(CultureInfo.InvariantCulture), ["entitlements"]=Array.Empty<object>(), ["context"]=guild != null ? 0 : 1,
            ["authorizing_integration_owners"]=new Dictionary<string,string>{ [guild != null ? "0" : "1"] = Snow(guild ?? r.User) }, ["attachment_size_limit"] = await r.Setting("cdn_maxAttachmentSize",25*1024*1024) };
        string name = ""; long? command = null; int commandType = 0; int focusedType = 0;
        if (type == 2)
        {
            command = GuildInput.Id(RequiredText(data,"id",1,20),"command.id");
            var cmd = await InvocableCommand(r, scope, command.Value);
            name = (string)cmd["name"]!; commandType = cmd.Int("type");
            if (message != null || data.TryGetProperty("name",out var nm) && GuildInput.String(nm,"name",1,256) != name ||
                data.TryGetProperty("type",out var k) && GuildInput.Number(k,"data.type",1,4) != commandType ||
                data.TryGetProperty("version",out var version) && GuildInput.Id(version,"version") != cmd.Id("version")) throw GuildError.Invalid("Command does not match its registered definition");
            payload["data"] = await InvocationData(r, scope, data, cmd);
        }
        else if (type == 3)
        {
            if (message == null) throw GuildError.Invalid("message_id");
            var source = await InteractionMessage(r, scope, message.Value, true);
            var custom = RequiredText(data,"custom_id",1,100);
            // Buttons and selects are 2-8. Menu actions (26) are interactive targets too; link actions are not.
            if (!data.TryGetProperty("component_type", out var v)) throw GuildError.Invalid("component_type");
            int componentType = v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var parsed) && (parsed is >= 2 and <= 8 || parsed == 26)
                ? parsed : throw GuildError.Invalid("component_type");
            if (source["components"] is not JsonElement components || FindComponent(components,custom,componentType) is not JsonElement registered) throw GuildError.Invalid("Component does not belong to this message");
            var component = new Dictionary<string,object?> { ["custom_id"]=custom, ["component_type"]=componentType };
            if (data.TryGetProperty("values",out var values))
            {
                // e9d908f interactions/index.ts:228-247: a menu action (26) never accepts select values,
                // a button (2) is exempt from every values branch, and every other interactive component
                // runs the bounds check (min/max, uniqueness, offered options for string selects).
                if (componentType == 26) throw GuildError.Invalid("values");
                if (componentType != 2)
                {
                    if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength()>25 || values.EnumerateArray().Any(x=>x.ValueKind!=JsonValueKind.String || x.GetString()!.Length>100)) throw GuildError.Invalid("values");
                    int min = registered.TryGetProperty("min_values",out var low) ? GuildInput.Number(low,"min_values",0,25) : 1;
                    int max = registered.TryGetProperty("max_values",out var high) ? GuildInput.Number(high,"max_values",1,25) : 1;
                    if (values.GetArrayLength()<min || values.GetArrayLength()>max || values.EnumerateArray().Select(v=>v.GetString()).Distinct().Count()!=values.GetArrayLength()) throw GuildError.Invalid("values");
                    if (componentType == 3 && (!registered.TryGetProperty("options",out var options) || options.ValueKind!=JsonValueKind.Array ||
                        values.EnumerateArray().Any(v=>!options.EnumerateArray().Any(o=>o.ValueKind==JsonValueKind.Object && o.TryGetProperty("value",out var choice) && JsonElement.DeepEquals(v,choice))))) throw GuildError.Invalid("Unknown select option");
                    if (componentType >= 5)
                    {
                        var mapped = componentType switch { 5=>6,6=>8,7=>9,8=>7,_=>throw GuildError.Invalid("component_type") };
                        var resolved = new ResolvedOptions();
                        foreach (var selected in values.EnumerateArray()) await ResolveOption(r,scope,mapped,GuildInput.Id(selected,"values"),resolved);
                        component["resolved"] = resolved;
                    }
                    component["values"]=values;
                }
            }
            else if (componentType is not (2 or 26)) throw GuildError.Invalid("values");
            name = custom; commandType = componentType;
            payload["data"] = component; payload["message"] = source;
        }
        else if (type == 4)
        {
            // Autocomplete: same command resolution/permission path as a command, but the client is
            // not told; only the application receives the interaction (interactions/index.ts).
            command = GuildInput.Id(RequiredText(data,"id",1,20),"command.id");
            var cmd = await InvocableCommand(r, scope, command.Value);
            name = (string)cmd["name"]!; commandType = cmd.Int("type");
            focusedType = AutocompleteFocusedType(data);
            payload["data"] = await AutocompleteData(r, scope, data, cmd);
        }
        else if (type == 5)
        {
            // Modal submit: data.id references the modal interaction a type-9 callback created.
            var triggeringId = GuildInput.Id(RequiredText(data,"id",1,20),"id");
            var triggering = registry.FindById(triggeringId) ?? throw new GuildError(404,10062,"Unknown interaction");
            if (triggering.User != r.User || triggering.App != scope.App || triggering.Channel != scope.Channel || triggering.ModalComponents is not string storedModal)
                throw new GuildError(404,10062,"Unknown interaction");
            var custom = RequiredText(data,"custom_id",1,100);
            var submitted = data.TryGetProperty("components",out var comps) && comps.ValueKind==JsonValueKind.Array ? comps : EmptyElements;
            payload["data"] = await NormalizeModalSubmission(r, scope, submitted, JsonSerializer.Deserialize<JsonElement>(storedModal), custom);
            if (triggering.SourceMessageId is long source) payload["message"] = await InteractionMessage(r, scope, source, true);
            name = custom;
        }
        else if (type != 1) throw GuildError.Invalid("type");
        if (type != 1) payload["locale"] = await Locale(r);
        var user = await PublicUser(r,r.User);
        if (guild != null)
        {
            var member = await InteractionMember(r,guild.Value,r.User);
            member["user"] = user; member["permissions"] = scope.ActorBits.ToString(CultureInfo.InvariantCulture);
            var server = await EfApplicationReads.GuildServerRow(r.Http, guild.Value, r.Ct);
            payload["guild"] = server; payload["guild_id"] = Snow(guild.Value); payload["guild_locale"] = server["locale"]; payload["member"] = member;
        }
        else payload["user"] = user;
        payload["member_id"] = Snow(r.User);
        payload["token"] = registry.Reserve(r,new(id,r.User,scope.App,scope.Bot,guild,scope.Channel,type,command,commandType,name,message,nonce,focusedType,sessionId));
        // Autocomplete interactions are delivered only to the application; the client waits for the result.
        if (type != 4) r.Guild.Emit([r.User], "INTERACTION_CREATE", new { id=Snow(id), nonce });
        r.Guild.Emit([scope.Bot], "INTERACTION_CREATE", payload);
        return Results.NoContent();
    }

    // interactions/index.ts autocomplete branch: options are forwarded as sent, and any concrete
    // entity option value is resolved with the same projection/access checks as a command. Unknown
    // entities are omitted (buildResolved filters) rather than failing the request.
    private static async Task<Dictionary<string, object?>> AutocompleteData(Request r, InteractionContext c, JsonElement input, GuildRow cmd)
    {
        var options = input.TryGetProperty("options", out var supplied) && supplied.ValueKind == JsonValueKind.Array ? supplied : EmptyElements;
        var resolved = new ResolvedOptions();
        async Task Walk(JsonElement list)
        {
            if (list.ValueKind != JsonValueKind.Array) throw GuildError.Invalid("options");
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("options");
                int kind = item.TryGetProperty("type", out var tag) ? GuildInput.Number(tag, "option.type", 1, 11) : throw GuildError.Invalid("option.type");
                bool focused = item.TryGetProperty("focused", out var flag) && flag.ValueKind == JsonValueKind.True;
                if (!focused && (kind is 6 or 7 or 8 or 9) && item.TryGetProperty("value", out var value))
                {
                    try { await ResolveOption(r, c, kind, GuildInput.Id(value, "option.value"), resolved); }
                    catch (GuildError) { }
                }
                if (item.TryGetProperty("options", out var nested)) await Walk(nested);
            }
        }
        await Walk(options);
        var data = new Dictionary<string, object?> { ["id"] = cmd["id"], ["name"] = cmd["name"], ["type"] = cmd["type"],
            ["version"] = Snow(cmd.Id("version")), ["options"] = options };
        if (resolved.Count > 0) data["resolved"] = resolved;
        return data;
    }

    // interactions/index.ts autocomplete branch: exactly one focused option, whose type decides the
    // allowed choice value type on the type-8 callback.
    private static int AutocompleteFocusedType(JsonElement data)
    {
        if (!data.TryGetProperty("options", out var options) || options.ValueKind != JsonValueKind.Array) throw GuildError.Invalid("options");
        int focused = 0;
        void Walk(JsonElement list)
        {
            if (list.ValueKind != JsonValueKind.Array) throw GuildError.Invalid("options");
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("options");
                Name(item, "name", 256);
                int kind = item.TryGetProperty("type", out var tag) ? GuildInput.Number(tag, "option.type", 1, 11) : throw GuildError.Invalid("option.type");
                if (item.TryGetProperty("focused", out var flag) && flag.ValueKind == JsonValueKind.True)
                {
                    if (focused != 0) throw GuildError.Invalid("options");
                    focused = kind;
                    if (!item.TryGetProperty("value", out _)) throw GuildError.Invalid("option.value");
                }
                if (item.TryGetProperty("options", out var nested)) Walk(nested);
            }
        }
        Walk(options);
        if (focused == 0) throw GuildError.Invalid("options");
        return focused;
    }

    // interactions/index.ts modal-submit branch: match each submitted component to its definition in
    // order, carry over the definition id, validate required/min/max, and reject duplicate custom_ids.
    private static async Task<Dictionary<string, object?>> NormalizeModalSubmission(Request r, InteractionContext c, JsonElement submitted, JsonElement defined, string customId)
    {
        var definitions = new List<JsonElement>();
        void Collect(JsonElement nodes)
        {
            if (nodes.ValueKind != JsonValueKind.Array) return;
            foreach (var node in nodes.EnumerateArray())
            {
                if (node.ValueKind != JsonValueKind.Object) continue;
                if (node.TryGetProperty("components", out var children)) Collect(children);
                else definitions.Add(node);
            }
        }
        Collect(defined);

        var provided = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        void Walk(JsonElement nodes)
        {
            if (nodes.ValueKind != JsonValueKind.Array) throw GuildError.Invalid("components");
            foreach (var node in nodes.EnumerateArray())
            {
                if (node.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("components");
                if (node.TryGetProperty("components", out var children)) { Walk(children); continue; }
                if (!node.TryGetProperty("custom_id", out var key) || key.ValueKind != JsonValueKind.String) throw GuildError.Invalid("components");
                if (!provided.TryAdd(key.GetString()!, node)) throw GuildError.Invalid("components");
            }
        }
        Walk(submitted);

        var output = new List<Dictionary<string, object?>>();
        // interactions/index.ts:268 -> buildResolved(entities, ...): entity select values in a
        // modal submission resolve with the same projection and access checks as command options.
        var resolved = new ResolvedOptions();
        foreach (var definition in definitions)
        {
            if (!definition.TryGetProperty("custom_id", out var key) || key.ValueKind != JsonValueKind.String) continue;
            string cid = key.GetString()!;
            int kind = definition.TryGetProperty("type", out var tag) ? tag.GetInt32() : 0;
            bool has = provided.TryGetValue(cid, out var node);
            var entry = new Dictionary<string, object?> { ["type"] = kind, ["custom_id"] = cid };
            if (definition.TryGetProperty("id", out var definitionId)) entry["id"] = definitionId.GetInt32();
            if (kind == 4)
            {
                string value = has && node.TryGetProperty("value", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString()! : "";
                bool required = !definition.TryGetProperty("required", out var req) || req.ValueKind != JsonValueKind.False;
                int min = definition.TryGetProperty("min_length", out var low) ? low.GetInt32() : 0;
                int max = definition.TryGetProperty("max_length", out var high) ? high.GetInt32() : 4000;
                if (value.Length > 4000 || (required && value.Trim().Length == 0) || value.Length < min || value.Length > max)
                    throw GuildError.Invalid($"components.{cid}.value");
                entry["value"] = value;
            }
            else if (kind is 3 or 5 or 6 or 7 or 8)
            {
                var values = has && node.TryGetProperty("values", out var list) && list.ValueKind == JsonValueKind.Array ? list : EmptyElements;
                if (values.GetArrayLength() > 25 || values.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String)) throw GuildError.Invalid($"components.{cid}.values");
                bool optional = definition.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.False;
                int min = definition.TryGetProperty("min_values", out var low) ? low.GetInt32() : optional ? 0 : 1;
                int max = definition.TryGetProperty("max_values", out var high) ? high.GetInt32() : 1;
                if (values.GetArrayLength() < min || values.GetArrayLength() > max ||
                    values.EnumerateArray().Select(x => x.GetString()).Distinct().Count() != values.GetArrayLength())
                    throw GuildError.Invalid($"components.{cid}.values");
                entry["values"] = values;
                int? entity = kind switch { 5 => 6, 6 => 8, 7 => 9, 8 => 7, _ => null };
                if (entity is int entityKind)
                    foreach (var value in values.EnumerateArray())
                        if (long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var entityId))
                            try { await ResolveOption(r, c, entityKind, entityId, resolved); }
                            catch (GuildError) { } // buildResolved filters entities the requester cannot see or that are not members
            }
            else if (has && node.TryGetProperty("value", out var single)) entry["value"] = single;
            else if (has && node.TryGetProperty("values", out var many)) entry["values"] = many;
            output.Add(entry);
        }
        var data = new Dictionary<string, object?> { ["custom_id"] = customId, ["components"] = output };
        if (resolved.Count > 0) data["resolved"] = resolved;
        return data;
    }

    // FieldCaps.ts:142 interactionRequestErrors: the request-wide length and nesting caps applied
    // before an interaction is stored. Only string values are measured (numbers pass, as upstream).
    private static void InteractionRequestErrors(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return;
        string? error = null;
        void Text(JsonElement value, int maximum, string field)
        {
            if (value.ValueKind == JsonValueKind.String && value.GetString()!.Length > maximum) error ??= field;
        }
        void Field(JsonElement parent, string name, int maximum, string field)
        {
            if (parent.TryGetProperty(name, out var value)) Text(value, maximum, field);
        }
        void List(JsonElement value, int maximum, string field, Action<JsonElement,int> each)
        {
            if (value.ValueKind != JsonValueKind.Array) return;
            if (value.GetArrayLength() > maximum) error ??= field;
            int index = 0;
            foreach (var item in value.EnumerateArray())
            {
                if (index >= maximum) break;
                each(item, index++);
            }
        }
        Field(body, "nonce", 25, "nonce");
        Field(body, "session_id", 128, "session_id");
        foreach (var key in new[] { "application_id", "channel_id", "guild_id", "message_id" }) Field(body, key, 64, key);
        foreach (var key in new[] { "analytics_location", "section_name", "source" }) Field(body, key, 100, key);
        if (!body.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) { if (error != null) throw GuildError.Invalid(error); return; }
        foreach (var key in new[] { "id", "target_id", "version" }) Field(data, key, 64, "data." + key);
        Field(data, "name", 100, "data.name");
        Field(data, "custom_id", 100, "data.custom_id");
        if (data.TryGetProperty("values", out var values))
            List(values, 25, "data.values", (value, index) => Text(value, 100, $"data.values[{index}]"));
        if (data.TryGetProperty("attachments", out var attachments))
            List(attachments, 25, "data.attachments", (attachment, index) => {
                if (attachment.ValueKind != JsonValueKind.Object) return;
                foreach (var key in new[] { "id", "filename", "uploaded_filename" })
                    Field(attachment, key, key == "id" ? 64 : 1024, $"data.attachments[{index}].{key}");
            });
        void Options(JsonElement value, string field, int depth)
        {
            if (value.ValueKind == JsonValueKind.Undefined) return;
            if (depth > 3) { error ??= field; return; }
            List(value, 25, field, (option, index) => {
                if (option.ValueKind != JsonValueKind.Object) return;
                Field(option, "name", 32, $"{field}[{index}].name");
                Field(option, "value", 6000, $"{field}[{index}].value");
                if (option.TryGetProperty("options", out var nested)) Options(nested, $"{field}[{index}].options", depth + 1);
            });
        }
        if (data.TryGetProperty("options", out var options)) Options(options, "data.options", 1);
        int count = 0;
        void Submitted(JsonElement nodes, string field, int depth)
        {
            List(nodes, 5, field, (node, index) => {
                string path = $"{field}[{index}]";
                if (node.ValueKind != JsonValueKind.Object) return;
                if (++count > 25 || depth > 3) { error ??= "data.components"; return; }
                Field(node, "custom_id", 100, path + ".custom_id");
                Field(node, "value", 4000, path + ".value");
                if (node.TryGetProperty("values", out var nodeValues))
                    List(nodeValues, 25, path + ".values", (value, valueIndex) => Text(value, 100, $"{path}.values[{valueIndex}]"));
                if (node.TryGetProperty("components", out var children)) Submitted(children, path + ".components", depth + 1);
                if (node.TryGetProperty("component", out var single)) Submitted(single, path + ".component", depth + 1);
            });
        }
        if (data.TryGetProperty("components", out var components)) Submitted(components, "data.components", 1);
        if (error != null) throw GuildError.Invalid(error);
    }

    // e9d908f findMessageComponent: skip a disabled node and everything under it, then walk
    // components, a section accessory, and an overflow menu's groups (type 25).
    private static JsonElement? FindComponent(JsonElement list, string custom, int kind)
    {
        if (list.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in list.EnumerateArray())
            if (FindNode(item, custom, kind) is JsonElement found) return found;
        return null;
    }

    private static JsonElement? FindNode(JsonElement item, string custom, int kind)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        if (item.TryGetProperty("disabled", out var disabled) && disabled.ValueKind == JsonValueKind.True) return null;
        int? nodeType = item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Number && type.TryGetInt32(out var value) ? value : null;
        if (nodeType == kind && item.TryGetProperty("custom_id", out var key) && key.ValueKind == JsonValueKind.String && key.GetString() == custom) return item;
        if (item.TryGetProperty("components", out var children) && FindComponent(children, custom, kind) is JsonElement child) return child;
        if (item.TryGetProperty("accessory", out var accessory) && FindNode(accessory, custom, kind) is JsonElement nested) return nested;
        if (nodeType == 25 && item.TryGetProperty("groups", out var groups) && FindComponent(groups, custom, kind) is JsonElement action) return action;
        return null;
    }

    // discord-oss channels/#channel_id/messages/#message_id/interaction-data.ts. VIEW_CHANNEL.
    // A message with no interaction object is UNKNOWN_MESSAGE, the same 10008 the chat routes use.
    internal static Task<IResult> MessageInteractionData(HttpContext http) => Run(http, InteractionData);

    private static async Task<IResult> InteractionData(Request r)
    {
        long channel = r.Id("channelId");
        long message = r.Id("messageId");
        await using (var channels = EfApplicationReads.Bound(r.Connection, r.Transaction))
            if (!await channels.Channels.AsNoTracking().AnyAsync(row => row.Id == channel, r.Ct)) throw GuildError.Channel();
        if ((await ChannelAccess.BitsAsync(r.Db, r.User, channel) & GuildPerm.View) != GuildPerm.View) throw GuildError.Denied();
        string? interactionJson;
        long? applicationId;
        await using (var cmd = AccountSql.Command(r.Connection, "SELECT interaction, application_id FROM dbo.messages WHERE id=@m AND channel_id=@c;", r.Transaction, ("m", message), ("c", channel)))
        await using (var reader = await cmd.ExecuteReaderAsync(r.Ct))
        {
            if (!await reader.ReadAsync(r.Ct) || reader.IsDBNull(0)) throw new GuildError(404, 10008, "Unknown message");
            interactionJson = reader.GetString(0);
            applicationId = reader.IsDBNull(1) ? null : reader.GetInt64(1);
        }
        using var document = JsonDocument.Parse(interactionJson);
        var interaction = document.RootElement;
        if (interaction.ValueKind != JsonValueKind.Object) throw new GuildError(404, 10008, "Unknown message");
        string? Field(string name) => interaction.TryGetProperty(name, out var value)
            ? value.ValueKind switch { JsonValueKind.String => value.GetString(), JsonValueKind.Number => value.GetRawText(), _ => null }
            : null;
        var name = Field("name") ?? "";
        var commandId = Field("command_id");
        object command;
        if (long.TryParse(commandId, NumberStyles.None, CultureInfo.InvariantCulture, out var commandKey))
        {
            await using var commands = EfApplicationReads.Bound(r.Connection, r.Transaction);
            var found = await commands.ApplicationCommands.AsNoTracking().FirstOrDefaultAsync(row => row.Id == commandKey, r.Ct);
            command = found == null
                ? FallbackCommand(commandId, applicationId, name)
                : ProjectCommand(EfApplicationReads.CommandRow(found), await Locale(r));
        }
        else command = FallbackCommand(commandId, applicationId, name);
        var options = interaction.TryGetProperty("options", out var supplied) && supplied.ValueKind == JsonValueKind.Array ? supplied.Clone() : default;
        return Results.Json(new Dictionary<string, object?>
        {
            ["id"] = Field("id"),
            ["type"] = interaction.TryGetProperty("type", out var type) && type.TryGetInt32(out var kind) ? kind : 0,
            ["name"] = name,
            ["application_command"] = command,
            ["options"] = options.ValueKind == JsonValueKind.Array ? options : Array.Empty<object>(),
        });
    }

    private static Dictionary<string, object?> FallbackCommand(string? commandId, long? applicationId, string name) => new()
    {
        ["id"] = commandId,
        ["application_id"] = applicationId?.ToString(CultureInfo.InvariantCulture),
        ["name"] = name.Split(' ')[0],
        ["type"] = 1,
        ["version"] = "0",
    };
}
