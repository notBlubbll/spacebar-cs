# Serein route mining against the 489 missing Spacebar routes

## Identity

| Field | Value |
|---|---|
| Project | Serein - Rust native Discord client (ViceVerse-cz) |
| Repository | https://github.com/ViceVerse-cz/Serein |
| Commit | `41b857bd197cb3079d63a5b47f620d285cde8907` (shallow clone) |
| Local clone | `D:\Users\Administrator\AppData\Local\Temp\opencode\serein` |
| Compared against | `missing-segwise.json` - 489 missing routes |
| Prior evidence | `gravecord-missing-matches.json` (174 routes) |

## Method

1. Shallow-cloned Serein and recorded the commit SHA above.
2. Extracted every double-quoted string literal from `.rs` files (and route mentions from `.md`; `.json`/`.toml` contain no REST route strings, verified with ripgrep).
3. Kept only path-like strings whose first segment is a Discord resource (or `/api`), then normalized: drop scheme/host and `/api/vN`; `{param}`, `:param`, `{}` and numeric test IDs become wildcards; query strings ignored; case-insensitive.
4. Compared each normalized Serein path with the 489 normalized missing routes (exact segment-for-segment equality), then separately applied a parent-prefix rule (Serein path is a strict prefix sharing at least two static segments and at most two extra segments).
5. Checked each hit against `gravecord-missing-matches.json` for corroboration vs new evidence.

No method, body or response shape is inferred where the source does not show it; those fields are marked unknown.

## Counts

| Metric | Count |
|---|---|
| Missing routes compared | 489 |
| Exact normalized matches | 2 |
| Exact matches that are real REST routes | 0 |
| Exact matches that are CDN asset URLs | 2 |
| Exact code sites | 4 |
| Curated parent-prefix relations | 9 |
| ...already covered by Gravecord | 3 |
| ...new evidence | 6 |

**Headline:** Serein's implemented REST surface barely intersects the 489 missing routes. There are **zero exact REST route matches**. The only exact normalized matches are **CDN asset-URL builders** for guild member avatars and banners. The useful signal is adjacency: where Serein already owns the parent resource, a missing subroute is cheap to add.

## Per-area overlap

| Area | Missing routes | With Serein evidence |
|---|---:|---:|
| users | 129 | 3 |
| guilds | 47 | 6 |
| channels | 26 | 0 |
| billing | 24 | 0 |
| quests | 18 | 0 |
| applications | 16 | 0 |
| age-verification | 14 | 0 |
| store | 12 | 0 |
| conjure | 11 | 0 |
| family-center | 11 | 0 |
| partner-sdk | 9 | 0 |
| oauth2 | 7 | 0 |
| reporting | 7 | 0 |
| auth | 6 | 1 |
| conference-mode | 6 | 0 |
| consoles | 6 | 0 |

Areas not listed had no exact or curated adjacent evidence. The missing set is dominated by `users` (129), `guilds` (47), `channels` (26), `billing` (24), `quests` (18) and `applications` (16).

## Exact normalized matches (2 routes, 4 code sites)

All are CDN URLs (`cdn.discordapp.com`), **not** REST API calls; they do not implement the missing API route. They establish the asset URL shape and hash/extension handling.

| Missing route | Serein file:line | Route string | Method | Request fields | Response | Gravecord |
|---|---|---|---|---|---|---|
| `/api/guilds/:id/users/:id/avatars/:id.:id` | `apps\desktop\src\avatars.rs:806` | `/guilds/{guild}/users/{user}/avatars/{hash}.{ext}` | none (CDN) | query size=128 | image bytes | **no (new)** |
| `/api/guilds/:id/users/:id/banners/:id.:id` | `apps\desktop\src\avatars.rs:794` | `/guilds/{guild}/users/{user}/banners/{hash}.{ext}` | none (CDN) | query size=512 | image bytes | **no (new)** |

#### `apps\desktop\src\avatars.rs:806`

