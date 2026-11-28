# Native Spacebar server

`Spacebar.Server` is an ASP.NET Core host backed by Microsoft SQL Server. The HTTP API, gateway, CDN and enabled voice endpoint run in the native host. Node and PostgreSQL are not request-time dependencies. The compatibility reference is [Spacebar Server `fb69198a`](https://github.com/spacebarchat/server/tree/fb69198aa297df1a01f4a6a50ff2d10e62523b85); the earlier [C# server `d75224a3`](https://github.com/spacebarchat/server-cs/tree/d75224a33f49753563666121bb2b527acacb8c27) supplied selected implementation patterns. **The port is in progress.** The bundled upstream OpenAPI describes the target, not a guarantee that every route or optional deployment mode is complete.

## Run on this PC

From the Zircord repository root:

```powershell
.\Server\Spacebar.Server\Start-Dev.ps1
```

The dev profile uses SQL Server **`dev`**, database **`Spacebar`**, SQL login **`sa`**, and loads the password from a Windows-user-protected credential outside the repository. The default listener is `http://localhost:3001`. `GET /readyz` checks SQL connectivity; `GET /api/v9/ping` returns the instance name and persistent ID. If another program occupies that port, set `ASPNETCORE_URLS` and `Spacebar__PublicOrigin` to the desired local origin. `Start-Dev.ps1 -MigrateOnly` verifies/applies schema versions without starting a listener. It does not create a second login.

For another installation, create a dedicated database on SQL Server **2022 or later**, set `ConnectionStrings__Spacebar`, and run `dotnet run --project Server/Spacebar.Server`. `Spacebar__PublicOrigin`, `Spacebar__ApiUrl`, `Spacebar__CdnUrl`, and `Spacebar__GatewayUrl` control advertised URLs. Browser clients on different origins can be listed with `Spacebar__AllowedOrigins__0`, etc. Distinct concurrently running writers must have distinct `Spacebar__SnowflakeNode` values (0–1023). Keep the server's private signing key and CDN storage across restarts; see the media and account module notes. For a restart with the same SQL database, reuse the same signing key.

The dev launcher stores uploaded media under `%LOCALAPPDATA%\Zircord\Spacebar\files` unless `STORAGE_LOCATION` is set. `Spacebar__ConfigFile` (or an explicitly supplied `CONFIG_PATH`) can point at a Spacebar-format JSON configuration. Native configuration and environment overrides take precedence. No file from the old deployment is selected automatically. Public discovery, policy limits and the instance ID also recognize the upstream configuration rows in an imported `dbo.config`.

## Database and local changes

- [SQL schema and engine differences](Database/README.md): 54 upstream tables plus a native checksum ledger. SQL Server representations, constraints, cascade triggers, transaction locking, and verification are documented there.
- [Offline PostgreSQL data import](../Spacebar.Import/README.md): imports a trusted, consistent dump into disposable engines and produces a **new** native SQL Server backup. The existing installations and their data are not automatically imported.
- [Local changes, including disabled Zircord settings](LOCAL-CHANGES.md): explains the March and April snapshots, the admin-test UI replacement, package/version drift, private keys, and mandatory guild settings. The native host does not adopt them by default.
- [Gateway protocol](Gateway/Parity.md) and [CDN and voice](Media/Parity.md): identify supported operations and the remaining differences from upstream, including external transports.
- [Sources and notices](NOTICE.md) and [license](COPYING).

## Check what is implemented

```powershell
dotnet build Server/Spacebar.Server/Spacebar.Server.csproj
python -B Test/Spacebar.Server/smoke.py --workflows
python -B Test/Spacebar.Server/route_coverage.py
python -B Test/Spacebar.Server/route_coverage.py --mounted
```

The smoke test creates its own LocalDB catalog. It checks migration retries, restart, API aliases, and real status/body captures; `--workflows` adds authenticated two-user checks. The route checker compares with **356 documented** upstream operations or, with `--mounted`, the **358 actually mounted** by the running upstream HTTP API. `--strict` fails on missing registrations. Registration does **not** verify permissions, side effects, persistence, event delivery, or upstream placeholder behavior. For example the source mounts `DELETE …/messages/ack` where the generated contract says `…/threads/ack`. The reference fixtures in `Test/Spacebar.Server/fixtures` can be regenerated with `reference_responses.py` against a separate pinned TypeScript checkout and disposable PostgreSQL.

The API distinguishes upstream fixtures from real services: e.g. the pinned billing source returns a documentation example and does not process payments; reporting validates the menu and returns the upstream 418 rather than claiming a report was submitted. The native avatar-decoration update persists each owner-authorized access list in its own column; the pinned TypeScript handler mistakenly edits the user list for guild/role changes and never saves it.
