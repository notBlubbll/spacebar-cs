// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Spacebar.Server;

/// <summary>
/// Wire-identical to the Go <c>IpcMessage</c> / TS <c>IpcMessage</c> and to
/// <c>PionIpcEnvelope</c>: 4-byte big-endian length + UTF-8 JSON, camelCase fields.
/// </summary>
public sealed class SfuIpcEnvelope
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = ""; // request | response | ping | pong
    [JsonPropertyName("payload")] public SfuIpcPayload Payload { get; set; } = new();
    [JsonPropertyName("error")] public string? Error { get; set; }
}

/// <summary>
/// Superset of the Go <c>SignalMessage</c>. The Pion adapter additionally sends
/// <c>rtxSsrc</c>, <c>blockAudio</c>, <c>blockVideo</c>, <c>deaf</c>, <c>mode</c>, <c>key</c> and
/// the payload-type fields for its <c>moderate</c>/<c>native</c>/<c>keyframe</c> extensions.
/// <c>roomId</c>/<c>userId</c>/<c>roomType</c> are an optional backwards-compatible extension;
/// the current adapter does not send them, in which case the SFU uses one implicit room.
/// </summary>
public sealed class SfuIpcPayload
{
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("clientId")] public string ClientId { get; set; } = "";
    [JsonPropertyName("sdp")] public string? Sdp { get; set; }
    [JsonPropertyName("trackType")] public string? TrackType { get; set; }
    [JsonPropertyName("publisherId")] public string? PublisherId { get; set; }
    [JsonPropertyName("ssrc")] public uint? Ssrc { get; set; }
    [JsonPropertyName("rtxSsrc")] public uint? RtxSsrc { get; set; }
    [JsonPropertyName("blockAudio")] public bool? BlockAudio { get; set; }
    [JsonPropertyName("blockVideo")] public bool? BlockVideo { get; set; }
    [JsonPropertyName("deaf")] public bool? Deaf { get; set; }
    [JsonPropertyName("mode")] public string? Mode { get; set; }
    [JsonPropertyName("key")] public string? Key { get; set; }
    [JsonPropertyName("audioPayloadType")] public int? AudioPayloadType { get; set; }
    [JsonPropertyName("videoPayloadType")] public int? VideoPayloadType { get; set; }
    [JsonPropertyName("rtxPayloadType")] public int? RtxPayloadType { get; set; }
    [JsonPropertyName("rid")] public string? Rid { get; set; }
    [JsonPropertyName("quality")] public int? Quality { get; set; }

    // Optional offer-answer detail (null-suppressed): the video codec the SFU selected for
    // this peer, so the adapter or a harness does not have to re-parse the answer SDP.
    [JsonPropertyName("videoCodec"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? VideoCodec { get; set; }

    // Diagnostic/test-hook fields, not sent by the Pion adapter.
    [JsonPropertyName("count")] public int? Count { get; set; }
    [JsonPropertyName("nacks")] public long? Nacks { get; set; }
    [JsonPropertyName("resends")] public long? Resends { get; set; }
    [JsonPropertyName("resendMisses")] public long? ResendMisses { get; set; }
    [JsonPropertyName("keyframes")] public long? Keyframes { get; set; }
    [JsonPropertyName("publisherNacks")] public long? PublisherNacks { get; set; }
    [JsonPropertyName("forwarded")] public long? Forwarded { get; set; }
    [JsonPropertyName("dropped")] public long? Dropped { get; set; }

    // Optional DAVE/E2EE marker: the RTP payload is opaque end-to-end encrypted media.
    // Absent means false, which keeps the old clear-media behaviour. Accepted on join,
    // publish, subscribe and native; null-suppressed so outgoing frames stay unchanged
    // when the flag is not used.
    [JsonPropertyName("encrypted"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Encrypted { get; set; }

    // Optional room extension (not sent by the current Pion adapter).
    [JsonPropertyName("roomId")] public string? RoomId { get; set; }
    [JsonPropertyName("userId")] public string? UserId { get; set; }
    [JsonPropertyName("roomType")] public string? RoomType { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SfuIpcEnvelope))]
public sealed partial class SfuIpcJsonContext : JsonSerializerContext;

/// <summary>Result of one engine operation: either a response payload, an error, or silence.</summary>
public readonly record struct SfuIpcResult(SfuIpcPayload? Payload, string? Error, bool Silent)
{
    public static SfuIpcResult Ok(SfuIpcPayload payload) => new(payload, null, false);
    public static SfuIpcResult Fail(string error) => new(null, error, false);
    public static SfuIpcResult Silence() => new(null, null, true);
}
