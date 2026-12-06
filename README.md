# BOOBS (Balanced Overhaul Of Bullet Spawns)

> [!NOTE]
> Built on **Jehree's** original [BOOBS](https://github.com/Jehree/BOOBS) (`v3.2.1`, [Forge #981](https://sp-mod.com/mod/981/balanced-overhaul-of-bullet-spawns-boobs)). All credit for the original mod, ammo box catalog, and classic balance goes to Jehree; this SPT 4.1 (`.NET 10`) fork is maintained by **TerribleTurtle**.

BOOBS overhauls loose world ammo box spawns in SPT 4.1.x. Instead of finding the same handful of vanilla boxes every raid, ammo box spots pull from balanced-capacity custom boxes covering every playable caliber, plus grenades, UGL shells, and handheld flares.

## What it does

- Save-file safe from v3.2.1 onward: all 173 classic BOOBS box IDs from Jehree's v3.2.1 stay intact, and custom box templates for all playable ammo stay registered even when `"enabled": false` or `"enableAutoDiscovery": false`. Any BOOBS boxes sitting in your stash won't break a profile if you disable the mod or turn off auto-discovery later.
- Vanilla 3D models and icons: 168 of the 173 classic boxes inherit their matching vanilla EFT ammo box models and icons without altering vanilla templates.
- Automatic support for new and modded ammo: playable calibers, grenades, UGL shells, and flares added by SPT updates or weapon mods are picked up automatically with stable IDs and stat-based rarity tiers. Shrapnel, stationary emplacements, airsoft BBs, and unfireable rounds are filtered out.
- Solo and FIKA level progression: on level-scaled presets, higher-penetration ammo and rare explosives ramp up as your PMC (or active FIKA squad) levels up. For Jehree's flat v3.2.1 feel, switch `"preset"` to `"Classic"`.
- Marked rooms, gun racks, and mixed spots stay safe: key, keycard, and container spots stay protected by `spawnpointItemBlacklist`, gun racks stay untouched, and mixed spawnpoints keep 100% of their non-ammo barter and med loot share intact.
- Clean trader and Flea behavior: unpacked rounds remain tradeable on the Flea Market as usual, while the 173+ custom cardboard boxes sell to traders without cluttering Flea listings.

## Install

1. Stop your SPT server.
2. Extract `BOOBS-4.0.0.zip` into your SPT root folder (the folder containing `EscapeFromTarkov.exe` and `SPT_Runtime/`) so the mod lands at `SPT_Runtime/user/mods/BOOBS/`.
3. Confirm `BOOBS.dll`, `LICENSE.txt`, `config.jsonc`, `data/ammo_catalog.jsonc`, and `schemas/` are inside that folder.
4. Start the server and look for `[BOOBS] Ready v4.0.0 (...)` in the server console.

> [!NOTE]
> FIKA Co-op: Install on the SPT server host only. Clients and Headless machines don't need BOOBS.

## Pick a preset

`Balanced` is active out of the box and works well for a normal wipe. Change `"preset"` in `config.jsonc` (or `config.user.jsonc`) and restart the server to switch:

| Preset | Base Spawn Mult | Level Scaling | Curve (min / full / max) | Feel |
| :--- | :---: | :---: | :---: | :--- |
| `Classic` | 1.0x | Off | Static | Jehree's exact v3.2.1 flat tier weights with no level scaling |
| `Hardcore` | 0.75x | On | 1 / 30 / 48 | Scarcer boxes, stricter early-wipe AP suppression, slower late-wipe ramp |
| **`Balanced`** *(default)* | 1.0x | On | 1 / 24 / 42 | Early-wipe flesh and mid-tier ammo that opens up into late-wipe AP |
| `Abundant` | 1.4x | On | 1 / 18 / 36 | More frequent box spawns and richer AP and explosive odds |
| `Custom` | Custom | Custom | Configurable | Full control over `custom.*` curve, caliber weights, and tier multipliers |

## Tweaking config (`config.user.jsonc`)

Extracting a future update overwrites `config.jsonc`. On first server start, BOOBS automatically creates a commented `config.user.jsonc` next to `config.jsonc` (it is never overwritten by updates). Uncomment any setting you want to override and restart the server:

```jsonc
{
  "preset": "Balanced",
  "spawnChanceMultiplier": 1.15,

  // Optional: also replace loose single-round spawnpoints (default: false)
  "includeLooseAmmoSpawnpoints": false,

  // Optional per-map multipliers (supports friendly slugs: customs, streets, reserve, ground_zero, labs, etc.)
  "mapMultipliers": {
    "reserve": 1.25,
    "streets": 0.9
  },

  // Optional caliber or category multipliers (set a key to null in config.user.jsonc to clear a base entry)
  "caliberMultipliers": {
    "5_45x39": 1.2,
    "Grenades": 0.75
  },

  // Optional per-item multipliers or exclusions (accepts either bullet template ID or BOOBS box MongoID)
  "itemMultipliers": {},
  "excludedItems": []
}
```

Quick toggles like `enabled`, `enableGrenades`, `enableUglShells`, `enableFlares`, `enableAutoDiscovery`, and `debugLogs` live near the top of `config.jsonc` and work on every preset. If `config.user.jsonc` has a syntax error, BOOBS logs a warning, leaves both files untouched, and falls back to `config.jsonc`.

Both `config.jsonc` and `data/ammo_catalog.jsonc` ship with JSON Schemas under `schemas/` for autocomplete and validation in editors like VS Code.

## Mod compatibility

- Custom weapon and ammo mods: BOOBS picks up custom ammo added by other mods before profiles load and generates save-safe boxes for it automatically.
- Ballistics and realism mods: after other mods finish loading, BOOBS re-checks penetration and damage stats on auto-discovered rounds so rebalanced ammo lands in the right tiers.
- FIKA Co-op: tracks active human PMC squadmates (ignoring Headless hosts) and uses their average level for raid loot scaling.
- Disabling mid-wipe: set `"enabled": false` to stop all loot changes—or `"enableAutoDiscovery": false` to stop spawning uncurated modded ammo—while keeping existing BOOBS boxes in your stash working.

## Credits and license

- Jehree: original creator of BOOBS (SPT 3.11 and 4.0), author of the ammo box catalog, box IDs, and `Classic` balance weights.
- TerribleTurtle: SPT 4.1 (`.NET 10`) port, auto-discovery, and level-scaling presets.

Licensed under MIT. See [LICENSE.txt](LICENSE.txt).
