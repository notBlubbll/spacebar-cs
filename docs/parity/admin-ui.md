# Game admin UI

`/admin` on the API redirects to the ZNWapp Blazor admin page. The API route keeps a bare
placeholder for quick checks: `GET /admin?shell=1`.

## Where it lives

The page is outside this repository, in the workspace app at
`Zircord\Zircord\.old\ZNWapp\Components\Pages\AdminGames.razor` (routes `/admin` and
`/admin/games`). The app calls the API server-side over `Zircord:ApiBase` (default
`http://127.0.0.1:3000`), so no CORS applies and the bearer token never reaches page scripts
except through the sign-in form's own request.

## Sign-in

The page signs in through `POST /api/v9/auth/login` with an operator account and keeps the token
in `localStorage` (`znw_admin_token`). A pasted bearer token works too. The operator right is the
raw `users.rights` bit 0; the API gates every call with `AdminAccess.Gate(AdminAccess.Operator)`
and the page shows the 403 message when the account lacks it.

## Operations

| Action | API |
| --- | --- |
| List | `GET /api/v9/admin/games` |
| Create | `POST /api/v9/admin/games` with `name`, optional `aliases`, `icon_data`, `cover_data` |
| Rename / re-alias / replace or clear art | `PATCH /api/v9/admin/games/{id}` |
| Delete | `DELETE /api/v9/admin/games/{id}` (204) |

Art fields are `data:image/*;base64,...` URIs. The API stores them under
`app-icons/{gameId}/{hash}` and the page previews them from that route. Uploads are capped at
8 MB in the page; the CDN policy limit still applies server-side.

## Running it

The stack starts the published app on `http://127.0.0.1:5199` when `znwapp-bin` exists
(`start-stack.ps1`). Rebuild after changing the page:

```powershell
dotnet publish D:\Users\Administrator\source\repos\ZNW\Zircord\Zircord\.old\ZNWapp -c Release -o D:\Users\Administrator\source\repos\ZNW\Zircord\Rust\PhoenixWASM-local\local-instance\znwapp-bin
```

The app must run with the published folder as its working directory (content root) or the
fingerprinted static assets 404. `stop-all.ps1` stops port 5199 with the rest of the stack.

## Scope

Games only. The rest of the admin surface (users, guilds, store packs, sticker packs, staff
roles) is still API-only.
