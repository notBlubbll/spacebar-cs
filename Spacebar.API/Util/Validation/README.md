# Spacebar HTTP contracts

`app.UseSpacebarValidation()` runs after API version normalization and ASP.NET routing. It uses the selected `RouteEndpoint`, its registered HTTP method, its parsed route template, and the concrete normalized path. It does not register routes. A documented operation without a matching native endpoint, generic catch-all fallback, or method-mismatch endpoint gets no session lookup or body read from this middleware. The dedicated attachment-delete route can bind its upload key via a native catch-all, but only a single concrete key segment receives the upstream contract.

## Contracts at the pinned revision

The source is [`spacebarchat/server@fb69198aa297df1a01f4a6a50ff2d10e62523b85`](https://github.com/spacebarchat/server/tree/fb69198aa297df1a01f4a6a50ff2d10e62523b85), copyright Spacebar and Spacebar Contributors, AGPL-3.0-or-later. The C# port uses the existing embedded `Protocol/Assets/openapi.json` for route bindings and **`schemas.json` for validation**. The OpenAPI generator rewrites types for documentation (`scripts/openapi.js:314`); it is not the upstream validator. The runtime validator is [JsonSchema.Net **8.0.5**](https://www.nuget.org/packages/JsonSchema.Net/8.0.5), whose NuGet package declares MIT. All definitions are compiled from embedded data. `$ref` targets are checked against the local `#/definitions/` namespace, and the private registry rejects attempts to fetch another document.

A TypeScript AST comparison found 339 explicit `router` operations with `route(...)`; two reporting declarations expand over ten report types (`src/api/routes/reporting/index.ts:45–71`). That yields **357 source operations: 305 required-session, three optional, 49 anonymous**. After correction there are 112 declared body bindings. Two intentionally ignored `SettingsProtoUpdateJsonSchema` bindings leave **110 JSON-validated operations, 86 distinct request schemas, 191 reachable named definitions**. Registered native routes acquire their contract automatically; these counts describe upstream and do not imply 357 implemented handlers.

Source corrections and exceptions:

* The document omits both collection operations on `/api/channels/{channel_id}/messages`, includes a spurious `GET /api/channels/{channel_id}/threads`, and describes the message acknowledgement DELETE under `threads/ack`. `src/api/routes/channels/#channel_id/messages/index.ts:62,276–295,529–536` supplies the authoritative GET, POST and DELETE. `threads.ts` has a collection POST and a GET **search**. The generator itself notes limitations when route files have multiple exports (`scripts/util/getRouteDescriptions.js:37–40`).
* `Route.ts:25–28,164–170` skips schema validation for the two JSON settings-proto updates; it still requires a session. Multipart, protobuf and other non-JSON media types retain the downstream handler's stream. Raw JSON is unwrapped from `payload_json` only on the six routes that do so upstream. Message-collection POST strips nested nulls in `components` and `embeds`; webhook execution POST and interaction callback POST strip recursively (`messages/index.ts:288`, `webhooks/#webhook_id/#webhook_token/index.ts:93`, `interactions/#interaction_id/#interaction_token/callback.ts:32`). A deleted array slot retains its index without scalar coercion.
* Spacebar's `patches/body-parser+2.2.2.patch` uses `json-bigint`. Numeric tokens longer than 15 characters become exact decimal strings before schema coercion (`src/api/middlewares/Route.ts:109–122,162`). This matters for bare numeric snowflakes. `schemas.json` declares the reachable snowflake fields as strings; **no** reachable request field has literal JSON Schema `type: bigint`. There is no global snowflake range check invented for arbitrary strings or fields with an `_id` suffix.
* `src/schemas/Validator.ts:45–59` sets `coerceTypes: true`, `allErrors: true` and `allowUnionTypes: true`. The native adapter applies scalar coercion, ordered `anyOf` alternatives, property maps, array/tuple items and local references, then passes the resulting JSON to both the schema library and the native body binder. The pinned reachable formats are `email`, `byte`, `date-time`, and `float`. Draft 7 constraints include required/extra properties, Unicode code-point lengths, enum/const values and array lengths. The pinned HTTP request graph contains no `minimum`/`maximum` constraints; domain limits enforced by handlers are separate.

## Authentication and errors

`src/api/middlewares/Route.ts:135–139` defaults to required authentication. The gate calls `SpacebarSessions` with the request token, remote IP and shared fingerprint resolution. A missing header returns without SQL. A successful result is placed in Accounts' per-request `SpacebarSessions.Identity` slot. Anonymous and optional contracts do not gain a token requirement. Token-scoped webhook requests reach the webhook handler; the gate does not rewrite its 404/10015 or other downstream errors. Native route aliases such as `PATCH /api/users/@me/profile` use the source contract only when the selected native template represents that alias.

**Measured upstream behavior:** missing authorization on `GET /api/policies/stats` and the v9 GETs for `users/@me`, `users/@me/channels`, `guilds/1`, `channels/1/messages`, `auth/whoami`, and `connections` returns HTTP **400**, code **40001**, `Unauthorized. Provide a valid token and try again`. Native output uses `SpacebarHttp.Unauthenticated` and the original request line. `GET /api/v9/webhooks/1/x` instead returns the handler's HTTP **404**, code **10015**. This is not a global 401→400 rewrite: login/MFA, permissions, and resource errors retain their own status and body.

Invalid schema input returns HTTP 400/code 50035 with field errors keyed by the dot-joined instance path, length keywords reported as `BASE_TYPE_MAX_LENGTH`/`BASE_TYPE_MIN_LENGTH` with upstream's `Must be N or fewer/more in length.` wording, and every other keyword kept verbatim (`src/api/middlewares/Route.ts`). The response includes `_ajvErrors`; diagnostic ordering and nested schema pointers may differ from Ajv. Diagnostic output is limited to 128 violations and does not repeat entire object/array payloads or strings longer than 1,024 characters. Encoded and decoded bodies are each bounded at 10 MiB; supported compression is gzip, deflate and Brotli. The native parser also caps depth (64), JSON nodes (65,536) and coercion work (250,000 visits). `Route` authentication precedes validation; native resource/permission checks still run in their handlers, so error precedence between an invalid body and a missing resource/permission can differ from TypeScript. This layer does not validate multipart `payload_json` or gateway frames.

## Verification

The fixtures use real Kestrel routing, real session verification for rejected tokens, and the production schema/coercion code. No SQL connection string is configured. They exercise required, token-scoped, ignored and unmatched routes, version aliases, the downstream body binder, compression, body bounds, and representative valid/invalid payloads.

```powershell
$project = 'Server/Spacebar.Server/Validation/Tests/Validation.Fixtures.csproj'
dotnet run --project $project -c Release
```

For the independent differential suite, supply a local checkout of the pinned TypeScript server with its pinned npm dependencies installed. The test-only generator checks its assets against the embedded source files and runs the actual Ajv validator. It is not used by the native server.

```powershell
node Server/Spacebar.Server/Validation/Tests/pinned-oracle.cjs '<upstream-checkout>' |
    dotnet run --project $project -c Release --no-build -- --oracle-stdin
```

All **2,911** generated comparisons across the **86** active request schemas matched Ajv on validity and the coerced values of accepted requests. This compares representative inputs, not every possible document or every diagnostic string. Twelve HTTP requests were also checked on a Release net11.0 build of the native server against a newly migrated, disposable SQL Server database: the seven measured protected GETs, token-scoped webhook, optional experiments, unregistered path, invalid login body, and downstream `INVALID_LOGIN` after successful body coercion.

The integrated Release build completed without warnings. Comparing its `--list-routes` output (586 native method/template entries) with the corrected inventory found a matching native template for **all 357** source operations, including all 110 validated body bindings. Some native templates are narrower, such as self-only profile PATCH. Template coverage does not certify a handler's business logic or imply that all 357 operations were exercised over HTTP.
