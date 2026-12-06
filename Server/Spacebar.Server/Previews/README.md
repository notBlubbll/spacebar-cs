# Link previews and the image proxy

Native port of two pinned upstream `spacebarchat/server` pieces, `fb69198a`:
[`src/api/middlewares/ImageProxy.ts`](https://github.com/spacebarchat/server/blob/fb69198a/src/api/middlewares/ImageProxy.ts) and
[`src/api/util/utility/EmbedHandlers.ts`](https://github.com/spacebarchat/server/blob/fb69198a/src/api/util/utility/EmbedHandlers.ts). Everything here is off by default and requires an explicit allowlist before it makes a single outbound request.

## Host hooks

```csharp
builder.Services.AddSpacebarPreviews();   // registers MessagePreviewService as a singleton + IHostedService
app.MapPreviews();                        // GET /imageproxy/{hash}/{size}/{**origin}
```

The hook Chat (or any other module) actually calls is:

```csharp
app.Services.GetRequiredService<MessagePreviewService>().TryQueue(channelId, messageId, authorId);
```

Call it **after** the triggering write has committed, for a non-empty send or content edit. `TryQueue` is synchronous, non-blocking, and fails closed: it returns `false` immediately (never throws, never touches the network) when previews are disabled, the bounded work queue is full, or an id is non-positive. It does **no** permission check itself — the worker re-derives and re-checks everything for itself (see below), so a caller does not need its own `EMBED_LINKS` check first, though checking first (as Chat's own `postHandleMessage` port does, matching upstream) avoids pointlessly enqueueing work that will be dropped. The service itself never fetches or writes anything inline on the calling request; generation is entirely asynchronous, on a background worker pool of 2.

## Configuration

Everything lives under `Spacebar:Previews:*`, read once per process by `PreviewPolicy` (construction throws on any invalid value so a misconfiguration fails at startup, not at first use):

| Key | Required | Meaning |
|---|---|---|
| `Enabled` | — | Default `false`. Every other key below is validated **only** when this is `true`. |
| `AllowedOrigins` (array) | when enabled | Up to 128 entries, each an **exact** `https://host` origin: no path, query, fragment, user info, port other than 443, and the host must not be a literal IP. This is the fetch allowlist — not a convenience list but the actual SSRF boundary (see below). |
| `SigningKey` | when enabled | At least 32 UTF-8 bytes. Falls back to `security_requestSignature` (the same key Imagor-style upstream URLs use) if unset. |
| `ProxyBaseUrl` | when enabled | The **public** origin embedded in generated `proxy_url` fields; also required to be exact HTTPS. Defaults to `cdn_imagorServerUrl`, then this instance's own public origin + `/imageproxy`. |
| `cdn_resizeWidthMax` / `cdn_resizeHeightMax` | — | Clamp for requested proxy dimensions (default 1000×1000), overridable from `dbo.config` like other instance settings. |
| `limits_message_maxEmbedDownloadSize` | — | Byte cap for a fetched HTML/image document (default 5 MiB). |
| `limits_message_maxEmbeds` | — | Cap on generated + preserved rich embeds per message (default 20). |
| `cdn_proxyCacheHeaderSeconds` | — | `Cache-Control: public, max-age=` on proxy responses (default 86400). |

`dbo.config` overrides are read once at `MessagePreviewService.StartAsync` (one SQL round trip), the same pattern `ChatPolicy`/`CdnPolicy` already use elsewhere in this host — not re-read per request.

## The actual SSRF boundary

This is the part the task explicitly called out, so it is itemized:

- **Fixed allowlist, not "parse the URL and hope":** every fetch target — a message link, a redirect `Location`, an `og:image`, a proxy request's decoded origin — goes through `PreviewPolicy.Target`/`Allows`, which requires an **exact** host match (case-insensitive IDN host) against the configured list, HTTPS, port 443. A host not on the list is rejected before any DNS lookup, every time, including on every hop of a redirect chain (`PublicPreviewHttp.Get` re-validates `policy.Allows(uri)` at the top of **each** loop iteration, so a same-allowlist page redirecting off it is caught immediately, and the disallowed host is never actually contacted — covered by `ThreadsVerify`-style evidence in `Tests/Program.cs`, which asserts the blocked URL never reaches the fixture handler).
- **DNS pinned to vetted addresses, not "connect and see":** `SocketsHttpHandler.ConnectCallback` resolves the host itself (`Dns.GetHostAddressesAsync`), rejects the whole result (`PublicPreviewHttp.Vetted`) if **any** returned address is non-public (private/loopback/link-local/CGNAT/multicast/documentation/ULA/6to4/Teredo — IPv4 and IPv6), and only then opens a TCP connection to one of the already-checked addresses. There is no window where a validated hostname's connection target is re-resolved without re-checking: the resolved, vetted address is used directly, not the hostname. An empty or implausibly large (>64) address result is also rejected rather than silently iterating.
- **No ambient credentials, no caller-controlled headers:** the outbound `HttpClient` sets `UseCookies = false`, no credentials, no proxy, and sends a fixed, hardcoded `User-Agent` (`SpacebarImageProxy/1.0.0` for the proxy path, `Spacebar/1.0` for embed generation) plus a fixed `Accept-Language`. Nothing from the triggering request (its own `Authorization`, cookies, or any header) is ever forwarded. Redirects are followed manually (`AllowAutoRedirect = false`), precisely so each hop goes back through the allowlist instead of the HTTP stack silently following an off-allowlist `Location`.
- **Bounded everything:** a 5-second connect timeout, a 25-second per-message worker deadline, a 3-redirect cap, a response-size cap enforced **while streaming** (not after buffering the whole body), and a decoded-image pixel-count/dimension cap (`PreviewImage`, ≤8192×8192 and ≤12 megapixels) before any bitmap is allocated. `ImageProxy` additionally caps concurrent in-process image decodes to 2 (`SemaphoreSlim`), returning `429` rather than queuing unbounded CPU/memory work.
- **Never an open proxy:** the `/imageproxy` endpoint re-validates the decoded host against the **same** allowlist at request time — a URL that was somehow signed for a disallowed host (defense in depth, in case a signing key or cache entry is ever misused) is still rejected with `403`, not served (this exact case has a regression test). The signature itself is namespaced to the literal `size/host+path` string with HMAC-SHA1 and a 28-byte base64url token checked with constant-time comparison; a request whose path doesn't byte-for-byte match its own signature is rejected, independent of the host check.
- **No private URLs or signatures in logs:** the only diagnostic logging is `log.LogWarning("Message preview work failed ({ErrorType})", ...)` — the exception *type name* only, never the message, URL, or stack trace, which could otherwise leak an internal hostname probed via SSRF timing/error-channel inference. The proxy endpoint's own `catch` blocks return a fixed, generic status/body, not the upstream exception.
- **Decoded and re-encoded, never relayed:** the proxy never streams origin bytes back to the client. It decodes with SkiaSharp, re-encodes as PNG or JPEG, and serves that — so a byte-for-byte malformed-but-"valid enough" file, embedded metadata (EXIF/XMP), or an animated/multi-frame payload never reaches the client as-is; HTML pages are parsed with AngleSharp (DOM-only; no script/CSS/sub-resource loading of any kind) into plain extracted text fields, never rendered or executed.

## Pipeline

1. `TryQueue` enqueues a `(channel, message, actor)` tuple onto a bounded `Channel` (capacity 128, `Wait` on full — so a caller that doesn't check the return value just gets dropped work, never a hang).
2. Two background workers (`BackgroundService.ExecuteAsync`) drain the queue. Each item re-reads the message fresh (`Load`): author still enabled, not deleted, not a webhook, type `0`/`19`, not ephemeral/suppressed (`flags & 68`), within content/embed size bounds — the *actor* passed to `TryQueue` must still be that exact message's author in the database, not merely "a user who can see the channel."
3. `ChannelAccess.HasAsync(..., EMBED_LINKS, ...)` is re-checked against the **current** permission state — the same permission upstream's `postHandleMessage` requires before calling `fillMessageUrlEmbeds`. Revoking the permission between enqueue and processing (or between two cached regenerations) stops further updates; this is covered by a dedicated worker-loop test.
4. `PreviewGenerator.Extract` pulls plain URLs from `content` (skipping fenced/backtick code spans and `<...>`-suppressed links, matching upstream's own markdown-stripping intent), deduplicated, capped at `MaxEmbeds`.
5. Each URL is looked up in `dbo.embed_cache` (by exact, not normalized, URL — entries older than 24h are treated as stale and regenerated) before ever fetching; a cache hit is **rehydrated**, never trusted verbatim (`PreviewCache.Rehydrate` recomputes every `proxy_url` from the real signing key and drops any thumbnail/image/video/provider/footer URL that isn't currently on the allowlist, so a since-removed-from-allowlist host or a stale/foreign cache row can never leak a byte to a client).
6. A cache miss calls `PreviewGenerator.Generate`, which special-cases a handful of sites exactly like upstream's `EmbedHandlers` map (YouTube, Spotify, Steam, Reddit, Pixiv, xkcd, Giphy/Tenor as dedicated image cards, Facebook) and falls back to generic Open Graph/`<title>`/`<meta>` extraction otherwise; Twitter is intentionally a no-op (no bearer credential is ever forwarded here). A failed fetch for one URL is caught per-URL and simply skipped — it does not fail the whole message.
7. On any real change, the message's `embeds` column is updated inside a `SERIALIZABLE` transaction that **re-asserts** the exact row state it read (content, flags, embeds, edited timestamp) and the live permission bits — an optimistic-concurrency guard against a concurrent edit or permission change racing the fetch, which can take seconds. A no-op write (identical generated embeds) never touches the database or the gateway.
8. `MESSAGE_UPDATE` is dispatched post-commit, per recipient, re-checking `READ_MESSAGE_HISTORY` for each one — the same visibility re-check pattern Chat's own gateway delivery uses.

## Validation

`Previews/Tests/Spacebar.Previews.Checks.csproj` is a console checker (not `Sdk.Web`, to avoid an unrelated Blazor/StaticWebAssets build step; it pulls in ASP.NET Core via a bare `FrameworkReference`) referencing the real project so it can use `InternalsVisibleTo` to reach `PreviewPolicy`/`PublicPreviewHttp`/`PreviewGenerator`/`PreviewCache`/`PreviewImage`/`ImageProxy` directly. It never touches the real internet: HTTP-dependent checks run against an in-process `HttpMessageHandler` that maps exact request URIs to canned responses and **throws** on anything unmapped (so this can never regress into an open proxy by accident). Build the combined server first, then:

```powershell
dotnet build Server/Spacebar.Server/Previews/Tests/Spacebar.Previews.Checks.csproj
$env:SPACEBAR_SERVER_DLL = "<path to the built combined Spacebar.Server.dll>"
dotnet Server/Spacebar.Server/Previews/Tests/bin/Debug/net11.0/Spacebar.Previews.Checks.dll
```

It covers, in order:

1. **Host/IP allowlisting** — every reserved IPv4/IPv6 range (RFC1918, loopback, link-local, CGNAT, multicast, the three `TEST-NET` ranges, IPv6 loopback/link-local/ULA/documentation/6to4), a mixed public+private DNS result (rejected as a whole), an empty or >64-address result, `PreviewPolicy` construction (rejects http, a path, a non-443 port, a literal IP, a short signing key, zero configured origins), URL target resolution (fragment stripping, disallowed host, relative resolution against an allowed vs. disallowed basis, overlong URL, embedded backslash), signed proxy URL generation/verification (dimension clamping, tamper detection), message-content link extraction (code spans, bracketed links, duplicates, oversized content), and cache rehydration (proxy URL recomputation, disallowed-host video/provider stripping with correct type demotion only when the cached type itself was `video`, unknown type/host rejection).
2. **A synthetic HTML/image origin** — a real multi-site card (relative `og:image` resolved and its *decoded* dimensions used, not a claimed value), a direct image URL, a same-allowlist redirect followed, an off-allowlist redirect rejected **and never requested**, an oversized response rejected while streaming, a non-image/html content type rejected, a 404 propagated by `Generate` for its caller to handle (not silently swallowed — that degradation is `MessagePreviewService.Process`'s job, exercised for real in the next section) — then the real `/imageproxy` endpoint served by an actual loopback ASP.NET Core host: a valid signed request is decoded and re-encoded, a tampered path is rejected, and a request validly signed for a host that was never on the allowlist is still rejected (proving the endpoint re-checks the host itself).
3. **The real worker loop** against a disposable, uniquely named SQL Server LocalDB database. Rather than hand-fabricating `dbo.users`/`dbo.guilds`/`dbo.messages` rows (which would risk silently drifting from the real schema), this launches the actual built combined host, registers a real account, creates a real guild/channel/message over HTTP — then points a second, directly constructed `MessagePreviewService` (same assembly, `InternalsVisibleTo`) with a synthetic HTTP transport at that same database. It asserts: a queued, permitted message is generated, dispatched as `MESSAGE_UPDATE`, and persisted with the expected embed; a second queue of the same, now-cached message produces **no** redundant write or dispatch; revoking `EMBED_LINKS` stops further processing even for an already-cached URL.

One real bug this suite caught and fixed: `PreviewImage.Scale` originally decoded via `SKCodec.GetPixels` into a manually allocated `Bgra8888` bitmap, which could reject a validly-decodable source image depending on its native pixel format. It now uses `SKBitmap.Decode(codec)`, which performs that conversion itself; `ScalePixels` still targets the fixed `Bgra8888`/premultiplied output regardless of the source bitmap's own format.

## Scope and gaps

- Owns only `Previews/**`: `AddSpacebarPreviews`/`MapPreviews`, the `/imageproxy` route, and `MessagePreviewService`. It does not touch Chat's message tables beyond the one optimistic-concurrency `UPDATE` above, does not implement attachment proxying (Media's own CDN already serves this instance's own files directly), and does not implement a cache-eviction job — stale (>24h) `dbo.embed_cache` rows are only superseded lazily, on next access to that same URL, and old duplicate rows are pruned by `PreviewCache.Write` on each fresh write (`DELETE FROM dbo.embed_cache WHERE url=@url` inside the same transaction as the new `INSERT`), not by a background sweep.
- `PreviewGenerator`'s per-site handlers cover upstream's own `EmbedHandlers` map; a site not in that map (and not an Open Graph page) yields no embed, matching upstream.
- IPv6 range classification (`PublicPreviewHttp.PublicAddress`) excludes the well-known non-global ranges; it is not a complete IANA special-purpose registry implementation, but every range exercised in the test matrix above is handled correctly and a reserved/non-public address is never treated as public by omission (the method is a deny-list of *known* non-public ranges within the already-required `2000::/3` global-unicast prefix, plus the standard IPv4 private/reserved ranges).
