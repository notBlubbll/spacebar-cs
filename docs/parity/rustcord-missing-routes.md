# RustCord mining for the 489 missing routes

## Identity

| | |
|---|---|
| Source | <https://github.com/VRonGitHub/RustCord> |
| Commit | `52c59b7f9c3e8fc22393641dd124f5f67534c46b` |
| Clone | shallow, `git clone --depth 1` |
| Local clone | `D:\Users\Administrator\AppData\Local\Temp\opencode\rustcord` |
| Target list | `missing-segwise.json` (489 routes) |
| Prior evidence | `gravecord-missing-matches.json` (174 entries, 108 unique routes) |
| Mined on | 2026-12-10 |

RustCord is a native Rust Discord client (`apps/rustcord`) over its own
`crates/discord` REST client. It is not a Spacebar/Zircord fork.

## Method

* Scanned **308** `.rs`/`.json`/`.toml` files (262 `.rs`) in the clone.
* Extracted every quoted string literal containing `/`, dropped URLs
  (`https://...`), CDN/asset paths and i18n text, then normalized:
  strip `https://host`, strip a leading `api` and `v9`/`v10`, drop
  `?query` and `#fragment`, replace `:param` and `{param}` (and `{}`) with
  `:p`, and compare segment-by-segment with `:p` matching any segment.
* Expanded local `let X = format!("...")` / `const X = "..."` bindings
  within a file (up to 2 levels) so composed paths such as
  `{member}/roles/{role}` are compared as full routes.
* Methods, bodies and response fields were read from the call sites.
  Anything RustCord discards is recorded as **unknown**; nothing is
  inferred or invented.

## Counts

| Metric | Value |
|---|---|
| Missing routes (target) | 489 |
| Route-like Discord literals in RustCord | 306 |
| **Unique missing routes matched** | **7** |
| Evidence entries (some routes have 2 call sites) | 9 |
| New evidence beyond Gravecord | 3 |
| Corroborated by Gravecord | 4 |
| Already-covered routes in Gravecord (of 489) | 108 |

## Per-area match table

| Area | Missing routes in area | Matched by RustCord |
|---|---:|---:|
| users | 129 | 2 |
| guilds | 47 | 1 |
| quests | 18 | 2 |
| entitlements | 3 | 2 |
| channels | 26 | 0 |
| billing | 24 | 0 |
| applications | 16 | 0 |
| age-verification | 14 | 0 |
| store | 12 | 0 |
| conjure | 11 | 0 |
| family-center | 11 | 0 |
| partner-sdk | 9 | 0 |
| oauth2 | 7 | 0 |
| reporting | 7 | 0 |
| all other areas (83) | 155 | 0 |

RustCord covers only 4 of the 97 missing-route areas, and **no channel
route** at all. Most of its REST surface is already implemented by
Zircord, so it is not in the missing set to begin with.

## Match details

### Users / profile

#### 1. `GET /api/users/@me/affinities/v2/users`  (corroboration)

| | |
|---|---|
| RustCord | `apps/rustcord/src/ui/invite.rs:110` |
| RustCord literal | `/users/@me/affinities/v2/users` |
| Method | `GET` |
| Body / query | none |
| Response | `{ "user_affinities": [ { "other_user_id": ..., "communication_probability": <f64> } ] }` (parsed at `invite.rs:117-124`) |
| Gravecord | already covered |

```rust
// apps/rustcord/src/ui/invite.rs:95-125
        self.backend.send(Command::CreateInvite { channel, max_age: m.max_age, max_uses: m.max_uses, temporary: m.temporary });
        self.invite = Some(m);
        // Discord orders the list by who you talk to most (its user affinities).
        self.api_get_once(AFFINITIES, "/users/@me/affinities/v2/users");
    }

    /// Discord's communication probability per user (higher first in the list).
    fn affinities(&self) -> HashMap<Id, f64> {
        let Some(Ok(v)) = self.api_result(AFFINITIES) else { return HashMap::new() };
        v["user_affinities"]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(|a| Some((Id::from_value(&a["other_user_id"])?, a["communication_probability"].as_f64().unwrap_or(0.0))))
            .collect()
    }
```

#### 2. `POST /api/users/@me/connections/:id/%3Aid/refresh`  (new evidence, shape match)

| | |
|---|---|
| RustCord | `apps/rustcord/src/ui/connections.rs:412` |
| RustCord literal | `/users/@me/connections/{kind}/{}/refresh` (the last param is `urlencoding(&id)`) |
| Method | `POST` |
| Body / query | none |
| Response | unknown (result ignored) |
| Gravecord | not covered |

The missing route spells the second parameter as the literal `%3Aid`
(a URL-encoded `:id`), while RustCord interpolates two parameters. Same
endpoint shape; confidence is shape-level, not literal.

