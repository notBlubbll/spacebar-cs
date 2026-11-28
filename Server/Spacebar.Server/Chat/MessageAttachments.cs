using System.Text.Json.Nodes;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    // fb69198a src/api/util/handlers/Message.ts:processMessageOptionAttachments. The native
    // filesystem CDN and API share the store; no loopback HTTP or client-supplied URL is trusted.
    private sealed partial class Request
    {
        public IReadOnlyList<IFormFile> Uploads { get; private set; } = [];
        public MediaStore Store => store ??= new MediaStore(Http.RequestServices.GetRequiredService<IConfiguration>(),
            Http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath);
        private MediaStore? store;
        public readonly List<string> CreatedBlobs = [], RetiredBlobs = [];
        public int FileLimit => Math.Min(Policy.Number("limits_message_maxAttachmentSize",1024*1024*1024),
            Math.Clamp(Policy.Number("cdn_maxAttachmentSize",25*1024*1024),1,100*1024*1024));
        public async Task CleanupBlobs(bool committed)
        {
            foreach (var path in committed ? RetiredBlobs : CreatedBlobs)
            {
                try { await Store.DeleteAsync(path,Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping); }
                catch (Exception e)
                {
                    Http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Spacebar.Chat").LogWarning(e,"Could not remove a retired attachment blob");
                }
            }
        }
    }

    private static async Task AttachFiles(Request r, Channel ch,long message,JsonObject body,JsonArray? existing)
    {
        var descriptions = ArrayField(body,"attachments").Select(n => n as JsonObject ?? throw Invalid("Expected attachment object")).ToList();
        var limit = r.Policy.Number("limits_message_maxAttachments",15);
        if (descriptions.Count > limit || r.Uploads.Count > limit) throw Invalid("Too many attachments");
        var uploads = new Dictionary<string,IFormFile>(StringComparer.Ordinal);
        for (var i = 0; i < r.Uploads.Count; i++)
        {
            var file = r.Uploads[i];
            string key = file.Name.StartsWith("files[",StringComparison.Ordinal) && file.Name.EndsWith(']') ? file.Name[6..^1] : i.ToString();
            if (!uploads.TryAdd(key,file)) throw Invalid("Duplicate file identifier");
        }
        var keep = new HashSet<long>();
        var old = (existing ?? []).OfType<JsonObject>().ToDictionary(a => Snowflake(a["id"]!.ToString(),"attachment id"));
        var seenClouds = new HashSet<string>(StringComparer.Ordinal);
        var added = 0;
        foreach (var desc in descriptions)
        {
            if (Text(desc,"uploaded_filename") is string cloud)
            {
                if (!seenClouds.Add(cloud)) throw Invalid("Duplicate uploaded file");
                var item = (await r.Rows("""
                    SELECT user_filename,size,content_type,width,height FROM dbo.cloud_attachments WITH (UPDLOCK, HOLDLOCK)
                    WHERE upload_filename=@p AND user_id=@u AND channel_id=@c AND size IS NOT NULL
                    """,row => new { Name=row.GetString(0),Size=row.GetInt32(1),Mime=Str(row,2),Width=(int?)Long(row,3),Height=(int?)Long(row,4) },
                    ("@p",cloud),("@u",r.User),("@c",ch.Id))).SingleOrDefault() ?? throw Invalid("Unknown or incomplete uploaded file");
                var parts = cloud.Split('/');
                if (parts.Length != 4 || parts[0] != Id(ch.Id) || !parts.All(MediaStore.Safe) || item.Name != parts[3]) throw Invalid("Invalid uploaded file path");
                await using var src = await r.Store.OpenAsync("attachments/" + cloud,false,r.Ct) ?? throw Invalid("Upload data is missing");
                var bytes = await MediaStore.ReadBounded(src,r.FileLimit,r.Ct);
                await InsertBlob(r,ch,message,item.Name,bytes,item.Size,item.Mime,item.Width,item.Height,desc);
                added++;
            }
            else if (desc["id"]?.ToString() is string client && uploads.Remove(client,out var file))
            {
                await InsertUpload(r,ch,message,file,desc);
                added++;
            }
            else if (long.TryParse(desc["id"]?.ToString(),out long id) && old.ContainsKey(id) && keep.Add(id))
            {
                if (desc.ContainsKey("description")) await r.Execute("UPDATE dbo.attachments SET description=@d WHERE id=@id AND message_id=@m",("@d",Text(desc,"description")),("@id",id),("@m",message));
            }
            else throw Invalid("Attachment does not belong to this message or upload");
        }
        if (!body.ContainsKey("attachments")) keep.UnionWith(old.Keys);
        if (keep.Count + added + uploads.Count > limit) throw Invalid("Too many attachments");
        foreach (var file in uploads.Values) await InsertUpload(r,ch,message,file,new JsonObject());
        foreach (var (id,att) in old.Where(p => !keep.Contains(p.Key)))
        {
            await r.Execute("DELETE dbo.attachments WHERE id=@a AND message_id=@m AND channel_id=@c",("@a",id),("@m",message),("@c",ch.Id));
            if (att["filename"]?.ToString() is string name && MediaStore.Safe(name)) r.RetiredBlobs.Add($"attachments/{ch.Id}/{id}/{name}");
        }
    }
    private static async Task InsertUpload(Request r,Channel ch,long message,IFormFile file,JsonObject desc)
    {
        string name = MediaStore.CleanName(Text(desc,"filename") ?? file.FileName);
        if (!MediaStore.Safe(name)) throw Invalid("Invalid attachment filename");
        await using var stream = file.OpenReadStream();
        var bytes = await MediaStore.ReadBounded(stream,r.FileLimit,r.Ct);
        var info = MediaContent.Detect(bytes);
        await InsertBlob(r,ch,message,name,info.StripMetadata(bytes),bytes.Length,info.Mime,info.Width,info.Height,desc);
    }
    private static async Task InsertBlob(Request r,Channel ch,long message,string name,byte[] bytes,int size,string? mime,int? width,int? height,JsonObject desc)
    {
        var id = r.Next();
        var path = $"attachments/{ch.Id}/{id}/{name}";
        await r.Execute("""
            INSERT dbo.attachments(id,message_id,channel_id,filename,size,content_type,width,height,description,title)
            VALUES(@a,@m,@c,@name,@size,@mime,@width,@height,@desc,@title)
            """,("@a",id),("@m",message),("@c",ch.Id),("@name",name),("@size",size),("@mime",mime),("@width",width),("@height",height),
            ("@desc",Text(desc,"description")),("@title",Text(desc,"title")));
        r.CreatedBlobs.Add(path);
        await r.Store.Write(path,bytes,r.Ct);
    }
}
