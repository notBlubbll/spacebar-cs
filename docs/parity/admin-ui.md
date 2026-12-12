# Admin dashboard

`/admin` serves the dashboard from discord-oss `routes_toplevel/admin.ts` and
`assets/public/admin/`. The page and its scripts are vendored in
`Spacebar.API/Resources/Assets/admin/` as embedded resources, the same way the developer portal
assets are shipped.

Upstream pin: `wypiek/discord-oss` `e9d908f3d373fe4b18621e6862300739814c600c`.

## Branding

`index.html` carries `__INSTANCE_NAME__` and `__INSTANCE_ICON__` placeholders. The route
substitutes the configured instance name (markup-escaped) and the embedded `/static/logo.png`
icon. `/favicon.svg` answers with a small brand tile because the page links it.

## Auth

The page signs in through `POST /api/v9/auth/login` on the same origin and stores the token in
`localStorage.admin_token` (it also reuses the web client's `localStorage.token`). API calls carry
`Authorization` from that token. Operator rights come from `users.rights` bit 0; the dashboard's
own sections are gated by the `access` map in `GET /api/admin/overview`.

## Assets

| Path | File |
| --- | --- |
| `/admin` | `admin.index.html` (branded) |
| `/admin/admin.css` | `admin.css` |
| `/admin/admin.js` | `admin.js` |
| `/admin/{automod,guild-admin,overview,site-content,staff,user-customization}.js` | same names |

All are `Cache-Control: no-cache`, matching upstream `compressedStatic` + `express.static` with
`setHeaders` no-cache.

## Games

The Games tab uses the same admin API as before: `GET/POST /api/v9/admin/games`,
`PATCH/DELETE /api/v9/admin/games/{id}`. Art fields are `data:image/*;base64,...` URIs stored under
`app-icons/{gameId}/{hash}`. Seeded games without local art show their initials until the CDN
proxy can fetch them.

## Override

`Spacebar:AdminUiUrl` redirects `/admin` to an external dashboard instead of serving the vendored
one. `/admin?shell=1` keeps the bare placeholder for a quick check.

## ZNWapp page

The workspace Blazor app at `Zircord\Zircord\.old\ZNWapp` still has its own games page
(`Components/Pages/AdminGames.razor`). It is optional: run it from `znwapp-bin` on port 5199. The
stack still starts it for convenience, but `/admin` no longer redirects there.
