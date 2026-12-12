using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Transactions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

// Port of spacebarchat/server fb69198a src/api/routes/{channels,users/@me,read-states,guilds}.
public static partial class ChatEndpoints
{
    private const ulong View = 1UL << 10, Send = 1UL << 11, Tts = 1UL << 12, Manage = 1UL << 13,
        History = 1UL << 16, MentionEveryone = 1UL << 17, ExternalEmoji = 1UL << 18,
        ManageRoles = 1UL << 28, ThreadSend = 1UL << 38;
    private const long RightManage = 1L << 3, RightReact = 1L << 21, RightDelete = 1L << 22,
        RightEdit = 1L << 23, RightSend = 1L << 25, RightBackdate = 1L << 42;
    private const long Epoch = 1420070400000;

    public static void MapChat(this WebApplication app)
    {
        const string channel = "/api/channels/{channelId}";
        const string messages = channel + "/messages";
        const string message = messages + "/{messageId}";
        const string reactions = message + "/reactions";
        void Map(string verb, string path, Func<Request, Task<IResult>> handle) =>
            app.MapMethods(path, [verb], (Func<HttpContext,Task<IResult>>)(http => Run(http, handle)));

        Map("GET", messages, ListMessages);
        Map("POST", messages, SendMessage);
        Map("GET", message, GetMessage);
        app.MapGet(message + "/interaction-data", (Delegate)ApplicationEndpoints.MessageInteractionData);
        Map("PATCH", message, EditMessage);
        Map("DELETE", message, DeleteMessages);
        Map("PUT", message, SendMessage);
        Map("POST", messages + "/bulk-delete", DeleteMessages);
        Map("GET", messages + "/search", SearchMessages);
        Map("GET", "/api/guilds/{guildId}/messages/search", SearchMessages);
        Map("GET", "/api/users/@me/channels", ListDms);
        Map("POST", "/api/users/@me/channels", CreateDm);
        // The literal @me routes are the message-request/close surface (discord-oss
        // recipients.ts:35 PUT and :59 DELETE). They are registered explicitly because a
        // {userId} template is a different method+path pair; both map to the same handler.
        Map("PUT", channel + "/recipients/@me", ChangeRecipient);
        Map("DELETE", channel + "/recipients/@me", ChangeRecipient);
        Map("PUT", channel + "/recipients/{userId}", ChangeRecipient);
        Map("DELETE", channel + "/recipients/{userId}", ChangeRecipient);
        Map("POST", channel + "/purge", DeleteMessages);
        Map("POST", channel + "/greet", SendMessage);
        Map("POST", "/api/channels/preload-messages", Preload);
        Map("GET", "/api/users/{userId:long}/messages", UserMessages);
        Map("GET", "/api/users/@me/mentions", MentionInbox);
        Map("POST", channel + "/typing", Typing);
        Map("POST", message + "/ack", Ack);
        // Documented read-state routes (user feature ack, guild feature ack, pins ack, ack-bulk,
        // delete read state) are owned by ChatEndpoints.ReadStateDocs.cs.
        ReadStateDocs.Map(app);
        foreach (var path in new[] { channel + "/pins", messages + "/pins" })
        {
            Map("GET", path, ListPins);
            Map("PUT", path + "/{messageId}", ChangePin);
            Map("DELETE", path + "/{messageId}", ChangePin);
        }
        MapMessageDocs(app);
        Map("GET", reactions + "/{emoji}", ListReactions);
        // Official spec literals (discord-api-spec): self add/remove. Registered before the
        // {target} twin so the @me path is unambiguously its own endpoint.
        Map("PUT", reactions + "/{emoji}/@me", ChangeSelfReaction);
        Map("DELETE", reactions + "/{emoji}/@me", ChangeSelfReaction);
        Map("PUT", reactions + "/{emoji}/{target}", ChangeReaction);
        Map("DELETE", reactions + "/{emoji}/{target}", ChangeReaction);
        Map("DELETE", reactions + "/{emoji}/{burst}/{target}", ChangeReaction);
        Map("DELETE", reactions + "/{emoji}", ChangeReaction);
        Map("DELETE", reactions, ChangeReaction);
        Map("PUT", channel + "/polls/{pollId}/answers/@me", Vote);
        Map("GET", channel + "/polls/{pollId}/answers/{answerId}", Voters);
        Map("POST", channel + "/polls/{pollId}/expire", EndPoll);
        Map("POST", message + "/crosspost", Crosspost);
        Map("POST", channel + "/followers", FollowAnnouncements);
        Map("GET", channel + "/follower-stats", FollowerStats);
        MapChannelDocs(app);
        StartPollExpiry(app);
        StartThreadArchiver(app);
        MessagePurgeWorkerRegistration.Register(app);
    }

