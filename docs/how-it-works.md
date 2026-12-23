# How BOOBS Works (Math & Reference)

This guide covers the startup order, curated catalog, modded ammo auto-discovery, separate box and ordnance weight math, mixed-spot loot rules, FIKA level tracking, and config checks behind BOOBS. For installation and everyday config tweaks, see [README.md](../README.md).

Core constants, SPT 5.0.x load priorities, EFT baseclass IDs, safety clamps, and built-in presets live in [`BOOBS/Core/BoobsConstants.cs`](../BOOBS/Core/BoobsConstants.cs).

## 1. Built-in preset parameter matrix

| Parameter | `Classic` | `Hardcore` | `Balanced` *(Default)* | `Abundant` |
| :--- | :---: | :---: | :---: | :---: |
| Base Spawn Mult (`baseSpawnChanceMultiplier`) | `1.0x` | `0.75x` | `1.0x` | `1.40x` |
| Level Scaling (`enableLevelScaling`) | `false` *(opt-in)* | `true` | `true` | `true` |
| Loose Round Spots (`includeLooseAmmoSpawnpoints`) | `false` | `false` | `false` | `false` |
| Level Curve (`min / full / max`) | `1 / 24 / 42` *(if on)* | `1 / 30 / 48` | `1 / 24 / 42` | `1 / 18 / 36` |
| Curve Floors -> Max (`penMed / penHigh / penVeryHigh / highLoose -> max`) | `0.75 / 0.25 / 0.08 / 0.25 -> 1.35` *(if on)* | `0.60 / 0.15 / 0.04 / 0.15 -> 1.15` | `0.75 / 0.25 / 0.08 / 0.25 -> 1.35` | `0.85 / 0.45 / 0.20 / 0.45 -> 1.50` |
| Modded Caliber Weight (`defaultModdedCaliberWeight`) | `0.70` | `0.55` | `0.70` | `0.85` |
| Caliber Weights | `v3.2.1 static` (`DefaultCaliberWeights`) | `BalancedCaliberWeights` | `BalancedCaliberWeights` | `BalancedCaliberWeights` |
| Standard Box Tiers (`Crap / FleshMed / FleshHigh / PenMed / PenHigh / PenVeryHigh`) | `1.0 / 0.80 / 0.60 / 0.50 / 0.20 / 0.10` | `1.0 / 0.75 / 0.45 / 0.40 / 0.12 / 0.04` | `1.0 / 0.80 / 0.55 / 0.50 / 0.20 / 0.08` | `1.0 / 0.85 / 0.65 / 0.65 / 0.35 / 0.18` |
| Shotgun Shell Tiers (`Crap / PenMed / FleshMed / FleshHigh / PenHigh / Util`) | `1.0 / 0.80 / 0.60 / 0.30 / 0.30 / 0.10` | `1.0 / 0.70 / 0.55 / 0.25 / 0.18 / 0.08` | `1.0 / 0.80 / 0.60 / 0.30 / 0.30 / 0.10` | `1.0 / 0.85 / 0.65 / 0.40 / 0.45 / 0.15` |
| Ordnance & Flare Tiers (`Low / Medium / High`) | `1.0 / 0.60 / 0.20` | `1.0 / 0.45 / 0.10` | `1.0 / 0.60 / 0.20` | `1.0 / 0.75 / 0.35` |

When `"preset": "Custom"` is active, BOOBS reads Section 5 (`"custom"`) in `config.jsonc` and `config.user.jsonc`, inheriting `Balanced` defaults for any field you omit.

### Caliber and category baseline weights

All presets share the same weights across 16 keys:

- Ordnance & flares: `Grenades` (`0.4`), `UGL` (`0.1`), `Flares` (`0.2`).
- Core calibers: `5_45x39`, `5_56x45`, `7_62x39`, `9x19`, and `12x70` (`1.0`); `7_62x51` and `7_62x54R` (`0.8`); `7_62x25`, `9x18`, and `20x70` (`0.7`); `338lapua` (`0.30`); `50bmg` (`0.20`); `Disk` (`0.05`).

