# BOOBS (Balanced Overhaul Of Bullet Spawns)

> [!NOTE]
> Built on **Jehree's** original [BOOBS](https://github.com/Jehree/BOOBS) (`v3.2.1`, [Forge #981](https://sp-mod.com/mod/981/balanced-overhaul-of-bullet-spawns-boobs)). All credit for the original mod, curated boxes catalog, and `Classic` preset weights goes to Jehree; this SPT 4.1 (`.NET 10`) fork is maintained by **TerribleTurtle**.

BOOBS overhauls world loose-loot ammo spawns in SPT 4.1.x. Instead of finding the same handful of vanilla boxes every raid, ammo box spots pull from balanced-capacity custom boxes covering every playable caliber, plus ordnance & flares (grenades, UGL shells, and signal flares). BOOBS modifies world loose loot only—static containers, bot loadouts, trader assortments, quests, and hideout crafts stay untouched.

## What it does

- Save-file safe from v3.2.1 onward: all 173 curated boxes keep Jehree's v3.2.1 24-hex item IDs (MongoIDs), and custom box templates for all playable ammo stay registered even when `"enabled": false` or `"enableAutoDiscovery": false`. Any BOOBS boxes sitting in your stash won't break a profile if you disable the mod or turn off auto-discovery later.
- Vanilla 3D models, matched grids, and localized names: 168 of the 173 curated boxes inherit their matching vanilla EFT ammo box models and inventory grid dimensions (zero stretched icons) without altering vanilla templates, with EFT-style round-count titles in English (`{bullet} ammo pack ({count} pcs)`), clean `{bullet} ({count})` names across non-English client languages, and disambiguated caliber short labels (such as `.50 AE` vs `.50 BMG`).
- Automatic support for new and modded ammo: playable calibers, slug-only shotguns, and ordnance & flares (grenades, nested UGL shells, and signal flares) added by SPT updates or weapon mods are picked up automatically with deterministic 24-hex item IDs and stat-based rarity tiers. Shrapnel, stationary emplacements, airsoft BBs, and unfireable rounds are filtered out.
- Solo and FIKA level progression: on level-scaled presets, higher-penetration ammo and high-tier ordnance & flares ramp up as your PMC (or active FIKA squad) levels up. For Jehree's flat v3.2.1 feel, switch `"preset"` to `"Classic"` (or pair `"Classic"` with `"enableLevelScaling": true` to keep `Classic` caliber and tier weights with `1 / 24 / 42` progression).
- Marked rooms, gun racks, and mixed spots stay safe: key, keycard, and container spots stay protected by `spawnpointItemBlacklist`, gun racks stay untouched, and mixed spawnpoints keep 100% of their non-ammo barter and med loot share intact.
- Clean trader and Flea behavior: unpacked rounds remain tradeable on the Flea Market as usual, while the 173+ custom cardboard boxes sell to traders without cluttering Flea listings.

## Install

1. Stop your SPT server.
2. Extract `BOOBS-4.0.0.zip` into your SPT root folder (the folder containing `EscapeFromTarkov.exe` and `SPT_Runtime/`) so the mod lands at `SPT_Runtime/user/mods/BOOBS/`.
3. Confirm all 7 packaged files (`BOOBS.dll`, `LICENSE.txt`, `config.jsonc`, `data/ammo_catalog.jsonc`, `schemas/config.schema.json`, `schemas/config.user.schema.json`, and `schemas/ammo_catalog.schema.json`) are inside that folder.
4. Start the server and look for `[BOOBS] Ready v4.0.0 (...)` in the server console (reporting active box and ordnance & flare counts plus any non-default overrides).

> [!NOTE]
> FIKA Co-op: Install on the SPT server host only. Clients and Headless machines don't need BOOBS.

## Pick a preset

`Balanced` is active out of the box and works well for a normal wipe. Change `"preset"` in `config.jsonc` (or `config.user.jsonc`) and restart the server to switch:

