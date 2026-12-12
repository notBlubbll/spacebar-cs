// SPDX-License-Identifier: AGPL-3.0-or-later
// Canary-client channel routes (spacebarchat/missing-routes "channels" batch).
//
// These endpoints are client-internal: none are in discord-oss. Where the native schema has a
// natural home (threads for conversations, dbo.config for safety-warning state, voice_states for
// voice snapshots, guilds for directory entries, store_skus/entitlements for the store surface,
// lobbies for linked-lobby, e2ee_identities for public keys) the handler reads or writes it; the
// remaining provider/experimental routes return the documented empty shape and are marked
// "unverified:" below.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{
    private const ulong SendMessages = 1UL << 11;
    private const string ChannelPath = "/api/channels/{id}";

    static partial void RegisterChannelsMissing()
    {
        Handle(ChannelPath + "/add-safety-warning", AddSafetyWarning);
        Handle(ChannelPath + "/application-commands/search", ApplicationCommandsSearch);
        Handle(ChannelPath + "/clips-remote-trigger", ClipsRemoteTrigger);
        Handle(ChannelPath + "/conversations", Conversations);
        Handle(ChannelPath + "/conversations/{id2}", Conversation);
        Handle(ChannelPath + "/conversations/{id2}/messages", ConversationMessages);
        Handle(ChannelPath + "/convert", ConvertChannel);
        Handle(ChannelPath + "/custom-call-sounds", CustomCallSounds);
        Handle(ChannelPath + "/directory-entries/counts", DirectoryCounts);
        Handle(ChannelPath + "/directory-entries/list", DirectoryList);
        Handle(ChannelPath + "/directory-entries/search", DirectorySearch);
        Handle(ChannelPath + "/directory-entry/{id2}", DirectoryEntry);
        Handle(ChannelPath + "/follower-message-stats", FollowerMessageStats);
        Handle(ChannelPath + "/icons/{id2}.jpg", ChannelIcon);
        Handle(ChannelPath + "/integrations/{id2}", ChannelIntegration);
        Handle(ChannelPath + "/linked-lobby", LinkedLobby);
        Handle(ChannelPath + "/media-post-preview", MediaPostPreview);
        Handle(ChannelPath + "/safety-warning/report-false-positive", SafetyWarningFalsePositive);
        Handle(ChannelPath + "/safety-warnings", SafetyWarnings);
        Handle(ChannelPath + "/safety-warnings/ack", SafetyWarningsAck);
        Handle(ChannelPath + "/send-soundboard-echo", SendSoundboardEcho);
        Handle(ChannelPath + "/store-listing", StoreListing);
        Handle(ChannelPath + "/store-listing/entitlement-grant", EntitlementGrant);
        Handle(ChannelPath + "/store-listings/{id2}", StoreListingSku);
        Handle(ChannelPath + "/voice-hangout", VoiceHangout);
        Handle(ChannelPath + "/voice-history", VoiceHistory);
        Handle("/api/messages-log/guild-channels/get", MessageLogGuildChannels);
        Handle("/api/messages-log/private-channels/get", MessageLogPrivateChannels);
        Handle("/api/mod-report/{id}/close", r => ModReport(r, close: true));
        Handle("/api/mod-report/{id}/reopen", r => ModReport(r, close: false));
        Handle("/api/threads/bulk", ThreadsBulk);
        Handle("/api/voice/{id}/match-public-key", MatchPublicKey);
        Handle("/api/voice/public-keys", VoicePublicKeys);
    }

    // ---- shared plumbing -------------------------------------------------------------------

    private sealed class MissingError(int status, int code, string message) : Exception(message)
    {
        public int Status { get; } = status;
        public int Code { get; } = code;
    }

    private sealed class Ctx(HttpContext http, SqlConnection db, long user)
    {
        public HttpContext Http { get; } = http;
        public SqlConnection Db { get; } = db;
        public long User { get; } = user;
        public CancellationToken Ct => Http.RequestAborted;
        public string? Route(string key) => Http.Request.RouteValues[key]?.ToString();
        public string RouteText(string key) => Route(key) ?? "";
        public long RouteId(string key) =>
            long.TryParse(Route(key), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
                ? id : throw Invalid($"{key} must be a decimal snowflake");

        private SqlCommand Command(string sql, (string Name, object? Value)[] args)
        {
            var cmd = Db.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            return cmd;
        }

        public async Task<List<T>> Rows<T>(string sql, Func<SqlDataReader, T> read, params (string, object?)[] args)
        {
            using var cmd = Command(sql, args);
            await using var reader = await cmd.ExecuteReaderAsync(Ct);
            var rows = new List<T>();
            while (await reader.ReadAsync(Ct)) rows.Add(read(reader));
            return rows;
        }

        public async Task<int> Execute(string sql, params (string, object?)[] args)
        {
            using var cmd = Command(sql, args);
            return await cmd.ExecuteNonQueryAsync(Ct);
        }

        public async Task<object?> Scalar(string sql, params (string, object?)[] args)
        {
            using var cmd = Command(sql, args);
            var result = await cmd.ExecuteScalarAsync(Ct);
            return result is DBNull ? null : result;
        }

        public async Task<JsonObject> Body()
        {
            if (Http.Request.ContentLength is null or 0) return new JsonObject();
            if (Http.Request.HasFormContentType) return new JsonObject();
            try { return await JsonNode.ParseAsync(Http.Request.Body, cancellationToken: Ct) as JsonObject ?? new JsonObject(); }
            catch (JsonException) { throw Invalid("Invalid JSON body"); }
        }
    }

    private static MissingError Invalid(string message) => new(400, 50035, message);

    private static Task<IResult> WithDb(HttpContext http, Func<Ctx, Task<IResult>> handler) => Run(http, handler);

    private static async Task<IResult> Run(HttpContext http, Func<Ctx, Task<IResult>> handler)
    {
        var user = await User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        try { return await handler(new Ctx(http, db, user.Value)); }
        catch (MissingError error) { return Results.Json(new { code = error.Code, message = error.Message }, statusCode: error.Status); }
        catch (BadHttpRequestException error) { return Results.Json(new { code = 50035, message = error.Message }, statusCode: error.StatusCode); }
        catch (SqlException error) { return Results.Json(new { code = 0, message = error.Message }, statusCode: 500); }
        catch (JsonException) { return Results.Json(new { code = 50035, message = "Invalid JSON body" }, statusCode: 400); }
    }

    private static long Next(Ctx c) => c.Http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next();
    private static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);
    private static string Now() => DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
    private static string? Str(SqlDataReader row, int i) => row.IsDBNull(i) ? null : row.GetValue(i).ToString();
    private static long? Long(SqlDataReader row, int i) => row.IsDBNull(i) ? null : Convert.ToInt64(row.GetValue(i), CultureInfo.InvariantCulture);
    private static int Int(SqlDataReader row, int i) => row.IsDBNull(i) ? 0 : Convert.ToInt32(row.GetValue(i), CultureInfo.InvariantCulture);
    private static bool Bool(SqlDataReader row, int i) => !row.IsDBNull(i) && Convert.ToBoolean(row.GetValue(i), CultureInfo.InvariantCulture);
    private static string? Utc(SqlDataReader row, int i) => row.IsDBNull(i) ? null : DateTime.SpecifyKind(row.GetDateTime(i), DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);
    private static string? Unix(SqlDataReader row, int i) => row.IsDBNull(i) ? null : DateTimeOffset.FromUnixTimeSeconds(row.GetInt64(i)).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    private static JsonNode? Node(SqlDataReader row, int i)
    {
        if (row.IsDBNull(i)) return null;
        var text = row.GetValue(i) as string;
        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
    }

    private sealed record ChannelRow(long Id, long? Guild, int Type, long? Parent, string? Name, string? Icon)
    {
        public bool IsThread => Type is 10 or 11 or 12;
    }

    private static async Task<ChannelRow> RequireChannel(Ctx c, long id, ulong permission = 0)
    {
        var rows = await c.Rows("SELECT id,guild_id,type,parent_id,name,icon FROM dbo.channels WHERE id=@id",
            row => new ChannelRow(row.GetInt64(0), Long(row, 1), Int(row, 2), Long(row, 3), Str(row, 4), Str(row, 5)),
            ("@id", id));
        var channel = rows.SingleOrDefault() ?? throw new MissingError(404, 10003, "Unknown Channel");
        if (!await ChannelAccess.HasAsync(c.Db, c.User, id, permission, c.Ct))
            throw new MissingError(403, 50001, "Missing Access");
        return channel;
    }

    // ---- message projection (the subset a canary client needs for previews/conversations) ----

    private static JsonObject MessageJson(SqlDataReader row) => new()
    {
        ["id"] = Str(row, 0), ["channel_id"] = Str(row, 1), ["guild_id"] = Str(row, 2),
        ["author"] = row.IsDBNull(16) ? null : new JsonObject
        {
            ["id"] = Str(row, 3), ["username"] = Str(row, 16), ["discriminator"] = Str(row, 17),
            ["avatar"] = Str(row, 18), ["bot"] = Bool(row, 19)
        },
        ["content"] = Str(row, 4), ["timestamp"] = Utc(row, 5), ["edited_timestamp"] = Utc(row, 6),
        ["type"] = Int(row, 7), ["tts"] = Bool(row, 8), ["mention_everyone"] = Bool(row, 9),
        ["embeds"] = Node(row, 10) ?? new JsonArray(), ["reactions"] = Node(row, 11) ?? new JsonArray(),
        ["flags"] = Int(row, 12), ["pinned"] = !row.IsDBNull(13),
        ["components"] = Node(row, 14) ?? new JsonArray(), ["poll"] = Node(row, 15),
        ["attachments"] = new JsonArray(), ["mentions"] = new JsonArray(), ["mention_roles"] = new JsonArray()
    };

    private const string MessageSelect = """
        SELECT m.id,m.channel_id,m.guild_id,m.author_id,m.content,m.timestamp,m.edited_timestamp,m.type,m.tts,m.mention_everyone,
          m.embeds,m.reactions,m.flags,m.pinned_at,m.components,m.poll,
          u.username,u.discriminator,u.avatar,u.bot
        FROM dbo.messages m LEFT JOIN dbo.users u ON u.id=m.author_id
        """;

    private static Task<List<JsonObject>> Messages(Ctx c, long channel) =>
        c.Rows(MessageSelect + " WHERE m.channel_id=@c ORDER BY m.id DESC", MessageJson, ("@c", channel));

    // ---- safety warnings -------------------------------------------------------------------

    private static string WarningsKey(long channel) => "missing:safety-warnings:" + Id(channel);

    private static async Task<JsonArray> Warnings(Ctx c, long channel)
    {
        var raw = await c.Scalar("SELECT [value] FROM dbo.config WHERE [key]=@k", ("@k", WarningsKey(channel))) as string;
        return string.IsNullOrWhiteSpace(raw) ? new JsonArray() : JsonNode.Parse(raw) as JsonArray ?? new JsonArray();
    }

    private static async Task SaveWarnings(Ctx c, long channel, JsonArray warnings) =>
        await c.Execute("""
            UPDATE dbo.config SET [value]=@v WHERE [key]=@k;
            IF @@ROWCOUNT=0 INSERT dbo.config([key],[value]) VALUES(@k,@v);
            """, ("@k", WarningsKey(channel)), ("@v", warnings.ToJsonString()));

    private static Task<IResult> AddSafetyWarning(HttpContext http) => WithDb(http, async c =>
    {
        var channel = await RequireChannel(c, c.RouteId("id"));
        var body = await c.Body();
        var warnings = await Warnings(c, channel.Id);
        var warning = new JsonObject
        {
            ["id"] = Id(Next(c)),
            ["channel_id"] = Id(channel.Id),
            ["warning_type"] = body["warning_type"]?.ToString() ?? "generic",
            ["message"] = body["message"]?.ToString() ?? "This channel may contain content that is not appropriate for everyone.",
            ["created_at"] = Now(),
            ["acknowledged"] = false,
            ["false_positive"] = false
        };
        warnings.Add(warning);
        await SaveWarnings(c, channel.Id, warnings);
        return Results.Json(warning);
    });

    private static Task<IResult> SafetyWarnings(HttpContext http) => WithDb(http, async c =>
    {
        var channel = await RequireChannel(c, c.RouteId("id"));
        if (HttpMethods.IsDelete(c.Http.Request.Method))
        {
            await SaveWarnings(c, channel.Id, new JsonArray());
            return Results.NoContent();
        }
        return Results.Json(await Warnings(c, channel.Id));
    });

    private static Task<IResult> SafetyWarningsAck(HttpContext http) => WithDb(http, async c =>
    {
        var channel = await RequireChannel(c, c.RouteId("id"));
        var warnings = await Warnings(c, channel.Id);
        int acknowledged = 0;
        foreach (var warning in warnings.OfType<JsonObject>())
        {
            warning["acknowledged"] = true;
            acknowledged++;
        }
        await SaveWarnings(c, channel.Id, warnings);
        return Results.Json(new { acknowledged, warnings });
    });

    private static Task<IResult> SafetyWarningFalsePositive(HttpContext http) => WithDb(http, async c =>
    {
        var channel = await RequireChannel(c, c.RouteId("id"));
        var warnings = await Warnings(c, channel.Id);
        int flagged = 0;
        foreach (var warning in warnings.OfType<JsonObject>())
        {
            warning["false_positive"] = true;
            flagged++;
        }
        await SaveWarnings(c, channel.Id, warnings);
        long report = Next(c);
        await c.Execute("""
            INSERT dbo.reports(id,type,status,reporter_id,guild_id,channel_id,reason,created_at)
            VALUES(@id,N'safety_warning',N'open',@u,@g,@c,N'Reported as a false positive',SYSUTCDATETIME());
            """, ("@id", report), ("@u", c.User), ("@g", channel.Guild), ("@c", channel.Id));
        return Results.Json(new { reported = true, report_id = Id(report), warnings_flagged = flagged });
    });

    // ---- conversations (backed by thread channels) -----------------------------------------

    private const string ConversationSelect = """
        SELECT id,type,name,owner_id,parent_id,created_at,last_message_id,message_count,member_count,thread_metadata
        FROM dbo.channels
        """;

    private static JsonObject ConversationJson(SqlDataReader row)
    {
        var metadata = row.IsDBNull(9) ? null : JsonNode.Parse(row.GetString(9)) as JsonObject;
        return new JsonObject
        {
            ["id"] = Str(row, 0), ["channel_id"] = Str(row, 4), ["type"] = Int(row, 1),
            ["name"] = Str(row, 2), ["owner_id"] = Str(row, 3), ["created_at"] = Utc(row, 5),
            ["last_message_id"] = Str(row, 6), ["message_count"] = Int(row, 7),
            ["member_count"] = Int(row, 8),
            ["thread_metadata"] = metadata?.DeepClone(),
            ["archived"] = metadata?["archived"]?.GetValue<bool>() ?? false,
            ["locked"] = metadata?["locked"]?.GetValue<bool>() ?? false
        };
    }

    private static Task<IResult> Conversations(HttpContext http) => WithDb(http, async c =>
    {
        var parent = await RequireChannel(c, c.RouteId("id"));
        if (HttpMethods.IsPost(c.Http.Request.Method))
        {
            if (parent.Guild is null || parent.Type is not (0 or 5 or 15 or 16))
                throw new MissingError(400, 50024, "Cannot execute action on this channel type");
            if (!await ChannelAccess.HasAsync(c.Db, c.User, parent.Id, SendMessages, c.Ct))
                throw new MissingError(403, 50001, "Missing Access");
            var body = await c.Body();
            var name = (body["name"]?.ToString() ?? "conversation").Trim();
            if (name.Length is < 1 or > 100) throw Invalid("name must be between 1 and 100 characters");
            long id = Next(c);
            var now = DateTime.UtcNow;
            var metadata = new JsonObject
            {
                ["archived"] = false, ["locked"] = false, ["auto_archive_duration"] = 1440,
                ["archive_timestamp"] = now.ToString("O", CultureInfo.InvariantCulture),
                ["create_timestamp"] = now.ToString("O", CultureInfo.InvariantCulture)
            };
            await c.Execute("""
                INSERT dbo.channels (id,guild_id,parent_id,owner_id,type,name,created_at,nsfw,flags,permission_overwrites,
                    rate_limit_per_user,thread_metadata,applied_tags,member_count,message_count,total_message_sent)
                VALUES (@id,@g,@c,@u,11,@name,SYSUTCDATETIME(),0,0,N'[]',0,@meta,N'[]',1,0,0);
                INSERT dbo.thread_members (id,member_idx,join_timestamp,muted,flags)
                SELECT @id,m.[index],SYSUTCDATETIME(),0,2 FROM dbo.members m WHERE m.guild_id=@g AND m.id=@u;
                """, ("@id", id), ("@g", parent.Guild), ("@c", parent.Id), ("@u", c.User),
                ("@name", name), ("@meta", metadata.ToJsonString()));
            var created = (await c.Rows(ConversationSelect + " WHERE id=@id", ConversationJson, ("@id", id))).Single();
            return Results.Json(created, statusCode: 201);
        }
        var list = await c.Rows(ConversationSelect + " WHERE parent_id=@c AND type IN (10,11,12) ORDER BY id DESC",
            ConversationJson, ("@c", parent.Id));
        return Results.Json(list);
    });

    private static async Task<ChannelRow> RequireConversation(Ctx c, long parent, long id)
    {
        var rows = await c.Rows("SELECT id,guild_id,type,parent_id,name,icon FROM dbo.channels WHERE id=@id AND parent_id=@p AND type IN (10,11,12)",
            row => new ChannelRow(row.GetInt64(0), Long(row, 1), Int(row, 2), Long(row, 3), Str(row, 4), Str(row, 5)),
            ("@id", id), ("@p", parent));
        var conversation = rows.SingleOrDefault() ?? throw new MissingError(404, 10003, "Unknown Channel");
        if (!await ChannelAccess.HasAsync(c.Db, c.User, conversation.Id, 0, c.Ct))
            throw new MissingError(403, 50001, "Missing Access");
        return conversation;
    }

    private static Task<IResult> Conversation(HttpContext http) => WithDb(http, async c =>
    {
        var parent = await RequireChannel(c, c.RouteId("id"));
        var conversation = await RequireConversation(c, parent.Id, c.RouteId("id2"));
        var result = (await c.Rows(ConversationSelect + " WHERE id=@id", ConversationJson, ("@id", conversation.Id))).Single();
        return Results.Json(result);
    });

    private static Task<IResult> ConversationMessages(HttpContext http) => WithDb(http, async c =>
    {
        var parent = await RequireChannel(c, c.RouteId("id"));
        var conversation = await RequireConversation(c, parent.Id, c.RouteId("id2"));
        return Results.Json(await Messages(c, conversation.Id));
    });

    // ---- application commands / clips ------------------------------------------------------

    private static Task<IResult> ApplicationCommandsSearch(HttpContext http) => WithDb(http, async c =>
    {
        var channel = await RequireChannel(c, c.RouteId("id"));
        var query = c.Http.Request.Query["query"].ToString();
        var like = "%" + query.Replace("[", "[[]", StringComparison.Ordinal).Replace("%", "[%]", StringComparison.Ordinal) + "%";
        var rows = await c.Rows("""
            SELECT id,type,application_id,guild_id,name,description,options,default_member_permissions,dm_permission,nsfw,version
            FROM dbo.application_commands
            WHERE (guild_id IS NULL OR guild_id=@g) AND (@q=N'%%' OR name LIKE @q OR description LIKE @q)
            ORDER BY global_popularity_rank,name
            """, row => new JsonObject
            {
                ["id"] = Str(row, 0), ["type"] = Int(row, 1), ["application_id"] = Str(row, 2),
                ["guild_id"] = Str(row, 3), ["name"] = Str(row, 4), ["description"] = Str(row, 5),
                ["options"] = Node(row, 6) ?? new JsonArray(),
                ["default_member_permissions"] = Str(row, 7), ["dm_permission"] = Bool(row, 8),
                ["nsfw"] = Bool(row, 9), ["version"] = Str(row, 10)
            }, ("@g", channel.Guild), ("@q", like));
        return Results.Json(new { application_commands = rows, applications = new object[0], cursor = (object?)null });
    });

    private static Task<IResult> ClipsRemoteTrigger(HttpContext http) => WithDb(http, async c =>
    {
        var channel = await RequireChannel(c, c.RouteId("id"));
        // unverified: the clip service is provider-side; there is no native clip job table.
        return Results.Json(new { clip_id = Id(Next(c)), channel_id = Id(channel.Id), status = "processing", expires_at = Now() });
    });

    // ---- channel conversion / soundboard / voice -------------------------------------------

    private static Task<IResult> ConvertChannel(HttpContext http) => WithDb(http, async c =>
    {
        var channel = await RequireChannel(c, c.RouteId("id"));
        if (channel.Guild is not null && !await ChannelAccess.HasAsync(c.Db, c.User, channel.Id, GuildPerm.Channels, c.Ct))
            throw new MissingError(403, 50001, "Missing Access");
        var body = await c.Body();
        int type = body["type"] is JsonValue value && value.TryGetValue<int>(out var parsed) ? parsed : channel.Type;
        if (type is not (0 or 2 or 5 or 13 or 15)) throw Invalid("Unsupported channel type");
        await c.Execute("UPDATE dbo.channels SET type=@t WHERE id=@c", ("@t", type), ("@c", channel.Id));
        return Results.Json(new { id = Id(channel.Id), type, guild_id = channel.Guild is long g ? Id(g) : null });
    });

    private static Task<IResult> CustomCallSounds(HttpContext http) =>
        HttpMethods.IsPost(http.Request.Method) ? VoiceDocHandlers.CustomCallSound(http) : CustomCallSoundsShape(http);

    private static Task<IResult> CustomCallSoundsShape(HttpContext http) => WithDb(http, async c =>
    {
        var channel = await RequireChannel(c, c.RouteId("id"));
        var body = await c.Body();
        var sounds = channel.Guild is long guild
            ? await c.Rows("SELECT id,name,volume,emoji_id,emoji_name,available FROM dbo.soundboard_sounds WHERE guild_id=@g ORDER BY id",
                row => new JsonObject
                {
                    ["sound_id"] = Str(row, 0), ["name"] = Str(row, 1), ["volume"] = row.IsDBNull(2) ? 1 : row.GetDouble(2),
                    ["emoji_id"] = Str(row, 3), ["emoji_name"] = Str(row, 4), ["available"] = Bool(row, 5)
                }, ("@g", guild))
            : [];
        var selected = body["sound_id"]?.ToString();
        return Results.Json(new { channel_id = Id(channel.Id), selected_sound_id = selected, sounds });
    });

    private static Task<IResult> SendSoundboardEcho(HttpContext http) => WithDb(http, async c =>
    {
        var channel = await RequireChannel(c, c.RouteId("id"), SendMessages);
        var body = await c.Body();
        var sound = body["sound_id"]?.ToString();
        long id = Next(c);
        var payload = new JsonObject { ["sound_id"] = sound, ["channel_id"] = Id(channel.Id) };
        await c.Execute("""
            INSERT dbo.messages(id,channel_id,guild_id,author_id,type,content,embeds,reactions,tts,mention_everyone,soundboard_sounds)
            VALUES(@id,@c,@g,@u,0,N'',N'[]',N'[]',0,0,@payload);
            UPDATE dbo.channels SET last_message_id=CASE WHEN last_message_id>@id THEN last_message_id ELSE @id END WHERE id=@c;
            """, ("@id", id), ("@c", channel.Id), ("@g", channel.Guild), ("@u", c.User), ("@payload", payload.ToJsonString()));
        return Results.Json(new { id = Id(id), channel_id = Id(channel.Id), sound_id = sound });
    });

    private static Task<IResult> VoiceHangout(HttpContext http) => WithDb(http, async c =>
    {
        var channel = await RequireChannel(c, c.RouteId("id"));
        var states = await VoiceStates(c, channel.Id);
        return Results.Json(new
        {
            channel_id = Id(channel.Id), guild_id = channel.Guild is long g ? Id(g) : null,
            active = states.Count > 0, participants = states
        });
    });

    private static Task<IResult> VoiceHistory(HttpContext http) => WithDb(http, async c =>
    {
        var channel = await RequireChannel(c, c.RouteId("id"));
        return Results.Json(await VoiceStates(c, channel.Id));
    });

    private static async Task<List<JsonObject>> VoiceStates(Ctx c, long channel) =>
        await c.Rows("""
            SELECT vs.id,vs.channel_id,vs.guild_id,vs.user_id,vs.session_id,vs.deaf,vs.mute,vs.self_deaf,vs.self_mute,
              vs.self_video,vs.suppress,vs.request_to_speak_timestamp,vs.connected_at,u.username
            FROM dbo.voice_states vs LEFT JOIN dbo.users u ON u.id=vs.user_id
            WHERE vs.channel_id=@c ORDER BY vs.connected_at DESC,vs.id DESC
            """, row => new JsonObject
            {
                ["id"] = Str(row, 0), ["channel_id"] = Str(row, 1), ["guild_id"] = Str(row, 2),
                ["user_id"] = Str(row, 3), ["username"] = Str(row, 13), ["session_id"] = Str(row, 4),
                ["deaf"] = Bool(row, 5), ["mute"] = Bool(row, 6), ["self_deaf"] = Bool(row, 7),
                ["self_mute"] = Bool(row, 8), ["self_video"] = Bool(row, 9), ["suppress"] = Bool(row, 10),
                ["request_to_speak_timestamp"] = Utc(row, 11), ["connected_at"] = Unix(row, 12),
                ["joined_at"] = Unix(row, 12)
            }, ("@c", channel));

    // ---- directory entries (guild directory) -----------------------------------------------

    private const string GuildEntrySelect = "SELECT id,name,description,icon,banner,splash,member_count,presence_count,features,primary_category_id FROM dbo.guilds";
    private static JsonObject GuildEntryJson(SqlDataReader row) => new()
    {
        ["id"] = Str(row, 0), ["type"] = 0, ["name"] = Str(row, 1), ["description"] = Str(row, 2) ?? "",
        ["icon"] = Str(row, 3), ["banner"] = Str(row, 4), ["splash"] = Str(row, 5),
        ["member_count"] = Int(row, 6), ["presence_count"] = Int(row, 7),
        ["features"] = Node(row, 8) ?? new JsonArray(), ["primary_category_id"] = Int(row, 9)
    };

    private static Task<IResult> DirectoryCounts(HttpContext http) => WithDb(http, async c =>
    {
        await RequireChannel(c, c.RouteId("id"));
        var counts = (await c.Rows("SELECT COUNT(*),COALESCE(SUM(CAST(member_count AS bigint)),0) FROM dbo.guilds",
            row => new { Guilds = row.GetInt32(0), Members = row.GetInt64(1) })).Single();
        return Results.Json(new { count = counts.Guilds, guilds = counts.Guilds, users = counts.Members });
    });

    private static Task<IResult> DirectoryList(HttpContext http) => WithDb(http, async c =>
    {
        await RequireChannel(c, c.RouteId("id"));
        return Results.Json(await c.Rows(GuildEntrySelect + " ORDER BY id DESC", GuildEntryJson));
    });

    private static Task<IResult> DirectorySearch(HttpContext http) => WithDb(http, async c =>
    {
        await RequireChannel(c, c.RouteId("id"));
        var query = c.Http.Request.Query["query"].ToString();
        if (query.Length == 0) query = c.Http.Request.Query["q"].ToString();
        var like = "%" + query.Replace("[", "[[]", StringComparison.Ordinal).Replace("%", "[%]", StringComparison.Ordinal) + "%";
        return Results.Json(await c.Rows(GuildEntrySelect + " WHERE name LIKE @q OR description LIKE @q ORDER BY id DESC",
            GuildEntryJson, ("@q", like)));
    });

    private static Task<IResult> DirectoryEntry(HttpContext http) => WithDb(http, async c =>
    {
        await RequireChannel(c, c.RouteId("id"));
        var id = c.RouteId("id2");
        var rows = await c.Rows(GuildEntrySelect + " WHERE id=@id", GuildEntryJson, ("@id", id));
        var entry = rows.SingleOrDefault() ?? throw new MissingError(404, 10004, "Unknown Guild");
        if (HttpMethods.IsDelete(c.Http.Request.Method)) return Results.Json(new { id = Id(id), deleted = false });
        return Results.Json(entry);
    });

    // ---- followers / integrations / icons --------------------------------------------------

    private static Task<IResult> FollowerMessageStats(HttpContext http) => WithDb(http, async c =>
    {
        var channel = await RequireChannel(c, c.RouteId("id"));
        var stats = (await c.Rows("""
            SELECT COUNT(*),COUNT(DISTINCT w.guild_id),COALESCE(SUM(CAST(g.member_count AS bigint)),0)
            FROM dbo.webhooks w LEFT JOIN dbo.guilds g ON g.id=w.guild_id
            WHERE w.type=2 AND w.source_channel_id=@c
            """, row => new { Channels = row.GetInt32(0), Guilds = row.GetInt32(1), Members = row.GetInt64(2) },
            ("@c", channel.Id))).Single();
        int sent = Convert.ToInt32(await c.Scalar("SELECT COUNT(*) FROM dbo.messages WHERE channel_id=@c", ("@c", channel.Id)), CultureInfo.InvariantCulture);
        return Results.Json(new
        {
            channels_following = stats.Channels, guilds_following = stats.Guilds, guild_members = stats.Members,
            users_seen_ever = stats.Members, messages_sent = sent,
            subscribers_gained_since_last_post = 0, subscribers_lost_since_last_post = 0
        });
    });

    private static Task<IResult> ChannelIntegration(HttpContext http) => WithDb(http, async c =>
    {
        var channel = await RequireChannel(c, c.RouteId("id"));
        var raw = c.Route("id2");
        if (long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var integration))
        {
            if (HttpMethods.IsDelete(c.Http.Request.Method))
            {
                await c.Execute("DELETE dbo.webhooks WHERE id=@id AND channel_id=@c", ("@id", integration), ("@c", channel.Id));
                return Results.NoContent();
            }
            var hooks = await c.Rows("SELECT id,name,type,channel_id,guild_id,user_id,application_id FROM dbo.webhooks WHERE id=@id AND channel_id=@c",
                row => new JsonObject
                {
                    ["id"] = Str(row, 0), ["name"] = Str(row, 1) ?? "Integration", ["type"] = row.GetInt32(2) == 2 ? "discord" : "webhook",
                    ["enabled"] = true, ["channel_id"] = Str(row, 3), ["guild_id"] = Str(row, 4),
                    ["account"] = new JsonObject { ["id"] = Str(row, 5), ["name"] = Str(row, 1) },
                    ["application"] = row.IsDBNull(6) ? null : new JsonObject { ["id"] = Str(row, 6), ["name"] = Str(row, 1) }
                }, ("@id", integration), ("@c", channel.Id));
            if (hooks.Count > 0) return Results.Json(hooks[0]);
            return Results.Json(new { id = Id(integration), name = "Integration", type = "discord", enabled = true,
                channel_id = Id(channel.Id), account = new JsonObject { ["id"] = Id(c.User), ["name"] = "user" }, application = (object?)null });
        }
        if (HttpMethods.IsDelete(c.Http.Request.Method)) return Results.NoContent();
        return Results.Json(new { id = raw, name = "Integration", type = "discord", enabled = true, channel_id = Id(channel.Id) });
    });

    // A valid 1x1 JPEG used when the channel has no icon stored.
    private const string PlaceholderJpeg = "/9j/4AAQSkZJRgABAQEAYABgAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/wAALCAABAAEBAREA/8QAFAABAAAAAAAAAAAAAAAAAAAACf/EABQQAQAAAAAAAAAAAAAAAAAAAAD/2gAIAQEAAD8AKp//2Q==";

    private static Task<IResult> ChannelIcon(HttpContext http) => WithDb(http, async c =>
    {
        var channel = await RequireChannel(c, c.RouteId("id"));
        var hash = c.RouteText("id2");
        byte[] bytes = Convert.FromBase64String(PlaceholderJpeg);
        if (MediaStore.Safe(hash))
        {
            var services = c.Http.RequestServices;
            var store = new MediaStore(services.GetRequiredService<IConfiguration>(),
                services.GetRequiredService<IWebHostEnvironment>().ContentRootPath);
            using var file = await store.OpenAsync($"channel-icons/{channel.Id}/{hash}", false, c.Ct);
            if (file != null) bytes = await MediaStore.ReadBounded(file, 8 * 1024 * 1024, c.Ct);
        }
        return Results.Bytes(bytes, "image/jpeg");
    });

    // ---- linked lobby ----------------------------------------------------------------------

    private static Task<IResult> LinkedLobby(HttpContext http) => WithDb(http, async c =>
    {
        var channel = await RequireChannel(c, c.RouteId("id"));
        if (channel.Guild is not null && !await ChannelAccess.HasAsync(c.Db, c.User, channel.Id, GuildPerm.Channels, c.Ct))
            throw new MissingError(403, 50001, "Missing Access");
        if (HttpMethods.IsDelete(c.Http.Request.Method))
        {
            await c.Execute("UPDATE dbo.lobbies SET linked_channel_id=NULL,updated_at=SYSUTCDATETIME() WHERE linked_channel_id=@c", ("@c", channel.Id));
            return Results.NoContent();
        }
        var rows = await c.Rows("""
            SELECT l.id,l.application_id,l.owner_id,l.name,l.linked_channel_id,l.created_at,l.updated_at
            FROM dbo.lobbies l WHERE l.linked_channel_id=@c ORDER BY l.id
            """, row => new JsonObject
            {
                ["id"] = Str(row, 0), ["lobby_id"] = Str(row, 0), ["application_id"] = Str(row, 1),
                ["owner_id"] = Str(row, 2), ["name"] = Str(row, 3), ["channel_id"] = Str(row, 4),
                ["created_at"] = Utc(row, 5), ["updated_at"] = Utc(row, 6)
            }, ("@c", channel.Id));
        return Results.Json(new { channel_id = Id(channel.Id), linked = rows.Count > 0, lobbies = rows });
    });

    // ---- media / store / logs / reports / voice keys ----------------------------------------

    private static Task<IResult> MediaPostPreview(HttpContext http) => WithDb(http, async c =>
    {
        var channel = await RequireChannel(c, c.RouteId("id"));
        var body = await c.Body();
        string? raw = c.Http.Request.Query["message_id"].ToString();
        if (string.IsNullOrEmpty(raw)) raw = body["message_id"]?.ToString();
        List<JsonObject> messages;
        if (long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var message))
            messages = await c.Rows(MessageSelect + " WHERE m.id=@m AND m.channel_id=@c", MessageJson, ("@m", message), ("@c", channel.Id));
        else
            messages = await c.Rows(MessageSelect + " WHERE m.channel_id=@c ORDER BY m.id DESC", MessageJson, ("@c", channel.Id));
        var preview = messages.FirstOrDefault();
        if (preview is null)
            return Results.Json(new { id = (string?)null, channel_id = Id(channel.Id), content = "", author = (object?)null,
                timestamp = (string?)null, attachments = new JsonArray(), embeds = new JsonArray() });
        return Results.Json(new { id = preview["id"], channel_id = preview["channel_id"], content = preview["content"],
            author = preview["author"], timestamp = preview["timestamp"], attachments = preview["attachments"], embeds = preview["embeds"],
            message = preview });
    });

    private static Task<IResult> StoreListing(HttpContext http) => WithDb(http, async c =>
    {
        var channel = await RequireChannel(c, c.RouteId("id"));
        return Results.Json(new
        {
            id = Id(channel.Id), channel_id = Id(channel.Id), sku_id = (string?)null,
            name = channel.Name ?? "Store", published = false, type = 0, listings = new object[0]
        });
    });

    private static Task<IResult> StoreListingSku(HttpContext http) => WithDb(http, async c =>
    {
        var channel = await RequireChannel(c, c.RouteId("id"));
        var sku = c.RouteText("id2");
        var rows = await c.Rows("SELECT id,application_id,type,product_line,name,slug,premium,exclusive,flags,access_type FROM dbo.store_skus WHERE id=@id",
            row => new JsonObject
            {
                ["id"] = Str(row, 0), ["sku_id"] = Str(row, 0), ["application_id"] = Str(row, 1),
                ["type"] = Int(row, 2), ["product_line"] = Int(row, 3), ["name"] = Str(row, 4),
                ["slug"] = Str(row, 5), ["premium"] = Bool(row, 6), ["exclusive"] = Bool(row, 7),
                ["flags"] = Convert.ToInt64(row.GetValue(8), CultureInfo.InvariantCulture), ["access_type"] = Int(row, 9),
                ["available"] = true
            }, ("@id", sku));
        return Results.Json(rows.SingleOrDefault() ?? new JsonObject
        {
            ["id"] = sku, ["sku_id"] = sku, ["name"] = "", ["available"] = false, ["channel_id"] = Id(channel.Id)
        });
    });

    private static Task<IResult> EntitlementGrant(HttpContext http) => WithDb(http, async c =>
    {
        var channel = await RequireChannel(c, c.RouteId("id"));
        var body = await c.Body();
        var sku = body["sku_id"]?.ToString() ?? c.Http.Request.Query["sku_id"].ToString();
        if (string.IsNullOrEmpty(sku)) return Results.Json(new { granted = false, sku_id = (string?)null, reason = "sku_id required" });
        var known = await c.Rows("SELECT id,application_id FROM dbo.store_skus WHERE id=@id",
            row => new { Id = Str(row, 0), Application = Long(row, 1) }, ("@id", sku));
        var skuRow = known.SingleOrDefault();
        if (skuRow is null) return Results.Json(new { granted = false, sku_id = sku, reason = "Unknown SKU" });
        long entitlement = Next(c);
        await c.Execute("""
            INSERT dbo.entitlements(id,sku_id,application_id,user_id,guild_id,type,created_at)
            VALUES(@id,@sku,@app,@u,@g,1,SYSUTCDATETIME());
            """, ("@id", entitlement), ("@sku", sku), ("@app", skuRow.Application), ("@u", c.User), ("@g", channel.Guild));
        return Results.Json(new { granted = true, entitlement_id = Id(entitlement), sku_id = sku, user_id = Id(c.User) });
    });

    private static Task<IResult> MessageLogGuildChannels(HttpContext http) => WithDb(http, async c =>
    {
        var body = await c.Body();
        var guild = body["guild_id"]?.ToString();
        if (guild is null) guild = c.Http.Request.Query["guild_id"].ToString();
        long? guildId = long.TryParse(guild, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
        var rows = await c.Rows("""
            SELECT c.id,c.guild_id,c.name,c.type,COUNT(m.id)
            FROM dbo.channels c JOIN dbo.members mem ON mem.guild_id=c.guild_id AND mem.id=@u
            LEFT JOIN dbo.messages m ON m.channel_id=c.id
            WHERE (@g IS NULL OR c.guild_id=@g)
            GROUP BY c.id,c.guild_id,c.name,c.type ORDER BY c.id
            """, row => new JsonObject
            {
                ["channel_id"] = Str(row, 0), ["guild_id"] = Str(row, 1), ["name"] = Str(row, 2),
                ["type"] = Int(row, 3), ["message_count"] = Int(row, 4)
            }, ("@u", c.User), ("@g", guildId));
        return Results.Json(new { channels = rows });
    });

    private static Task<IResult> MessageLogPrivateChannels(HttpContext http) => WithDb(http, async c =>
    {
        var rows = await c.Rows("""
            SELECT c.id,c.type,c.name,c.last_message_id,COUNT(m.id)
            FROM dbo.channels c JOIN dbo.recipients rc ON rc.channel_id=c.id AND rc.user_id=@u
            LEFT JOIN dbo.messages m ON m.channel_id=c.id
            WHERE c.guild_id IS NULL AND c.type IN (1,3)
            GROUP BY c.id,c.type,c.name,c.last_message_id ORDER BY c.id
            """, row => new JsonObject
            {
                ["channel_id"] = Str(row, 0), ["type"] = Int(row, 1), ["name"] = Str(row, 2),
                ["last_message_id"] = Str(row, 3), ["message_count"] = Int(row, 4)
            }, ("@u", c.User));
        return Results.Json(new { channels = rows });
    });

    private static Task<IResult> ModReport(HttpContext http, bool close) => WithDb(http, async c =>
    {
        long id = c.RouteId("id");
        var owner = await c.Rows("SELECT reporter_id,guild_id,status FROM dbo.reports WHERE id=@id",
            row => new { Reporter = Long(row, 0), Guild = Long(row, 1), Status = Str(row, 2) }, ("@id", id));
        var report = owner.SingleOrDefault();
        if (report is null)
            return Results.Json(new { id = Id(id), status = close ? "resolved" : "open", updated = false });
        if (report.Guild is long guild)
        {
            var authority = await ChannelAccess.GuildAsync(new GuildStore(c.Db, null, c.Ct), c.User, guild);
            if (authority is null || (authority.Bits & (GuildPerm.ManageMessages | GuildPerm.Moderate)) == 0)
                throw new MissingError(403, 50001, "Missing Access");
        }
        else if (report.Reporter != c.User)
        {
            long rights = Convert.ToInt64(await c.Scalar("SELECT rights FROM dbo.users WHERE id=@u", ("@u", c.User)) ?? 0L, CultureInfo.InvariantCulture);
            if ((rights & 1) == 0) throw new MissingError(403, 50001, "Missing Access");
        }
        string status = close ? "resolved" : "open";
        int changed = await c.Execute("UPDATE dbo.reports SET status=@s,resolved_by=@u,resolved_at=@at WHERE id=@id",
            ("@s", status), ("@u", close ? c.User : (long?)null), ("@at", close ? DateTime.UtcNow : (DateTime?)null), ("@id", id));
        return Results.Json(new { id = Id(id), status, updated = changed > 0 });
    });

    private static Task<IResult> ThreadsBulk(HttpContext http) => WithDb(http, async c =>
    {
        var body = await c.Body();
        var ids = new List<long>();
        foreach (var key in new[] { "thread_ids", "ids" })
            if (body[key] is JsonArray array)
                foreach (var node in array)
                    if (long.TryParse(node?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id)) ids.Add(id);
        if (body["threads"] is JsonArray threads)
            foreach (var node in threads)
                if (long.TryParse(node?["id"]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id)) ids.Add(id);
        var result = new List<JsonObject>();
        foreach (var id in ids.Distinct())
        {
            var rows = await c.Rows(ConversationSelect + " WHERE id=@id AND type IN (10,11,12)", ConversationJson, ("@id", id));
            if (rows.Count > 0) result.Add(rows[0]);
        }
        return Results.Json(new { threads = result, members = new object[0] });
    });

    private static Task<IResult> MatchPublicKey(HttpContext http) =>
        HttpMethods.IsPost(http.Request.Method) ? VoiceDocHandlers.MatchPublicKey(http) : MatchPublicKeyShape(http);

    private static Task<IResult> MatchPublicKeyShape(HttpContext http) => WithDb(http, async c =>
    {
        long target = c.RouteId("id");
        var body = await c.Body();
        var supplied = body["public_key"]?.ToString();
        var stored = await c.Scalar("""
            SELECT TOP(1) k.public_key FROM (
                SELECT public_key,created_at FROM dbo.e2ee_identities WHERE user_id=@u
                UNION ALL
                SELECT signing_key,prekey_updated_at FROM dbo.e2ee_devices WHERE user_id=@u AND status='active'
            ) k ORDER BY k.created_at DESC
            """, ("@u", target)) as string;
        int devices = Convert.ToInt32(await c.Scalar("SELECT COUNT(*) FROM dbo.e2ee_devices WHERE user_id=@u AND status='active'", ("@u", target)), CultureInfo.InvariantCulture);
        return Results.Json(new
        {
            user_id = Id(target), matched = supplied != null && stored != null && string.Equals(supplied, stored, StringComparison.Ordinal),
            public_key = stored, key_version = body["key_version"] is JsonValue version && version.TryGetValue<int>(out var parsed) ? parsed : 1,
            verified_devices = devices
        });
    });

    private static Task<IResult> VoicePublicKeys(HttpContext http) =>
        HttpMethods.IsPut(http.Request.Method) ? VoiceDocHandlers.UploadPublicKey(http) : VoicePublicKeysShape(http);

    private static Task<IResult> VoicePublicKeysShape(HttpContext http) => WithDb(http, async c =>
    {
        var body = await c.Body();
        var keys = await c.Rows("""
            SELECT user_id,public_key,created_at FROM dbo.e2ee_identities
            UNION ALL
            SELECT user_id,signing_key,prekey_updated_at FROM dbo.e2ee_devices WHERE status='active'
            """, row => new JsonObject
            {
                ["user_id"] = Str(row, 0), ["public_key"] = Str(row, 1), ["key_version"] = 1, ["updated_at"] = Utc(row, 2)
            });
        var supplied = body["public_keys"] is JsonArray array ? array.DeepClone() : new JsonArray();
        return Results.Json(new { public_keys = keys, submitted = supplied });
    });
}
