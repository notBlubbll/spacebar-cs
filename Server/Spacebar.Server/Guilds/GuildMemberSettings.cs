// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar guild API port; upstream copyright (C) 2023 Spacebar and Spacebar Contributors.
using System.Text.Json;
using System.Text.Json.Nodes;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    private static async Task<IResult> MemberSettings(GuildRequest r)
    {
        long gid = r.Guild;
        var raw = await r.Db.Scalar("SELECT settings FROM dbo.members WHERE guild_id=@g AND id=@u", ("g", gid), ("u", r.User)) as string ?? throw GuildError.Member();
        var settings = JsonNode.Parse(raw)?.AsObject() ?? new JsonObject();
        if (HttpMethods.IsGet(r.Http.Request.Method)) return Results.Json(settings);
        var body = await r.Body();
        Only(body, "channel_overrides", "message_notifications", "mobile_push", "mute_config", "muted", "suppress_everyone", "suppress_roles", "version", "guild_id", "flags", "mute_scheduled_events", "hide_muted_channels", "notify_highlights");
        foreach (var p in body.EnumerateObject())
        {
            var v = p.Value;
            switch (p.Name)
            {
                case "channel_overrides":
                    if (v.ValueKind == JsonValueKind.Null) { settings[p.Name] = null; break; }
                    if (v.ValueKind != JsonValueKind.Object) throw GuildError.Invalid(p.Name);
                    var overrides = settings[p.Name] as JsonObject ?? new JsonObject();
                    foreach (var c in v.EnumerateObject())
                    {
                        long id = Id(c.Name, "channel_id");
                        if (await r.Db.Scalar("SELECT 1 FROM dbo.channels WHERE guild_id=@g AND id=@c", ("g", gid), ("c", id)) == null) throw GuildError.Channel();
                        await RequireChannel(r, id);
                        Only(c.Value, "message_notifications", "muted", "channel_id", "mute_config", "collapsed", "flags");
                        var item = overrides[c.Name] as JsonObject ?? new JsonObject();
                        foreach (var field in c.Value.EnumerateObject())
                        {
                            switch (field.Name)
                            {
                                case "channel_id": if (field.Value.ValueKind != JsonValueKind.Null && Id(field.Value, "channel_id") != id) throw GuildError.Invalid("channel_id"); break;
                                case "mute_config": ValidateMuteConfig(field.Value); break;
                                case "muted": case "collapsed": Bool(field.Value, field.Name); break;
                                default: Number(field.Value, field.Name, 0, int.MaxValue); break;
                            }
                            item[field.Name] = JsonNode.Parse(field.Value.GetRawText());
                        }
                        if (item.Parent == null) overrides[c.Name] = item;
                    }
                    if (overrides.Parent == null) settings[p.Name] = overrides;
                    continue;
                case "guild_id": if (v.ValueKind != JsonValueKind.Null && Id(v, p.Name) != gid) throw GuildError.Invalid(p.Name); break;
                case "mute_config": ValidateMuteConfig(v); break;
                case "message_notifications": case "notify_highlights": case "flags": case "version": Number(v, p.Name, 0, int.MaxValue); break;
                default: Bool(v, p.Name); break;
            }
            settings[p.Name] = JsonNode.Parse(v.GetRawText());
        }
        await r.Db.Write("UPDATE dbo.members SET settings=@settings WHERE guild_id=@g AND id=@u", ("g", gid), ("u", r.User), ("settings", settings.ToJsonString()));
        r.Emit([r.User], "USER_GUILD_SETTINGS_UPDATE", settings);
        return Results.Json(settings);
    }

    private static void ValidateMuteConfig(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) return;
        Only(value, "end_time", "selected_time_window");
        if (value.TryGetProperty("selected_time_window", out var window)) Number(window, "selected_time_window", -1, int.MaxValue);
        if (value.TryGetProperty("end_time", out var end) && end.ValueKind != JsonValueKind.Null &&
            !(end.ValueKind == JsonValueKind.Number && end.TryGetInt64(out _) || end.ValueKind == JsonValueKind.String && end.TryGetDateTimeOffset(out _))) throw GuildError.Invalid("end_time");
    }
}
