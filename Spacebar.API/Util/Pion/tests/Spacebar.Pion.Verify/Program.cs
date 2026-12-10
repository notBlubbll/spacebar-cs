// SPDX-License-Identifier: AGPL-3.0-or-later
// NDJSON stdin/stdout harness over the real Pion adapter (PionIpcClient +
// PionSignalingAdapter), for local, disposable, operator-launched verification only. This
// program is never shipped with or started by the Spacebar.Server host; see ../Verify.ps1 and
// ../README.md for what each verification tier actually proves.
//
// Commands (one JSON object per stdin line), echoing an optional "id":
//   {"cmd":"join","room":"r1","user":"u1","type":"guild-voice"} -> {"clientId":"..."}
//   {"cmd":"offer","clientId":"...","sdp":"<real SDP>","codecs":[{"name":"opus","payloadType":111}]}
//       -> {"sdp":"<compact ICE/SDP answer>","selectedVideoCodec":"H264"}
//   {"cmd":"publish","clientId":"...","trackType":"audio","audioSsrc":123} -> {"ok":true}
//   {"cmd":"subscribe","clientId":"...","publisherUserId":"u2","trackType":"audio"} -> {"ssrc":123}
//   {"cmd":"unsubscribe", same shape as subscribe} -> {"ok":true}
//   {"cmd":"moderate","clientId":"...","blockAudio":true,"blockVideo":false,"deaf":false} -> {"ok":true}
//   {"cmd":"waitConnected","clientId":"...","timeoutMs":5000} -> {"connected":true}
//   {"cmd":"producing","clientId":"...","trackType":"audio"} -> {"producing":true}
//   {"cmd":"clients","room":"r1"} -> {"userIds":["u1","u2"]}
//   {"cmd":"state"} -> {"ipcState":"Connected"}
//   {"cmd":"leave","clientId":"..."} -> {"ok":true}
// Unsolicited output: {"event":"connected","clientId":"..."}
using System.Text.Json;
using System.Text.Json.Nodes;
using Spacebar.Server.Pion;

if (args.Length < 3) { await Console.Error.WriteLineAsync("usage: Spacebar.Pion.Verify <unix-socket-path> <publicIp> <port>"); return 2; }
var endpoint = new PionIpcEndpoint(PionIpcTransport.UnixSocket, args[0]);
PionLogger stderrLog = (level, message, ex) => Console.Error.WriteLine($"[{level}] {message}{(ex is null ? "" : " :: " + ex)}");
await using var ipc = new PionIpcClient(endpoint, stderrLog);
await using var adapter = new PionSignalingAdapter(ipc, args[1], int.Parse(args[2]), stderrLog, TimeSpan.FromSeconds(8));
var clients = new Dictionary<string, PionClient>();
string? lastClientId = null;
var stdout = Console.OpenStandardOutput();
var writeLock = new SemaphoreSlim(1, 1);

async Task EmitAsync(JsonObject body)
{
    await writeLock.WaitAsync();
    try { await stdout.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(body)); await stdout.WriteAsync("\n"u8.ToArray()); await stdout.FlushAsync(); }
    finally { writeLock.Release(); }
}

