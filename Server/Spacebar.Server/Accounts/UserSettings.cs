// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private static readonly Dictionary<string,object?> SettingsDefaults = new() {
        ["afk_timeout"]=3600, ["allow_accessibility_detection"]=true, ["animate_emoji"]=true, ["animate_stickers"]=0,
        ["contact_sync_enabled"]=false, ["convert_emoticons"]=false, ["custom_status"]=null, ["default_guilds_restricted"]=false,
        ["detect_platform_accounts"]=false, ["developer_mode"]=true, ["disable_games_tab"]=true, ["enable_tts_command"]=false,
        ["explicit_content_filter"]=0, ["friend_discovery_flags"]=0, ["friend_source_flags"]=new { all=true }, ["gateway_connected"]=false,
        ["gif_auto_play"]=false, ["guild_folders"]=Array.Empty<object>(), ["guild_positions"]=Array.Empty<string>(), ["inline_attachment_media"]=true,
        ["inline_embed_media"]=true, ["locale"]="en-US", ["message_display_compact"]=false, ["native_phone_integration_enabled"]=true,
        ["render_embeds"]=true, ["render_reactions"]=true, ["restricted_guilds"]=Array.Empty<string>(), ["show_current_game"]=true,
        ["status"]="online", ["stream_notifications_enabled"]=false, ["theme"]="dark", ["timezone_offset"]=0, ["view_nsfw_guilds"]=true
    };
    private static readonly string[] SettingsJson = ["custom_status","friend_source_flags","guild_folders","guild_positions","restricted_guilds"];
    private static async Task<int> CreateSettings(SqlConnection db, SqlTransaction tx, CancellationToken ct)
    {
        var columns = string.Join(',',SettingsDefaults.Keys.Select(k => $"[{k}]"));
        var names = string.Join(',',SettingsDefaults.Keys.Select(k => $"@{k}"));
        var values = SettingsDefaults.Select(x => (x.Key, x.Value is not null && SettingsJson.Contains(x.Key) ? JsonSerializer.Serialize(x.Value) : x.Value)).ToArray();
        await using var cmd = AccountSql.Command(db,$"INSERT INTO dbo.user_settings ({columns}) OUTPUT inserted.[index] VALUES ({names});",tx,values);
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }
    private static async Task<Dictionary<string,object?>> ReadSettings(SqlConnection db, long id, SqlTransaction? tx, CancellationToken ct)
    {
        string fields = string.Join(',',SettingsDefaults.Keys.Select(k => "s.[" + k + "]"));
        await using var cmd = AccountSql.Command(db,$"SELECT {fields} FROM dbo.users u JOIN dbo.user_settings s ON s.[index]=u.settings_index WHERE u.id=@id;",tx,("id",id));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var values = new Dictionary<string,object?>(SettingsDefaults);
        if (await reader.ReadAsync(ct)) foreach (var (k,v) in AccountSql.Row(reader,SettingsJson)) if (v is not null) values[k]=v;
        return values;
    }
    private static async Task<IResult> GetSettings(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        return Results.Json(await ReadSettings(db,Me(http).UserId,null,ct));
    }
    private static async Task<IResult> PatchSettings(JsonElement body,HttpContext http,SpacebarDatabase database,CancellationToken ct)
    {
        Object(body);
        var changes = new Dictionary<string,object?>();
        foreach (var prop in body.EnumerateObject())
        {
            if (!SettingsDefaults.TryGetValue(prop.Name,out var basis)) throw Field(prop.Name,"BASE_TYPE_INVALID","Unknown user setting.");
            var val = prop.Value; object? value;
            if (SettingsJson.Contains(prop.Name))
            {
                bool valid = prop.Name switch {
                    "custom_status" => val.ValueKind is JsonValueKind.Object or JsonValueKind.Null,
                    "friend_source_flags" => val.ValueKind == JsonValueKind.Object && val.EnumerateObject().All(x => x.Value.ValueKind is JsonValueKind.True or JsonValueKind.False),
                    "guild_folders" => val.ValueKind == JsonValueKind.Array && val.EnumerateArray().All(x => x.ValueKind == JsonValueKind.Object),
                    _ => val.ValueKind == JsonValueKind.Array && val.EnumerateArray().All(x => x.ValueKind == JsonValueKind.String && long.TryParse(x.GetString(),out var n) && n > 0)
                };
                if (!valid || val.GetRawText().Length > 131072) throw Field(prop.Name,"BASE_TYPE_INVALID","Invalid setting value.");
                value = val.ValueKind == JsonValueKind.Null ? null : val.GetRawText();
            }
            else if (basis is bool && val.ValueKind is JsonValueKind.True or JsonValueKind.False) value = val.GetBoolean();
            else if (basis is int && val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var i)) value = i;
            else if (basis is string && val.ValueKind == JsonValueKind.String && val.GetString() is { Length: >0 and <=32 } text)
            {
                if (prop.Name=="status" && text is not ("online" or "offline" or "idle" or "dnd" or "invisible") || prop.Name=="theme" && text is not ("light" or "dark" or "darker" or "midnight"))
                    throw Field(prop.Name,"BASE_TYPE_INVALID","Unknown setting value.");
                value = prop.Name == "locale" && text == "en" ? "en-US" : text;
            }
            else throw Field(prop.Name,"BASE_TYPE_INVALID","Invalid setting value.");
            changes[prop.Name]=value;
        }
        var me = Me(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        if (changes.Count > 0)
        {
            string setters = string.Join(',',changes.Keys.Select(k => $"[{k}]=@{k}")); // keys are restricted to SettingsDefaults
            await using var lookup = AccountSql.Command(db,"SELECT settings_index FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id AND bot=0;",tx,("id",me.UserId));
            var existing = await lookup.ExecuteScalarAsync(ct);
            if (existing is null) return Error(404,10013,"Unknown user.");
            int index;
            if (existing is int n) index = n;
            else
            {
                index = await CreateSettings(db,tx,ct);
                await using var link = AccountSql.Command(db,"UPDATE dbo.users SET settings_index=@s WHERE id=@id;",tx,("s",index),("id",me.UserId));
                await link.ExecuteNonQueryAsync(ct);
            }
            await using var cmd = AccountSql.Command(db,$"UPDATE dbo.user_settings SET {setters} WHERE [index]=@s;",tx,changes.Select(x => (x.Key,x.Value)).Append(("s",(object?)index)).ToArray());
            await cmd.ExecuteNonQueryAsync(ct);
            if (changes.TryGetValue("status",out var status))
            {
                await using var set = AccountSql.Command(db,"UPDATE dbo.sessions SET status=@status WHERE user_id=@id AND session_id=@device;",tx,("status",status),("id",me.UserId),("device",me.DeviceId));
                await set.ExecuteNonQueryAsync(ct);
            }
        }
        var settings=await ReadSettings(db,me.UserId,tx,ct);
        await tx.CommitAsync(ct);
        return Results.Json(settings);
    }
}
