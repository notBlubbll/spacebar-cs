// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class CommunityEndpoints
{
    private const string RuleFields = "SELECT id,guild_id,creator_id,name,enabled,position,event_type,trigger_type,trigger_metadata,actions,exempt_roles,exempt_channels FROM dbo.automod_rules WHERE guild_id=@g";
    private static async Task<IResult> ReadRules(Request r,bool single)
    {
        await r.GuildPermission(r.Guild,ManageGuild);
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
        var editable = new HashSet<string> {"name","enabled","event_type","trigger_type","trigger_metadata","actions","exempt_roles","exempt_channels"};
        var merged = previous==null ? new JsonObject() : JsonSerializer.SerializeToNode(previous)!.AsObject();
        foreach (var prop in input.EnumerateObject())
        {
            if (!editable.Contains(prop.Name)) throw Invalid("Unknown or read-only rule field: " + prop.Name);
            merged[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
        }
        var rule = JsonSerializer.SerializeToElement(merged);
        string name = Text(rule,"name",100,1,true)!;
        if (!rule.TryGetProperty("enabled",out _)) throw Invalid("enabled is required");
        bool enabled = Bool(rule,"enabled",false);
        int eventType = Number(rule,"event_type",0,1,2), trigger = Number(rule,"trigger_type",0,1,7);
        if (eventType==0 || trigger==0) throw Invalid("event_type and trigger_type are required");
        string? metadata = ValidateTrigger(rule,trigger);
        string[] roles = IdArray(rule,"exempt_roles",20), channels = IdArray(rule,"exempt_channels",50);
        await ValidateGuildRefs(r,roles,"roles");
        var actionChannels = new List<string>(channels);
        if (!rule.TryGetProperty("actions",out var actions) || actions.ValueKind!=JsonValueKind.Array || actions.GetArrayLength() is <1 or >4) throw Invalid("Invalid actions");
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
        const string insert = """
            INSERT dbo.automod_rules (id,guild_id,creator_id,position,name,enabled,event_type,trigger_type,trigger_metadata,exempt_roles,exempt_channels,actions)
            SELECT @id,@g,@u,COALESCE(MAX(position)+1,0),@name,@enabled,@ev,@tr,@meta,@roles,@channels,@actions FROM dbo.automod_rules WITH (UPDLOCK,HOLDLOCK) WHERE guild_id=@g
            """;
        const string update = """
            UPDATE dbo.automod_rules SET name=@name,enabled=@enabled,event_type=@ev,trigger_type=@tr,trigger_metadata=@meta,exempt_roles=@roles,exempt_channels=@channels,actions=@actions WHERE id=@id AND guild_id=@g
            """;
        await r.Execute(create ? insert : update,("id",id),("g",r.Guild),("u",r.User),("name",name),("enabled",enabled),("ev",eventType),("tr",trigger),("meta",metadata),
            ("roles",JsonSerializer.Serialize(roles)),("channels",JsonSerializer.Serialize(channels)),("actions",actions.GetRawText()));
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
            if (array.ValueKind!=JsonValueKind.Array || array.GetArrayLength()>count || array.EnumerateArray().Any(s=>s.ValueKind!=JsonValueKind.String || s.GetString()!.Length>length)) throw Invalid("Invalid " + key);
        }
        if (trigger is 1 or 6) { Strings("keyword_filter",1000,60); Strings("regex_patterns",10,260); Strings("allow_list",1000,60); }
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
        return meta.GetRawText();
    }
}
