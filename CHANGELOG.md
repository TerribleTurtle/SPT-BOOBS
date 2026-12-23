# Changelog

Built on Jehree's original BOOBS (`v3.2.1` for SPT 4.0).

## [5.1.0]

> **SPT `5.0.x` (`.NET 10`) · Server-Only *(FIKA Host Only)* · Mid-Wipe Safe**
> Extract `BOOBS-5.1.0.zip` into your SPT root folder so the mod sits at `SPT_Runtime/user/mods/BOOBS/`.
> **On SPT `4.1.x`?** Download [`v4.0.0`](https://github.com/TerribleTurtle/SPT-BOOBS/releases/tag/v4.0.0). **On SPT `4.0`?** Stay on Jehree's [`v3.2.1`](https://sp-mod.com/mod/981/balanced-overhaul-of-bullet-spawns-boobs).

Adds a built-in SPT `5.0` Server Information Center (SIC) web configuration UI and live next-raid config reload—no extra mods or setup required.

### Added
- **Built-in Server Information Center web UI (`/boobs`):** Automatically appears in SPT's SIC sidebar and Mod Pages after install, organized into three tabs (**General & Rules**, **Calibers & Maps**, and **Item Overrides**) styled to match SPT `5.0` across desktop and mobile viewports.
- **Live next-raid reload & comment-preserving overrides:** Switch presets (`Classic`, `Hardcore`, `Balanced`, `Abundant`, `Custom`), toggle grenades/UGL/flares, level scaling, loose single-round spots, or `debugLogs`, tune all 31 built-in and modded calibers plus all 18 raid maps (with overarching `factory` and `laboratory` inheritance), and search or override any ammo box or ordnance item by localized EFT name, caliber, tier, or 24-hex ID without restarting SPT. Saves only minimal diffs to `config.user.jsonc` while keeping `config.jsonc` comments and any hand-edited Section 5 `custom` overrides untouched.
- **Built-in `/configs` integration & safety guards:** Registers BOOBS under `/configs` → **Mods** for raw JSON, Section 5 `custom` tables, and `spawnpointItemBlacklist` editing, detects runtime-vs-disk drift, warns before and after saving startup-only changes (enabling after a disabled boot, turning on `enableAutoDiscovery` after booting with it off, or force-including unhydrated `includedItems` IDs), and requires confirmation before **Reset Overrides** restores the clean `config.user.jsonc` starter template.

### Upgrading from 5.0.0
- Drop-in update: `configVersion` stays `1`, all 186 curated box IDs and 32 ordnance entries stay identical, and existing `config.user.jsonc` overrides carry over cleanly.

## [5.0.0]

> **SPT `5.0.x` (`.NET 10`) · Server-Only *(FIKA Host Only)* · Official SPT `5.0` Release**
> Extract `BOOBS-5.0.0.zip` into your SPT root folder so the mod sits at `SPT_Runtime/user/mods/BOOBS/`.
> **On SPT `4.1.x`?** Download [`v4.0.0`](https://github.com/TerribleTurtle/SPT-BOOBS/releases/tag/v4.0.0). **On SPT `4.0`?** Stay on Jehree's [`v3.2.1`](https://sp-mod.com/mod/981/balanced-overhaul-of-bullet-spawns-boobs).

Official release for SPT `5.0.x` (`.NET 10`, built against official `SPTushonka.*` `5.0.0` / EFT `1.3.5.1.48982`), server-only (FIKA host only).

### Breaking changes
- Require SPT `5.0.x` (`~5.0.0`) on `.NET 10`.
- When upgrading from Jehree's `v3.2.1` (SPT 4.0): move to `SPT_Runtime/user/mods/BOOBS/`, replace `config.json` and `db/*.json` with `config.jsonc` / `data/ammo_catalog.jsonc` / optional `config.user.jsonc` (set `"preset": "Classic"` for flat v3.2.1 weights), and note the lowercase `com.jehree.boobs` `ModGuid` for Forge validation.

### Highlights
- **Official SPT 5.0.0 build & verification:** Built against official `SPTushonka.*` `5.0.0` packages and verified against official SPT `5.0.0-RELEASE` (`6f2bddd`, EFT `1.3.5.1.48982`) across all 18 playable raid maps (35,940 total spawnpoints, 9,810 active ammo-box spots, 24 blacklisted spots across Customs, Streets, and Woods, 49 loose-round-only spots, and 1,920 spared weapon/magazine child-ammo spots).
- **18 SPT 5.0 raid maps:** Full support for `factory_event`, `icebreaker`, `laboratory_dark`, `laboratory_event`, and `terminal` (skipping the `sandbox_start` tutorial), plus overarching `"factory"` and `"laboratory"`/`"labs"` map multiplier inheritance and PascalCase `LocationTable` key normalization.
- **186 curated boxes across 28 calibers & 32 ordnance/flares:** Preserves all 173 historical `v3.2.1` box IDs untouched alongside 13 deterministic SPT 5.0 box IDs (`5.8x42`, `.308 ME`, `9.3x64`, new `7.62x25` TT rounds, and `.50 AE` FMJ Bull) and adds `M8230` CS gas to the curated ordnance pool.
- **Full v4+ feature set on SPT 5.0:** Five balance presets (`Balanced` default, `Classic`, `Hardcore`, `Abundant`, `Custom`), solo & FIKA co-op level progression, automatic discovery & `PostLoad` ballistics re-tiering for vanilla and modded ammo (skipping seasonal/Halloween `*_event` / `*_hell<digits>` variants, shrapnel, mounted weapons, and airsoft BBs), vanilla ammo pack model inheritance (including BSG's 1x1 `.50 BMG` bundle), full multi-locale box names, Flea exclusion with trader sellability, mixed-spot non-ammo preservation, and root-only gun-rack protection.

### Changed since `5.0.0-pre.2`
- Update SPT 5.0 server package target from `5.0.0-pre.202612152000` to official `5.0.0`.
- Re-baseline live 18-map loose-loot invariants for official SPT `5.0.0-RELEASE` (`6f2bddd`) and verify live server raid generation, Flea exclusion, and multi-raid idempotence.

## [5.0.0-pre.2]

Bleeding-edge pre-release for SPT `5.0.x` (`.NET 10`, built against `5.0.0-pre.202612152000`), server-only (FIKA host only). For stable SPT `4.1.x`, use `v4.0.0`. Extract `BOOBS-5.0.0-pre.2.zip` into your SPT root folder so the mod sits at `SPT_Runtime/user/mods/BOOBS/`.

### Changed
- Update SPT 5.0 server package target from `5.0.0-pre.202612031808` to `5.0.0-pre.202612152000` (verified against `5.0.0-BEM-20261215` / EFT `1.3.5.1.48982`).
- Re-baseline live 18-map loose-loot invariants for upstream's December 15 loose-loot dump updates (35,610 total spawnpoints, 9,731 active ammo-box spots, 22 blacklisted spots across Customs, Streets, and Woods, 49 loose-round-only spots, and 1,874 spared weapon/magazine child-ammo spots) and verify verbatim `Template.Root` preservation on untouched upstream spawnpoints across multi-raid idempotence tests.

## [5.0.0-pre.1]

Bleeding-edge pre-release for SPT `5.0.x` (`.NET 10`), server-only (FIKA host only). For stable SPT `4.1.x`, use `v4.0.0`. Extract `BOOBS-5.0.0-pre.1.zip` into your SPT root folder so the mod sits at `SPT_Runtime/user/mods/BOOBS/`.

### Breaking changes
- Require SPT `5.0.x` (`~5.0.0`) on `.NET 10`. SPT `4.1.x` installs stay on `v4.0.0`; SPT 4.0 installs stay on Jehree's `v3.2.1`.
- Move the install path from `SPT/user/mods/BOOBS/` to `SPT_Runtime/user/mods/BOOBS/`.
- Replace `config.json` and the 6 `db/*.json` files with `config.jsonc`, `data/ammo_catalog.jsonc`, and optional `config.user.jsonc` overrides (with JSON Schemas in `schemas/`). Set `"preset": "Classic"` in `config.user.jsonc` for Jehree's v3.2.1 flat weights.
- Lowercase `ModGuid` from `com.jehree.BOOBS` to `com.jehree.boobs` for SPT Forge validation.

### Added
- Full SPT 5.0 support across all 18 raid maps (including `factory_event`, `icebreaker`, `laboratory_dark`, `laboratory_event`, and `terminal`, while skipping the `sandbox_start` tutorial), 186 curated ammo boxes across 28 calibers (adding `5.8x42`, `.308 ME`, `9.3x64`, new `7.62x25` TT rounds, and `.50 AE` FMJ Bull), and 32 curated ordnance & flares (adding `M8230` CS gas).
- Five balance presets: `Balanced` (default), `Classic` (Jehree's v3.2.1 static weights, with optional level scaling via `"enableLevelScaling": true`), `Hardcore`, `Abundant`, and `Custom`.
- Solo and FIKA co-op level progression that ramps AP ammo and high-tier ordnance across a wipe while ignoring FIKA Headless host profiles.
- Automatic discovery for new vanilla and modded playable ammo, shotgun shells, grenades, 40mm UGL shells, and signal flares (including `WTT-CommonLib` deferred `PostLoad` caliber wiring) with stable save-safe item IDs and stat-based rarity tiers, while skipping shrapnel, mounted weapons, airsoft BBs, seasonal/Halloween event variants, and unfireable items.
- Localized custom box names across all SPT client languages (`{bullet} ammo pack ({count} pcs)` in English, `{bullet} ({count})` in other languages) plus clear short caliber labels (such as `5.8x42`, `.308 ME`, `9.3x64`, `.50 AE` vs `.50 BMG`, and `12/70`).
- Auto-generated `config.user.jsonc` starter file on first start (never overwritten by updates), per-map/caliber/item overrides (`mapMultipliers`, `caliberMultipliers`, `itemMultipliers`, `excludedItems`, `includedItems`), overarching `"factory"` and `"laboratory"`/`"labs"` map variant inheritance, and a startup notice if a legacy v3.2.1 `config.json` is still present.
- Per-field config salvage with `"did you mean"` hints in the server console, line/column JSON parse errors, and a single-line `Ready` boot banner reporting active counts and non-default overrides.
- Release automation (`release.ps1` with `-BumpVersion` and `-PackageOnly`), GitHub Actions CI/Release and VirusTotal scan workflows, GitHub issue and PR templates, `docs/how-it-works.md` and `CONTRIBUTING.md` guides, `mod.watch.jsonc` (`schemaVersion: 2`) SPT upgrade watch profile, and automated unit, schema, and balance tests.

### Changed
- Inherit matching vanilla ammo pack 3D models, icons, and grid dimensions for curated boxes (including BSG's 1x1 `.50 BMG` box bundle, avoiding stretched icons while keeping custom capacities and leaving vanilla templates untouched).
- Re-tier ammo automatically at `PostLoad + 100,000` (`1,100,000`) when a ballistics or realism mod (such as `P.L.A.T.E.`) changes bullet stats (disabled on `Classic` so static weights stay untouched).
- Keep all 173 curated v3.2.1 box IDs untouched alongside 13 deterministic SPT 5.0 box IDs, and register custom box templates for all playable ammo even when `enabled` or `enableAutoDiscovery` is `false`, so disabling BOOBS mid-wipe won't break stash saves.
- Exclude custom boxes from the Flea Market while letting traders buy them and keeping unpacked rounds tradeable.
- Preserve 100% of non-ammo loot share on mixed spawnpoints so maps like Labyrinth and Ground Zero don't suffer box inflation.
- Rebalance v4.0.0 preset caliber weights and small-pool damping so common Tarkov calibers lead raids and rare calibers stay scarce (`Classic` retains Jehree's exact v3.2.1 weights across all 25 legacy calibers plus balanced baseline weights for the 3 new SPT 5.0 calibers).
- Clone spawnpoint data per raid instead of mutating cached map baselines, preventing spawn drift across back-to-back raids.
- Append `spawnpointItemBlacklist` entries from `config.user.jsonc` onto the 4 built-in keycard, key, and container protections (set to `null` to clear).

### Fixed
- Restrict loose-loot matching to root items so weapons and magazines on gun racks are never overwritten.
- Drop fully excluded tiers from weight totals so excluding a single-item tier doesn't shrink the rest of its category's spawn budget.
- Track active FIKA squads reliably across co-op raids, concurrent solo starts, Headless sessions, and crashed lobbies without leaking stale squad levels.
- Classify modded shotgun shells (including slug-only gauges) consistently as shotgun boxes instead of splitting them into rifle tiers.
- Move `5_45x39_BP` (45 pen) from `PenMedium` to `PenHigh`, classify zero-fuze impact grenades and impact HE UGL shells as `High`, remove the duplicate `5_56x45_M856` entry, add `V40`, `M8230`, and `ROP-30_WHITE`, and remap the three unfireable `patron_rsp_*` flare IDs to playable `weapon_rsp30_*` IDs.

## [4.0.0]

> **SPT `4.1.x` (`.NET 10`) · Server-Only *(FIKA Host Only)***
> Extract `BOOBS-4.0.0.zip` into your SPT root folder so the mod sits at `SPT_Runtime/user/mods/BOOBS/`.
> **On SPT `5.0.x`?** Download the [latest `5.x` release](https://github.com/TerribleTurtle/SPT-BOOBS/releases/latest) instead. **On SPT `4.0`?** Stay on Jehree's [`v3.2.1`](https://sp-mod.com/mod/981/balanced-overhaul-of-bullet-spawns-boobs).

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