| Preset | Base Spawn Mult | Level Scaling | Curve (min / full / max) | Feel |
| :--- | :---: | :---: | :---: | :--- |
| `Classic` | 1.0x | Off *(opt-in)* | Static *(1 / 24 / 42 if on)* | Jehree's v3.2.1 static caliber and tier weights (keeps v4.0.0 catalog fixes; scales when `enableLevelScaling` is `true`) |
| `Hardcore` | 0.75x | On | 1 / 30 / 48 | Scarcer boxes, stricter early-wipe AP suppression, slower late-wipe ramp |
| **`Balanced`** *(default)* | 1.0x | On | 1 / 24 / 42 | Early-wipe flesh and mid-tier ammo that opens up into late-wipe AP |
| `Abundant` | 1.4x | On | 1 / 18 / 36 | More frequent box spawns and richer AP and ordnance & flare odds |
| `Custom` | Custom | Custom | Configurable | Full control over `custom.*` curve, caliber weights, and tier multipliers |

## Tweaking config (`config.user.jsonc`)

Extracting a future update overwrites `config.jsonc`. On first server start, BOOBS automatically creates a commented `config.user.jsonc` next to `config.jsonc` (it is never overwritten by updates). Uncomment any setting you want to override and restart the server:

```jsonc
{
  "$schema": "./schemas/config.user.schema.json",
  "preset": "Balanced",
  "spawnChanceMultiplier": 1.15,

  // Optional: also replace loose single-round spawnpoints (default: false)
  "includeLooseAmmoSpawnpoints": false,

  // Optional per-map multipliers ("factory" covers day + night; set a key to null to clear a base entry)
  "mapMultipliers": {
    "factory": 1.1,
    "reserve": 1.25,
    "streets": 0.9
  },

  // Optional caliber or category multipliers ("UGL" = 40mm UGL shells; "12x70"/"20x70"/"23x75" = shotgun shells)
  "caliberMultipliers": {
    "5_45x39": 1.2,
    "Grenades": 0.75
  },

  // Optional per-item multipliers, exclusions, or explicit opt-ins (24-hex item ID for a bullet, ordnance/flare, or BOOBS box)
  "itemMultipliers": {},
  "excludedItems": [],
  "includedItems": []
}
```

- **Quick toggles:** `enabled`, `enableGrenades`, `enableUglShells`, `enableFlares`, `enableAutoDiscovery`, and `debugLogs` live near the top of `config.jsonc` and work on every preset.
- **Map and caliber multipliers:** In `mapMultipliers`, `"factory"` covers both day and night Factory unless overridden by `"factory_day"` or `"factory_night"`, alongside all 13 canonical map slugs (`customs`, `factory_day`, `factory_night`, `ground_zero`, `ground_zero_high`, `interchange`, `laboratory` or `labs`, `labyrinth`, `lighthouse`, `reserve`, `shoreline`, `streets`, `woods`), and canonical aliases deduplicate cleanly both inside `config.jsonc` and when `config.user.jsonc` merges onto `config.jsonc`. In `caliberMultipliers` (and `custom.caliberWeights` when `"preset": "Custom"`), use `"UGL"` for 40mm UGL shells and `"12x70"`, `"20x70"`, or `"23x75"` for shotgun shells (`"shell"` is the `tierMultipliers` group for shotgun shells, while `"looseItem"` covers ordnance & flares; BOOBS suggests the right keys if mixed up).
- **Per-item overrides and spot blacklist:** Pass any 24-hex item ID—bullet, ordnance & flare, or custom box—in `itemMultipliers`, `excludedItems`, or `includedItems` to tune weights or opt specific items into the world loose loot pool even when `enableAutoDiscovery` is `false` (`excludedItems` always wins if both are set). Extending `spawnpointItemBlacklist` in `config.user.jsonc` appends onto the four built-in keycard, key, and container protections (`"spawnpointItemBlacklist": null` clears it completely).
- **Validation and salvage:** If an individual setting in `config.jsonc` or `config.user.jsonc` has the wrong type or an unrecognized key typo, BOOBS logs a field-specific warning with `"did you mean"` suggestions (referencing the matching schema and loaded maps) and source-file attribution, keeps your other valid settings active, and falls back only for that field. If a config file has broken JSON syntax or an unsupported `configVersion`, BOOBS logs the 1-based line and column number, leaves both files untouched, and falls back cleanly (and logs a startup notice if an old v3.2.1 `config.json` is left behind).

