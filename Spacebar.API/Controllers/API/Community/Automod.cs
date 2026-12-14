// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Spacebar.Server;

public static partial class CommunityEndpoints
{
    // auto-moderation.mdx (docs.discord.food resources/auto-moderation; folded in from the
    // former Docs/AutoModerationDocGaps.cs, which mapped no routes). Every documented
    // RouteHeader is already served:
    //   GET/POST    /guilds/{guild.id}/auto-moderation/rules
    //   GET/PATCH/DELETE /guilds/{guild.id}/auto-moderation/rules/{automod_rule.id}
    //   POST        /guilds/{guild.id}/auto-moderation/rules/validate
    //   POST        /guilds/{guild.id}/auto-moderation/alert-action
    //   PUT         /guilds/{guild.id}/incident-actions
    //   POST        /guilds/{guild.id}/auto-moderation/{false-alarm,report-raid,clear-mention-raid}
    // Rule CRUD lives here (mapped from Moderation.cs MapModeration); validate/alert-action/
    // false-alarm/report-raid/clear-mention-raid in Guilds/GuildMiscExtra.cs; incident-actions
    // in Guilds/SpaceHome.cs. The rule object carries the documented fields
    // (trigger_metadata/actions/exempt_* as JSON, snowflakes as strings) and unknown rules
    // answer error code 10069.
    private const string RuleFields = "SELECT id,guild_id,creator_id,name,enabled,position,event_type,trigger_type,trigger_metadata,actions,exempt_roles,exempt_channels FROM dbo.automod_rules WHERE guild_id=@g";
    private static async Task<IResult> ReadRules(Request r,bool single)
    {
        await r.GuildPermission(r.Guild,ManageGuild);
        await RequireGuildMfa(r, r.Guild, ManageGuild);
        if (single) return Results.Json((await r.Rows(RuleFields + " AND id=@id",("g",r.Guild),("id",r.Key("rule_id")))).SingleOrDefault() ?? MissingRule());
        return Results.Json(await r.Rows(RuleFields + " ORDER BY position,id",("g",r.Guild)));
    }
    private static Dictionary<string,object?> MissingRule() => throw Missing(10069,"Auto Moderation Rule");

