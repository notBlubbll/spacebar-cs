// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar protocol: Copyright (C) Spacebar and Spacebar Contributors.
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private const string PublicColumns = "id,username,discriminator,JSON_VALUE(data,'$.global_name') AS global_name,public_flags,avatar,accent_color,banner,bio,bot,[system],premium_since,premium_type,theme_colors,pronouns,badge_ids,avatar_decoration_data,display_name_styles,typing_indicator_style,collectibles,primary_guild,pride_badges";
    private const string PrivateColumns = ",flags,mfa_enabled,email,phone,verified,nsfw_allowed,premium,purchased_flags,premium_usage_flags,disabled";
    private static readonly string[] UserJson = ["theme_colors","badge_ids","avatar_decoration_data","display_name_styles","typing_indicator_style","collectibles","primary_guild","pride_badges"];
    // Pinned UserFlags.FLAGS.PREMIUM_PROMO_DISMISSED (1<<5) | HAS_UNREAD_URGENT_MESSAGES (1<<13).
    private const long MutableFlags = (1L << 5) | (1L << 13);

    internal static Task<Dictionary<string,object?>> GatewayUser(SqlConnection db,long id,bool self,SqlTransaction? tx,CancellationToken ct) => ReadUser(db,id,self,tx,ct);

    private static void MapUsers(RouteGroupBuilder auth)
    {
        auth.MapGet("/users/@me", GetSelf);
        auth.MapPatch("/users/@me", PatchSelf);
        auth.MapPost("/users/@me/disable", Disable);
        auth.MapPost("/users/@me/mfa/totp/enable", EnableTotp);
        auth.MapPost("/users/@me/mfa/totp/disable", DisableTotp);
        auth.MapGet("/users/{userId:long}", GetPublic);
        auth.MapGet("/users/{userId}/profile", GetProfile);
        auth.MapPatch("/users/@me/profile", PatchProfile);
        auth.MapGet("/users/@me/settings", GetSettings);
        auth.MapPatch("/users/@me/settings", PatchSettings);
        auth.MapGet("/users/@me/notes/{userId:long}", GetNote);
        auth.MapPut("/users/@me/notes/{userId:long}", PutNote);
    }

    private static async Task<Dictionary<string,object?>> ReadUser(SqlConnection db, long id, bool self, SqlTransaction? tx, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db,"SELECT " + PublicColumns + (self ? PrivateColumns : "") + " FROM dbo.users WHERE id=@id;",tx,("id",id));
        Dictionary<string,object?> row;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw new AccountError(Error(404,10013,"Unknown User"));
            row = AccountSql.Row(reader,UserJson);
        }
        if (self)
        {
            FreeNitro(row);
            row["settings"] = await ReadSettings(db,id,tx,ct);
        }
        return row;
    }

    // Free local Nitro (oldcord behaviour): the account projects a permanent Nitro tier whatever
    // the stored purchase state is, so the client's premium checks agree with each other.
    internal static void FreeNitro(Dictionary<string,object?> row)
    {
        row["premium"] = true;
        row["premium_type"] = 2;
        var purchased = row["purchased_flags"] is int flags ? flags : 0;
        row["purchased_flags"] = purchased | 2; // PurchasedFlags.NITRO
        row["premium_state"] = new { premium_source = 1, premium_subscription_type = 4 }; // SUBSCRIPTION, TIER_2
    }

    // Pinned SecurityKey.authenticatorTypes: 1 = security key, 2 = TOTP, 3 = SMS MFA.
    private static async Task<List<int>> AuthenticatorTypes(SqlConnection db, SqlTransaction? tx, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT (SELECT COUNT(*) FROM dbo.security_keys WHERE user_id=@id) AS keys,
              CASE WHEN u.mfa_enabled=1 AND u.totp_secret IS NOT NULL THEN 1 ELSE 0 END AS totp,
              CASE WHEN u.mfa_enabled=1 AND u.totp_secret IS NOT NULL AND u.phone IS NOT NULL
                AND (CONVERT(bigint,u.flags) & 16) = 16 THEN 1 ELSE 0 END AS sms
            FROM dbo.users u WHERE u.id=@id;
            """, tx, ("id", id));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return [];
        var types = new List<int>();
        if (reader.GetInt32(0) > 0) types.Add(1);
        if (reader.GetInt32(1) == 1) types.Add(2);
        if (reader.GetInt32(2) == 1) types.Add(3);
        return types;
    }

    private static async Task<IResult> GetSelf(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var row = await EfAccountReads.User(http,Me(http).UserId,true,ct) ?? throw new AccountError(Error(404,10013,"Unknown User"));
        await using var db = await database.OpenAsync(ct);
        row["settings"] = await ReadSettings(db,Me(http).UserId,null,ct);
        row["authenticator_types"] = await AuthenticatorTypes(db,null,Me(http).UserId,ct);
        return Results.Json(row);
    }
    private static async Task<IResult> GetPublic(HttpContext http,long userId,CancellationToken ct)
    {
        return Results.Json(await EfAccountReads.User(http,userId,false,ct) ?? throw new AccountError(Error(404,10013,"Unknown User")));
    }
    private static async Task<IResult> GetProfile(string userId,HttpContext http,SpacebarDatabase database,CancellationToken ct)
    {
        // Pinned #user_id/profile.ts sets this on every profile response.
        http.Response.Headers.CacheControl = "private, no-store";
        long self = Me(http).UserId;
        long id = self;
        if (userId != "@me" && !long.TryParse(userId,NumberStyles.None,CultureInfo.InvariantCulture,out id)) return Error(404,10013,"Unknown User");
        await using var db = await database.OpenAsync(ct);
        var user = await ReadUser(db,id,false,null,ct);
        string? widgetJson;
        await using (var ef = EfAccountReads.Bound(db))
            widgetJson = await EfAccountReads.ProfileWidgets(ef, id, ct);
        var data = new Dictionary<string,object?> {
            ["user"]=user, ["premium_type"]=user["premium_type"], ["premium_since"]=user["premium_since"], ["premium_guild_since"]=(long?)null,
            ["profile_themes_experiment_bucket"]=4, ["user_profile"]=await ProfileMetadata(db,null,id,user,ct), ["guild_badges"]=Array.Empty<object>(),
            ["widgets"]=widgetJson is null ? Array.Empty<object>() : JsonSerializer.Deserialize<JsonElement>(widgetJson),
            ["legacy_username"]=(string?)null
        };
        // #user_id/profile.ts: a bot profile carries its public application summary.
        if (user["bot"] is true && await ProfileApplication(db,id,ct) is { } application) data["application"]=application;
        async Task<List<Dictionary<string,object?>>> Rows(string sql, string[]? json = null, long? guild = null)
        {
            await using var cmd = AccountSql.Command(db,sql,null,("id",id),("me",self),("guild",guild));
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<Dictionary<string,object?>>();
            while (await reader.ReadAsync(ct)) rows.Add(AccountSql.Row(reader,json ?? []));
            return rows;
        }
        // Plain autocommit projections on the caller's connection. id columns stringify and the
        // metadata JSON column deserializes, matching AccountSql.Row.
        List<(string Id, string Type, string Name, bool Verified, string? Metadata)> connections;
        await using (var ef = EfAccountReads.Bound(db))
            connections = await EfAccountReads.ConnectedAccounts(ef, id, ct);
        data["connected_accounts"] = connections.Select(a => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = a.Id, ["type"] = a.Type, ["name"] = a.Name, ["verified"] = a.Verified,
            ["metadata"] = a.Metadata is string json ? JsonSerializer.Deserialize<JsonElement>(json) : null
        }).ToList();
        data["badges"] = await Rows("SELECT b.id,b.description,b.icon,b.link FROM dbo.badges b WHERE b.id IN (SELECT j.value FROM dbo.users u CROSS APPLY OPENJSON(u.badge_ids) j WHERE u.id=@id);");
        bool Requested(string name) => string.Equals(http.Request.Query[name],"true",StringComparison.OrdinalIgnoreCase);
        // #user_id/profile.ts: mutuals are only computed for another user; viewing yourself
        // yields an empty mutual_guilds list and no mutual friends.
        bool other = id != self;
        if (Requested("with_mutual_guilds"))
        {
            List<(long Guild, string? Nick)> guilds = [];
            if (other)
            {
                await using var ef = EfAccountReads.Bound(db);
                guilds = await EfAccountReads.MutualGuilds(ef, id, self, ct);
            }
            data["mutual_guilds"] = guilds.Select(g => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = AccountSql.Id(g.Guild), ["nick"] = g.Nick
            }).ToList();
        }
        bool friends=Requested("with_mutual_friends"), count=Requested("with_mutual_friends_count");
        if (friends || count)
        {
            List<Dictionary<string,object?>> mutual = other ? await MutualFriends(db,self,id,ct) : [];
            if (friends) data["mutual_friends"]=mutual;
            if (count) data["mutual_friends_count"]=mutual.Count;
        }
        if (http.Request.Query.TryGetValue("guild_id",out var g))
        {
            if (!long.TryParse(g,out long guild)) throw Field("guild_id","BASE_TYPE_BAD_FORMAT","Guild ID must be a snowflake");
            (long Guild, string? Nick, string? Avatar, string? Banner, string Bio, DateTime Joined, long? Premium)? memberRow;
            List<long> roleIds;
            await using (var ef = EfAccountReads.Bound(db))
            {
                memberRow = await EfAccountReads.ProfileMember(ef, id, self, guild, ct);
                roleIds = memberRow is null ? [] : await EfAccountReads.ProfileRoles(ef, id, guild, ct);
            }
            if (memberRow is null) return Error(404,10007,"Unknown Member");
            var found = memberRow.Value;
            var member = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["guild_id"] = AccountSql.Id(found.Guild), ["nick"] = found.Nick, ["avatar"] = found.Avatar,
                ["banner"] = found.Banner, ["bio"] = found.Bio, ["joined_at"] = AccountSql.Utc(found.Joined),
                ["premium_since"] = found.Premium, ["user"] = user, ["roles"] = roleIds.Select(AccountSql.Id)
            };
            data["guild_member"]=member;
            data["guild_member_profile"]=new { guild_id=AccountSql.Id(guild), accent_color=(int?)null, banner=member["banner"], bio=member["bio"] ?? "" };
        }
        // Pinned #user_id/profile.ts: only a full-profile viewer sees bio, pronouns, connected
        // accounts, badges, widgets or premium dates; everyone else gets limitedProfile().
        if (!await ViewerSeesFullProfile(db,id,self,Me(http).Rights,ct)) LimitedProfile(data);
        return Results.Json(data);
    }

    // Application.ts profileApplication: the bot's public application summary. Native keeps the
    // bot user distinct from the application row, so bot_user_id resolves it (id is a fallback
    // for rows that reuse the bot's snowflake).
    private static async Task<object?> ProfileApplication(SqlConnection db, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT TOP (1) id,flags,install_params,custom_install_url FROM dbo.applications
            WHERE bot_user_id=@id OR id=@id ORDER BY CASE WHEN bot_user_id=@id THEN 0 ELSE 1 END;
            """, null, ("id", id));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        JsonElement? stored = reader.IsDBNull(2) ? null : JsonSerializer.Deserialize<JsonElement>(reader.GetString(2));
        object install = stored is JsonElement el && el.ValueKind == JsonValueKind.Object
            ? el : new { scopes = new[] { "bot", "applications.commands" }, permissions = "0" };
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = AccountSql.Id(reader.GetInt64(0)),
            ["flags"] = reader.IsDBNull(1) ? 0 : Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
            ["verified"] = false, ["popular_application_command_ids"] = Array.Empty<object>(),
            ["custom_install_url"] = reader.IsDBNull(3) ? null : reader.GetString(3),
            ["install_params"] = install,
            ["integration_types_config"] = new Dictionary<string, object?>
            {
                ["0"] = new { oauth2_install_params = install },
                ["1"] = new { oauth2_install_params = new { scopes = new[] { "applications.commands" }, permissions = "0" } }
            },
            ["storefront_available"] = false
        };
    }

    private const long ViewUsersRight = 1L << 51;
    private const int SmallGuildMaxMembers = 200;

    // Pinned profile.ts profileMetadata(): the profile fields plus equipped collectibles.
    private static async Task<Dictionary<string,object?>> ProfileMetadata(SqlConnection db, SqlTransaction? tx, long id, Dictionary<string,object?> user, CancellationToken ct)
    {
        string? raw;
        await using (var cmd = AccountSql.Command(db, "SELECT profile_collectibles FROM dbo.users WHERE id=@id;", tx, ("id", id)))
            raw = await cmd.ExecuteScalarAsync(ct) as string;
        JsonElement collectibles = raw is null ? default : JsonSerializer.Deserialize<JsonElement>(raw);
        object? effect = null;
        if (collectibles.ValueKind == JsonValueKind.Array)
            foreach (var item in collectibles.EnumerateArray())
                if (item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Number && type.GetInt32() == 1)
                {
                    effect = new { id = item.TryGetProperty("sku_id", out var sku) ? sku.ToString() : null, expires_at = (string?)null };
                    break;
                }
        return new Dictionary<string,object?>(StringComparer.Ordinal)
        {
            ["bio"] = user["bio"] ?? "", ["accent_color"] = user["accent_color"], ["banner"] = user["banner"],
            ["pronouns"] = user["pronouns"] ?? "", ["theme_colors"] = user["theme_colors"],
            ["popout_animation_particle_type"] = null, ["emoji"] = null, ["profile_effect"] = effect,
            ["collectibles"] = raw is null ? Array.Empty<object>() : collectibles
        };
    }

    // Pinned profilePrivacy.ts viewerSeesFullProfile + profileVisibility.ts sharesFullProfile.
    private static async Task<bool> ViewerSeesFullProfile(SqlConnection db, long target, long viewer, long rights, CancellationToken ct)
    {
        if (target == viewer) return true;
        int? visibility;
        await using (var cmd = AccountSql.Command(db, "SELECT TRY_CONVERT(int,JSON_VALUE(user_settings,'$.privacy.profileVisibility')) FROM dbo.user_settings_protos WHERE user_id=@id;", null, ("id", target)))
            visibility = await cmd.ExecuteScalarAsync(ct) is int value ? value : null;
        if (visibility is not (1 or 2)) return true;
        bool staff = (rights & ViewUsersRight) != 0;
        bool friend = staff;
        if (!friend)
        {
            await using var rel = AccountSql.Command(db, "SELECT 1 FROM dbo.relationships WHERE from_id=@target AND to_id=@viewer AND type=1;", null, ("target", target), ("viewer", viewer));
            friend = await rel.ExecuteScalarAsync(ct) is not null;
        }
        if (friend || staff) return true;
        if (visibility == 1) return false;
        await using var guilds = AccountSql.Command(db, """
            SELECT COALESCE(g.member_count,0) FROM dbo.members mv
            JOIN dbo.members mt ON mt.guild_id=mv.guild_id AND mt.id=@target
            JOIN dbo.guilds g ON g.id=mv.guild_id WHERE mv.id=@viewer;
            """, null, ("target", target), ("viewer", viewer));
        await using var reader = await guilds.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) if (reader.GetInt32(0) <= SmallGuildMaxMembers) return true;
        return false;
    }

    // Pinned profileVisibility.ts limitedProfile().
    private static void LimitedProfile(Dictionary<string,object?> data)
    {
        if (data.GetValueOrDefault("user") is Dictionary<string,object?> user) user["bio"] = "";
        if (data.GetValueOrDefault("user_profile") is Dictionary<string,object?> profile) { profile["bio"] = ""; profile["pronouns"] = ""; }
        if (data.ContainsKey("guild_member_profile"))
        {
            var member = data.GetValueOrDefault("guild_member") as Dictionary<string,object?>;
            data["guild_member_profile"] = new { guild_id = member?.GetValueOrDefault("guild_id"), accent_color = (int?)null, banner = member?.GetValueOrDefault("banner"), bio = "" };
        }
        data["connected_accounts"] = Array.Empty<object>();
        data["badges"] = Array.Empty<object>();
        data["guild_badges"] = Array.Empty<object>();
        data["widgets"] = Array.Empty<object>();
        data["premium_since"] = (long?)null;
        data["premium_guild_since"] = (long?)null;
        data["private"] = true;
    }
    private static Task<IResult> PatchSelf(JsonElement body,HttpContext http,SpacebarDatabase database,SpacebarSessions sessions,IConfiguration config,SpacebarSnowflake snowflakes,CancellationToken ct) => UpdateUser(body,http,database,sessions,config,snowflakes,false,ct);
    private static Task<IResult> PatchProfile(JsonElement body,HttpContext http,SpacebarDatabase database,SpacebarSessions sessions,IConfiguration config,SpacebarSnowflake snowflakes,CancellationToken ct) => UpdateUser(body,http,database,sessions,config,snowflakes,true,ct);

    private static async Task<IResult> UpdateUser(JsonElement body,HttpContext http,SpacebarDatabase database,SpacebarSessions sessions,IConfiguration config,SpacebarSnowflake snowflakes,bool profile,CancellationToken ct)
    {
        Object(body);
        var me=Me(http);
        await using var db=await database.OpenAsync(ct);
        var policy=await Policy.Read(db,config,ct);
        var changes=new Dictionary<string,object?>();
        var images=new List<ProfileImage>();
        var styleFields=new Dictionary<string,JsonElement>();
        long? decorationId=null; bool decorationChanged=false;
        string? supplied=null, newPassword=null, requestedDiscriminator=null;
        string? avatarId=null, avatarDescription=null, nameplateSku=null, effectId=null;
        bool globalNameSet=false, typingSet=false, nameplateSet=false, collectiblesSet=false, effectSet=false;
        string? globalName=null; long? requestedFlags=null; JsonElement typingValue=default, collectiblesValue=default;
        foreach (var p in body.EnumerateObject())
        {
            switch (p.Name)
            {
                case "avatar" when !profile: case "banner":
                    if (p.Value.ValueKind==JsonValueKind.Null) changes[p.Name]=null;
                    else
                    {
                        var image=await DecodeProfileImage(http,p.Name,p.Value);
                        images.Add(image); changes[p.Name]=image.Hash;
                    }
                    break;
                case "avatar_id" when !profile:
                    avatarId = p.Value.ValueKind==JsonValueKind.Null ? null : Text(body,p.Name,64,true);
                    break;
                case "avatar_description" when !profile:
                    avatarDescription = p.Value.ValueKind==JsonValueKind.Null ? null : Text(body,p.Name,1024);
                    break;
                case "global_name" when !profile:
                    globalNameSet=true;
                    globalName = p.Value.ValueKind==JsonValueKind.Null ? null : (Text(body,p.Name,32) ?? "").Trim();
                    if (globalName is { Length: 0 }) globalName=null;
                    break;
                case "flags" when !profile:
                    if (p.Value.ValueKind!=JsonValueKind.Number || !p.Value.TryGetInt64(out var flagValue)) throw Field(p.Name,"BASE_TYPE_INVALID","Expected an integer.");
                    requestedFlags=flagValue; break;
                case "typing_indicator_style" when !profile:
                    typingSet=true; typingValue=p.Value; break;
                case "nameplate_sku_id" when !profile:
                    nameplateSet=true;
                    nameplateSku = p.Value.ValueKind==JsonValueKind.Null ? null : Text(body,p.Name,64,true);
                    if (nameplateSku is { Length: 0 } or "0") nameplateSku=null;
                    break;
                case "collectibles_sku_ids" when profile:
                    collectiblesSet=true; collectiblesValue=p.Value; break;
                case "profile_effect_id" when profile:
                    effectSet=true;
                    effectId = p.Value.ValueKind==JsonValueKind.Null ? null : Text(body,p.Name,64,true);
                    if (effectId is { Length: 0 }) effectId=null;
                    break;
                // @me/index.ts: avatar_decoration_sku_id wins when present, otherwise the
                // legacy avatar_decoration_id is the same SKU field.
                case "avatar_decoration_sku_id" or "avatar_decoration_id" when !profile:
                    if (p.Name == "avatar_decoration_id" && body.TryGetProperty("avatar_decoration_sku_id", out _)) break;
                    decorationChanged=true;
                    if(p.Value.ValueKind!=JsonValueKind.Null)
                    {
                        var value=Text(body,p.Name,20,true);
                        if(!long.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out var sku) || sku<0) throw Field(p.Name,"50057","Invalid SKU.");
                        decorationId=sku==0 ? null : sku;
                    }
                    break;
                case "display_name_font_id" or "display_name_effect_id" or "display_name_colors" when !profile:
                    styleFields[p.Name[13..]]=p.Value; break;
                case "username" when !profile: changes[p.Name]=Username(Text(body,p.Name,256,true)!,policy.Get("limits_user_maxUsername",32)); break;
                case "email" when !profile: changes[p.Name]=Email(Text(body,p.Name,254,true)!); break;
                // users/@me/index.ts validates the discriminator only after loading the
                // account, and only when it differs; keep the raw value until then.
                case "discriminator" when !profile:
                    requestedDiscriminator=Text(body,p.Name,32); break;
                case "bio": changes[p.Name]=Text(body,p.Name,policy.Get("limits_user_maxBio",190)) ?? ""; break;
                // Discord's Modify Current User accepts pronouns as well as the profile route.
                case "pronouns": changes[p.Name]=Text(body,p.Name,policy.Get("limits_user_maxPronouns",40)); break;
                case "accent_color":
                    if (p.Value.ValueKind==JsonValueKind.Null) changes[p.Name]=null;
                    else if (Color(p.Value,out var color)) changes[p.Name]=color;
                    else throw Field(p.Name,"BASE_TYPE_INVALID","Expected an RGB color.");
                    break;
                case "theme_colors":
                    if (p.Value.ValueKind==JsonValueKind.Null) changes[p.Name]=null;
                    else if (p.Value.ValueKind==JsonValueKind.Array && p.Value.GetArrayLength()==2 && p.Value.EnumerateArray().All(v=>Color(v,out _))) changes[p.Name]=p.Value.GetRawText();
                    else throw Field(p.Name,"BASE_TYPE_INVALID","Expected two RGB colors.");
                    break;
                case "primary_guild":
                    if (p.Value.ValueKind==JsonValueKind.Null) changes[p.Name]=null;
                    else if (p.Value.ValueKind==JsonValueKind.Object)
                    {
                        string? identity=p.Value.TryGetProperty("identity_guild_id",out var g)&&g.ValueKind==JsonValueKind.String?g.GetString():null;
                        if (identity is { Length:>0 } && !long.TryParse(identity,NumberStyles.None,CultureInfo.InvariantCulture,out _))
                            throw Field(p.Name,"BASE_TYPE_INVALID","identity_guild_id must be a snowflake string.");
                        bool? enabled=p.Value.TryGetProperty("identity_enabled",out var e)&&e.ValueKind is JsonValueKind.True or JsonValueKind.False?e.ValueKind==JsonValueKind.True:null;
                        changes[p.Name]=JsonSerializer.Serialize(new Dictionary<string,object?>(StringComparer.Ordinal)
                        {
                            ["identity_enabled"]=enabled,["identity_guild_id"]=identity,
                            ["tag"]=p.Value.TryGetProperty("tag",out var t)&&t.ValueKind==JsonValueKind.String?t.GetString():null,
                            ["badge"]=p.Value.TryGetProperty("badge",out var b)&&b.ValueKind==JsonValueKind.String?b.GetString():null,
                        });
                    }
                    else throw Field(p.Name,"BASE_TYPE_INVALID","Expected an object.");
                    break;
                case "password" when !profile: supplied=Text(body,p.Name,72,true); break;
                // Upstream profile PATCH may carry the single-use token mailed to the current address
                // when changing a verified email; consumed inside this transaction below.
                case "email_token" when !profile: break;
                // UserModifySchema declares these, but @me/index.ts never reads them (and the profile
                // schema's popout/emoji fields are ignored by users/#user_id/profile.ts PATCH too), so
                // upstream accepts and discards them. Rejecting them here was stricter than upstream.
                case "code" or "legacy_username" or "date_of_birth" or "primary_guild_id" or "vad_colors"
                    or "push_provider" or "push_token" or "push_voip_provider" or "push_voip_token" when !profile:
                    break;
                case "popout_animation_particle_type" or "emoji_id" when profile:
                    break;
                case "new_password" when !profile: newPassword=Text(body,p.Name,72,true); ValidatePassword(newPassword!,policy.Get("register_password_minLength",8),p.Name); break;
                default: throw Field(p.Name,"BASE_TYPE_INVALID","Unsupported account field.");
            }
        }
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        string? hash; string name,tagNow;
        await using (var cmd=AccountSql.Command(db,"""
            SELECT JSON_VALUE(data,'$.hash'),username,discriminator FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id AND deleted=0 AND disabled=0
              AND EXISTS(SELECT 1 FROM dbo.sessions WHERE user_id=@id AND session_id=@device);
            """,tx,("id",me.UserId),("device",me.DeviceId)))
        await using (var reader=await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return SpacebarHttp.Unauthenticated(http.Request);
            hash=reader.IsDBNull(0)?null:reader.GetString(0); name=reader.GetString(1); tagNow=reader.GetString(2);
        }
        bool sensitive=changes.ContainsKey("email") || changes.ContainsKey("username") || changes.ContainsKey("discriminator") || newPassword is not null;
        if ((sensitive || supplied is not null) && (hash is not null ? !Matches(supplied,hash) : supplied is null)) throw Field("password","INVALID_PASSWORD","Invalid password.");
        if (hash is null && supplied is not null) ValidatePassword(supplied,policy.Get("register_password_minLength",8),"password");
        // users/@me/index.ts:88-90: identity-name moderation on a changed username and on
        // global_name whenever the field is present.
        if (changes.TryGetValue("username", out var incomingName) && incomingName is string renamed && renamed != name)
            await AssertIdentityNameAllowed(db, tx, renamed, "username", ct);
        if (globalNameSet) await AssertIdentityNameAllowed(db, tx, globalName, "global_name", ct);
        // @me/index.ts captures toPublicUser() before the change and broadcasts only when it differs.
        var publicBefore = JsonSerializer.Serialize(await ReadUser(db, me.UserId, false, tx, ct));
        if (decorationChanged)
        {
            // The decoration id is a foreign key into avatar_decorations: when the SKU is not
            // known locally both columns clear together instead of failing the update.
            var decoration = decorationId is long sku ? await DecorationData(db,tx,http.RequestServices,me.UserId,sku,ct) : null;
            changes["avatar_decoration_id"]=decoration is null ? null : decorationId;
            changes["avatar_decoration_data"]=decoration;
        }
        if (styleFields.Count>0) changes["display_name_styles"]=await DisplayStyle(db,tx,me.UserId,styleFields,ct);
        if (avatarId is { Length: > 0 })
        {
            // Pinned @me/index.ts: avatar_id selects a stored gallery entry and wins over a raw avatar upload.
            var recent = await RecentAvatars(db,tx,me.UserId,ct);
            var match = recent.FirstOrDefault(x => x["id"]?.ToString() == avatarId);
            if (match is null) throw Field("avatar_id","UNKNOWN_AVATAR","Unknown avatar");
            changes["avatar"] = match["storage_hash"]?.ToString();
            images.RemoveAll(i => i.Category == "avatars");
        }
        else if (changes.TryGetValue("avatar", out var avatarChange) && avatarChange is string avatarHash)
            await RecordRecentAvatar(db,tx,me.UserId,avatarHash,avatarDescription,snowflakes.Next(),ct);
        if (requestedFlags is long flagBits) changes["flags"] = flagBits;
        if (typingSet) changes["typing_indicator_style"] = await NormalizeTypingIndicator(db,tx,typingValue,ct);
        if (nameplateSet) changes["collectibles"] = await Nameplate(db,tx,http.RequestServices,me.UserId,nameplateSku,ct);
        if (collectiblesSet || effectSet) changes["profile_collectibles"] = await ProfileCollectibles(db,tx,http.RequestServices,me.UserId,collectiblesSet,collectiblesValue,effectSet,effectId,ct);
        if (globalNameSet)
        {
            await using var g = AccountSql.Command(db,"UPDATE dbo.users SET data=JSON_MODIFY(data,'$.global_name',@v) WHERE id=@id;",tx,("v",globalName),("id",me.UserId));
            await g.ExecuteNonQueryAsync(ct);
        }
        if (changes.ContainsKey("email"))
        {
            await CheckEmailChangeToken(db,tx,me.UserId,body,(string)changes["email"]!,ct);
            await using var email=AccountSql.Command(db,"SELECT 1 FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE email=@email AND id<>@id;",tx,("email",changes["email"]),("id",me.UserId));
            if (await email.ExecuteScalarAsync(ct) is not null) throw Field("email","EMAIL_ALREADY_REGISTERED","Email is already registered.");
            // discord-oss users/@me/index.ts:146 always marks an account unverified when the email
            // changes, even if the old address was verified; the mailed token only authorises the
            // change, it does not prove the new address. The verification email follows below.
            changes["verified"]=false;
        }
        // users/@me/index.ts:154-194, in order: the username branch (pomelo collision, or a
        // legacy tag collision that allocates a free discriminator), then the explicit
        // discriminator branch.
        string effectiveName = changes.TryGetValue("username", out var renamedValue) && renamedValue is string renamedName ? renamedName : name;
        if (effectiveName != name)
        {
            if (tagNow == "0")
            {
                PomeloValidate(effectiveName);
                if (await UsernameTaken(db, tx, effectiveName, me.UserId, ct))
                    throw Field("username","USERNAME_ALREADY_TAKEN","Username is unavailable. Try adding numbers, letters, underscores _ , or periods.");
            }
            else
            {
                string desired = requestedDiscriminator is { Length: > 0 } requested ? requested : tagNow;
                if (await TagTaken(db, tx, effectiveName, desired, me.UserId, ct))
                {
                    string? generated = await GenerateDiscriminator(db, tx, effectiveName, me.UserId, policy, ct);
                    if (generated is null) throw Field("username","USERNAME_TOO_MANY_USERS","Too many users have this username.");
                    changes["discriminator"] = generated;
                }
            }
        }
        if (requestedDiscriminator is { Length: > 0 } discriminator
            && discriminator != (changes.TryGetValue("discriminator", out var allocated) ? allocated as string : tagNow))
        {
            if (!Regex.IsMatch(discriminator, @"^[0-9]{4}$"))
                throw Field("discriminator","INVALID_DISCRIMINATOR","Discriminator must be 4 digits.");
            if (await TagTaken(db, tx, effectiveName, discriminator, me.UserId, ct))
                throw Field("discriminator","INVALID_DISCRIMINATOR","This discriminator is already in use.");
            changes["discriminator"] = discriminator;
        }
        if (changes.Count!=0)
        {
            // The column set is the closed switch above, so this is one UPDATE of those properties on
            // the caller's connection and Serializable transaction (the account row is already locked).
            await WriteUserChanges(db, tx, me.UserId, changes, ct);
        }
        if (changes.TryGetValue("email", out var newAddress))
        {
            await using var revokeMail = AccountSql.Command(db, "UPDATE dbo.users SET data=JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(data,'$.reset_mail',NULL),'$.verify_mail',NULL),'$.backup_challenge',NULL) WHERE id=@id;", tx, ("id", me.UserId));
            await revokeMail.ExecuteNonQueryAsync(ct);
            if (changes["verified"] is false)
            {
                var mailer = await AccountMailer.Open(db, tx, config, ct);
                await SendEmailChangeAction(db, tx, mailer, me.UserId, (string)newAddress!, ct);
            }
        }
        string? newToken=null;
        if (newPassword is not null || (hash is null && supplied is not null))
        {
            await using var reset=AccountSql.Command(db,"""
                UPDATE dbo.users SET data=JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(data,'$.hash',@hash),'$.valid_tokens_since',CONVERT(varchar(33),SYSUTCDATETIME(),126)+'Z'),'$.reset_mail',NULL),'$.legacy_disabled',CAST(1 AS bit)),totp_last_ticket=NULL WHERE id=@id;
                DELETE FROM dbo.sessions WHERE user_id=@id;
                """,tx,("hash",BCrypt.Net.BCrypt.HashPassword(newPassword ?? supplied!,12)),("id",me.UserId));
            await reset.ExecuteNonQueryAsync(ct);
            newToken=await sessions.IssueAsync(db,tx,me.UserId,Ip(http),ct);
        }
        var result=await ReadUser(db,me.UserId,true,tx,ct);
        result["authenticator_types"]=await AuthenticatorTypes(db,tx,me.UserId,ct);
        if (images.Count>0)
        {
            var store=new MediaStore(config,http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath);
            foreach (var image in images) await store.Write($"{image.Category}/{AccountSql.Id(me.UserId)}/{image.Hash}",image.Bytes,ct);
        }
        await tx.CommitAsync(ct);
        // @me/index.ts password change -> revokeSessions -> revokeStaleE2eeDevices (after the commit).
        if (newToken is not null) await E2eeEndpoints.RevokeStaleE2eeDevices(db, me.UserId, http.RequestServices, ct);
        http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(me.UserId,"USER_UPDATE",new Dictionary<string,object?>(result));
        // @me/index.ts:319-324: public-user fan-out, then the cross-guild profile automod pass,
        // then the required-action notice when the email changed.
        var publicAfter = JsonSerializer.Serialize(await ReadUser(db, me.UserId, false, null, ct));
        if (publicAfter != publicBefore) await BroadcastUserUpdate(db, null, http, me.UserId, snowflakes, ct);
        if (changes.ContainsKey("username") || globalNameSet) await CheckProfileAcrossGuilds(db, null, http, me.UserId, snowflakes, ct);
        if (changes.ContainsKey("email")) await EmitRequiredAction(db, null, http, config, me.UserId, ct);
        if (newToken is not null) result["token"]=newToken;
        return Results.Json(profile ? await ProfileMetadata(db,null,me.UserId,result,ct) : result);
    }
    // users/@me/index.ts -> Pomelo.validate.
    private static void PomeloValidate(string username)
    {
        if (username.Length is < 2 or > 32)
            throw Field("username","BASE_TYPE_BAD_LENGTH","Must be between 2 and 32 in length.");
        if (!Regex.IsMatch(username, @"^[a-z0-9_.]+$") || username.Contains(".."))
            throw Field("username","USERNAME_INVALID_CHARACTERS","Username can only contain lowercase letters, numbers, underscores and periods, without consecutive periods.");
    }

    // User.isUsernameTaken: pomelo names are unique case-insensitively among humans.
    private static async Task<bool> UsernameTaken(SqlConnection db, SqlTransaction tx, string username, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db,"SELECT 1 FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE LOWER(username)=LOWER(@name) AND bot=0 AND id<>@id;",tx,("name",username),("id",id));
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<bool> TagTaken(SqlConnection db, SqlTransaction tx, string username, string discriminator, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db,"SELECT 1 FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE username=@name AND discriminator=@tag AND id<>@id;",tx,("name",username),("tag",discriminator),("id",id));
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    // User.generateDiscriminator: incremental when configured, otherwise up to 15 random tries.
    private static async Task<string?> GenerateDiscriminator(SqlConnection db, SqlTransaction tx, string username, long id, Policy policy, CancellationToken ct)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        await using (var cmd = AccountSql.Command(db,"SELECT discriminator FROM dbo.users WITH (UPDLOCK) WHERE username=@name AND id<>@id;",tx,("name",username),("id",id)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) used.Add(reader.GetString(0));
        if (used.Count >= 9999) return null;
        if (policy.Get("register_incrementingDiscriminators", false))
        {
            int highest = used.Select(x => int.TryParse(x, out var n) ? n : 0).DefaultIfEmpty(0).Max();
            int next = highest + 1;
            return next >= 10000 ? null : next.ToString("D4", CultureInfo.InvariantCulture);
        }
        for (int tries = 0; tries < 15; tries++)
        {
            var candidate = RandomNumberGenerator.GetInt32(1, 10000).ToString("D4", CultureInfo.InvariantCulture);
            if (!used.Contains(candidate)) return candidate;
        }
        return null;
    }

    // Same verify-mail challenge as AccountRecovery.SendAction, but the UPDATE has no OUTPUT clause:
    // SQL Server rejects OUTPUT without INTO on dbo.users because of its INSTEAD OF DELETE trigger.
    // The row count replaces the OUTPUT row, and the username is read after the update.
    private static async Task SendEmailChangeAction(SqlConnection db, SqlTransaction tx, AccountMailer mailer, long user, string email, CancellationToken ct)
    {
        var path = "$.verify_mail";
        var token = AccountSql.Id(user) + "." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var challenge = JsonSerializer.Serialize(new { hash = TicketHash(token), email, created = now, expires = now + 86400 });
        await using (var update = AccountSql.Command(db, """
            UPDATE dbo.users SET data=JSON_MODIFY(data,@path,JSON_QUERY(@challenge))
            WHERE id=@id AND email=@email AND (JSON_VALUE(data,@address)<>@email OR COALESCE(TRY_CONVERT(bigint,JSON_VALUE(data,@created)),0)<@cutoff);
            """, tx, ("path", path), ("challenge", challenge), ("id", user), ("email", email),
                ("address", path + ".email"), ("created", path + ".created"), ("cutoff", now - 60)))
            if (await update.ExecuteNonQueryAsync(ct) != 1) return; // A recent, usable challenge is already in the inbox.
        await using var who = AccountSql.Command(db, "SELECT username FROM dbo.users WHERE id=@id;", tx, ("id", user));
        if (await who.ExecuteScalarAsync(ct) is not string username) return;
        string link = new Uri(mailer.Origin, "/verify-email").AbsoluteUri + "#token=" + token;
        await mailer.Send(MailType.VerifyEmail, email, username, null, user, link, ct);
    }

    // The closed set of PATCH keys, written as one parameterized UPDATE on the caller's locked row.
    // Raw SQL avoids EF's OUTPUT clause, which SQL Server rejects on dbo.users because of its
    // INSTEAD OF DELETE trigger (tr_users_delete).
    private static async Task WriteUserChanges(SqlConnection db, SqlTransaction tx, long userId, Dictionary<string,object?> changes, CancellationToken ct)
    {
        var sets = new List<string>();
        var parameters = new List<(string Name, object? Value)> { ("id", userId) };
        foreach (var (key, value) in changes)
        {
            if (key == "flags")
            {
                sets.Add("[flags]=([flags] & ~@mutable) | (@flags & @mutable)");
                parameters.Add(("flags", value));
                parameters.Add(("mutable", MutableFlags));
                continue;
            }
            var column = key switch
            {
                "avatar" => "avatar", "banner" => "banner", "avatar_decoration_id" => "avatar_decoration_id",
                "avatar_decoration_data" => "avatar_decoration_data", "display_name_styles" => "display_name_styles",
                "username" => "username", "email" => "email", "discriminator" => "discriminator", "bio" => "bio",
                "pronouns" => "pronouns", "accent_color" => "accent_color", "theme_colors" => "theme_colors",
                "primary_guild" => "primary_guild", "verified" => "verified", "typing_indicator_style" => "typing_indicator_style",
                "collectibles" => "collectibles", "profile_collectibles" => "profile_collectibles",
                _ => throw new InvalidOperationException("Unsupported account field " + key)
            };
            sets.Add("[" + column + "]=@" + column);
            parameters.Add((column, value));
        }
        await using var cmd = AccountSql.Command(db, $"UPDATE dbo.users SET {string.Join(',', sets)} WHERE id=@id;", tx, parameters.ToArray());
        await cmd.ExecuteNonQueryAsync(ct);
    }
    private static async Task<JsonArray> RecentAvatars(SqlConnection db, SqlTransaction tx, long userId, CancellationToken ct)
    {
        string? raw;
        await using (var ef = EfAccountReads.Bound(db, tx))
            raw = await EfAccountReads.RecentAvatars(ef, userId, ct);
        return raw is null ? [] : JsonNode.Parse(raw) as JsonArray ?? [];
    }

    // Pinned @me/index.ts: prepend the uploaded avatar, drop an older copy of the same hash, keep ten.
    private static async Task RecordRecentAvatar(SqlConnection db, SqlTransaction tx, long userId, string hash, string? description, long id, CancellationToken ct)
    {
        var recent = await RecentAvatars(db, tx, userId, ct);
        var next = new JsonArray { new JsonObject { ["id"] = AccountSql.Id(id), ["storage_hash"] = hash, ["description"] = description } };
        foreach (var entry in recent)
            if (entry?["storage_hash"]?.ToString() != hash && next.Count < 10) next.Add(entry?.DeepClone());
        await using (var ef = EfAccountReads.Bound(db, tx))
            await EfAccountReads.SetRecentAvatars(ef, userId, next.ToJsonString(), ct);
    }

    private static string? CleanTypingText(string? value)
    {
        if (value is null) return null;
        var text = Regex.Replace(value, @"\s+", " ");
        text = Regex.Replace(text, @"[\p{Cc}\p{Cf}]", "");
        text = string.Concat(text.Trim().EnumerateRunes().Take(32).Select(r => r.ToString())).Trim();
        return text.Length == 0 ? null : text;
    }

    private static string CleanUnicodeEmoji(string value)
    {
        var emoji = new string(value.Trim().Where(c => c is '\u200d' or '\ufe0f' or '\u20e3' ||
            char.GetUnicodeCategory(c) is not (UnicodeCategory.Control or UnicodeCategory.Format)).ToArray());
        var runes = emoji.EnumerateRunes().ToArray();
        bool pictographic = runes.Any(r => Rune.GetUnicodeCategory(r) == UnicodeCategory.OtherSymbol || r.Value == 0x20e3 || r.Value is >= 0x1F1E6 and <= 0x1F1FF);
        if (runes.Length == 0 || runes.Length > 16 || !pictographic || Regex.IsMatch(emoji, @"\s") || Regex.IsMatch(emoji, @"[\p{L}\p{N}]{2,}"))
            throw new AccountError(Error(400, 0, "Pick emojis for the typing indicator"));
        return emoji;
    }

    // Pinned typingIndicator.ts normalizeTypingIndicatorStyle.
    private static async Task<string?> NormalizeTypingIndicator(SqlConnection db, SqlTransaction tx, JsonElement value, CancellationToken ct)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        AccountError Invalid() => new(Error(400, 0, "Pick emojis for the typing indicator"));
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var emojis = new JsonArray();
        if (value.TryGetProperty("emojis", out var requested) && requested.ValueKind != JsonValueKind.Null)
        {
            if (requested.ValueKind != JsonValueKind.Array) throw Invalid();
            var items = requested.EnumerateArray().Take(3).ToArray();
            var customIds = items.Where(x => x.ValueKind == JsonValueKind.Object && x.TryGetProperty("custom_emoji_id", out var c) && c.ValueKind == JsonValueKind.String)
                .Select(x => x.GetProperty("custom_emoji_id").GetString()!).Where(x => long.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                .Select(x => long.Parse(x, CultureInfo.InvariantCulture)).Distinct().ToArray();
            var known = new Dictionary<long, bool>();
            if (customIds.Length > 0)
            {
                await using var cmd = AccountSql.Command(db, "SELECT id,animated FROM dbo.emojis WHERE id IN (SELECT TRY_CONVERT(bigint,value) FROM OPENJSON(@ids));",
                    tx, ("ids", JsonSerializer.Serialize(customIds)));
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) known[reader.GetInt64(0)] = !reader.IsDBNull(1) && reader.GetBoolean(1);
            }
            foreach (var item in items)
            {
                if (item.ValueKind != JsonValueKind.Object) throw Invalid();
                if (item.TryGetProperty("custom_emoji_id", out var custom) && custom.ValueKind == JsonValueKind.String &&
                    custom.GetString() is { Length: > 0 } customId && long.TryParse(customId, NumberStyles.None, CultureInfo.InvariantCulture, out var customKey))
                {
                    if (!known.TryGetValue(customKey, out var animated)) throw new AccountError(Error(400, 0, "That custom emoji doesn't exist"));
                    emojis.Add(new JsonObject { ["custom_emoji_id"] = AccountSql.Id(customKey), ["animated"] = animated });
                }
                else if (item.TryGetProperty("unicode_emoji", out var unicode) && unicode.ValueKind == JsonValueKind.String)
                    emojis.Add(new JsonObject { ["unicode_emoji"] = CleanUnicodeEmoji(unicode.GetString()!) });
                else throw Invalid();
            }
        }
        int Number(string name, int maximum)
        {
            if (!value.TryGetProperty(name, out var node) || node.ValueKind == JsonValueKind.Null) return 0;
            if (node.ValueKind != JsonValueKind.Number || !node.TryGetInt32(out var n)) throw Invalid();
            return Math.Clamp(n, 0, maximum);
        }
        var animation = Number("animation", 3);
        var suggestion = Number("typing_suggestion", 7);
        var customText = CleanTypingText(value.TryGetProperty("custom_text", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null);
        if (emojis.Count == 0 && animation == 0 && suggestion == 0 && customText is null) return null;
        return new JsonObject { ["emojis"] = emojis, ["animation"] = animation, ["typing_suggestion"] = suggestion, ["custom_text"] = customText }.ToJsonString();
    }

    // Resolves a SKU from the store catalogue. type is the upstream CollectibleItemType (0 decoration,
    // 1 profile effect, 2 nameplate, 3 profile frame); null accepts any type.
    // A collectible can be a seeded store_items row, a shop product that only exists as a granted
    // store_skus row, or a mirrored product that was never materialized. Asset is only set for rows
    // that carry art (decorations/nameplates); profile effects and frames need just id/type.
    internal static Task<(long Id, int Type, string Name, string Label, string? Palette, string? Asset)?> AdminStoreItem(
        SqlConnection db, SqlTransaction tx, IServiceProvider services, string sku, CancellationToken ct) => StoreItem(db, tx, services, sku, null, ct);

    private static async Task<(long Id, int Type, string Name, string Label, string? Palette, string? Asset)?> StoreItem(
        SqlConnection db, SqlTransaction tx, IServiceProvider? services, string sku, int? type, CancellationToken ct)
    {
        if (!long.TryParse(sku, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0) return null;
        await using (var cmd = AccountSql.Command(db, """
            SELECT id,type,name,ISNULL(label,''),JSON_VALUE(data,'$.palette'),
                   COALESCE(JSON_VALUE(data,'$.assets.animated'),JSON_VALUE(data,'$.assets.static'))
            FROM dbo.store_items WHERE id=@id;
            """, tx, ("id", id)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct))
            {
                var seeded = (reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5));
                if (type is null || type == seeded.Item2) return seeded;
            }
        // Embedded collectibles mirror: the authoritative art/label source for shop products,
        // including ones that were also materialized as store_skus rows by the grant path.
        if (services is not null && CommunityEndpoints.MirroredProduct(services, sku) is { } product)
        {
            var productType = product.GetValueOrDefault("type") is int value ? value : -1;
            if (type is null || type == productType)
            {
                var item = product.GetValueOrDefault("items") is object[] { Length: > 0 } items ? items[0] as Dictionary<string, object?> : null;
                return (id, productType, product.GetValueOrDefault("name") as string ?? sku,
                    item?.GetValueOrDefault("label") as string ?? "", item?.GetValueOrDefault("palette") as string,
                    item?.GetValueOrDefault("asset") as string);
            }
        }
        await using (var cmd = AccountSql.Command(db, "SELECT id,type,name FROM dbo.store_skus WHERE id=@id;", tx, ("id", id)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct))
            {
                // store_skus.id is a varchar; store_items.id is bigint.
                var granted = (Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture), reader.GetInt32(1), reader.GetString(2), "", (string?)null, (string?)null);
                if (type is null || type == granted.Item2) return granted;
            }
        return null;
    }

    private static async Task<string> Nameplate(SqlConnection db, SqlTransaction tx, IServiceProvider? services, long userId, string? sku, CancellationToken ct)
    {
        string? current;
        await using (var read = AccountSql.Command(db, "SELECT collectibles FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id;", tx, ("id", userId)))
            current = await read.ExecuteScalarAsync(ct) as string;
        var node = current is not null && JsonNode.Parse(current) is JsonObject stored ? stored : new JsonObject();
        var item = sku is null ? null : await StoreItem(db, tx, services, sku, 2, ct);
        // A null SKU clears the nameplate; a supplied SKU must exist.
        if (sku is not null && item is null) throw Field("nameplate_sku_id", "50057", "Invalid SKU.");
        if (item is not { } plate) node["nameplate"] = null;
        else node["nameplate"] = new JsonObject {
            ["asset"] = plate.Asset ?? "nameplates/custom/" + AccountSql.Id(plate.Id) + "/", ["sku_id"] = AccountSql.Id(plate.Id),
            ["label"] = plate.Label, ["palette"] = plate.Palette ?? "", ["expires_at"] = null
        };
        return node.ToJsonString();
    }

    private static void RemoveCollectibleType(JsonArray items, int type)
    {
        for (var i = items.Count - 1; i >= 0; i--)
            if (items[i]?["type"] is JsonNode value && int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var found) && found == type)
                items.RemoveAt(i);
    }

    private static async Task<string> ProfileCollectibles(SqlConnection db, SqlTransaction tx, IServiceProvider? services, long userId,
        bool replace, JsonElement skuIds, bool effectChanged, string? effectId, CancellationToken ct)
    {
        string? current;
        await using (var read = AccountSql.Command(db, "SELECT profile_collectibles FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id;", tx, ("id", userId)))
            current = await read.ExecuteScalarAsync(ct) as string;
        var items = current is not null && JsonNode.Parse(current) is JsonArray stored ? stored : new JsonArray();
        if (replace)
        {
            if (skuIds.ValueKind == JsonValueKind.Null) items = new JsonArray();
            else if (skuIds.ValueKind == JsonValueKind.Array)
            {
                items = new JsonArray();
                foreach (var entry in skuIds.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String) throw Field("collectibles_sku_ids", "BASE_TYPE_INVALID", "Expected a list of SKU strings.");
                    var sku = entry.GetString()!;
                    // Unknown SKUs from the client's cache are dropped, not fatal to the save.
                    var item = await StoreItem(db, tx, services, sku, 0, ct) ?? await StoreItem(db, tx, services, sku, 1, ct)
                        ?? await StoreItem(db, tx, services, sku, 2, ct) ?? await StoreItem(db, tx, services, sku, 3, ct);
                    if (item is not { } owned) continue;
                    RemoveCollectibleType(items, owned.Type);
                    items.Add(new JsonObject { ["sku_id"] = AccountSql.Id(owned.Id), ["type"] = owned.Type, ["expires_at"] = null });
                }
            }
            else throw Field("collectibles_sku_ids", "BASE_TYPE_INVALID", "Expected a list of SKU strings.");
        }
        if (effectChanged)
        {
            RemoveCollectibleType(items, 1);
            if (effectId is not null)
            {
                if (await StoreItem(db, tx, services, effectId, 1, ct) is not { } effect) throw Field("profile_effect_id", "50057", "Invalid SKU.");
                items.Add(new JsonObject { ["sku_id"] = AccountSql.Id(effect.Id), ["type"] = effect.Type, ["expires_at"] = null });
            }
        }
        return items.ToJsonString();
    }

    private static bool Color(JsonElement v,out int color)
    {
        color=0;
        return v.ValueKind==JsonValueKind.Number && v.TryGetInt32(out color) && color is >=0 and <=0xFFFFFF;
    }

    private static async Task<IResult> Disable(JsonElement body,HttpContext http,SpacebarDatabase database,CancellationToken ct)
    {
        var supplied=Text(body,"password",72); var me=Me(http);
        await using var db=await database.OpenAsync(ct);
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var lookup=AccountSql.Command(db,"SELECT JSON_VALUE(data,'$.hash'),mfa_enabled FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id;",tx,("id",me.UserId));
        string? hash; bool mfa;
        await using (var reader=await lookup.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return Error(404,10013,"Unknown User");
            hash=reader.IsDBNull(0)?null:reader.GetString(0); mfa=reader.GetBoolean(1);
        }
        if (hash is not null && !Matches(supplied,hash)) return Error(400,50018,"Password does not match.");
        // requireAccountPassword: an MFA-enabled account also needs a recent mfa_verified ticket.
        if (mfa && !await HasRecentMfa(db,tx,http,me.UserId,ct)) return Error(401,60003,"Two factor is required for this operation");
        await using var update=AccountSql.Command(db,"UPDATE dbo.users SET disabled=1,totp_last_ticket=NULL,data=JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(data,'$.legacy_disabled',CAST(1 AS bit)),'$.reset_mail',NULL),'$.backup_challenge',NULL) WHERE id=@id; DELETE FROM dbo.sessions WHERE user_id=@id;",tx,("id",me.UserId));
        await update.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        // disable.ts -> revokeSessions -> revokeStaleE2eeDevices.
        await E2eeEndpoints.RevokeStaleE2eeDevices(db, me.UserId, http.RequestServices, ct);
        return Results.NoContent();
    }
    private static async Task<IResult> GetNote(long userId,HttpContext http,SpacebarDatabase database,CancellationToken ct)
    {
        var me=Me(http);
        await using var db=await database.OpenAsync(ct);
        // Pinned notes.ts: an absent note is an empty note, not a 404.
        // Plain autocommit read on the caller's connection.
        string? note;
        await using (var ef = EfAccountReads.Bound(db))
            note = await EfAccountReads.NoteContent(ef, me.UserId, userId, ct);
        return Results.Json(new { note=note ?? "",note_user_id=AccountSql.Id(userId),user_id=AccountSql.Id(me.UserId) });
    }
    private static async Task<IResult> PutNote(long userId,JsonElement body,HttpContext http,SpacebarDatabase database,SpacebarSnowflake snowflakes,CancellationToken ct)
    {
        string? note=Text(body,"note",1024);
        await using var db=await database.OpenAsync(ct);
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        await using var cmd=AccountSql.Command(db,"""
            IF NOT EXISTS (SELECT 1 FROM dbo.users WHERE id=@target) SELECT 0;
            ELSE BEGIN
              IF @note IS NULL OR @note=N'' DELETE FROM dbo.notes WHERE owner_id=@me AND target_id=@target;
              ELSE BEGIN
                UPDATE dbo.notes WITH (UPDLOCK,HOLDLOCK) SET content=@note WHERE owner_id=@me AND target_id=@target;
                IF @@ROWCOUNT=0 INSERT dbo.notes (id,owner_id,target_id,content) VALUES (@id,@me,@target,@note);
              END;
              SELECT 1;
            END;
            """,tx,("me",Me(http).UserId),("target",userId),("note",note),("id",snowflakes.Next()));
        if ((int)(await cmd.ExecuteScalarAsync(ct))! == 0) return Error(404,10013,"Unknown User");
        await tx.CommitAsync(ct);
        http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(Me(http).UserId,"USER_NOTE_UPDATE",new { note, id=AccountSql.Id(userId) });
        return Results.NoContent();
    }
}
