using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    // fb69198a src/database/entities/Message.ts (toJSON, fillReplies, addDefault) and
    // src/api/routes/channels/#channel_id/messages/index.ts. Ephemeral rows are never history.
    private const string VisibleMessage = "(m.flags & 64)=0";
    private const string UserFields = "CONVERT(varchar(20),u.id) AS id,u.username,u.discriminator,u.avatar,u.bot,u.public_flags";
    private const string PartialUserFields = UserFields + ",u.system,u.banner,u.accent_color,JSON_QUERY(u.avatar_decoration_data) AS avatar_decoration_data";
    private static string Ids(IEnumerable<long> ids) => JsonSerializer.Serialize(ids.Select(Id));
    private static long? QueryId(Request r, string key) => r.Query(key) is string v ? Snowflake(v,key,true) : null;
    private static List<long> QueryIds(Request r, string key) => r.Http.Request.Query[key].Select(x => Snowflake(x,key)).Distinct().ToList();
    private static JsonObject ReadUser(SqlDataReader row) => new()
    {
        ["id"] = Str(row,0), ["username"] = Str(row,1), ["discriminator"] = Str(row,2),
        ["avatar"] = Str(row,3), ["bot"] = Convert.ToBoolean(row.GetValue(4)), ["public_flags"] = Long(row,5) ?? 0
    };

    // Relationship loads use one query for the whole page. JSON-query only public columns;
    // email, credentials, rights and the private user data document never enter a response.
    private static async Task<List<JsonObject>> LoadMessages(Request r, IReadOnlyCollection<long> ids, IReadOnlyCollection<long> channels, bool replies = true, bool includeEphemeral = false)
    {
        if (ids.Count == 0) return [];
        var messages = await r.Rows($"""
            SELECT m.id,m.channel_id,m.guild_id,m.type,m.content,m.[timestamp],m.edited_timestamp,
               m.tts,m.mention_everyone,m.flags,m.pinned_at,m.embeds,m.components,m.reactions,m.nonce,
               m.message_reference,m.poll,m.webhook_id,m.interaction,m.interaction_metadata,m.message_snapshots,
               (SELECT {PartialUserFields} FROM dbo.users u WHERE u.id=m.author_id FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER),
               (SELECT {PartialUserFields} FROM dbo.message_user_mentions link JOIN dbo.users u ON u.id=link.user_id
                WHERE link.message_id=m.id FOR JSON PATH,INCLUDE_NULL_VALUES),
               (SELECT CONVERT(varchar(20),role_id) AS id FROM dbo.message_role_mentions WHERE message_id=m.id FOR JSON PATH),
               (SELECT CONVERT(varchar(20),a.id) AS id,a.filename,a.size,a.height,a.width,a.content_type,a.description,
                       a.flags,a.title,a.duration_secs,a.waveform,a.placeholder,a.placeholder_version,a.content_scan_version,
                       CONVERT(varchar(33),a.clip_created_at,126)+'Z' AS clip_created_at
                FROM dbo.attachments a WHERE a.message_id=m.id AND (a.channel_id=m.channel_id OR a.channel_id IS NULL) ORDER BY a.id FOR JSON PATH),
               (SELECT CONVERT(varchar(20),s.id) AS id,s.name,s.format_type FROM dbo.message_stickers l
                JOIN dbo.stickers s ON s.id=l.sticker_id WHERE l.message_id=m.id FOR JSON PATH),
               m.username,m.avatar,m.activity,
               (SELECT w.type,w.name,w.avatar,CONVERT(varchar(20),w.user_id) AS user_id,CONVERT(varchar(20),w.application_id) AS application_id,
                    CONVERT(varchar(20),w.source_channel_id) AS source_channel_id,CONVERT(varchar(20),w.source_guild_id) AS source_guild_id
                FROM dbo.webhooks w WHERE w.id=m.webhook_id FOR JSON PATH,WITHOUT_ARRAY_WRAPPER),
               (SELECT CONVERT(varchar(20),a.id) AS id,a.name,a.description,a.icon,a.cover_image,a.flags,a.summary
                FROM dbo.applications a WHERE a.id=m.application_id FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER),
               (SELECT CONVERT(varchar(20),t.id) AS id,CONVERT(varchar(20),t.guild_id) AS guild_id,CONVERT(varchar(20),t.parent_id) AS parent_id,
                    CONVERT(varchar(20),t.owner_id) AS owner_id,t.type,t.name,t.flags,t.message_count,t.member_count,t.total_message_sent,
                    CONVERT(varchar(20),t.last_message_id) AS last_message_id,JSON_QUERY(t.thread_metadata) AS thread_metadata
                FROM dbo.channels t WHERE t.id=m.thread_id AND t.guild_id=m.guild_id AND t.parent_id=m.channel_id AND t.type IN(10,11,12)
                FOR JSON PATH,WITHOUT_ARRAY_WRAPPER),
               (SELECT CONVERT(varchar(20),c.id) AS id,CONVERT(varchar(20),c.guild_id) AS guild_id,c.type,c.name
                FROM dbo.message_channel_mentions mc JOIN dbo.channels c ON c.id=mc.channel_id WHERE mc.message_id=m.id FOR JSON PATH),
               (SELECT {PartialUserFields} FROM dbo.users u WHERE u.id=TRY_CONVERT(bigint,COALESCE(JSON_VALUE(m.interaction_metadata,'$.user_id'),
                    JSON_VALUE(m.interaction_metadata,'$.user.id'),JSON_VALUE(m.interaction,'$.user.id'))) FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER),
               ch.parent_id,ch.type,m.encrypted
            FROM OPENJSON(@ids) page JOIN dbo.messages m ON m.id=CONVERT(bigint,page.value) JOIN dbo.channels ch ON ch.id=m.channel_id
            WHERE (@includeEphemeral=1 OR {VisibleMessage}) AND m.channel_id IN (SELECT id FROM OPENJSON(@channels) WITH (id bigint '$'))
            ORDER BY CONVERT(int,page.[key])
            """, row =>
        {
            var author = Node(row,21)?.AsObject() ?? new JsonObject
            {
                ["id"]="4", ["username"]="Spacebar Ghost", ["discriminator"]="0000", ["avatar"]=null, ["public_flags"]=0
            };
            if (Str(row,26) is string name) author["username"] = name;
            if (Str(row,27) is string avatar) author["avatar"] = avatar;
            var attachments = Node(row,24)?.AsArray() ?? [];
            foreach (var item in attachments.OfType<JsonObject>())
            {
                var url = $"{r.Cdn}/attachments/{Str(row,1)}/{item["id"]}/{Uri.EscapeDataString(item["filename"]!.ToString())}";
                item["url"] = url;
                item["proxy_url"] = url;
                r.RememberAttachment(row.GetInt64(1),row.GetInt64(0),item);
            }
            var roleIds = new JsonArray();
            foreach (var role in Node(row,23)?.AsArray() ?? []) roleIds.Add(role?["id"]?.ToString());
            var m = new JsonObject
            {
                ["id"]=Str(row,0), ["channel_id"]=Str(row,1), ["type"]=Convert.ToInt32(row.GetValue(3)),
                ["content"]=Str(row,4) ?? "", ["timestamp"]=Utc(row,5), ["edited_timestamp"]=Utc(row,6),
                ["tts"]=!row.IsDBNull(7) && Convert.ToBoolean(row.GetValue(7)),
                ["mention_everyone"]=!row.IsDBNull(8) && Convert.ToBoolean(row.GetValue(8)),
                ["flags"]=Convert.ToInt32(row.GetValue(9)), ["pinned"]=!row.IsDBNull(10), ["embeds"]=Node(row,11) ?? new JsonArray(),
                ["components"]=Node(row,12) ?? new JsonArray(), ["reactions"]=Node(row,13) ?? new JsonArray(),
                ["author"]=author, ["mentions"]=Node(row,22) ?? new JsonArray(), ["mention_roles"]=roleIds,
                ["attachments"]=attachments, ["sticker_items"]=Node(row,25) ?? new JsonArray()
            };
            if (Str(row,2) is string guild) m["guild_id"] = guild;
            if (Utc(row,10) is string pinned) m["pinned_at"] = pinned;
            if (Node(row,15) is {} reference) m["message_reference"] = reference;
            if (Node(row,16) is {} poll) m["poll"] = poll;
            if (Str(row,17) is string webhook) m["webhook_id"] = webhook;
            if (Node(row,18) is {} interaction) m["interaction"] = interaction;
            if (Node(row,19) is {} metadata) m["interaction_metadata"] = metadata;
            if (Node(row,20) is JsonArray {Count: > 0} snapshots) m["message_snapshots"] = snapshots;
            if (Node(row,28) is {} activity) m["activity"] = activity;
            if (Node(row,29) is {} hook) m["webhook"] = hook;
            if (Node(row,30) is {} app) m["application"] = app;
            if (Node(row,31) is {} thread) m["thread"] = thread;
            m["mention_channels"] = Node(row,32) ?? new JsonArray();
            var interactionUser = Node(row,33);
            foreach (var key in new[] { "interaction", "interaction_metadata" })
                if (m[key] is JsonObject data) ProjectInteraction(data,interactionUser);
            if (Integer(m,"type") == 21 && Convert.ToInt32(row.GetValue(35)) is 10 or 11 or 12 && Long(row,34) is long parentChannel)
                m["_thread_parent"] = Id(parentChannel);
            // Message.toJSON emits encrypted only when the row has an envelope. The active-device
            // key-slot check runs at write (MessageEnvelope.RequireKeySlots); a later device change
            // does not rewrite a stored envelope, matching discord-oss Message.toJSON.
            var encrypted = Node(row,36) as JsonObject;
            if (encrypted is {}) m["encrypted"] = encrypted;
            // Message.toJSON: nonce is emitted only for an encrypted message whose envelope
            // names no mid. The create and nonce-dedupe routes append it to their own response.
            if (Str(row,14) is string nonce && encrypted != null && encrypted["mid"] == null) m["nonce"] = nonce;
            return m;
        }, ("@ids",Ids(ids)),("@channels",Ids(channels)),("@includeEphemeral",includeEphemeral));
        if (!replies) return messages;
        var wanted = messages.Where(m => Integer(m,"type") is 19 or 21 or 23 && m["message_reference"]?["message_id"] != null).ToList();
        var replyIds = wanted.Select(m => long.TryParse(m["message_reference"]!["message_id"]!.ToString(), out var id) ? id : 0)
            .Where(id => id > 0).Distinct().ToArray();
        var parentChannels = wanted.Where(m => m["_thread_parent"] != null).Select(m => Snowflake(m["_thread_parent"]!.ToString(),"parent_id"));
        var parents = (await LoadMessages(r, replyIds, channels.Concat(parentChannels).Distinct().ToArray(), false)).ToDictionary(m => m["id"]!.ToString());
        foreach (var m in wanted)
        {
            parents.TryGetValue(m["message_reference"]!["message_id"]!.ToString(), out var parent);
            var expected = (m["_thread_parent"] ?? m["channel_id"])?.ToString();
            bool matches = parent != null && parent["channel_id"]?.ToString() == expected && parent["guild_id"]?.ToString() == m["guild_id"]?.ToString()
                && (m["message_reference"]?["channel_id"]?.ToString() is not string supplied || supplied == expected);
            m["referenced_message"] = matches ? parent!.DeepClone() : null;
        }
        return messages;
    }

    private static async Task<JsonObject> OneMessage(Request r, long channel, long id, bool replies = true)
    {
        return (await LoadMessages(r,[id],[channel],replies)).SingleOrDefault() ?? throw MissingMessage();
    }

    // Synchronous compatibility surface: Community/ThreadsSearch.cs (outside Chat/**, owned by
    // another worker) is itself a ChatEndpoints partial and calls this exact 3-arg signature in a
    // plain LINQ Select. Chat's own HTTP paths use the async, permission-aware ForViewer instead;
    // this keeps the original (pre-hardening) viewer projection for that external, read-only caller.
    private static async Task<JsonObject> PublicMessage(JsonObject stored, long viewer, Request? rest = null)
    {
        var message = stored.DeepClone().AsObject();
        message.Remove("_thread_parent");
        async Task Project(JsonObject m)
        {
            if (rest != null)
                foreach (var a in (m["attachments"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    if (a["url"]?.ToString() is not string url || !url.StartsWith(rest.Cdn + "/attachments/",StringComparison.Ordinal)) continue;
                    // The media layer owns signing: same key/expiry and IP/UA rules as the CDN read.
                    a["url"] = await rest.SignMedia(url);
                    a["proxy_url"] = a["url"]!.ToString();
                }
            foreach (var reaction in (m["reactions"] as JsonArray ?? []).OfType<JsonObject>())
                ProjectReaction(reaction, viewer);
            foreach (var answer in (m["poll"]?["results"]?["answer_counts"] as JsonArray ?? []).OfType<JsonObject>())
            {
                answer["me_voted"] = (answer["voters"] as JsonArray)?.Any(id => id?.ToString() == Id(viewer)) ?? false;
                answer.Remove("voters");
            }
            if (m["referenced_message"] is JsonObject parent) await Project(parent);
            foreach (var snapshot in m["message_snapshots"] as JsonArray ?? [])
                if (snapshot?["message"] is JsonObject forwarded) await Project(forwarded);
        }
        await Project(message);
        return message;
    }
    private static async Task<IResult> GetMessage(Request r)
    {
        var ch = await r.GetChannel();
        var history = await r.Has(ch,History);
        if (!history && await EfChatReads.MessageAuthor(EfChatReads.Context(r.Services),r.Ct,ch.Id,r.MessageId) != r.User)
            throw Denied();
        return Results.Json(await ForViewer(r,await OneMessage(r,ch.Id,r.MessageId,history),r.User));
    }
    private static long? LongValue(object? value) => value is null ? null : Convert.ToInt64(value);

    private static async Task<IResult> ListMessages(Request r)
    {
        var ch = await r.GetChannel();
        // Upstream index.ts: a forum/media channel (threadOnly) answers an empty list, and a
        // store/category/directory channel is rejected by isTextChannel before paging.
        if (ch.Type is 15 or 16) return Results.Json(new JsonArray());
        if (ch.Type is 4 or 6 or 14) throw new ChatError(400, 0, "not a text channel");
        var limit = r.Number("limit",50,1,100);
        var around = QueryId(r,"around");
        var after = QueryId(r,"after");
        var before = QueryId(r,"before");
        if (!await r.Has(ch,History)) return Results.Json(new JsonArray());
        var cutoff = ((DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Epoch + 1) << 22) - 1;
        if (around == null && (after ?? before) > cutoff) throw new ChatError(422,50035,"Cursor must not be in the future");
        var ids = await EfChatReads.HistoryPage(EfChatReads.Context(r.Services),r.Ct,ch.Id,limit,around,before,after);
        return Results.Json(await ForViewer(r,await LoadMessages(r,ids,[ch.Id])));
    }

    private static async Task<IResult> SearchMessages(Request r)
    {
        var limit = r.Number("limit",25,1,100);
        var offset = r.Number("offset",0,0,5000);
        var order = (r.Query("sort_order") ?? "desc").ToLowerInvariant() switch
            { "desc" => "DESC", "asc" => "ASC", _ => throw Invalid("sort_order must be desc or asc") };
        var channels = new List<long>();
        long? guild = null;
        var ctx = EfChatReads.Context(r.Services);
        if (r.Route("guildId") != null)
        {
            guild = r.RouteId("guildId");
            if (!await EfChatReads.GuildSearchAccess(ctx,r.Ct,guild.Value,r.User)) throw Denied();
            var requested = QueryIds(r,"channel_id");
            var candidates = requested;
            if (candidates.Count == 0)
                candidates = await ctx.Channels.Where(c => c.GuildId == guild).Select(c => c.Id).ToListAsync<long>(r.Ct);
            // Every iteration re-probes the same (user,guild) authority plus one channel row;
            // the memo keeps both on one query for the whole sweep.
            var memo = new ChannelAccess.LoopCache();
            foreach (var id in candidates)
            {
                Channel ch;
                try { ch = await r.GetChannel(id, memo); }
                catch (ChatError e) when (requested.Count == 0 && e.Status is 403 or 404) { continue; }
                if (ch.Guild != guild) throw Denied();
                if (await r.Has(ch,History,memo,null)) channels.Add(ch.Id);
            }
        }
        else
        {
            var ch = await r.GetChannel();
            if (await r.Has(ch,History)) channels.Add(ch.Id);
        }
        var authors = QueryIds(r,"author_id");
        var mentions = QueryIds(r,"mentions");
        var min = QueryId(r,"min_id");
        var max = QueryId(r,"max_id");
        // MessageSearch.searchMessages: structured filters (has/author_type/mention_everyone/
        // pinned/nsfw + one LIKE per content word) on top of authors/mentions/id bounds.
        var options = QuerySearchOptions(r, r.Route("guildId") == null);
        var content = r.Query("content");
        if (content?.Length > 8000) throw Invalid("Search text exceeds the SQL Server search limit");
        var (conditions, conditionArgs) = SearchConditions(options);
        string filter = $"""
            FROM dbo.messages m WHERE {VisibleMessage}
            AND m.channel_id IN (SELECT id FROM OPENJSON(@channels) WITH (id bigint '$'))
            AND (@g IS NULL OR m.guild_id=@g)
            AND (@authors=N'[]' OR m.author_id IN (SELECT id FROM OPENJSON(@authors) WITH (id bigint '$')))
            AND (@min IS NULL OR m.id>@min)
            AND (@max IS NULL OR m.id<@max)
            AND (@mentions=N'[]' OR m.mention_everyone=1 OR EXISTS (
                SELECT 1 FROM dbo.message_user_mentions u JOIN OPENJSON(@mentions) WITH (id bigint '$') j ON j.id=u.user_id WHERE u.message_id=m.id)
                OR EXISTS (SELECT 1 FROM dbo.message_role_mentions mr JOIN dbo.member_roles rr ON rr.role_id=mr.role_id
                    JOIN dbo.members mb ON mb.[index]=rr.[index] JOIN OPENJSON(@mentions) WITH (id bigint '$') j ON j.id=mb.id
                    WHERE mr.message_id=m.id AND mb.guild_id=m.guild_id))
            {conditions}
            """;
        (string,object?)[] args = [("@channels",Ids(channels)),("@g",guild),("@authors",Ids(authors)),("@mentions",Ids(mentions)),
            ("@min",min),("@max",max),("@offset",offset),("@limit",limit),.. conditionArgs];
        // Upstream caps the counted hits at SEARCH_COUNT_CAP (10000) and orders by id.
        var count = Math.Min(Convert.ToInt64(await r.Scalar("SELECT COUNT_BIG(*) " + filter,args)),10000);
        var page = await r.Rows($"SELECT m.id {filter} ORDER BY m.id {order} OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY",
            row => row.GetInt64(0),args);
        var results = (await ForViewer(r,await LoadMessages(r,page,channels,false))).Select(message =>
        {
            message["hit"] = true;
            return new[] { message };
        }).ToArray();
        return Results.Json(new {analytics_id=(string?)null,doing_deep_historical_index=false,total_results=count,
            messages=results,threads=Array.Empty<object>(),members=Array.Empty<object>()});
    }
}