```rust
  791| 		let ext = if hash.starts_with("a_") { "gif" } else { "png" };
  792| 		return model::valid_avatar_hash(hash).then(|| {
  793| 			format!(
  794| 				"https://cdn.discordapp.com/guilds/{guild}/users/{user}/banners/{hash}.{ext}?size=512"
  795| 			)
  796| 		});
  797| 	}
  798| 	if let Some(value) = key.strip_prefix("member-avatar-") {
  799| 		let (guild, value) = value.split_once('-')?;
  800| 		let (user, hash) = value.split_once('-')?;
  801| 		let guild: Id = guild.parse().ok()?;
  802| 		let user: Id = user.parse().ok()?;
  803| 		let ext = if hash.starts_with("a_") { "gif" } else { "png" };
  804| 		return model::valid_avatar_hash(hash).then(|| {
  805| 			format!(
  806| 				"https://cdn.discordapp.com/guilds/{guild}/users/{user}/avatars/{hash}.{ext}?size=128"
  807| 			)
  808| 		});
  809| 	}
  810| 	if let Some(source) = key.strip_prefix("anim:") {
  811| 		return (model::valid_gif_preview(source)
  812| 			&& (source.ends_with(".gif") || source.ends_with(".webp")))
  813| 		.then(|| source.to_owned());
  814| 	}
  815| 	if let Some(source) = key.strip_prefix("embed:") {
  816| 		return embed_url(source, ui::EMBED_EDGE);
  817| 	}
  818| 	// Provider previews arrive only inside a service GIF result; the address is used verbatim.
  819| 	if let Some(source) = key.strip_prefix("gif:") {
  820| 		return model::valid_gif_preview(source).then(|| source.to_owned());
  821| 	}
```

#### `crates\ui\src\profiles.rs:4216`

```rust
 4201| 			}
 4202| 			if response.clicked() && !pointer_on_presence && !image_avatar {
 4203| 				expand = true;
 4204| 			} else if response.clicked() && !pointer_on_presence {
 4205| 				const AVATAR_VIEW_EDGE: u32 = 2048;
 4206| 				let mut url = data.map_or(user, |data| &data.user).avatar_url();
 4207| 				if let Some(data) = data
 4208| 					&& let Some(member) = data.guild.as_ref()
 4209| 					&& let Some(hash) = member
 4210| 						.avatar
 4211| 						.as_deref()
 4212| 						.filter(|hash| model::valid_avatar_hash(hash))
 4213| 				{
 4214| 					let ext = if hash.starts_with("a_") { "gif" } else { "png" };
 4215| 					url = format!(
 4216| 						"https://cdn.discordapp.com/guilds/{}/users/{}/avatars/{hash}.{ext}?size=128",
 4217| 						member.guild, data.user.id
 4218| 					);
 4219| 				}
 4220| 				let grid = if url.contains("size=128") {
 4221| 					url = url.replace("size=128", &format!("size={AVATAR_VIEW_EDGE}"));
 4222| 					crate::attachments::PixelGrid::Declared
 4223| 				} else {
 4224| 					crate::attachments::PixelGrid::Decoded
 4225| 				};
 4226| 				action = Some(Action::Avatar {
 4227| 					media: model::EmbedMedia {
 4228| 						url: Some(url),
 4229| 						width: AVATAR_VIEW_EDGE,
 4230| 						height: AVATAR_VIEW_EDGE,
 4231| 						..Default::default()
```

#### `apps\desktop\src\avatars.rs:794`

```rust
  779| 	if let Some(value) = key.strip_prefix("banner-") {
  780| 		let (id, hash) = value.split_once('-')?;
  781| 		let id: Id = id.parse().ok()?;
  782| 		let ext = if hash.starts_with("a_") { "gif" } else { "png" };
  783| 		return model::valid_avatar_hash(hash)
  784| 			.then(|| format!("https://cdn.discordapp.com/banners/{id}/{hash}.{ext}?size=512"));
  785| 	}
  786| 	if let Some(value) = key.strip_prefix("member-banner-") {
  787| 		let (guild, value) = value.split_once('-')?;
  788| 		let (user, hash) = value.split_once('-')?;
  789| 		let guild: Id = guild.parse().ok()?;
  790| 		let user: Id = user.parse().ok()?;
  791| 		let ext = if hash.starts_with("a_") { "gif" } else { "png" };
  792| 		return model::valid_avatar_hash(hash).then(|| {
  793| 			format!(
  794| 				"https://cdn.discordapp.com/guilds/{guild}/users/{user}/banners/{hash}.{ext}?size=512"
  795| 			)
  796| 		});
  797| 	}
  798| 	if let Some(value) = key.strip_prefix("member-avatar-") {
  799| 		let (guild, value) = value.split_once('-')?;
  800| 		let (user, hash) = value.split_once('-')?;
  801| 		let guild: Id = guild.parse().ok()?;
  802| 		let user: Id = user.parse().ok()?;
  803| 		let ext = if hash.starts_with("a_") { "gif" } else { "png" };
  804| 		return model::valid_avatar_hash(hash).then(|| {
  805| 			format!(
  806| 				"https://cdn.discordapp.com/guilds/{guild}/users/{user}/avatars/{hash}.{ext}?size=128"
  807| 			)
  808| 		});
  809| 	}
```