`BalancedCaliberWeights` (`Hardcore`, `Balanced`, and `Abundant`) lowers 15 specialist or small-pool calibers compared to `Classic` (`DefaultCaliberWeights`): `45` (`1.0 -> 0.85`), `300blk` (`1.0 -> 0.70`), `9x21` / `9x39` / `5_7x28` (`1.0 -> 0.65`), `366tkm` (`1.0 -> 0.60`), `4_6x30` (`1.0 -> 0.55`), `5_8x42` (`0.80 -> 0.55`), `357` (`0.80 -> 0.45`), `308me` (`0.70 -> 0.40`), `12_7x55` (`0.60 -> 0.35`), `9_3x64` (`0.60 -> 0.35`), `23x75` (`1.0 -> 0.35`), `50ae` (`0.80 -> 0.35`), and `6_8x51` (`0.80 -> 0.25`).

## 2. Startup order, curated catalog, and auto-discovery

### Three-stage startup (`BoobsPlugin.cs`)

1. Early load (`499,950`, before `HandbookCallbacks` at `500,000`): Loads `data/ammo_catalog.jsonc`, scans playable ammo and ordnance, and registers custom box templates before SPT builds Handbook and Trader caches. Registration still runs when `enabled` or `enableAutoDiscovery` is `false` so BOOBS boxes already sitting in a player's stash never break profile loading.
2. Pre-save catch-up (`599,990`, right before `SaveCallbacks` locks custom items at `600,000`): Re-scans weapon, magazine, and launcher slot filters (expanding baseclass `Node` filters to concrete items), registers any late modded ammo added between `499,951` and `599,989`, and pre-registers dormant save-safe box templates for priced non-excluded ammo whose weapon filters may be patched later at `PostLoad` (such as `WTT-ServerCommonLib`'s `addCaliberToAllCloneLocations`).
3. Post-load (`1,100,000`, `PostLoad + 100,000`; skipped when `enabled` is `false`): Runs after `PostLoad` frameworks (`1,000,000`) and late ballistics overhauls (such as `P.L.A.T.E.` at `1,009,000`). Re-scans weapon filters to promote any deferred modded rounds now wired to a playable weapon into the active pool (keeping unfireable calibers dormant), refreshes stat tiers after ballistics edits, attaches `LooseLootTransformer` to every loaded raid map (skipping tutorial `sandbox_start`), logs config warnings, and prints the `Ready` banner. Curated boxes stay fixed on `Classic` and re-tier on other presets only when a bullet crosses a tier boundary (`|deltaPen| >= 1`, `|deltaDamage| >= 1.0`, or flashbang flag change) or gets a major stat rework (`|deltaPen| >= 5` or `|deltaDamage| >= 15.0`).

### Curated catalog (`data/ammo_catalog.jsonc`)

- 186 curated boxes across 28 canonical calibers (preserving all 173 historical `v3.2.1` 24-hex `boxMongoId`s untouched plus 13 deterministic SPT 5.0 boxes across `5_8x42`, `308me`, `9_3x64`, `7_62x25`, and `50ae`; `5_45x39_BP` sits in `PenHigh` at 45 pen; the duplicate `5_56x45_M856` entry is removed), 6 `boxTypes` (`Default` `1x1`, `Small` `1x1`, `Medium` `1x1`, `Large` `2x1`, `Shell` `1x1`, `Lapua` `3x1`), and 28 `caliberAliases`.
- 32 curated ordnance & flares (`looseItems` array): 13 grenades (including `V40` and `M8230` CS gas), 7 40mm UGL shells, and 12 signal flares (`26x75` cartridges plus playable `weapon_rsp30_*` and `weapon_rop30_*` handhelds).

### Modded ammo auto-discovery and stat tiers

`AmmoCatalogService` scans non-stationary weapons (chambers, internal cartridges, and attachment slots up to depth `4`), compatible magazines, and underbarrel launcher mods:

- Skipped items: `Unlootable` items, `QuestItem` templates, items with `Handbook.Price <= 0`, `shrapnel*` fragments, airsoft BBs (`6241c316234b593b5676b637`), and stationary or unfireable calibers (`Caliber127x108`, `Caliber30x29`, `Caliber725`, `Caliber6mm`). Listing a 24-hex bullet, box, or ordnance ID in `includedItems` opts an uncurated item in even when `enableAutoDiscovery` is `false`.
- Category routing: `Caliber26x75` cartridges and slotless `weapon_rsp30_*` / `weapon_rop30_*` handhelds go to `Flares`. `Caliber40x46`, `Caliber40mmRU`, and launcher-only rounds go to `UGL`. Uncurated `ThrowWeap` items (except `*_event` and Halloween `*_hell<digits>` variants) go to `Grenades`. All other playable rounds get custom ammo boxes.
- Box size, round count, and stable IDs: Known calibers reuse their curated box type and median round count. New shotgun gauges use `Shell` (`1x1`); other new calibers use `Large` (`2x1`) when `StackMaxSize <= 20` or `Medium` (`1x1`), anchored to `StackMaxSize` (or `30` when `<= 0`). Round count tapers by `0.50x` for `PenVeryHigh` and `0.75x` for `PenHigh` (clamped to `5..100`). Auto-discovered box IDs take the first 24 hex characters of `SHA-256("com.jehree.boobs:ammobox:v1:<bulletId>")`, appending `:<counter>` only on an ID collision.
- Stat tier thresholds (`AmmoTierClassifier`):
  - Standard bullets (`Default`): `PenVeryHigh` (`pen >= 48`), `PenHigh` (`37..47`), `PenMedium` (`25..36`), `FleshHigh` (`pen < 25` and `damage >= 80`), `FleshMedium` (`pen < 25` and `65 <= damage < 80`), `Crap` (`pen < 25` and `damage < 65`).
  - Shotgun rounds (`Shell`, `effectiveDamage = damage * max(1, ProjectileCount ?? BuckshotBullets ?? 1)`): `Util` (`damage <= 15` or `IsLightAndSoundShot`), `PenHigh` (`pen >= 28`), `PenMedium` (`20..27`), `FleshHigh` (`effectiveDamage >= 320`), `FleshMedium` (`210 <= effectiveDamage < 320`), `Crap` (`effectiveDamage < 210`).
  - `Grenades`: `Low` (`FragmentsCount <= 0`), `High` (`0 <= FuzeArmTimeSec <= 2.5` or `FragmentsCount >= 95`), `Medium` otherwise.
  - `UGL`: `Low` (`IsLightAndSoundShot` or `FragmentsCount <= 0 && damage < 170`), `High` (`FragmentsCount > 0 && 0 <= FuzeArmTimeSec <= 0.10`), `Medium` otherwise.
  - `Flares`: `High` (template name contains `red`, `acidgreen`, `blue`, or `airdrop`), `Medium` (`green`), `Low` otherwise.

### Custom box models, locales, and Flea exclusion (`CustomAmmoBoxService`)

- Models and grid sizes: Clones a clean non-`_damaged` vanilla or modded `AMMO_BOX` donor with the closest round count (exact bullet + grid -> same-caliber sibling + grid -> exact bullet any grid -> catalog fallback bundle) without modifying the donor template.
- Traders and Flea Market: Registers boxes under Handbook category `5b47574386f77428ca22b33c` (`1,000 RUB` base price, ~`1,500 RUB` static valuation in `/client/items/prices`) with `AddToFleaPriceDb = false`, `CanSellOnRagfair = false`, and `StackMaxSize = 1`. Traders buy the boxes, `/client/ragfair/find` excludes them from the Flea Market, and unpacked rounds trade normally (SPT splits unpacked stacks when a box holds more than the bullet's `StackMaxSize`).
- Localized names: Populates every client language in `LocaleTable.Global`. English uses `"{bulletName} ammo pack ({count} pcs)"`, other languages with a translated bullet name use `"{localizedBulletName} ({count})"`, and short names use `"{bulletShortName} - {caliberShortLabel}"` across 28 short caliber tags (such as `.50 AE`, `.50 BMG`, `5.8x42`, `.308 ME`, `9.3x64`, `12/70`, `.300`, and `20x1`).

## 3. Separate weight pipelines, small-pool damping, and level curves

### Level curve math (`LootWeightCalculator`)

When `enableLevelScaling` is `true` and an active human party level is known, BOOBS clamps `level` to `[minLevel, maxLevel]`:

- At or below `fullLevel`, let `t = (level - minLevel) / (fullLevel - minLevel)` and `factor = atMin + t^p * (1.0 - atMin)`:
  - `PenMedium` (`Default` and `Shell`): `p = 1.0` (linear ramp from `penMediumAtMin -> 1.0`).
  - `PenHigh` (`Default` and `Shell`) and `High` ordnance & flares: `p = 1.5` (from `penHighAtMin` or `highLooseAtMin -> 1.0`).
  - `PenVeryHigh` (`Default`): `p = 2.0` (quadratic early-wipe holdback from `penVeryHighAtMin -> 1.0`).
- Above `fullLevel`: `PenMedium` stays at `1.0` (so 2-tier calibers like `6_8x51` keep shifting toward AP late-wipe), while `PenHigh`, `PenVeryHigh`, and `High` ordnance & flares climb linearly to `highTierAtMax` at `maxLevel`.
- `Crap`, `FleshMedium`, `FleshHigh`, `Util`, and `Low` / `Medium` ordnance & flares stay at `1.0x` across all levels.

### Pipeline A: Curated and auto-discovered ammo boxes

1. Group active registered boxes by caliber and set `categoryTotal = caliberWeight * 10,000` (using `defaultModdedCaliberWeight` for unlisted modded calibers).
2. Apply per-item overrides: excluding either `boxMongoId` or `bulletId` (or setting `itemMultipliers <= 0`) sets that box to `0.0`; otherwise `itemMultipliers[boxMongoId]` overrides `itemMultipliers[bulletId]`, defaulting to `1.0`. If every box in a tier is `0.0`, that tier drops out instead of shrinking sibling tiers.
3. Apply small-pool damping and the 6-tier denominator floor:
   - Static `Classic` curated calibers (`enableLevelScaling: false`) keep `poolScale = 1.0` and `denominator = sum(effMult)` for exact `v3.2.1` parity.
   - All other pools (`Hardcore`, `Balanced`, `Abundant`, `Custom`, level-scaled `Classic`, and uncurated modded calibers) set `poolScale = min(1.0, sqrt(N / 6.0))` for `N` eligible boxes in that caliber (`effectiveCategoryTotal = categoryTotal * poolScale`) and floor the denominator at the full 6-tier base sum `max(sum(effMult), fullCategoryBaseSum)`. Damping stops 1-to-2-box calibers from flooding raids, and the 6-tier floor stops AP-only calibers like `6_8x51` from inflating at Level 1.
4. Split each tier evenly across its `B` boxes: `tierWeight = (effMult / denominator) * effectiveCategoryTotal`, emitting `clamp((tierWeight / B) * caliberMultiplier * itemMult, 0, 1e30)`.

### Pipeline B: Ordnance and flares

`Grenades`, `UGL`, and `Flares` (controlled by `enableGrenades`, `enableUglShells`, and `enableFlares`) run in a separate pipeline without `sqrt(N / 6.0)` pool damping (`categoryTotal = categoryWeight * 10,000`). The denominator uses `sum(effMult)` when at least one `Low` or `Medium` item is active in that category, or `sum(baseMult)` if only `High`-tier items remain active so early-wipe `highLooseAtMin` scaling still applies.

## 4. Loose-loot transformer and mixed-spot math

`LooseLootTransformer` snapshots each map's original loose-loot table once (in a `ConditionalWeakTable`) and returns fresh cloned spawnpoint and item records every raid so SPT's raid generator never mutates cached map baselines. `SpawnpointsForced` is left untouched.

- Root-only matching & blacklist: BOOBS checks `AmmoBox` (`543be5cb4bdc2deb348b4568`) and `Ammo` (`5485a8684bdc2da71d8b4567`) ancestry strictly on root items (`ParentId` is empty), so cartridges loaded inside spawned weapons and magazines on gun racks are never touched. Loose single-round spots (`!HasRootAmmoBox && HasRootLooseAmmo`) are included only when `includeLooseAmmoSpawnpoints: true`. Any spot holding an item matching `spawnpointItemBlacklist` (`Keycard` `5c164d2286f774194c5e69fa`, `KeyMechanical` `5c99f98d86f7745c314214b3`, `SimpleContainer` `5795f317245977243854e041`, `LockableContainer` `5671435f4bdc2d96058b4569`) is skipped untouched.
- Pure ammo spots (`wOther == 0`): Let `M = baseSpawnChanceMultiplier * spawnChanceMultiplier * mapMultiplier`. Guaranteed spots (`IsAlwaysSpawn == true`) keep `BaseProbability`; other spots set `newProb = clamp(pBase * M, 0.0, 1.0)` and drop out of the raid's active list when `newProb <= 0.0`.
- Mixed spots (`wOther > 0`): Splits the spot's distribution into replaced root ammo weight `wAmmo` and preserved non-ammo weight `wOther` (keeping every non-ammo root item and its child attachments). To keep 100% of vanilla non-ammo absolute spawn rate `pBase * wOther / (wOther + wAmmo)`:
  - Guaranteed mixed spots (`IsAlwaysSpawn == true`) hold `mEff = 1.0` and keep `BaseProbability`.
  - Non-guaranteed mixed spots cap `mMax = 1.0 + ((1.0 - pBase) * (wOther + wAmmo)) / (pBase * wAmmo)` (or `1.0` when `pBase <= 0` or `pBase >= 1`), clamp `mEff = clamp(M, 0.0, mMax)`, set `mixedProbability = clamp(pBase * (wOther + wAmmo * mEff) / (wOther + wAmmo), 0.0, 1.0)`, and scale appended BOOBS weights by `(wAmmo * mEff) / poolTotalWeight`.
  - At `mEff == 0.0` (such as `mapMultiplier: 0.0`), zero BOOBS items are added while `wOther > 0` keeps `ItemDistribution` valid and points `Template.Root` at a preserved root item.

### Worked mixed-spot example (`pBase = 40%`, `wOther = 60`, `wAmmo = 40`, `mMax = 4.75x`)

| Combined Mult `M` | Effective `mEff` | Outer Spot `Probability` | Absolute Non-Ammo Chance | Absolute BOOBS Ammo Chance |
| :---: | :---: | :---: | :---: | :---: |
| `0.00x` *(map disabled)* | `0.00x` | `24.0%` | `24.0%` | `0.0%` |
| `0.75x` *(`Hardcore`)* | `0.75x` | `36.0%` | `24.0%` | `12.0%` |
| `1.00x` *(`Balanced`)* | `1.00x` | `40.0%` | `24.0%` | `16.0%` |
| `1.40x` *(`Abundant`)* | `1.40x` | `46.4%` | `24.0%` | `22.4%` |
| `5.00x` *(clamped at `mMax`)* | `4.75x` | `100.0%` | `24.0%` | `76.0%` |

## 5. Solo and FIKA co-op party-level tracking (`SessionLevelTracker`)

`SessionLevelTracker` (`StaticRouter`, `TypePriority = 0`) watches `/client/match/local/start`, `/client/match/local/end`, `/fika/raid/create`, `/fika/raid/join`, `/fika/raid/leave`, and `/client/game/start` on a monotonic clock with 6-hour session TTLs:

- Human PMC filter: Ignores unloadable or uninitialized profiles and FIKA Headless clients (`MemberCategory.UnitTest` bit `128` or `headless_` username prefix), clamps valid PMC levels to `>= 1`, and rounds squad averages away from zero.
- Solo vs. FIKA lobbies: `/fika/raid/create` clears any older lobby from that host or `serverId` and starts a FIKA lobby; `/fika/raid/join` adds squadmates. When `/client/match/local/start` fires for an active FIKA member, the squad lobby stays active even if another player launched a solo raid concurrently. Standalone `/client/match/local/start` calls isolate that single solo profile.
- Raid 1, transits, and Headless fallback: On player-hosted FIKA, Raid 1 loot generates inside `/fika/raid/create` (scaling to the host before guests join), while map transits re-generate loot using the full joined human squad. On Headless-hosted Raid 1 (before humans join), BOOBS falls back to human sessions seen on `/client/game/start` in the last 6 hours rather than the Level 1 Headless profile or inactive offline saves.
- Lobby cleanup: `/fika/raid/leave` and `/client/match/local/end` remove the player (and close the whole lobby when the host leaves or ends), restoring any other active FIKA lobby or resetting cleanly.

## 6. Config merge, per-field salvage, schemas, and diagnostics

- JSON Schemas and starter file: `config.jsonc`, `config.user.jsonc` (`configVersion: 1`), and `data/ammo_catalog.jsonc` (`catalogVersion: 1`) validate against Draft 2020-12 JSON Schemas in `schemas/` (`config.user.schema.json` stays self-contained and `DeepEquals`-synced with `config.schema.json`). First boot writes a commented `config.user.jsonc` starter file and logs a notice if a legacy `v3.2.1` `config.json` is still present.
- Server Information Center (SIC) & atomic live reload (`BOOBS/Web/`): `ModMetadata` implements both `IModMetadata` and `IModBlazorMetadata` (`/boobs`, `BaseMudBlazorLayout`, `[Authorize(Policy = "Administrator")]`), and `BoobsConfigEditorProvider` registers BOOBS under `/configs` → **Mods** using isolated per-request snapshots. `BoobsConfigService` diffs edits against `config.jsonc` (including recursive minimal diffs inside `custom`, preserving existing `config.jsonc` comments and restoring the clean starter template via a confirmed **Reset Overrides** dialog—enabled only when active overrides exist—or when all overrides revert to base), swaps `IConfigProvider.Settings` atomically via `Volatile.Read`/`Volatile.Write` for immediate next-raid `LooseLootTransformer` updates, and compares both unsaved drafts and saved live settings against `IConfigProvider.StartupSettings` to surface plain-English restart notices for startup-only changes (enabling BOOBS after a disabled boot, turning on `enableAutoDiscovery` after booting with it off, or force-including unhydrated `includedItems` IDs). The 3-tab UI orders views broad-to-narrow (**General & Rules** → **Calibers & Maps** → **Item Overrides**), splits mod-agnostic shell styling (`Web/Shell/SptModThemeStyles.razor`) from BOOBS-specific styles (`Web/Pages/BoobsPageStyles.razor`), aligns dark surfaces (`#0b0b0e` / `#111115` / `#26262c`, `10px` clipped tabbar, `#facc15` accent, `#09090b` dark ink on filled warning/info/success snackbars) with SPT `5.0` `sic.css`, keeps the action bar `position: sticky` inside the shell (`bottom: 64px` at `<= 640px` to clear `.sic-rail`), and provides programmatic labels, `<search>` landmarks, `h1` → `h2` headings, and `:focus-visible` outlines across all controls.
- Per-field salvage: Broken JSON or a wrong `configVersion` leaves files untouched on disk and falls back cleanly (`config.user.jsonc` -> `config.jsonc`; `config.jsonc` -> embedded `Balanced` defaults). Single-field type mistakes warn with the source filename and keep all valid sibling settings.
- Merge and `null`-clearing rules:
  - Case-insensitive maps (`mapMultipliers`, `caliberMultipliers`, `itemMultipliers`, `custom.caliberWeights`) merge key by key; setting a key to `null` in `config.user.jsonc` removes the base entry. `mapMultipliers` deduplicates 1:1 aliases across all 18 playable EFT raid maps (like `"labs"` <-> `"laboratory"` and PascalCase `LocationTable` keys) while keeping `"factory"` as a fallback behind `"factory_day"`, `"factory_night"`, and `"factory_event"`, and `"laboratory"` / `"labs"` as a fallback behind `"laboratory_dark"` and `"laboratory_event"`.
  - `excludedItems` and `includedItems` replace wholesale (`excludedItems` wins on overlap; `itemMultipliers` clamps to `0.0..1000.0` and treats `0.0` as excluded).
  - `spawnpointItemBlacklist` in `config.user.jsonc` appends onto the 4 built-in keycard, key, and container protections (`null` clears the list).
  - Setting Section 3 (`enableLevelScaling`, `includeLooseAmmoSpawnpoints`) or `custom.*` fields to `null` inherits the active preset's default.
- Startup warnings and `debugLogs`: `PostLoad` warns with `"did you mean"` hints on typos in presets, keys, maps, or calibers (including `"shell"` -> `'UGL'` vs `'12x70'/'20x70'/'23x75'`), multipliers on disabled ordnance categories, unknown 24-hex item IDs, and `itemMultipliers` entries overridden by `excludedItems`. Setting `"debugLogs": true` logs early-load counts and a one-line per-raid summary per map.
