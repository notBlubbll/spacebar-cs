// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    private sealed class ResolvedOptions : Dictionary<string, Dictionary<string, object?>>
    {
        internal void Record(string group, long id, object? record)
        {
            if (!TryGetValue(group,out var items)) this[group] = items = [];
            items[Snow(id)] = record;
        }
    }

    private static async Task ResolveOption(Request r, InteractionContext c, int kind, long id, ResolvedOptions resolved)
    {
        if (kind == 7)
        {
            var channel = await HookChannel(r,id);
            if ((c.Guild == null ? id != c.Channel : channel["guild_id"] == null || channel.Id("guild_id") != c.Guild) ||
                (await ChannelAccess.BitsAsync(r.Db,c.Actor,id) & GuildPerm.View)==0 || (await ChannelAccess.BitsAsync(r.Db,c.Bot,id) & GuildPerm.View)==0) throw GuildError.Channel();
            var partial = await EfApplicationReads.PartialChannelRow(r.Http, id, r.Ct);
            resolved.Record("channels",id,partial); return;
        }
        if (kind is 8 or 9)
        {
            var role = await EfApplicationReads.ResolveRoleRow(r.Http, id, c.Guild, r.Ct);
            if (role != null) { resolved.Record("roles",id,role); return; }
            if (kind == 8) throw GuildError.Role();
        }
        if (c.Guild != null)
        {
            var member = await InteractionMember(r,c.Guild.Value,id);
            member.Remove("deaf"); member.Remove("mute"); resolved.Record("members",id,member);
        }
        else
        {
            await using var recipients = EfApplicationReads.Bound(r.Connection, r.Transaction);
            if (!await recipients.Recipients.AsNoTracking().AnyAsync(rc => rc.ChannelId == c.Channel && rc.UserId == id, r.Ct)) throw GuildError.Denied();
        }
        resolved.Record("users", id, await PublicUser(r,id) ?? throw GuildError.Member());
    }

    private static async Task<object> InvocationData(Request r, InteractionContext c, JsonElement input, GuildRow cmd)
    {
        var resolved = new ResolvedOptions();
        var attachments = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (input.TryGetProperty("attachments", out var attachmentList) && attachmentList.ValueKind == JsonValueKind.Array)
            foreach (var attachment in attachmentList.EnumerateArray())
                if (attachment.ValueKind == JsonValueKind.Object && attachment.TryGetProperty("id", out var attachmentId) &&
                    attachmentId.ValueKind == JsonValueKind.String && attachmentId.GetString() is { Length: > 0 } key)
                    attachments[key] = attachment;
        async Task<List<object>> Options(JsonElement values, JsonElement definitions, int depth)
        {
            if (depth>2 || values.ValueKind != JsonValueKind.Array || values.GetArrayLength()>25 || definitions.ValueKind != JsonValueKind.Array) throw GuildError.Invalid("options");
            var result = new List<object>();
            var names = new HashSet<string>();
            foreach (var opt in values.EnumerateArray())
            {
                GuildInput.Only(opt,"name","type","value","options","focused");
                string name=Name(opt,"name",256);
                if (!names.Add(name) || !opt.TryGetProperty("type",out var t)) throw GuildError.Invalid("options");
                int type = GuildInput.Number(t,"option.type",1,11);
                var definition = definitions.EnumerateArray().FirstOrDefault(d => d.TryGetProperty("name",out var n) && n.GetString()==name && d.TryGetProperty("type",out var tag) && tag.GetInt32()==type);
                if (definition.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("Unknown command option");
                if (type is 1 or 2)
                {
                    if (values.GetArrayLength()!=1 || opt.TryGetProperty("value",out _)) throw GuildError.Invalid("subcommand");
                    result.Add(new { name,type, options=await Options(opt.TryGetProperty("options",out var nested)?nested:EmptyElements,definition.TryGetProperty("options",out var sub)?sub:EmptyElements,depth+1) });
                    continue;
                }
                if (!opt.TryGetProperty("value",out var value)) throw GuildError.Invalid("option.value");
                switch (type)
                {
                    case 3:
                        GuildInput.String(value,"string option", definition.TryGetProperty("min_length",out var minLength) ? minLength.GetInt32() : 0,
                            definition.TryGetProperty("max_length",out var maxLength) ? maxLength.GetInt32() : 6000); break;
                    case 4: case 10:
                        if (value.ValueKind!=JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number) || type==4 && !value.TryGetInt64(out _) ||
                            definition.TryGetProperty("min_value",out var min) && number<min.GetDouble() || definition.TryGetProperty("max_value",out var max) && number>max.GetDouble()) throw GuildError.Invalid("numeric option"); break;
                    case 5: GuildInput.Bool(value,"boolean option"); break;
                    case 6: case 7: case 8: case 9: await ResolveOption(r,c,type,GuildInput.Id(value,"option.value"),resolved); break;
                    case 11:
                        string attachmentKey = GuildInput.String(value, "attachment option", 1, 64);
                        if (!attachments.TryGetValue(attachmentKey, out var attachmentMeta)) throw GuildError.Invalid("Unknown attachment option");
                        string? filename = attachmentMeta.TryGetProperty("filename", out var filenameValue) ? filenameValue.GetString() : null;
                        resolved.Record("attachments", GuildInput.Id(JsonSerializer.SerializeToElement(attachmentKey), "attachment option"),
                            new Dictionary<string, object?>
                            {
                                ["id"] = attachmentKey, ["filename"] = filename, ["size"] = 0, ["content_type"] = null,
                                ["url"] = "/cdn/attachments/" + c.Channel.ToString(CultureInfo.InvariantCulture) + "/" + attachmentKey + "/" + filename,
                                ["proxy_url"] = "/cdn/attachments/" + c.Channel.ToString(CultureInfo.InvariantCulture) + "/" + attachmentKey + "/" + filename,
                            });
                        break;
                    default: throw Unsupported("Interaction option type " + type);
                }
                if (definition.TryGetProperty("choices",out var choices) && !choices.EnumerateArray().Any(choice=>choice.TryGetProperty("value",out var choiceValue) && JsonElement.DeepEquals(choiceValue,value))) throw GuildError.Invalid("option choice");
                result.Add(new { name,type,value });
            }
            if (definitions.EnumerateArray().Any(d => d.TryGetProperty("required",out var required) && required.ValueKind==JsonValueKind.True && !names.Contains(d.GetProperty("name").GetString()!))) throw GuildError.Invalid("Missing required command option");
            return result;
        }

        var data = new Dictionary<string,object?> { ["id"]=cmd["id"], ["name"]=cmd["name"], ["type"]=cmd["type"], ["version"]=Snow(cmd.Id("version")), ["resolved"]=resolved };
        if (attachments.Count > 0) data["attachments"] = JsonSerializer.SerializeToNode(attachments.Values);
        if (cmd.Int("type") is 2 or 3)
        {
            long target = GuildInput.Id(RequiredText(input,"target_id",1,20),"target_id");
            if (cmd.Int("type")==2) await ResolveOption(r,c,6,target,resolved); else resolved.Record("messages",target,await InteractionMessage(r,c,target,false));
            data["target_id"] = Snow(target);
        }
        else data["options"] = await Options(input.TryGetProperty("options",out var values)?values:EmptyElements,(JsonElement)cmd["options"]!,0);
        return data;
    }
    private static readonly JsonElement EmptyElements = JsonSerializer.SerializeToElement(Array.Empty<object>());
}