ipc.ClientConnected += uniqueId =>
{
    Console.Error.WriteLine($"[event] connected {uniqueId}");
    _ = EmitAsync(new JsonObject { ["event"] = "connected", ["clientId"] = uniqueId });
};

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
string? line;
while ((line = await Console.In.ReadLineAsync(cts.Token)) is not null)
{
    JsonObject? request;
    try { request = JsonNode.Parse(line)?.AsObject(); } catch (JsonException) { continue; }
    if (request is null) continue;
    var reply = new JsonObject();
    if (request.TryGetPropertyValue("id", out var id)) reply["id"] = id?.DeepClone();
    try
    {
        switch ((string?)request["cmd"])
        {
            case "join":
            {
                var type = (string?)request["type"] switch { "dm-voice" => PionRoomType.DmVoice, "stream" => PionRoomType.Stream, _ => PionRoomType.GuildVoice };
                var client = await adapter.JoinAsync((string)request["room"]!, (string)request["user"]!, type, cts.Token);
                clients[client.UniqueId] = client;
                lastClientId = client.UniqueId;
                reply["clientId"] = client.UniqueId;
                break;
            }
            case "offer":
            {
                var client = clients[(string?)request["clientId"] ?? lastClientId ?? throw new InvalidOperationException("join a client first")];
                var codecs = (request["codecs"]?.AsArray() ?? []).Select(c => new PionCodec((string)c!["name"]!, (int)c["payloadType"]!, (int?)c["rtxPayloadType"])).ToList();
                var (sdp, videoCodec) = await adapter.OnOfferAsync(client, (string)request["sdp"]!, codecs, cts.Token);
                reply["sdp"] = sdp; reply["selectedVideoCodec"] = videoCodec;
                break;
            }
            case "publish":
            {
                var client = clients[(string)request["clientId"]!];
                var type = (string)request["trackType"]! == "audio" ? PionTrackType.Audio : PionTrackType.Video;
                var ssrcs = new PionSsrcs((uint?)request["audioSsrc"], (uint?)request["videoSsrc"], (uint?)request["rtxSsrc"]);
                await adapter.PublishTrackAsync(client, type, ssrcs, cts.Token);
                reply["ok"] = true;
                break;
            }
            case "stop-publish":
            {
                var client = clients[(string)request["clientId"]!];
                await adapter.StopPublishingTrackAsync(client, (string)request["trackType"]! == "audio" ? PionTrackType.Audio : PionTrackType.Video, cts.Token);
                reply["ok"] = true;
                break;
            }
            case "subscribe":
            {
                var client = clients[(string)request["clientId"]!];
                var type = (string)request["trackType"]! == "audio" ? PionTrackType.Audio : PionTrackType.Video;
                reply["ssrc"] = await adapter.SubscribeToTrackAsync(client, (string)request["publisherUserId"]!, type, cts.Token);
                break;
            }
            case "unsubscribe":
            {
                var client = clients[(string)request["clientId"]!];
                var type = (string)request["trackType"]! == "audio" ? PionTrackType.Audio : PionTrackType.Video;
                await adapter.UnsubscribeFromTrackAsync(client, (string)request["publisherUserId"]!, type, cts.Token);
                reply["ok"] = true;
                break;
            }
            case "moderate":
            {
                var client = clients[(string)request["clientId"]!];
                var moderation = new PionModeration(
                    (bool?)request["blockAudio"] ?? false,
                    (bool?)request["blockVideo"] ?? false,
                    (bool?)request["deaf"] ?? false);
                await adapter.ModerateAsync(client, moderation, cts.Token);
                reply["ok"] = true;
                break;
            }
            case "waitConnected":
            {
                var client = clients[(string)request["clientId"]!];
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds((int?)request["timeoutMs"] ?? 5000));
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, timeout.Token);
                try { await client.WhenConnectedAsync().WaitAsync(linked.Token); reply["connected"] = true; }
                catch (OperationCanceledException) { reply["connected"] = false; }
                break;
            }
            case "producing":
            {
                var client = clients[(string)request["clientId"]!];
                var type = (string)request["trackType"]! == "audio" ? PionTrackType.Audio : PionTrackType.Video;
                reply["producing"] = adapter.IsProducing(client, type);
                break;
            }
            case "clients":
                reply["userIds"] = new JsonArray(adapter.ClientsInRoom((string)request["room"]!)
                    .Select(c => (JsonNode?)JsonValue.Create(c.UserId)).ToArray());
                break;
            case "ping":
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, timeout.Token);
                await ipc.WaitConnectedAsync(linked.Token);
                var pong = await ipc.RequestAsync(new() { Type = "ping", ClientId = "probe" }, TimeSpan.FromSeconds(5), linked.Token);
                reply["pong"] = pong.Type;
                break;
            }
            case "state":
                reply["ipcState"] = ipc.State.ToString();
                break;
            case "leave":
            {
                var client = clients[(string)request["clientId"]!];
                await adapter.OnClientCloseAsync(client, cts.Token);
                clients.Remove(client.UniqueId);
                reply["ok"] = true;
                break;
            }
            default:
                reply["error"] = "unknown command";
                break;
        }
    }
    catch (Exception e) { reply["error"] = e.GetType().Name + ": " + e.Message; }
    await EmitAsync(reply);
}
return 0;
