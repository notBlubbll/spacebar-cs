# spacebar-cs

Native C# port of [Spacebar](https://github.com/spacebarchat/server) (`fb69198a`), targeting SQL Server / T-SQL.

## Status

Work in progress. This is a snapshot of the port work — not production-ready.

| Component | State |
|-----------|-------|
| Database (SQL Server) | 54 tables, 569 columns, 86 upstream migrations replayed |
| Accounts | Complete (login, register, sessions, WebAuthn, TOTP, relationships) |
| Guilds | Complete (58 routes) |
| Chat | Complete (39 routes, polls, crosspost, link previews) |
| Community | Complete (threads, search, automod) |
| Gateway | Complete (concurrent IDENTIFY fix landed) |
| Media | Complete (CDN, S3, two-party Opus) |
| Applications | Complete (101 HTTP assertions) |
| Validation | Complete (2,911 Ajv schema comparisons) |
| Operations | Complete (rate limits, metrics) |
| Pion SFU | Signaling adapter complete and wired; Tier 1 (IPC/signaling, join, offer/answer, publish, subscribe, moderate, Go Live rooms, reconnect) verified against the real Go SFU. End-to-end media remains unverified. |

`Complete` means the route and behavior surface is implemented and contract-covered. External,
deployment and hardware caveats (live provider credentials, libdave/MLS interop, Go SFU media,
real Discord client interop) are tracked in
[`docs/parity/unverified-register.md`](docs/parity/unverified-register.md).

## Build

Requires .NET 11.0 SDK and SQL Server (dev/prod) or LocalDB (tests).

```powershell
dotnet build Spacebar.API/Spacebar.API.csproj
```

## License

AGPL-3.0-or-later (same as upstream Spacebar).
