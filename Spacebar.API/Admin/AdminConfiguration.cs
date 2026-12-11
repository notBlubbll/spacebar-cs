// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Spacebar.Server;

internal static partial class AdminRoutes
{
    // Only scalar settings actually consumed by the native database-backed policies. An
    // explicit allowlist avoids exposing imported secrets or making the listener configurable over HTTP.
    private static readonly Dictionary<string,(int Min, int Max)?> Settings = new(StringComparer.Ordinal)
    {
        ["register_disabled"] = null, ["register_allowNewRegistration"] = null, ["register_allowMultipleAccounts"] = null,
        ["register_requireInvite"] = null, ["register_guestsRequireInvite"] = null, ["register_email_required"] = null,
        ["register_password_required"] = null, ["register_password_minLength"] = (1,72),
        ["register_dateOfBirth_required"] = null, ["register_dateOfBirth_minimum"] = (0,125), ["login_requireVerification"] = null, ["login_allowUsername"] = null,
        ["limits_message_maxCharacters"] = (1,1048576), ["limits_message_maxAttachments"] = (0,100),
        ["limits_message_maxEmbeds"] = (0,100), ["limits_message_maxBulkDelete"] = (1,1000),
        ["limits_channel_maxPins"] = (0,10000), ["limits_channel_maxWebhooks"] = (0,1000),
        ["limits_user_maxGuilds"] = (1,1048576), ["limits_guild_maxChannels"] = (1,65535), ["limits_guild_maxRoles"] = (1,1000)
    };

    private static bool ValidSetting(string key, JsonElement value) => Settings.TryGetValue(key, out var range) &&
        (range is null ? value.ValueKind is JsonValueKind.True or JsonValueKind.False :
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n >= range.Value.Min && n <= range.Value.Max);

    private static async Task<IResult> ReadConfiguration(Request r)
    {
        var rows = await r.Db.Rows("""
            SELECT c.[key],c.[value] FROM dbo.config c JOIN OPENJSON(@keys) k ON k.value=c.[key] AND DATALENGTH(k.value)=DATALENGTH(c.[key])
            WHERE c.[value] IS NOT NULL
            """, ("keys", JsonSerializer.Serialize(Settings.Keys)));
        var root = new JsonObject();
        foreach (var row in rows)
        {
            string key = (string)row["key"]!;
            var value = JsonSerializer.Deserialize<JsonElement>((string)row["value"]!);
            if (!ValidSetting(key, value)) throw new AdminError(409, "Invalid stored policy setting: " + key);
            var parts = key.Split('_');
            var parent = root;
            foreach (var part in parts[..^1])
            {
                parent[part] ??= new JsonObject();
                parent = parent[part]!.AsObject();
            }
            parent[parts[^1]] = JsonValue.Create(value);
        }
        return Results.Json(root);
    }

    private static async Task<IResult> WriteConfiguration(Request r)
    {
        var changes = new SortedDictionary<string,string>(StringComparer.Ordinal);
        void Flatten(JsonObject obj, string prefix)
        {
            if (obj.Count == 0) throw new AdminError(400, "Expected one or more policy settings.");
            foreach (var (name, node) in obj)
            {
                var key = prefix + name;
                if (name.Length == 0 || name.Contains('_')) throw new AdminError(400, "Expected nested policy field names.");
                if (node is JsonObject nested && Settings.Keys.Any(k => k.StartsWith(key + "_", StringComparison.Ordinal))) Flatten(nested, key + "_");
                else if (node is JsonValue leaf && ValidSetting(key, leaf.GetValue<JsonElement>())) changes.Add(key, leaf.ToJsonString());
                else throw new AdminError(400, "Unknown policy setting or invalid value.");
            }
        }
        Flatten(await r.Body<JsonObject>(), "");
        foreach (var (key, json) in changes)
            await r.Db.Write("""
                UPDATE dbo.config WITH (UPDLOCK,HOLDLOCK) SET [value]=@json WHERE [key]=@key AND DATALENGTH([key])=DATALENGTH(@key);
                IF @@ROWCOUNT=0 INSERT dbo.config ([key],[value]) VALUES (@key,@json);
                """, ("key", key), ("json", json));
        return Results.Ok();
    }
}