```rust
// apps/rustcord/src/ui/connections.rs:397-427
                    ui.horizontal(|ui| {
                        ui.set_height(32.0);
                        ui.add_space(4.0);
                        let stats = meta_lines.iter().rev().cloned().collect::<Vec<_>>().join("    ");
                        ui.label(egui::RichText::new(stats).size(12.0).color(t.text_muted));
                        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                            let b = ui.add(egui::Button::new(egui::RichText::new(crate::i18n::tr("Refresh")).font(crate::style::medium(14.0)).color(t.header_primary)).fill(overlay(0.12)).rounding(8.0).min_size(vec2(60.0, 32.0)));
                            if b.clicked() {
                                self.api("conn:refresh", Method::POST, format!("/users/@me/connections/{kind}/{}/refresh", urlencoding(&id)), None);
                            }
                        });
                    });
```

### Guilds

#### 3. `POST|DELETE /api/guilds/:id/skus/:id`  (corroboration)

| | |
|---|---|
| RustCord | `apps/rustcord/src/ui/boosts.rs:1583` (POST), `:1592` (DELETE) |
| RustCord literal | `/guilds/{gid}/skus/{sku}` |
| Method | `POST` to enable a perk, `DELETE` to disable it |
| Body / query | none |
| Response | unknown (`Ok(_)` only, `boosts_poll` at `:1626`) |
| Gravecord | already covered |

```rust
// apps/rustcord/src/ui/boosts.rs:1573-1596
    fn boost_enable(&mut self, gid: Id, sku: &str) {
        let (Some(c), Some(p)) = (self.boost_ctx(gid), self.guild_pages.boosts.data.as_ref().and_then(|d| d.powerup(sku)).cloned()) else { return };
        if !c.admin || self.guild_pages.boosts.toggling.is_some() {
            return;
        }
        if c.available < p.cost {
            self.guild_pages.boosts.modal = Some((gid, Modal::NeedBoosts(p.sku)));
            return;
        }
        self.api("gp:boost-toggle", Method::POST, format!("/guilds/{gid}/skus/{}", p.sku), None);
        self.guild_pages.boosts.toggling = Some((p.sku, true));
    }

    /// Switch a perk off (after "Disable {perk}?").
    fn boost_disable(&mut self, gid: Id, sku: &str) {
        if !self.store.has_perm(gid, permissions::MANAGE_GUILD) || self.guild_pages.boosts.toggling.is_some() {
            return;
        }
        self.api("gp:boost-toggle", Method::DELETE, format!("/guilds/{gid}/skus/{sku}"), None);
        self.guild_pages.boosts.toggling = Some((sku.to_string(), false));
    }
```

### Quests

#### 4. `POST /api/quests/:id/enroll`  (corroboration)

| | |
|---|---|
| RustCord | `crates/discord/src/http.rs:1044` |
| RustCord literal | `/quests/{quest}/enroll` |
| Method | `POST` |
| Body | `{ "location": 11, "is_targeted": false, "metadata_raw": null, "metadata_sealed": null, "traffic_metadata_raw": null, "traffic_metadata_sealed": <optional token> }` |
| Response | unknown (unit; `?` discards the JSON) |
| Gravecord | already covered |

```rust
// crates/discord/src/http.rs:1035-1047
    /// "Accept Quest", as from the desktop Quests page.
    pub async fn enroll_quest(&self, quest: Id, traffic_sealed: Option<&str>) -> Result<()> {
        let body = json!({
            "location": 11,
            "is_targeted": false,
            "metadata_raw": null,
            "metadata_sealed": null,
            "traffic_metadata_raw": null,
            "traffic_metadata_sealed": traffic_sealed,
        });
        self.request(Method::POST, &format!("/quests/{quest}/enroll"), Some(body)).await?;
        Ok(())
    }
```

#### 5. `POST /api/quests/:id/video-progress`  (corroboration)

| | |
|---|---|
| RustCord | `apps/rustcord/src/ui/store.rs:275` and `:290` |
| RustCord literal | `/quests/{quest}/video-progress` |
| Method | `POST` |
| Body | `{ "timestamp": <seconds watched> }` (`:275`), `{ "timestamp": min(position, target) }` (`:290`) |
| Response | unknown (only errors are surfaced) |
| Gravecord | already covered |

```rust
// apps/rustcord/src/ui/store.rs:273-291
        if let Some(at) = report {
            self.api("qv:progress", reqwest::Method::POST, format!("/quests/{quest}/video-progress"), Some(serde_json::json!({ "timestamp": at })));
            if at >= target {
                self.toast(crate::i18n::tr("Video quest complete! Claim the reward from Quests."), false);
                self.backend.send(Command::FetchQuests);
            }
        }
        ...
        if close {
            // Count what was watched before leaving.
            if !completed && self.quest_video.as_ref().is_some_and(|v| v.report && position > v.reported + 1.0) {
                self.api("qv:progress", reqwest::Method::POST, format!("/quests/{quest}/video-progress"), Some(serde_json::json!({ "timestamp": position.min(target) })));
            }
```

