using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    private static JsonObject Only(JsonObject source,params string[] fields)
    {
        var result = new JsonObject();
        foreach (var key in fields) if (source.TryGetPropertyValue(key,out var node)) result[key] = node?.DeepClone();
        return result;
    }
    private static JsonObject PartialUser(JsonObject user) => Only(user,"id","username","discriminator","avatar","global_name","bot","system","banner","accent_color","public_flags","avatar_decoration_data");
    private static void ProjectInteraction(JsonObject data,JsonNode? user)
    {
        if (user != null) data["user"] = user.DeepClone();
        foreach (var key in new[] { "user", "target_user" }) if (data[key] is JsonObject u) data[key] = PartialUser(u);
        if (data["triggering_interaction_metadata"] is JsonObject nested) ProjectInteraction(nested,null);
    }
    // Exact stored subset of fb69198a Message.toSnapshot(). Never recurse into an existing forward or
    // copy its author, guild, poll/voter lists, referenced_message, interaction, or arbitrary private JSON.
    private static JsonObject Snapshot(JsonObject source)
    {
        var result = Only(source,"attachments","components","content","edited_timestamp","embeds","flags","mention_roles","timestamp","type");
        var mentions = new JsonArray();
        foreach (var u in (source["mentions"] as JsonArray ?? []).OfType<JsonObject>()) mentions.Add(PartialUser(u));
        result["mentions"] = mentions;
        return result;
    }

    private sealed record AttachmentOwner(long Channel,long Message,long Id,string Filename);
    private sealed partial class Request
    {
        // Per operation, not global. Clear before gateway dispatch so a pre-commit HTTP check
        // cannot grant a different recipient access after a permission or attachment change.
        private readonly Dictionary<long,AttachmentOwner?> attachmentOwners = [];
        private readonly Dictionary<(long User,long Channel,ulong Bits),bool> projectionPermissions = [];
        private CdnPolicy? cdnPolicy;
        public void ResetProjection() { attachmentOwners.Clear(); projectionPermissions.Clear(); }
        // Attachment URLs are signed by the media layer (CdnPolicy), never by the chat layer: the
        // signature must use the current key/expiry and the CDN's own IP/UA rules. One policy load
        // per request; when signing is off the URL is returned untouched.
        public async Task<string> SignMedia(string url)
        {
            cdnPolicy ??= await CdnPolicy.Load(Http,Db,Ct);
            return cdnPolicy.Signed ? cdnPolicy.Sign(Http,url) : url;
        }
        public void RememberAttachment(long channel,long message,JsonObject att)
        {
            if (long.TryParse(att["id"]?.ToString(),out var id) && att["filename"]?.ToString() is string name)
                attachmentOwners[id] = new(channel,message,id,name);
        }
        public async Task<AttachmentOwner?> LookupAttachment(long id)
        {
            if (attachmentOwners.TryGetValue(id,out var cached)) return cached;
            // Plain attachment-owner read on the request's own connection. The visible-message flag and
            // the channel match are the same predicate the raw query had; a missing row stays null.
            (long Channel, long Message, long Id, string Filename)? owner;
            await using (var ef = EfChatReads.Bound(db))
                owner = await EfChatReads.AttachmentOwnerRow(ef, Ct, id);
            var rows = owner is { } found ? new[] { new AttachmentOwner(found.Channel, found.Message, found.Id, found.Filename) } : Array.Empty<AttachmentOwner>();
            return attachmentOwners[id] = rows.SingleOrDefault();
        }
        public async Task<bool> VisibleTo(long viewer,long channel,ulong bits)
        {
            var key = (viewer,channel,bits);
            return projectionPermissions.TryGetValue(key,out var allowed) ? allowed :
                projectionPermissions[key] = await ChannelAccess.HasAsync(db,viewer,channel,bits,Ct);
        }
    }
    private static bool Positive(JsonNode? node,out long id) => long.TryParse(node?.ToString(),NumberStyles.None,CultureInfo.InvariantCulture,out id) && id > 0;

    private static async Task<List<JsonObject>> ForViewer(Request r,List<JsonObject> messages)
    {
        var result = new List<JsonObject>(messages.Count);
        foreach (var message in messages) result.Add(await ForViewer(r,message,r.User));
        return result;
    }
    // Message.publicReactions: count is normal+burst, count_details splits them, me/me_burst
    // mark the viewer in each list, and the raw user-id lists never leave the server.
    private static void ProjectReaction(JsonObject reaction, long viewer)
    {
        var normal = reaction["user_ids"] as JsonArray ?? new JsonArray();
        var burst = reaction["burst_user_ids"] as JsonArray ?? new JsonArray();
        reaction["count"] = normal.Count + burst.Count;
        reaction["count_details"] = new JsonObject { ["burst"] = burst.Count, ["normal"] = normal.Count };
        reaction["burst_colors"] = reaction["burst_colors"]?.DeepClone() ?? new JsonArray();
        reaction["me"] = normal.Any(u => u?.ToString() == Id(viewer));
        reaction["me_burst"] = burst.Any(u => u?.ToString() == Id(viewer));
        reaction.Remove("user_ids");
        reaction.Remove("burst_user_ids");
    }
    private static async Task<JsonObject> ForViewer(Request r,JsonObject stored,long viewer,bool sign = true)
    {
        var message = stored.DeepClone().AsObject();
        message.Remove("_thread_parent");
        long channel = Snowflake(message["channel_id"]?.ToString(),"channel"), id = Snowflake(message["id"]?.ToString(),"message");
        foreach (var reaction in (message["reactions"] as JsonArray ?? []).OfType<JsonObject>())
            ProjectReaction(reaction, viewer);
        foreach (var answer in (message["poll"]?["results"]?["answer_counts"] as JsonArray ?? []).OfType<JsonObject>())
        {
            answer["me_voted"] = (answer["voters"] as JsonArray)?.Any(u => u?.ToString() == Id(viewer)) ?? false;
            answer.Remove("voters");
        }
        if (message["thread"] is JsonObject thread && (!Positive(thread["id"],out var threadId) || !await r.VisibleTo(viewer,threadId,View))) message.Remove("thread");
        if (message["mention_channels"] is JsonArray mentioned)
            foreach (var ch in mentioned.ToArray())
                if (!Positive(ch?["id"],out var mentionedId) || !await r.VisibleTo(viewer,mentionedId,View)) mentioned.Remove(ch);
        if (message["referenced_message"] is JsonObject parent)
        {
            if (Positive(parent["channel_id"],out var parentChannel) && await r.VisibleTo(viewer,parentChannel,History))
                message["referenced_message"] = await ForViewer(r,parent,viewer,sign);
            else message.Remove("referenced_message");
        }
        await ProjectMedia(r,message,viewer,channel,id,true,sign);
        if (message["message_snapshots"] is JsonArray snapshots)
        {
            var reference = message["message_reference"] as JsonObject;
            bool channelKnown = Positive(reference?["channel_id"],out var sourceChannel);
            bool sourceKnown = Positive(reference?["message_id"],out var sourceMessage);
            bool canRead = channelKnown && sourceKnown && await r.VisibleTo(viewer,sourceChannel,History);
            var filtered = new JsonArray();
            foreach (var snapshot in snapshots.OfType<JsonObject>())
            {
                if (snapshot["message"] is not JsonObject raw) continue;
                var safe = Snapshot(raw);
                await ProjectMedia(r,safe,viewer,sourceChannel,sourceMessage,canRead,sign);
                filtered.Add(new JsonObject { ["message"]=safe });
            }
            message["message_snapshots"] = filtered;
        }
        return message;
    }

    private static async Task ProjectMedia(Request r,JsonObject message,long viewer,long channel,long id,bool canReadOwner,bool sign)
    {
        // Attachment descriptors must match the *actual* owning message, not a caller-supplied
        // origin URL or an imported snapshot's filename/path. Rebuild URLs; never forward stored signatures.
        var valid = new JsonArray();
        if (canReadOwner && message["attachments"] is JsonArray attachments)
            foreach (var att in attachments.OfType<JsonObject>())
            {
                if (!Positive(att["id"],out var attachmentId)) continue;
                var owner = await r.LookupAttachment(attachmentId);
                if (owner == null || owner.Channel != channel || owner.Message != id || owner.Filename != att["filename"]?.ToString()) continue;
                var descriptor = Only(att,"id","filename","size","width","height","content_type","description","flags","title","duration_secs","waveform","placeholder","placeholder_version","content_scan_version","clip_created_at");
                var url = await MediaUrl(r,owner,sign);
                descriptor["url"] = url;
                descriptor["proxy_url"] = url;
                valid.Add(descriptor);
            }
        message["attachments"] = valid;
        foreach (var key in new[] { "embeds", "components" })
            if (message[key] is JsonArray rich) await RepairLinks(r,rich,viewer,channel,id,canReadOwner,sign);
    }

    private static async Task<string> MediaUrl(Request r,AttachmentOwner owner,bool sign)
    {
        string url = $"{r.Cdn}/attachments/{Id(owner.Channel)}/{Id(owner.Id)}/{Uri.EscapeDataString(owner.Filename)}";
        return sign ? await r.SignMedia(url) : url;
    }
    private static async Task<bool> RepairLinks(Request r,JsonNode node,long viewer,long channel,long id,bool canReadOwner,bool sign)
    {
        if (node is JsonArray a)
        {
            for (int i=a.Count-1;i>=0;i--)
                if (a[i] is {} child && !await RepairLinks(r,child,viewer,channel,id,canReadOwner,sign)) a.RemoveAt(i);
            return true;
        }
        if (node is not JsonObject obj) return true;
        foreach (var (key,value) in obj.ToArray())
        {
            if (value is JsonArray or JsonObject)
            {
                if (!await RepairLinks(r,value,viewer,channel,id,canReadOwner,sign))
                {
                    if (key is "media" or "file" or "accessory") return false;
                    obj.Remove(key);
                }
                continue;
            }
            if (key is not ("url" or "proxy_url" or "icon_url" or "proxy_icon_url") || value is not JsonValue v || !v.TryGetValue<string>(out var url)) continue;
            if (url.StartsWith("attachment:",StringComparison.OrdinalIgnoreCase)) return false;
            if (!Uri.TryCreate(url,UriKind.Absolute,out var uri) || uri.Scheme is not ("http" or "https")) continue;
            var cdn = r.CdnUri;
            if (Uri.Compare(cdn,uri,UriComponents.SchemeAndServer,UriFormat.SafeUnescaped,StringComparison.OrdinalIgnoreCase) != 0) continue;
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            int start = path.IndexOf("/attachments/",StringComparison.OrdinalIgnoreCase);
            if (start < 0) continue;
            // May be an old URL without /cdn, but it can only be reissued at our canonical endpoint for a real row.
            var parts = path[(start+13)..].Split('/');
            if (!canReadOwner || parts.Length != 3 || !long.TryParse(parts[0],NumberStyles.None,CultureInfo.InvariantCulture,out var mediaChannel) ||
                !long.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out var att)) return false;
            var owner = await r.LookupAttachment(att);
            if (owner == null || owner.Channel != mediaChannel || owner.Filename != parts[2]) return false;
            if ((owner.Channel != channel || owner.Message != id) && !await r.VisibleTo(viewer,owner.Channel,History)) return false;
            obj[key] = await MediaUrl(r,owner,sign);
        }
        // Keep the remaining valid entries of a gallery/row; avoid sending malformed empty components.
        if (obj["type"] is JsonValue t && t.TryGetValue<int>(out var type))
        {
            if (type is 1 or 9 or 17 && obj["components"] is JsonArray {Count:0}) return false;
            if (type == 12 && obj["items"] is JsonArray {Count:0}) return false;
        }
        return true;
    }

    // Gateway/ThreadSync.ts:46-56 reuses the REST message projection for most_recent_messages:
    // one public message per thread's last_message_id, in id order. The gateway opens its own
    // autocommit connection so this read never joins the gateway's transaction.
    internal static async Task<List<JsonObject>> GatewayMostRecentMessages(
        HttpContext http, Microsoft.Data.SqlClient.SqlConnection db, long viewer,
        IReadOnlyCollection<long> ids, IReadOnlyCollection<long> channels)
    {
        if (ids.Count == 0) return [];
        var request = new Request(http, db, viewer);
        request.Policy = await ChatPolicy.Load(request);
        // No reply hydration: upstream loads only author, attachments and sticker_items.
        return await ForViewer(request, await LoadMessages(request, ids, channels, replies: false));
    }
}
