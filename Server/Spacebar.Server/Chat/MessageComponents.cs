using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    private const int HasSnapshot = 1 << 14, ComponentsV2 = 1 << 15;

    // fb69198a src/schemas/api/messages/Components.ts and api/util/handlers/Message.ts:handleComps.
    // In this revision handleMessage runs the structural checks but does not invoke the returned
    // processMedia callback. An HTTP(S) media URL stays a URL; accepting components does not fetch it.
    private static JsonArray Components(Request r, JsonObject body, int flags)
    {
        var components = ArrayField(body,"components").DeepClone().AsArray();
        var buttonIds = new HashSet<string?>(StringComparer.Ordinal);
        foreach (var item in components)
        {
            var component = Object(item,"component");
            if ((flags & ComponentsV2) == 0 && Integer(component,"type") != 1) throw Invalid("Must be comp v2");
            Check(component,false);
        }
        return components;

        static JsonObject Object(JsonNode? node,string name) => node as JsonObject ?? throw Invalid($"Invalid {name}");
        static void Media(JsonNode? node)
        {
            var item = Object(node,"component media");
            var url = Text(item,"url");
            if (url == null || !Uri.TryCreate(url,UriKind.Absolute,out var uri) || uri.Scheme is not ("https" or "http" or "attachment"))
                throw Invalid("Invalid component media URL");
            // Do not accept caller assertions about attachment ownership, proxy URLs or fetched metadata.
            foreach (var key in item.Select(p => p.Key).Where(k => k != "url").ToArray()) item.Remove(key);
        }
        void Button(JsonObject button)
        {
            var style = Integer(button,"style");
            if (style is < 1 or > 6) throw Invalid("Invalid button style");
            if (style == 5) return;
            var id = Text(button,"custom_id");
            if (id != null && string.IsNullOrWhiteSpace(id) || !buttonIds.Add(id)) throw Invalid("Empty or duplicate button custom_id");
        }
        static void Display(JsonObject text)
        {
            if (Integer(text,"type") != 10 || Text(text,"content") == null) throw Invalid("Invalid text display");
        }
        void Check(JsonObject component,bool inContainer)
        {
            switch (Integer(component,"type"))
            {
                case 1:
                    var children = ArrayField(component,"components");
                    if (children.Count is < 1 or > 5) throw Invalid("Action rows require 1 to 5 children");
                    foreach (var item in children)
                    {
                        var child = Object(item,"action row child");
                        int type = Integer(child,"type");
                        if (type == 2) Button(child);
                        else if (type is < 3 or > 8 || Text(child,"custom_id") == null) throw Invalid("Invalid action row child");
                    }
                    break;
                case 9:
                    var section = ArrayField(component,"components");
                    if (section.Count < 1 || section.Count > r.Policy.Number("components_actionRowLimit",5)) throw Invalid("Invalid section length");
                    foreach (var item in section) Display(Object(item,"section text"));
                    var accessory = Object(component["accessory"],"section accessory");
                    switch (Integer(accessory,"type"))
                    {
                        case 2: Button(accessory); break;
                        case 11: Media(accessory["media"]); break;
                        default: throw Invalid("Invalid section accessory");
                    }
                    break;
                case 10: Display(component); break;
                case 12:
                    var gallery = ArrayField(component,"items");
                    if (gallery.Count < 1 || gallery.Count > r.Policy.Number("components_mediaGalleryLimit",10)) throw Invalid("Invalid gallery length");
                    foreach (var item in gallery) Media(Object(item,"gallery item")["media"]);
                    break;
                case 13: Media(component["file"]); break;
                case 14: break;
                case 17 when !inContainer:
                    if (component["components"] is not JsonArray items) throw Invalid("Invalid container");
                    foreach (var element in items) Check(Object(element,"container child"),true);
                    break;
                default: throw Invalid("Unsupported message component type");
            }
        }
    }

    // Resolve attachment:// URLs only against rows belonging to this message. This runs after
    // attachment binding inside the same transaction, including on edits that retain an attachment.
    private static async Task BindMedia(Request r,Channel channel,long id,JsonArray embeds,JsonArray components)
    {
        // Same-connection EF read + update (Bound): this runs inside the write transaction after
        // attachment binding, so the just-bound rows stay observable on the SAME connection and no
        // second connection joins the ambient scope. Column shape (typed Size/Mime/Width/Height)
        // matches the raw reader mapping exactly.
        await using var ef = EfChatReads.Bound(r.Db);
        var rows = await ef.Attachments
            .Where(a => a.MessageId == id && (a.ChannelId == channel.Id || a.ChannelId == null))
            .OrderBy(a => a.Id)
            .Select(a => new { Id = a.Id, Name = a.Filename, Size = a.Size, Mime = a.ContentType, Width = a.Width, Height = a.Height })
            .ToListAsync(r.Ct);
        var byName = rows.ToLookup(f => f.Name,StringComparer.Ordinal);
        void Bind(JsonNode? node,bool componentMedia)
        {
            if (node is JsonArray list) { foreach (var item in list) Bind(item,componentMedia); return; }
            if (node is not JsonObject obj) return;
            foreach (var (key,value) in obj.ToArray())
            {
                if (value is not JsonValue v || !v.TryGetValue<string>(out string? url)) { Bind(value,componentMedia); continue; }
                if (key is not ("url" or "icon_url") || !url.StartsWith("attachment://",StringComparison.OrdinalIgnoreCase)) continue;
                var file = byName[Uri.UnescapeDataString(url[13..])].FirstOrDefault() ?? throw Invalid("Unknown attachment reference in message media");
                var canonical = $"{r.Cdn}/attachments/{Id(channel.Id)}/{Id(file.Id)}/{Uri.EscapeDataString(file.Name)}";
                obj[key] = canonical;
                obj[key == "url" ? "proxy_url" : "proxy_icon_url"] = canonical;
                if (componentMedia && key == "url")
                {
                    obj["attachment_id"] = Id(file.Id);
                    obj["content_type"] = file.Mime;
                    if (file.Width != null) obj["width"] = file.Width;
                    if (file.Height != null) obj["height"] = file.Height;
                }
            }
        }
        Bind(embeds,false);
        Bind(components,true);
        await ef.Messages.Where(m => m.Id == id && m.ChannelId == channel.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Embeds, embeds.ToJsonString())
                .SetProperty(m => m.Components, components.ToJsonString()), r.Ct);
    }
}