#### `crates\model\src\profile.rs:607`

```rust
  592| 				"member-banner-{}-{}-{hash}",
  593| 				guild.guild, self.user.id
  594| 			));
  595| 		}
  596| 		self.banner
  597| 			.as_deref()
  598| 			.filter(|h| valid_avatar_hash(h))
  599| 			.map(|h| format!("banner-{}-{h}", self.user.id))
  600| 	}
  601| 	pub fn banner_url(&self) -> Option<String> {
  602| 		if let Some(guild) = &self.guild
  603| 			&& let Some(hash) = guild.banner.as_deref().filter(|h| valid_avatar_hash(h))
  604| 		{
  605| 			let ext = if hash.starts_with("a_") { "gif" } else { "png" };
  606| 			return Some(format!(
  607| 				"https://cdn.discordapp.com/guilds/{}/users/{}/banners/{hash}.{ext}?size=2048",
  608| 				guild.guild, self.user.id
  609| 			));
  610| 		}
  611| 		self.banner
  612| 			.as_deref()
  613| 			.filter(|h| valid_avatar_hash(h))
  614| 			.map(|h| {
  615| 				let ext = if h.starts_with("a_") { "gif" } else { "png" };
  616| 				format!(
  617| 					"https://cdn.discordapp.com/banners/{}/{h}.{ext}?size=2048",
  618| 					self.user.id
  619| 				)
  620| 			})
  621| 	}
  622| 	pub fn avatar_key(&self) -> String {
```

## Adjacent (parent-prefix) matches

| Missing route | Serein file:line | Serein route | Method | Confidence | Gravecord |
|---|---|---|---|---|---|
| `/api/users/@me/channels/group-dm-shell` | `crates\discord-api\src\user_actions.rs:23` | `/users/@me/channels` | POST | medium | **new** |
| `/api/users/@me/badges/:id/acknowledge` | `crates\discord-api\src\badges.rs:55` | `/users/@me/badges` | GET (catalog_path; PATCH belongs to /users/@me/badges/settings at line 43) | medium | **new** |
| `/api/users/@me/guilds/:id/member/ack-dm-upsell-settings` | `crates\discord-api\src\server_actions.rs:185` | `/users/@me/guilds/{guild}` | DELETE | weak | corroboration |
| `/api/guilds/:id/integrations/:id/sync` | `crates\discord-api\src\server_integrations.rs:202` | `/guilds/{guild}/integrations/{integration}` | DELETE | medium | **new** |
| `/api/guilds/:id/onboarding/allowed-applications` | `crates\discord-api\src\onboarding.rs:42` | `/guilds/{guild}/onboarding` | GET (optional_form read) | medium | **new** |
| `/api/guilds/:id/roles/:id/connections/assign` | `crates\discord-api\src\server_roles.rs:93` | `/guilds/{guild}/roles` | POST | medium | **new** |
| `/api/guilds/:id/roles/:id/connections/eligibility` | `crates\discord-api\src\server_roles.rs:93` | `/guilds/{guild}/roles` | POST | medium | corroboration |
| `/api/guilds/:id/roles/:id/connections/unassign` | `crates\discord-api\src\server_roles.rs:121` | `/guilds/{guild}/roles/{id}` | PATCH|DELETE | medium | corroboration |
| `/api/auth/login/generated-user/:id` | `crates\discord-api\src\login.rs:378` | `/auth/login` | POST | medium | **new** |

#### `crates\discord-api\src\user_actions.rs:23`

```rust
    8| 	pub(super) async fn open_dm(
    9| 		&self,
   10| 		user: model::Id,
   11| 		captcha: Option<&client_core::captcha::Retry>,
   12| 		challenge: Option<&mut Option<client_core::captcha::Challenge>>,
   13| 	) -> Result<model::Channel, Failure> {
   14| 		if user.0 == 0
   15| 			|| captcha.is_some_and(|retry| {
   16| 				!retry.matches_target(&client_core::captcha::Target::Direct { user })
   17| 			}) {
   18| 			return Err(Failure::Protocol);
   19| 		}
   20| 		let bytes = self
   21| 			.request_with_captcha(
   22| 				Method::POST,
   23| 				"/users/@me/channels",
   24| 				Some(json!({"recipient_id": user})),
   25| 				64 * 1024,
   26| 				captcha,
   27| 				challenge,
   28| 			)
   29| 			.await
   30| 			.map_err(|failure| {
   31| 				if failure == Failure::Capacity {
   32| 					Failure::Ambiguous
   33| 				} else {
   34| 					failure
   35| 				}
   36| 			})?;
   37| 		let channel: discord_protocol::ChannelDto =
   38| 			discord_protocol::decode(&bytes).map_err(|_| Failure::Ambiguous)?;
```