    private static async Task<IResult> ChangeRule(Request r,string operation)
    {
        bool create = operation=="create", delete = operation=="delete";
        long id = create ? r.Next() : r.Key("rule_id");
        await r.Begin();
        await r.GuildPermission(r.Guild,ManageGuild);
        await RequireGuildMfa(r, r.Guild, ManageGuild);
        var previous = create ? null : (await r.Rows(RuleFields + " AND id=@id",("g",r.Guild),("id",id))).SingleOrDefault() ?? MissingRule();
        if (delete)
        {
            await r.Execute("DELETE FROM dbo.automod_rules WHERE guild_id=@g AND id=@id",("g",r.Guild),("id",id));
            await r.Audit(r.Guild,id,142);
            await r.Commit();
            await r.Publish(r.Guild,"AUTO_MODERATION_RULE_DELETE",previous!,ManageGuild);
            return Results.NoContent();
        }
        var input = await r.Body();
        // Upstream rules.ts sets position from the body when it is an integer, else the current
        // rule count on create. position is stored, not part of the validated rule body.
        int? requestedPosition = null;
        // id/creator_id/guild_id are read-only but part of the documented rule object the client
        // echoes back; position is stored but handled separately below.
        var editable = new HashSet<string> {"id","creator_id","guild_id","name","enabled","event_type","trigger_type","trigger_metadata","actions","exempt_roles","exempt_channels"};
        var merged = previous==null ? new JsonObject() : JsonSerializer.SerializeToNode(previous)!.AsObject();
        foreach (var prop in input.EnumerateObject())
        {
            if (prop.Name == "position")
            {
                if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var position)) throw Invalid("Invalid position");
                requestedPosition = position;
                continue;
            }
            if (!editable.Contains(prop.Name)) throw Invalid("Unknown or read-only rule field: " + prop.Name);
            merged[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
        }
        var rule = JsonSerializer.SerializeToElement(merged);
        string name = Text(rule,"name",100,1,true)!;
        if (!rule.TryGetProperty("enabled",out _)) throw Invalid("enabled is required");
        bool enabled = Bool(rule,"enabled",false);
        int eventType = Number(rule,"event_type",0,1,2), trigger = Number(rule,"trigger_type",0,1,8);
        if (eventType==0 || trigger==0) throw Invalid("event_type and trigger_type are required");
        // validateAutomodRule refuses a trigger change and trigger types that are not in TRIGGERS.
        if (!create && Convert.ToInt32(previous!["trigger_type"]) != trigger) throw Invalid(AutomodPolicyCatalog.CodeInvalidTrigger + ": Trigger type cannot be changed");
        if (trigger is AutomodPolicyCatalog.TriggerHarmfulLink or AutomodPolicyCatalog.TriggerGuildPolicy) throw Invalid(AutomodPolicyCatalog.CodeInvalidTrigger + ": Invalid trigger type");
        string? metadata = ValidateTrigger(rule,trigger);
        string[] roles = IdArray(rule,"exempt_roles",20), channels = IdArray(rule,"exempt_channels",50);
        await ValidateGuildRefs(r,roles,"roles");
        var actionChannels = new List<string>(channels);
        // APPLICATION (trigger 8) carries no local actions: the installed app's {action:"block"} is
        // the block, and TRIGGERS[APPLICATION].actions is empty. Other triggers still need 1..4.
        JsonElement actions;
        if (!rule.TryGetProperty("actions", out actions) || actions.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            actions = JsonSerializer.SerializeToElement(Array.Empty<object>());
        if (actions.ValueKind != JsonValueKind.Array) throw Invalid("Invalid actions");
        int actionCount = actions.GetArrayLength();
        if (trigger == AutomodApplication.TriggerApplication)
        {
            if (eventType != AutomodPolicyCatalog.EventMessageSend) throw Invalid(AutomodPolicyCatalog.CodeInvalidEvent + ": Invalid event type for this trigger type");
            if (actionCount != 0) throw Invalid(AutomodPolicyCatalog.CodeInvalidAction + ": Invalid action type for this trigger type");
            if (create)
            {
                var held = await r.Scalar("SELECT COUNT(*) FROM dbo.automod_rules WITH (UPDLOCK,HOLDLOCK) WHERE guild_id=@g AND trigger_type=@t", ("g", r.Guild), ("t", trigger));
                if (Convert.ToInt32(held) >= 1) throw Invalid(AutomodPolicyCatalog.CodeMaxRules + ": Maximum number of rules of this type reached (1).");
            }
        }
        else if (actionCount is < 1 or > 4) throw Invalid("Invalid actions");
        foreach (var a in actions.EnumerateArray())
        {
            if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty("metadata",out var meta) || meta.ValueKind!=JsonValueKind.Object) throw Invalid("Action metadata is required");
            switch (Number(a,"type",0,1,4))
            {
                case 1: Text(meta,"custom_message",150); break;
                case 2: actionChannels.Add(Id(ParseId(Text(meta,"channel_id",20,1,true),"channel_id"))); break;
                case 3: case 4:
                    if (Number(meta,"duration_seconds",0,1,2419200)==0) throw Invalid("duration_seconds is required");
                    break;
                default: throw Invalid("Action type is required");
            }
        }
        await ValidateGuildRefs(r,actionChannels.Distinct().ToArray(),"channels");
        // Authoring matches moderationApplication: the bot must already be in the guild, third-party
        // requests must be on, and either the app or the local InteractionsUrl seam must be http(s).
        // A disable that does not resend trigger_metadata skips the lookup, as upstream does.
        if (trigger == AutomodApplication.TriggerApplication)
        {
            bool enabling = input.TryGetProperty("enabled", out var enabledValue) && enabledValue.ValueKind == JsonValueKind.True;
            bool metadataSent = input.TryGetProperty("trigger_metadata", out _);
            if (create || metadataSent || enabling)
                await AssertModerationApplication(r, AutomodApplication.RuleApplicationId(metadata) ?? 0);
        }
        const string insert = """
            INSERT dbo.automod_rules (id,guild_id,creator_id,position,name,enabled,event_type,trigger_type,trigger_metadata,exempt_roles,exempt_channels,actions)
            SELECT @id,@g,@u,COALESCE(@pos,MAX(position)+1,0),@name,@enabled,@ev,@tr,@meta,@roles,@channels,@actions FROM dbo.automod_rules WITH (UPDLOCK,HOLDLOCK) WHERE guild_id=@g
            """;
        const string update = """
            UPDATE dbo.automod_rules SET name=@name,enabled=@enabled,event_type=@ev,trigger_type=@tr,trigger_metadata=@meta,exempt_roles=@roles,exempt_channels=@channels,actions=@actions,position=COALESCE(@pos,position) WHERE id=@id AND guild_id=@g
            """;
        await r.Execute(create ? insert : update,("id",id),("g",r.Guild),("u",r.User),("name",name),("enabled",enabled),("ev",eventType),("tr",trigger),("meta",metadata),
            ("roles",JsonSerializer.Serialize(roles)),("channels",JsonSerializer.Serialize(channels)),("actions",actions.GetRawText()),("pos",(object?)requestedPosition ?? DBNull.Value));
        var saved = (await r.Rows(RuleFields + " AND id=@id",("g",r.Guild),("id",id))).Single();
        await r.Audit(r.Guild,id,create ? 140 : 141,changes:input.EnumerateObject().Select(p=>new { key=p.Name,new_value=p.Value }));
        await r.Commit();
        await r.Publish(r.Guild,create ? "AUTO_MODERATION_RULE_CREATE" : "AUTO_MODERATION_RULE_UPDATE",saved,ManageGuild);
        return Results.Json(saved);
    }
    private static async Task ValidateGuildRefs(Request r,string[] ids,string table)
    {
        if (ids.Length==0) return;
        // EF twin of the dynamic-table count probe; the two possible tables (roles/channels)
        // both have DbSets. TRY_CONVERT skips unparsable strings; the parse-as-zero misses identically.
        await using var ctx = EfCommunityReads.Bound(r.Db, r.Tx);
        var idsParsed = ids.Select(v => long.TryParse(v, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0).ToArray();
        var count = table switch
        {
            "roles" => await ctx.Roles.CountAsync(x => x.GuildId == r.Guild && idsParsed.Contains(x.Id), r.Ct),
            "channels" => await ctx.Channels.CountAsync(x => x.GuildId == r.Guild && idsParsed.Contains(x.Id), r.Ct),
            _ => (int)(await r.Scalar($"SELECT COUNT(*) FROM dbo.[{table}] WHERE guild_id=@g AND id IN (SELECT TRY_CONVERT(bigint,value) FROM OPENJSON(@ids))",("g",r.Guild),("ids",JsonSerializer.Serialize(ids))))!,
        };
        if (count!=ids.Length) throw Invalid("Unknown " + table + " in this guild");
    }
    private static string? ValidateTrigger(JsonElement rule,int trigger)
    {
        bool present = rule.TryGetProperty("trigger_metadata",out var meta) && meta.ValueKind!=JsonValueKind.Null;
        if (trigger is 2 or 3 or 7)
        {
            if (present && (meta.ValueKind!=JsonValueKind.Object || meta.EnumerateObject().Any())) throw Invalid("Unexpected trigger metadata");
            return null;
        }
        if (!present || meta.ValueKind!=JsonValueKind.Object) throw Invalid("Trigger metadata is required");
        void Strings(string key,int count,int length)
        {
            if (!meta.TryGetProperty(key,out var array)) return;
            if (array.ValueKind!=JsonValueKind.Array || array.GetArrayLength()>count || array.EnumerateArray().Any(s=>s.ValueKind!=JsonValueKind.String || s.GetString()!.Length>length)) throw Invalid(AutomodPolicyCatalog.CodeMaxLength + ": Invalid " + key);
        }
        // Keyword and profile allow lists are capped at 100 (validateAutomodRule). Preset rules keep 1000.
        if (trigger is 1 or 6) { Strings("keyword_filter",1000,60); Strings("regex_patterns",10,260); Strings("allow_list",AutomodPolicyCatalog.MaxKeywordAllowList,60); }
        if (trigger==4)
        {
            if (!meta.TryGetProperty("presets",out var presets) || presets.ValueKind!=JsonValueKind.Array || presets.EnumerateArray().Any(p=>p.ValueKind!=JsonValueKind.Number || !p.TryGetInt32(out int n) || n is <1 or >3)) throw Invalid("Invalid presets");
            Strings("allow_list",1000,60);
        }
        if (trigger==5)
        {
            if (Number(meta,"mention_total_limit",0,1,50)==0) throw Invalid("mention_total_limit is required");
            Bool(meta,"mention_raid_protection_enabled",false);
        }
        // APPLICATION (8): the rule names the installed application that judges the message, and
        // nothing else -- keyword lists, allow lists and presets have no meaning to a trigger that
        // delegates the decision. Both a JSON string and a JSON number snowflake are accepted.
        if (trigger==AutomodApplication.TriggerApplication)
        {
            if (meta.EnumerateObject().Any(p => p.Name != "application_id")) throw Invalid("Unexpected trigger metadata");
            if (AutomodApplication.RuleApplicationId(meta.GetRawText()) == null) throw Invalid("application_id is required");
        }
        return meta.GetRawText();
    }
    // moderationApplication: third-party requests on, bot installed, and an http(s) interactions URL
    // (the local InteractionsUrl seam counts, so tests do not write an endpoint onto the application).
    private static async Task AssertModerationApplication(Request r, long applicationId)
    {
        const string message = "Choose an installed bot with an interactions endpoint and enable third-party requests.";
        var configuration = r.Http.RequestServices.GetRequiredService<IConfiguration>();
        if (!configuration.GetValue("Spacebar:Automod:Application:ExternalRequests", false) || applicationId <= 0)
            throw Invalid(message);
        await using var ctx = EfCommunityReads.Bound(r.Db, r.Tx);
        var app = await ctx.Applications.AsNoTracking()
            .Where(a => a.Id == applicationId)
            .Select(a => new { a.BotUserId, a.InteractionsEndpointUrl })
            .FirstOrDefaultAsync(r.Ct);
        if (app?.BotUserId is not long bot || !await ctx.Members.AnyAsync(m => m.GuildId == r.Guild && m.Id == bot, r.Ct))
            throw Invalid(message);
        var endpoint = configuration["Spacebar:Automod:Application:InteractionsUrl"] ?? app.InteractionsEndpointUrl;
        if (!Uri.TryCreate(endpoint ?? "", UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
            throw Invalid(message);
    }
}
