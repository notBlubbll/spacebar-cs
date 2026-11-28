// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Text.Json;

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
        if (await r.Db.Scalar("SELECT 1 FROM dbo.users WHERE id=@bot AND bot=1 AND disabled=0 AND deleted=0", ("bot", bot)) == null ||
            await r.Db.Scalar("SELECT 1 FROM dbo.users WHERE id=@actor AND bot=0 AND disabled=0 AND deleted=0", ("actor", actor)) == null) throw GuildError.Denied();
        var room = (await r.Db.Rows("SELECT id,type,name,guild_id,parent_id,nsfw,thread_metadata FROM dbo.channels WHERE id=@c", ("c", channel))).SingleOrDefault() ?? throw GuildError.Channel();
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
        var cmd = (await r.Db.Rows($"SELECT {CommandFields} FROM dbo.application_commands c WHERE c.application_id=@a AND c.id=@id AND (c.guild_id IS NULL OR c.guild_id=@g)",
            ("a", c.App), ("id", id), ("g", c.Guild))).SingleOrDefault() ?? throw new GuildError(404, 10063, "Unknown application command");
        ParseColumns(cmd,"contexts","options","permissions","integration_types");
        bool guild = c.Guild != null;
        if (!guild && cmd["dm_permission"] is false || cmd["contexts"] is JsonElement contexts && !contexts.EnumerateArray().Any(x => x.GetInt32() == (guild ? 0 : 1))) throw GuildError.Denied();
        if (guild && cmd["integration_types"] is JsonElement types && !types.EnumerateArray().Any(x => x.GetInt32() == 0)) throw GuildError.Denied();
        if (cmd["nsfw"] is true && (c.Room["nsfw"] is not true || await r.Db.Scalar("SELECT 1 FROM dbo.users WHERE id=@u AND nsfw_allowed=1", ("u", c.Actor)) == null)) throw GuildError.Denied();
        if (guild && (c.ActorBits & GuildPerm.Admin) == 0)
        {
            if (cmd["default_member_permissions"] is string p && (!ulong.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var bits) || bits == 0 || (c.ActorBits & bits) != bits)) throw GuildError.Denied();
            if (cmd["permissions"] != null) throw GuildError.Denied(); // no upstream resolver for imported per-command overrides
        }
        return cmd;
    }

    private static async Task<GuildRow> InteractionMember(Request r, long guild, long user)
    {
        var member = (await r.Db.Rows("SELECT [index],nick,joined_at,premium_since,avatar,bio,pending,deaf,mute,flags FROM dbo.members WHERE guild_id=@g AND id=@u", ("g", guild), ("u", user))).SingleOrDefault() ?? throw GuildError.NotMember();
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
        GuildInput.Only(body,"type","application_id","guild_id","channel_id","message_id","message_flags","session_id","data","files","nonce","analytics_location","section_name","source");
        var type = body.TryGetProperty("type", out var t) ? GuildInput.Number(t,"type",1,5) : throw GuildError.Invalid("type");
        long? guild = body.TryGetProperty("guild_id", out var g) && g.ValueKind != JsonValueKind.Null ? GuildInput.Id(g,"guild_id") : null;
        long? message = body.TryGetProperty("message_id", out var m) ? GuildInput.Id(m,"message_id") : null;
        string? nonce = body.TryGetProperty("nonce", out var n) ? GuildInput.String(n,"nonce",0,128) : null;
        var scope = await InteractionAccess(r, r.User, GuildInput.Id(RequiredText(body,"application_id",1,20),"application_id"), GuildInput.Id(RequiredText(body,"channel_id",1,20),"channel_id"), guild);
        var data = body.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : JsonSerializer.SerializeToElement(new { });
        if (body.TryGetProperty("files", out var files) && (files.ValueKind != JsonValueKind.Array || files.GetArrayLength() != 0)) throw Unsupported("Interaction file uploads");
        var id = r.Next();
        var payload = new Dictionary<string,object?> { ["id"]=Snow(id), ["type"]=type, ["version"]=1, ["application_id"]=Snow(scope.App), ["channel_id"]=Snow(scope.Channel), ["channel"]=scope.Room,
            ["app_permissions"]=scope.BotBits.ToString(CultureInfo.InvariantCulture), ["entitlements"]=Array.Empty<object>(), ["context"]=guild != null ? 0 : 1,
            ["authorizing_integration_owners"]=new Dictionary<string,string>{ [guild != null ? "0" : "1"] = Snow(guild ?? r.User) }, ["attachment_size_limit"] = await r.Setting("cdn_maxAttachmentSize",25*1024*1024) };
        string name = ""; long? command = null; int commandType = 0;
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
            var componentType = data.TryGetProperty("component_type",out var v) ? GuildInput.Number(v,"component_type",2,8) : throw GuildError.Invalid("component_type");
            if (source["components"] is not JsonElement components || FindComponent(components,custom,componentType) is not JsonElement registered) throw GuildError.Invalid("Component does not belong to this message");
            var component = new Dictionary<string,object?> { ["custom_id"]=custom, ["component_type"]=componentType };
            if (data.TryGetProperty("values",out var values))
            {
                if (componentType is 2 or 4 || values.ValueKind != JsonValueKind.Array || values.GetArrayLength()>25 || values.EnumerateArray().Any(x=>x.ValueKind!=JsonValueKind.String || x.GetString()!.Length>100)) throw GuildError.Invalid("values");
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
            else if (componentType!=2) throw GuildError.Invalid("values");
            name = custom; commandType = componentType;
            payload["data"] = component; payload["message"] = source;
        }
        else if (type != 1) throw Unsupported(type == 4 ? "Application autocomplete" : "Modal submissions without a server-issued modal");
        if (type != 1) payload["locale"] = await Locale(r);
        var user = await PublicUser(r,r.User);
        if (guild != null)
        {
            var member = await InteractionMember(r,guild.Value,r.User);
            member["user"] = user; member["permissions"] = scope.ActorBits.ToString(CultureInfo.InvariantCulture);
            var server = (await r.Db.Rows("SELECT id,features,preferred_locale AS locale FROM dbo.guilds WHERE id=@g",("g",guild))).Single();
            payload["guild"] = server; payload["guild_id"] = Snow(guild.Value); payload["guild_locale"] = server["locale"]; payload["member"] = member;
        }
        else payload["user"] = user;
        payload["member_id"] = Snow(r.User);
        payload["token"] = registry.Reserve(r,new(id,r.User,scope.App,scope.Bot,guild,scope.Channel,type,command,commandType,name,message,nonce));
        r.Guild.Emit([r.User], "INTERACTION_CREATE", new { id=Snow(id), nonce });
        r.Guild.Emit([scope.Bot], "INTERACTION_CREATE", payload);
        return Results.NoContent();
    }

    private static JsonElement? FindComponent(JsonElement list, string custom, int kind)
    {
        if (list.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || item.TryGetProperty("disabled", out var disabled) && disabled.ValueKind == JsonValueKind.True) continue;
            if (item.TryGetProperty("type",out var type) && type.ValueKind==JsonValueKind.Number && type.TryGetInt32(out var value) && value == kind && item.TryGetProperty("custom_id",out var key) && key.ValueKind == JsonValueKind.String && key.GetString() == custom) return item;
            if (item.TryGetProperty("components",out var children) && FindComponent(children,custom,kind) is JsonElement child) return child;
        }
        return null;
    }
}