#### `crates\discord-api\src\user_actions.rs:66`

```rust
   51| 	pub(super) async fn create_group(
   52| 		&self,
   53| 		recipients: &[model::Id],
   54| 	) -> Result<model::Channel, Failure> {
   55| 		let mut people = recipients.to_vec();
   56| 		people.sort_unstable_by_key(|id| id.0);
   57| 		people.dedup();
   58| 		if !(2..=client_core::user_actions::MAX_GROUP_RECIPIENTS).contains(&people.len())
   59| 			|| people.iter().any(|id| id.0 == 0)
   60| 		{
   61| 			return Err(Failure::Protocol);
   62| 		}
   63| 		let bytes = self
   64| 			.request_limited(
   65| 				Method::POST,
   66| 				"/users/@me/channels",
   67| 				Some(json!({"recipients": people})),
   68| 				64 * 1024,
   69| 			)
   70| 			.await
   71| 			.map_err(|failure| {
   72| 				if failure == Failure::Capacity {
   73| 					Failure::Ambiguous
   74| 				} else {
   75| 					failure
   76| 				}
   77| 			})?;
   78| 		let channel: discord_protocol::ChannelDto =
   79| 			discord_protocol::decode(&bytes).map_err(|_| Failure::Ambiguous)?;
   80| 		let channel = channel.into_model();
   81| 		let named = channel
```

#### `crates\discord-api\src\restrictions.rs:25`

```rust
   10| };
   11| use tokio::time::Instant;
   12| use wreq::Method;
   13| 
   14| pub(crate) const OPENING_TOO_FAST: &str =
   15| 	"Discord says you are opening DMs too fast; wait a while before opening another";
   16| pub(crate) const NOT_MESSAGEABLE: &str =
   17| 	"This person is not accepting messages from you; nothing was sent";
   18| 
   19| /// 40003 without a usable `retry_after`. A local, conservative choice; Discord documents none.
   20| const OPENING_HOLD: Duration = Duration::from_secs(10 * 60);
   21| /// The longest hold a service-supplied `retry_after` may start.
   22| const MAX_OPENING_HOLD: Duration = Duration::from_secs(60 * 60);
   23| const MAX_HELD_ROUTES: usize = 16;
   24| const MAX_UNREACHABLE: usize = 64;
   25| const OPEN_DM: &str = "/users/@me/channels";
   26| 
   27| #[derive(Default)]
   28| pub(crate) struct Restrictions {
   29| 	account: Option<Failure>,
   30| 	/// Route class, the instant it frees, and the reason shown meanwhile.
   31| 	held: Vec<(u64, Instant, &'static str)>,
   32| 	/// Conversations that answered 50007, oldest first.
   33| 	unreachable: VecDeque<model::Id>,
   34| }
   35| 
   36| /// One class of write: the method and the route with every id replaced.
   37| fn route(method: &Method, path: &str) -> u64 {
   38| 	let mut hasher = std::collections::hash_map::DefaultHasher::new();
   39| 	method.hash(&mut hasher);
   40| 	let path = path.split_once('?').map_or(path, |(path, _)| path);
```

#### `crates\discord-api\src\badges.rs:55`

```rust
   40| 		let body = badges::encode_settings(&settings).map_err(|_| Failure::Protocol)?;
   41| 		self.request_limited(
   42| 			Method::PATCH,
   43| 			"/users/@me/badges/settings",
   44| 			Some(body),
   45| 			64 * 1024,
   46| 		)
   47| 		.await?;
   48| 		Ok(settings)
   49| 	}
   50| }
   51| 
   52| /// The official client reads the account's own catalog through `@me`.
   53| fn catalog_path(user: Id, own: bool) -> String {
   54| 	if own {
   55| 		"/users/@me/badges".into()
   56| 	} else {
   57| 		format!("/users/{user}/badges")
   58| 	}
   59| }
   60| 
```