### Entitlements (gift codes) - strongest new material

#### 6. `GET /api/entitlements/gift-codes/:id`  (new evidence)

| | |
|---|---|
| RustCord | `apps/rustcord/src/ui/settings.rs:2169` |
| RustCord literal | `/entitlements/gift-codes/{code}?with_application=false&with_subscription_plan=true` |
| Method | `GET` |
| Query | `with_application=false`, `with_subscription_plan=true` |
| Response fields read | `code`, `redeemed`, `max_uses`, `uses`, `expires_at`, `subscription_plan.name`, `store_listing.sku.name`, `user.global_name`, `user.username` |
| Gravecord | not covered |

```rust
// apps/rustcord/src/ui/settings.rs:2164-2195
        if look_up && !code.is_empty() && !self.demo {
            self.api_results.remove("us:gift-redeem");
            self.api("us:gift-code", reqwest::Method::GET, format!("/entitlements/gift-codes/{code}?with_application=false&with_subscription_plan=true"), None);
        }
        ...
        match found {
            Some(Ok(gift)) if !matches!(self.api_results.get("us:gift-redeem"), Some(Ok(_))) => {
                let what = gift["subscription_plan"]["name"].as_str().or(gift["store_listing"]["sku"]["name"].as_str()).unwrap_or(crate::i18n::tr("A gift")).to_string();
                let used = gift["redeemed"].as_bool() == Some(true) || (gift["max_uses"].as_u64().is_some_and(|m| m > 0 && gift["uses"].as_u64().unwrap_or(0) >= m));
                let expired = gift["expires_at"].as_str().and_then(|e| chrono::DateTime::parse_from_rfc3339(e).ok()).is_some_and(|e| e < chrono::Utc::now());
                let from = gift["user"]["global_name"].as_str().or(gift["user"]["username"].as_str()).map(|u| crate::i18n::trf("From {u}", &[("u", &u)])).unwrap_or_default();
                let gift_code = gift["code"].as_str().unwrap_or("").to_string();
```

#### 7. `POST /api/entitlements/gift-codes/:id/redeem`  (new evidence)

| | |
|---|---|
| RustCord | `apps/rustcord/src/ui/settings.rs:2218` |
| RustCord literal | `/entitlements/gift-codes/{gift_code}/redeem` |
| Method | `POST` |
| Body | `{ "channel_id": null, "payment_source_id": null }` |
| Response | unknown (success/error only) |
| Gravecord | not covered |

```rust
// apps/rustcord/src/ui/settings.rs:2215-2220
                if redeem && !gift_code.is_empty() {
                    self.api("us:gift-redeem", reqwest::Method::POST, format!("/entitlements/gift-codes/{gift_code}/redeem"), Some(json!({ "channel_id": null, "payment_source_id": null })));
                }
```

## Strongest new findings

1. **`GET /entitlements/gift-codes/:code`** (`settings.rs:2169`) - the only
   new match with a real response contract: the fields listed above are
   actually read by RustCord, so a Zircord implementation has a concrete
   shape to return.
2. **`POST /entitlements/gift-codes/:code/redeem`** (`settings.rs:2218`) -
   new, with an explicit body (`channel_id`, `payment_source_id`).
3. **`POST /users/@me/connections/{kind}/{id}/refresh`**
   (`connections.rs:412`) - new by shape; the missing-list entry encodes the
   parameter as `%3Aid`, so treat the exact path spelling as unconfirmed.

The remaining 4 matches (`guilds/:id/skus/:id`, `quests/:id/enroll`,
`quests/:id/video-progress`, `users/@me/affinities/v2/users`) only
corroborate what Gravecord already provides.

## Implementation priorities

1. `GET /api/entitlements/gift-codes/:id` - `apps/rustcord/src/ui/settings.rs:2169`
   (query flags + response fields above).
2. `POST /api/entitlements/gift-codes/:id/redeem` - `apps/rustcord/src/ui/settings.rs:2218`
   (body `channel_id`, `payment_source_id`).
3. `POST /api/users/@me/connections/:id/%3Aid/refresh` - `apps/rustcord/src/ui/connections.rs:412`
   (verify the exact path spelling first).
4. For the corroborated routes, reuse Gravecord's contracts; RustCord adds
   only the request bodies noted above (`quests/:id/enroll`,
   `quests/:id/video-progress`).

## Limits

* RustCord is a Discord client with a normal, already-served REST surface;
  most of its routes are not in the missing list. It does not exercise the
  missing platform areas (age-verification, applications, billing, partner
  SDK, family center, conjure, ...).
* No channel route matched, so this source adds nothing to the
  channel-profile/channel-extras work.
* RustCord discards most response bodies, so response types are unknown
  except for the affinities and gift-code lookups.