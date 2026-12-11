using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Transactions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    // Mounted routes: fb69198a src/api/routes/channels/#channel_id/polls/#poll_id,
    // particularly answers/@me.ts (PUT replaces the user's complete set of votes).
    private static async Task<JsonObject> CreatePoll(Request r, Channel channel, JsonNode? input, DateTime timestamp)
    {
        // Upstream: isTextChannel(channel.type); only store, category, forum and directory are not.
        if (channel.Type is 4 or 6 or 14 or 15) throw new ChatError(400,520002,"Invalid channel type for poll creation");
        if (!channel.Dm) await r.Require(channel,1UL<<49); // SEND_POLLS
        if (input is not JsonObject spec || spec["question"] is not JsonObject question) throw Invalid("poll.question must be a poll media object");
        string QuestionText(JsonObject media, int length) => Text(media,"text") is { } text && !string.IsNullOrWhiteSpace(text) && text.Length <= length
            ? text : throw Invalid($"Poll text must contain 1 to {length} characters");
        string questionText = QuestionText(question,300);
        if (question["emoji"] != null) throw Invalid("Poll questions support text only");
        var duration = Integer(spec,"duration",24);
        if (duration is < 1 or > 768 || Integer(spec,"layout_type",1) != 1) throw Invalid("Invalid poll duration or layout");
        var inputs = ArrayField(spec,"answers");
        if (inputs.Count is < 1 or > 10) throw Invalid("A poll must contain 1 to 10 answers");
        var answers = new JsonArray();
        foreach (var inputAnswer in inputs)
        {
            if (inputAnswer is not JsonObject a || a["poll_media"] is not JsonObject source) throw Invalid("Invalid poll answer");
            var media = new JsonObject { ["text"]=QuestionText(source,55) };
            if (source["emoji"] != null)
            {
                if (source["emoji"] is not JsonObject emoji) throw Invalid("Invalid poll emoji");
                if (emoji["id"] != null)
                {
                    long id = Snowflake(emoji["id"]!.ToString(),"emoji.id");
                    await using var ctx = EfChatReads.Bound(r.Db);
                    var custom = await EfChatReads.CustomEmoji(ctx,r.Ct,id,availableOnly: true) ?? throw Invalid("Unknown poll emoji");
                    if (custom.Guild != channel.Guild) await r.Require(channel,ExternalEmoji);
                    media["emoji"] = new JsonObject { ["id"]=Id(id),["name"]=custom.Name,["animated"]=custom.Animated };
                }
                else if (Text(emoji,"name") is string { Length: > 0 and <= 128 } name) media["emoji"] = new JsonObject { ["name"]=name };
                else throw Invalid("Invalid poll emoji");
            }
            answers.Add(new JsonObject { ["answer_id"]=answers.Count+1,["poll_media"]=media });
        }
        return new JsonObject { ["question"]=new JsonObject { ["text"]=questionText },["answers"]=answers,
            ["expiry"]=timestamp.AddHours(duration).ToString("O"),["allow_multiselect"]=Bool(spec,"allow_multiselect"),["layout_type"]=1,
            ["results"]=new JsonObject { ["answer_counts"]=new JsonArray(),["is_finalized"]=false } };
    }

    private sealed record PollMessage(long Id, long? Author, JsonObject Poll);
    private static async Task<PollMessage?> ReadPoll(Request r, SpacebarDbContext ctx, long channel, long message)
    {
        var row = await EfChatReads.VisiblePoll(ctx,r.Ct,channel,message);
        if (row == null) return null;
        if (row.Value.Poll is null) throw new ChatError(400,520006,"Message does not contain a poll");
        var poll = JsonNode.Parse(row.Value.Poll)?.AsObject() ?? throw new ChatError(400,520006,"Message does not contain a poll");
        return new PollMessage(row.Value.Id,row.Value.Author,poll);
    }
    private static bool Due(JsonObject poll) => DateTimeOffset.TryParse(poll["expiry"]?.ToString(),CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,out var end) && end <= DateTimeOffset.UtcNow;
    private static bool Finalized(JsonObject poll) => poll["results"] is JsonObject res && Bool(res,"is_finalized");
    private static int AnswerId(JsonNode? id) => int.TryParse(id?.ToString(),NumberStyles.None,CultureInfo.InvariantCulture,out var n) && n > 0
        ? n : throw Invalid("Invalid poll answer ID");
    private static JsonArray Counts(JsonObject poll)
    {
        poll["results"] ??= new JsonObject { ["is_finalized"]=false };
        var result = poll["results"]!.AsObject();
        result["answer_counts"] ??= new JsonArray();
        return result["answer_counts"]!.AsArray();
    }
    private static HashSet<string> StoredVoters(JsonObject count)
    {
        // Never turn a count-only legacy import into a fabricated voter's identity.
        if (count["voters"] is not JsonArray && Integer(count,"count") > 0) throw new ChatError(409,0,"The stored poll has counts but no voter identities");
        return ArrayField(count,"voters").Select(v => Id(Snowflake(v?.ToString(),"voter"))).ToHashSet(StringComparer.Ordinal);
    }
    private static async Task<IResult> Vote(Request r)
    {
        var ch = await r.GetChannel();
        await r.Require(ch,History);
        await using var ef = EfChatReads.Bound(r.Db);
        var poll = await ReadPoll(r,ef,ch.Id,r.RouteId("pollId")) ?? throw MissingMessage();
        if (Finalized(poll.Poll) || Due(poll.Poll)) throw new ChatError(400,520001,"Poll expired");
        if (await EfChatReads.UserBot(ef,r.Ct,r.User) is true) throw new ChatError(403,520000,"Poll voting blocked");
        var body = await r.Body();
        if (body["answer_ids"] is not JsonArray selected) throw Invalid("answer_ids must be an array");
        var desired = selected.Select(AnswerId).ToHashSet();
        if (desired.Count != selected.Count || !Bool(poll.Poll,"allow_multiselect") && desired.Count > 1) throw Invalid("Invalid number of poll answers");
        var options = ArrayField(poll.Poll,"answers").Select(a => AnswerId(a?["answer_id"])).ToHashSet();
        if (!desired.IsSubsetOf(options)) throw Invalid("Unknown poll answer");
        var counts = Counts(poll.Poll);
        bool changed = false;
        foreach (var id in options.Order())
        {
            var count = counts.OfType<JsonObject>().SingleOrDefault(x => AnswerId(x["id"]) == id);
            var voters = count == null ? new HashSet<string>() : StoredVoters(count);
            bool add = desired.Contains(id);
            if (!(add ? voters.Add(Id(r.User)) : voters.Remove(Id(r.User)))) continue;
            if (count == null) { count = new JsonObject { ["id"]=id.ToString(CultureInfo.InvariantCulture) }; counts.Add(count); }
            count["count"] = voters.Count;
            count["voters"] = JsonSerializer.SerializeToNode(voters);
            var data = EventIds(ch,poll.Id);
            data["answer_id"] = id;
            data["user_id"] = Id(r.User);
            r.Notify(ch,add ? "MESSAGE_POLL_VOTE_ADD" : "MESSAGE_POLL_VOTE_REMOVE",data);
            changed = true;
        }
        // Single-statement EF UPDATE over the request's own connection (same ambient scope):
        // SET poll=@poll WHERE channel_id=@c AND id=@m with the same serialized JSON value.
        if (changed) await ef.Messages.Where(m => m.ChannelId == ch.Id && m.Id == poll.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Poll, poll.Poll.ToJsonString()), r.Ct);
        return Results.Ok(); // TS res.send(): 200, no response document.
    }
    private static async Task<IResult> Voters(Request r)
    {
        var ch = await r.GetChannel();
        await r.Require(ch,History);
        var poll = await ReadPoll(r,EfChatReads.Context(r.Services),ch.Id,r.RouteId("pollId")) ?? throw MissingMessage();
        if (!int.TryParse(r.Route("answerId"),NumberStyles.None,CultureInfo.InvariantCulture,out int id) || id <= 0) throw Invalid("Invalid poll answer ID");
        if (!ArrayField(poll.Poll,"answers").Any(a => AnswerId(a?["answer_id"]) == id)) throw Invalid("Unknown poll answer");
        var count = Counts(poll.Poll).OfType<JsonObject>().SingleOrDefault(c => AnswerId(c["id"]) == id);
        var users = await r.Rows($"""
            SELECT TOP(@limit) {UserFields} FROM dbo.users u JOIN OPENJSON(@ids) WITH(id bigint '$') ids ON ids.id=u.id
            WHERE u.id>@after ORDER BY u.id
            """,ReadUser,("@limit",r.ClampNumber("limit",25,1,100)),("@after",QueryId(r,"after") ?? 0),
            ("@ids",count == null ? "[]" : JsonSerializer.Serialize(StoredVoters(count))));
        return Results.Json(new {users});
    }
    private static async Task<IResult> EndPoll(Request r)
    {
        var ch = await r.GetChannel();
        await using var ef = EfChatReads.Bound(r.Db);
        var entry = await ReadPoll(r,ef,ch.Id,r.RouteId("pollId")) ?? throw MissingMessage();
        if (entry.Author != r.User) throw Denied();
        if (Finalized(entry.Poll) || Due(entry.Poll)) throw new ChatError(400,520001,"Poll expired");
        entry.Poll["expiry"] = DateTime.UtcNow.ToString("O");
        var updated = await FinalizePoll(r,ef,ch,entry);
        return Results.Json(await ForViewer(r,updated,r.User));
    }

    private static async Task<JsonObject> FinalizePoll(Request r,SpacebarDbContext ef,Channel ch,PollMessage entry)
    {
        // Manual end, the periodic sweep and other host nodes all hold the same channel update lock.
        var counts = Counts(entry.Poll);
        var tallies = new Dictionary<int,int>();
        foreach (var answer in counts.OfType<JsonObject>())
        {
            int n = answer["voters"] is JsonArray ? StoredVoters(answer).Count : Integer(answer,"count");
            answer["count"] = n;
            tallies[AnswerId(answer["id"])] = n;
        }
        entry.Poll["results"]!["is_finalized"] = true;
        // Single-statement EF UPDATE on the caller's Bound connection (same ambient scope):
        // SET poll=@poll WHERE id=@m AND channel_id=@c with the same serialized JSON value.
        await ef.Messages.Where(m => m.Id == entry.Id && m.ChannelId == ch.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Poll, entry.Poll.ToJsonString()), r.Ct);
        var updated = await OneMessage(r,ch.Id,entry.Id,false);
        r.Notify(ch,"MESSAGE_UPDATE",updated,true);
        // Old Spacebar timers might already have emitted a result without marking the poll finalized.
        if (await r.Scalar("""
            SELECT 1 FROM dbo.messages WHERE channel_id=@c AND type=46 AND (message_reference_id=@m OR JSON_VALUE(message_reference,'$.message_id')=CONVERT(varchar(20),@m))
            """,("@c",ch.Id),("@m",entry.Id)) != null) return updated;
        int max = tallies.Values.DefaultIfEmpty().Max();
        var winners = tallies.Where(p => max > 0 && p.Value == max).Select(p => p.Key).ToArray();
        var fields = new JsonArray();
        void Field(string name,string value) => fields.Add(new JsonObject { ["name"]=name,["value"]=value });
        Field("poll_question_text",entry.Poll["question"]?["text"]?.ToString() ?? "");
        Field("total_votes",Id(tallies.Values.Sum(x => (long)x)));
        Field("victor_answer_votes",Id(max));
        if (winners.Length == 1 && ArrayField(entry.Poll,"answers").FirstOrDefault(a => AnswerId(a?["answer_id"]) == winners[0])?["poll_media"] is JsonObject media)
        {
            Field("victor_answer_id",Id(winners[0]));
            Field("victor_answer_text",media["text"]?.ToString() ?? "");
            if (media["emoji"] is JsonObject emoji)
                foreach (var key in new[] {"id","name","animated"}) if (emoji[key] != null) Field("victor_answer_emoji_"+key,emoji[key]!.ToString());
        }
        long resultId = r.Next();
        var embeds = new JsonArray(new JsonObject { ["type"]="poll_result",["id"]=Id(entry.Id),["fields"]=fields });
        await r.Execute("""
            INSERT dbo.messages(id,channel_id,guild_id,author_id,type,embeds,reactions,message_reference,message_reference_id)
            VALUES(@id,@c,@g,@author,46,@embeds,N'[]',@ref,@m);
            IF @author IS NOT NULL INSERT dbo.message_user_mentions(message_id,user_id) VALUES(@id,@author);
            UPDATE dbo.channels SET last_message_id=CASE WHEN last_message_id>@id THEN last_message_id ELSE @id END,
                message_count=CASE WHEN type IN (10,11,12) THEN ISNULL(message_count,0)+1 ELSE message_count END,
                total_message_sent=CASE WHEN type IN (10,11,12) THEN ISNULL(total_message_sent,0)+1 ELSE total_message_sent END WHERE id=@c;
            """,("@id",resultId),("@c",ch.Id),("@g",ch.Guild),("@author",entry.Author),("@embeds",embeds.ToJsonString()),
            ("@ref",EventIds(ch,entry.Id).ToJsonString()),("@m",entry.Id));
        r.Notify(ch,"MESSAGE_CREATE",await OneMessage(r,ch.Id,resultId,false),true);
        return updated;
    }

    private static void StartPollExpiry(WebApplication app)
    {
        // MapChat is called after Build; tie one runner to this host rather than a process-global timer per poll.
        Task runner = Task.CompletedTask;
        app.Lifetime.ApplicationStarted.Register(() => runner = Task.Run(() => SweepPolls(app.Services,app.Lifetime.ApplicationStopping)));
        app.Lifetime.ApplicationStopped.Register(() => runner.GetAwaiter().GetResult());
    }
    private static async Task SweepPolls(IServiceProvider services,CancellationToken ct)
    {
        var database = services.GetRequiredService<SpacebarDatabase>();
        var log = services.GetRequiredService<ILoggerFactory>().CreateLogger("Spacebar.PollExpiry");
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            do
            {
                try
                {
                    await using var db = await database.OpenAsync(ct);
                    long after = 0;
                    while (!ct.IsCancellationRequested)
                    {
                        var work = new Request(services,db,ct);
                        var due = await work.Rows("""
                            SELECT TOP(32) id,channel_id FROM dbo.messages WITH (READPAST,READCOMMITTEDLOCK)
                            WHERE id>@after AND channel_id IS NOT NULL AND (flags & 64)=0
                            AND poll IS NOT NULL AND ISNULL(JSON_VALUE(poll,'$.results.is_finalized'),'false')<>'true'
                            AND TRY_CONVERT(datetimeoffset,JSON_VALUE(poll,'$.expiry'),127)<=SYSUTCDATETIME() ORDER BY id
                            """,row => (Id:row.GetInt64(0),Channel:row.GetInt64(1)),("@after",after));
                        if (due.Count == 0) break;
                        foreach (var item in due)
                        {
                            after = item.Id;
                            try
                            {
                                var r = new Request(services,db,ct);
                                r.Policy = await ChatPolicy.Load(r);
                                using (var tx = new TransactionScope(TransactionScopeOption.Required,new TransactionOptions
                                    {IsolationLevel=System.Transactions.IsolationLevel.ReadCommitted},TransactionScopeAsyncFlowOption.Enabled))
                                {
                                    db.EnlistTransaction(Transaction.Current);
                                    var ch = await r.FindChannel(item.Channel);
                                    await using var ef = EfChatReads.Bound(r.Db);
                                    var poll = await ReadPoll(r,ef,item.Channel,item.Id);
                                    if (ch != null && poll != null && !Finalized(poll.Poll) && Due(poll.Poll)) await FinalizePoll(r,ef,ch,poll);
                                    tx.Complete();
                                }
                                await r.FlushEvents();
                            }
                            catch (Exception e) when (!ct.IsCancellationRequested) { log.LogWarning(e,"Could not finalize poll {Id}",item.Id); }
                        }
                        if (due.Count < 32) break;
                    }
                }
                catch (Exception e) when (!ct.IsCancellationRequested) { log.LogWarning(e,"Could not scan for expired polls"); }
            } while (await timer.WaitForNextTickAsync(ct));
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
    }
}
