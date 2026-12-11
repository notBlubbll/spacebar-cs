# Gravecord expectations for missing routes

Source: [`LoreanXavier/gravecord`](https://github.com/LoreanXavier/gravecord) `main` (native Rust Discord client).
Matched against `spacebarchat/missing-routes` after subtracting the native route table.
The excerpts show the client route, method and body/response usage around the call site.

## users (41)

### /api/users/@me/affinities/v2/users

- Gravecord: `app\src\ui\plugin_hooks\implicit_relationships.rs:41`
- Route string: `/users/@me/affinities/v2/users`

```rust
24: }
25: 
26: pub(in crate::ui) fn on() -> bool {
27:     !plugins::bypassed() && plugins::with(read_in).is_some()
28: }
29: 
30: impl Root {
31:     pub(in crate::ui) fn implicit_relationships_ensure_fetched(&self) {
32:         if !on() {
33:             return;
34:         }
35:         if self.active_now.affinity_rows().is_some() {
36:             return;
37:         }
38:         if !FETCH_SENT.with(|c| c.replace(true)) {
39:             let _ = self.requests.send(Request::Fetch {
40:                 key: super::super::active_now::AFFINITIES.to_owned(),
41:                 route: "/users/@me/affinities/v2/users".to_owned(),
42:             });
43:         }
44:     }
45: 
46:     pub(in crate::ui) fn implicit_relationships_rows(&self) -> Vec<(User, u64)> {
47:         let Some(sort_by_affinity) = (!plugins::bypassed())
48:             .then(|| plugins::with(read_in))
49:             .flatten()
50:         else {
51:             return Vec::new();
52:         };
53:         let me = self.stores.current_user.as_ref().map(|u| u.id);
54:         let rows = self.active_now.affinity_rows().unwrap_or_default();
55:         let mut list: Vec<(u32, f64, User)> = rows
56:             .iter()
57:             .filter_map(|row| {
58:                 let uid = row["other_user_id"]
59:                     .as_str()
60:                     .and_then(|s| s.parse::<dc_state::Id>().ok())
61:                     .or_else(|| row["other_user_id"].as_u64())?;
62:                 if Some(uid) == me || self.stores.relationships.contains_key(&uid) {
63:                     return None;
64:                 }
65:                 let user = self.stores.users.get(&uid)?.clone();
66:                 if user.bot {
67:                     return None;
68:                 }
69:                 let rank = row["communication_rank"].as_u64().unwrap_or(9999) as u32;
```

### /api/users/@me/video-filters/assets

- Gravecord: `app\src\ui\settings\voice_camera\background.rs:67`
- Route string: `/users/@me/video-filters/assets`

```rust
50: use std::sync::Arc;
51: use std::time::Duration;
52: 
53: /// Where the choice is mirrored on this machine, for a run whose account settings have not arrived: the synced
54: /// setting's own name, in the official option's shape.
55: pub(in crate::ui) const STORED: &str = "voiceAndVideo.videoBackgroundFilterDesktop";
56: /// The hotspots already seen (`ANIMATED_VIDEO_BG_*_NEW`), so their NEW badges stay away.
57: const STORED_SEEN: &str = "voiceAndVideo.backgroundHotspotsSeen";
58: 
59: /// `G9` of module 577718: the largest custom file.
60: const MAX_FILE_BYTES: u64 = 0x00a0_0000;
61: /// `maxCustomBackgrounds` of module 717359.
62: const MAX_CUSTOM: usize = 25;
63: /// The extensions of the upload's filter (`et` in module 717359).
64: const EXTENSIONS: [&str; 5] = ["jpg", "jpeg", "png", "gif", "mp4"];
65: 
66: /// `VIDEO_FILTER_ASSETS` and `VIDEO_FILTER_ASSET(id)` of `ENDPOINTS.md`.
67: const ASSETS_ROUTE: &str = "/users/@me/video-filters/assets";
68: /// `BACKGROUND` of `yZ` (module 577718), the only asset type the grid lists.
69: const TYPE_BACKGROUND: u64 = 0;
70: /// `FREQUENT_USER_ACTION` of module 355097: how long `_C`'s settings write waits (`markDirty`, module 594061).
71: pub(in crate::ui) const SAVE_DELAY: Duration = Duration::from_secs(10);
72: 
73: /// Keys of the answers `video_background_fetched` takes.
74: const KEY_PREFIX: &str = "video-background:";
75: const ASSETS_KEY: &str = "video-background:assets";
76: const UPLOAD_KEY: &str = "video-background:upload:";
77: const DELETE_KEY: &str = "video-background:delete:";
78: const LAST_USED_KEY: &str = "video-background:last-used";
79: 
80: /// The Blur tile's picture (`backgroundOptionBlurBackground_imJCJi`), drawn through `filter: blur(14px)`.
81: const BLUR_ART: &str = "https://cdn.discordapp.com/assets/content/9b1bb92a5685e3f1d67378826197687bb24f8cf1319a4ab2375fbc8a3fb7d0fe.png";
82: const BLUR_ART_KEY: &str = "video-background:blur-art";
83: const BLUR_RADIUS: f32 = 14.;
84: /// The upsell modal's art (`artURL` of module 647098).
85: const UPSELL_ART: &str = "https://cdn.discordapp.com/assets/content/2d563ce5f261ca4793e70ca87ccd10fd2b224ba302a5cd36414a5e4b4a374725.svg";
86: const UPSELL_ART_KEY: &str = "video-background:upsell-art";
87: 
88: /// The settings page's measured tile: 162x94.125 in a 696px grid.
89: const TILE_RATIO: f32 = 94.125 / 162.;
90: /// `minmax(132px, 1fr)` and `gap: var(--space-16)`.
91: const TILE_MIN: f32 = 132.;
92: const GAP: f32 = 16.;
93: 
94: const CDN: &str = "https://cdn.discordapp.com/assets/content/";
95: /// `window.GLOBAL_ENV.CDN_HOST` of the desktop build.
```

### /api/users/@me/entitlements/gift-codes/:id

- Gravecord: `app\src\ui\settings\gift_inventory_page.rs:512`
- Route string: `/users/@me/entitlements/gift-codes/{code_revoke}`

```rust
495:                                             .flex()
496:                                             .items_center()
497:                                             .text_size(px(12.))
498:                                             .font_weight(FontWeight(600.))
499:                                             .text_color(color(
500:                                                 "--control-critical-secondary-text-default",
501:                                             ))
502:                                             .child(dc_intl::tr("Revoke"))
503:                                             .on_click(cx.listener(move |this, _, _, cx| {
504:                                                 let _ = this.requests.send(Request::Rest {
505:                                                     key: Some(format!(
506:                                                         "{}{}",
507:                                                         crate::ui::nitro::GIFT_CODE_REVOKE_PREFIX,
508:                                                         code_revoke
509:                                                     )),
510:                                                     method: reqwest::Method::DELETE,
511:                                                     route: format!(
512:                                                         "/users/@me/entitlements/gift-codes/{code_revoke}"
513:                                                     ),
514:                                                     body: None,
515:                                                 });
516:                                                 cx.notify();
517:                                             })),
518:                                     )
519:                             }),
520:                     ),
521:             );
522:         }
523: 
524:         for (idx, promo) in promos.into_iter().enumerate() {
525:             let promo_id = promo["id"].as_str().unwrap_or_default().to_owned();
526:             if promo_id.is_empty() {
527:                 continue;
528:             }
529:             let promo_title = promo["outbound_title"]
530:                 .as_str()
531:                 .filter(|s| !s.is_empty())
532:                 .unwrap_or("Partner Reward")
533:                 .to_owned();
534:             let promo_body = promo["outbound_redemption_modal_body"]
535:                 .as_str()
536:                 .filter(|s| !s.is_empty())
537:                 .unwrap_or("Claim your Nitro partner promotion reward.")
538:                 .to_owned();
539:             let promo_url = promo["outbound_redemption_url_format"]
540:                 .as_str()
```

### /api/users/@me/billing/subscriptions/:id/eligible-users

- Gravecord: `app\src\ui\settings\nitro_mgmt.rs:337`
- Route string: `/users/@me/billing/subscriptions/{sub_id}/eligible-users?index={index}`

```rust
320: }
321: 
322: /// Per-recipient outcome row in module 307399 Step 2 expressive result screen.
323: #[derive(Clone, Debug, PartialEq, Eq)]
324: pub(in crate::ui) struct SquadInviteOutcome {
325:     pub user_id: String,
326:     pub name: String,
327:     pub is_success: bool,
328: }
329: 
330: /// Builds `GET /users/@me/billing/subscriptions/{sub_id}/eligible-users` (`470147.EQ`, module 307399).
331: pub(in crate::ui) fn squad_eligible_users_request(
332:     sub_id: &str,
333:     index: usize,
334:     query: &str,
335: ) -> Request {
336:     let route = if query.trim().is_empty() {
337:         format!("/users/@me/billing/subscriptions/{sub_id}/eligible-users?index={index}")
338:     } else {
339:         format!(
340:             "/users/@me/billing/subscriptions/{sub_id}/eligible-users?index={index}&query={}",
341:             query.trim()
342:         )
343:     };
344:     Request::Rest {
345:         key: Some(format!("billing:squad-eligible:{sub_id}:{index}")),
346:         method: reqwest::Method::GET,
347:         route,
348:         body: None,
349:     }
350: }
351: 
352: /// Builds `POST /users/@me/billing/subscriptions/{sub_id}/invites` (`470147.n2`, module 307399).
353: pub(in crate::ui) fn squad_send_invites_request(sub_id: &str, user_ids: &[String]) -> Request {
354:     Request::Rest {
355:         key: Some(format!("billing:squad-send-invites:{sub_id}")),
356:         method: reqwest::Method::POST,
357:         route: format!("/users/@me/billing/subscriptions/{sub_id}/invites"),
358:         body: Some(json!({ "user_ids": user_ids })),
359:     }
360: }
361: 
362: /// Official error code `88001.Hy.BILLING_SUBSCRIPTION_GROUP_INVITE_ALREADY_ACCEPTED` (module 115225).
363: pub(in crate::ui) const SQUAD_INVITE_ALREADY_ACCEPTED_CODE: u64 = 100_125;
364: 
365: /// Builds `DELETE /users/@me/billing/subscriptions/{sub_id}/members/{invited_user_id}/invite` (`470147.kE`, module 115225).
```

### /api/users/@me/billing/subscriptions/:id/invites

- Gravecord: `app\src\ui\settings\nitro_mgmt.rs:357`
- Route string: `/users/@me/billing/subscriptions/{sub_id}/invites`

```rust
340:             "/users/@me/billing/subscriptions/{sub_id}/eligible-users?index={index}&query={}",
341:             query.trim()
342:         )
343:     };
344:     Request::Rest {
345:         key: Some(format!("billing:squad-eligible:{sub_id}:{index}")),
346:         method: reqwest::Method::GET,
347:         route,
348:         body: None,
349:     }
350: }
351: 
352: /// Builds `POST /users/@me/billing/subscriptions/{sub_id}/invites` (`470147.n2`, module 307399).
353: pub(in crate::ui) fn squad_send_invites_request(sub_id: &str, user_ids: &[String]) -> Request {
354:     Request::Rest {
355:         key: Some(format!("billing:squad-send-invites:{sub_id}")),
356:         method: reqwest::Method::POST,
357:         route: format!("/users/@me/billing/subscriptions/{sub_id}/invites"),
358:         body: Some(json!({ "user_ids": user_ids })),
359:     }
360: }
361: 
362: /// Official error code `88001.Hy.BILLING_SUBSCRIPTION_GROUP_INVITE_ALREADY_ACCEPTED` (module 115225).
363: pub(in crate::ui) const SQUAD_INVITE_ALREADY_ACCEPTED_CODE: u64 = 100_125;
364: 
365: /// Builds `DELETE /users/@me/billing/subscriptions/{sub_id}/members/{invited_user_id}/invite` (`470147.kE`, module 115225).
366: pub(in crate::ui) fn cancel_squad_invite_request(sub_id: &str, invited_user_id: &str) -> Request {
367:     Request::Rest {
368:         key: Some(format!(
369:             "billing:squad-cancel-invite:{sub_id}:{invited_user_id}"
370:         )),
371:         method: reqwest::Method::DELETE,
372:         route: format!(
373:             "/users/@me/billing/subscriptions/{sub_id}/members/{invited_user_id}/invite"
374:         ),
375:         body: None,
376:     }
377: }
378: 
379: /// Builds `DELETE /users/@me/billing/subscriptions/{sub_id}/members/{user_id}` (`470147.oO`, module 205463).
380: pub(in crate::ui) fn leave_squad_request(sub_id: &str, user_id: &str) -> Request {
381:     Request::Rest {
382:         key: Some(format!("billing:squad-leave:{sub_id}")),
383:         method: reqwest::Method::DELETE,
384:         route: format!("/users/@me/billing/subscriptions/{sub_id}/members/{user_id}"),
385:         body: None,
```

### /api/users/@me/billing/subscriptions/:id/members/:id/invite

- Gravecord: `app\src\ui\settings\nitro_mgmt.rs:373`
- Route string: `/users/@me/billing/subscriptions/{sub_id}/members/{invited_user_id}/invite`

```rust
356:         method: reqwest::Method::POST,
357:         route: format!("/users/@me/billing/subscriptions/{sub_id}/invites"),
358:         body: Some(json!({ "user_ids": user_ids })),
359:     }
360: }
361: 
362: /// Official error code `88001.Hy.BILLING_SUBSCRIPTION_GROUP_INVITE_ALREADY_ACCEPTED` (module 115225).
363: pub(in crate::ui) const SQUAD_INVITE_ALREADY_ACCEPTED_CODE: u64 = 100_125;
364: 
365: /// Builds `DELETE /users/@me/billing/subscriptions/{sub_id}/members/{invited_user_id}/invite` (`470147.kE`, module 115225).
366: pub(in crate::ui) fn cancel_squad_invite_request(sub_id: &str, invited_user_id: &str) -> Request {
367:     Request::Rest {
368:         key: Some(format!(
369:             "billing:squad-cancel-invite:{sub_id}:{invited_user_id}"
370:         )),
371:         method: reqwest::Method::DELETE,
372:         route: format!(
373:             "/users/@me/billing/subscriptions/{sub_id}/members/{invited_user_id}/invite"
374:         ),
375:         body: None,
376:     }
377: }
378: 
379: /// Builds `DELETE /users/@me/billing/subscriptions/{sub_id}/members/{user_id}` (`470147.oO`, module 205463).
380: pub(in crate::ui) fn leave_squad_request(sub_id: &str, user_id: &str) -> Request {
381:     Request::Rest {
382:         key: Some(format!("billing:squad-leave:{sub_id}")),
383:         method: reqwest::Method::DELETE,
384:         route: format!("/users/@me/billing/subscriptions/{sub_id}/members/{user_id}"),
385:         body: None,
386:     }
387: }
388: 
389: #[derive(Clone, Copy, Debug, PartialEq, Eq)]
390: #[allow(dead_code)]
391: pub(in crate::ui) enum ShowcaseMode {
392:     AlertsAndPayment,
393:     SquadPrimary,
394:     SquadMember,
395:     DiscountBanner,
396: }
397: 
398: /// Builds `PATCH /users/@me/billing/subscriptions/{id}/preview` for kept items (`347378.js`).
399: pub fn cancel_preview_request(sub: &Subscription) -> Request {
400:     let kept: Vec<Value> = sub
401:         .renewal_mutations
```

### /api/users/@me/billing/subscriptions/:id/members/:id

- Gravecord: `app\src\ui\settings\nitro_mgmt.rs:384`
- Route string: `/users/@me/billing/subscriptions/{sub_id}/members/{user_id}`

```rust
367:     Request::Rest {
368:         key: Some(format!(
369:             "billing:squad-cancel-invite:{sub_id}:{invited_user_id}"
370:         )),
371:         method: reqwest::Method::DELETE,
372:         route: format!(
373:             "/users/@me/billing/subscriptions/{sub_id}/members/{invited_user_id}/invite"
374:         ),
375:         body: None,
376:     }
377: }
378: 
379: /// Builds `DELETE /users/@me/billing/subscriptions/{sub_id}/members/{user_id}` (`470147.oO`, module 205463).
380: pub(in crate::ui) fn leave_squad_request(sub_id: &str, user_id: &str) -> Request {
381:     Request::Rest {
382:         key: Some(format!("billing:squad-leave:{sub_id}")),
383:         method: reqwest::Method::DELETE,
384:         route: format!("/users/@me/billing/subscriptions/{sub_id}/members/{user_id}"),
385:         body: None,
386:     }
387: }
388: 
389: #[derive(Clone, Copy, Debug, PartialEq, Eq)]
390: #[allow(dead_code)]
391: pub(in crate::ui) enum ShowcaseMode {
392:     AlertsAndPayment,
393:     SquadPrimary,
394:     SquadMember,
395:     DiscountBanner,
396: }
397: 
398: /// Builds `PATCH /users/@me/billing/subscriptions/{id}/preview` for kept items (`347378.js`).
399: pub fn cancel_preview_request(sub: &Subscription) -> Request {
400:     let kept: Vec<Value> = sub
401:         .renewal_mutations
402:         .as_ref()
403:         .map_or(&sub.items, |m| &m.items)
404:         .iter()
405:         .filter(|item| premium::plan_premium_type(item.plan_id).is_none())
406:         .map(|item| json!({"plan_id": item.plan_id.to_string(), "quantity": item.quantity}))
407:         .collect();
408:     Request::Rest {
409:         key: Some(CANCEL_PREVIEW_KEY.to_owned()),
410:         method: reqwest::Method::PATCH,
411:         route: format!("/users/@me/billing/subscriptions/{}/preview", sub.id),
412:         body: Some(json!({
```

### /api/users/@me/billing/user-offer/redeem

- Gravecord: `app\src\ui\settings\nitro_mgmt.rs:424`
- Route string: `/users/@me/billing/user-offer/redeem`

```rust
407:         .collect();
408:     Request::Rest {
409:         key: Some(CANCEL_PREVIEW_KEY.to_owned()),
410:         method: reqwest::Method::PATCH,
411:         route: format!("/users/@me/billing/subscriptions/{}/preview", sub.id),
412:         body: Some(json!({
413:             "items": kept,
414:             "renewal": true,
415:         })),
416:     }
417: }
418: 
419: /// Builds `POST /users/@me/billing/user-offer/redeem` (`488110.js` / `412314.js`).
420: pub fn redeem_discount_offer_request(offer_id: &str) -> Request {
421:     Request::Rest {
422:         key: Some(REDEEM_OFFER_KEY.to_owned()),
423:         method: reqwest::Method::POST,
424:         route: "/users/@me/billing/user-offer/redeem".to_owned(),
425:         body: Some(json!({ "user_discount_offer_id": offer_id })),
426:     }
427: }
428: 
429: /// Evaluates `95337.js` subtitle copy including `is_group_plan` (`MI8Rml`) and `payments_blocked` (Russia: `l+A50F`, `QN7eIt`, `vuSNhj`).
430: #[allow(dead_code)]
431: pub fn extended_cancel_subtitle(
432:     sub_status: u64,
433:     tier: PremiumType,
434:     end_date: &str,
435:     is_group_plan: bool,
436:     payments_blocked: bool,
437: ) -> (String, String) {
438:     let title = dc_intl::t(if is_group_plan { "qbDPGM" } else { "LZunzZ" }).to_owned();
439:     if [status::PAST_DUE, PAUSED, BILLING_RETRY].contains(&sub_status) {
440:         return (title, dc_intl::t("FClXh9").to_owned());
441:     }
442:     if is_group_plan {
443:         // `MI8Rml`: "Your cancellation will take effect on {endDate}..."
444:         let body = format_plain(
445:             "MI8Rml",
446:             &[
447:                 (
448:                     "endDate",
449:                     Arg::When {
450:                         date: Cow::Borrowed(end_date),
451:                         time: Cow::Borrowed(""),
452:                     },
```

### /api/users/@me/billing/subscriptions/:id

- Gravecord: `app\src\ui\settings\nitro_mgmt.rs:1844`
- Route string: `/users/@me/billing/subscriptions/{sub_id}`

```rust
1827:                                                     ..
1828:                                                 }) = this.nitro_mgmt_overlay.as_mut()
1829:                                                 {
1830:                                                     *busy = true;
1831:                                                     *failed = false;
1832:                                                 }
1833:                                                 let body = if kept_for_submit.is_empty() {
1834:                                                     json!({ "status": 3 })
1835:                                                 } else {
1836:                                                     json!({ "items": kept_for_submit })
1837:                                                 };
1838:                                                 let _ = this.requests.send(Request::Rest {
1839:                                                     key: Some(
1840:                                                         CANCEL_PREVIEW_CONFIRM_KEY.to_owned(),
1841:                                                     ),
1842:                                                     method: reqwest::Method::PATCH,
1843:                                                     route: format!(
1844:                                                         "/users/@me/billing/subscriptions/{sub_id}"
1845:                                                     ),
1846:                                                     body: Some(body),
1847:                                                 });
1848:                                                 cx.notify();
1849:                                                 return;
1850:                                             }
1851:                                             this.nitro_mgmt_overlay = None;
1852:                                             cx.notify();
1853:                                         }
1854:                                     }))
1855:                                     .child(if is_busy {
1856:                                         "Canceling...".to_owned()
1857:                                     } else {
1858:                                         confirm_cta
1859:                                     }),
1860:                             ),
1861:                     )
1862:                     .into_any_element()
1863:             }
1864:             NitroMgmtOverlay::CancelPlanChange {
1865:                 subscription_id,
1866:                 current_plan_name,
1867:                 pending_plan_name,
1868:                 effective_date,
1869:             } => {
1870:                 let sub_id = subscription_id.clone();
1871:                 let body = if current_plan_name.is_empty() {
1872:                     format_plain(
```

### /api/users/@me/billing/subscriptions/:id/preview

- Gravecord: `app\src\ui\settings\nitro_mgmt.rs:2462`
- Route string: `/users/@me/billing/subscriptions/{sub_c}/preview`

```rust
2445:                                         .text_size(px(14.))
2446:                                         .font_weight(FontWeight(500.))
2447:                                         .text_color(color("--text-strong"))
2448:                                         .child(label.clone()),
2449:                                 )
2450:                                 .when(active, |row| {
2451:                                     row.child(icon(
2452:                                         "circle_check",
2453:                                         16.,
2454:                                         "--control-primary-background-default",
2455:                                     ))
2456:                                 })
2457:                                 .on_click(cx.listener(move |this, _, _, cx| {
2458:                                     let _ = this.requests.send(crate::net::Request::Rest {
2459:                                         key: Some(format!("billing:sub-preview:{sub_c}")),
2460:                                         method: reqwest::Method::PATCH,
2461:                                         route: format!(
2462:                                             "/users/@me/billing/subscriptions/{sub_c}/preview"
2463:                                         ),
2464:                                         body: Some(serde_json::json!({
2465:                                             "payment_source_id": sid_click,
2466:                                             "renewal": true,
2467:                                             "apply_entitlements": false,
2468:                                         })),
2469:                                     });
2470:                                     if let Some(NitroMgmtOverlay::ChangePaymentMethod {
2471:                                         selected_source,
2472:                                         ..
2473:                                     }) = this.nitro_mgmt_overlay.as_mut()
2474:                                     {
2475:                                         *selected_source = Some(sid_click.clone());
2476:                                     }
2477:                                     cx.notify();
2478:                                 }))
2479:                         }))
2480:                         .when(currencies.len() > 1 && selected_id.is_some(), |col| {
2481:                             col.child(
2482:                                 div()
2483:                                     .pt(px(4.))
2484:                                     .flex()
2485:                                     .flex_col()
2486:                                     .gap(px(6.))
2487:                                     .child(
2488:                                         div()
2489:                                             .text_size(px(12.))
2490:                                             .font_weight(FontWeight(700.))
```

### /api/users/@me/billing/payment-source-creation-context

- Gravecord: `app\src\ui\settings\payment_sources.rs:1032`
- Route string: `/users/@me/billing/payment-source-creation-context`

```rust
1015:         }
1016:         let cvc_digits = self.cvc.chars().filter(|c| c.is_ascii_digit()).count();
1017:         if !(3..=4).contains(&cvc_digits) {
1018:             return Err(dc_intl::t("ro4isZ"));
1019:         }
1020:         if self.cardholder_name.trim().is_empty() {
1021:             return Err(dc_intl::t("lIkVsi"));
1022:         }
1023:         Ok(())
1024:     }
1025: }
1026: 
1027: /// Module 362111: `GET /users/@me/billing/payment-source-creation-context`.
1028: pub(in crate::ui) fn payment_source_creation_context_request() -> crate::net::Request {
1029:     crate::net::Request::Rest {
1030:         key: Some("billing:creation-context".to_owned()),
1031:         method: reqwest::Method::GET,
1032:         route: "/users/@me/billing/payment-source-creation-context".to_owned(),
1033:         body: None,
1034:     }
1035: }
1036: 
1037: /// Module 362111: `POST /users/@me/billing/payment-sources/validate-billing-address`.
1038: #[allow(dead_code)]
1039: pub(in crate::ui) fn validate_billing_address_request(
1040:     name: &str,
1041:     line_1: &str,
1042:     city: &str,
1043:     postal_code: &str,
1044:     country: &str,
1045: ) -> crate::net::Request {
1046:     crate::net::Request::Rest {
1047:         key: Some("billing:validate-address".to_owned()),
1048:         method: reqwest::Method::POST,
1049:         route: "/users/@me/billing/payment-sources/validate-billing-address".to_owned(),
1050:         body: Some(serde_json::json!({
1051:             "billing_address": {
1052:                 "name": name,
1053:                 "line_1": line_1,
1054:                 "city": city,
1055:                 "postal_code": postal_code,
1056:                 "country": country,
1057:             }
1058:         })),
1059:     }
1060: }
```

### /api/users/@me/billing/payments/:id/void

- Gravecord: `app\src\ui\settings\payment_sources.rs:1112`
- Route string: `/users/@me/billing/payments/{payment_id}/void`

```rust
1095: }
1096: 
1097: /// Module 302810 (`PAYMENT_AUTHENTICATION_MODAL`): 3DS payment authentication modal state.
1098: #[derive(Clone, Debug)]
1099: pub(in crate::ui) struct PaymentAuthModalState {
1100:     pub payment_id: String,
1101:     pub price_formatted: String,
1102:     pub item_description: String,
1103:     pub step: PaymentAuthStep,
1104:     pub awaiting_auth: bool,
1105: }
1106: 
1107: /// Module 302810 (`781300.N`): `POST /users/@me/billing/payments/{payment_id}/void`.
1108: pub(in crate::ui) fn payment_void_request(payment_id: &str) -> crate::net::Request {
1109:     crate::net::Request::Rest {
1110:         key: Some(format!("billing:payment-void:{payment_id}")),
1111:         method: reqwest::Method::POST,
1112:         route: format!("/users/@me/billing/payments/{payment_id}/void"),
1113:         body: None,
1114:     }
1115: }
1116: 
1117: /// Module 302810 (`558740.ap`): `GET /users/@me/billing/stripe/payment-intents/payments/{payment_id}`.
1118: pub(in crate::ui) fn payment_intent_request(payment_id: &str) -> crate::net::Request {
1119:     crate::net::Request::Rest {
1120:         key: Some(format!("billing:payment-intent:{payment_id}")),
1121:         method: reqwest::Method::GET,
1122:         route: format!("/users/@me/billing/stripe/payment-intents/payments/{payment_id}"),
1123:         body: None,
1124:     }
1125: }
1126: 
1127: impl crate::ui::Root {
1128:     /// Renders module 302810 (`PAYMENT_AUTHENTICATION_MODAL`): 4-step 3DS authentication dialog.
1129:     pub(in crate::ui) fn payment_auth_modal_layer(
1130:         &self,
1131:         cx: &mut gpui::Context<Self>,
1132:     ) -> Option<gpui::AnyElement> {
1133:         use crate::ui::{color, icon};
1134:         use dc_intl::Arg;
1135:         use gpui::{FontWeight, IntoElement, div, prelude::*, px, rgba};
1136:         use std::borrow::Cow;
1137: 
1138:         let state = self.payment_auth_modal.as_ref()?;
1139:         let (title, message, badge_icon, badge_bg, badge_fg) = match state.step {
1140:             PaymentAuthStep::Required => (
```

### /api/users/@me/billing/stripe/payment-intents/payments/:id

- Gravecord: `app\src\ui\settings\payment_sources.rs:1122`
- Route string: `/users/@me/billing/stripe/payment-intents/payments/{payment_id}`

```rust
1105: }
1106: 
1107: /// Module 302810 (`781300.N`): `POST /users/@me/billing/payments/{payment_id}/void`.
1108: pub(in crate::ui) fn payment_void_request(payment_id: &str) -> crate::net::Request {
1109:     crate::net::Request::Rest {
1110:         key: Some(format!("billing:payment-void:{payment_id}")),
1111:         method: reqwest::Method::POST,
1112:         route: format!("/users/@me/billing/payments/{payment_id}/void"),
1113:         body: None,
1114:     }
1115: }
1116: 
1117: /// Module 302810 (`558740.ap`): `GET /users/@me/billing/stripe/payment-intents/payments/{payment_id}`.
1118: pub(in crate::ui) fn payment_intent_request(payment_id: &str) -> crate::net::Request {
1119:     crate::net::Request::Rest {
1120:         key: Some(format!("billing:payment-intent:{payment_id}")),
1121:         method: reqwest::Method::GET,
1122:         route: format!("/users/@me/billing/stripe/payment-intents/payments/{payment_id}"),
1123:         body: None,
1124:     }
1125: }
1126: 
1127: impl crate::ui::Root {
1128:     /// Renders module 302810 (`PAYMENT_AUTHENTICATION_MODAL`): 4-step 3DS authentication dialog.
1129:     pub(in crate::ui) fn payment_auth_modal_layer(
1130:         &self,
1131:         cx: &mut gpui::Context<Self>,
1132:     ) -> Option<gpui::AnyElement> {
1133:         use crate::ui::{color, icon};
1134:         use dc_intl::Arg;
1135:         use gpui::{FontWeight, IntoElement, div, prelude::*, px, rgba};
1136:         use std::borrow::Cow;
1137: 
1138:         let state = self.payment_auth_modal.as_ref()?;
1139:         let (title, message, badge_icon, badge_bg, badge_fg) = match state.step {
1140:             PaymentAuthStep::Required => (
1141:                 dc_intl::t("N65ZrW").to_owned(),
1142:                 dc_intl::format(
1143:                     "RoxWET",
1144:                     &[
1145:                         ("price", Arg::Str(Cow::Borrowed(&state.price_formatted))),
1146:                         ("item", Arg::Str(Cow::Borrowed(&state.item_description))),
1147:                     ],
1148:                 ),
1149:                 "role_shield",
1150:                 rgba(0x5865f226),
```

### /api/users/@me/wishlist/items

- Gravecord: `app\src\ui\shop\data.rs:1160`
- Route string: `/users/@me/wishlist/items`

```rust
1143:         }
1144:     }
1145:     out
1146: }
1147: 
1148: /// A write the page can ask for. Nothing here is sent by a harness run; the request shapes are unit-tested.
1149: #[derive(Clone, Debug, PartialEq)]
1150: pub struct Write {
1151:     pub method: &'static str,
1152:     pub route: String,
1153:     pub body: Option<serde_json::Value>,
1154: }
1155: 
1156: /// `addSkuToWishlist` of module 808247: `POST /users/@me/wishlist/items {sku_id}`.
1157: pub fn wishlist_add(sku: &str) -> Write {
1158:     Write {
1159:         method: "POST",
1160:         route: "/users/@me/wishlist/items".to_owned(),
1161:         body: Some(serde_json::json!({ "sku_id": sku })),
1162:     }
1163: }
1164: 
1165: /// `removeSkuFromWishlist`: `DELETE /users/@me/wishlists/<wishlist>/items/<sku>`.
1166: pub fn wishlist_remove(wishlist: &str, sku: &str) -> Write {
1167:     Write {
1168:         method: "DELETE",
1169:         route: format!("/users/@me/wishlists/{wishlist}/items/{sku}"),
1170:         body: None,
1171:     }
1172: }
1173: 
1174: /// `payment_gateway` of the virtual-currency (Orbs) gateway in the orders API.
1175: pub const GATEWAY_VIRTUAL_CURRENCY: i64 = 8;
1176: 
1177: /// What the Orbs buttons show for a product and a balance (the checks of modules 355735 and the Orbs checkout):
1178: /// no Orbs price is "not redeemable", a missing or smaller balance is "not enough".
1179: #[derive(Clone, Copy, Debug, PartialEq, Eq)]
1180: pub enum OrbButton {
1181:     Ready,
1182:     NotEnough,
1183:     NotRedeemable,
1184: }
1185: 
1186: impl OrbButton {
1187:     pub fn check(price: Option<&Price>, balance: Option<i64>) -> Self {
1188:         match (price, balance) {
```

### /api/users/@me/wishlists/:id/items/:id

- Gravecord: `app\src\ui\shop\data.rs:1169`
- Route string: `/users/@me/wishlists/{wishlist}/items/{sku}`

```rust
1152:     pub route: String,
1153:     pub body: Option<serde_json::Value>,
1154: }
1155: 
1156: /// `addSkuToWishlist` of module 808247: `POST /users/@me/wishlist/items {sku_id}`.
1157: pub fn wishlist_add(sku: &str) -> Write {
1158:     Write {
1159:         method: "POST",
1160:         route: "/users/@me/wishlist/items".to_owned(),
1161:         body: Some(serde_json::json!({ "sku_id": sku })),
1162:     }
1163: }
1164: 
1165: /// `removeSkuFromWishlist`: `DELETE /users/@me/wishlists/<wishlist>/items/<sku>`.
1166: pub fn wishlist_remove(wishlist: &str, sku: &str) -> Write {
1167:     Write {
1168:         method: "DELETE",
1169:         route: format!("/users/@me/wishlists/{wishlist}/items/{sku}"),
1170:         body: None,
1171:     }
1172: }
1173: 
1174: /// `payment_gateway` of the virtual-currency (Orbs) gateway in the orders API.
1175: pub const GATEWAY_VIRTUAL_CURRENCY: i64 = 8;
1176: 
1177: /// What the Orbs buttons show for a product and a balance (the checks of modules 355735 and the Orbs checkout):
1178: /// no Orbs price is "not redeemable", a missing or smaller balance is "not enough".
1179: #[derive(Clone, Copy, Debug, PartialEq, Eq)]
1180: pub enum OrbButton {
1181:     Ready,
1182:     NotEnough,
1183:     NotRedeemable,
1184: }
1185: 
1186: impl OrbButton {
1187:     pub fn check(price: Option<&Price>, balance: Option<i64>) -> Self {
1188:         match (price, balance) {
1189:             (None, _) => Self::NotRedeemable,
1190:             (Some(price), Some(balance)) if price.amount <= balance => Self::Ready,
1191:             _ => Self::NotEnough,
1192:         }
1193:     }
1194: 
1195:     /// The tooltip of the disabled product-modal button.
1196:     pub fn modal_tip(self) -> Option<&'static str> {
1197:         match self {
```

### /api/users/@me/valid-collectibles-gift-recipient

- Gravecord: `app\src\ui\shop\data.rs:1879`
- Route string: `/users/@me/valid-collectibles-gift-recipient?sku_id={sku_id}&recipient_id={recipient_id}`

```rust
1862:     if (at - scroll).abs() > 0.5 {
1863:         return Some(at);
1864:     }
1865:     let next = clamp_index(index as isize + step);
1866:     (next != index).then(|| target(next))
1867: }
1868: 
1869: /// Payment source types that execute `POST /store/skus/{sku_id}/purchase` directly without a browser
1870: /// redirect setup (`DYY` table from Discord module 44120 / 773882).
1871: pub(crate) const DYY_DIRECT_PAYMENT_TYPES: &[u64] = &[1, 2, 6, 8, 10, 11, 12, 13, 17, 19, 21];
1872: 
1873: pub(crate) fn supports_direct_purchase(payment_source_type: u64) -> bool {
1874:     DYY_DIRECT_PAYMENT_TYPES.contains(&payment_source_type)
1875: }
1876: 
1877: pub(crate) fn validate_gift_recipient_route(sku_id: &str, recipient_id: dc_state::Id) -> String {
1878:     format!(
1879:         "/users/@me/valid-collectibles-gift-recipient?sku_id={sku_id}&recipient_id={recipient_id}"
1880:     )
1881: }
1882: 
1883: pub(crate) fn sku_purchase_preview_route(
1884:     sku_id: &str,
1885:     gift: bool,
1886:     payment_source_id: Option<&str>,
1887:     currency: Option<&str>,
1888: ) -> String {
1889:     let mut route = format!("/store/skus/{sku_id}/purchase?gift={gift}");
1890:     if let Some(ps) = payment_source_id.filter(|id| !id.is_empty()) {
1891:         route.push_str(&format!("&payment_source_id={ps}"));
1892:     }
1893:     if let Some(curr) = currency.filter(|c| !c.is_empty()) {
1894:         route.push_str(&format!("&currency={}", curr.to_ascii_lowercase()));
1895:     }
1896:     route.push_str("&apply_wallet_balance=false");
1897:     route
1898: }
1899: 
1900: #[derive(Clone, Debug, PartialEq, Eq)]
1901: pub(crate) struct OtpInvoicePreview {
1902:     pub subtotal: i64,
1903:     pub tax: i64,
1904:     pub total: i64,
1905:     pub currency: String,
1906:     pub tax_inclusive: bool,
1907:     pub available_currencies: Vec<String>,
```

### /api/users/@me/game-servers

- Gravecord: `app\src\ui\shop\game_servers.rs:16`
- Route string: `/users/@me/game-servers`

```rust
1: //! Shop "Game Servers BETA" tab (`GET /storefront/collections/applications`,
2: //! `GET /users/@me/game-servers`, `GET /users/@me/game-server-regions`,
3: //! and `POST /users/@me/game-servers/{id}/wake`).
4: 
5: use super::super::discover::text;
6: use super::super::{Root, color, icon};
7: use super::{beta_badge, data};
8: use gpui::{
9:     AnyElement, ClipboardItem, Context, FontWeight, IntoElement, SharedString, Window, deferred,
10:     div, img, prelude::*, px, rgba,
11: };
12: use serde_json::Value;
13: use std::collections::HashSet;
14: 
15: pub(super) const GAME_SERVERS_APP_ID: &str = "1340102344645283891";
16: pub(super) const MY_SERVERS_ROUTE: &str = "/users/@me/game-servers";
17: pub(super) const REGIONS_ROUTE: &str = "/users/@me/game-server-regions";
18: 
19: pub(super) fn catalog_route() -> String {
20:     format!(
21:         "/storefront/collections/applications?application_id={GAME_SERVERS_APP_ID}&locale={}&with_bundled_skus=true&include_google_sku_ids=false&include_unpublished_products=false&include_unpublished_collections=false&sku_types=5&sku_types=6&include_pricing=true",
22:         data::LOCALE
23:     )
24: }
25: 
26: pub(super) fn wake_route(id: &str) -> String {
27:     format!("/users/@me/game-servers/{id}/wake")
28: }
29: 
30: #[derive(Clone, Debug, Default, PartialEq, Eq)]
31: pub(super) struct GameServerPlan {
32:     pub sku_id: String,
33:     pub name: String,
34:     pub description: Option<String>,
35:     pub specs: Option<String>,
36:     pub price_text: Option<String>,
37:     pub amount: Option<i64>,
38:     pub currency: Option<String>,
39: }
40: 
41: #[derive(Clone, Debug, Default, PartialEq, Eq)]
42: pub(super) struct GameServerGame {
43:     pub id: String,
44:     pub name: String,
```

### /api/users/@me/game-server-regions

- Gravecord: `app\src\ui\shop\game_servers.rs:17`
- Route string: `/users/@me/game-server-regions`

```rust
1: //! Shop "Game Servers BETA" tab (`GET /storefront/collections/applications`,
2: //! `GET /users/@me/game-servers`, `GET /users/@me/game-server-regions`,
3: //! and `POST /users/@me/game-servers/{id}/wake`).
4: 
5: use super::super::discover::text;
6: use super::super::{Root, color, icon};
7: use super::{beta_badge, data};
8: use gpui::{
9:     AnyElement, ClipboardItem, Context, FontWeight, IntoElement, SharedString, Window, deferred,
10:     div, img, prelude::*, px, rgba,
11: };
12: use serde_json::Value;
13: use std::collections::HashSet;
14: 
15: pub(super) const GAME_SERVERS_APP_ID: &str = "1340102344645283891";
16: pub(super) const MY_SERVERS_ROUTE: &str = "/users/@me/game-servers";
17: pub(super) const REGIONS_ROUTE: &str = "/users/@me/game-server-regions";
18: 
19: pub(super) fn catalog_route() -> String {
20:     format!(
21:         "/storefront/collections/applications?application_id={GAME_SERVERS_APP_ID}&locale={}&with_bundled_skus=true&include_google_sku_ids=false&include_unpublished_products=false&include_unpublished_collections=false&sku_types=5&sku_types=6&include_pricing=true",
22:         data::LOCALE
23:     )
24: }
25: 
26: pub(super) fn wake_route(id: &str) -> String {
27:     format!("/users/@me/game-servers/{id}/wake")
28: }
29: 
30: #[derive(Clone, Debug, Default, PartialEq, Eq)]
31: pub(super) struct GameServerPlan {
32:     pub sku_id: String,
33:     pub name: String,
34:     pub description: Option<String>,
35:     pub specs: Option<String>,
36:     pub price_text: Option<String>,
37:     pub amount: Option<i64>,
38:     pub currency: Option<String>,
39: }
40: 
41: #[derive(Clone, Debug, Default, PartialEq, Eq)]
42: pub(super) struct GameServerGame {
43:     pub id: String,
44:     pub name: String,
45:     pub description: Option<String>,
```

### /api/users/@me/game-servers/:id/wake

- Gravecord: `app\src\ui\shop\game_servers.rs:27`
- Route string: `/users/@me/game-servers/{id}/wake`

```rust
10:     div, img, prelude::*, px, rgba,
11: };
12: use serde_json::Value;
13: use std::collections::HashSet;
14: 
15: pub(super) const GAME_SERVERS_APP_ID: &str = "1340102344645283891";
16: pub(super) const MY_SERVERS_ROUTE: &str = "/users/@me/game-servers";
17: pub(super) const REGIONS_ROUTE: &str = "/users/@me/game-server-regions";
18: 
19: pub(super) fn catalog_route() -> String {
20:     format!(
21:         "/storefront/collections/applications?application_id={GAME_SERVERS_APP_ID}&locale={}&with_bundled_skus=true&include_google_sku_ids=false&include_unpublished_products=false&include_unpublished_collections=false&sku_types=5&sku_types=6&include_pricing=true",
22:         data::LOCALE
23:     )
24: }
25: 
26: pub(super) fn wake_route(id: &str) -> String {
27:     format!("/users/@me/game-servers/{id}/wake")
28: }
29: 
30: #[derive(Clone, Debug, Default, PartialEq, Eq)]
31: pub(super) struct GameServerPlan {
32:     pub sku_id: String,
33:     pub name: String,
34:     pub description: Option<String>,
35:     pub specs: Option<String>,
36:     pub price_text: Option<String>,
37:     pub amount: Option<i64>,
38:     pub currency: Option<String>,
39: }
40: 
41: #[derive(Clone, Debug, Default, PartialEq, Eq)]
42: pub(super) struct GameServerGame {
43:     pub id: String,
44:     pub name: String,
45:     pub description: Option<String>,
46:     pub cover_url: Option<String>,
47:     pub starting_price: Option<String>,
48:     pub plans: Vec<GameServerPlan>,
49: }
50: 
51: #[derive(Clone, Debug, PartialEq, Eq)]
52: pub(super) enum GameServerStatus {
53:     Online,
54:     Starting,
55:     Sleeping,
```

### /api/users/@me/age-verification/reset

- Gravecord: `app\src\ui\age_verification_modal.rs:213`
- Route string: `/users/@me/age-verification/reset`

```rust
196: /// - Module `253463`: Remove your assigned age group? reset confirmation (`g7/14g` / `FbTAmI` / `V822Mp` / `ETE/oC`).
197: /// - Module `297102`: Update age group retry modal (`JSdbBe` / `JNK1ue` / `El4aXl` / `FYkioq` / `xMfbRz` / `L+FgkZ`).
198: #[derive(Clone, Copy, Debug, PartialEq, Eq)]
199: pub(crate) enum AgeVerifyAuxDialog {
200:     ManualReviewPending,
201:     ResetConfirm { submitting: bool },
202:     RetryUpdateAgeGroup,
203: }
204: 
205: /// Module 297102 (`700129.A`): header SVG graphic for Update Age Group modal.
206: pub(crate) const AGE_VERIFY_RETRY_GRAPHIC: &str = "https://cdn.discordapp.com/assets/content/9d1441338ce9090a7c1e9fab8fe34e58daa2ab7df4ac84fa280c308869d8f27b.svg";
207: 
208: /// Module 253463 (`96358.js`): `POST /users/@me/age-verification/reset`.
209: pub(crate) fn reset_age_verification_request() -> Request {
210:     Request::Rest {
211:         key: Some("age-verification:reset".to_owned()),
212:         method: reqwest::Method::POST,
213:         route: "/users/@me/age-verification/reset".to_owned(),
214:         body: None,
215:     }
216: }
217: 
218: impl Root {
219:     #[allow(dead_code)]
220:     pub(crate) fn open_age_verification_modal(
221:         &mut self,
222:         entry_point: AgeVerificationEntryPoint,
223:         cx: &mut Context<Self>,
224:     ) {
225:         self.age_verification_modal = Some(AgeVerificationModalState {
226:             entry_point,
227:             loading: false,
228:             error: None,
229:         });
230:         cx.notify();
231:     }
232: 
233:     pub(crate) fn close_age_verification_modal(&mut self) -> bool {
234:         self.age_verification_modal.take().is_some()
235:     }
236: 
237:     pub(in crate::ui) fn age_verification_modal_layer(
238:         &self,
239:         cx: &mut Context<Self>,
240:     ) -> Option<AnyElement> {
241:         let state = self.age_verification_modal.as_ref()?;
```

### /api/users/@me/billing/eligible-application-subscription-guilds

- Gravecord: `app\src\ui\app_storefront.rs:2028`
- Route string: `/users/@me/billing/eligible-application-subscription-guilds?application_id={app_id}&sku_id={sku_id}`

```rust
2011: /// `xgtI/K`, `rAXXxN`, `cpT0Cq`, `cY+Oob`, `5qyruI`, `RjtuAI`, `M2TbbK`).
2012: #[derive(Clone, Debug)]
2013: pub(crate) struct GuildSubscriptionSelectionModal {
2014:     pub app_id: String,
2015:     pub sku_id: String,
2016:     pub loading: bool,
2017:     pub guilds: Vec<EligibleSubGuild>,
2018:     pub selected_guild_id: Option<dc_state::Id>,
2019:     pub dropdown_open: bool,
2020: }
2021: 
2022: /// `GET /users/@me/billing/eligible-application-subscription-guilds` (module 399143).
2023: pub(crate) fn eligible_sub_guilds_request(app_id: &str, sku_id: &str) -> Request {
2024:     Request::Rest {
2025:         key: Some(ELIGIBLE_SUB_GUILDS_KEY.to_owned()),
2026:         method: reqwest::Method::GET,
2027:         route: format!(
2028:             "/users/@me/billing/eligible-application-subscription-guilds?application_id={app_id}&sku_id={sku_id}"
2029:         ),
2030:         body: None,
2031:     }
2032: }
2033: 
2034: impl Root {
2035:     /// Opens the Server Selection modal (`399143`) for a guild-scoped application subscription.
2036:     pub(super) fn open_guild_sub_selection(
2037:         &mut self,
2038:         app_id: &str,
2039:         sku_id: &str,
2040:         cx: &mut Context<Self>,
2041:     ) {
2042:         let current = self.guild;
2043:         let _ = self
2044:             .requests
2045:             .send(eligible_sub_guilds_request(app_id, sku_id));
2046:         let mut guilds: Vec<EligibleSubGuild> = self
2047:             .stores
2048:             .guilds
2049:             .iter()
2050:             .map(|g| EligibleSubGuild {
2051:                 id: g.id,
2052:                 name: g.name.clone(),
2053:                 is_current: current == Some(g.id),
2054:             })
2055:             .collect();
2056:         guilds.sort_by_key(|g| !g.is_current);
```

### /api/users/@me/billing/invoice

- Gravecord: `app\src\ui\billing_address.rs:334`
- Route string: `/users/@me/billing/invoice`

```rust
317:     payment_id: &str,
318:     override_address: Option<&BillingAddressValues>,
319: ) -> Request {
320:     let billing_address_override = override_address.map(|a| {
321:         json!({
322:             "name": a.name,
323:             "line_1": a.line1,
324:             "line_2": a.line2,
325:             "city": a.city,
326:             "state": a.state,
327:             "postal_code": a.postal_code,
328:             "country": a.country,
329:         })
330:     });
331:     Request::Rest {
332:         key: Some(BILLING_INVOICE_KEY.to_owned()),
333:         method: reqwest::Method::POST,
334:         route: "/users/@me/billing/invoice".to_owned(),
335:         body: Some(json!({
336:             "payment_id": payment_id,
337:             "billing_address_override": billing_address_override,
338:         })),
339:     }
340: }
341: 
342: /// Open modal state for the standalone Billing Address dialog (module 718718) and
343: /// Download Extended Purchase Receipt modal (module 206049).
344: pub struct BillingAddressModal {
345:     pub values: BillingAddressValues,
346:     pub layout: BillingLayout,
347:     pub mode: BillingMode,
348:     pub show_errors: bool,
349:     pub country_open: bool,
350:     pub state_open: bool,
351:     pub receipt: Option<ExtendedReceiptState>,
352:     pub payment_source_id: Option<String>,
353:     pub is_default: bool,
354:     pub busy: bool,
355:     pub confirm_delete: bool,
356:     pub error: Option<String>,
357:     pub editors: HashMap<BillingField, Entity<Editor>>,
358:     pub editor_subs: Vec<Subscription>,
359: }
360: 
361: impl BillingAddressModal {
362:     /// Opens the Download Extended Purchase Receipt modal (module 206049) for `payment_id`.
```

### /api/users/@me/guilds/premium/subscription-slots/:id/cancel

- Gravecord: `app\src\ui\boost_cancel.rs:83`
- Route string: `/users/@me/guilds/premium/subscription-slots/{slot_id}/cancel`

```rust
66:             price_delta_label: "-$4.99/month".to_owned(),
67:             renewal_total_label: Some("$9.99/month".to_owned()),
68:             busy: false,
69:             error: None,
70:         }
71:     }
72: 
73:     pub(crate) fn is_inventory(&self) -> bool {
74:         self.guild_id.is_none()
75:     }
76: }
77: 
78: /// Official `USER_GUILD_BOOST_SLOT_CANCEL` (`559201` `HJ`, `652215`).
79: pub(crate) fn cancel_slot_request(slot_id: &str) -> Request {
80:     Request::Rest {
81:         key: Some(CANCEL_SLOT_KEY.to_owned()),
82:         method: reqwest::Method::POST,
83:         route: format!("/users/@me/guilds/premium/subscription-slots/{slot_id}/cancel"),
84:         body: None,
85:     }
86: }
87: 
88: /// Renders `dc_intl::format_runs` output with bold & link runs (and optional external URL for `$link` hooks).
89: fn render_rich_runs(
90:     id_prefix: &'static str,
91:     runs: Vec<Run>,
92:     link_url: Option<String>,
93: ) -> Vec<AnyElement> {
94:     let mut text = String::new();
95:     let mut highlights: Vec<(std::ops::Range<usize>, HighlightStyle)> = Vec::new();
96:     let mut links: Vec<(std::ops::Range<usize>, String)> = Vec::new();
97: 
98:     for (chunk, hook) in runs {
99:         if !text.is_empty()
100:             && text.ends_with(['.', '!'])
101:             && chunk.starts_with(|c: char| c.is_ascii_uppercase())
102:         {
103:             text.push_str("\n\n");
104:         }
105:         // Also restore paragraph breaks inside flattened `$p` chunks (`pieces.It`, `2026.The`, `you.This`).
106:         let mut normalized = String::with_capacity(chunk.len() + 4);
107:         let chars: Vec<char> = chunk.chars().collect();
108:         for (i, &ch) in chars.iter().enumerate() {
109:             normalized.push(ch);
110:             if matches!(ch, '.' | '!') && chars.get(i + 1).is_some_and(char::is_ascii_uppercase) {
111:                 normalized.push_str("\n\n");
```

### /api/users/@me/billing/subscriptions/preview

- Gravecord: `app\src\ui\boost_purchase.rs:185`
- Route string: `/users/@me/billing/subscriptions/preview`

```rust
168:             .collect(),
169:     )
170: }
171: 
172: pub(crate) fn preview_subscription_request(
173:     subscription_id: Option<&str>,
174:     items: &[Item],
175:     payment_source_id: Option<&str>,
176:     currency: &str,
177: ) -> Request {
178:     let (method, route) = match subscription_id {
179:         Some(id) => (
180:             reqwest::Method::PATCH,
181:             format!("/users/@me/billing/subscriptions/{id}/preview"),
182:         ),
183:         None => (
184:             reqwest::Method::POST,
185:             "/users/@me/billing/subscriptions/preview".to_owned(),
186:         ),
187:     };
188:     Request::Rest {
189:         key: Some(PREVIEW_KEY.to_owned()),
190:         method,
191:         route,
192:         body: Some(json!({
193:             "items": items_json(items),
194:             "payment_source_id": payment_source_id,
195:             "currency": currency,
196:             "apply_entitlements": true,
197:         })),
198:     }
199: }
200: 
201: /// `Ky` for Boosts without a subscription.
202: pub(crate) fn new_subscription_request(
203:     items: &[Item],
204:     source: &BoostSource,
205:     preview: &BoostPreview,
206:     renewal: (i64, &str),
207:     purchase_token: &str,
208: ) -> Request {
209:     Request::Rest {
210:         key: Some(BUY_KEY.to_owned()),
211:         method: reqwest::Method::POST,
212:         route: "/users/@me/billing/subscriptions".to_owned(),
213:         body: Some(json!({
```

### /api/users/@me/guilds/premium/subscription-slots/:id/uncancel

- Gravecord: `app\src\ui\boost_uncancel.rs:51`
- Route string: `/users/@me/guilds/premium/subscription-slots/{slot_id}/uncancel`

```rust
34: impl BoostUncancelModal {
35:     pub(crate) fn new(slot_id: String, credits_active: bool) -> Self {
36:         Self {
37:             slot_id,
38:             credits_active,
39:             step: BoostUncancelStep::Confirm,
40:             busy: false,
41:             error: None,
42:         }
43:     }
44: }
45: 
46: /// Official `USER_GUILD_BOOST_SLOT_UNCANCEL` (module 342744 / 559201).
47: pub(crate) fn uncancel_slot_request(slot_id: &str) -> Request {
48:     Request::Rest {
49:         key: Some(UNCANCEL_SLOT_KEY.to_owned()),
50:         method: reqwest::Method::POST,
51:         route: format!("/users/@me/guilds/premium/subscription-slots/{slot_id}/uncancel"),
52:         body: None,
53:     }
54: }
55: 
56: impl Root {
57:     /// Opens the Uncancel Server Boost modal (`342744`).
58:     pub(super) fn open_boost_uncancel_modal(
59:         &mut self,
60:         slot_id: String,
61:         credits_active: bool,
62:         cx: &mut Context<Self>,
63:     ) {
64:         self.boost_uncancel_modal = Some(BoostUncancelModal::new(slot_id, credits_active));
65:         cx.notify();
66:     }
67: 
68:     /// Handles the `POST .../uncancel` REST response.
69:     pub(super) fn handle_boost_uncancel_response(&mut self, body: &Value, cx: &mut Context<Self>) {
70:         let Some(modal) = self.boost_uncancel_modal.as_mut() else {
71:             return;
72:         };
73:         modal.busy = false;
74:         let (ok, inner) = super::unwrap_rest_response(body);
75:         if !ok {
76:             let msg = inner["message"]
77:                 .as_str()
78:                 .filter(|s| !s.is_empty())
79:                 .unwrap_or_else(|| dc_intl::t("5mlOCW"));
```

### /api/users/@me/guilds/:id/member/ack-dm-upsell-settings

- Gravecord: `app\src\ui\chat_notices.rs:1743`
- Route string: `/users/@me/guilds/{guild}/member/ack-dm-upsell-settings`

```rust
1726:         let last = crate::storage::get(DM_UPSELL_KEY).and_then(|value| value.as_i64());
1727:         if !dm_upsell_due(last, now) {
1728:             return;
1729:         }
1730:         let Some(name) = self
1731:             .stores
1732:             .guilds
1733:             .iter()
1734:             .find(|known| known.id == guild)
1735:             .map(|known| known.name.clone())
1736:         else {
1737:             return;
1738:         };
1739:         crate::storage::set(DM_UPSELL_KEY, json!(now));
1740:         let _ = self.requests.send(Request::Rest {
1741:             key: None,
1742:             method: reqwest::Method::POST,
1743:             route: format!("/users/@me/guilds/{guild}/member/ack-dm-upsell-settings"),
1744:             body: None,
1745:         });
1746:         let subtitle = dc_intl::format_runs("Depjkv", &[("guild_name", name.into())])
1747:             .into_iter()
1748:             .map(|(text, tag)| (text, tag.as_deref() == Some("$b")))
1749:             .collect();
1750:         self.chat_extra.alert = Some(Alert {
1751:             id: "dm-settings-upsell",
1752:             title: dc_intl::tr("Turn off direct messages from this server?").to_owned(),
1753:             subtitle: Some(subtitle),
1754:             content: Some(Content::AffectedGuild(guild)),
1755:             buttons: vec![
1756:                 AlertButton {
1757:                     id: "dm-upsell-keep",
1758:                     label: dc_intl::tr("No, keep them on").to_owned(),
1759:                     tone: Tone::Secondary,
1760:                     then: Then::Close,
1761:                 },
1762:                 AlertButton {
1763:                     id: "dm-upsell-off",
1764:                     label: dc_intl::tr("Yes, turn them off").to_owned(),
1765:                     tone: Tone::Primary,
1766:                     then: Then::DmsOff { guild },
1767:                 },
1768:             ],
1769:         });
1770:         cx.notify();
1771:     }
```

### /api/users/@me/game-relationships/:id/:id

- Gravecord: `app\src\ui\friend_request_notice.rs:55`
- Route string: `/users/@me/game-relationships/{user}/{application}`

```rust
38: /// `nsfwAllowed === false` (module 420825 `s`, 840387).
39: pub(super) fn notes_hidden(stored: Option<bool>, nsfw_allowed: bool) -> bool {
40:     stored.unwrap_or(!nsfw_allowed)
41: }
42: 
43: /// The games named in module 361311's sentence: one, two, or a list ending in "and".
44: pub(super) fn game_friend_key(count: usize) -> Option<&'static str> {
45:     match count {
46:         0 => None,
47:         1 => Some("wQ6urw"),
48:         2 => Some("C98CSN"),
49:         _ => Some("UxpwAh"),
50:     }
51: }
52: 
53: /// The route of one Game Friend link (`USER_GAME_RELATIONSHIP` of module 652215).
54: pub(super) fn game_relationship_route(user: Id, application: Id) -> String {
55:     format!("/users/@me/game-relationships/{user}/{application}")
56: }
57: 
58: /// A run of a sentence: text (bold or not), or the hook (a tag without `$`) standing where an element goes.
59: #[derive(Debug, PartialEq)]
60: pub(super) enum Run {
61:     Text(String, bool),
62:     Hook(Box<str>),
63: }
64: 
65: /// A message's runs, `$b` parts marked bold, with each named hook kept where the message puts it (`format_runs` prints
66: /// a hook given a value as that value, in a run of its own tagged with the hook's name).
67: pub(super) fn sentence(key: &str, values: &[(&str, String)], hooks: &[&str]) -> Vec<Run> {
68:     let mut args: Vec<(&str, dc_intl::Arg<'_>)> = values
69:         .iter()
70:         .map(|(name, value)| (*name, value.clone().into()))
71:         .collect();
72:     args.extend(hooks.iter().map(|hook| (*hook, "\u{1}".into())));
73:     dc_intl::format_runs(key, &args)
74:         .into_iter()
75:         .map(|(text, tag)| match tag {
76:             Some(tag) if hooks.contains(&&*tag) => Run::Hook(tag),
77:             tag => Run::Text(text, tag.as_deref() == Some("$b")),
78:         })
79:         .collect()
80: }
81: 
82: /// A sentence laid out word by word in a wrapping row, so an element (a game's icon) flows inline with the words.
83: /// A line may only break after white space, as in the page: a word, an element and the punctuation after it stay
```

### /api/users/@me/gravity-icymi

- Gravecord: `app\src\ui\icymi.rs:77`
- Route string: `/users/@me/gravity-icymi?refresh=true`

```rust
60:     pub id: String,
61:     pub timestamp: String,
62:     pub kind: IcymiCardKind,
63: }
64: 
65: #[derive(Clone, Debug, Default)]
66: pub(super) struct IcymiState {
67:     pub open: bool,
68:     pub loading: bool,
69:     pub refreshing: bool,
70:     pub has_new_content: bool,
71:     pub items: Vec<IcymiItem>,
72: }
73: 
74: /// Builds `GET /users/@me/gravity-icymi` (`4106`).
75: pub fn fetch_feed_request(refresh: bool) -> Request {
76:     let route = if refresh {
77:         "/users/@me/gravity-icymi?refresh=true".to_owned()
78:     } else {
79:         "/users/@me/gravity-icymi".to_owned()
80:     };
81:     Request::Fetch {
82:         key: ICYMI_FEED_KEY.to_owned(),
83:         route,
84:     }
85: }
86: 
87: /// Builds `POST /gravity-content` batch hydration request (`4106`).
88: #[allow(dead_code)]
89: pub fn hydrate_content_request(
90:     message_items: &[(String, String)],
91:     activity_items: &[(String, String)],
92: ) -> Request {
93:     let msgs: Vec<Value> = message_items
94:         .iter()
95:         .map(|(cid, mid)| json!({ "channel_id": cid, "message_id": mid }))
96:         .collect();
97:     let acts: Vec<Value> = activity_items
98:         .iter()
99:         .map(|(uid, cid)| json!({ "user_id": uid, "content_id": cid }))
100:         .collect();
101:     Request::Rest {
102:         key: Some(ICYMI_HYDRATE_KEY.to_owned()),
103:         method: reqwest::Method::POST,
104:         route: "/gravity-content".to_owned(),
105:         body: Some(json!({
```

### /api/users/@me/library/:id/:id

- Gravecord: `app\src\ui\library.rs:79`
- Route string: `/users/@me/library/{app_id}/{branch_id}`

```rust
62: }
63: 
64: /// Module 831120: uninstall confirm modal title `"Uninstall {gameName}?"` (`f/BAbC`).
65: pub(super) fn uninstall_confirm_title(game_name: &str) -> String {
66:     dc_intl::format("f/BAbC", &[("gameName", game_name.into())])
67: }
68: 
69: /// Module 831120: uninstall confirm modal subtitle (`FP+NKV`).
70: pub(super) fn uninstall_confirm_subtitle(game_name: &str) -> String {
71:     dc_intl::format("FP+NKV", &[("gameName", game_name.into())])
72: }
73: 
74: /// Official `LIBRARY_APPLICATION_BRANCH` flags update (`59636` `V`, `652215`).
75: pub(super) fn library_flags_request(app_id: &str, branch_id: &str, flags: u64) -> Request {
76:     Request::Rest {
77:         key: Some(format!("library:flags:{app_id}:{branch_id}")),
78:         method: reqwest::Method::PATCH,
79:         route: format!("/users/@me/library/{app_id}/{branch_id}"),
80:         body: Some(json!({ "flags": flags })),
81:     }
82: }
83: 
84: /// `persistKey` of module 775228.
85: const STORE_KEY: &str = "InstallationManagerStore";
86: const LIBRARY_KEY: &str = "library:applications";
87: #[cfg(feature = "capture")]
88: static CAPTURED: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);
89: /// The empty-state picture (`emptyWumpus_-JvGQh` in a dark theme), 404 by 202.
90: const WUMPUS: &str = "https://discord.com/assets/b584f76d3ff86700.svg";
91: /// `Math.ceil(2 * Math.PI * 20)`: the ring's dash length.
92: const RING: f32 = 126.;
93: 
94: #[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
95: pub(super) enum Tab {
96:     #[default]
97:     Games,
98:     Settings,
99: }
100: 
101: /// `eV` while editing: the label typed so far and the default box.
102: pub(super) struct Editing {
103:     path: String,
104:     label: Entity<Editor>,
105:     default: bool,
106:     _events: Subscription,
107: }
```

### /api/users/@me/billing/user-offer

- Gravecord: `app\src\ui\nitro.rs:45`
- Route string: `/users/@me/billing/user-offer`

```rust
28: }
29: 
30: /// Unwraps `Request::Rest` responses (`{"ok", "status", "body"}`) for `"user-offer"`.
31: pub(in crate::ui) fn normalize_user_offer_payload(body: &Value) -> Option<Value> {
32:     if body.get("ok").is_some() && body.get("body").is_some() {
33:         (body["ok"] == true).then(|| body["body"].clone())
34:     } else {
35:         Some(body.clone())
36:     }
37: }
38: 
39: /// the official user-offer fetch: `POST /users/@me/billing/user-offer` with `allow_triggers`. The payment
40: /// gateway override is only set on the mobile stores, so a desktop body carries nothing else.
41: fn user_offer_request() -> Request {
42:     Request::Rest {
43:         key: Some("user-offer".to_owned()),
44:         method: reqwest::Method::POST,
45:         route: "/users/@me/billing/user-offer".to_owned(),
46:         body: Some(serde_json::json!({ "allow_triggers": true })),
47:     }
48: }
49: 
50: /// `fetchUserGiftCodesForSKU` (`GET /users/@me/entitlements/gift-codes?sku_id=&subscription_plan_id=`) for each
51: /// distinct gift in the unredeemed entitlements. The route needs a SKU, so it is never sent without one.
52: fn gift_code_requests(giftable: &Value) -> Vec<Request> {
53:     let mut seen = std::collections::BTreeSet::new();
54:     let mut out = Vec::new();
55:     for entry in giftable.as_array().into_iter().flatten() {
56:         let Some(sku) = entry["sku_id"].as_str().filter(|s| !s.is_empty()) else {
57:             continue;
58:         };
59:         let plan = entry["subscription_plan_id"]
60:             .as_str()
61:             .filter(|s| !s.is_empty())
62:             .unwrap_or_default();
63:         if !seen.insert((sku.to_owned(), plan.to_owned())) {
64:             continue;
65:         }
66:         let mut route = format!("/users/@me/entitlements/gift-codes?sku_id={sku}");
67:         if !plan.is_empty() {
68:             route.push_str(&format!("&subscription_plan_id={plan}"));
69:         }
70:         out.push(Request::Rest {
71:             key: Some(format!("{GIFT_CODES_PREFIX}{sku}:{plan}")),
72:             method: reqwest::Method::GET,
73:             route,
```

### /api/users/@me/billing/nitro-affinity

- Gravecord: `app\src\ui\nitro.rs:805`
- Route string: `/users/@me/billing/nitro-affinity`

```rust
788:         if self.nitro.billing_requested {
789:             return;
790:         }
791:         self.nitro.billing_requested = true;
792:         for (key, route) in [
793:             (SOURCES_KEY, "/users/@me/billing/payment-sources"),
794:             (COUNTRY_CODE_KEY, "/users/@me/billing/country-code"),
795:             (
796:                 SUBSCRIPTIONS_KEY,
797:                 "/users/@me/billing/subscriptions?sync_level=1",
798:             ),
799:             (PAYMENTS_KEY, "/users/@me/billing/payments?limit=20"),
800:             (GIFTABLE_ENTITLEMENTS_KEY, "/users/@me/entitlements/gifts"),
801:             (ENTITLEMENTS_KEY, "/users/@me/entitlements?exclude_ended=true"),
802:             (BOOST_SLOTS_KEY, "/users/@me/guilds/premium/subscription-slots"),
803:             (BOOST_SUBS_KEY, "/users/@me/guilds/premium/subscriptions"),
804:             // Module 579245 (`589152.b`): Nitro friends / affinity social proof banner.
805:             ("nitro:affinity", "/users/@me/billing/nitro-affinity"),
806:         ] {
807:             let _ = self.requests.send(Request::Rest {
808:                 key: Some(key.to_owned()),
809:                 method: reqwest::Method::GET,
810:                 route: route.to_owned(),
811:                 body: None,
812:             });
813:         }
814:         let _ = self.requests.send(Request::Rest {
815:             key: Some(OUTBOUND_PROMOTIONS_KEY.to_owned()),
816:             method: reqwest::Method::GET,
817:             route: super::third_party_promos::active_promotions_route(dc_intl::locale()),
818:             body: None,
819:         });
820:         let _ = self.requests.send(user_offer_request());
821:     }
822: 
823:     pub(in crate::ui) fn refresh_subscriptions(&mut self) {
824:         let _ = self.requests.send(Request::Rest {
825:             key: Some(SUBSCRIPTIONS_KEY.to_owned()),
826:             method: reqwest::Method::GET,
827:             route: "/users/@me/billing/subscriptions?sync_level=1".to_owned(),
828:             body: None,
829:         });
830:     }
831: 
832:     pub(in crate::ui) fn refresh_payments(&mut self) {
833:         let _ = self.requests.send(Request::Rest {
```

### /api/users/@me/billing/user-offer/ack

- Gravecord: `app\src\ui\nitro.rs:1079`
- Route string: `/users/@me/billing/user-offer/ack`

```rust
1062:         self.discover.open = false;
1063:         self.guild = None;
1064:         self.channel = None;
1065:         self.nitro_open = true;
1066:         self.guild_guide_open = false;
1067:         self.channel_browser_open = false;
1068:         self.clear_navigation_overlays();
1069:         self.trim_offscreen_on_route_change(cx);
1070:         // Each visit mounts the page again: its art animations start over and its pictures are timed again.
1071:         self.nitro.home_opened = None;
1072:         self.nitro.art_logged.clear();
1073:         self.nitro.hovered_perk = None;
1074:         // Module 105390 / 432458: acknowledge an unacked Nitro trial/discount offer when opening Nitro.
1075:         if self.unacknowledged_nitro_offer_count() > 0 && !crate::storage::is_capture_run() {
1076:             let _ = self.requests.send(Request::Rest {
1077:                 key: Some("user-offer".to_owned()),
1078:                 method: reqwest::Method::POST,
1079:                 route: "/users/@me/billing/user-offer/ack".to_owned(),
1080:                 body: Some(serde_json::json!({})),
1081:             });
1082:         }
1083:         self.request_nitro();
1084:         cx.notify();
1085:     }
1086: 
1087:     /// "Plans start at only X/month. Cancel anytime": the cheapest monthly plan, Nitro Basic.
1088:     fn nitro_starting_price(&self) -> Option<String> {
1089:         self.plan_price(sku::TIER_0, false)
1090:             .map(|price| price.display())
1091:     }
1092: 
1093:     pub(super) fn nitro_text(
1094:         text: impl Into<gpui::SharedString>,
1095:         size: f32,
1096:         line: f32,
1097:         weight: f32,
1098:         tint: &str,
1099:     ) -> gpui::Div {
1100:         div()
1101:             .text_size(px(size))
1102:             .line_height(px(line))
1103:             .font_weight(FontWeight(weight))
1104:             .text_color(color(tint))
1105:             .child(text.into())
1106:     }
1107: 
```

### /api/users/@me/billing/paypal/billing-agreement-tokens

- Gravecord: `app\src\ui\nitro_purchase.rs:4243`
- Route string: `/users/@me/billing/paypal/billing-agreement-tokens`

```rust
4226:                                 let errs = validate_card_form(
4227:                                     &p.extra.card_number,
4228:                                     &p.extra.card_expiry,
4229:                                     &p.extra.card_cvc,
4230:                                     &p.extra.card_name,
4231:                                 );
4232:                                 if let Some(first) = errs.first() {
4233:                                     p.extra.card_error_banner = Some((*first).to_owned());
4234:                                 } else {
4235:                                     p.extra.card_error_banner = None;
4236:                                     p.step = Step::Review;
4237:                                 }
4238:                             }
4239:                         } else if provider == PaymentProviderStep::PayPal {
4240:                             let _ = this.requests.send(crate::net::Request::Rest {
4241:                                 key: Some("billing:paypal-agreement".to_owned()),
4242:                                 method: reqwest::Method::POST,
4243:                                 route: "/users/@me/billing/paypal/billing-agreement-tokens"
4244:                                     .to_owned(),
4245:                                 body: Some(serde_json::json!({})),
4246:                             });
4247:                             this.start_checkout_handoff();
4248:                         } else {
4249:                             this.start_checkout_handoff();
4250:                         }
4251:                         cx.notify();
4252:                     })),
4253:             )
4254:             .into_any_element();
4255: 
4256:         self.purchase_shell(
4257:             "nitro-add-payment-card",
4258:             480.,
4259:             dc_intl::t("vHqbJE"),
4260:             true,
4261:             body.into_any_element(),
4262:             Some(footer),
4263:             window,
4264:             cx,
4265:         )
4266:     }
4267: 
4268:     /// Module 768161 + 677959 — Redeem Gift Card Modal (`26tjwd`, `Bn/CZQ`, `dSPkHo`, `3jjweL`,
4269:     /// `B+/GvM`, `eDdrAD`, `PZDPvQ`, `+bm+zE`, `LRlhb1`, `CCVlIb`, `hnRau6`, `POST /billing/gift-card/redeem`,
4270:     /// errors `590009` -> `uo9YsP` / fallback `EUKPip`).
4271:     fn gift_card_redeem_modal(&self, window: &Window, cx: &mut Context<Self>) -> AnyElement {
```

### /api/users/@me/referrals/eligible-users

- Gravecord: `app\src\ui\nitro_trials_picker.rs:195`
- Route string: `/users/@me/referrals/eligible-users`

```rust
178:                     display_name: user.display_name().to_owned(),
179:                     username: user.username.clone(),
180:                     avatar_url: Some(avatar_source(user).1),
181:                     status: RecipientTrialStatus::Eligible,
182:                 })
183:             })
184:             .collect();
185:         self.nitro_trials_picker = Some(NitroTrialsPickerModal::new(Some(3), candidates));
186:         let _ = self.requests.send(Request::Rest {
187:             key: Some("referrals-eligibility".to_owned()),
188:             method: reqwest::Method::GET,
189:             route: "/users/@me/referrals/eligibility".to_owned(),
190:             body: None,
191:         });
192:         let _ = self.requests.send(Request::Rest {
193:             key: Some("referrals-eligible-users".to_owned()),
194:             method: reqwest::Method::POST,
195:             route: "/users/@me/referrals/eligible-users".to_owned(),
196:             body: Some(serde_json::json!({ "index": 0, "limit": 10, "search_query": "" })),
197:         });
198:         cx.notify();
199:     }
200: 
201:     fn ensure_trials_search_editor(
202:         &mut self,
203:         cx: &mut Context<Self>,
204:     ) -> Entity<crate::editor::Editor> {
205:         if let Some(ed) = self
206:             .nitro_trials_picker
207:             .as_ref()
208:             .and_then(|m| m.search_editor.clone())
209:         {
210:             return ed;
211:         }
212:         let placeholder = dc_intl::t("Kd5RaI").to_owned();
213:         let editor = cx.new(|cx| {
214:             let mut ed = crate::editor::Editor::new(editor_style(), cx);
215:             ed.set_single_line(true);
216:             ed.set_placeholder(placeholder);
217:             ed
218:         });
219:         if let Some(m) = self.nitro_trials_picker.as_mut() {
220:             m.search_editor = Some(editor.clone());
221:         }
222:         editor
223:     }
```

### /api/users/@me/achievements/list?reward_type=orbs

- Gravecord: `app\src\ui\orb_wallet.rs:206`
- Route string: `/users/@me/achievements/list?reward_type=orbs`

```rust
189: }
190: 
191: /// `GET /users/@me/virtual-currency/total-redeemed` (module 150849 / 786953).
192: pub(crate) fn total_redeemed_request() -> Request {
193:     Request::Rest {
194:         key: Some(TOTAL_REDEEMED_KEY.to_owned()),
195:         method: reqwest::Method::GET,
196:         route: "/users/@me/virtual-currency/total-redeemed".to_owned(),
197:         body: None,
198:     }
199: }
200: 
201: /// `GET /users/@me/achievements/list?reward_type=orbs` (module 150849 / 12510).
202: pub(crate) fn achievements_list_request() -> Request {
203:     Request::Rest {
204:         key: Some(ACHIEVEMENTS_LIST_KEY.to_owned()),
205:         method: reqwest::Method::GET,
206:         route: "/users/@me/achievements/list?reward_type=orbs".to_owned(),
207:         body: None,
208:     }
209: }
210: 
211: /// `POST /users/@me/achievements/{id}/claim` (module 150849 / 12510).
212: pub(crate) fn claim_achievement_request(id: &str) -> Request {
213:     Request::Rest {
214:         key: Some(format!("{ACHIEVEMENTS_CLAIM_PREFIX}{id}")),
215:         method: reqwest::Method::POST,
216:         route: format!("/users/@me/achievements/{id}/claim"),
217:         body: Some(json!({})),
218:     }
219: }
220: 
221: /// `POST /users/@me/achievements/unread-ack` (module 150849 / 12510).
222: pub(crate) fn unread_ack_request() -> Request {
223:     Request::Rest {
224:         key: Some(ACHIEVEMENTS_UNREAD_ACK_KEY.to_owned()),
225:         method: reqwest::Method::POST,
226:         route: "/users/@me/achievements/unread-ack".to_owned(),
227:         body: Some(json!({})),
228:     }
229: }
230: 
231: /// `POST /virtual-currency/skus/{skuId}/redeem` (module 787844 / 979286): spend Orbs on a virtual-currency SKU
232: /// (e.g. a Social Layer Storefront coupon).
233: pub(crate) fn redeem_virtual_currency_sku_request(sku_id: &str) -> Request {
234:     Request::Rest {
```

### /api/users/@me/achievements/:id/claim

- Gravecord: `app\src\ui\orb_wallet.rs:216`
- Route string: `/users/@me/achievements/{id}/claim`

```rust
199: }
200: 
201: /// `GET /users/@me/achievements/list?reward_type=orbs` (module 150849 / 12510).
202: pub(crate) fn achievements_list_request() -> Request {
203:     Request::Rest {
204:         key: Some(ACHIEVEMENTS_LIST_KEY.to_owned()),
205:         method: reqwest::Method::GET,
206:         route: "/users/@me/achievements/list?reward_type=orbs".to_owned(),
207:         body: None,
208:     }
209: }
210: 
211: /// `POST /users/@me/achievements/{id}/claim` (module 150849 / 12510).
212: pub(crate) fn claim_achievement_request(id: &str) -> Request {
213:     Request::Rest {
214:         key: Some(format!("{ACHIEVEMENTS_CLAIM_PREFIX}{id}")),
215:         method: reqwest::Method::POST,
216:         route: format!("/users/@me/achievements/{id}/claim"),
217:         body: Some(json!({})),
218:     }
219: }
220: 
221: /// `POST /users/@me/achievements/unread-ack` (module 150849 / 12510).
222: pub(crate) fn unread_ack_request() -> Request {
223:     Request::Rest {
224:         key: Some(ACHIEVEMENTS_UNREAD_ACK_KEY.to_owned()),
225:         method: reqwest::Method::POST,
226:         route: "/users/@me/achievements/unread-ack".to_owned(),
227:         body: Some(json!({})),
228:     }
229: }
230: 
231: /// `POST /virtual-currency/skus/{skuId}/redeem` (module 787844 / 979286): spend Orbs on a virtual-currency SKU
232: /// (e.g. a Social Layer Storefront coupon).
233: pub(crate) fn redeem_virtual_currency_sku_request(sku_id: &str) -> Request {
234:     Request::Rest {
235:         key: Some(format!("{REDEEM_SKU_PREFIX}{sku_id}")),
236:         method: reqwest::Method::POST,
237:         route: format!("/virtual-currency/skus/{sku_id}/redeem"),
238:         body: Some(json!({})),
239:     }
240: }
241: 
242: impl Root {
243:     /// Synchronizes Orbs virtual-currency balance across Orb Wallet, Shop, and Quests.
244:     pub(super) fn sync_orbs_balance(&mut self, balance: u64) {
```

### /api/users/@me/achievements/unread-ack

- Gravecord: `app\src\ui\orb_wallet.rs:226`
- Route string: `/users/@me/achievements/unread-ack`

```rust
209: }
210: 
211: /// `POST /users/@me/achievements/{id}/claim` (module 150849 / 12510).
212: pub(crate) fn claim_achievement_request(id: &str) -> Request {
213:     Request::Rest {
214:         key: Some(format!("{ACHIEVEMENTS_CLAIM_PREFIX}{id}")),
215:         method: reqwest::Method::POST,
216:         route: format!("/users/@me/achievements/{id}/claim"),
217:         body: Some(json!({})),
218:     }
219: }
220: 
221: /// `POST /users/@me/achievements/unread-ack` (module 150849 / 12510).
222: pub(crate) fn unread_ack_request() -> Request {
223:     Request::Rest {
224:         key: Some(ACHIEVEMENTS_UNREAD_ACK_KEY.to_owned()),
225:         method: reqwest::Method::POST,
226:         route: "/users/@me/achievements/unread-ack".to_owned(),
227:         body: Some(json!({})),
228:     }
229: }
230: 
231: /// `POST /virtual-currency/skus/{skuId}/redeem` (module 787844 / 979286): spend Orbs on a virtual-currency SKU
232: /// (e.g. a Social Layer Storefront coupon).
233: pub(crate) fn redeem_virtual_currency_sku_request(sku_id: &str) -> Request {
234:     Request::Rest {
235:         key: Some(format!("{REDEEM_SKU_PREFIX}{sku_id}")),
236:         method: reqwest::Method::POST,
237:         route: format!("/virtual-currency/skus/{sku_id}/redeem"),
238:         body: Some(json!({})),
239:     }
240: }
241: 
242: impl Root {
243:     /// Synchronizes Orbs virtual-currency balance across Orb Wallet, Shop, and Quests.
244:     pub(super) fn sync_orbs_balance(&mut self, balance: u64) {
245:         self.orb_wallet.balance = Some(balance);
246:         self.shop.balance = Some(i64::try_from(balance).unwrap_or(i64::MAX));
247:         self.quests.currency.balance = Some(balance);
248:         self.quests.currency.is_fetching_balance = false;
249:         self.quests.currency.fetch_balance_failed = false;
250:     }
251: 
252:     /// Returns the most up-to-date known Orbs balance across Wallet, Shop, and Quests stores.
253:     pub(super) fn effective_orbs_balance(&self) -> Option<u64> {
254:         self.orb_wallet
```

### /api/users/@me/embedded-survey/:id

- Gravecord: `app\src\ui\research_survey.rs:120`
- Route string: `/users/@me/embedded-survey/{survey_id}`

```rust
103:         for (qid, set) in &self.multi_answers {
104:             let mut vals: Vec<Value> = set.iter().cloned().map(Value::String).collect();
105:             vals.sort_by(|a, b| a.as_str().cmp(&b.as_str()));
106:             map.insert(qid.clone(), Value::Array(vals));
107:         }
108:         for (qid, text) in &self.text_answers {
109:             map.insert(format!("{qid}_TEXT"), Value::String(text.clone()));
110:         }
111:         Value::Object(map)
112:     }
113: }
114: 
115: /// `GET /users/@me/embedded-survey/{surveyId}` (module 215978 / 669700).
116: pub(crate) fn fetch_survey_request(survey_id: &str) -> Request {
117:     Request::Rest {
118:         key: Some(SURVEY_FETCH_KEY.to_owned()),
119:         method: reqwest::Method::GET,
120:         route: format!("/users/@me/embedded-survey/{survey_id}"),
121:         body: None,
122:     }
123: }
124: 
125: /// `POST /users/@me/embedded-surveys/{surveyId}/responses` (module 215978 / 669700).
126: pub(crate) fn submit_survey_request(survey_id: &str, values: &Value) -> Request {
127:     Request::Rest {
128:         key: Some(SURVEY_SUBMIT_KEY.to_owned()),
129:         method: reqwest::Method::POST,
130:         route: format!("/users/@me/embedded-surveys/{survey_id}/responses"),
131:         body: Some(json!({ "values_json": values.to_string() })),
132:     }
133: }
134: 
135: impl Root {
136:     /// Opens the Discord Research Survey modal (`215978`) and fetches survey details.
137:     #[allow(dead_code)]
138:     pub(super) fn open_research_survey(&mut self, survey_id: String, cx: &mut Context<Self>) {
139:         let _ = self.requests.send(fetch_survey_request(&survey_id));
140:         self.research_survey_modal = Some(ResearchSurveyModal {
141:             survey_id,
142:             phase: SurveyPhase::Loading,
143:             pages: Vec::new(),
144:             page_index: 0,
145:             single_answers: HashMap::new(),
146:             multi_answers: HashMap::new(),
147:             text_answers: HashMap::new(),
148:             submitting: false,
```

### /api/users/@me/embedded-surveys/:id/responses

- Gravecord: `app\src\ui\research_survey.rs:130`
- Route string: `/users/@me/embedded-surveys/{survey_id}/responses`

```rust
113: }
114: 
115: /// `GET /users/@me/embedded-survey/{surveyId}` (module 215978 / 669700).
116: pub(crate) fn fetch_survey_request(survey_id: &str) -> Request {
117:     Request::Rest {
118:         key: Some(SURVEY_FETCH_KEY.to_owned()),
119:         method: reqwest::Method::GET,
120:         route: format!("/users/@me/embedded-survey/{survey_id}"),
121:         body: None,
122:     }
123: }
124: 
125: /// `POST /users/@me/embedded-surveys/{surveyId}/responses` (module 215978 / 669700).
126: pub(crate) fn submit_survey_request(survey_id: &str, values: &Value) -> Request {
127:     Request::Rest {
128:         key: Some(SURVEY_SUBMIT_KEY.to_owned()),
129:         method: reqwest::Method::POST,
130:         route: format!("/users/@me/embedded-surveys/{survey_id}/responses"),
131:         body: Some(json!({ "values_json": values.to_string() })),
132:     }
133: }
134: 
135: impl Root {
136:     /// Opens the Discord Research Survey modal (`215978`) and fetches survey details.
137:     #[allow(dead_code)]
138:     pub(super) fn open_research_survey(&mut self, survey_id: String, cx: &mut Context<Self>) {
139:         let _ = self.requests.send(fetch_survey_request(&survey_id));
140:         self.research_survey_modal = Some(ResearchSurveyModal {
141:             survey_id,
142:             phase: SurveyPhase::Loading,
143:             pages: Vec::new(),
144:             page_index: 0,
145:             single_answers: HashMap::new(),
146:             multi_answers: HashMap::new(),
147:             text_answers: HashMap::new(),
148:             submitting: false,
149:         });
150:         cx.notify();
151:     }
152: 
153:     /// Handles REST answers for `SURVEY_FETCH_KEY` and `SURVEY_SUBMIT_KEY`.
154:     pub(super) fn handle_research_survey_response(
155:         &mut self,
156:         key: &str,
157:         body: &Value,
158:         cx: &mut Context<Self>,
```

### /api/users/@me/achievements/unread-state

- Gravecord: `app\src\ui\shop.rs:2896`
- Route string: `/users/@me/achievements/unread-state`

```rust
2879:             promotion: None,
2880:         }
2881:     }
2882: }
2883: 
2884: /// A shop request's key without its ids, for the logs: `shop:skus:<first>:<count>` is `shop:skus`.
2885: fn shop_request_kind(key: &str) -> &str {
2886:     match key.match_indices(':').nth(1) {
2887:         Some((at, _)) => &key[..at],
2888:         None => key,
2889:     }
2890: }
2891: 
2892: /// The experiment that turns on Orb achievements (`Hy` of module 362862).
2893: const ORBCHIEVEMENTS_EXPERIMENT: &str = "2026-07-orbchievements";
2894: 
2895: /// `ORB_USER_CHALLENGES_UNREAD_STATE`.
2896: const ORB_UNREAD_ROUTE: &str = "/users/@me/achievements/unread-state";
2897: 
2898: /// Whether the unread state asks for the dot: a new achievement not yet seen, or one earned and not claimed
2899: /// (`hasUnreadUpdate` of store 673125 before the challenges themselves are loaded).
2900: fn orb_unread(body: &serde_json::Value) -> bool {
2901:     body["has_unread_new_achievement"] == true || body["has_unclaimed_achievements"] == true
2902: }
2903: 
2904: /// The Browse entry of an earned targeted offer (`hY8Ft1`).
2905: const OFFER_ELIGIBLE: &str = "Offer Eligible";
2906: 
2907: /// The icon of a promotion's tab (`s` of module 22007): `TagIcon`, `NitroWheelIcon` or `OrbsIcon`.
2908: fn nav_icon(name: Option<&str>) -> Option<&'static str> {
2909:     match name? {
2910:         "TAG" => Some("shop_tag"),
2911:         "NITRO" => Some("nitro_wheel"),
2912:         "ORBS" => Some("shop_orb_18"),
2913:         _ => None,
2914:     }
2915: }
2916: 
2917: /// The BETA badge of the Game Servers option (`BadgeType.BETA`, the secondary variant).
2918: fn beta_badge() -> impl IntoElement {
2919:     div()
2920:         .h(px(16.))
2921:         .px(px(6.))
2922:         .rounded(px(8.))
2923:         .bg(color("--background-mod-strong"))
2924:         .flex()
```

### /api/users/:id/sessions/:id/activities/:id/metadata

- Gravecord: `app\src\ui\user_activity_card.rs:219`
- Route string: `/users/{user_id}/sessions/{session_id}/activities/{app}/metadata`

```rust
202:     },
203:     NotifyMe,
204:     CustomButton {
205:         index: usize,
206:         label: String,
207:         url: Option<String>,
208:     },
209: }
210: 
211: /// Module 961272 (`729937`): `GET /users/{userId}/sessions/{sessionId}/activities/{appId}/metadata`.
212: #[allow(dead_code)]
213: pub(crate) fn activity_metadata_route(
214:     user_id: &str,
215:     session_id: &str,
216:     application_id: Option<&str>,
217: ) -> String {
218:     let app = application_id.unwrap_or("0");
219:     format!("/users/{user_id}/sessions/{session_id}/activities/{app}/metadata")
220: }
221: 
222: /// Module 961272 (`ep`): resolves the ordered action list for `UserActivityCardData`.
223: pub(crate) fn resolve_user_activity_actions(
224:     data: &UserActivityCardData,
225: ) -> (bool, Vec<UserActivityAction>) {
226:     let spec = &data.actions;
227:     // Branch 1: non-rich Console Connect (Xbox / PlayStation Network).
228:     if !spec.is_rich
229:         && !spec.platform_connected
230:         && let Some(p) = data.platform.as_deref()
231:     {
232:         match p.to_ascii_lowercase().as_str() {
233:             "xbox" => {
234:                 return (
235:                     false,
236:                     vec![UserActivityAction::ConnectConsole {
237:                         platform: "Xbox",
238:                         icon: "activity_connect_xbox",
239:                     }],
240:                 );
241:             }
242:             "ps4" | "ps5" | "playstation" => {
243:                 return (
244:                     false,
245:                     vec![UserActivityAction::ConnectConsole {
246:                         platform: "PlayStation Network",
247:                         icon: "activity_connect_playstation",
```

## quests (13)

### /api/quests/creatives/:id/claim-reward

- Gravecord: `app\src\ui\quests.rs:1018`
- Route string: `/quests/creatives/{bounty_id}/claim-reward`

```rust
1001:                             self.show_success_toast(dc_intl::t("EMp8/M").to_owned(), cx);
1002:                         }
1003:                     } else if let Some((challenge, invalid_retry)) =
1004:                         super::rest_captcha::parse_captcha_response(&body)
1005:                     {
1006:                         let req_body = self
1007:                             .quests
1008:                             .pending_bounty_claims
1009:                             .get(bounty_id)
1010:                             .cloned()
1011:                             .unwrap_or_else(|| serde_json::json!({}));
1012:                         let retry_note = super::rest_captcha::invalid_retry_note(invalid_retry);
1013:                         self.open_rest_captcha(
1014:                             challenge,
1015:                             super::rest_captcha::PendingRestRequest {
1016:                                 key: key.to_owned(),
1017:                                 method: reqwest::Method::POST,
1018:                                 route: format!("/quests/creatives/{bounty_id}/claim-reward"),
1019:                                 body: Some(req_body),
1020:                                 rest_context: None,
1021:                                 context: super::rest_captcha::CaptchaContext::QuestBountyClaim {
1022:                                     bounty_id: bounty_id.to_owned(),
1023:                                 },
1024:                             },
1025:                             retry_note,
1026:                             cx,
1027:                         );
1028:                     } else {
1029:                         self.quests.pending_bounty_claims.remove(bounty_id);
1030:                         if let Some(v) = self.quests.video_modal.as_mut()
1031:                             && v.quest_id == bounty_id
1032:                         {
1033:                             v.claim_error = true;
1034:                         }
1035:                         let msg = super::rest_captcha::extract_rest_error_message(
1036:                             &body,
1037:                             dc_intl::t("uLjCfn"),
1038:                         );
1039:                         self.put_app_toast(msg, false, cx);
1040:                     }
1041:                 } else if let Some(qid) = key.strip_prefix("quests:dismiss:") {
1042:                     if !failed {
1043:                         self.apply_quest_rest_status(qid, &body);
1044:                     }
1045:                     // The bar shows whatever the server picks once the dismissal is recorded: often nothing.
1046:                     self.request_bar_decision();
```

### /api/quests/:id/video-progress

- Gravecord: `app\src\ui\quests.rs:4319`
- Route string: `/quests/{quest_id}/video-progress`

```rust
4302:             self.with_tip(
4303:                 format!("{id}-tip"),
4304:                 super::tooltip::Tip::text(tip, super::tooltip::Side::Top),
4305:                 btn,
4306:                 cx,
4307:             )
4308:             .into_any_element()
4309:         } else {
4310:             btn.into_any_element()
4311:         }
4312:     }
4313: 
4314:     /// Reports video quest watch progress (`POST /quests/{questId}/video-progress`, module 343559.uI / 767868).
4315:     fn report_video_quest_progress(&self, quest_id: &str, timestamp: f64) {
4316:         let _ = self.requests.send(Request::Rest {
4317:             key: Some(format!("quests:video-progress:{quest_id}")),
4318:             method: reqwest::Method::POST,
4319:             route: format!("/quests/{quest_id}/video-progress"),
4320:             body: Some(serde_json::json!({ "timestamp": timestamp })),
4321:         });
4322:     }
4323: 
4324:     /// Renders the Video Quest Player modal, persistent top-right share overlay (`WmfZHZ`/`RDE0Sc`/`+5kSoW`),
4325:     /// unsupported fallback (`rStN/7` desktop / `E1du/q` web), and end screen (`mxaHfx`, module 767868).
4326:     pub(in crate::ui) fn video_quest_modal_layer(
4327:         &self,
4328:         cx: &mut Context<Self>,
4329:     ) -> Option<AnyElement> {
4330:         let modal = self.quests.video_modal.as_ref()?;
4331:         let _share_aria = dc_intl::t("RDE0Sc");
4332:         let _web_unsupported = dc_intl::t("E1du/q");
4333:         let share_url = format!("https://discord.com/quests/{}", modal.quest_id);
4334:         let qid_end = modal.quest_id.clone();
4335:         let duration = modal.duration_secs.max(1);
4336:         let remaining = modal.target_secs.max(1).saturating_sub(modal.watch_secs);
4337:         let pct = ((modal.watch_secs as f32) / (duration as f32)).clamp(0., 1.);
4338:         let cta_link = modal.cta_link.clone();
4339:         let cta_link_footer = modal.cta_link.clone();
4340:         let end_subtitle = if modal.subtitle.is_empty() {
4341:             dc_intl::t("mxaHfx").to_owned()
4342:         } else {
4343:             modal.subtitle.clone()
4344:         };
4345:         let is_bounty = modal.bounty_orbs.is_some();
4346:         let bounty_orbs = modal.bounty_orbs.unwrap_or(50);
4347:         let orbs_balance = self
```

### /api/quests/:id/enroll

- Gravecord: `app\src\ui\quest_activity_header.rs:45`
- Route string: `/quests/{quest_id}/enroll`

```rust
28:     pub quest_name: String,
29:     pub task_summary: String,
30:     pub enrolled: bool,
31:     pub progress_pct: u8,
32:     pub show_coachmark: bool,
33:     pub show_popout: bool,
34:     /// Module 113273: Unenrolled Quest Enrollment Modal (`IrNgN4`, `V3NSJx`, `l7E81v`).
35:     pub show_unenrolled_modal: bool,
36:     pub dismissed_unenrolled_modal: bool,
37:     pub enrolling: bool,
38: }
39: 
40: /// `POST /quests/{questId}/enroll` (module 131862 / 343559).
41: pub(crate) fn enroll_quest_request(quest_id: &str) -> Request {
42:     Request::Rest {
43:         key: Some(QUEST_ACTIVITY_ENROLL_KEY.to_owned()),
44:         method: reqwest::Method::POST,
45:         route: format!("/quests/{quest_id}/enroll"),
46:         body: Some(json!({ "location": 11 })),
47:     }
48: }
49: 
50: impl Root {
51:     /// Renders the Quest Activity Header + Coachmark / Detail Popout overlay (`131862`).
52:     pub(super) fn quest_activity_header_layer(&self, cx: &mut Context<Self>) -> Option<AnyElement> {
53:         if super::plugin_hooks::questify::disables_everything() {
54:             return None;
55:         }
56:         let state = self.quest_activity_header.as_ref()?;
57:         let quest_id = state.quest_id.clone();
58:         let quest_id_claim = state.quest_id.clone();
59:         let title = dc_intl::format(
60:             "EAYZAr",
61:             &[("questName", Arg::Str(Cow::Borrowed(&state.quest_name)))],
62:         );
63:         let pct = state.progress_pct.min(100);
64:         let fill_w = (260. * (f32::from(pct) / 100.)).clamp(0., 260.);
65: 
66:         // 48px Quest Activity Header bar (`header_Sh_Ht6`)
67:         let header_bar = div()
68:             .id("quest-activity-header-bar")
69:             .w(px(740.))
70:             .h(px(48.))
71:             .px(px(12.))
72:             .rounded(px(10.))
73:             .bg(color("--background-base-lowest"))
```

### /api/quests/creatives/:id/dismiss

- Gravecord: `app\src\ui\quest_bar.rs:1473`
- Route string: `/quests/creatives/{bounty_id}/dismiss`

```rust
1456:                 )
1457:                 .child(
1458:                     div()
1459:                         .id("bounty-hide-this")
1460:                         .cursor_pointer()
1461:                         .hover(|s| s.bg(color("--background-mod-subtle")))
1462:                         .px(px(10.))
1463:                         .py(px(7.))
1464:                         .rounded(px(6.))
1465:                         .text_size(px(13.))
1466:                         .font_weight(FontWeight(500.))
1467:                         .text_color(color("--text-feedback-critical"))
1468:                         .child(dc_intl::t("NN79E9"))
1469:                         .on_click(cx.listener(move |this, _, _, cx| {
1470:                             let _ = this.requests.send(crate::net::Request::Rest {
1471:                                 key: Some("quests:bounty-dismiss".to_owned()),
1472:                                 method: reqwest::Method::POST,
1473:                                 route: format!("/quests/creatives/{bounty_id}/dismiss"),
1474:                                 body: Some(serde_json::json!({ "ad_creative_type": "BOUNTY" })),
1475:                             });
1476:                             this.quest_bar_bounty = None;
1477:                             cx.notify();
1478:                         })),
1479:                 )
1480:         });
1481: 
1482:         Some(
1483:             gpui::deferred(
1484:                 div()
1485:                     .id("quest-bar-bounty-backdrop")
1486:                     .occlude()
1487:                     .absolute()
1488:                     .inset_0()
1489:                     .bg(rgba(0x00000080))
1490:                     .flex()
1491:                     .items_center()
1492:                     .justify_center()
1493:                     .gap(px(12.))
1494:                     .on_click(cx.listener(|this, _, _, cx| {
1495:                         this.quest_bar_bounty = None;
1496:                         cx.notify();
1497:                     }))
1498:                     .child(
1499:                         div()
1500:                             .id("quest-bar-bounty-card")
1501:                             .w(px(280.))
```

### /api/quests/:id/console/start

- Gravecord: `app\src\ui\quest_connection_helper.rs:36`
- Route string: `/quests/{quest_id}/console/start`

```rust
19: 
20: pub(crate) const CONSOLE_START_KEY: &str = "quests:console-start";
21: 
22: #[derive(Clone, Debug)]
23: pub(crate) struct QuestConnectionHelperModal {
24:     pub quest_id: String,
25:     pub game_title: String,
26:     pub refreshing: bool,
27:     pub game_detected_on_console: bool,
28:     pub error_hints: Vec<String>,
29: }
30: 
31: /// `POST /quests/{questId}/console/start` (module 988436 / 343559).
32: pub(crate) fn console_start_request(quest_id: &str) -> Request {
33:     Request::Rest {
34:         key: Some(CONSOLE_START_KEY.to_owned()),
35:         method: reqwest::Method::POST,
36:         route: format!("/quests/{quest_id}/console/start"),
37:         body: Some(json!({})),
38:     }
39: }
40: 
41: impl Root {
42:     /// Opens the Quest Connection Helper modal (`988436`) for `quest_id`.
43:     pub(super) fn open_quest_connection_helper(
44:         &mut self,
45:         quest_id: &str,
46:         refresh: bool,
47:         cx: &mut Context<Self>,
48:     ) {
49:         let game_title = self
50:             .quests
51:             .store
52:             .quests
53:             .iter()
54:             .find(|q| q.id == quest_id)
55:             .map(|q| q.config.game_title.clone())
56:             .filter(|s| !s.is_empty())
57:             .unwrap_or_else(|| "Quest Game".to_owned());
58:         if refresh {
59:             let _ = self.requests.send(console_start_request(quest_id));
60:         }
61:         self.quest_connection_helper = Some(QuestConnectionHelperModal {
62:             quest_id: quest_id.to_owned(),
63:             game_title,
64:             refreshing: refresh,
```

### /api/quests/:id/claim-reward

- Gravecord: `app\src\ui\quest_reward_modal.rs:32`
- Route string: `/quests/{quest_id}/claim-reward`

```rust
15: 
16: use super::{Root, color, icon, quest_split_modal};
17: use crate::net::Request;
18: use dc_intl::Arg;
19: use gpui::{
20:     AnyElement, Context, FontWeight, HighlightStyle, IntoElement, StyledText, deferred, div,
21:     linear_color_stop, linear_gradient, prelude::*, px, rgba,
22: };
23: use serde_json::json;
24: use std::borrow::Cow;
25: 
26: /// `POST /quests/{questId}/claim-reward` (module 639852 / 343559).
27: #[allow(dead_code)]
28: pub(crate) fn claim_quest_reward_request(quest_id: &str) -> Request {
29:     Request::Rest {
30:         key: Some(format!("quest:claim-reward:{quest_id}")),
31:         method: reqwest::Method::POST,
32:         route: format!("/quests/{quest_id}/claim-reward"),
33:         body: Some(json!({ "platform": 0, "location": 4 })),
34:     }
35: }
36: 
37: /// `GET /quests/{questId}/reward-code` (module 639852 / 343559).
38: pub(crate) fn fetch_quest_reward_code_request(quest_id: &str) -> Request {
39:     Request::Rest {
40:         key: Some(format!("quest:reward-code:{quest_id}")),
41:         method: reqwest::Method::GET,
42:         route: format!("/quests/{quest_id}/reward-code"),
43:         body: None,
44:     }
45: }
46: 
47: fn claim_instructions_link_styled() -> StyledText {
48:     let runs = dc_intl::format_runs("ESmp2+", &[]);
49:     let mut text = String::new();
50:     let mut highlights = Vec::new();
51:     for (chunk, hook) in runs {
52:         let start = text.len();
53:         text.push_str(&chunk);
54:         if hook.as_deref() == Some("$link") && start < text.len() {
55:             highlights.push((
56:                 start..text.len(),
57:                 HighlightStyle {
58:                     color: Some(color("--text-link").into()),
59:                     ..HighlightStyle::default()
60:                 },
```

### /api/quests/:id/reward-code

- Gravecord: `app\src\ui\quest_reward_modal.rs:42`
- Route string: `/quests/{quest_id}/reward-code`

```rust
25: 
26: /// `POST /quests/{questId}/claim-reward` (module 639852 / 343559).
27: #[allow(dead_code)]
28: pub(crate) fn claim_quest_reward_request(quest_id: &str) -> Request {
29:     Request::Rest {
30:         key: Some(format!("quest:claim-reward:{quest_id}")),
31:         method: reqwest::Method::POST,
32:         route: format!("/quests/{quest_id}/claim-reward"),
33:         body: Some(json!({ "platform": 0, "location": 4 })),
34:     }
35: }
36: 
37: /// `GET /quests/{questId}/reward-code` (module 639852 / 343559).
38: pub(crate) fn fetch_quest_reward_code_request(quest_id: &str) -> Request {
39:     Request::Rest {
40:         key: Some(format!("quest:reward-code:{quest_id}")),
41:         method: reqwest::Method::GET,
42:         route: format!("/quests/{quest_id}/reward-code"),
43:         body: None,
44:     }
45: }
46: 
47: fn claim_instructions_link_styled() -> StyledText {
48:     let runs = dc_intl::format_runs("ESmp2+", &[]);
49:     let mut text = String::new();
50:     let mut highlights = Vec::new();
51:     for (chunk, hook) in runs {
52:         let start = text.len();
53:         text.push_str(&chunk);
54:         if hook.as_deref() == Some("$link") && start < text.len() {
55:             highlights.push((
56:                 start..text.len(),
57:                 HighlightStyle {
58:                     color: Some(color("--text-link").into()),
59:                     ..HighlightStyle::default()
60:                 },
61:             ));
62:         }
63:     }
64:     StyledText::new(text).with_highlights(highlights)
65: }
66: 
67: /// Code Claim Instructions sub-modal (module 639852 `U`: `NkZ7OU`, `srzsU2`, `+zx47d`, `/g10LC`).
68: #[derive(Clone, Debug)]
69: pub(crate) struct QuestCodeInstructionsModal {
70:     pub reward_code: String,
```

### /api/quests/:id/heartbeat

- Gravecord: `crates\dc-state\src\quests.rs:2042`
- Route string: `/quests/{quest_id}/heartbeat`

```rust
2025:             "platform": platform,
2026:             "location": location,
2027:             "is_targeted": false,
2028:             "metadata_sealed": metadata_sealed,
2029:             "traffic_metadata_sealed": traffic_metadata_sealed,
2030:         })),
2031:     }
2032: }
2033: 
2034: /// Progress of a desktop play or stream task: `POST /quests/{id}/heartbeat` (`sendHeartbeat`).
2035: pub fn heartbeat_request(
2036:     quest_id: &str,
2037:     stream_key: &str,
2038:     application_id: Option<&str>,
2039: ) -> QuestRequest {
2040:     QuestRequest {
2041:         method: "POST",
2042:         route: format!("/quests/{quest_id}/heartbeat"),
2043:         body: Some(json!({
2044:             "stream_key": stream_key,
2045:             "application_id": application_id,
2046:             "terminal": false,
2047:             "executable_path": null,
2048:             "executable_fingerprint": null,
2049:         })),
2050:     }
2051: }
2052: 
2053: /// Progress of a desktop play, console, stream, or activity task with an explicit `terminal` flag:
2054: /// `POST /quests/{id}/heartbeat`.
2055: pub fn heartbeat_request_with_terminal(
2056:     quest_id: &str,
2057:     stream_key: Option<&str>,
2058:     application_id: Option<&str>,
2059:     terminal: bool,
2060: ) -> QuestRequest {
2061:     let mut body = serde_json::Map::new();
2062:     if let Some(stream_key) = stream_key.filter(|s| !s.is_empty()) {
2063:         body.insert("stream_key".to_owned(), Value::from(stream_key));
2064:     }
2065:     if let Some(application_id) = application_id.filter(|s| !s.is_empty()) {
2066:         body.insert("application_id".to_owned(), Value::from(application_id));
2067:     }
2068:     body.insert("terminal".to_owned(), Value::Bool(terminal));
2069:     QuestRequest {
2070:         method: "POST",
```

### /api/quests/:id/dismissible-content/:id/dismiss

- Gravecord: `crates\dc-state\src\quests.rs:2123`
- Route string: `/quests/{quest_id}/dismissible-content/{quest_content}/dismiss`

```rust
2106:         route: format!("/quests/{quest_id}/video-progress"),
2107:         body: Some(json!({"timestamp": timestamp})),
2108:     }
2109: }
2110: 
2111: /// Dismiss a quest surface (`343559.g5`): `POST /quests/{questId}/dismissible-content/{questContent}/dismiss`.
2112: pub fn dismiss_content_request(quest_id: &str, quest_content: u64) -> QuestRequest {
2113:     dismiss_content_request_with_metadata(quest_id, quest_content, None)
2114: }
2115: 
2116: pub fn dismiss_content_request_with_metadata(
2117:     quest_id: &str,
2118:     quest_content: u64,
2119:     traffic_metadata_sealed: Option<&str>,
2120: ) -> QuestRequest {
2121:     QuestRequest {
2122:         method: "POST",
2123:         route: format!("/quests/{quest_id}/dismissible-content/{quest_content}/dismiss"),
2124:         body: Some(json!({
2125:             "is_targeted": false,
2126:             "traffic_metadata_sealed": traffic_metadata_sealed,
2127:         })),
2128:     }
2129: }
2130: 
2131: /// Start console heartbeat (`343559.js` `QUEST_ON_CONSOLE_START`): `POST /quests/{id}/console/start`.
2132: pub fn console_start_request(quest_id: &str, preview: bool) -> QuestRequest {
2133:     let route = if preview {
2134:         format!("/quests/{quest_id}/console/start?preview=true")
2135:     } else {
2136:         format!("/quests/{quest_id}/console/start")
2137:     };
2138:     QuestRequest {
2139:         method: "POST",
2140:         route,
2141:         body: Some(json!({})),
2142:     }
2143: }
2144: 
2145: /// Stop console heartbeat (`343559.js` `QUEST_ON_CONSOLE_STOP`): `POST /quests/{id}/console/stop`.
2146: pub fn console_stop_request(quest_id: &str) -> QuestRequest {
2147:     QuestRequest {
2148:         method: "POST",
2149:         route: format!("/quests/{quest_id}/console/stop"),
2150:         body: Some(json!({})),
2151:     }
```

### /api/quests/:id/console/stop

- Gravecord: `crates\dc-state\src\quests.rs:2149`
- Route string: `/quests/{quest_id}/console/stop`

```rust
2132: pub fn console_start_request(quest_id: &str, preview: bool) -> QuestRequest {
2133:     let route = if preview {
2134:         format!("/quests/{quest_id}/console/start?preview=true")
2135:     } else {
2136:         format!("/quests/{quest_id}/console/start")
2137:     };
2138:     QuestRequest {
2139:         method: "POST",
2140:         route,
2141:         body: Some(json!({})),
2142:     }
2143: }
2144: 
2145: /// Stop console heartbeat (`343559.js` `QUEST_ON_CONSOLE_STOP`): `POST /quests/{id}/console/stop`.
2146: pub fn console_stop_request(quest_id: &str) -> QuestRequest {
2147:     QuestRequest {
2148:         method: "POST",
2149:         route: format!("/quests/{quest_id}/console/stop"),
2150:         body: Some(json!({})),
2151:     }
2152: }
2153: 
2154: /// Preview control: `DELETE /quests/{id}/preview/dismissibility` (`270045.js`).
2155: pub fn preview_reset_dismissibility_request(quest_id: &str) -> QuestRequest {
2156:     QuestRequest {
2157:         method: "DELETE",
2158:         route: format!("/quests/{quest_id}/preview/dismissibility"),
2159:         body: None,
2160:     }
2161: }
2162: 
2163: /// Preview control: `DELETE /quests/{id}/preview/status` (`270045.js`).
2164: pub fn preview_reset_status_request(quest_id: &str) -> QuestRequest {
2165:     QuestRequest {
2166:         method: "DELETE",
2167:         route: format!("/quests/{quest_id}/preview/status"),
2168:         body: None,
2169:     }
2170: }
2171: 
2172: /// Preview control: `POST /quests/{id}/preview/complete` `{ percent }` (`270045.js`).
2173: pub fn preview_complete_request(quest_id: &str, percent: f64) -> QuestRequest {
2174:     QuestRequest {
2175:         method: "POST",
2176:         route: format!("/quests/{quest_id}/preview/complete"),
2177:         body: Some(json!({ "percent": percent.clamp(0.0, 1.0) })),
```

### /api/quests/:id/preview/dismissibility

- Gravecord: `crates\dc-state\src\quests.rs:2158`
- Route string: `/quests/{quest_id}/preview/dismissibility`

```rust
2141:         body: Some(json!({})),
2142:     }
2143: }
2144: 
2145: /// Stop console heartbeat (`343559.js` `QUEST_ON_CONSOLE_STOP`): `POST /quests/{id}/console/stop`.
2146: pub fn console_stop_request(quest_id: &str) -> QuestRequest {
2147:     QuestRequest {
2148:         method: "POST",
2149:         route: format!("/quests/{quest_id}/console/stop"),
2150:         body: Some(json!({})),
2151:     }
2152: }
2153: 
2154: /// Preview control: `DELETE /quests/{id}/preview/dismissibility` (`270045.js`).
2155: pub fn preview_reset_dismissibility_request(quest_id: &str) -> QuestRequest {
2156:     QuestRequest {
2157:         method: "DELETE",
2158:         route: format!("/quests/{quest_id}/preview/dismissibility"),
2159:         body: None,
2160:     }
2161: }
2162: 
2163: /// Preview control: `DELETE /quests/{id}/preview/status` (`270045.js`).
2164: pub fn preview_reset_status_request(quest_id: &str) -> QuestRequest {
2165:     QuestRequest {
2166:         method: "DELETE",
2167:         route: format!("/quests/{quest_id}/preview/status"),
2168:         body: None,
2169:     }
2170: }
2171: 
2172: /// Preview control: `POST /quests/{id}/preview/complete` `{ percent }` (`270045.js`).
2173: pub fn preview_complete_request(quest_id: &str, percent: f64) -> QuestRequest {
2174:     QuestRequest {
2175:         method: "POST",
2176:         route: format!("/quests/{quest_id}/preview/complete"),
2177:         body: Some(json!({ "percent": percent.clamp(0.0, 1.0) })),
2178:     }
2179: }
2180: 
2181: #[cfg(test)]
2182: mod tests {
2183:     #[test]
2184:     fn the_home_hero_reads_its_picture_and_video_from_the_decision() {
2185:         let body = serde_json::json!({"decisions": [{"creative": {
2186:             "creative_type": 2,
```

### /api/quests/:id/preview/status

- Gravecord: `crates\dc-state\src\quests.rs:2167`
- Route string: `/quests/{quest_id}/preview/status`

```rust
2150:         body: Some(json!({})),
2151:     }
2152: }
2153: 
2154: /// Preview control: `DELETE /quests/{id}/preview/dismissibility` (`270045.js`).
2155: pub fn preview_reset_dismissibility_request(quest_id: &str) -> QuestRequest {
2156:     QuestRequest {
2157:         method: "DELETE",
2158:         route: format!("/quests/{quest_id}/preview/dismissibility"),
2159:         body: None,
2160:     }
2161: }
2162: 
2163: /// Preview control: `DELETE /quests/{id}/preview/status` (`270045.js`).
2164: pub fn preview_reset_status_request(quest_id: &str) -> QuestRequest {
2165:     QuestRequest {
2166:         method: "DELETE",
2167:         route: format!("/quests/{quest_id}/preview/status"),
2168:         body: None,
2169:     }
2170: }
2171: 
2172: /// Preview control: `POST /quests/{id}/preview/complete` `{ percent }` (`270045.js`).
2173: pub fn preview_complete_request(quest_id: &str, percent: f64) -> QuestRequest {
2174:     QuestRequest {
2175:         method: "POST",
2176:         route: format!("/quests/{quest_id}/preview/complete"),
2177:         body: Some(json!({ "percent": percent.clamp(0.0, 1.0) })),
2178:     }
2179: }
2180: 
2181: #[cfg(test)]
2182: mod tests {
2183:     #[test]
2184:     fn the_home_hero_reads_its_picture_and_video_from_the_decision() {
2185:         let body = serde_json::json!({"decisions": [{"creative": {
2186:             "creative_type": 2,
2187:             "creative_content": {
2188:                 "id": "9",
2189:                 "hero_image": "quests/9/hero.png",
2190:                 "hero_video": "https://cdn.discordapp.com/quests/9/hero.mp4?a=1",
2191:             },
2192:         }}]});
2193:         let hero = HomeHero::from_decisions(&body).unwrap();
2194:         assert_eq!(
2195:             hero.hero_image,
```

### /api/quests/:id/preview/complete

- Gravecord: `crates\dc-state\src\quests.rs:2176`
- Route string: `/quests/{quest_id}/preview/complete`

```rust
2159:         body: None,
2160:     }
2161: }
2162: 
2163: /// Preview control: `DELETE /quests/{id}/preview/status` (`270045.js`).
2164: pub fn preview_reset_status_request(quest_id: &str) -> QuestRequest {
2165:     QuestRequest {
2166:         method: "DELETE",
2167:         route: format!("/quests/{quest_id}/preview/status"),
2168:         body: None,
2169:     }
2170: }
2171: 
2172: /// Preview control: `POST /quests/{id}/preview/complete` `{ percent }` (`270045.js`).
2173: pub fn preview_complete_request(quest_id: &str, percent: f64) -> QuestRequest {
2174:     QuestRequest {
2175:         method: "POST",
2176:         route: format!("/quests/{quest_id}/preview/complete"),
2177:         body: Some(json!({ "percent": percent.clamp(0.0, 1.0) })),
2178:     }
2179: }
2180: 
2181: #[cfg(test)]
2182: mod tests {
2183:     #[test]
2184:     fn the_home_hero_reads_its_picture_and_video_from_the_decision() {
2185:         let body = serde_json::json!({"decisions": [{"creative": {
2186:             "creative_type": 2,
2187:             "creative_content": {
2188:                 "id": "9",
2189:                 "hero_image": "quests/9/hero.png",
2190:                 "hero_video": "https://cdn.discordapp.com/quests/9/hero.mp4?a=1",
2191:             },
2192:         }}]});
2193:         let hero = HomeHero::from_decisions(&body).unwrap();
2194:         assert_eq!(
2195:             hero.hero_image,
2196:             "https://cdn.discordapp.com/quests/9/hero.png"
2197:         );
2198:         assert_eq!(
2199:             hero.poster(),
2200:             "https://cdn.discordapp.com/quests/9/hero.mp4?a=1&format=webp"
2201:         );
2202:         assert_eq!(
2203:             home_hero_route(),
2204:             "/quests/get-decisions?placement=3&num_decisions_requested=1"
```

## guilds (7)

### /api/guilds/:id/skus/:id

- Gravecord: `app\src\ui\boost_page.rs:535`
- Route string: `/guilds/{guild_id}/skus/{sku_id}`

```rust
518: pub(crate) fn powerup_settings_page_for_sku(sku_id: &str) -> super::server_settings::Page {
519:     match sku_id {
520:         SKU_SERVER_TAG => super::server_settings::Page::Tag,
521:         SKU_ROLE_STYLES => super::server_settings::Page::Roles,
522:         _ => super::server_settings::Page::BoostPerks,
523:     }
524: }
525: 
526: /// Builds `POST` or `DELETE /guilds/{guildId}/skus/{skuId}` (`GUILD_POWERUP_TOGGLE`, module 945942 / 533993 / 722523).
527: pub(super) fn toggle_guild_powerup_request(guild_id: Id, sku_id: &str, enable: bool) -> Request {
528:     Request::Rest {
529:         key: Some(format!("guild-powerup-toggle:{guild_id}:{sku_id}")),
530:         method: if enable {
531:             reqwest::Method::POST
532:         } else {
533:             reqwest::Method::DELETE
534:         },
535:         route: format!("/guilds/{guild_id}/skus/{sku_id}"),
536:         body: enable.then(|| serde_json::json!({})),
537:     }
538: }
539: 
540: /// The page's open state: where it is scrolled and which FAQ row is open.
541: pub(super) struct BoostPage {
542:     pub scroll: ScrollHandle,
543:     /// The open FAQ row; one at a time (module 232122: `onClick: setOpen(open === index ? null : index)`).
544:     pub faq_open: Option<usize>,
545:     /// `.headerGradient_0jpYct`.
546:     header_gradient: Arc<RenderImage>,
547:     /// `.card_RL7BaR`'s radial glow, one image for both perk cards.
548:     card_glow: Arc<RenderImage>,
549:     /// `.overlay_hKMjy9` over the video card's picture.
550:     video_overlay: Arc<RenderImage>,
551: }
552: 
553: const CDN: &str = "https://cdn.discordapp.com/assets/content/";
554: /// Art the page shows, from the `img`/`source` elements of `design/dom/boost/*` and module 233824: the dark theme's
555: /// still of the header video (`fallbackImage` of `ea`; the `.webm` itself is not played), the video card's
556: /// thumbnail (module 519636), the three tier gems (`el.v`, `eo.w`, `ec.H`) and the two perk illustrations (the
557: /// powerup catalog's `staticImageUrl`s).
558: const ART: [(&str, &str); 7] = [
559:     (
560:         "boost:backdrop",
561:         "f91111a24ca4c59e87a462e8a3523938628e03e3723c31e5681991a07b0acf48.png",
562:     ),
563:     (
```

### /api/guilds/:id/roles/:id/connections/unassign

- Gravecord: `app\src\ui\role_connection_verify.rs:31`
- Route string: `/guilds/{guild_id}/roles/{role_id}/connections/unassign`

```rust
14: use dc_state::Id;
15: use gpui::{
16:     AnyElement, Context, FocusHandle, FontWeight, IntoElement, MouseButton, SharedString, Window,
17:     div, prelude::*, px,
18: };
19: use serde_json::{Value, json};
20: use std::collections::BTreeMap;
21: 
22: pub(super) const ROLE_CONN_ELIGIBILITY_PREFIX: &str = "role-conn:eligibility:";
23: pub(super) const ROLE_CONN_ASSIGN_PREFIX: &str = "role-conn:assign:";
24: pub(super) const ROLE_CONN_UNASSIGN_PREFIX: &str = "role-conn:unassign:";
25: 
26: /// Module 699896 (`unassignGuildRoleConnection`): `POST /guilds/{guildId}/roles/{roleId}/connections/unassign`.
27: pub(crate) fn unassign_guild_role_connection_request(guild_id: Id, role_id: Id) -> Request {
28:     Request::Rest {
29:         key: Some(format!("{ROLE_CONN_UNASSIGN_PREFIX}{guild_id}:{role_id}")),
30:         method: reqwest::Method::POST,
31:         route: format!("/guilds/{guild_id}/roles/{role_id}/connections/unassign"),
32:         body: Some(json!({})),
33:     }
34: }
35: 
36: /// `so` of module 783419: comparison operators for role connection metadata rules.
37: #[derive(Clone, Copy, Debug, PartialEq, Eq)]
38: pub(crate) enum Operator {
39:     Equal,
40:     NotEqual,
41:     LessThan,
42:     GreaterThan,
43: }
44: 
45: impl Operator {
46:     pub(crate) fn from_code(code: u64) -> Option<Self> {
47:         match code {
48:             1 => Some(Self::LessThan),
49:             2 => Some(Self::GreaterThan),
50:             3 => Some(Self::Equal),
51:             4 => Some(Self::NotEqual),
52:             _ => None,
53:         }
54:     }
55: }
56: 
57: /// One eligibility check returned by `GET /guilds/{guild}/roles/{role}/connections/eligibility`.
58: #[derive(Clone, Debug)]
59: pub(crate) struct EligibilityCheck {
```

### /api/guilds/:id/roles/:id/connections/eligibility

- Gravecord: `app\src\ui\role_connection_verify.rs:285`
- Route string: `/guilds/{guild_id}/roles/{role_id}/connections/eligibility`

```rust
268:     ) {
269:         self.role_verify = Some(RoleConnectionVerify {
270:             guild_id,
271:             role_id,
272:             role_name,
273:             role_color,
274:             step: Step::Verify,
275:             loading: true,
276:             assigning: false,
277:             groups: Vec::new(),
278:             attempted: BTreeMap::new(),
279:             connected: None,
280:             leave_menu_open: false,
281:             focus: cx.focus_handle(),
282:         });
283:         let _ = self.requests.send(Request::Fetch {
284:             key: format!("{ROLE_CONN_ELIGIBILITY_PREFIX}{guild_id}:{role_id}"),
285:             route: format!("/guilds/{guild_id}/roles/{role_id}/connections/eligibility"),
286:         });
287:         cx.notify();
288:     }
289: 
290:     pub(super) fn close_role_connection_verify(&mut self, cx: &mut Context<Self>) {
291:         self.role_verify = None;
292:         cx.notify();
293:     }
294: 
295:     pub(super) fn role_verify_key(
296:         &mut self,
297:         key: &gpui::Keystroke,
298:         cx: &mut Context<Self>,
299:     ) -> bool {
300:         if self.role_verify.is_none() {
301:             return false;
302:         }
303:         if key.key == "escape" {
304:             self.close_role_connection_verify(cx);
305:             return true;
306:         }
307:         false
308:     }
309: 
310:     pub(super) fn role_connection_fetched(&mut self, key: &str, cx: &mut Context<Self>) {
311:         if key.starts_with(ROLE_CONN_ELIGIBILITY_PREFIX) {
312:             let body = self.fetched.get(key).cloned().unwrap_or(Value::Null);
313:             let groups = parse_eligibility_groups(&body);
```

### /api/guilds/:id/creator-monetization/ownership-transfer/onboarding

- Gravecord: `app\src\ui\server_monetization.rs:930`
- Route string: `/guilds/{guild_id}/creator-monetization/ownership-transfer/onboarding`

```rust
913: }
914: 
915: /// `GET /teams?include_payout_account_status=true` (module 75834).
916: pub(crate) fn fetch_payout_teams_request() -> Request {
917:     Request::Rest {
918:         key: Some(TEAMS_FETCH_KEY.to_owned()),
919:         method: reqwest::Method::GET,
920:         route: "/teams?include_payout_account_status=true".to_owned(),
921:         body: None,
922:     }
923: }
924: 
925: /// `POST /guilds/{guildId}/creator-monetization/ownership-transfer/onboarding` (module 75834).
926: pub(crate) fn submit_team_onboarding_request(guild_id: Id, team_id: Option<&str>) -> Request {
927:     Request::Rest {
928:         key: Some(TEAM_ONBOARDING_SUBMIT_KEY.to_owned()),
929:         method: reqwest::Method::POST,
930:         route: format!("/guilds/{guild_id}/creator-monetization/ownership-transfer/onboarding"),
931:         body: Some(json!({ "team_id": team_id })),
932:     }
933: }
934: 
935: fn team_terms_agreement_styled() -> gpui::StyledText {
936:     let runs = dc_intl::format_runs(
937:         "+ALa7+",
938:         &[
939:             (
940:                 "fullTermsUrl",
941:                 dc_intl::Arg::Str(std::borrow::Cow::Borrowed(MONETIZATION_TERMS_URL)),
942:             ),
943:             (
944:                 "creatorRevenuePolicyUrl",
945:                 dc_intl::Arg::Str(std::borrow::Cow::Borrowed(CREATOR_POLICY_URL)),
946:             ),
947:         ],
948:     );
949:     let mut text = String::new();
950:     let mut highlights = Vec::new();
951:     for (chunk, hook) in runs {
952:         let start = text.len();
953:         text.push_str(&chunk);
954:         if hook.as_deref() == Some("$link") && start < text.len() {
955:             highlights.push((
956:                 start..text.len(),
957:                 gpui::HighlightStyle {
958:                     color: Some(color("--text-link").into()),
```

### /api/guilds/:id/creator-monetization/accept-terms

- Gravecord: `app\src\ui\server_monetization.rs:1579`
- Route string: `/guilds/{gid}/creator-monetization/accept-terms`

```rust
1562:                         .h(px(38.))
1563:                         .px(px(18.))
1564:                         .rounded(px(8.))
1565:                         .bg(color("--control-primary-background-default"))
1566:                         .when(!can_go, |b| b.opacity(0.5))
1567:                         .when(can_go, |b| {
1568:                             b.cursor_pointer()
1569:                                 .hover(|s| s.bg(color("--control-primary-background-hover")))
1570:                                 .on_click(cx.listener(move |this, _, _, cx| {
1571:                                     if let Some(m) = this.monetization_onboarding_modal.as_mut() {
1572:                                         m.busy = true;
1573:                                         m.error = None;
1574:                                     }
1575:                                     let _ = this.requests.send(crate::net::Request::Rest {
1576:                                         key: Some(format!("{ONBOARDING_ACCEPT_TERMS_PREFIX}{gid}")),
1577:                                         method: reqwest::Method::POST,
1578:                                         route: format!(
1579:                                             "/guilds/{gid}/creator-monetization/accept-terms"
1580:                                         ),
1581:                                         body: None,
1582:                                     });
1583:                                     cx.notify();
1584:                                 }))
1585:                         })
1586:                         .flex()
1587:                         .items_center()
1588:                         .text_size(px(14.))
1589:                         .font_weight(FontWeight(600.))
1590:                         .text_color(color("--white"))
1591:                         .child(dc_intl::t("NL5ZNS")),
1592:                 )
1593:                 .when_some(modal.error.clone(), |col, err| {
1594:                     col.child(
1595:                         div()
1596:                             .p(px(10.))
1597:                             .rounded(px(6.))
1598:                             .bg(rgba(0xf23f421a))
1599:                             .border_1()
1600:                             .border_color(color("--status-danger"))
1601:                             .text_size(px(13.))
1602:                             .text_color(color("--text-feedback-critical"))
1603:                             .child(err),
1604:                     )
1605:                 })
1606:                 .into_any_element()
1607:         } else if modal.app_pending {
```

### /api/guilds/:id/creator-monetization/enable-requests

- Gravecord: `app\src\ui\server_monetization.rs:1665`
- Route string: `/guilds/{gid}/creator-monetization/enable-requests`

```rust
1648:                         .rounded(px(6.))
1649:                         .bg(color("--control-secondary-background-default"))
1650:                         .when(modal.busy, |b| b.opacity(0.5))
1651:                         .when(!modal.busy, |b| {
1652:                             b.cursor_pointer()
1653:                                 .hover(|s| s.bg(color("--control-secondary-background-hover")))
1654:                                 .on_click(cx.listener(move |this, _, _, cx| {
1655:                                     if let Some(m) = this.monetization_onboarding_modal.as_mut() {
1656:                                         m.busy = true;
1657:                                         m.error = None;
1658:                                     }
1659:                                     let _ = this.requests.send(crate::net::Request::Rest {
1660:                                         key: Some(format!(
1661:                                             "{ONBOARDING_ENABLE_REQUEST_PREFIX}{gid}"
1662:                                         )),
1663:                                         method: reqwest::Method::POST,
1664:                                         route: format!(
1665:                                             "/guilds/{gid}/creator-monetization/enable-requests"
1666:                                         ),
1667:                                         body: None,
1668:                                     });
1669:                                     cx.notify();
1670:                                 }))
1671:                         })
1672:                         .flex()
1673:                         .items_center()
1674:                         .text_size(px(13.))
1675:                         .font_weight(FontWeight(600.))
1676:                         .text_color(color("--text-strong"))
1677:                         .child(dc_intl::t("YKw/NQ")),
1678:                 )
1679:                 .when_some(modal.error.clone(), |col, err| {
1680:                     col.child(
1681:                         div()
1682:                             .p(px(10.))
1683:                             .rounded(px(6.))
1684:                             .bg(rgba(0xf23f421a))
1685:                             .border_1()
1686:                             .border_color(color("--status-danger"))
1687:                             .text_size(px(13.))
1688:                             .text_color(color("--text-feedback-critical"))
1689:                             .child(err),
1690:                     )
1691:                 })
1692:                 .into_any_element()
1693:         };
```

### /api/guilds/:id/products/listings/:id/attachments/:id/download

- Gravecord: `app\src\ui\server_shop.rs:2289`
- Route string: `/guilds/{gid}/products/listings/{pid}/attachments/{aid}/download`

```rust
2272:                                     .h(px(34.))
2273:                                     .px(px(14.))
2274:                                     .rounded(px(8.))
2275:                                     .bg(color("--control-primary-background-default"))
2276:                                     .cursor_pointer()
2277:                                     .flex()
2278:                                     .items_center()
2279:                                     .text_size(px(13.))
2280:                                     .font_weight(FontWeight(600.))
2281:                                     .text_color(color("--white"))
2282:                                     .on_click(cx.listener(move |this, _, _, cx| {
2283:                                         if let Some(aid) = first_aid.as_deref() {
2284:                                             let _ = this.requests.send(
2285:                                                 crate::net::Request::Rest {
2286:                                                     key: None,
2287:                                                     method: reqwest::Method::POST,
2288:                                                     route: format!(
2289:                                                         "/guilds/{gid}/products/listings/{pid}/attachments/{aid}/download"
2290:                                                     ),
2291:                                                     body: None,
2292:                                                 },
2293:                                             );
2294:                                         }
2295:                                         cx.notify();
2296:                                     }))
2297:                                     .child(dc_intl::t(if single_attachment {
2298:                                         "t9bE9b"
2299:                                     } else {
2300:                                         "UyuiUE"
2301:                                     })),
2302:                             ),
2303:                     )
2304:                 })
2305:                 .when_some(modal.role_name.clone(), |col, role| {
2306:                     col.child(
2307:                         div()
2308:                             .flex()
2309:                             .items_center()
2310:                             .justify_between()
2311:                             .child(
2312:                                 div()
2313:                                     .text_size(px(13.))
2314:                                     .font_weight(FontWeight(700.))
2315:                                     .text_color(color("--text-strong"))
2316:                                     .child(dc_intl::t("gWBNet")),
2317:                             )
```

## age-verification (6)

### /api/age-verification/verify

- Gravecord: `app\src\ui\age_verification_modal.rs:52`
- Route string: `/age-verification/verify`

```rust
35:     Error,
36: }
37: 
38: /// Module 112954: active Incode verification session state.
39: #[derive(Clone, Debug)]
40: pub(crate) struct IncodeAgeVerificationState {
41:     pub selected_method: Option<IncodeMethod>,
42:     pub capture_state: IncodeCaptureState,
43:     pub interview_id: Option<String>,
44:     pub hide_footer: bool,
45: }
46: 
47: /// Module 112954 (`295972.D0`): `POST /age-verification/verify` (`{ method, vendor: "INCODE" }`).
48: pub(crate) fn incode_start_verification_request(method: IncodeMethod) -> Request {
49:     Request::Rest {
50:         key: Some(format!("incode:verify:{}", method as u8)),
51:         method: reqwest::Method::POST,
52:         route: "/age-verification/verify".to_owned(),
53:         body: Some(json!({
54:             "method": method as u8,
55:             "vendor": "INCODE",
56:         })),
57:     }
58: }
59: 
60: /// Module 112954 (`295972.Zo`): `POST /age-verification/incode/interview` (`{ interview_id }`).
61: pub(crate) fn incode_register_interview_request(interview_id: &str) -> Request {
62:     Request::Rest {
63:         key: Some(format!("incode:interview:{interview_id}")),
64:         method: reqwest::Method::POST,
65:         route: "/age-verification/incode/interview".to_owned(),
66:         body: Some(json!({ "interview_id": interview_id })),
67:     }
68: }
69: 
70: /// Module 112954 (`295972.eb`): `POST /age-verification/incode/session` (`{ previous_interview_id }`).
71: pub(crate) fn incode_fallback_session_request(previous_interview_id: &str) -> Request {
72:     Request::Rest {
73:         key: Some(format!("incode:fallback:{previous_interview_id}")),
74:         method: reqwest::Method::POST,
75:         route: "/age-verification/incode/session".to_owned(),
76:         body: Some(json!({ "previous_interview_id": previous_interview_id })),
77:     }
78: }
79: 
80: /// Module 112954: true if a selfie attempt should trigger fallback to government ID scan.
```

### /api/age-verification/incode/interview

- Gravecord: `app\src\ui\age_verification_modal.rs:65`
- Route string: `/age-verification/incode/interview`

```rust
48: pub(crate) fn incode_start_verification_request(method: IncodeMethod) -> Request {
49:     Request::Rest {
50:         key: Some(format!("incode:verify:{}", method as u8)),
51:         method: reqwest::Method::POST,
52:         route: "/age-verification/verify".to_owned(),
53:         body: Some(json!({
54:             "method": method as u8,
55:             "vendor": "INCODE",
56:         })),
57:     }
58: }
59: 
60: /// Module 112954 (`295972.Zo`): `POST /age-verification/incode/interview` (`{ interview_id }`).
61: pub(crate) fn incode_register_interview_request(interview_id: &str) -> Request {
62:     Request::Rest {
63:         key: Some(format!("incode:interview:{interview_id}")),
64:         method: reqwest::Method::POST,
65:         route: "/age-verification/incode/interview".to_owned(),
66:         body: Some(json!({ "interview_id": interview_id })),
67:     }
68: }
69: 
70: /// Module 112954 (`295972.eb`): `POST /age-verification/incode/session` (`{ previous_interview_id }`).
71: pub(crate) fn incode_fallback_session_request(previous_interview_id: &str) -> Request {
72:     Request::Rest {
73:         key: Some(format!("incode:fallback:{previous_interview_id}")),
74:         method: reqwest::Method::POST,
75:         route: "/age-verification/incode/session".to_owned(),
76:         body: Some(json!({ "previous_interview_id": previous_interview_id })),
77:     }
78: }
79: 
80: /// Module 112954: true if a selfie attempt should trigger fallback to government ID scan.
81: #[allow(dead_code)]
82: pub(crate) fn incode_should_fallback_to_id(
83:     method: IncodeMethod,
84:     screen_event: Option<&str>,
85:     finish_action: Option<&str>,
86:     score_status: Option<&str>,
87: ) -> bool {
88:     if method != IncodeMethod::FacialAgeEstimation {
89:         return false;
90:     }
91:     screen_event.is_some_and(|e| e.ends_with("Exhausted"))
92:         || finish_action == Some("rejected")
93:         || matches!(score_status, Some("FAIL" | "MANUAL_FAIL"))
```

### /api/age-verification/incode/session

- Gravecord: `app\src\ui\age_verification_modal.rs:75`
- Route string: `/age-verification/incode/session`

```rust
58: }
59: 
60: /// Module 112954 (`295972.Zo`): `POST /age-verification/incode/interview` (`{ interview_id }`).
61: pub(crate) fn incode_register_interview_request(interview_id: &str) -> Request {
62:     Request::Rest {
63:         key: Some(format!("incode:interview:{interview_id}")),
64:         method: reqwest::Method::POST,
65:         route: "/age-verification/incode/interview".to_owned(),
66:         body: Some(json!({ "interview_id": interview_id })),
67:     }
68: }
69: 
70: /// Module 112954 (`295972.eb`): `POST /age-verification/incode/session` (`{ previous_interview_id }`).
71: pub(crate) fn incode_fallback_session_request(previous_interview_id: &str) -> Request {
72:     Request::Rest {
73:         key: Some(format!("incode:fallback:{previous_interview_id}")),
74:         method: reqwest::Method::POST,
75:         route: "/age-verification/incode/session".to_owned(),
76:         body: Some(json!({ "previous_interview_id": previous_interview_id })),
77:     }
78: }
79: 
80: /// Module 112954: true if a selfie attempt should trigger fallback to government ID scan.
81: #[allow(dead_code)]
82: pub(crate) fn incode_should_fallback_to_id(
83:     method: IncodeMethod,
84:     screen_event: Option<&str>,
85:     finish_action: Option<&str>,
86:     score_status: Option<&str>,
87: ) -> bool {
88:     if method != IncodeMethod::FacialAgeEstimation {
89:         return false;
90:     }
91:     screen_event.is_some_and(|e| e.ends_with("Exhausted"))
92:         || finish_action == Some("rejected")
93:         || matches!(score_status, Some("FAIL" | "MANUAL_FAIL"))
94: }
95: 
96: fn av_copy(key: &str, fallback: &str) -> String {
97:     if dc_intl::has_key(key) {
98:         let s = dc_intl::t(key);
99:         if !s.trim().is_empty() {
100:             return s.to_owned();
101:         }
102:     }
103:     fallback.to_owned()
```

### /api/age-verification/suspended/methods

- Gravecord: `app\src\ui\suspended_safety_hub.rs:187`
- Route string: `/age-verification/suspended/methods`

```rust
170: pub(crate) fn filter_age_verification_methods(
171:     raw: &[u8],
172:     google_wallet_enabled: bool,
173: ) -> Vec<AgeVerificationMethod> {
174:     raw.iter()
175:         .filter_map(|&id| AgeVerificationMethod::from_id(id))
176:         .filter(|&m| m != AgeVerificationMethod::GoogleWallet || google_wallet_enabled)
177:         .collect()
178: }
179: 
180: /// Module 962877 / 295972 (`GET /age-verification/methods` or `POST /age-verification/suspended/methods`).
181: #[allow(dead_code)]
182: pub(crate) fn fetch_age_verification_methods_request(suspended_token: Option<&str>) -> Request {
183:     if let Some(token) = suspended_token.filter(|t| !t.is_empty()) {
184:         Request::Rest {
185:             key: Some("safety-hub:age-methods".to_owned()),
186:             method: reqwest::Method::POST,
187:             route: "/age-verification/suspended/methods".to_owned(),
188:             body: Some(serde_json::json!({ "token": token })),
189:         }
190:     } else {
191:         Request::Rest {
192:             key: Some("safety-hub:age-methods".to_owned()),
193:             method: reqwest::Method::GET,
194:             route: "/age-verification/methods".to_owned(),
195:             body: None,
196:         }
197:     }
198: }
199: 
200: /// Module 962877 / 750481: initiate verification for a specific method (`POST /safety-hub/suspended/request-verification` or `/age-verification/verify`).
201: pub(crate) fn request_age_verification_method(
202:     method: AgeVerificationMethod,
203:     suspended_token: Option<&str>,
204:     classification_id: Option<&str>,
205: ) -> Request {
206:     if let Some(token) = suspended_token.filter(|t| !t.is_empty()) {
207:         Request::Rest {
208:             key: Some("safety-hub:age-verify-start".to_owned()),
209:             method: reqwest::Method::POST,
210:             route: "/safety-hub/suspended/request-verification".to_owned(),
211:             body: Some(serde_json::json!({
212:                 "token": token,
213:                 "from_classification_id": classification_id,
214:                 "method": method as u8,
215:             })),
```

### /api/age-verification/methods

- Gravecord: `app\src\ui\suspended_safety_hub.rs:194`
- Route string: `/age-verification/methods`

```rust
177:         .collect()
178: }
179: 
180: /// Module 962877 / 295972 (`GET /age-verification/methods` or `POST /age-verification/suspended/methods`).
181: #[allow(dead_code)]
182: pub(crate) fn fetch_age_verification_methods_request(suspended_token: Option<&str>) -> Request {
183:     if let Some(token) = suspended_token.filter(|t| !t.is_empty()) {
184:         Request::Rest {
185:             key: Some("safety-hub:age-methods".to_owned()),
186:             method: reqwest::Method::POST,
187:             route: "/age-verification/suspended/methods".to_owned(),
188:             body: Some(serde_json::json!({ "token": token })),
189:         }
190:     } else {
191:         Request::Rest {
192:             key: Some("safety-hub:age-methods".to_owned()),
193:             method: reqwest::Method::GET,
194:             route: "/age-verification/methods".to_owned(),
195:             body: None,
196:         }
197:     }
198: }
199: 
200: /// Module 962877 / 750481: initiate verification for a specific method (`POST /safety-hub/suspended/request-verification` or `/age-verification/verify`).
201: pub(crate) fn request_age_verification_method(
202:     method: AgeVerificationMethod,
203:     suspended_token: Option<&str>,
204:     classification_id: Option<&str>,
205: ) -> Request {
206:     if let Some(token) = suspended_token.filter(|t| !t.is_empty()) {
207:         Request::Rest {
208:             key: Some("safety-hub:age-verify-start".to_owned()),
209:             method: reqwest::Method::POST,
210:             route: "/safety-hub/suspended/request-verification".to_owned(),
211:             body: Some(serde_json::json!({
212:                 "token": token,
213:                 "from_classification_id": classification_id,
214:                 "method": method as u8,
215:             })),
216:         }
217:     } else {
218:         Request::Rest {
219:             key: Some("safety-hub:age-verify-start".to_owned()),
220:             method: reqwest::Method::POST,
221:             route: "/age-verification/verify".to_owned(),
222:             body: Some(serde_json::json!({ "method": method as u8 })),
```

### /api/age-verification/suspended/methods/v2

- Gravecord: `app\src\ui\suspended_safety_hub.rs:507`
- Route string: `/age-verification/suspended/methods/v2`

```rust
490:                 route: "/safety-hub/suspended/@me".to_owned(),
491:                 body: Some(serde_json::json!({ "token": token })),
492:             });
493:         }
494:         cx.notify();
495:     }
496: 
497:     pub(crate) fn fetch_suspended_age_methods(&mut self, cx: &mut Context<Self>) {
498:         let Some(hub) = self.suspended_safety_hub.as_mut() else {
499:             return;
500:         };
501:         hub.manual_review_methods_loading = true;
502:         hub.age_verify_step = Some(0);
503:         let token = hub.suspended_token.clone();
504:         let _ = self.requests.send(Request::Rest {
505:             key: Some("safety-hub-age-methods".to_owned()),
506:             method: reqwest::Method::POST,
507:             route: "/age-verification/suspended/methods/v2".to_owned(),
508:             body: Some(serde_json::json!({ "token": token })),
509:         });
510:         cx.notify();
511:     }
512: 
513:     fn open_violation_from_hub(&mut self, violation: &SafetyHubViolation, cx: &mut Context<Self>) {
514:         let appeal = if violation.is_coppa {
515:             ViolationAppealState::CoppaAgeVerify
516:         } else if violation.appealed {
517:             ViolationAppealState::Appealed
518:         } else if violation.expired {
519:             ViolationAppealState::Expired
520:         } else {
521:             ViolationAppealState::Eligible
522:         };
523:         self.violation_detail_modal = Some(ViolationDetailModal {
524:             classification: violation.description.clone(),
525:             guild_name: violation.guild_name.clone(),
526:             origin: violation.origin,
527:             actions: violation.actions.clone(),
528:             expiration_date: violation.expiration_date.clone(),
529:             explainer_url: violation.explainer_url.clone(),
530:             appeal,
531:         });
532:         cx.notify();
533:     }
534: 
535:     pub(in crate::ui) fn suspended_safety_hub_layer(
```

## conjure (6)

### /api/conjure/projects/:id

- Gravecord: `app\src\ui\conjure_menu.rs:123`
- Route string: `/conjure/projects/{project_id}`

```rust
106:     pub server_name: Option<String>,
107:     pub paused: bool,
108:     pub popped_out: bool,
109:     pub edit_draw_active: bool,
110:     pub debug_panel: bool,
111:     pub muted: bool,
112:     pub connection_label: Option<String>,
113:     pub confirm: Option<ConjureConfirmKind>,
114:     /// Module 719593: Publish destination picker or Safety hold/recheck modal.
115:     pub publish_modal: Option<ConjurePublishModal>,
116: }
117: 
118: /// `DELETE /conjure/projects/{id}` (module 753329 / 233470).
119: pub(crate) fn delete_project_request(project_id: &str) -> Request {
120:     Request::Rest {
121:         key: Some(CONJURE_DELETE_KEY.to_owned()),
122:         method: reqwest::Method::DELETE,
123:         route: format!("/conjure/projects/{project_id}"),
124:         body: None,
125:     }
126: }
127: 
128: /// `POST /conjure/projects/{id}/unpublish` (module 753329 / 664619).
129: pub(crate) fn unpublish_project_request(project_id: &str, remove_bot: bool) -> Request {
130:     Request::Rest {
131:         key: Some(CONJURE_UNPUBLISH_KEY.to_owned()),
132:         method: reqwest::Method::POST,
133:         route: format!("/conjure/projects/{project_id}/unpublish"),
134:         body: Some(json!({ "also_remove_preview_bot": remove_bot })),
135:     }
136: }
137: 
138: impl Root {
139:     /// Renders the Conjure Project Actions Menu & confirmation dialog layer (`753329`).
140:     pub(super) fn conjure_actions_layer(&self, cx: &mut Context<Self>) -> Option<AnyElement> {
141:         let state = self.conjure_actions.as_ref()?;
142:         if let Some(modal) = state.publish_modal.as_ref() {
143:             return Some(self.render_conjure_publish_modal(state, modal, cx));
144:         }
145:         if let Some(kind) = state.confirm {
146:             return Some(self.render_conjure_confirm_modal(state, kind, cx));
147:         }
148:         Some(self.render_conjure_menu(state, cx))
149:     }
150: 
151:     /// Module 719593 (`b` destination picker + `v` safety hold/recheck modal).
```

### /api/conjure/projects/:id/unpublish

- Gravecord: `app\src\ui\conjure_menu.rs:133`
- Route string: `/conjure/projects/{project_id}/unpublish`

```rust
116: }
117: 
118: /// `DELETE /conjure/projects/{id}` (module 753329 / 233470).
119: pub(crate) fn delete_project_request(project_id: &str) -> Request {
120:     Request::Rest {
121:         key: Some(CONJURE_DELETE_KEY.to_owned()),
122:         method: reqwest::Method::DELETE,
123:         route: format!("/conjure/projects/{project_id}"),
124:         body: None,
125:     }
126: }
127: 
128: /// `POST /conjure/projects/{id}/unpublish` (module 753329 / 664619).
129: pub(crate) fn unpublish_project_request(project_id: &str, remove_bot: bool) -> Request {
130:     Request::Rest {
131:         key: Some(CONJURE_UNPUBLISH_KEY.to_owned()),
132:         method: reqwest::Method::POST,
133:         route: format!("/conjure/projects/{project_id}/unpublish"),
134:         body: Some(json!({ "also_remove_preview_bot": remove_bot })),
135:     }
136: }
137: 
138: impl Root {
139:     /// Renders the Conjure Project Actions Menu & confirmation dialog layer (`753329`).
140:     pub(super) fn conjure_actions_layer(&self, cx: &mut Context<Self>) -> Option<AnyElement> {
141:         let state = self.conjure_actions.as_ref()?;
142:         if let Some(modal) = state.publish_modal.as_ref() {
143:             return Some(self.render_conjure_publish_modal(state, modal, cx));
144:         }
145:         if let Some(kind) = state.confirm {
146:             return Some(self.render_conjure_confirm_modal(state, kind, cx));
147:         }
148:         Some(self.render_conjure_menu(state, cx))
149:     }
150: 
151:     /// Module 719593 (`b` destination picker + `v` safety hold/recheck modal).
152:     fn render_conjure_publish_modal(
153:         &self,
154:         _state: &ConjureActionsState,
155:         modal: &ConjurePublishModal,
156:         cx: &mut Context<Self>,
157:     ) -> AnyElement {
158:         let card = match modal {
159:             ConjurePublishModal::DestinationPicker {
160:                 destinations,
161:                 selected_id,
```

### /api/conjure/projects/:id/ws-ticket

- Gravecord: `app\src\ui\conjure_menu.rs:1533`
- Route string: `/conjure/projects/{project_id}/ws-ticket`

```rust
1516:                     hosts: vec![],
1517:                 },
1518:             ],
1519:             window,
1520:             cx,
1521:         );
1522:         "conjure-secrets: opened".to_owned()
1523:     }
1524: }
1525: 
1526: pub(crate) const CONJURE_WS_TICKET_KEY: &str = "conjure:ws-ticket";
1527: 
1528: /// `POST /conjure/projects/{projectId}/ws-ticket` (module 644441 / 472119).
1529: pub(crate) fn conjure_ws_ticket_request(project_id: &str) -> Request {
1530:     Request::Rest {
1531:         key: Some(CONJURE_WS_TICKET_KEY.to_owned()),
1532:         method: reqwest::Method::POST,
1533:         route: format!("/conjure/projects/{project_id}/ws-ticket"),
1534:         body: Some(json!({})),
1535:     }
1536: }
1537: 
1538: fn conjure_intl(key: &str, fallback: &str) -> String {
1539:     if dc_intl::has_key(key) {
1540:         dc_intl::t(key).to_owned()
1541:     } else {
1542:         fallback.to_owned()
1543:     }
1544: }
1545: 
1546: #[derive(Clone, Debug)]
1547: pub(crate) struct ConjureCopyValue {
1548:     pub label: String,
1549:     pub value: String,
1550: }
1551: 
1552: #[derive(Clone, Debug)]
1553: #[allow(dead_code)]
1554: pub(crate) struct ConjureSecretFieldSpec {
1555:     pub name: String,
1556:     pub label: String,
1557:     pub hint: Option<String>,
1558:     pub hosts: Vec<String>,
1559: }
1560: 
1561: pub(crate) struct ConjureSecretField {
```

### /api/conjure/project-limit

- Gravecord: `app\src\ui\conjure_workspace.rs:213`
- Route string: `/conjure/project-limit`

```rust
196: /// Module 354155 (`529424`): access/load state of a shared Conjure project modal.
197: #[derive(Clone, Copy, Debug, PartialEq, Eq)]
198: #[allow(dead_code)]
199: pub(crate) enum ConjureSharedProjectStatus {
200:     Loading,
201:     Unavailable,
202:     NoAccess,
203:     InfoOnly,
204:     Ready,
205: }
206: 
207: /// Module 354155 (`529424`): `GET /conjure/project-limit`.
208: #[allow(dead_code)]
209: pub(crate) fn conjure_project_limit_request() -> Request {
210:     Request::Rest {
211:         key: Some("conjure:project-limit".to_owned()),
212:         method: reqwest::Method::GET,
213:         route: "/conjure/project-limit".to_owned(),
214:         body: None,
215:     }
216: }
217: 
218: /// Module 354155 (`529424`): `GET /conjure/projects/{project_id}`.
219: #[allow(dead_code)]
220: pub(crate) fn conjure_project_fetch_request(project_id: &str) -> Request {
221:     Request::Rest {
222:         key: Some(format!("conjure:project:{project_id}")),
223:         method: reqwest::Method::GET,
224:         route: format!("/conjure/projects/{project_id}"),
225:         body: None,
226:     }
227: }
228: 
229: /// Module 312405: Conjure Remix vs Install (Copy) modal mode.
230: #[derive(Clone, Copy, Debug, PartialEq, Eq)]
231: #[allow(dead_code)]
232: pub(crate) enum ConjureCopyMode {
233:     Copy,
234:     Remix,
235: }
236: 
237: /// Shared auxiliary modal for Conjure AI App Builder (modules 300874 & 312405).
238: #[derive(Clone, Debug)]
239: #[allow(dead_code)]
240: pub(crate) enum ConjureAuxModal {
241:     /// Module 300874: Patch notes composer modal (`lsYQII`, `r4du8k`, `aYQksU`/`3hV1Gc`,
```

### /api/conjure/projects

- Gravecord: `app\src\ui\conjure_workspace.rs:331`
- Route string: `/conjure/projects`

```rust
314:         method: reqwest::Method::POST,
315:         route: format!("/channels/{channel_id}/messages"),
316:         body: Some(json!({ "content": content })),
317:     }
318: }
319: 
320: /// Module 312405 (`233470.iR`): `POST /conjure/projects` for remixing or copying a project.
321: pub(crate) fn conjure_create_remix_request(
322:     name: &str,
323:     guild_id: &str,
324:     install_scope: &str,
325:     remix_source_project_id: &str,
326:     nonce: &str,
327: ) -> Request {
328:     Request::Rest {
329:         key: Some(format!("conjure:create-remix:{remix_source_project_id}")),
330:         method: reqwest::Method::POST,
331:         route: "/conjure/projects".to_owned(),
332:         body: Some(json!({
333:             "name": name.trim(),
334:             "guild_id": guild_id,
335:             "install_scope": install_scope,
336:             "remix_source_project_id": remix_source_project_id,
337:             "nonce": nonce,
338:         })),
339:     }
340: }
341: 
342: /// Module 164254 (`472119.dv`): `POST /conjure/projects/{id}/ws-ticket`.
343: #[allow(dead_code)]
344: pub(crate) fn conjure_ws_ticket_request(project_id: &str) -> Request {
345:     Request::Rest {
346:         key: Some(format!("conjure:ws-ticket:{project_id}")),
347:         method: reqwest::Method::POST,
348:         route: format!("/conjure/projects/{project_id}/ws-ticket"),
349:         body: None,
350:     }
351: }
352: 
353: /// Module 164254 (`708679.JN`): `PUT /conjure/projects/{id}/install-scope`.
354: #[allow(dead_code)]
355: pub(crate) fn conjure_install_scope_request(
356:     project_id: &str,
357:     install_scope: &str,
358:     guild_id: Option<&str>,
359: ) -> Request {
```

### /api/conjure/projects/:id/preview-dm

- Gravecord: `app\src\ui\conjure_workspace.rs:378`
- Route string: `/conjure/projects/{project_id}/preview-dm`

```rust
361:     if let Some(gid) = guild_id {
362:         body["guild_id"] = serde_json::Value::String(gid.to_owned());
363:     }
364:     Request::Rest {
365:         key: Some(format!("conjure:install-scope:{project_id}")),
366:         method: reqwest::Method::PUT,
367:         route: format!("/conjure/projects/{project_id}/install-scope"),
368:         body: Some(body),
369:     }
370: }
371: 
372: /// Module 164254 (`802905.CN`): `POST /conjure/projects/{id}/preview-dm`.
373: #[allow(dead_code)]
374: pub(crate) fn conjure_preview_dm_request(project_id: &str) -> Request {
375:     Request::Rest {
376:         key: Some(format!("conjure:preview-dm:{project_id}")),
377:         method: reqwest::Method::POST,
378:         route: format!("/conjure/projects/{project_id}/preview-dm"),
379:         body: None,
380:     }
381: }
382: 
383: fn cj_copy(key: &str, fallback: &str) -> String {
384:     if dc_intl::has_key(key) {
385:         let s = dc_intl::t(key);
386:         if !s.trim().is_empty() {
387:             return s.to_owned();
388:         }
389:     }
390:     fallback.to_owned()
391: }
392: 
393: impl Root {
394:     /// Renders `ConjureSelectedProjectScreen` (module 164254) workspace overlay when open.
395:     pub(super) fn conjure_workspace_layer(&self, cx: &mut Context<Self>) -> Option<AnyElement> {
396:         let ws = self.conjure_workspace.as_ref()?;
397:         let modes = [
398:             ConjurePreviewMode::Frame,
399:             ConjurePreviewMode::Widget,
400:             ConjurePreviewMode::Overlay,
401:             ConjurePreviewMode::Bot,
402:         ];
403:         let mode_pills = modes.into_iter().map(|m| {
404:             let active = ws.preview_mode == m;
405:             div()
406:                 .id(SharedString::from(format!("cj-mode-{m:?}")))
```

## billing (5)

### /api/billing/orders/:id/sign

- Gravecord: `app\src\ui\shop\checkout_review.rs:154`
- Route string: `/billing/orders/{order_id}/sign`

```rust
137: /// Module 328056 (`184684.signOrder`): `POST /billing/orders/{order_id}/sign`.
138: #[allow(dead_code)]
139: pub(crate) fn sign_order_request(
140:     order_id: &str,
141:     expected_revision: Option<u64>,
142:     purchase_token: Option<&str>,
143: ) -> crate::net::Request {
144:     let mut body = serde_json::Map::new();
145:     if let Some(rev) = expected_revision {
146:         body.insert("expected_revision".to_owned(), serde_json::json!(rev));
147:     }
148:     if let Some(tok) = purchase_token {
149:         body.insert("purchase_token".to_owned(), serde_json::json!(tok));
150:     }
151:     crate::net::Request::Rest {
152:         key: Some(format!("billing:order-sign:{order_id}")),
153:         method: reqwest::Method::POST,
154:         route: format!("/billing/orders/{order_id}/sign"),
155:         body: Some(serde_json::Value::Object(body)),
156:     }
157: }
158: 
159: /// Module 328056: `GET /billing/orders/{order_id}` poll request.
160: #[allow(dead_code)]
161: pub(crate) fn get_order_request(order_id: &str) -> crate::net::Request {
162:     crate::net::Request::Rest {
163:         key: Some(format!("billing:order-get:{order_id}")),
164:         method: reqwest::Method::GET,
165:         route: format!("/billing/orders/{order_id}"),
166:         body: None,
167:     }
168: }
169: 
170: /// Module 328056: `GET /billing/orders/{order_id}/entitlements` settlement poll request.
171: #[allow(dead_code)]
172: pub(crate) fn get_order_entitlements_request(order_id: &str) -> crate::net::Request {
173:     crate::net::Request::Rest {
174:         key: Some(format!("billing:order-entitlements:{order_id}")),
175:         method: reqwest::Method::GET,
176:         route: format!("/billing/orders/{order_id}/entitlements"),
177:         body: None,
178:     }
179: }
180: 
181: /// Module 328056 (`830382`): legacy `POST /store/skus/{sku_id}/purchase` for one-time & gift SKUs.
182: #[allow(dead_code)]
```

### /api/billing/orders/:id

- Gravecord: `app\src\ui\shop\checkout_review.rs:165`
- Route string: `/billing/orders/{order_id}`

```rust
148:     if let Some(tok) = purchase_token {
149:         body.insert("purchase_token".to_owned(), serde_json::json!(tok));
150:     }
151:     crate::net::Request::Rest {
152:         key: Some(format!("billing:order-sign:{order_id}")),
153:         method: reqwest::Method::POST,
154:         route: format!("/billing/orders/{order_id}/sign"),
155:         body: Some(serde_json::Value::Object(body)),
156:     }
157: }
158: 
159: /// Module 328056: `GET /billing/orders/{order_id}` poll request.
160: #[allow(dead_code)]
161: pub(crate) fn get_order_request(order_id: &str) -> crate::net::Request {
162:     crate::net::Request::Rest {
163:         key: Some(format!("billing:order-get:{order_id}")),
164:         method: reqwest::Method::GET,
165:         route: format!("/billing/orders/{order_id}"),
166:         body: None,
167:     }
168: }
169: 
170: /// Module 328056: `GET /billing/orders/{order_id}/entitlements` settlement poll request.
171: #[allow(dead_code)]
172: pub(crate) fn get_order_entitlements_request(order_id: &str) -> crate::net::Request {
173:     crate::net::Request::Rest {
174:         key: Some(format!("billing:order-entitlements:{order_id}")),
175:         method: reqwest::Method::GET,
176:         route: format!("/billing/orders/{order_id}/entitlements"),
177:         body: None,
178:     }
179: }
180: 
181: /// Module 328056 (`830382`): legacy `POST /store/skus/{sku_id}/purchase` for one-time & gift SKUs.
182: #[allow(dead_code)]
183: pub(crate) fn purchase_sku_request(
184:     sku_id: &str,
185:     is_gift: bool,
186:     payment_source_id: Option<&str>,
187:     expected_amount: i64,
188:     currency: &str,
189: ) -> crate::net::Request {
190:     let mut body = serde_json::json!({
191:         "gift": is_gift,
192:         "expected_amount": expected_amount,
193:         "expected_currency": currency,
```

### /api/billing/orders/:id/entitlements

- Gravecord: `app\src\ui\shop\checkout_review.rs:176`
- Route string: `/billing/orders/{order_id}/entitlements`

```rust
159: /// Module 328056: `GET /billing/orders/{order_id}` poll request.
160: #[allow(dead_code)]
161: pub(crate) fn get_order_request(order_id: &str) -> crate::net::Request {
162:     crate::net::Request::Rest {
163:         key: Some(format!("billing:order-get:{order_id}")),
164:         method: reqwest::Method::GET,
165:         route: format!("/billing/orders/{order_id}"),
166:         body: None,
167:     }
168: }
169: 
170: /// Module 328056: `GET /billing/orders/{order_id}/entitlements` settlement poll request.
171: #[allow(dead_code)]
172: pub(crate) fn get_order_entitlements_request(order_id: &str) -> crate::net::Request {
173:     crate::net::Request::Rest {
174:         key: Some(format!("billing:order-entitlements:{order_id}")),
175:         method: reqwest::Method::GET,
176:         route: format!("/billing/orders/{order_id}/entitlements"),
177:         body: None,
178:     }
179: }
180: 
181: /// Module 328056 (`830382`): legacy `POST /store/skus/{sku_id}/purchase` for one-time & gift SKUs.
182: #[allow(dead_code)]
183: pub(crate) fn purchase_sku_request(
184:     sku_id: &str,
185:     is_gift: bool,
186:     payment_source_id: Option<&str>,
187:     expected_amount: i64,
188:     currency: &str,
189: ) -> crate::net::Request {
190:     let mut body = serde_json::json!({
191:         "gift": is_gift,
192:         "expected_amount": expected_amount,
193:         "expected_currency": currency,
194:         "quantity": 1,
195:     });
196:     if let Some(ps) = payment_source_id {
197:         body["payment_source_id"] = serde_json::json!(ps);
198:     }
199:     crate::net::Request::Rest {
200:         key: Some(format!("billing:sku-purchase:{sku_id}")),
201:         method: reqwest::Method::POST,
202:         route: format!("/store/skus/{sku_id}/purchase"),
203:         body: Some(body),
204:     }
```

### /api/billing/orders

- Gravecord: `app\src\ui\shop\checkout_review.rs:287`
- Route string: `/billing/orders`

```rust
270:     if let Some(gw) = payment_gateway {
271:         billing_facet.insert("payment_gateway".to_owned(), serde_json::json!(gw));
272:     }
273:     let mut body = serde_json::json!({
274:         "order_line_items": [{
275:             "sku_id": sku_id,
276:             "quantity": 1,
277:             "purchase_type": 1,
278:         }],
279:         "billing_facet": billing_facet,
280:     });
281:     if test_mode {
282:         body["application_facet"] = serde_json::json!({ "test_mode": true });
283:     }
284:     crate::net::Request::Rest {
285:         key: Some(key.to_owned()),
286:         method: reqwest::Method::POST,
287:         route: "/billing/orders".to_owned(),
288:         body: Some(body),
289:     }
290: }
291: 
292: /// Module 886767 / 506426: maps all 28 official checkout currency codes to localized names (`177354`).
293: pub(crate) fn currency_display_name(code: &str) -> Option<&'static str> {
294:     let key = match code.to_ascii_lowercase().as_str() {
295:         "usd" => "kJGVtL",
296:         "eur" => "uhxR+U",
297:         "gbp" => "RKkD0b",
298:         "cad" => "efDdLA",
299:         "aud" => "ylmkM5",
300:         "brl" => "qEyr9g",
301:         "pln" => "eAdNmS",
302:         "try" => "J05KNY",
303:         "jpy" => "QKSoIh",
304:         "krw" => "20VnAz",
305:         "mxn" => "t2RLng",
306:         "ars" => "GTI3B6",
307:         "cop" => "/FnP7L",
308:         "clp" => "TPV/a1",
309:         "pen" => "sKR+OL",
310:         "php" => "0p6FTm",
311:         "idr" => "UBrRGq",
312:         "vnd" => "mEwyko",
313:         "thb" => "9W3Guf",
314:         "myr" => "MOaho3",
315:         "bgn" => "EhetGH",
```

### /api/billing/gift-card/redeem

- Gravecord: `app\src\ui\nitro_purchase.rs:4575`
- Route string: `/billing/gift-card/redeem`

```rust
4558:                         if code_err.is_some() || billing_err.is_some() {
4559:                             cx.notify();
4560:                             return;
4561:                         }
4562:                         let pin = normalize_gift_card_pin(&p.extra.gift_pin);
4563:                         let mut payload = serde_json::json!({ "pin": pin });
4564:                         if is_eu_country(&country) {
4565:                             payload["country_code"] = serde_json::json!(country);
4566:                         } else {
4567:                             payload["postal_code"] =
4568:                                 serde_json::json!(p.extra.gift_postal.trim().to_owned());
4569:                         }
4570:                         p.extra.gift_error = None;
4571:                         p.extra.gift_submitting = true;
4572:                         let _ = this.requests.send(crate::net::Request::Rest {
4573:                             key: Some("billing:gift-card-redeem".to_owned()),
4574:                             method: reqwest::Method::POST,
4575:                             route: "/billing/gift-card/redeem".to_owned(),
4576:                             body: Some(payload),
4577:                         });
4578:                         cx.notify();
4579:                     })),
4580:             )
4581:             .into_any_element();
4582: 
4583:         self.purchase_shell(
4584:             "nitro-gift-card-redeem",
4585:             440.,
4586:             dc_intl::t("26tjwd"),
4587:             false,
4588:             body.into_any_element(),
4589:             Some(footer),
4590:             window,
4591:             cx,
4592:         )
4593:     }
4594: 
4595:     /// Module 677959 / 544036 — Gift Card Balance Redemption Success modal (`Afx5yS` "{price} was
4596:     /// added to your account", `VJXTzd`/`+fIPjg`, `WAI6xu` "Dismiss", `9OxfNK` "Explore Shop" if
4597:     /// Nitro else `8x0jKT` "Get Nitro").
4598:     fn gift_card_redeem_success_modal(
4599:         &self,
4600:         window: &Window,
4601:         cx: &mut Context<Self>,
4602:     ) -> AnyElement {
4603:         let price = self
```

## family-center (5)

### /api/family-center/@me/link-code

- Gravecord: `app\src\ui\family_center.rs:21`
- Route string: `/family-center/@me/link-code`

```rust
4: //! The row shows while the account's `familyCenterEnabledV2` privacy setting is on and the account may see NSFW
5: //! content (`shouldShowFamilyCenterRow`: module 253932 `dm` and module 945276, `nsfwAllowed`). Its close button (`Ib`,
6: //! `XSmallIcon`, "Close") opens the dialog: "Disable Family Center", the sentence whose link opens User Settings >
7: //! Family Center, Cancel and the critical Disable Family Center, which turns the setting off and goes to Friends.
8: 
9: use super::modal::{self, Tone};
10: use super::{Root, color, icon};
11: use crate::net::Request;
12: use base64::Engine as _;
13: use gpui::{
14:     AnyElement, Context, FontWeight, IntoElement, SharedString, deferred, div, prelude::*, px, rgba,
15: };
16: use std::time::{Duration, Instant};
17: 
18: /// The privacy setting `familyCenterEnabledV2` (the Family Center panel's "Enable Family Center tab").
19: const ENABLED: &str = "family_center_enabled";
20: /// `GET /family-center/@me/link-code` (module 509914 / 899847).
21: pub(super) const LINK_CODE_ROUTE: &str = "/family-center/@me/link-code";
22: pub(super) const LINK_CODE_KEY: &str = "family_center:link_code";
23: /// Link code refresh cadence: 5 minutes (`300s`, module 509914).
24: pub(super) const LINK_CODE_TTL_SECS: u64 = 300;
25: 
26: /// Module 41527 (`191627.bo`): Family Center connection error codes.
27: #[derive(Clone, Copy, Debug, PartialEq, Eq)]
28: pub(crate) enum RequestConnectionFailure {
29:     GenericError = 0,
30:     IneligibleForFamilyCenter = 1,
31:     PendingRequestExists = 2,
32:     MaxConnectionsReached = 3,
33: }
34: 
35: impl RequestConnectionFailure {
36:     pub(crate) fn from_api_code(code: u64) -> Self {
37:         match code {
38:             290_000 => Self::IneligibleForFamilyCenter,
39:             290_005 => Self::PendingRequestExists,
40:             290_002 => Self::MaxConnectionsReached,
41:             _ => Self::GenericError,
42:         }
43:     }
44: }
45: 
46: /// Module 41527 (`h`): 8-state parent/guardian Request Connection modal state machine.
47: #[derive(Clone, Copy, Debug, PartialEq, Eq)]
48: #[allow(dead_code)]
49: pub(crate) enum RequestConnectionPhase {
```

### /api/family-center/:id/restricted-schedule/rule

- Gravecord: `app\src\ui\family_center.rs:253`
- Route string: `/family-center/{teen_id}/restricted-schedule/rule`

```rust
236:             }
237:         }
238:     }
239:     out
240: }
241: 
242: /// Module 362890 (`95396`): `POST /family-center/{teen_id}/restricted-schedule/rule`.
243: pub(crate) fn create_downtime_rule_request(
244:     teen_id: &str,
245:     start: DowntimeTime,
246:     end: DowntimeTime,
247:     days: &[u8],
248:     enabled: bool,
249: ) -> Request {
250:     Request::Rest {
251:         key: Some(format!("family-center:downtime-create:{teen_id}")),
252:         method: reqwest::Method::POST,
253:         route: format!("/family-center/{teen_id}/restricted-schedule/rule"),
254:         body: Some(serde_json::json!({
255:             "label": "",
256:             "start_time": { "hours": start.hours, "minutes": start.minutes, "seconds": 0, "nanos": 0 },
257:             "end_time": { "hours": end.hours, "minutes": end.minutes, "seconds": 0, "nanos": 0 },
258:             "days": days,
259:             "enabled": enabled,
260:         })),
261:     }
262: }
263: 
264: /// Module 362890 (`95396`): `PATCH /family-center/{teen_id}/restricted-schedule/rules/{rule_id}`.
265: pub(crate) fn update_downtime_rule_request(
266:     teen_id: &str,
267:     rule_id: &str,
268:     start: DowntimeTime,
269:     end: DowntimeTime,
270:     days: &[u8],
271:     enabled: bool,
272: ) -> Request {
273:     Request::Rest {
274:         key: Some(format!("family-center:downtime-update:{teen_id}:{rule_id}")),
275:         method: reqwest::Method::PATCH,
276:         route: format!("/family-center/{teen_id}/restricted-schedule/rules/{rule_id}"),
277:         body: Some(serde_json::json!({
278:             "label": "",
279:             "start_time": { "hours": start.hours, "minutes": start.minutes, "seconds": 0, "nanos": 0 },
280:             "end_time": { "hours": end.hours, "minutes": end.minutes, "seconds": 0, "nanos": 0 },
281:             "days": days,
```

### /api/family-center/:id/restricted-schedule/rules/:id

- Gravecord: `app\src\ui\family_center.rs:276`
- Route string: `/family-center/{teen_id}/restricted-schedule/rules/{rule_id}`

```rust
259:             "enabled": enabled,
260:         })),
261:     }
262: }
263: 
264: /// Module 362890 (`95396`): `PATCH /family-center/{teen_id}/restricted-schedule/rules/{rule_id}`.
265: pub(crate) fn update_downtime_rule_request(
266:     teen_id: &str,
267:     rule_id: &str,
268:     start: DowntimeTime,
269:     end: DowntimeTime,
270:     days: &[u8],
271:     enabled: bool,
272: ) -> Request {
273:     Request::Rest {
274:         key: Some(format!("family-center:downtime-update:{teen_id}:{rule_id}")),
275:         method: reqwest::Method::PATCH,
276:         route: format!("/family-center/{teen_id}/restricted-schedule/rules/{rule_id}"),
277:         body: Some(serde_json::json!({
278:             "label": "",
279:             "start_time": { "hours": start.hours, "minutes": start.minutes, "seconds": 0, "nanos": 0 },
280:             "end_time": { "hours": end.hours, "minutes": end.minutes, "seconds": 0, "nanos": 0 },
281:             "days": days,
282:             "enabled": enabled,
283:         })),
284:     }
285: }
286: 
287: /// Module 362890 (`95396`): `DELETE /family-center/{teen_id}/restricted-schedule/rules/{rule_id}`.
288: pub(crate) fn delete_downtime_rule_request(teen_id: &str, rule_id: &str) -> Request {
289:     Request::Rest {
290:         key: Some(format!("family-center:downtime-delete:{teen_id}:{rule_id}")),
291:         method: reqwest::Method::DELETE,
292:         route: format!("/family-center/{teen_id}/restricted-schedule/rules/{rule_id}"),
293:         body: None,
294:     }
295: }
296: 
297: /// Module 362890 (`FamilyCenterDowntimeScheduleModal`): Create/Edit teen screen downtime modal state.
298: #[derive(Clone, Debug)]
299: pub(crate) struct DowntimeScheduleModal {
300:     pub teen_id: String,
301:     pub editing_rule_id: Option<String>,
302:     pub enabled: bool,
303:     pub start: DowntimeTime,
304:     pub end: DowntimeTime,
```

### /api/family-center/:id/settings-proto

- Gravecord: `app\src\ui\family_center.rs:497`
- Route string: `/family-center/{teen_id}/settings-proto`

```rust
480:         let inner = &body["body"];
481:         (ok_val, inner["code"].as_u64(), inner["message"].as_str())
482:     } else {
483:         let code = body["code"].as_u64();
484:         let msg = body["message"].as_str();
485:         (code.is_none(), code, msg)
486:     }
487: }
488: 
489: /// Module 270915 (`Rsh.FAMILY_CENTER_TEEN_SETTINGS`): `PATCH /family-center/{teenId}/settings-proto`.
490: pub(crate) fn family_center_spending_cap_request(
491:     teen_id: &str,
492:     settings_b64: &str,
493: ) -> crate::net::Request {
494:     crate::net::Request::Rest {
495:         key: Some(format!("family-center:spending-cap:{teen_id}")),
496:         method: reqwest::Method::PATCH,
497:         route: format!("/family-center/{teen_id}/settings-proto"),
498:         body: Some(serde_json::json!({ "settings": settings_b64 })),
499:     }
500: }
501: 
502: /// Module 41527: `GET /family-center/connection-prerequisites?teen_id={teen_id}&link_code={link_code}`.
503: #[allow(dead_code)]
504: pub(crate) fn family_center_prereqs_request(teen_id: &str, link_code: &str) -> crate::net::Request {
505:     crate::net::Request::Rest {
506:         key: Some(format!("family-center:prereqs:{teen_id}")),
507:         method: reqwest::Method::GET,
508:         route: format!(
509:             "/family-center/connection-prerequisites?teen_id={teen_id}&link_code={link_code}"
510:         ),
511:         body: None,
512:     }
513: }
514: 
515: /// Module 41527: `POST /users/@me/linked-users` (`{ recipient_id, code }`).
516: pub(crate) fn family_center_send_link_request(
517:     teen_id: &str,
518:     link_code: &str,
519: ) -> crate::net::Request {
520:     crate::net::Request::Rest {
521:         key: Some(format!("family-center:send-link:{teen_id}")),
522:         method: reqwest::Method::POST,
523:         route: "/users/@me/linked-users".to_owned(),
524:         body: Some(serde_json::json!({
525:             "recipient_id": teen_id,
```

### /api/family-center/connection-prerequisites

- Gravecord: `app\src\ui\family_center.rs:509`
- Route string: `/family-center/connection-prerequisites?teen_id={teen_id}&link_code={link_code}`

```rust
492:     settings_b64: &str,
493: ) -> crate::net::Request {
494:     crate::net::Request::Rest {
495:         key: Some(format!("family-center:spending-cap:{teen_id}")),
496:         method: reqwest::Method::PATCH,
497:         route: format!("/family-center/{teen_id}/settings-proto"),
498:         body: Some(serde_json::json!({ "settings": settings_b64 })),
499:     }
500: }
501: 
502: /// Module 41527: `GET /family-center/connection-prerequisites?teen_id={teen_id}&link_code={link_code}`.
503: #[allow(dead_code)]
504: pub(crate) fn family_center_prereqs_request(teen_id: &str, link_code: &str) -> crate::net::Request {
505:     crate::net::Request::Rest {
506:         key: Some(format!("family-center:prereqs:{teen_id}")),
507:         method: reqwest::Method::GET,
508:         route: format!(
509:             "/family-center/connection-prerequisites?teen_id={teen_id}&link_code={link_code}"
510:         ),
511:         body: None,
512:     }
513: }
514: 
515: /// Module 41527: `POST /users/@me/linked-users` (`{ recipient_id, code }`).
516: pub(crate) fn family_center_send_link_request(
517:     teen_id: &str,
518:     link_code: &str,
519: ) -> crate::net::Request {
520:     crate::net::Request::Rest {
521:         key: Some(format!("family-center:send-link:{teen_id}")),
522:         method: reqwest::Method::POST,
523:         route: "/users/@me/linked-users".to_owned(),
524:         body: Some(serde_json::json!({
525:             "recipient_id": teen_id,
526:             "code": link_code,
527:         })),
528:     }
529: }
530: 
531: /// Module 58144 (`899847.nt`): `PATCH /users/@me/linked-users` (`{ linked_user_id, link_status: 2 }`).
532: pub(crate) fn family_center_accept_link_request(other_user_id: &str) -> crate::net::Request {
533:     crate::net::Request::Rest {
534:         key: Some(format!("family-center:accept-link:{other_user_id}")),
535:         method: reqwest::Method::PATCH,
536:         route: "/users/@me/linked-users".to_owned(),
537:         body: Some(serde_json::json!({
```

## checkpoint (3)

### /api/checkpoint

- Gravecord: `app\src\ui\checkpoint.rs:823`
- Route string: `/checkpoint`

```rust
806:             ("aura", traits.aura, AURAS),
807:         ]
808:     };
809:     let mut out = Vec::with_capacity(order.len());
810:     for (kind, id, table) in order.drain(..) {
811:         if let Some(url) = layer_url_for(table, id) {
812:             out.push((layer_key(kind, id), url));
813:         }
814:     }
815:     out
816: }
817: 
818: /// Module 796104 (`GET /checkpoint`).
819: pub(crate) fn fetch_checkpoint_request() -> Request {
820:     Request::Rest {
821:         key: Some(KEY_GET.to_owned()),
822:         method: reqwest::Method::GET,
823:         route: "/checkpoint".to_owned(),
824:         body: None,
825:     }
826: }
827: 
828: /// Module 796104 (`POST /checkpoint/complete`).
829: pub(crate) fn complete_checkpoint_request(traits: &CheckpointTraits) -> Request {
830:     Request::Rest {
831:         key: Some(KEY_COMPLETE.to_owned()),
832:         method: reqwest::Method::POST,
833:         route: "/checkpoint/complete".to_owned(),
834:         body: Some(traits.to_json()),
835:     }
836: }
837: 
838: /// Module 796104 (`DELETE /checkpoint/reset`).
839: #[cfg_attr(not(test), allow(dead_code))]
840: pub(crate) fn reset_checkpoint_request() -> Request {
841:     Request::Rest {
842:         key: Some(KEY_RESET.to_owned()),
843:         method: reqwest::Method::DELETE,
844:         route: "/checkpoint/reset".to_owned(),
845:         body: None,
846:     }
847: }
848: 
849: /// Module 796104 (`jA`) + `138399`: shares a Checkpoint card to a channel via `checkpoint_card_type`.
850: pub(crate) fn share_checkpoint_request(
851:     channel_id: dc_state::Id,
```

### /api/checkpoint/complete

- Gravecord: `app\src\ui\checkpoint.rs:833`
- Route string: `/checkpoint/complete`

```rust
816: }
817: 
818: /// Module 796104 (`GET /checkpoint`).
819: pub(crate) fn fetch_checkpoint_request() -> Request {
820:     Request::Rest {
821:         key: Some(KEY_GET.to_owned()),
822:         method: reqwest::Method::GET,
823:         route: "/checkpoint".to_owned(),
824:         body: None,
825:     }
826: }
827: 
828: /// Module 796104 (`POST /checkpoint/complete`).
829: pub(crate) fn complete_checkpoint_request(traits: &CheckpointTraits) -> Request {
830:     Request::Rest {
831:         key: Some(KEY_COMPLETE.to_owned()),
832:         method: reqwest::Method::POST,
833:         route: "/checkpoint/complete".to_owned(),
834:         body: Some(traits.to_json()),
835:     }
836: }
837: 
838: /// Module 796104 (`DELETE /checkpoint/reset`).
839: #[cfg_attr(not(test), allow(dead_code))]
840: pub(crate) fn reset_checkpoint_request() -> Request {
841:     Request::Rest {
842:         key: Some(KEY_RESET.to_owned()),
843:         method: reqwest::Method::DELETE,
844:         route: "/checkpoint/reset".to_owned(),
845:         body: None,
846:     }
847: }
848: 
849: /// Module 796104 (`jA`) + `138399`: shares a Checkpoint card to a channel via `checkpoint_card_type`.
850: pub(crate) fn share_checkpoint_request(
851:     channel_id: dc_state::Id,
852:     card_type: CheckpointCardType,
853: ) -> Request {
854:     let nonce = dc_proto::pin::nonce_at(chrono::Utc::now().timestamp_millis().max(0) as u64);
855:     Request::Rest {
856:         key: Some(KEY_SHARE.to_owned()),
857:         method: reqwest::Method::POST,
858:         route: format!("/channels/{channel_id}/messages"),
859:         body: Some(json!({
860:             "content": "",
861:             "nonce": nonce,
```

### /api/checkpoint/reset

- Gravecord: `app\src\ui\checkpoint.rs:844`
- Route string: `/checkpoint/reset`

```rust
827: 
828: /// Module 796104 (`POST /checkpoint/complete`).
829: pub(crate) fn complete_checkpoint_request(traits: &CheckpointTraits) -> Request {
830:     Request::Rest {
831:         key: Some(KEY_COMPLETE.to_owned()),
832:         method: reqwest::Method::POST,
833:         route: "/checkpoint/complete".to_owned(),
834:         body: Some(traits.to_json()),
835:     }
836: }
837: 
838: /// Module 796104 (`DELETE /checkpoint/reset`).
839: #[cfg_attr(not(test), allow(dead_code))]
840: pub(crate) fn reset_checkpoint_request() -> Request {
841:     Request::Rest {
842:         key: Some(KEY_RESET.to_owned()),
843:         method: reqwest::Method::DELETE,
844:         route: "/checkpoint/reset".to_owned(),
845:         body: None,
846:     }
847: }
848: 
849: /// Module 796104 (`jA`) + `138399`: shares a Checkpoint card to a channel via `checkpoint_card_type`.
850: pub(crate) fn share_checkpoint_request(
851:     channel_id: dc_state::Id,
852:     card_type: CheckpointCardType,
853: ) -> Request {
854:     let nonce = dc_proto::pin::nonce_at(chrono::Utc::now().timestamp_millis().max(0) as u64);
855:     Request::Rest {
856:         key: Some(KEY_SHARE.to_owned()),
857:         method: reqwest::Method::POST,
858:         route: format!("/channels/{channel_id}/messages"),
859:         body: Some(json!({
860:             "content": "",
861:             "nonce": nonce,
862:             "tts": false,
863:             "flags": 0,
864:             "checkpoint_card_type": card_type.wire(),
865:         })),
866:     }
867: }
868: 
869: /// Locale-aware integer formatting (`118.571` in Turkish, `118,571` in English).
870: fn format_number(n: u64) -> String {
871:     let sep = if data::is_turkish() { '.' } else { ',' };
872:     let s = n.to_string();
```

## ai (3)

### /api/ai/fix-grammar

- Gravecord: `app\src\ui\composer_ai.rs:161`
- Route string: `/ai/fix-grammar`

```rust
144:         let _ = self.requests.send(Request::Rest {
145:             key: Some(format!("{KEY_PREFIX}{key}")),
146:             method: reqwest::Method::POST,
147:             route: route.to_owned(),
148:             body: Some(body),
149:         });
150:         cx.notify();
151:     }
152: 
153:     fn composer_selection(&self, cx: &Context<Self>) -> String {
154:         self.composer.read(cx).selected_text().to_owned()
155:     }
156: 
157:     pub(super) fn composer_fix_grammar(&mut self, cx: &mut Context<Self>) {
158:         let content = self.composer_selection(cx);
159:         self.composer_ai_send(
160:             Busy::Grammar,
161:             "/ai/fix-grammar",
162:             json!({ "content": content }),
163:             cx,
164:         );
165:     }
166: 
167:     /// `u(locale, name)`: the interface language when none is picked.
168:     pub(super) fn composer_translate(
169:         &mut self,
170:         locale: Option<(&str, String)>,
171:         cx: &mut Context<Self>,
172:     ) {
173:         let content = self.composer_selection(cx);
174:         let current = dc_intl::locale().to_owned();
175:         let (code, name) = match locale {
176:             Some((code, name)) => (code.to_owned(), name),
177:             None => (current.clone(), current),
178:         };
179:         self.composer_ai_send(
180:             Busy::Translate(name),
181:             "/ai/translate",
182:             json!({ "content": content, "locale": code }),
183:             cx,
184:         );
185:     }
186: 
187:     pub(super) fn composer_transform(&mut self, index: usize, cx: &mut Context<Self>) {
188:         let Some(transform) = transforms().into_iter().nth(index) else {
189:             return;
```

### /api/ai/translate

- Gravecord: `app\src\ui\composer_ai.rs:181`
- Route string: `/ai/translate`

```rust
164:         );
165:     }
166: 
167:     /// `u(locale, name)`: the interface language when none is picked.
168:     pub(super) fn composer_translate(
169:         &mut self,
170:         locale: Option<(&str, String)>,
171:         cx: &mut Context<Self>,
172:     ) {
173:         let content = self.composer_selection(cx);
174:         let current = dc_intl::locale().to_owned();
175:         let (code, name) = match locale {
176:             Some((code, name)) => (code.to_owned(), name),
177:             None => (current.clone(), current),
178:         };
179:         self.composer_ai_send(
180:             Busy::Translate(name),
181:             "/ai/translate",
182:             json!({ "content": content, "locale": code }),
183:             cx,
184:         );
185:     }
186: 
187:     pub(super) fn composer_transform(&mut self, index: usize, cx: &mut Context<Self>) {
188:         let Some(transform) = transforms().into_iter().nth(index) else {
189:             return;
190:         };
191:         let content = self.composer_selection(cx);
192:         self.composer_ai_send(
193:             Busy::Transform(transform.name.clone()),
194:             "/ai/text-transform",
195:             json!({ "content": content, "prompt": transform.prompt }),
196:             cx,
197:         );
198:     }
199: 
200:     /// The answer: the selection becomes the new text, and the toast says it is done.
201:     pub(super) fn composer_ai_answer(&mut self, body: &Value, cx: &mut Context<Self>) {
202:         let busy = self.composer_ai.busy.take();
203:         if body["ok"] == true
204:             && let Some(content) = body["body"]["content"].as_str()
205:         {
206:             let content = content.to_owned();
207:             self.composer
208:                 .update(cx, |composer, cx| composer.insert(&content, cx));
209:             let done = match busy {
```

### /api/ai/text-transform

- Gravecord: `app\src\ui\composer_ai.rs:194`
- Route string: `/ai/text-transform`

```rust
177:             None => (current.clone(), current),
178:         };
179:         self.composer_ai_send(
180:             Busy::Translate(name),
181:             "/ai/translate",
182:             json!({ "content": content, "locale": code }),
183:             cx,
184:         );
185:     }
186: 
187:     pub(super) fn composer_transform(&mut self, index: usize, cx: &mut Context<Self>) {
188:         let Some(transform) = transforms().into_iter().nth(index) else {
189:             return;
190:         };
191:         let content = self.composer_selection(cx);
192:         self.composer_ai_send(
193:             Busy::Transform(transform.name.clone()),
194:             "/ai/text-transform",
195:             json!({ "content": content, "prompt": transform.prompt }),
196:             cx,
197:         );
198:     }
199: 
200:     /// The answer: the selection becomes the new text, and the toast says it is done.
201:     pub(super) fn composer_ai_answer(&mut self, body: &Value, cx: &mut Context<Self>) {
202:         let busy = self.composer_ai.busy.take();
203:         if body["ok"] == true
204:             && let Some(content) = body["body"]["content"].as_str()
205:         {
206:             let content = content.to_owned();
207:             self.composer
208:                 .update(cx, |composer, cx| composer.insert(&content, cx));
209:             let done = match busy {
210:                 Some(Busy::Grammar) => "Grammar Fixed".to_owned(),
211:                 Some(Busy::Translate(name)) => format!("Translated to {name}"),
212:                 Some(Busy::Transform(name)) => name,
213:                 None => return,
214:             };
215:             self.show_success_toast(done, cx);
216:         }
217:         cx.notify();
218:     }
219: 
220:     fn show_app_toast_owned(&mut self, message: String, cx: &mut Context<Self>) {
221:         self.put_app_toast(message, false, cx);
222:     }
```

## store (2)

### /api/store/skus/:id/purchase

- Gravecord: `app\src\ui\shop\checkout.rs:447`
- Route string: `/store/skus/{sku}/purchase`

```rust
430:                 .unwrap_or_default();
431:             Some(SkuGiftInfoOptions {
432:                 recipient_id,
433:                 custom_message,
434:                 gift_style: Some(checkout.gift_style),
435:                 sound_id: checkout.sound.as_ref().map(|s| s.id.clone()),
436:                 emoji_id: checkout.confetti.as_ref().and_then(|c| c.id),
437:                 emoji_name: checkout
438:                     .confetti
439:                     .as_ref()
440:                     .map(|c| c.glyph.clone().unwrap_or_else(|| c.name.clone())),
441:             })
442:         } else {
443:             None
444:         };
445: 
446:         let load_id = checkout.load_id.clone();
447:         let route = format!("/store/skus/{sku}/purchase");
448:         let context = serde_json::json!({ "load_id": load_id });
449:         let body = data::sku_purchase_body(&SkuPurchaseParams {
450:             gift: checkout.gift,
451:             payment_source_id: &source.id,
452:             expected_amount,
453:             expected_currency: &expected_currency,
454:             purchase_token: &checkout.purchase_token,
455:             load_id: &checkout.load_id,
456:             country_code: None,
457:             gift_info: gift_info.as_ref(),
458:         });
459:         if let Some(checkout) = self.shop.fiat_checkout.as_mut() {
460:             checkout.submitting = true;
461:             checkout.error = None;
462:             checkout.last_purchase_request = Some(PendingShopPurchase {
463:                 route: route.clone(),
464:                 body: body.clone(),
465:                 rest_context: context.clone(),
466:             });
467:         }
468:         let _ = self.requests.send(Request::RestWithContext {
469:             key: Some("shop:checkout:purchase".to_owned()),
470:             method: reqwest::Method::POST,
471:             route,
472:             body: Some(body),
473:             context,
474:         });
475:         cx.notify();
```

### /api/store/email/resend-payment-verification

- Gravecord: `app\src\ui\shop\checkout.rs:494`
- Route string: `/store/email/resend-payment-verification`

```rust
477: 
478:     fn shop_checkout_resend_email(&mut self, cx: &mut Context<Self>) {
479:         let Some(token) = self
480:             .shop
481:             .fiat_checkout
482:             .as_ref()
483:             .map(|c| c.purchase_token.clone())
484:         else {
485:             return;
486:         };
487:         if let Some(checkout) = self.shop.fiat_checkout.as_mut() {
488:             checkout.resent_notice = false;
489:             checkout.error = None;
490:         }
491:         let _ = self.requests.send(Request::Rest {
492:             key: Some("shop:checkout:resend".to_owned()),
493:             method: reqwest::Method::POST,
494:             route: "/store/email/resend-payment-verification".to_owned(),
495:             body: Some(data::resend_payment_verification_body(&token)),
496:         });
497:         cx.notify();
498:     }
499: 
500:     /// Handles `shop:checkout:*` REST answers (`recipient`, `preview`, `purchase`, `resend`).
501:     pub(super) fn shop_checkout_fetched(
502:         &mut self,
503:         key: &str,
504:         report: &Value,
505:         cx: &mut Context<Self>,
506:     ) {
507:         let ok = report["ok"] == true;
508:         let status = report["status"].as_u64().unwrap_or(0) as u16;
509:         let body = &report["body"];
510: 
511:         if let Some(rest) = key.strip_prefix("shop:checkout:recipient:") {
512:             if let Some((sku, uid_str)) = rest.split_once(':')
513:                 && let Ok(uid) = uid_str.parse::<dc_state::Id>()
514:                 && let Some(checkout) = self.shop.fiat_checkout.as_mut()
515:                 && checkout.sku == sku
516:                 && checkout.recipient_id == Some(uid)
517:             {
518:                 checkout.recipient_validity = if ok && body["valid"] == true {
519:                     RecipientValidity::Valid
520:                 } else {
521:                     RecipientValidity::Invalid
522:                 };
```

## applications (2)

### /api/applications/storefront/interactions/premium-button/:id

- Gravecord: `app\src\ui\app_storefront.rs:457`
- Route string: `/applications/storefront/interactions/premium-button/{sku}`

```rust
440:         plans: Vec::new(),
441:     }
442: }
443: 
444: impl Root {
445:     /// What a Premium button of this SKU shows now.
446:     pub(super) fn premium_button_state(&self, sku: Id) -> PremiumButton {
447:         premium_button(self.fetched.get(&premium_button_key(sku)), sku)
448:     }
449: 
450:     /// Asks once for a Premium button's SKU (`load` of module 232430 `D`); an answer that never comes, or fails,
451:     /// leaves the button loading as the official one does.
452:     pub(super) fn request_premium_button(&mut self, sku: Id) {
453:         let key = premium_button_key(sku);
454:         if self.requested.insert(key.clone()) {
455:             let _ = self.requests.send(Request::Fetch {
456:                 key,
457:                 route: format!("/applications/storefront/interactions/premium-button/{sku}"),
458:             });
459:         }
460:     }
461: 
462:     /// A Premium button's click (module 232430 `V`): the subscription's `SubscriptionDetailsModal` (module 168393)
463:     /// or the item's `ItemDetailsModal` (963179) over the app's store data, as the store's own cards open them.
464:     /// Nothing is bought here.
465:     pub(super) fn open_premium_button(&mut self, button: PremiumButton, cx: &mut Context<Self>) {
466:         let PremiumButton::Buy {
467:             app, detail, plans, ..
468:         } = button
469:         else {
470:             return;
471:         };
472:         if let StorefrontDetail::Subscription(listing) = detail.as_ref() {
473:             self.fetched
474:                 .insert(key_plans(&app, &listing.sku), Value::Array(plans));
475:         }
476:         let key = key("app", &app);
477:         if !self.fetched.contains_key(&key) {
478:             let _ = self.requests.send(Request::Fetch {
479:                 key,
480:                 route: format!("/applications/{app}/public?with_guild=false"),
481:             });
482:         }
483:         self.app_storefront = Some(Open {
484:             app,
485:             guild: None,
```

### /api/applications/:id/store-layout

- Gravecord: `app\src\ui\app_storefront.rs:504`
- Route string: `/applications/{app}/store-layout`

```rust
487:             from_button: true,
488:         });
489:         cx.notify();
490:     }
491: 
492:     /// Store of module 571077: the modal, with its reads.
493:     pub(crate) fn open_app_storefront(
494:         &mut self,
495:         app: String,
496:         guild: Option<u64>,
497:         cx: &mut Context<Self>,
498:     ) {
499:         for (what, route) in [
500:             (
501:                 "app",
502:                 format!("/applications/{app}/public?with_guild=false"),
503:             ),
504:             ("layout", format!("/applications/{app}/store-layout")),
505:             (
506:                 "skus",
507:                 format!("/store/published-listings/skus?application_id={app}"),
508:             ),
509:             (
510:                 "entitlements",
511:                 format!("/users/@me/applications/{app}/entitlements?exclude_consumed=false"),
512:             ),
513:         ] {
514:             let key = key(what, &app);
515:             if !self.fetched.contains_key(&key) {
516:                 let _ = self.requests.send(Request::Fetch { key, route });
517:             }
518:         }
519:         self.profile = None;
520:         self.full_profile = None;
521:         self.app_storefront = Some(Open {
522:             app,
523:             guild,
524:             detail: None,
525:             from_button: false,
526:         });
527:         cx.notify();
528:     }
529: 
530:     /// The answers of the modal's reads; a layout asks for its subscriptions' plans.
531:     pub(super) fn app_storefront_fetched(
532:         &mut self,
```

## channels (2)

### /api/channels/:id/linked-lobby

- Gravecord: `app\src\ui\channel_link.rs:58`
- Route string: `/channels/{channel_id}/linked-lobby`

```rust
41:     /// Module `428185`: `Remove Channel Link` confirm.
42:     ConfirmRemove {
43:         guild_id: Id,
44:         channel_id: Id,
45:         application_name: String,
46:         busy: bool,
47:         error: Option<String>,
48:     },
49:     /// Module `422542` `eo`: alert when viewer lacks `MANAGE_CHANNELS` / unlink permission.
50:     NoPermission,
51: }
52: 
53: /// Official `CHANNEL_LINKED_LOBBY` DELETE request (`435183` `removeLinkedLobby`, `652215`).
54: pub(crate) fn remove_linked_lobby_request(channel_id: Id) -> Request {
55:     Request::Rest {
56:         key: Some(UNLINK_LOBBY_KEY.to_owned()),
57:         method: reqwest::Method::DELETE,
58:         route: format!("/channels/{channel_id}/linked-lobby"),
59:         body: None,
60:     }
61: }
62: 
63: /// Formats `514810` (`N`): `Added by {username} on {linkedAtDate}` (`xPrJ+q`) or `Added on {linkedAtDate}` (`EyygeM`).
64: pub(crate) fn linked_metadata_line(
65:     linked_by_name: Option<&str>,
66:     linked_at_medium: Option<&str>,
67: ) -> Option<String> {
68:     let date = linked_at_medium?;
69:     if let Some(username) = linked_by_name.filter(|s| !s.is_empty()) {
70:         Some(dc_intl::format(
71:             "xPrJ+q",
72:             &[
73:                 ("username", Arg::Str(Cow::Borrowed(username))),
74:                 (
75:                     "linkedAtDate",
76:                     Arg::When {
77:                         date: Cow::Borrowed(date),
78:                         time: Cow::Borrowed(""),
79:                     },
80:                 ),
81:             ],
82:         ))
83:     } else {
84:         Some(dc_intl::format(
85:             "EyygeM",
86:             &[(
```

### /api/channels/:id/safety-warning/report-false-positive

- Gravecord: `app\src\ui\safety_tools.rs:947`
- Route string: `/channels/{channel_id}/safety-warning/report-false-positive`

```rust
930:                                     .text_size(px(14.))
931:                                     .line_height(px(18.))
932:                                     .text_color(color("--text-link"))
933:                                     .child(false_positive_text)
934:                                     .on_click(cx.listener(move |this, _, _, cx| {
935:                                         if let Some(m) = this.safety_tools.as_mut() {
936:                                             if m.submitting_false_positive {
937:                                                 return;
938:                                             }
939:                                             m.submitting_false_positive = true;
940:                                         }
941:                                         let _ = this.requests.send(Request::Rest {
942:                                             key: Some(format!(
943:                                                 "{FALSE_POSITIVE_PREFIX}{channel_id}"
944:                                             )),
945:                                             method: reqwest::Method::POST,
946:                                             route: format!(
947:                                                 "/channels/{channel_id}/safety-warning/report-false-positive"
948:                                             ),
949:                                             body: Some(Value::Null),
950:                                         });
951:                                         cx.notify();
952:                                     })),
953:                             ),
954:                     )
955:                     .into_any_element()
956:             }
957:             Slide::VibingWumpus { .. } => unreachable!(),
958:         };
959: 
960:         let show_back = matches!(slide, Slide::SafetyTips | Slide::AboutSafetyAlerts);
961:         let footer = div()
962:             .px(px(16.))
963:             .py(px(14.))
964:             .bg(color("--background-surface-higher"))
965:             .border_t_1()
966:             .border_color(color("--border-subtle"))
967:             .flex()
968:             .items_center()
969:             .justify_between()
970:             .child(
971:                 div()
972:                     .id("safety-tools-close")
973:                     .h(px(32.))
974:                     .px(px(14.))
975:                     .rounded(px(8.))
```

## safety-hub (2)

### /api/safety-hub/suspended/request-verification

- Gravecord: `app\src\ui\suspended_safety_hub.rs:210`
- Route string: `/safety-hub/suspended/request-verification`

```rust
193:             method: reqwest::Method::GET,
194:             route: "/age-verification/methods".to_owned(),
195:             body: None,
196:         }
197:     }
198: }
199: 
200: /// Module 962877 / 750481: initiate verification for a specific method (`POST /safety-hub/suspended/request-verification` or `/age-verification/verify`).
201: pub(crate) fn request_age_verification_method(
202:     method: AgeVerificationMethod,
203:     suspended_token: Option<&str>,
204:     classification_id: Option<&str>,
205: ) -> Request {
206:     if let Some(token) = suspended_token.filter(|t| !t.is_empty()) {
207:         Request::Rest {
208:             key: Some("safety-hub:age-verify-start".to_owned()),
209:             method: reqwest::Method::POST,
210:             route: "/safety-hub/suspended/request-verification".to_owned(),
211:             body: Some(serde_json::json!({
212:                 "token": token,
213:                 "from_classification_id": classification_id,
214:                 "method": method as u8,
215:             })),
216:         }
217:     } else {
218:         Request::Rest {
219:             key: Some("safety-hub:age-verify-start".to_owned()),
220:             method: reqwest::Method::POST,
221:             route: "/age-verification/verify".to_owned(),
222:             body: Some(serde_json::json!({ "method": method as u8 })),
223:         }
224:     }
225: }
226: 
227: fn age_copy(key: &str, fallback: &str) -> String {
228:     if dc_intl::has_key(key) {
229:         let s = dc_intl::t(key);
230:         if !s.trim().is_empty() && s != key {
231:             return s.to_owned();
232:         }
233:     }
234:     fallback.to_owned()
235: }
236: 
237: enum BannerKind {
238:     Info,
```

### /api/safety-hub/suspended/request-review/:id

- Gravecord: `app\src\ui\violation_appeal.rs:284`
- Route string: `/safety-hub/suspended/request-review/{classification_id}`

```rust
267:         let Some(modal) = self.violation_appeal_modal.as_mut() else {
268:             return;
269:         };
270:         if modal.submitting {
271:             return;
272:         }
273:         modal.sync_free_text_from_editor(cx);
274:         let Some(signal) = modal.signal else {
275:             return;
276:         };
277:         modal.submitting = true;
278:         modal.error = None;
279:         let classification_id = modal.classification_id.clone();
280:         let user_input = modal.free_text.clone();
281:         let suspended_token = modal.suspended_token.clone();
282:         let (route, body) = if let Some(token) = suspended_token {
283:             (
284:                 format!("/safety-hub/suspended/request-review/{classification_id}"),
285:                 serde_json::json!({
286:                     "signal": signal as u8,
287:                     "user_input": user_input,
288:                     "token": token,
289:                 }),
290:             )
291:         } else {
292:             (
293:                 format!("/safety-hub/request-review/{classification_id}"),
294:                 serde_json::json!({
295:                     "signal": signal as u8,
296:                     "user_input": user_input,
297:                 }),
298:             )
299:         };
300:         let _ = self.requests.send(Request::Rest {
301:             key: Some(format!("safety-hub-appeal:{classification_id}")),
302:             method: reqwest::Method::PUT,
303:             route,
304:             body: Some(body),
305:         });
306:         // Optimistically advance to RequestSent in offline/replay captures and mark the parent detail appealed.
307:         if let Some(detail) = self.violation_detail_modal.as_mut() {
308:             detail.appeal = super::violation_detail::ViolationAppealState::Appealed;
309:         }
310:         if let Some(modal) = self.violation_appeal_modal.as_mut() {
311:             modal.submitting = false;
312:             modal.slide = AppealSlide::RequestSent;
```

## tutorial (2)

### /api/tutorial/indicators/:id

- Gravecord: `app\src\ui\tutorial_tips.rs:544`
- Route string: `/tutorial/indicators/{id}`

```rust
527:     /// `shouldShow` (`i.Fr`, a mobile browser, is never true here).
528:     pub(super) fn should_show(&self, id: &str) -> bool {
529:         self.connected && !self.suppressed && self.visible.contains(id)
530:     }
531: 
532:     /// `shouldShowAnyIndicators`.
533:     pub(super) fn should_show_any(&self) -> bool {
534:         !self.suppressed
535:     }
536: 
537:     /// `TUTORIAL_INDICATOR_DISMISS`: the route of its `PUT`.
538:     pub(super) fn dismiss(&mut self, id: &'static str) -> String {
539:         self.confirmed.insert(id);
540:         if self.open == Some(id) {
541:             self.open = None;
542:         }
543:         self.recompute();
544:         format!("/tutorial/indicators/{id}")
545:     }
546: 
547:     /// `TUTORIAL_INDICATOR_SUPPRESS_ALL`: the route of its `POST`.
548:     pub(super) fn suppress_all(&mut self) -> &'static str {
549:         self.suppressed = true;
550:         self.open = None;
551:         "/tutorial/indicators/suppress"
552:     }
553: }
554: 
555: /// The keyframes of one property: (percent, value).
556: type Stops = &'static [(f64, f64)];
557: 
558: /// `inner-circle-loop_hqoWiU` (opacity, then scale) and its high priority variant.
559: const INNER_OPACITY: Stops = &[(0., 0.1), (42., 0.25), (100., 0.1)];
560: const INNER_OPACITY_HIGH: Stops = &[(0., 0.1), (42., 0.5), (100., 0.1)];
561: const INNER_SCALE: Stops = &[(0., 1.1), (42., 0.9), (100., 1.1)];
562: /// `outer-circle-loop_hqoWiU` and its high priority variant.
563: const OUTER_OPACITY: Stops = &[(0., 0.), (51., 0.2), (100., 0.)];
564: const OUTER_OPACITY_HIGH: Stops = &[(0., 0.), (51., 0.4), (100., 0.)];
565: const OUTER_SCALE: Stops = &[(0., 1.1), (51., 0.9), (100., 1.1)];
566: /// `exclaim-loop_hqoWiU` and `dot-loop_hqoWiU`: `translateY` in px.
567: const EXCLAIM_Y: Stops = &[
568:     (0., 0.),
569:     (21., -4.),
570:     (46., 0.),
571:     (51., 0.),
572:     (72., -4.),
```

### /api/tutorial/indicators/suppress

- Gravecord: `app\src\ui\tutorial_tips.rs:551`
- Route string: `/tutorial/indicators/suppress`

```rust
534:         !self.suppressed
535:     }
536: 
537:     /// `TUTORIAL_INDICATOR_DISMISS`: the route of its `PUT`.
538:     pub(super) fn dismiss(&mut self, id: &'static str) -> String {
539:         self.confirmed.insert(id);
540:         if self.open == Some(id) {
541:             self.open = None;
542:         }
543:         self.recompute();
544:         format!("/tutorial/indicators/{id}")
545:     }
546: 
547:     /// `TUTORIAL_INDICATOR_SUPPRESS_ALL`: the route of its `POST`.
548:     pub(super) fn suppress_all(&mut self) -> &'static str {
549:         self.suppressed = true;
550:         self.open = None;
551:         "/tutorial/indicators/suppress"
552:     }
553: }
554: 
555: /// The keyframes of one property: (percent, value).
556: type Stops = &'static [(f64, f64)];
557: 
558: /// `inner-circle-loop_hqoWiU` (opacity, then scale) and its high priority variant.
559: const INNER_OPACITY: Stops = &[(0., 0.1), (42., 0.25), (100., 0.1)];
560: const INNER_OPACITY_HIGH: Stops = &[(0., 0.1), (42., 0.5), (100., 0.1)];
561: const INNER_SCALE: Stops = &[(0., 1.1), (42., 0.9), (100., 1.1)];
562: /// `outer-circle-loop_hqoWiU` and its high priority variant.
563: const OUTER_OPACITY: Stops = &[(0., 0.), (51., 0.2), (100., 0.)];
564: const OUTER_OPACITY_HIGH: Stops = &[(0., 0.), (51., 0.4), (100., 0.)];
565: const OUTER_SCALE: Stops = &[(0., 1.1), (51., 0.9), (100., 1.1)];
566: /// `exclaim-loop_hqoWiU` and `dot-loop_hqoWiU`: `translateY` in px.
567: const EXCLAIM_Y: Stops = &[
568:     (0., 0.),
569:     (21., -4.),
570:     (46., 0.),
571:     (51., 0.),
572:     (72., -4.),
573:     (100., 0.),
574: ];
575: const DOT_Y: Stops = &[
576:     (0., 0.),
577:     (19., -5.),
578:     (44., 0.),
579:     (49., 0.),
```

## emoji-packs (1)

### /api/emoji-packs

- Gravecord: `app\src\ui\picker\nitro_packs.rs:23`
- Route string: `/emoji-packs`

```rust
6: 
7: use super::{Item, Section, SectionIcon, Target};
8: use crate::net::Request;
9: use crate::ui::tooltip::{Body, Side, Tip};
10: use crate::ui::{Root, color, server_landing, theme};
11: use dc_state::Id;
12: use dc_state::emoji_packs::{EmojiPack, EmojiPackStore, FetchState, PackEmoji};
13: use dc_state::premium::PremiumType;
14: use dc_tokens::Theme;
15: use gpui::{
16:     AnyElement, Context, Focusable as _, FontWeight, MouseButton, RenderImage, SharedString, div,
17:     img, linear_color_stop, linear_gradient, prelude::*, px, rgba, svg,
18: };
19: use serde_json::json;
20: use std::sync::{Arc, OnceLock};
21: 
22: pub(super) const FETCH_KEY: &str = "emoji-packs";
23: pub(super) const ROUTE: &str = "/emoji-packs";
24: const PINNED_STORAGE_KEY: &str = "emojiPacks.pinnedIds";
25: const DISCOVERY_DOT_DISMISSED_KEY: &str = "emojiPacks.discoveryDotDismissed";
26: const HYDRATED_KEY: &str = "emoji-packs:hydrated";
27: 
28: static BUTTON_GRADIENT_DARK: OnceLock<Arc<RenderImage>> = OnceLock::new();
29: static BUTTON_GRADIENT_LIGHT: OnceLock<Arc<RenderImage>> = OnceLock::new();
30: static PANEL_BG_DARK: OnceLock<Arc<RenderImage>> = OnceLock::new();
31: static PANEL_BG_DARKER: OnceLock<Arc<RenderImage>> = OnceLock::new();
32: static PANEL_BG_MIDNIGHT: OnceLock<Arc<RenderImage>> = OnceLock::new();
33: static PANEL_BG_LIGHT: OnceLock<Arc<RenderImage>> = OnceLock::new();
34: 
35: /// Whether the `2026-09-default-emojis` experiment is enabled for the active account (`490035.js`).
36: pub(super) fn experiment_enabled(root: &Root) -> bool {
37:     dc_state::emoji_packs::experiment_enabled(
38:         root.stores
39:             .experiments
40:             .variant(dc_state::emoji_packs::EXPERIMENT),
41:     )
42: }
43: 
44: /// Whether the picker's intention supports Nitro emoji packs (`200589.js` `z` / `307731.js` `Re`).
45: pub(super) fn intention_allows_packs(target: Target) -> bool {
46:     !matches!(
47:         target,
48:         Target::GiftConfetti | Target::SoundEmoji | Target::StickerEmoji
49:     )
50: }
51: 
```

## unfurler (1)

### /api/unfurler/embed-urls

- Gravecord: `app\src\ui\plugin_hooks\show_message_embeds.rs:105`
- Route string: `/unfurler/embed-urls`

```rust
88:                 let urls: Vec<String> = extract_urls(&msg.content)
89:                     .into_iter()
90:                     .filter(|u| !has_embed_for(&msg.embeds, u))
91:                     .map(|u| normalise_url(&u))
92:                     .collect();
93:                 if urls.is_empty() {
94:                     return;
95:                 }
96:                 let key = format!("{KEY_PREFIX}{channel_id}:{message_id}");
97:                 if let Ok(mut guard) = PENDING_UNFURL.lock() {
98:                     guard
99:                         .get_or_insert_with(HashMap::new)
100:                         .insert(key.clone(), (channel_id, message_id));
101:                 }
102:                 let _ = self.requests.send(Request::Rest {
103:                     key: Some(key),
104:                     method: reqwest::Method::POST,
105:                     route: "/unfurler/embed-urls".to_owned(),
106:                     body: Some(json!({ "urls": urls })),
107:                 });
108:             }
109:         }
110:     }
111: 
112:     pub(in crate::ui) fn show_message_embeds_answered(
113:         &mut self,
114:         key: &str,
115:         body: &Value,
116:         cx: &mut Context<Self>,
117:     ) -> bool {
118:         if !key.starts_with(KEY_PREFIX) {
119:             return false;
120:         }
121:         let target = PENDING_UNFURL
122:             .lock()
123:             .ok()
124:             .and_then(|mut g| g.as_mut().and_then(|m| m.remove(key)));
125:         let Some((channel_id, message_id)) = target else {
126:             return true;
127:         };
128:         let Some(raw_embeds) = body["embeds"].as_array() else {
129:             self.put_app_toast("No embeds returned for link.".to_owned(), false, cx);
130:             return true;
131:         };
132:         if raw_embeds.is_empty() {
133:             self.put_app_toast("No embeds returned for link.".to_owned(), false, cx);
```

## wishlist (1)

### /api/wishlist/gift-recommendations

- Gravecord: `app\src\ui\profile_editor\wishlist.rs:23`
- Route string: `/wishlist/gift-recommendations?application_ids=1096190356233670716&user_ids={user}&max_recommendations=15&localize=true`

```rust
6: use super::{FETCH_PREFIX, text};
7: use crate::ui::tooltip::{Side, Tip};
8: use crate::ui::{Root, color, icon};
9: use gpui::{AnyElement, Context, Div, IntoElement, SharedString, Window, div, prelude::*, px, rgba};
10: use serde_json::Value;
11: 
12: pub(super) const NITRO_TIER_2_SKU: &str = "521847234246082599";
13: 
14: /// Whether the suggestions header shows a dismiss (`×`) button (module 927071: shown once >= 3 items are hearted).
15: pub(super) fn shows_suggestions_dismiss(hearted_count: usize, dismissed: bool) -> bool {
16:     hearted_count >= 3 && !dismissed
17: }
18: 
19: /// `USER_WISHLIST_RECOMMENDATIONS` with the application ids the tab passes: the collectibles shop's own application
20: /// (`FYj` of module 652215) and this user.
21: pub(super) fn gifts_route(user: u64) -> String {
22:     format!(
23:         "/wishlist/gift-recommendations?application_ids=1096190356233670716&user_ids={user}&max_recommendations=15&localize=true"
24:     )
25: }
26: 
27: /// The skus of a wishlist answer, in the order the server listed them.
28: pub(super) fn wishlist_skus(body: &Value) -> Vec<String> {
29:     body["wishlist_items"]
30:         .as_array()
31:         .into_iter()
32:         .flatten()
33:         .filter_map(|item| item["sku"]["id"].as_str().map(str::to_owned))
34:         .collect()
35: }
36: 
37: /// The skus of the recommendations answer.
38: pub(super) fn gift_skus(body: &Value) -> Vec<String> {
39:     body["skus"]
40:         .as_array()
41:         .into_iter()
42:         .flatten()
43:         .filter_map(|sku| sku["id"].as_str().map(str::to_owned))
44:         .collect()
45: }
46: 
47: /// The grid's skus: the Nitro takeover (an empty sku) first, then the recommendations that are not hearted, at most
48: /// eight in all.
49: pub(super) fn suggested(gifts: &[String], hearted: &[String], takeover: bool) -> Vec<String> {
50:     let mut out: Vec<String> = Vec::new();
51:     if takeover {
```

## integrations (1)

### /api/integrations/:id/join

- Gravecord: `app\src\ui\settings\connection_card.rs:146`
- Route string: `/integrations/{integration}/join`

```rust
129:     });
130:     if !data["openid_params"].is_null() {
131:         body["openid_params"] = data["openid_params"].clone();
132:     }
133:     Request::Rest {
134:         key: Some(format!("{CALLBACK_KEY}{provider}")),
135:         method: reqwest::Method::POST,
136:         route: format!("/connections/{provider}/callback"),
137:         body: Some(body),
138:     }
139: }
140: 
141: /// `joinServer` of module 77468: `POST /integrations/{id}/join`.
142: pub(super) fn join_request(integration: &str) -> Request {
143:     Request::Rest {
144:         key: Some(format!("{JOIN_KEY}{integration}")),
145:         method: reqwest::Method::POST,
146:         route: format!("/integrations/{integration}/join"),
147:         body: None,
148:     }
149: }
150: 
151: /// `PLATFORM_TWITTER` of module 646514 (`unsafe_rawColors`, no CSS variable).
152: const TWITTER_BLUE: u32 = 0x1da1f2;
153: 
154: /// The card's Verified on Twitter condition (module 158935): only an X account (`twitter`) whose metadata `verified`
155: /// (`pK.TWITTER_VERIFIED`) is the string `"1"`; Bluesky and Mastodon take the mark only on the profile.
156: pub(super) fn twitter_verified(kind: &str, metadata: &Value) -> bool {
157:     kind == "twitter" && metadata["verified"].as_str() == Some("1")
158: }
159: 
160: /// The record's flags arrive as `0`/`1` (`visibility`, `metadata_visibility`) or booleans.
161: pub(super) fn flag(value: &Value) -> bool {
162:     value
163:         .as_bool()
164:         .unwrap_or_else(|| value.as_i64().is_some_and(|n| n == 1))
165: }
166: 
167: /// What the card shows of one switch, read from the account record.
168: pub(super) fn toggle_state(item: &Value, toggle: Toggle) -> bool {
169:     flag(&item[toggle.field()])
170: }
171: 
172: /// The switches a card has, in its order: Display on profile, then details (`hasMetadata`), status (`ewM`) and
173: /// friend sync (`txh`).
174: pub(super) fn toggles_of(kind: &str) -> Vec<Toggle> {
```

## wishlists (1)

### /api/wishlists/:id

- Gravecord: `app\src\ui\shop\data.rs:1687`
- Route string: `/wishlists/{id}?source=user_profile`

```rust
1670:         .unwrap_or_default()
1671: }
1672: 
1673: /// When a profile's first wishlist is read (`m` of module 634110): once, and again whenever the profile's
1674: /// `wishlist_settings.<id>.updated_at` differs from the one the list was read for (`fetchWishlist(id, updatedAt)` of
1675: /// module 808247 keeps it with the list). Gives the wishlist id and the request guard that carries that stamp.
1676: pub fn wishlist_read_guard(user: u64, profile: &serde_json::Value) -> Option<(String, String)> {
1677:     let id = wishlist_ids(profile).into_iter().next()?;
1678:     let stamp = profile["wishlist_settings"][id.as_str()]["updated_at"]
1679:         .as_str()
1680:         .unwrap_or_default()
1681:         .to_owned();
1682:     Some((id, format!("profile-wishlist:{user}@{stamp}")))
1683: }
1684: 
1685: /// `GET /wishlists/<id>?source=user_profile` (`fetchWishlist` of module 808247).
1686: pub fn wishlist_route(id: &str) -> String {
1687:     format!("/wishlists/{id}?source=user_profile")
1688: }
1689: 
1690: /// The icons of the profile's `badges` as the image urls the preview card draws in front of the product's own badge.
1691: pub fn profile_badge_urls(profile: &serde_json::Value) -> Vec<String> {
1692:     profile["badges"]
1693:         .as_array()
1694:         .into_iter()
1695:         .flatten()
1696:         .filter_map(|badge| badge["icon"].as_str())
1697:         .map(|icon| format!("https://cdn.discordapp.com/badge-icons/{icon}.png"))
1698:         .collect()
1699: }
1700: 
1701: /// `GET /users/<id>/profile`: where the wishlist ids come from (`fetchProfile` of module 803306).
1702: pub fn own_profile_route(user: u64) -> String {
1703:     format!(
1704:         "/users/{user}/profile?with_mutual_guilds=false&with_mutual_friends=false&with_mutual_friends_count=false"
1705:     )
1706: }
1707: 
1708: /// The last navigation option that stays visible when the row is `container` wide (`Wv` of module 3666 with one
1709: /// line): an option stays while it and the overflow button after it fit, the last option needs no overflow button.
1710: pub fn last_visible(widths: &[f32], overflow: f32, gap: f32, container: f32) -> usize {
1711:     let mut used = 0.0_f32;
1712:     let mut last = 0;
1713:     for (at, width) in widths.iter().enumerate() {
1714:         if width.is_nan() || *width > container {
1715:             continue;
```

## partner-sdk (1)

### /api/partner-sdk/applications/:id/application-storefront

- Gravecord: `app\src\ui\shop\game_shop.rs:316`
- Route string: `/partner-sdk/applications/{app}/application-storefront`

```rust
299:     }
300:     let h = remaining_secs / 3600;
301:     let m = (remaining_secs % 3600) / 60;
302:     let s = remaining_secs % 60;
303:     format!("{h:02}:{m:02}:{s:02}")
304: }
305: 
306: #[derive(Clone, Debug, Default, PartialEq)]
307: pub(in crate::ui) struct Storefront {
308:     pub app: String,
309:     pub pages: Vec<Page>,
310:     pub listings: HashMap<String, Listing>,
311:     pub promotion: Option<StorefrontPromotion>,
312: }
313: 
314: /// `GET /partner-sdk/applications/{id}/application-storefront` (`SOCIAL_LAYER_STOREFRONT_BY_APPLICATION_ID`).
315: pub(in crate::ui) fn storefront_route(app: &str) -> String {
316:     format!("/partner-sdk/applications/{app}/application-storefront")
317: }
318: 
319: pub(in crate::ui) fn storefront_key(app: &str) -> String {
320:     format!("shop:gameshop:{app}")
321: }
322: 
323: /// Module 371794 `YE`: `https://cdn.discordapp.com/app-assets/{app}/store/{asset}.webp?size={n}`.
324: pub(in crate::ui) fn asset_url(app: &str, asset: &str, size: u32) -> String {
325:     format!("https://cdn.discordapp.com/app-assets/{app}/store/{asset}.webp?size={size}")
326: }
327: 
328: /// The price as `Intl.NumberFormat("en-US", {style: "currency"})` shows it: a symbol for the few currencies en-US has
329: /// one for, else the code and a no-break space.
330: pub(in crate::ui) fn format_price(amount: i64, currency: &str, exponent: u32) -> String {
331:     let divisor = 10i64.pow(exponent);
332:     let (whole, fraction) = (amount / divisor, amount % divisor);
333:     let grouped = group_thousands(whole);
334:     let number = if exponent == 0 {
335:         grouped
336:     } else {
337:         format!("{grouped}.{fraction:0width$}", width = exponent as usize)
338:     };
339:     match currency.to_lowercase().as_str() {
340:         "usd" => format!("${number}"),
341:         "eur" => format!("\u{20ac}{number}"),
342:         "gbp" => format!("\u{a3}{number}"),
343:         other => format!("{}\u{a0}{number}", other.to_uppercase()),
344:     }
```

## voice (1)

### /api/voice/:id/match-public-key

- Gravecord: `app\src\ui\e2ee_verify.rs:92`
- Route string: `/voice/{user_id}/match-public-key`

```rust
75:             PersistenceNote::OtherOnly => dc_intl::format(
76:                 "qT5z87",
77:                 &[("helpArticle", Arg::Str(Cow::Borrowed(E2EE_HELP_URL)))],
78:             ),
79:             PersistenceNote::NeitherPersistent => dc_intl::format(
80:                 "6JLy+i",
81:                 &[("helpArticle", Arg::Str(Cow::Borrowed(E2EE_HELP_URL)))],
82:             ),
83:         }
84:     }
85: }
86: 
87: /// `POST /voice/{userId}/match-public-key` (module 730713).
88: pub(crate) fn match_public_key_request(user_id: Id, public_key: &str) -> Request {
89:     Request::Rest {
90:         key: Some(E2EE_MATCH_KEY.to_owned()),
91:         method: reqwest::Method::POST,
92:         route: format!("/voice/{user_id}/match-public-key"),
93:         body: Some(json!({ "public_key": public_key, "key_version": 1 })),
94:     }
95: }
96: 
97: fn bold_username_subtitle(username: &str) -> StyledText {
98:     let runs = dc_intl::format_runs("oc2kce", &[("username", Arg::Str(Cow::Borrowed(username)))]);
99:     let mut text = String::new();
100:     let mut highlights = Vec::new();
101:     for (chunk, hook) in runs {
102:         let start = text.len();
103:         text.push_str(&chunk);
104:         if hook.as_deref() == Some("$b") && start < text.len() {
105:             highlights.push((
106:                 start..text.len(),
107:                 HighlightStyle {
108:                     font_weight: Some(FontWeight(700.)),
109:                     color: Some(color("--text-strong").into()),
110:                     ..HighlightStyle::default()
111:                 },
112:             ));
113:         }
114:     }
115:     StyledText::new(text).with_highlights(highlights)
116: }
117: 
118: impl Root {
119:     /// Opens the E2EE User Verification modal (`730713`) for `user_id`.
120:     pub(super) fn open_e2ee_verify_modal(&mut self, user_id: Id, cx: &mut Context<Self>) {
```

## gravity-content (1)

### /api/gravity-content

- Gravecord: `app\src\ui\icymi.rs:104`
- Route string: `/gravity-content`

```rust
87: /// Builds `POST /gravity-content` batch hydration request (`4106`).
88: #[allow(dead_code)]
89: pub fn hydrate_content_request(
90:     message_items: &[(String, String)],
91:     activity_items: &[(String, String)],
92: ) -> Request {
93:     let msgs: Vec<Value> = message_items
94:         .iter()
95:         .map(|(cid, mid)| json!({ "channel_id": cid, "message_id": mid }))
96:         .collect();
97:     let acts: Vec<Value> = activity_items
98:         .iter()
99:         .map(|(uid, cid)| json!({ "user_id": uid, "content_id": cid }))
100:         .collect();
101:     Request::Rest {
102:         key: Some(ICYMI_HYDRATE_KEY.to_owned()),
103:         method: reqwest::Method::POST,
104:         route: "/gravity-content".to_owned(),
105:         body: Some(json!({
106:             "message_items": msgs,
107:             "activity_items": acts,
108:         })),
109:     }
110: }
111: 
112: #[cfg(feature = "capture")]
113: fn demo_icymi_items() -> Vec<IcymiItem> {
114:     vec![
115:         IcymiItem {
116:             id: "1".into(),
117:             timestamp: "12m ago".into(),
118:             kind: IcymiCardKind::GuildEvent {
119:                 guild_name: "gravecord community".into(),
120:                 channel_name: "stage-lounge".into(),
121:                 event_title: "Friday Night Community Watch Party".into(),
122:                 active_now: true,
123:                 start_time: "Now".into(),
124:                 interested_count: 42,
125:             },
126:         },
127:         IcymiItem {
128:             id: "2".into(),
129:             timestamp: "34m ago".into(),
130:             kind: IcymiCardKind::PlayedGame {
131:                 user_name: "plü".into(),
132:                 game_name: "Valorant".into(),
```

## activities (1)

### /api/activities

- Gravecord: `crates\dc-state\src\coded_links.rs:1038`
- Route string: `/activities/`

```rust
1021:     if let (Some(path), Some(query)) = (path, query)
1022:         && path.starts_with("/oauth2/authorize")
1023:     {
1024:         let (client, scopes) = oauth2_query(query);
1025:         if !client.is_empty() && scopes.iter().all(|scope| scope == APPLICATIONS_COMMANDS) {
1026:             push(Kind::AppOauth2Link, client);
1027:         }
1028:     }
1029:     if let Some(id) = path.and_then(app_directory_profile) {
1030:         push(Kind::AppDirectoryProfile, id.to_owned());
1031:     }
1032:     if let Some((app, sku)) = path.and_then(app_directory_store) {
1033:         match sku {
1034:             Some(sku) => push(Kind::AppDirectoryStorefrontSku, format!("{app}:{sku}")),
1035:             None => push(Kind::AppDirectoryStorefront, app.to_owned()),
1036:         }
1037:     }
1038:     if let Some(app) = path.and_then(|path| one_segment(path, "/activities/", digit_or_dash, true))
1039:     {
1040:         push(Kind::ActivityBookmark, app.to_owned());
1041:     }
1042:     if let Some(path) = path
1043:         && let Some(rest) = path.strip_prefix("/channels/")
1044:         && let Some((guild, product)) = rest.split_once("/shop/")
1045:         && is_digits(guild)
1046:         && is_digits(product)
1047:     {
1048:         push(Kind::GuildProduct, format!("{guild}-{product}"));
1049:     }
1050:     if let Some(path) = path
1051:         && let Some(guild) = path
1052:             .strip_prefix("/channels/")
1053:             .and_then(|rest| rest.strip_suffix("/shop"))
1054:         && is_digits(guild)
1055:     {
1056:         push(Kind::ServerShop, guild.to_owned());
1057:     }
1058:     if let Some((guild, sku)) = path.and_then(game_shop_path) {
1059:         let skus = storefront_skus(sku.as_deref(), parsed_query.as_deref());
1060:         if !skus.is_empty() {
1061:             push(Kind::SocialLayerStorefront, storefront_code(&skus, &guild));
1062:         }
1063:     }
1064:     if let Some(quest) = path.and_then(|path| one_segment(path, "/quests/", digit_or_dash, true)) {
1065:         push(Kind::QuestsEmbed, quest.to_owned());
1066:     }
```

