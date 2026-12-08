# Which Spacebar copy is customized?

Both copies have local changes, but neither has a locally modified TypeScript `src/` tree relative to its own upstream revision. `Server/start.bat` selects `Server/server`. This describes the launcher on disk, not which process is currently listening. The native server does not read either installation's `.env`, signing keys, or configuration on startup.

| Local copy | Upstream baseline | What actually differs |
|---|---|---|
| `Server/server` | [`07bdc337` (April 6, 2026)](https://github.com/spacebarchat/server/commit/07bdc337eb1c6e527242c7852575ab45f49ee515), from its own Git checkout | `package.json` downgrades optional `jimp` from `^1.6.0` to `^0.22.12` and changes `nodemailer` from `^7.0.13` to `^8.0.4`. The lockfile changes with them. No tracked `src/` edits. `openapi.json` and `schemas.json` have generated TypeScript symbol-number differences; the parsed JSON matches after normalizing those numbers. `schemaExclusions.json` has the same parsed content. |
| `Spacebar` | [`f5ecdd7f` (March 6, 2026)](https://github.com/spacebarchat/server/commit/f5ecdd7fd2976ec2c3269cd2fede57a0d006b88f), identified by hashing the contents of all **766** `src/` files after normalizing line endings against upstream history | The `start` and `build` scripts embed a local PostgreSQL URL for the `Zircord` database; `build` sets `DB_SYNC=true` for the compile command. There is lockfile drift, including `multer`/`minimatch`, and a regenerated schema. The admin **test client's** `wwwroot/index.html` replaces the Blazor bootstrap with a “Remote App (Vanilla JS)” page that references `app.js`, and `_Imports.razor` removes the `WebAssembly.Http` import. These are UI changes, not chat API changes. |

The older copy's `.dockerignore`, `Dockerfile`, `publish-image.yml`, two extra admin service files (`AuthenticationService.cs` and `Configuration.cs`), and `SpacebarAdminAPI.sln` each match an exact historical upstream Git blob. They are leftovers from older upstream revisions. `Spacebar.7z` is a packaged installation; its 766 archived `src/` files also match the March baseline by archive CRC, allowing for CRLF/LF. The 229 shared `src/` files with substantive differences **between** the expanded folders reflect the March–April upstream changes. Both have built output, dependencies, and installation-specific keys; those are not a source fork.

## Deployment settings found beside the active launcher

- `Server/start.bat` attempts to clone/pull `spacebarchat/server`, copies `Server/.env` into `server/.env`, and runs npm in that child checkout. It is a Node deployment helper, not part of the native entry point.
- Those environment files select PostgreSQL database `Zircord` and `CONFIG_PATH=../config.json`. They spell `DB_SYNC` as `"false"`: that April TypeScript revision tests `!!process.env.DB_SYNC`, so a nonempty string is truthy. The native port uses explicit, versioned T-SQL migrations instead.
- Compared with that version's `new ConfigValue()`, `Server/config.json` sets `general.serverName` to `Zircord`, both gateway endpoints to `wss://zircord.com/`, both CDN endpoints to `http://localhost:3001/cdn`, and both API endpoints to `http://localhost:3001/api/v9`. `general.instanceName` still has the upstream default. There is one configured auto-join guild and `guild.autoJoin.canLeave` is `false`.
- `general.instanceId`, `security.requestSignature`, and `security.cdnSignatureKey` differ as expected for generated installation values. They are not copied into the port. The two local installations also have different key files. The older `Spacebar/dist/.env` references a database named `postgres`; its `package.json` startup command explicitly selects `Zircord` instead.

## Disabled native equivalents

These are **comments**, not a settings file or deployment command. The native defaults do not force the Zircord domain, old database, mandatory guild membership, or replacement web page.

```powershell
# Historical display/server name (the old instanceName was still the upstream default):
# $env:Spacebar__General__ServerName = 'Zircord'
# Historical advertised endpoints; only appropriate after routing those URLs to this server:
# $env:Spacebar__GatewayUrl = 'wss://zircord.com/'
# $env:Spacebar__ApiUrl = 'http://localhost:3001/api/v9'
# $env:Spacebar__CdnUrl = 'http://localhost:3001/cdn'
# Choose a new, dedicated SQL Server catalog; no PostgreSQL URL/password is carried over:
# $env:ConnectionStrings__Spacebar = 'Server=(localdb)\MSSQLLocalDB;Database=ZircordNative;Integrated Security=true;TrustServerCertificate=true'
# Optional equivalents of the historic guild settings, left disabled:
# $legacy = Get-Content -Raw .\Server\config.json | ConvertFrom-Json
# $env:Spacebar__Guild__AutoJoin__Guilds__0 = $legacy.guild.autoJoin.guilds[0]
# $env:Spacebar__Guild__AutoJoin__CanLeave = 'false'
# The vanilla remote admin-test page, Node package overrides, updater, and Docker workflow are not enabled.
```

The separate Zircord web proxy (`Client/`) and Windows shell (`ClientC/`) contain their own branding and integration code. They are not modifications to the Spacebar server source.