    private static async Task<IResult> Run(HttpContext http, Func<Request, Task<IResult>> handle)
    {
        var services = http.RequestServices;
        var ct = http.RequestAborted;
        var user = await services.GetRequiredService<SpacebarSessions>().FindUserAsync(http.Request.Headers.Authorization.ToString(), ct);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        try
        {
            // ChannelAccess accepts a connection, not a transaction. Ambient enlistment makes its
            // permission queries and our mutations use the same local SQL Server transaction.
            await using var db = await services.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
            var request = new Request(http, db, user.Value);
            request.Policy = await ChatPolicy.Load(request);
            if (HttpMethods.IsGet(http.Request.Method)) return await handle(request);
            IResult result;
            bool readyToCommit = false;
            try
            {
                using var tx = new TransactionScope(TransactionScopeOption.Required,
                    new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted }, TransactionScopeAsyncFlowOption.Enabled);
                db.EnlistTransaction(Transaction.Current);
                result = await handle(request);
                tx.Complete();
                readyToCommit = true;
            }
            catch (Exception error) when (!readyToCommit || error is TransactionAbortedException)
            {
                // In-doubt commits retain the unique new files so a committed row never has a missing blob.
                await request.CleanupBlobs(false);
                throw;
            }
            await request.CleanupBlobs(true);
            await request.FlushEvents();
            request.QueueCommittedPreview();
            return result;
        }
        catch (ChatError error) { return Results.Json(new { code = error.Code, message = error.Message }, statusCode: error.Status); }
        catch (JsonException) { return Results.Json(new { code = 50035, message = "Invalid JSON body" }, statusCode: 400); }
        catch (BadHttpRequestException ex) { return Results.Json(new { code = 50035, message = ex.Message },statusCode:ex.StatusCode); }
        catch (SqlException ex) when (ex.Number is 1205 or 2601 or 2627 or 547)
        {
            return Results.Json(new { code = 0, message = "Conflicting chat update. Retry the request." },statusCode:409);
        }
    }

    internal sealed class ChatError(int status, int code, string message) : Exception(message)
    {
        public int Status => status;
        public int Code => code;
    }
    private static ChatError Invalid(string message) => new(400, 50035, message);
    private static ChatError Denied() => new(403, 50013, "Missing Permissions");
    private static ChatError MissingMessage() => new(404, 10008, "Unknown message");
    private static ChatError Unsupported(string feature) => new(501, 0, $"{feature} is not implemented");
    private static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);
    private static long Snowflake(string? value, string name, bool allowZero = false) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && (id > 0 || allowZero && id == 0)
            ? id : throw Invalid($"{name} must be a decimal snowflake");
    private static string? Text(JsonObject json, string key) => json[key] switch
    {
        null => null, JsonValue v when v.TryGetValue<string>(out var s) => s, _ => throw Invalid($"{key} must be a string")
    };
    private static int Integer(JsonObject json, string key, int fallback = 0) => json[key] switch
    {
        null => fallback, JsonValue v when v.TryGetValue<int>(out var n) => n, _ => throw Invalid($"{key} must be an integer")
    };
    private static bool Bool(JsonObject json, string key, bool fallback = false) => json[key] switch
    {
        null => fallback, JsonValue v when v.TryGetValue<bool>(out var b) => b, _ => throw Invalid($"{key} must be boolean")
    };
    private static JsonArray ArrayField(JsonObject json, string key) => json[key] switch
    {
        null => [], JsonArray a => a, _ => throw Invalid($"{key} must be an array")
    };
    private static JsonNode? Node(SqlDataReader row, int i) => row.IsDBNull(i) ? null : JsonNode.Parse(row.GetString(i));
    private static string? Str(SqlDataReader row, int i) => row.IsDBNull(i) ? null : row.GetValue(i).ToString();
    private static long? Long(SqlDataReader row, int i) => row.IsDBNull(i) ? null : Convert.ToInt64(row.GetValue(i));
    private static string? Utc(SqlDataReader row, int i) => row.IsDBNull(i) ? null : row.GetValue(i) switch
    {
        DateTimeOffset d => d.UtcDateTime.ToString("O"), DateTime d => DateTime.SpecifyKind(d, DateTimeKind.Utc).ToString("O"),
        _ => throw new InvalidDataException("Expected a SQL datetime")
    };

    private sealed record Channel(long Id, long? Guild, int Type, long? Owner, bool Locked, int Slowmode)
    {
        public bool IsThread => Type is 10 or 11 or 12;
        public bool Dm => Guild is null && Type is 1 or 3;
    }

    private sealed partial class Request(IServiceProvider services, SqlConnection db, CancellationToken ct)
    {
        private readonly HttpContext? http;
        private readonly long? user;
        public Request(HttpContext http, SqlConnection db, long user) : this(http.RequestServices,db,http.RequestAborted)
        {
            this.http = http;
            this.user = user;
        }
        public IServiceProvider Services => services;
        public SqlConnection Db => db;
        public HttpContext Http => http ?? throw new InvalidOperationException("Operation requires an HTTP request");
        public long User => user ?? throw new InvalidOperationException("Operation requires an authenticated user");
        public CancellationToken Ct { get; private set; } = ct;
        public string Method => http?.Request.Method ?? "WORKER";
        public long ChannelId => RouteId("channelId");
        public long MessageId => RouteId("messageId");
        public long Next() => services.GetRequiredService<SpacebarSnowflake>().Next();
        public ChatPolicy Policy { get; set; } = null!;
        public string Cdn => Policy.Endpoint(this);
        private Uri? cdnUri;
        // RepairLinks compares candidate URLs against our CDN per embed component; one Uri per request.
        public Uri CdnUri => cdnUri ??= new(Cdn);
        public string? Route(string key) => Http.Request.RouteValues[key]?.ToString();
        public long RouteId(string key) => Snowflake(Route(key), key);
        public string? Query(string key) => Http.Request.Query.TryGetValue(key, out var v) ? v.ToString() : null;
        public int Number(string name, int fallback, int min, int max)
        {
            var v = Query(name);
            if (v is null) return fallback;
            if (!int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < min || value > max)
                throw new ChatError(422, 50035, $"{name} must be between {min} and {max}");
            return value;
        }
        // JS Number(query): "" is 0, anything unparseable is NaN, whitespace is trimmed.
        public double QueryNumber(string name, double fallback)
        {
            var v = Query(name);
            if (v is null) return fallback;
            if (v.Length == 0) return 0;
            return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : double.NaN;
        }
        // Upstream's "Math.min(Math.max(Number(x) || fallback, min), max)" paging clamp.
        public int ClampNumber(string name, int fallback, int min, int max)
        {
            var number = QueryNumber(name, fallback);
            if (double.IsNaN(number) || number == 0) number = fallback; // Number(x) || fallback
            return (int)Math.Clamp(number, min, max);
        }
        // Upstream's "Number.isInteger(n) ? clamp(n) : fallback" variant.
        public int IntegerNumber(string name, int fallback, int min, int max)
        {
            var number = QueryNumber(name, fallback);
            if (double.IsNaN(number) || number != Math.Floor(number)) return fallback;
            return (int)Math.Clamp(number, min, max);
        }
        public async Task<JsonObject> Body()
        {
            if (Http.Request.HasFormContentType)
            {
                // Bound the whole multipart request as well as each individual file.
                MediaStore.Limit(Http.Request, Math.Min(100L*1024*1024, (long)FileLimit * Policy.Number("limits_message_maxAttachments",15)) + 2*1024*1024);
                var form = await Http.Request.ReadFormAsync(Ct);
                Uploads = form.Files.ToArray();
                if (form["payload_json"].FirstOrDefault() is string payload && JsonNode.Parse(payload) is JsonObject formBody) return formBody;
                if (form.ContainsKey("payload_json")) throw Invalid("Expected object in payload_json");
                var body = new JsonObject();
                if (form.TryGetValue("content",out var content)) body["content"] = content.ToString();
                return body;
            }
            return await JsonNode.ParseAsync(Http.Request.Body, cancellationToken: Ct) as JsonObject ?? throw Invalid("Expected a JSON object");
        }
        private SqlCommand Command(string sql, (string Name, object? Value)[] args)
        {
            var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in args)
            {
                if (value is string or null) cmd.Parameters.Add(name, SqlDbType.NVarChar, -1).Value = value ?? DBNull.Value;
                else if (value is DateTime date) cmd.Parameters.Add(name, SqlDbType.DateTime2).Value = date;
                else cmd.Parameters.AddWithValue(name, value);
            }
            return cmd;
        }
        public async Task<List<T>> Rows<T>(string sql, Func<SqlDataReader,T> read, params (string, object?)[] args)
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
        public Task<bool> Has(Channel channel, ulong permission, long? forUser = null) =>
            ChannelAccess.HasAsync(db, forUser ?? User, channel.Id, permission, Ct);
        // Loop-scope variant for per-user sweeps over a fixed channel (audience delivery, mention
        // acks): ONE shared GuildStore + memo instead of re-wrapping and re-probing dbo.channels per user.
        public async Task<bool> Has(Channel channel, ulong permission, ChannelAccess.LoopCache memo, long? forUser)
        {
            var store = memo.Store ??= new GuildStore(db, null, Ct);
            return await ChannelAccess.HasAsync(store, forUser ?? User, channel.Id, permission, memo);
        }
        public Task<bool> CanRead(long channel) => ChannelAccess.HasAsync(db,User,channel,View | History,Ct);
        public async Task Require(Channel channel, ulong permission)
        {
            if (!await Has(channel, permission)) throw Denied();
        }
        private long? rights;
        public async Task<bool> HasRight(long right)
        {
            // Plain rights read on the request's own connection. A missing row reads as 0, like Convert.ToInt64(null).
            if (rights is null)
            {
                await using var rightsCtx = EfChatReads.Bound(db);
                rights = await EfChatReads.UserRights(rightsCtx, Ct, User) ?? 0;
            }
            return (rights & 1) != 0 || (rights & right) == right;
        }
        public async Task Right(long right) { if (!await HasRight(right)) throw Denied(); }
        public async Task<Channel> GetChannel(long? id = null) => await GetChannel(id, new ChannelAccess.LoopCache());

        // Memo is scoped to ONE sweep (search candidates) and dropped before any write.
        public async Task<Channel> GetChannel(long? id, ChannelAccess.LoopCache memo)
        {
var channel = await FindChannel(id ?? ChannelId);
            if (channel is null)
            {
                // The official client keeps real-Discord channels in its local store (Clyde, old
                // DMs); recreate an unknown DM on first write so sends/acks do not 404.
                long stub = id ?? ChannelId;
                try
                {
                    await Execute("INSERT dbo.channels (id,created_at,type,name,owner_id,flags,nsfw) VALUES(@c,SYSUTCDATETIME(),1,NULL,NULL,0,0)", ("@c", stub));
                    await using var stubEf = EfChatReads.Bound(db);
                    stubEf.Recipients.Add(new Recipient { Id = Next(), ChannelId = stub, UserId = User, Closed = false });
                    await stubEf.SaveChangesAsync(Ct);
                }
                catch (Microsoft.Data.SqlClient.SqlException) { }
                channel = await FindChannel(stub) ?? throw new ChatError(404, 10003,"Unknown channel");
            }
            // A DM stubbed by one participant has only that recipient. Repair the list on access so the
            // other party's client can ack/type/send instead of getting a bare 403.
            if (channel.Type == 1)
            {
                await using var dmEf = EfChatReads.Bound(db);
                if (!await dmEf.Recipients.AnyAsync(x => x.ChannelId == channel.Id && x.UserId == User, Ct))
                {
                    dmEf.Recipients.Add(new Recipient { Id = Next(), ChannelId = channel.Id, UserId = User, Closed = false });
                    await dmEf.SaveChangesAsync(Ct);
                }
            }
            var store = memo.Store ??= new GuildStore(db, null, Ct);
            if ((await ChannelAccess.BitsAsync(store, User, channel.Id, memo) & View) != View) throw Denied();
            return channel;
        }
        // Callers without a user (expiry worker) or acting via a stored follower subscription use
        // the same channel lock order as user actions, without assuming membership in that channel.
        public async Task<Channel?> FindChannel(long id)
        {
            var hint = Method == "GET" ? "" : "WITH (UPDLOCK, HOLDLOCK)";
            var channels = await Rows($"""
                SELECT id,guild_id,type,owner_id,JSON_VALUE(thread_metadata,'$.locked'),COALESCE(rate_limit_per_user,0)
                FROM dbo.channels {hint} WHERE id=@id
                """, r => new Channel(r.GetInt64(0), Long(r,1), Convert.ToInt32(r.GetValue(2)), Long(r,3),
                    Str(r,4) == "true", Convert.ToInt32(r.GetValue(5))), ("@id",id));
            return channels.SingleOrDefault();
        }

        private readonly List<(Channel? Channel,long? User,string Name,object Data,bool Message)> events = [];
        public void Notify(Channel channel, string name, object data, bool message = false) => events.Add((channel,null,name,data,message));
        public void NotifyUser(long target, string name, object data, Channel? channel = null) => events.Add((channel,target,name,data,false));
        public async Task<List<long>> Audience(Channel ch) => await Audience(ch, null, new ChannelAccess.LoopCache());

        // Records each candidate's bits so FlushEvents can filter MESSAGE_UPDATE/poll audiences
        // without re-probing per user; the memo dedupes the channel-row probe across the sweep.
        private async Task<List<long>> Audience(Channel ch, Dictionary<long,ulong>? bits, ChannelAccess.LoopCache memo)
        {
            // The raw DM DISTINCT and the guild UNION, on the request's own connection. A null guild
            // matches no member row, exactly like `guild_id=@g` with a NULL parameter.
            List<long> candidates;
            await using (var ef = EfChatReads.Bound(db))
                candidates = ch.Dm
                    ? await EfChatReads.OpenRecipients(ef, Ct, ch.Id)
                    : ch.Guild is long guild ? await EfChatReads.GuildAudience(ef, Ct, guild) : [];
            var visible = new List<long>(candidates.Count);
            var store = memo.Store ??= new GuildStore(db, null, Ct);
            foreach (var candidate in candidates)
            {
                var b = await ChannelAccess.BitsAsync(store, candidate, ch.Id, memo);
                bits?.Add(candidate, b);
                if ((b & View) != 0) visible.Add(candidate);
            }
            return visible;
        }
        public async Task FlushEvents()
        {
            if (events.Count == 0) return;
            ResetProjection();
            Ct = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            var gateway = services.GetRequiredService<SpacebarEvents>();
            var audiences = new Dictionary<long,(List<long> Users, Dictionary<long,ulong> Bits)>();
            // Read-only stretch (no writes between candidates or events): the memo keeps the
            // audience computation and the per-user History re-checks on one probe each.
            var memo = new ChannelAccess.LoopCache();
            foreach (var entry in events)
            {
                try
                {
                    if (entry.User is long target)
                    {
                        if (entry.Channel == null || await Has(entry.Channel,View,target)) gateway.PublishToUser(target, entry.Name, entry.Data);
                        continue;
                    }
                    var channel = entry.Channel!;
                    if (!audiences.TryGetValue(channel.Id, out var audience))
                    {
                        var bits = new Dictionary<long,ulong>();
                        audiences[channel.Id] = audience = (await Audience(channel, bits, memo), bits);
                    }
                    foreach (var u in audience.Users)
                    {
                        if (entry.Name == "MESSAGE_UPDATE" && entry.Data is JsonObject update && update["author"]?["id"]?.ToString() != Id(u) && (audience.Bits[u] & History) != History) continue;
                        if (entry.Name.StartsWith("MESSAGE_POLL_VOTE_",StringComparison.Ordinal) && (audience.Bits[u] & History) != History) continue;
                        var data = entry.Message ? await ForViewer(this,(JsonObject)entry.Data,u,false) : entry.Data;
                        if (entry.Message && data is JsonObject m && m.ContainsKey("referenced_message") && (audience.Bits[u] & History) != History)
                            m.Remove("referenced_message");
                        gateway.PublishToUser(u, entry.Name, data);
                    }
                }
                catch (Exception ex)
                {
                    services.GetRequiredService<ILoggerFactory>().CreateLogger("Spacebar.Chat").LogError(ex,
                        "Gateway delivery failed after commit: {Event}", entry.Name);
                }
            }
        }
    }
}

