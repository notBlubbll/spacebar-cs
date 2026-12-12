// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    private static async Task<IResult> InteractionCallback(Request r, InteractionRegistry registry)
    {
        var i = registry.Claim(r,r.Id("interactionId"),(string)r.Http.Request.RouteValues["interactionToken"]!);
        // Callbacks may be JSON or multipart/form-data (payload_json + files[n]).
        JsonElement body; IFormFileCollection? uploads = null;
        if (r.Http.Request.HasFormContentType)
        {
            var form = await r.Http.Request.ReadFormAsync(r.Ct);
            uploads = form.Files;
            if (form["payload_json"].Count > 1) throw GuildError.Invalid("payload_json");
            body = form["payload_json"].FirstOrDefault() is string json ? JsonSerializer.Deserialize<JsonElement>(json) : JsonSerializer.SerializeToElement(new { });
        }
        else body = await r.Body();
        GuildInput.Only(body,"type","data");
        if (!body.TryGetProperty("type",out var t)) throw GuildError.Invalid("type");
        int type = GuildInput.Number(t,"type",1,13);
        // Interaction.ts processInteractionCallback allowed map (e9d908f3).
        bool allowed = type switch
        {
            1 => i.Type == 1,
            2 or 3 => true,
            4 or 5 => i.Type is 2 or 3 or 5,
            6 or 7 => i.Type is 3 or 5,
            8 => i.Type == 4,
            9 => i.Type is 2 or 3,
            11 => i.Type is 2 or 3,
            12 => i.Type is 2 or 3 or 5,
            _ => false,
        };
        if (!allowed) throw new GuildError(400, 50035, "Interaction callback type is not valid for this interaction");
        if (type is 6 or 7 && i.Message == null) throw new GuildError(400, 50035, "This interaction is not attached to a message");
        var c = await InteractionAccess(r,i.User,i.App,i.Channel,i.Guild);
        if (c.Bot != i.Bot) throw GuildError.Denied();
        if (i.Command != null) await InvocableCommand(r,c,i.Command.Value);
        GuildRow? source = null;
        if (i.Message != null) source = await InteractionMessage(r,c,i.Message.Value,true);
        if (i.Type == 3 && (source?["components"] is not JsonElement components || !FindComponent(components,i.Name,i.CommandType).HasValue)) throw GuildError.Invalid("Component was removed or disabled");
        // Autocomplete interactions do not emit INTERACTION_SUCCESS; every other callback does.
        if (type != 8) r.Guild.Emit([i.User],"INTERACTION_SUCCESS",new { id=Snow(i.Id), nonce=i.Nonce??"" });
        long? responseMessage = null; bool responseEphemeral = false; bool responseLoading = false; GuildRow? resourceMessage = null; List<object>? autocomplete = null;
        if (type is 4 or 5 or 7)
        {
            var data = body.TryGetProperty("data",out var d) ? d : JsonSerializer.SerializeToElement(new { });
            var saved = await CallbackMessage(r,c,i,type,data,source,uploads);
            responseMessage = saved.MessageId; responseEphemeral = saved.Ephemeral; responseLoading = type == 5; resourceMessage = saved.Message;
            // Keep the response id so @original and follow-ups can resolve it for the token lifetime.
            registry.Response(i.Id, responseMessage, responseEphemeral, responseLoading);
        }
        else if (type == 6 && i.Message is long deferred) { registry.Response(i.Id, deferred, false, false); responseMessage = deferred; }
        else if (type == 8) autocomplete = await AutocompleteResult(r, i, body);
        else if (type == 9) await ModalResponse(r, i, body, registry);
        else if (type == 11) return await IframeModalResponse(r, i, body);
        else if (type == 12) await LaunchActivityResponse(r, i);
        if (r.Http.Request.Query["with_response"].ToString() == "true")
            return Results.Json(new
            {
                interaction = new { id = Snow(i.Id), type = i.Type, response_message_id = responseMessage is long rm ? Snow(rm) : null,
                    response_message_loading = responseLoading, response_message_ephemeral = responseEphemeral },
                // Interaction.ts:487: the autocomplete result is the resource of a with_response callback.
                resource = autocomplete != null ? (object)new { type, choices = autocomplete } : new { type, message = resourceMessage },
            });
        // Types 1, 2, 3 and 6 only acknowledge. The callback capability is consumed at commit.
        return Results.NoContent();
    }

    private static async Task<(long MessageId, bool Ephemeral, GuildRow Message)> CallbackMessage(Request r, InteractionContext c, Invocation i, int type, JsonElement data, GuildRow? source, IFormFileCollection? uploads)
    {
        GuildInput.Only(data,"content","tts","embeds","allowed_mentions","components","flags","attachments","poll");
        bool edit = type == 7;
        if (edit && source == null) throw GuildError.Invalid("Callback requires a component message");
        bool thread = c.Room.Int("type") is 10 or 11 or 12;
        ulong send = thread ? SendInThreads : Send;
        if ((c.BotBits & send) == 0 || c.Room["thread_metadata"] is JsonElement meta && meta.ValueKind==JsonValueKind.Object &&
            (meta.TryGetProperty("archived",out var a) && a.ValueKind==JsonValueKind.True || meta.TryGetProperty("locked",out var l) && l.ValueKind==JsonValueKind.True)) throw GuildError.Denied();
        if (!await EfApplicationReads.BotRightsUsable(r.Http, c.Bot, r.Ct)) throw GuildError.Denied();
        JsonElement? pollSpec = data.TryGetProperty("poll", out var pollValue) && pollValue.ValueKind != JsonValueKind.Null ? pollValue : null;
        if (pollSpec is JsonElement spec && (edit || spec.ValueKind != JsonValueKind.Object)) throw GuildError.Invalid("poll");
        var messageId = edit ? i.Message!.Value : r.Next();
        // Message.ts processMessageOptionAttachments: data.attachments references keep or remove the
        // existing rows (upload indices resolve to the new files, [] clears them, omitted keeps all).
        var oldFiles = new List<GuildRow>();
        if (edit)
        {
            await using var files = EfApplicationReads.Bound(r.Connection, r.Transaction);
            oldFiles = (await files.Attachments.AsNoTracking().Where(a => a.MessageId == messageId).Select(a => new { a.Id, a.Filename }).ToListAsync(r.Ct))
                .Select(a => EfGuildReads.Row(("id", (object?)a.Id), ("filename", (object?)a.Filename))).ToList();
        }
        var (uploaded, kept) = await InteractionAttachments(r, messageId, c.Channel, oldFiles, data, uploads);
        var flags = data.TryGetProperty("flags",out var f) ? GuildInput.Number(f,"flags",0,int.MaxValue) : edit ? source!.Int("flags") : 0;
        if ((flags & ~(4|64|4096|32768)) != 0 || edit && ((flags ^ source!.Int("flags")) & 64) != 0) throw GuildError.Invalid("flags");
        if (type==5) flags=(flags & 64)|128;
        bool ephemeral = (flags & 64)!=0;
        var tts = data.TryGetProperty("tts",out var speech) ? GuildInput.Bool(speech,"tts") : edit && source!["tts"] is true;
        if (tts && (c.BotBits & (1UL<<12))==0) throw GuildError.Denied();
        string content = data.TryGetProperty("content",out var text) ? GuildInput.String(text,"content",0,tts ? await r.Setting("limits_message_maxTTSCharacters",160) : await r.Setting("limits_message_maxCharacters",1048576)) : edit ? (string?)source!["content"] ?? "" : "";
        JsonElement ArrayData(string field, int max)
        {
            var value = data.TryGetProperty(field,out var v) ? v : edit && source![field] is JsonElement stored ? stored : EmptyElements;
            if (value.ValueKind!=JsonValueKind.Array || value.GetArrayLength()>max || value.EnumerateArray().Any(item=>item.ValueKind!=JsonValueKind.Object)) throw GuildError.Invalid(field);
            return value;
        }
        var embeds=ArrayData("embeds",await r.Setting("limits_message_maxEmbeds",20));
        var components=ArrayData("components",40);
        if (embeds.GetArrayLength()>0 && (c.BotBits & (1UL<<14))==0) throw GuildError.Denied();
        // A poll is created only on the initial message; upstream refuses one during an edit.
        string? pollJson = pollSpec is JsonElement pollInput ? BuildPoll(pollInput) : null;
        if (type!=5 && string.IsNullOrWhiteSpace(content) && embeds.GetArrayLength()==0 && components.GetArrayLength()==0 && uploaded.Count==0 && pollJson==null && (!edit || kept==0)) throw new GuildError(400,50006,"Cannot send an empty message");
        if (!edit && await r.Setting("limits_absoluteRate_sendMessage_enabled",true))
        {
            // Retained raw: the window is DATEADD(..., SYSUTCDATETIME()), the server clock, not DateTime.UtcNow.
            var count=await r.Db.Scalar("SELECT COUNT_BIG(*) FROM dbo.messages WHERE channel_id=@c AND [timestamp]>DATEADD(millisecond,-@window,SYSUTCDATETIME())",("c",c.Channel),("window",await r.Setting("limits_absoluteRate_sendMessage_window",60000)));
            if (Convert.ToInt64(count)>=await r.Setting("limits_absoluteRate_sendMessage_limit",200)) throw new GuildError(429,0,"Too many messages in this channel");
        }
        var user=await PublicUser(r,i.User);
        var interaction=new { id=Snow(i.Id), name=i.Name, type=i.Type, user };
        var metadata=new { id=Snow(i.Id), type=i.Type, user_id=Snow(i.User), user, name=i.Name, command_type=i.CommandType, authorizing_integration_owners=new Dictionary<string,string>{[i.Guild!=null?"0":"1"]=Snow(i.Guild??i.User)} };
        (string,object?)[] args=[("m",messageId),("bot",c.Bot),("app",c.App),("c",c.Channel),("g",c.Guild),("text",content),("tts",tts),("flags",flags),("components",components.GetRawText()),("embeds",embeds.GetRawText()),("poll",pollJson),
            ("meta",JsonSerializer.Serialize(metadata)),("interaction",JsonSerializer.Serialize(interaction)),("nonce",i.Nonce),("ephemeral",ephemeral)];
        if (edit)
            // Retained raw: edited_timestamp=SYSUTCDATETIME() must be the server clock.
            await r.Db.Write("UPDATE dbo.messages SET content=@text,embeds=@embeds,components=@components,flags=@flags,tts=@tts,edited_timestamp=SYSUTCDATETIME() WHERE id=@m AND channel_id=@c",args);
        else
            await r.Db.Write("""
                INSERT INTO dbo.messages (id,channel_id,guild_id,application_id,author_id,type,content,tts,flags,embeds,components,reactions,nonce,mention_everyone,interaction,interaction_metadata,poll)
                VALUES (@m,@c,@g,@app,@bot,20,@text,@tts,@flags,@embeds,@components,N'[]',@nonce,0,@interaction,@meta,@poll);
                IF @ephemeral=0 UPDATE dbo.channels SET last_message_id=IIF(last_message_id>@m,last_message_id,@m),
                    message_count=CASE WHEN type IN (10,11,12) THEN COALESCE(message_count,0)+1 ELSE message_count END WHERE id=@c;
                """,args);
        // Persist uploaded files, then rewrite component media that referenced them by name.
        var mediaUrls = new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var file in uploaded)
        {
            await using var stored = EfApplicationReads.Bound(r.Connection, r.Transaction);
            stored.Attachments.Add(new Attachment { Id=file.Id, MessageId=messageId, ChannelId=c.Channel, Filename=file.Name, Size=file.Bytes.Length,
                ContentType=file.Info.Mime, Width=file.Info.Width, Height=file.Info.Height, Description=file.Description });
            await stored.SaveChangesAsync(r.Ct);
            r.Files.Add(($"attachments/{c.Channel}/{file.Id}/{file.Name}", file.Info.StripMetadata(file.Bytes)));
            mediaUrls[file.Name] = $"{r.Settings.Cdn}/attachments/{c.Channel}/{file.Id}/{Uri.EscapeDataString(file.Name)}";
        }
        if (mediaUrls.Count > 0) await FillComponentMedia(r, messageId, mediaUrls);
        if (c.Guild is long guild && (!edit || data.TryGetProperty("content",out _) || data.TryGetProperty("allowed_mentions",out _)))
        {
            await MessageMentions(r,messageId,guild,content,data);
            if (ephemeral || (c.BotBits & (1UL<<17))==0)
            {
                await using var silenced = EfApplicationReads.Bound(r.Connection, r.Transaction);
                await silenced.Messages.Where(m => m.Id == messageId).ExecuteUpdateAsync(s => s.SetProperty(m => m.MentionEveryone, false), r.Ct);
            }
        }
        GuildRow row;
        {
            await using var saved = EfApplicationReads.Bound(r.Connection, r.Transaction);
            row = EfApplicationReads.MessageRow(await saved.Messages.AsNoTracking().SingleAsync(m => m.Id == messageId, r.Ct));
        }
        var msg=await ProjectMessage(r,row,row["webhook_id"]!=null ? await ReadHook(r,row.Id("webhook_id")) : null);
        if (!edit) { msg["interaction"]=interaction; msg["interaction_metadata"]=metadata; }
        List<long> dmAudience = [];
        if (!ephemeral && c.Guild == null)
        {
            await using var recipients = EfApplicationReads.Bound(r.Connection, r.Transaction);
            dmAudience = await recipients.Recipients.AsNoTracking().Where(rc => rc.ChannelId == c.Channel && !rc.Closed).Select(rc => rc.UserId).ToListAsync(r.Ct);
        }
        IEnumerable<long> audience = ephemeral ? new[]{c.Actor} : c.Guild is long gid ? await r.Guild.Audience(gid,c.Channel) : dmAudience;
        r.Guild.Emit(audience,edit ? "MESSAGE_UPDATE" : "MESSAGE_CREATE",msg);
        return (messageId, ephemeral, msg);
    }

    private sealed record CallbackFile(long Id, string Name, byte[] Bytes, MediaContent Info, string? Description);

    // Upload block of Interaction.ts processInteractionCallback: multipart files[n] (or file) become
    // attachments on the response message. data.attachments supplies filename/description by index.
    private static async Task<List<CallbackFile>> UploadedAttachments(Request r, long channel, IFormFileCollection? uploads, JsonElement? spec)
    {
        var result = new List<CallbackFile>();
        if (uploads is not { Count: > 0 }) return result;
        var byIndex = new Dictionary<int, IFormFile>();
        foreach (var upload in uploads)
        {
            var match = Regex.Match(upload.Name, @"^files\[(\d{1,2})\]$", RegexOptions.CultureInvariant);
            int index = upload.Name == "file" ? 0 : match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : -1;
            if (index < 0 || !byIndex.TryAdd(index, upload)) throw GuildError.Invalid("file field");
        }
        int max = Math.Min(Math.Clamp(await r.Setting("cdn_maxAttachmentSize", 25 * 1024 * 1024), 1, 100 * 1024 * 1024), await r.Setting("limits_message_maxAttachmentSize", 1073741824));
        foreach (var (index, upload) in byIndex.OrderBy(pair => pair.Key))
        {
            string? name = null, description = null;
            if (spec is JsonElement list)
                foreach (var entry in list.EnumerateArray())
                {
                    GuildInput.Only(entry, "id", "filename", "description");
                    if (!entry.TryGetProperty("id", out var key) || key.ToString() != index.ToString(CultureInfo.InvariantCulture)) continue;
                    if (entry.TryGetProperty("filename", out var filename) && filename.ValueKind == JsonValueKind.String) name = filename.GetString();
                    if (entry.TryGetProperty("description", out var desc) && desc.ValueKind == JsonValueKind.String) description = GuildInput.String(desc, "description", 0, 1024);
                }
            string cleaned = MediaStore.CleanName(name ?? upload.FileName);
            if (!MediaStore.Safe(cleaned) || upload.Length > max) throw GuildError.Invalid("Invalid attachment name or size");
            await using var stream = upload.OpenReadStream();
            var bytes = await MediaStore.ReadBounded(stream, max, r.Ct);
            result.Add(new CallbackFile(r.Next(), cleaned, bytes, MediaContent.Detect(bytes), description));
        }
        return result;
    }

    // Poll projection, the same wire shape ChatEndpoints.CreatePoll stores in dbo.messages.poll. The
    // existing poll-expiry sweep finalizes it at `expiry`, so storing the expiry is the scheduling step.
    private static string BuildPoll(JsonElement spec)
    {
        GuildInput.Only(spec, "question", "answers", "duration", "allow_multiselect", "layout_type");
        if (!spec.TryGetProperty("question", out var question) || question.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("poll.question");
        GuildInput.Only(question, "text", "emoji");
        var text = RequiredText(question, "text", 1, 300);
        if (question.TryGetProperty("emoji", out var questionEmoji) && questionEmoji.ValueKind != JsonValueKind.Null) throw GuildError.Invalid("poll.question.emoji");
        int duration = spec.TryGetProperty("duration", out var durationValue) ? GuildInput.Number(durationValue, "poll.duration", 1, 768) : 24;
        if (spec.TryGetProperty("layout_type", out var layout)) GuildInput.Number(layout, "poll.layout_type", 1, 1);
        bool multi = spec.TryGetProperty("allow_multiselect", out var multiValue) && GuildInput.Bool(multiValue, "poll.allow_multiselect");
        if (!spec.TryGetProperty("answers", out var answers) || answers.ValueKind != JsonValueKind.Array || answers.GetArrayLength() is < 1 or > 10) throw GuildError.Invalid("poll.answers");
        var projected = new List<object>();
        int answerId = 1;
        foreach (var answer in answers.EnumerateArray())
        {
            if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("poll_media", out var media) || media.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("poll.answers");
            GuildInput.Only(media, "text", "emoji");
            var mediaText = RequiredText(media, "text", 1, 55);
            var projectedMedia = new Dictionary<string, object?> { ["text"] = mediaText };
            if (media.TryGetProperty("emoji", out var emoji) && emoji.ValueKind != JsonValueKind.Null)
            {
                if (emoji.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("poll.answers.emoji");
                GuildInput.Only(emoji, "id", "name");
                projectedMedia["emoji"] = new Dictionary<string, object?> {
                    ["id"] = emoji.TryGetProperty("id", out var emojiId) && emojiId.ValueKind != JsonValueKind.Null ? Snow(GuildInput.Id(emojiId, "emoji.id")) : null,
                    ["name"] = emoji.TryGetProperty("name", out var emojiName) && emojiName.ValueKind == JsonValueKind.String ? emojiName.GetString() : null,
                };
            }
            projected.Add(new Dictionary<string, object?> { ["answer_id"] = answerId++, ["poll_media"] = projectedMedia });
        }
        return JsonSerializer.Serialize(new Dictionary<string, object?> {
            ["question"] = new Dictionary<string, object?> { ["text"] = text },
            ["answers"] = projected,
            ["expiry"] = DateTime.UtcNow.AddHours(duration).ToString("O", CultureInfo.InvariantCulture),
            ["allow_multiselect"] = multi, ["layout_type"] = 1,
            ["results"] = new Dictionary<string, object?> { ["answer_counts"] = Array.Empty<object>(), ["is_finalized"] = false },
        });
    }

    // Interaction.ts resolveComponentMedia: an attachment:// reference in a component's media/file
    // url is replaced with the uploaded attachment's CDN url after the files are stored.
    private static async Task FillComponentMedia(Request r, long messageId, Dictionary<string, string> urls)
    {
        var row = (await r.Db.Rows("SELECT components FROM dbo.messages WHERE id=@id", ("id", messageId))).SingleOrDefault();
        if (row?["components"] is not string raw || raw.Length == 0) return;
        var root = JsonNode.Parse(raw);
        bool changed = false;
        void Visit(JsonNode? node)
        {
            if (node is JsonArray array) { foreach (var item in array) Visit(item); return; }
            if (node is not JsonObject obj) return;
            foreach (var key in new[] { "media", "file" })
                if (obj[key] is JsonObject media && media["url"] is JsonValue value && value.TryGetValue<string>(out var url) &&
                    url.StartsWith("attachment://", StringComparison.Ordinal) && urls.TryGetValue(url["attachment://".Length..], out var resolved))
                {
                    media["url"] = resolved;
                    changed = true;
                }
            foreach (var pair in obj.ToList()) Visit(pair.Value);
        }
        Visit(root);
        if (changed) await r.Db.Write("UPDATE dbo.messages SET components=@components WHERE id=@id", ("components", root!.ToJsonString()), ("id", messageId));
    }

    // InteractionCallbackType.APPLICATION_COMMAND_AUTOCOMPLETE_RESULT (interactions/#interaction_id/#interaction_token/callback.ts
    // -> Interaction.ts processInteractionCallback case 8).
    private static async Task<List<object>> AutocompleteResult(Request r, Invocation i, JsonElement body)
    {
        var data = body.TryGetProperty("data",out var d) && d.ValueKind==JsonValueKind.Object ? d : throw GuildError.Invalid("data");
        GuildInput.Only(data,"choices");
        if (!data.TryGetProperty("choices",out var choices) || choices.ValueKind!=JsonValueKind.Array || choices.GetArrayLength()>25) throw GuildError.Invalid("choices");
        var output = new List<object>();
        foreach (var choice in choices.EnumerateArray())
        {
            GuildInput.Only(choice,"name","name_localizations","value");
            var name = RequiredText(choice,"name",1,100);
            if (!choice.TryGetProperty("value",out var value)) throw GuildError.Invalid("choices.value");
            // The choice value must fit the option that is being completed.
            switch (i.FocusedType)
            {
                case 3: case 11: GuildInput.String(value,"choices.value",0,100); break;
                case 4: if (value.ValueKind!=JsonValueKind.Number || !value.TryGetInt64(out _)) throw GuildError.Invalid("choices.value"); break;
                case 10: if (value.ValueKind!=JsonValueKind.Number || !value.TryGetDouble(out _)) throw GuildError.Invalid("choices.value"); break;
                default: if (value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) throw GuildError.Invalid("choices.value"); break;
            }
            object? localizations = null;
            if (choice.TryGetProperty("name_localizations",out var loc) && loc.ValueKind != JsonValueKind.Null)
            {
                if (loc.ValueKind != JsonValueKind.Object || loc.EnumerateObject().Any(p => p.Name.Length>32 || p.Value.ValueKind!=JsonValueKind.String || p.Value.GetString()!.Length>100))
                    throw GuildError.Invalid("choices.name_localizations");
                localizations = loc;
            }
            output.Add(new { name, name_localizations = localizations, value });
        }
        // Queued on the request so it is published only after the transaction commits.
        r.Guild.Emit([i.User], "APPLICATION_COMMAND_AUTOCOMPLETE_RESPONSE", new { nonce = i.Nonce, choices = output });
        return output;
    }

    // InteractionCallbackType.MODAL (Interaction.ts processInteractionCallback case 9).
    private static async Task ModalResponse(Request r, Invocation i, JsonElement body, InteractionRegistry registry)
    {
        var data = body.TryGetProperty("data",out var d) && d.ValueKind==JsonValueKind.Object ? d : throw GuildError.Invalid("data");
        GuildInput.Only(data,"custom_id","title","components");
        var customId = RequiredText(data,"custom_id",1,100);
        var title = RequiredText(data,"title",1,45);
        if (!data.TryGetProperty("components",out var components)) throw GuildError.Invalid("components");
        var errors = ModalTreeErrors(components);
        if (errors.Count>0) throw new GuildError(400,50035,"Invalid form body: "+string.Join(", ", errors));
        var assigned = AssignComponentIds(components);
        registry.Modal(i.Id, assigned.GetRawText());
        var app = await FindApp(r,i.App);
        var application = new Dictionary<string,object?> { ["id"]=Snow(i.App), ["name"]=app["name"], ["icon"]=app["icon"],
            ["description"]=app["description"]??"", ["flags"]=app.Int("flags"), ["bot"]=await PublicUser(r,app["bot_user_id"]) };
        // Queued on the request so it is published only after the transaction commits.
        r.Guild.Emit([i.User], "INTERACTION_MODAL_CREATE", new { id=Snow(i.Id), nonce=i.Nonce, channel_id=Snow(i.Channel),
            custom_id=customId, title, components=assigned, application });
    }

    private static List<string> ModalTreeErrors(JsonElement components)
    {
        var errors = new List<string>();
        if (components.ValueKind != JsonValueKind.Array || components.GetArrayLength() > 5) { errors.Add("data.components"); return errors; }
        int count = 0, index = 0;
        var customIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in components.EnumerateArray())
        {
            string path = $"data.components[{index++}]";
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("type", out var rowType) || rowType.GetInt32() != 1) { errors.Add(path); continue; }
            if (!row.TryGetProperty("components", out var children) || children.ValueKind != JsonValueKind.Array || children.GetArrayLength() is 0 or > 5) { errors.Add(path + ".components"); continue; }
            int childIndex = 0;
            foreach (var child in children.EnumerateArray())
            {
                string childPath = $"{path}.components[{childIndex++}]";
                if (++count > 25) { errors.Add("data.components"); break; }
                if (child.ValueKind != JsonValueKind.Object || !child.TryGetProperty("type", out var childType)) { errors.Add(childPath); continue; }
                int kind = childType.GetInt32();
                if (kind is not (3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or 11 or 18 or 19 or 21 or 22)) { errors.Add(childPath + ".type"); continue; }
                if (!child.TryGetProperty("custom_id", out var cid) || cid.ValueKind != JsonValueKind.String || cid.GetString() is not { Length: > 0 and <= 100 } custom || !customIds.Add(custom)) { errors.Add(childPath + ".custom_id"); continue; }
                if (kind == 4 && (!child.TryGetProperty("label", out var label) || label.ValueKind != JsonValueKind.String || label.GetString() is not { Length: > 0 and <= 45 })) errors.Add(childPath + ".label");
            }
        }
        return errors;
    }

    // Message.ts assignComponentIds: give every component node a unique numeric id.
    private static JsonElement AssignComponentIds(JsonElement components)
    {
        var root = JsonNode.Parse(components.GetRawText())!;
        var used = new HashSet<int>();
        void Walk(JsonNode? node, Action<JsonObject> visit)
        {
            if (node is JsonArray array) { foreach (var item in array) Walk(item, visit); return; }
            if (node is not JsonObject obj) return;
            visit(obj);
            foreach (var key in new[]{"components","accessory","component"}) if (obj.TryGetPropertyValue(key, out var child)) Walk(child, visit);
            if (obj.TryGetPropertyValue("groups", out var groups)) Walk(groups, visit);
        }
        Walk(root, obj => { if (obj.TryGetPropertyValue("id", out var id) && id is JsonValue v && v.TryGetValue<int>(out var existing) && existing != 0) used.Add(existing); });
        int next = 0;
        Walk(root, obj => {
            if (obj.TryGetPropertyValue("id", out var id) && id is JsonValue v && v.TryGetValue<int>(out var existing) && existing != 0) return;
            do next++; while (used.Contains(next));
            obj["id"] = next;
        });
        return JsonSerializer.SerializeToElement(root);
    }

    // InteractionCallbackType.LAUNCH_ACTIVITY (Interaction.ts case 12 -> activities/index.ts launchActivity).
    private static async Task LaunchActivityResponse(Request r, Invocation i)
    {
        // The embedded-activity launcher is a sibling member of this partial class and reads the
        // application from the route and the session from the body. This callback already consumed
        // the body, so hand it an empty one; the user's voice state still supplies the session.
        r.Http.Request.RouteValues["appId"] = Snow(i.App);
        // The launcher reads session_id from the body, which the callback already consumed. Hand it
        // back a body carrying the session the interaction was created with so voiceless launches can
        // adopt it (the voice state still supplies a session for voice channels).
        var replay = i.SessionId is string session ? JsonSerializer.SerializeToUtf8Bytes(new { session_id = session }) : JsonSerializer.SerializeToUtf8Bytes(new { });
        r.Http.Request.Body = new MemoryStream(replay);
        r.Http.Request.ContentLength = replay.Length;
        await LaunchActivity(r, i.Channel);
    }
    // IFRAME_MODAL application flag (pages/resources/application.mdx: 1 << 26).
    private const int IframeModalFlag = 1 << 26;

    // InteractionCallbackType.IFRAME_MODAL (pages/interactions/receiving-and-responding.mdx):
    // the Interaction Callback IFrame Modal Data Structure plus the gateway's
    // Interaction IFrame Modal Create event. Allowed by APPLICATION_COMMAND and
    // MESSAGE_COMPONENT only; the interaction is already claimed and access-checked here.
    private static async Task<IResult> IframeModalResponse(Request r, Invocation i, JsonElement body)
    {
        var data = body.TryGetProperty("data", out var payload) && payload.ValueKind == JsonValueKind.Object ? payload : throw GuildError.Invalid("data");
        GuildInput.Only(data, "iframe_path", "title", "modal_size", "custom_id");
        string iframePath = RequiredText(data, "iframe_path", 1, 2048);
        string title = RequiredText(data, "title", 1, 45);
        int modalSize = data.TryGetProperty("modal_size", out var size) ? GuildInput.Number(size, "modal_size", 1, 3) : throw GuildError.Invalid("modal_size");
        string customId = RequiredText(data, "custom_id", 1, 100);

        var app = await FindApp(r, i.App);
        // "Only available if the application has the IFRAME_MODAL flag."
        if ((app.Int("flags") & IframeModalFlag) == 0) throw GuildError.Denied();

        var application = new Dictionary<string, object?>
        {
            ["id"] = Snow(i.App), ["name"] = app["name"], ["icon"] = app["icon"],
            ["description"] = app["description"] ?? "", ["flags"] = app.Int("flags"),
            ["bot"] = await PublicUser(r, app["bot_user_id"]),
        };
        // Gateway Interaction IFrame Modal Create structure.
        r.Guild.Emit([i.User], "INTERACTION_IFRAME_MODAL_CREATE", new
        {
            id = Snow(i.Id), channel_id = Snow(i.Channel), custom_id = customId, application,
            title, iframe_path = iframePath, modal_size = modalSize, nonce = i.Nonce,
        });

        if (r.Http.Request.Query["with_response"].ToString() == "true")
            return Results.Json(new
            {
                interaction = new
                {
                    id = Snow(i.Id), type = i.Type, channel_id = Snow(i.Channel),
                    guild_id = i.Guild is long guild ? Snow(guild) : null,
                },
                resource = new { type = 11 },
            });
        return Results.NoContent();
    }

}
