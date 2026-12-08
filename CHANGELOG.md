# Changelog

Built on Jehree's original BOOBS (`v3.2.1` for SPT 4.0).

## [4.0.0]

SPT `4.1.x` (`.NET 10`), server-only (FIKA host only). Extract `BOOBS-4.0.0.zip` into your SPT root folder so the mod sits at `SPT_Runtime/user/mods/BOOBS/`.

### Breaking changes
- Require SPT `4.1.x` (`~4.1.0`) on `.NET 10`. SPT 4.0 installs stay on Jehree's `v3.2.1`.
- Move the install path from `SPT/user/mods/BOOBS/` to `SPT_Runtime/user/mods/BOOBS/`.
- Replace `config.json` and the 6 `db/*.json` files with `config.jsonc`, `data/ammo_catalog.jsonc`, and optional `config.user.jsonc` overrides (with JSON Schemas in `schemas/`). Set `"preset": "Classic"` in `config.user.jsonc` for Jehree's v3.2.1 flat weights.
- Lowercase `ModGuid` from `com.jehree.BOOBS` to `com.jehree.boobs` for SPT Forge validation.

### Added
- Five balance presets: `Balanced` (default), `Classic` (Jehree's v3.2.1 static weights, with optional level scaling via `"enableLevelScaling": true`), `Hardcore`, `Abundant`, and `Custom`.
- Solo and FIKA co-op level progression that ramps AP ammo and high-tier ordnance across a wipe while ignoring FIKA Headless host profiles.
- Automatic discovery for new vanilla and modded playable ammo, shotgun shells, grenades, 40mm UGL shells, and signal flares (including `WTT-CommonLib` deferred `PostLoad` caliber wiring) with stable save-safe item IDs and stat-based rarity tiers, while skipping shrapnel, mounted weapons, airsoft BBs, and unfireable items.
- Localized custom box names across all SPT client languages (`{bullet} ammo pack ({count} pcs)` in English, `{bullet} ({count})` in other languages) plus clear short caliber labels (such as `.50 AE` vs `.50 BMG` and `12/70`).
- Auto-generated `config.user.jsonc` starter file on first start (never overwritten by updates), per-map/caliber/item overrides (`mapMultipliers`, `caliberMultipliers`, `itemMultipliers`, `excludedItems`, `includedItems`), overarching `"factory"` map support, and a startup notice if a legacy v3.2.1 `config.json` is still present.
- Per-field config salvage with `"did you mean"` hints in the server console, line/column JSON parse errors, and a single-line `Ready` boot banner reporting active counts and non-default overrides.
- Release automation (`release.ps1` with `-BumpVersion` and `-PackageOnly`), GitHub Actions CI/Release and VirusTotal scan workflows, GitHub issue and PR templates, `docs/how-it-works.md` and `CONTRIBUTING.md` guides, `mod.watch.jsonc` SPT upgrade watch profile, and automated unit, schema, and balance tests.

### Changed
- Inherit matching vanilla ammo pack 3D models, icons, and grid dimensions for curated boxes (avoiding stretched icons while keeping custom capacities and leaving vanilla templates untouched).
- Re-tier ammo automatically at `PostLoad + 100,000` (`1,100,000`) when a ballistics or realism mod (such as `P.L.A.T.E.`) changes bullet stats (disabled on `Classic` so static weights stay untouched).
- Keep all 173 curated v3.2.1 box IDs and register custom box templates for all playable ammo even when `enabled` or `enableAutoDiscovery` is `false`, so disabling BOOBS mid-wipe won't break stash saves.
- Exclude custom boxes from the Flea Market while letting traders buy them and keeping unpacked rounds tradeable.
- Preserve 100% of non-ammo loot share on mixed spawnpoints so maps like Labyrinth and Ground Zero don't suffer box inflation.
- Rebalance v4.0.0 preset caliber weights and small-pool damping so common Tarkov calibers lead raids and rare calibers stay scarce (`Classic` retains Jehree's exact v3.2.1 weights across all 25 vanilla calibers).
- Clone spawnpoint data per raid instead of mutating cached map baselines, preventing spawn drift across back-to-back raids.
- Append `spawnpointItemBlacklist` entries from `config.user.jsonc` onto the 4 built-in keycard, key, and container protections (set to `null` to clear).

### Fixed
- Restrict loose-loot matching to root items so weapons and magazines on gun racks are never overwritten.
- Drop fully excluded tiers from weight totals so excluding a single-item tier doesn't shrink the rest of its category's spawn budget.
- Track active FIKA squads reliably across co-op raids, concurrent solo starts, Headless sessions, and crashed lobbies without leaking stale squad levels.
- Classify modded shotgun shells (including slug-only gauges) consistently as shotgun boxes instead of splitting them into rifle tiers.
- Move `5_45x39_BP` (45 pen) from `PenMedium` to `PenHigh`, classify zero-fuze impact grenades and impact HE UGL shells as `High`, remove the duplicate `5_56x45_M856` entry, add `V40` and `ROP-30_WHITE`, and remap the three unfireable `patron_rsp_*` flare IDs to playable `weapon_rsp30_*` IDs.
