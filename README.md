# spacebar-cs

A native **C# / .NET 11** reimplementation of the Spacebar/Discord server, targeting SQL Server /
T-SQL, with behavior parity against **discord-oss**.

| Upstream | Pin | Used for |
| --- | --- | --- |
| [spacebarchat/server](https://github.com/spacebarchat/server) | `fb69198a` | route surface / OpenAPI |
| [wypiek/discord-oss](https://github.com/wypiek/discord-oss) | `e9d908f3d373fe4b18621e6862300739814c600c` | behavior + API parity oracle |
| [spacebarchat/pion-webrtc](https://github.com/spacebarchat/pion-webrtc) | `f5ec90bd9a16e324fb910605e0864f639d9f82ad` | voice SFU signaling |
| [meowcorded/meowcord](https://github.com/meowcorded/meowcord) | `main` (audited) | feature harvest; federation excluded |
| [rigelchat/server](https://github.com/rigelchat/server) | `cca436a78bc856b183886076fdf67abcac5ecc52` | route audit; Discord-plausible gaps ported, instance extras excluded |
| [createusernam/storytable-server-patches](https://github.com/createusernam/storytable-server-patches) | `ddc1014` | deployment patch audit; Medooze-only patches excluded |

## Parity status

| Check | Result |
| --- | --- |
| discord-oss method+path pairs | **849 / 849** |
| Spacebar mounted routes | **359 / 359** |
| Contract scripts | **59 / 59** green |
| Duplicate route registrations | **0** |
| Unverified register | **0 open** — 119 closed, 15 documented differences, 12 external/deployment |

Every closed fix is listed in [`docs/parity/discord-oss-fixes.md`](docs/parity/discord-oss-fixes.md),
with per-area evidence under [`docs/parity/findings/`](docs/parity/findings/). The consolidated status is
[`unverified-register.md`](docs/parity/unverified-register.md); the harvesting policy is
[`COOKBOOK.md`](docs/parity/COOKBOOK.md) and [`harvest-registry.md`](docs/parity/harvest-registry.md).

### Implemented from discord-oss

- **Gateway**: bot intents + `4014`, `GUILD_CREATE` filtering, `zlib-stream`/`zstd-stream`/ETF,
  presence throttling, lazy member lists (op 14/15/37), thread member lists,
  `private_channel_settings`, full READY payload, cross-host device locks.
- **Chat / DMs**: message-request consent, quarantine/contact-spam gates, group-DM system
  messages, DM/mention raids, interaction follow-up attachments/polls, full component validation,
  forum/media threads, saved/scheduled messages.
- **E2EE**: HPKE envelopes and tags, backup/escrow/recovery, per-channel encryption, E2EE rate
  buckets, gateway delivery.
- **Voice**: DAVE MLS signaling (commits, welcomes, epochs, external sender), real two-party
  DTLS audio, optional SFU adapter, call regions.
- **Guilds / admin**: badge and alumni sync, audit log, incident actions, new-member actions,
  role subscriptions, analytics, announcement attachments, timeseries, rights matrix.
- **Auth**: WebAuthn-only password reset, software-authenticator tests, MFA catch-all, pomelo
  model, instance invites, appeals.
- **Media**: CDN variants, AVIF, attachments, Klipy + Tenor GIF providers, branding assets.
- **Operations**: per-route rate buckets, job leases, metrics, native event broker.

## Component status

| Component | State |
| --- | --- |
| Database (SQL Server) | SQL Server / T-SQL, migrations `0001`–`0072`, hand-written EF/SQL layer |
| Accounts | Complete (login, register, sessions, WebAuthn, TOTP/backup/SMS, relationships, E2EE) |
| Guilds | Complete (58 routes, 203-check depth contract) |
| Chat | Complete (messages, polls, crosspost, previews, DM safety) |
| Community | Complete (threads, search, automod) |
| Gateway | Complete (intents, compression/ETF, lazy member lists, replication) |
| Media | Complete (CDN/filesystem + S3 contract, two-party Opus/DTLS, video via SFU) |
| Applications | Complete (130 admission checks, 48 interaction checks) |
| Validation | Complete (2,911 Ajv schema comparisons) |
| Operations | Complete (rate limits, metrics, job leases) |
| Replication | Complete (in-process, Unix socket, native C# broker; RabbitMQ removed) |
| Native SFU (SIPSorcery) | Complete (IPC-compatible with the Pion adapter; 3-peer audio/video, simulcast/RID, RTX, PLI, moderation, reconnect; port range) |
| Pion SFU | Signaling adapter complete and wired; Tier 1 (IPC/signaling, join, offer/answer, publish, subscribe, moderate, Go Live rooms, reconnect) verified against the real Go SFU. End-to-end media remains unverified. |

A native **SIPSorcery-based SFU** (`Spacebar.Sfu`) is implemented and speaks the same IPC as
the Pion adapter: 3-peer audio/video, PLI, moderation and reconnect pass the aiortc harness.
See [`Spacebar.Sfu/README.md`](Spacebar.Sfu/README.md) and
[`docs/parity/native-sfu-design.md`](docs/parity/native-sfu-design.md); the C# SFU evaluation is
in [`docs/parity/sfu-options.md`](docs/parity/sfu-options.md).

`Complete` means the route and behavior surface is implemented and contract-covered. External,
deployment and hardware caveats (live provider credentials, libdave/MLS interop, Go SFU media,
real Discord client interop) are tracked in
[`docs/parity/unverified-register.md`](docs/parity/unverified-register.md).

## Build

Requires .NET 11.0 SDK and SQL Server (dev/prod) or LocalDB (tests).

```powershell
dotnet build Spacebar.sln
```

## Run

```powershell
# single host: in-process event bus, no broker needed
dotnet run --project Spacebar.API

# multi-host fan-out: one broker + N API hosts
dotnet run --project Spacebar.Broker
# API:
#   EventTransmission__Mode=native
#   EventTransmission__BrokerUrl=ws://127.0.0.1:8787/events
#   EventTransmission__Token=<shared secret>
```

The broker is a non-durable in-memory fan-out point. Single-host deployments should
keep the in-process mode; expose the broker beyond loopback only with a token and TLS.

## Verification

```powershell
dotnet build Spacebar.sln
python Test/Spacebar.Server/route_coverage.py --dll Spacebar.API/bin/Debug/net11.0/Spacebar.Server.dll --strict --mounted
python Test/Spacebar.Server/route_coverage.py --dll Spacebar.API/bin/Debug/net11.0/Spacebar.Server.dll --strict --discord-oss
python Test/Spacebar.Server/contracts/<name>_contract.py --dll Spacebar.API/bin/Debug/net11.0/Spacebar.Server.dll
```

Contracts create disposable `SpacebarCheck*` LocalDB instances; they never touch a real database.

## License

AGPL-3.0-or-later (same as upstream Spacebar).