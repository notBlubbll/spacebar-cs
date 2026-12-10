# anticensor fork audit

Reference: [`erkinalp/anticensor`](https://github.com/erkinalp/anticensor), audited at
`c458236883d2502eb46a719897f2cffd348febd4` (2026-10-07, branch `default`).

## What it is

A **Spacebar server fork** (TypeScript, `package.json` name `spacebar-server`, AGPL-3.0-only)
that also merges a second codebase called **Harmony** ("A FOSS re-implementation … of the
Discord.com backend"). It is a server, not a client. The latest commits are merges of Spacebar
master, Harmony main and generated PRs (polls, gateway disconnect race, CDN avatar rehash,
avatar decorations).

The working tree cannot be checked out on Windows: one path
(`src/cdn/routes/_spacebar/cdn/v1/avatars/:user_id/rehash.ts`) contains a literal `:`, so the
audit used `git clone --no-checkout` plus `git ls-tree`/`git show`.

## Delta vs upstream Spacebar

Because the clone is shallow there is no exact merge-base; the tree was diffed against
`spacebarchat/server` master `97aa54ba`, so the numbers are an upper bound:

| Metric | Count |
| --- | --- |
| Files changed under `src/` | 330 files, +8631 / −3915 |
| Whole-tree name-status | 107 added, 337 modified, 25 deleted, 14 renamed |
| Route files only in anticensor | 29 |
| Route files only in upstream | 3 |
| Gateway files only in anticensor | 1 (`RequestSoundboardSounds.ts`) |
| Migrations only in anticensor | 2 (`1755848356000-doublyLinkedReplies.ts`) |
| New config types | `BillingConfiguration`, `ConnectionsConfiguration`, `ProxyConfiguration` |

## Classification

| Delta | Class |
| --- | --- |
| Soundboard CRUD/send/defaults + gateway op 31 | **Real Discord feature** — already native |
| Lobbies REST | **Real Discord feature** — already native, and broader |
| SKU subscriptions | **Real Discord feature** — already native |
| Avatar decorations, polls, OAuth2 userinfo scopes | **Real Discord feature** — already native |
| Billing/crypto/Kill Bill, monetization analytics | Spacebar monetization extension (not Discord) |
| Categories, channel replies/PPV/promote/ticket, `-/version` | Spacebar extension (no Discord endpoint; replies are `message_reference`) |
| User consents, instance connections policy | Spacebar extension (absent from the official spec) |
| `connections/domain.ts` (DNS `_harmony.` TXT, `/.well-known/harmony_connection`) | Harmony federation / remote discovery — excluded by the scope gate |
| Codeberg/Lichess connection providers | Non-Discord providers (extension) |
| `LobbyStore` in-memory `Map` | Extension detail; native is DB-backed |

## Decision

**Do not port anything from anticensor.**

Every real-Discord feature in its delta already exists in the native server, and for soundboard
and lobbies the native implementation is more complete (anticensor's lobby store is in-memory and
omits invites, messages and bulk member routes). Its distinctive additions are monetization,
tickets/PPV, replies and consents extensions plus Harmony federation — outside Discord parity.

No new register row is needed: the relevant areas are already closed under `SPEC-01`, `SPEC-05`
and `SPEC-09`.