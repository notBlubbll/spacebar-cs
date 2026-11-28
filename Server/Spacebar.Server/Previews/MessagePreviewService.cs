// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Data;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

/// <summary>Enqueue only committed message writes. Unavailable/full queues return false without blocking the chat request.</summary>
public sealed class MessagePreviewService : BackgroundService
{
    private sealed record Work(long Channel, long Message, long Actor);
    private sealed record Snapshot(string Content,string Embeds,DateTime? Edited,int Flags,long? Guild);
    private readonly Channel<Work> queue = Channel.CreateBounded<Work>(new BoundedChannelOptions(128) { FullMode = BoundedChannelFullMode.Wait });
    private readonly IConfiguration config;
    private readonly SpacebarDatabase database;
    private readonly SpacebarSnowflake ids;
    private readonly SpacebarEvents events;
    private readonly ILogger<MessagePreviewService> log;
    internal PreviewPolicy? Policy { get; private set; }
    internal PublicPreviewHttp? Http { get; private set; }
    private readonly Func<PreviewPolicy,PublicPreviewHttp> transport;

    public MessagePreviewService(IConfiguration configuration,SpacebarDatabase database,SpacebarSnowflake ids,SpacebarEvents events,ILogger<MessagePreviewService> logger)
        : this(configuration,database,ids,events,logger,policy => new(policy)) { }
    internal MessagePreviewService(IConfiguration configuration,SpacebarDatabase database,SpacebarSnowflake ids,SpacebarEvents events,ILogger<MessagePreviewService> logger,
        Func<PreviewPolicy,PublicPreviewHttp> transport)
    { config=configuration; this.database=database; this.ids=ids; this.events=events; log=logger; this.transport=transport; }

    public override async Task StartAsync(CancellationToken ct)
    {
        Policy = await PreviewPolicy.LoadAsync(config,database,ct);
        if (Policy.Enabled) Http = transport(Policy);
        await base.StartAsync(ct);
    }

    // Test-only seam: lets a database-free test assign an already-built policy/transport directly,
    // bypassing StartAsync's PreviewPolicy.LoadAsync (which always opens a SQL connection when enabled).
    internal void AssignForTests(PreviewPolicy policy, PublicPreviewHttp http)
    {
        Policy = policy;
        Http = http;
    }
    public bool TryQueue(long channelId,long messageId,long actorId) => Policy?.Enabled==true && channelId>0 && messageId>0 && actorId>0 && queue.Writer.TryWrite(new(channelId,messageId,actorId));
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Http==null ? Task.CompletedTask : Task.WhenAll(Worker(stoppingToken),Worker(stoppingToken));
    private async Task Worker(CancellationToken stopping)
    {
        var generator = new PreviewGenerator(Policy!,Http!);
        var cache = new PreviewCache(Policy!,ids);
        await foreach (var work in queue.Reader.ReadAllAsync(stopping))
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            try { await Process(work,generator,cache,deadline.Token); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            catch (Exception e) { log.LogWarning("Message preview work failed ({ErrorType})",e.GetType().Name); }
        }
    }
    public override async Task StopAsync(CancellationToken ct) { queue.Writer.TryComplete(); await base.StopAsync(ct); }
    public override void Dispose() { Http?.Dispose(); base.Dispose(); }