All three JSONC files—`config.jsonc`, `config.user.jsonc`, and `data/ammo_catalog.jsonc`—are backed by Draft 2020-12 JSON Schemas under `schemas/` (`config.schema.json`, self-contained `config.user.schema.json`, and `ammo_catalog.schema.json`) with hover tooltips, typed map and caliber autocomplete, and partial-override validation in editors like VS Code.

## Mod compatibility

- **Loot multiplier, loose-container, and Flea mods:** Works alongside `SVM`, `Lots of Loot Redux`, `Custom Loot Pool`, `Ultimate Loot Editor`, and `Live Flea Prices`. BOOBS itself only modifies world loose-loot spawnpoints (leaving static container tables untouched), though third-party container generators that draw from `TemplateTable.Items`—such as `Lots of Loot Redux` populating loose or nested backpacks and ammo cases—will naturally roll BOOBS boxes complete with populated `cartridges` stacks while `CanSellOnRagfair = false` keeps custom boxes off Flea listings.
- **Custom weapons, traders, and map mods:** Picks up playable ammo and ordnance & flares added by custom content and trader mods (such as `WTT-CommonLib` packs and `Lotus`—whether via new ammo templates, baseclass `Node` slot filters, or in-place weapon and magazine chamber/cartridge filter updates before profile load) with deterministic save-safe 24-hex item IDs, and coexists cleanly with `SPT-MapVariants`.
- **AI, bot progression, and ballistics/realism mods:** Coexists cleanly with `SAIN`, `QuestingBots`, `LootingBots`, `MoreBotsAPI`, `ProgressiveBotSystem`, and `HardcoreLoot`. At `PostLoad`, BOOBS re-checks penetration, damage, and fuze stats on auto-discovered items—and on non-`Classic` presets, also retiers curated boxes if another mod materially changed their ballistics—so rebalanced ammo lands in the right tiers while keeping curated box capacities and `Classic` weights intact.
- **FIKA Co-op (`FIKA 2.4.x`):** Tracks active human PMC squadmates across co-op and solo raid switches using monotonic session timers (ignoring Headless host profiles, evicting stale squadmates from crashed lobbies when a host re-creates a raid or joins another lobby, and preserving active FIKA lobbies when another player starts a concurrent solo raid) and uses their average level for raid loot scaling. On P2P-hosted FIKA sessions, Raid 1 scales to the host's PMC level (since FIKA generates initial map loot during `/fika/raid/create` before guests join), while multi-raid map transits within that co-op session average the full joined human squad (and Headless-hosted Raid 1 falls back to logged-in human sessions rather than Headless level 1).
- **Disabling mid-wipe:** Set `"enabled": false` to stop all loot changes—or `"enableAutoDiscovery": false` to stop spawning uncurated modded ammo—while keeping existing BOOBS boxes in your stash working.

## Building from source

Requires the `.NET 10` SDK, PowerShell 7+ (for schema tests and packaging), and optionally Git (v3.2.1 history parity tests skip cleanly on shallow clones or source archives):

```powershell
# Build Release DLL + staged mod layout under dist/ (Debug builds stay isolated under BOOBS/bin/Debug/)
dotnet build .\BOOBS\BOOBS.csproj -c Release

# Run unit tests (set SPT_DATA_PATH to your SPT_Runtime\SPT_Data folder to include live SPT data and balance tests)
dotnet test .\BOOBS.Tests\BOOBS.Tests.csproj -c Release

# Validate schemas (including base/user parity), run tests, and package an ordinally sorted deterministic BOOBS-4.0.0.zip archive
.\release.ps1
```

## Credits and license

- Jehree: original creator of BOOBS (SPT 3.11 and 4.0), author of the curated boxes catalog, preserved 24-hex item IDs, and `Classic` preset weights.
- TerribleTurtle: SPT 4.1 (`.NET 10`) port, auto-discovery, and level-scaling presets.

Licensed under MIT. See [LICENSE.txt](LICENSE.txt).
