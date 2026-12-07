# Changelog

Built on Jehree's original BOOBS (`v3.2.1` for SPT 4.0).

## [4.0.0]

SPT `4.1.x` (`.NET 10`), server-only (FIKA host only). Extract `BOOBS-4.0.0.zip` into your SPT root folder so the mod sits at `SPT_Runtime/user/mods/BOOBS/`.

### Breaking changes
- Require SPT `4.1.x` (`~4.1.0`) on `.NET 10` (`IModMetadata`); SPT 4.0 installs stay on Jehree's `v3.2.1`.
- Move install path from `SPT/user/mods/BOOBS/` to `SPT_Runtime/user/mods/BOOBS/`.
- Replace `config.json` and the 6 `db/*.json` files with `config.jsonc`, `data/ammo_catalog.jsonc`, and optional `config.user.jsonc` overrides (backed by `config.schema.json`, self-contained `config.user.schema.json`, and `ammo_catalog.schema.json` in `schemas/`). Set `"preset": "Classic"` in `config.user.jsonc` for Jehree's v3.2.1 flat weights.
- Normalize `ModGuid` from `com.jehree.BOOBS` to lowercase `com.jehree.boobs` to match Forge `Mod::GUID_REGEX`.

### Added
- Ship five presets: `Balanced` (default), `Classic` (Jehree's v3.2.1 static caliber and tier weights by default with v4.0.0 catalog fixes, or opt-in `1 / 24 / 42` progression via `"enableLevelScaling": true`), `Hardcore`, `Abundant`, and `Custom`.
- Add solo and FIKA co-op PMC level progression (averaging active human PMC levels while ignoring Headless hosts) with a convex AP ramp for `PenHigh`, `PenVeryHigh`, and `High`-tier ordnance & flares across a wipe.
- Auto-discover playable vanilla and modded ammo (including nested underbarrel launchers, magazine adapters up to 4 hops, baseclass `Node` slot filters, slug-only shotguns, `includedItems` opt-ins by bullet or deterministic box ID, and pre-save catch-up rescans of in-place weapon/magazine filter updates) plus ordnance & flares with deterministic SHA-256 24-hex item IDs and stat-based tiering, while filtering out shrapnel, emplacements, airsoft BBs, and unfireable items.
- Populate localized custom box names, descriptions, and canonical 25-caliber short labels (disambiguating `.50 AE` vs `.50 BMG`, `7.62x54R`, `12/70`, `20/70`, and `20x1`) across every global server language, using `"{bullet} ammo pack ({count} pcs)"` in English (with English fallback for untranslated modded rounds) and `"{bullet} ({count})"` in non-English languages.
- Auto-generate a pure-LF commented starter `config.user.jsonc` on first server start (wired to self-contained `schemas/config.user.schema.json` with autocomplete and tooltips, never bundled in release zips), add offline preset/map/caliber reference comments to `config.jsonc`, and log a notice if a legacy v3.2.1 `config.json` is left behind.
- Salvage valid sibling fields when individual `config.jsonc` or `config.user.jsonc` entries have invalid types, reject numeric and comma-separated enum strings, deduplicate canonical map aliases both standalone and on merge, support overarching `"factory"` alongside all 13 canonical map slugs, and report 1-based line and column JSON parse errors.
- Report active box and ordnance & flare counts plus non-default override tags (`mult`, `looseRounds`, `autoDiscovery: off`, `retiered`) in the `Ready` startup banner, emit `"did you mean"` typo hints (filtered to loaded maps, UGL vs shotgun shell keys, and matching base/user schemas), warn on `Custom` Section 3 overrides only on actual mismatches, and attribute disabled-mod and per-item override warnings to `config.user.jsonc` or `config.jsonc`.
- Add `release.ps1` (3-schema Draft 2020-12 validation, base/user schema `DeepEquals` parity even with `-SkipTests`, `README.md`/`CHANGELOG.md` version and archive checks, Forge metadata verification, unset `SPT_DATA_PATH` test warning, and ordinally sorted deterministic 7-file POSIX `.zip` packaging), GitHub Actions CI (`.github/workflows/ci.yml`), isolated `Debug`/`Release` build outputs, `.gitattributes` pure-LF normalization, `mod.watch.jsonc` (`spt-data-diff` upgrade watch profile covering `Ammo`, `AmmoBox`, `ThrowWeap`, `GrenadeLauncher`, and classifier/donor fields), and a hardened xUnit test suite with shared fixtures, shallow-clone-safe `0c60c75` parity checks, `ConfigProvider` startup fallback coverage, and live balance assertions.

### Changed
- Inherit matching vanilla EFT `AMMO_BOX` 3D models, icons, and inventory grid dimensions for 168 of the 173 curated boxes (preferring matching-grid caliber siblings before mismatched bullet donors and adopting donor `Width`/`Height` on `ExactBulletAnyGrid` so icons never stretch, while preserving curated bullet capacities and leaving vanilla templates unmutated).
- Automatically re-tier curated boxes at `PostLoad` on non-`Classic` presets when a ballistics/realism mod materially alters live `PenetrationPower` or `Damage`, while keeping `Classic` static weights and unchanged curated tiers untouched.
- Union-merge `spawnpointItemBlacklist` arrays in `config.user.jsonc` onto the 4 built-in keycard, key, and container protections (`null` clears explicitly), and gate raid box pools strictly to registered box IDs (publishing registration state in `try/finally` and tracking collided or failed IDs separately so partial failures never fail open and pre-save catch-up warns once).
- Preserve all 173 curated boxes and their v3.2.1 24-hex item IDs (MongoIDs), and keep custom box templates for all playable ammo registered even when `"enabled": false` or `"enableAutoDiscovery": false` (while gating uncurated world loose loot spawning on `enableAutoDiscovery` or `includedItems`) so existing stashes stay safe.
- Skip unlootable, quest, or unexamined modded `AMMO_BOX` donors and explicitly enforce safe box properties (`ExaminedByDefault`, `Unlootable`, `QuestItem`) on generated boxes.
- Keep custom boxes off the Flea Market while letting traders buy them and keeping unpacked rounds tradeable.
- Preserve 100% of non-ammo loot share (including multi-hop weapon/magazine trees and guaranteed `IsAlwaysSpawn` spots) on mixed spawnpoints via lossless multiplier capping, preventing Labyrinth and Ground Zero box inflation while keeping `1.0x` total box counts aligned with vanilla.
- Balance v4.0.0 preset caliber weights, full-tier denominator flooring, and sublinear small-pool damping so common Tarkov calibers lead raids and small exotic or modded pools stay appropriately uncommon (keeping Jehree's v3.2.1 weights across all 25 vanilla calibers on static `Classic`, while still damping uncurated modded calibers).
- Clone world loose-loot spawnpoint records (across ammo-box spots and optional loose single-round spots), item metadata, and distribution entries per raid—and resolve each spot's root item on both pure and mixed spawnpoints—instead of mutating shared baselines in place, preventing multi-raid spawn drift.

### Fixed
- Filter world loose-loot matching to root items so weapons and magazines on gun racks are never overwritten.
- Omit fully excluded tiers from weight denominators (preventing category budget loss when excluding a sole-tier item such as `40x46_M576-SHOT`) while keeping full sibling-count division inside non-empty tiers.
- Retain active human PMC levels across multi-raid FIKA Headless sessions (6-hour monotonic TTL immune to backward NTP clock steps), accept `raidId`/`playerId` payloads, preserve host squads on game-start reconnects and active FIKA lobbies across concurrent solo raid starts, evict stale squadmates on same-server raid re-creation or lobby switch while keeping concurrent multi-host servers separate, and restore active FIKA servers when secondary raids end.
- Classify modded shotgun calibers—including buckshot+slug mixes, `WeapClass == "shotgun"` weapons, and gauge/bore/`.410` slug-only calibers—consistently as `Shell` boxes so modded shotguns never split across `Shell` and `Default` buckets.
- Retier `5_45x39_BP` (45 pen) from `PenMedium` to `PenHigh`, classify zero-fuze impact grenades as `High`, deduplicate `5_56x45_M856`, add `V40` and `ROP-30_WHITE`, and remap the three unfireable `patron_rsp_*` flare IDs to playable `weapon_rsp30_*` IDs.