    private const ulong View = 1UL << 10, EmbedLinks = 1UL << 14, History = 1UL << 16;
    private static async Task<Snapshot?> Load(SqlConnection db, Work w, CancellationToken ct)
    {
        await using var cmd=AccountSql.Command(db,"""
            SELECT COALESCE(m.content,''),m.embeds,m.edited_timestamp,m.flags,c.guild_id FROM dbo.messages m
            JOIN dbo.channels c ON c.id=m.channel_id JOIN dbo.users u ON u.id=m.author_id
            WHERE m.id=@m AND m.channel_id=@c AND m.author_id=@u AND m.webhook_id IS NULL AND m.type IN (0,19)
            AND (m.flags & 68)=0 AND u.disabled=0 AND u.deleted=0 AND DATALENGTH(m.content)<=2097152 AND DATALENGTH(m.embeds)<=1048576
            """,null,("m",w.Message),("c",w.Channel),("u",w.Actor));
        await using var r=await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new(r.GetString(0),r.GetString(1),r.IsDBNull(2)?null:r.GetDateTime(2),r.GetInt32(3),r.IsDBNull(4)?null:r.GetInt64(4)) : null;
    }
    private async Task Process(Work w,PreviewGenerator generator,PreviewCache cache,CancellationToken ct)
    {
        await using var db=await database.OpenAsync(ct);
        var snapshot=await Load(db,w,ct);
        if (snapshot==null || !await ChannelAccess.HasAsync(db,w.Actor,w.Channel,EmbedLinks,ct)) return;
        var existing=JsonNode.Parse(snapshot.Embeds) as JsonArray;
        if (existing==null) return;
        var generated=new JsonArray();
        var oldCards=new Dictionary<string,JsonArray>(StringComparer.Ordinal);
        async Task<JsonArray> PreserveRich()
        {
            var rich=new JsonArray();
            foreach (var item in existing.OfType<JsonObject>())
            {
                if (item["type"]?.ToString()!="rich") continue;
                var url=Policy!.Target(item["url"]?.ToString());
                if (url!=null)
                {
                    if (!oldCards.TryGetValue(url.AbsoluteUri,out var old)) oldCards[url.AbsoluteUri]=old=(await cache.Read(db,url,ct)).Raw;
                    if (old.Any(card=>JsonNode.DeepEquals(card,item))) continue;
                }
                rich.Add(item.DeepClone());
            }
            return rich;
        }
        var result=await PreserveRich();
        foreach (var uri in generator.Extract(snapshot.Content))
        {
            if (result.Count+generated.Count>=Policy!.MaxEmbeds) break;
            var (stored,fresh)=await cache.Read(db,uri,ct);
            var cards=fresh ? stored.Select(node=>cache.Rehydrate(uri,node)).OfType<JsonObject>().ToArray() : [];
            if (cards.Length==0)
            {
                try
                {
                    if (await generator.Generate(uri,ct) is not JsonObject raw || cache.Rehydrate(uri,raw) is not JsonObject clean) continue;
                    await cache.Write(db,uri,clean,ct);
                    cards=[clean];
                }
                catch (Exception ex) when (ex is PreviewFailure or HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested) { continue; }
            }
            foreach (var card in cards.Take(Policy.MaxEmbeds-result.Count-generated.Count)) generated.Add(card);
        }
        foreach (var item in generated) result.Add(item?.DeepClone());
        if (JsonNode.DeepEquals(result,existing)) return;
        // No locks are held while DNS, HTTP or image decoding runs. Compare all inputs again under the write transaction.
        string json=result.ToJsonString();
        await using (var tx=(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct))
        {
            var store=new GuildStore(db,tx,ct);
            if ((await ChannelAccess.BitsAsync(store,w.Actor,w.Channel) & (View|EmbedLinks))!=(View|EmbedLinks)) return;
            await using var write=AccountSql.Command(db,"""
                UPDATE m SET embeds=@new FROM dbo.messages m JOIN dbo.users u ON u.id=m.author_id
                WHERE m.id=@m AND m.channel_id=@c AND m.author_id=@u AND m.webhook_id IS NULL AND m.type IN(0,19)
                  AND u.disabled=0 AND u.deleted=0 AND m.flags=@flags AND m.embeds=@old AND m.content=@content
                  AND (m.edited_timestamp=@edited OR m.edited_timestamp IS NULL AND @edited IS NULL)
                """,tx,("new",json),("m",w.Message),("c",w.Channel),("u",w.Actor),("flags",snapshot.Flags),("old",snapshot.Embeds),("content",snapshot.Content));
            write.Parameters.Add("@edited",SqlDbType.DateTime2).Value=(object?)snapshot.Edited ?? DBNull.Value;
            if (await write.ExecuteNonQueryAsync(ct)!=1) return;
            await tx.CommitAsync(ct);
        }
        var recipients=await new GuildStore(db,null,ct).Rows(snapshot.Guild.HasValue ? "SELECT id FROM dbo.members WHERE guild_id=@g" : "SELECT user_id AS id FROM dbo.recipients WHERE channel_id=@c AND closed=0",("g",snapshot.Guild),("c",w.Channel));
        var update=new JsonObject { ["id"]=AccountSql.Id(w.Message),["channel_id"]=AccountSql.Id(w.Channel),["embeds"]=result };
        if (snapshot.Guild is long guild) update["guild_id"]=AccountSql.Id(guild);
        foreach (var row in recipients)
            if (await ChannelAccess.HasAsync(db,row.Id(),w.Channel,History,ct)) events.PublishToUser(row.Id(),"MESSAGE_UPDATE",update);
    }
}
