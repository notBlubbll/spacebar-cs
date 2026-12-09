# Spacebar.Broker

In-repo event fan-out for Spacebar gateway hosts. It replaces the external RabbitMQ
service: a small ASP.NET Core app (BCL only, no NuGet packages) that relays committed
gateway events between API processes over binary WebSocket frames.

It is deliberately **non-durable**, matching how the gateway used RabbitMQ: there is no
persistence, no replay and no exactly-once delivery. The SQL database stays the source of
truth; a broker gap makes clients resync.

## Run

From the repository root:

```powershell
dotnet run --project Spacebar.Broker
# binds http://127.0.0.1:8787 by default
dotnet run --project Spacebar.Broker -- --urls http://127.0.0.1:9000
```

Then point every API host at it:

```powershell
$env:EventTransmission__Mode = "native"
$env:EventTransmission__BrokerUrl = "ws://127.0.0.1:8787/events"
# optional, recommended whenever the broker is reachable beyond loopback:
$env:EventTransmission__Token = "<shared secret>"
$env:SPACEBAR_BROKER_TOKEN = "<same shared secret>"   # for the broker process
dotnet run --project Spacebar.API
```

`native` is the default mode whenever `EventTransmission:BrokerUrl` is set. Use
`native-legacy` for the old `5ca66ac3` per-id exchange semantics (subscribe to the
connected user/guild/channel ids, publish on the envelope id with a 5 s TTL).

## Configuration and security

| Setting | Meaning |
| --- | --- |
| `--urls` / `ASPNETCORE_URLS` | Listen address. Default `http://127.0.0.1:8787`. |
| `Spacebar:Broker:Token` or `SPACEBAR_BROKER_TOKEN` | Optional shared bearer token. |
| `EventTransmission:Mode` | `native`, `native-legacy`, `unix` or `inprocess`. |
| `EventTransmission:BrokerUrl` | Broker WebSocket endpoint, e.g. `ws://127.0.0.1:8787/events`. |
| `EventTransmission:Token` | Bearer token the API host sends. |

- With a token configured, `/events` requires `Authorization: Bearer <token>`; the token is
  compared in constant time and is never logged.
- Without a token, only loopback peers are accepted.
- `/healthz` is public and returns no secrets. `/stats` has the same body but is limited to
  loopback or a valid token.
- The broker carries private committed events (including device-scoped tickets). Treat it as
  a trusted service boundary and never expose it to untrusted readers or publishers.

## HTTP surface

| Endpoint | Body |
| --- | --- |
| `GET /healthz` | `{"status":"ok","clients":N,"topics":N,"published":N,"dropped":N}` |
| `GET /stats` | Same body; loopback or bearer token. |
| `WS /events` | Publish/subscribe transport. |

## WebSocket protocol

Binary frames only, all integers big-endian.

| Opcode | Name | Body |
| --- | --- | --- |
| `0x01` | SUBSCRIBE | `u16 count`, repeated `[u16 len, UTF8 topic]`; `-` or `*` means all. Replaces the client's topic set. |
| `0x02` | SUBSCRIBED | Same shape; the effective topics (`-` when subscribed to all). |
| `0x03` | PUBLISH | `u16 topic len, topic, u32 ttlMs (0 = none), u32 payload len, payload`. |
| `0x04` | EVENT | `u16 topic len, topic, u32 payload len, payload`. |
| `0x05` | PING | Empty. The broker replies PONG. |
| `0x06` | PONG | Empty. |
| `0x07` | ERROR | `u16 len, UTF8 message`. |

Frames over 10 MiB are rejected. Each client has an outbound queue of 8192 frames with
drop-oldest behaviour; a slow consumer increments `dropped` and gets one ERROR notice.
A topic of `-`/`*` on SUBSCRIBE receives every published topic; otherwise a client receives
exactly the topics it subscribed to. A non-zero TTL only prunes a frame that is still waiting
in a client's queue when it expires (no persistence).

## Why it replaces RabbitMQ

The gateway only used RabbitMQ as a non-durable fanout bus between API processes. A single
WebSocket topic relay provides the same semantics with no external service, no Erlang
runtime, and no broker installation. The `native` mode is a fanout exchange (`-`); the
`native-legacy` mode is the per-id exchange with a 5 s message TTL.

## Single-host vs multi-host

- **Single host:** do not run the broker at all. Leave `EventTransmission:Mode` unset (or
  `inprocess`); delivery is in-process and needs no transport.
- **Multiple hosts on one machine:** run one broker on loopback and point every host at it.
  No token is required because only loopback is accepted.
- **Multiple machines:** run the broker on a trusted network address, set the same
  `Spacebar:Broker:Token`/`SPACEBAR_BROKER_TOKEN` on the broker and `EventTransmission:Token`
  on every API host, and use a `ws://` (or TLS-terminated `wss://`) URL. All replicas must
  still share the SQL database and JWT signing identity, with distinct
  `Spacebar:SnowflakeNode` values.

Broker outages are not fatal to a running cluster: each host reconnects with bounded
backoff, triggers a client resync, and resumes delivery. Events published during the outage
are lost, exactly as with the non-durable RabbitMQ setup.