#### `crates\discord-api\src\server_actions.rs:185`

```rust
  170| 			// Unofficial normal-user route; deletion is owner-only and attempted once.
  171| 			Action::Delete(guild) => self
  172| 				.request_limited(Method::DELETE, &format!("/guilds/{guild}"), None, 64 * 1024)
  173| 				.await
  174| 				.map_err(write_failure)
  175| 				.and_then(|body| {
  176| 					if body.is_empty() {
  177| 						Ok(None)
  178| 					} else {
  179| 						Err(Failure::Ambiguous)
  180| 					}
  181| 				}),
  182| 			Action::Leave(guild) => self
  183| 				.request_limited(
  184| 					Method::DELETE,
  185| 					&format!("/users/@me/guilds/{guild}"),
  186| 					None,
  187| 					64 * 1024,
  188| 				)
  189| 				.await
  190| 				.map_err(write_failure)
  191| 				.and_then(|body| {
  192| 					if body.is_empty() {
  193| 						Ok(None)
  194| 					} else {
  195| 						Err(Failure::Ambiguous)
  196| 					}
  197| 				}),
  198| 			Action::CreateInvite {
  199| 				guild,
  200| 				channel,
```

## Strongest new findings

1. **Member avatar/banner asset pipeline exists; the REST route does not.** `apps/desktop/src/avatars.rs:794`/`:806`, `crates/model/src/profile.rs:607` and `crates/ui/src/profiles.rs:4216` build `/guilds/{guild}/users/{user}/{avatars|banners}/{hash}.{ext}` URLs with `a_` -> `gif` else `png` and `size` 128/512/2048. If Spacebar serves those REST routes, the expected response is image bytes and Serein can already consume it.
2. **DM/group-DM creation is implemented at the parent route.** `crates/discord-api/src/user_actions.rs:23` (POST `/users/@me/channels`, `{"recipient_id": ...}`) and `:66` (POST, `{"recipients": [...]}`), with restriction bookkeeping at `crates/discord-api/src/restrictions.rs:25`.
3. **Badge catalog exists; acknowledgement does not.** `crates/discord-api/src/badges.rs:55` (`GET /users/@me/badges`) and `:43` (`PATCH /users/@me/badges/settings`), but `/api/users/@me/badges/:id/acknowledge` is missing.

## Implementation priorities (core profile / guild / channel first)

| # | Missing route | Serein foundation | Why |
|---|---|---|---|
| 1 | `/api/guilds/:id/users/:id/avatars/:id.:id` | `apps/desktop/src/avatars.rs:806`, `crates/ui/src/profiles.rs:4216` | URL + hash validation already exist; only the REST/bytes endpoint is absent |
| 2 | `/api/guilds/:id/users/:id/banners/:id.:id` | `apps/desktop/src/avatars.rs:794`, `crates/model/src/profile.rs:607` | Same for banners |
| 3 | `/api/users/@me/channels/group-dm-shell` | `crates/discord-api/src/user_actions.rs:23,66` | Parent POST implemented for single and multi recipient |
| 4 | `/api/guilds/:id/roles/:id/connections/{assign,eligibility,unassign}` | `crates/discord-api/src/server_roles.rs:93,121` | Role create/edit/delete exist; connection subroutes do not |
| 5 | `/api/guilds/:id/integrations/:id/sync` | `crates/discord-api/src/server_integrations.rs:202` | Integration delete/read exist; sync does not |
| 6 | `/api/guilds/:id/onboarding/allowed-applications` | `crates/discord-api/src/onboarding.rs:42` | Onboarding read/submit exist |
| 7 | `/api/users/@me/badges/:id/acknowledge` | `crates/discord-api/src/badges.rs:55` | Badge catalog/settings exist |
| 8 | `/api/auth/login/generated-user/:id` | `crates/discord-api/src/login.rs:378` | POST `/auth/login` exists |

## Limits

- Serein is a native user client, not a bot server. Many missing routes are billing, quests, store, application-directory or internal experiment endpoints a client never calls; low overlap is expected and is not evidence that Serein is incomplete.
- Prefix relations are adjacency, not implementation. They carry a confidence label and never claim a method or body for the missing subroute.
- Only string literals were mined. Routes assembled from constants or non-literal joins would not appear; `format!` strings and `{param}` segments were included.
- `gravecord-missing-matches.json` covers 174 routes; "new" means absent there, not absent everywhere.
