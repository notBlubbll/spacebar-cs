# Official Discord API spec coverage

Reference: [discord/discord-api-spec](https://github.com/discord/discord-api-spec) `specs/openapi.json`,
pinned at **`654230017d4f5ee3e6a59a769ffc40cf61001e3f`** (2026-11-24). The document contains
**157 paths / 250 method+path pairs**.

## How it is checked

| Check | Command | Result |
| --- | --- | --- |
| Route registration | `python Test/Spacebar.Server/route_coverage.py --dll <dll> --strict --discord-api` | **250/250**, 0 duplicates |
| Auth / ordering | `python Test/Spacebar.Server/contracts/spec_route_auth_contract.py --dll <dll>` | **250/250** |
| Discord-oss routes | `route_coverage.py --strict --discord-oss` | **849/849** |
| Mounted upstream routes | `route_coverage.py --strict --mounted` | **359/359** |

Fixtures are generated from the pinned document by `scripts/discord_api_spec_fixtures.py`:

- `Test/Spacebar.Server/fixtures/discord-api-spec-routes.json` — the method/path inventory.
- `Test/Spacebar.Server/fixtures/discord-api-spec-security.json` — the per-operation `security`
  array used by the auth sweep.

`route_coverage.py --discord-api` canonicalises parameter names and treats `/api/v9` as `/api`.
The three `@original` webhook routes are recorded as `KNOWN_COVERED`: ASP.NET matches the literal
`@original` through the existing `{messageId}` route, so the wire path is served even though the
canonical shapes differ.

## Auth sweep semantics

`spec_route_auth_contract.py` sends one unauthenticated request per pair with a syntactically valid
snowflake in every path parameter (string parameters such as `{code}`, `{emoji_name}` and
`{webhook_token}` keep a string value) and asserts:

- routes whose operation security is empty/absent or contains `{}` are public and must not answer
  401/403 or 5xx;
- every other route must answer the auth error **before** resolving the resource. Native accepts
  the measured Spacebar shape (HTTP 400, code 40001, "Unauthorized. Provide a valid token and try
  again") and discord-oss's 401/0; resource 404/403 responses are failures.

One route is intentionally public despite the spec's `BotToken` requirement:
`GET /gateway/bot`. discord-oss `src/api/routes/gateway/bot.ts` declares `authentication: "never"`
and the checked-in reference capture (`fixtures/upstream-http.json`) records a 200 without
credentials; the sweep asserts the documented body instead. This is the only exception.

`GET /soundboard-default-sounds` was public and now requires a session, matching the spec.

## New route families

| Family | Routes | Contract |
| --- | --- | --- |
| Applications: attachment, entitlements CRUD/consume, role-connection metadata, SKU subscriptions, OAuth2 JWKS | 13 | `applications_admission_contract.py` |
| Channels: reaction `@me` pair, computed member/role permissions, thread-members `@me` | 6 | `app_channels_contract.py`, `chat_depth_contract.py` |
| Guilds: members `@me`, computed member/role permissions, preview, voice-states `@me` | 6 | `guild_depth_contract.py` |
| Invite target-users: list/replace, bulk add/delete, job status, single add/remove | 7 | `invite_target_users_contract.py` |
| Lobbies (Discord Social SDK) | 15 | `lobbies_contract.py` |
| Partner SDK: tokens, provisional unmerge, DM moderation metadata | 5 | `partner_sdk_contract.py` |
| Webhook `messages/@original` GET/PATCH/DELETE | 3 | `webhook_original_contract.py` |

Migrations introduced by these families: `0075_lobbies.sql`, `0076_partner_sdk.sql`,
`0077_invite_target_users.sql`, `0078_app_role_connections.sql`. No migration was needed for the
channel/guild permission reads or webhook `@original`.

## Documented limits / `unverified:`

- **Lobbies**: gateway `LOBBY_*` events and `override_event_webhooks_url` delivery are outside the
  REST document; the REST surface is implemented and asserted.
- **Partner SDK**: external identity-provider token introspection (OIDC, Epic, Steam, Unity, Apple,
  PlayStation Network) needs the provider endpoint. Those tokens are refused rather than trusted;
  Discord bot-issued tokens are validated locally.
- **Applications**: the OAuth2-bearer alternative to BotToken is implemented for the entitlement,
  attachment and SKU-subscription reads; the bot/session path was already covered.
- **`GET /oauth2/keys`**: the instance returns its real EC P-521 JWK (ES512). The spec's `OAuth2Key`
  schema is RSA-shaped (`n`/`e`), so those fields are not emitted; no RSA signing key exists.
- **Channel permissions**: the spec documents no authorization gate; native requires channel
  visibility (`VIEW_CHANNEL`, plus `CONNECT` for voice). Bot masking exemption, DM/group-DM,
  stage-channel `CONNECT` and private/archived thread paths are not asserted.
- **Guild permissions**: native requires guild membership; the spec documents no gate. Preview
  counts read the stored `member_count`/`presence_count` rather than recomputing live presence.
- **Invite target-users**: the `VIEW_AUDIT_LOG`-only caller and group-DM rejection are not
  exercised; CSV processing is synchronous so the `PROCESSING` job state is not observable; no
  row-count ceiling is enforced (the spec documents none).
- **Webhook `@original`**: multipart file upload/replace, `thread_id` targeting,
  `with_components=true` and poll edits on PATCH are accepted by the shared handler but not
  asserted separately.
- **Auth shape**: missing credentials are the measured Spacebar 400/40001 shape, not discord-oss's
  401/0. Both are accepted by the sweep; a real Discord client that keys off 401 will not see it.