# BOOBS (Balanced Overhaul Of Bullet Spawns) — SPT 5.0 & 4.1

> [!NOTE]
> Built on **Jehree's** original [BOOBS](https://github.com/Jehree/SPT-BOOBS) (`v3.2.1`, [Forge #981](https://sp-mod.com/mod/981/balanced-overhaul-of-bullet-spawns-boobs)). All credit for the original mod, curated ammo box catalog, and `Classic` preset weights goes to Jehree; this Single Player Tarkov (SPT 5.0 & 4.1, `.NET 10`) port is maintained by **TerribleTurtle**.

BOOBS is a Single Player Tarkov (SPTarkov) server mod that overhauls world loose-loot ammo spawns for SPT 5.0.x (with a final SPT 4.1.x build also available below). Instead of seeing the same handful of vanilla packs every raid, ammo box spots draw from balanced custom boxes across every playable caliber, plus grenades, 40mm UGL shells, and signal flares. Static containers, bot loadouts, traders, quests, and hideout crafts stay untouched.

## Downloads by SPT version

| Your SPT Version | Release to Download | Notes |
| :--- | :--- | :--- |
| **SPT `5.0.x`** | [**Latest (`5.x`)**](https://github.com/TerribleTurtle/SPT-BOOBS/releases/latest) | `.NET 10`, includes Server Information Center web UI (`/boobs`) & live reload |
| **SPT `4.1.x`** | [**`v4.0.0`**](https://github.com/TerribleTurtle/SPT-BOOBS/releases/tag/v4.0.0) | `.NET 10`, final SPT `4.1.x` build (`5.x` will not load on `4.1.x`) |
| **SPT `4.0`** | [Jehree's `v3.2.1`](https://sp-mod.com/mod/981/balanced-overhaul-of-bullet-spawns-boobs) | Original SPT `4.0` release on Forge |

## What it does

- **Save-file safe from v3.2.1:** Keeps all 173 of Jehree's original box IDs (186 curated boxes total across 28 calibers) and registers custom box templates even when `enabled` or `enableAutoDiscovery` is `false`. Disabling the mod mid-wipe won't break BOOBS boxes sitting in your stash.
- **Vanilla box models and clear labels:** Boxes inherit matching vanilla ammo pack models and grid sizes (no stretched icons), with EFT-style round counts in English (`{bullet} ammo pack ({count} pcs)`), clean `{bullet} ({count})` names in other languages, and distinct short tags like `.50 AE` vs `.50 BMG`.
- **Automatic support for new and modded ammo:** Playable calibers, shotgun shells, grenades, 40mm UGL shells, and signal flares from SPT updates or weapon mods are picked up automatically with stable IDs and stat-based rarity tiers. Shrapnel, mounted weapons, airsoft BBs, and unfireable items are skipped.
- **Solo and FIKA level progression:** On level-scaled presets, AP ammo and high-tier ordnance open up as your PMC (or active FIKA squad) levels up. Set `"preset"` to `"Classic"` anytime for Jehree's flat v3.2.1 feel.
- **Keeps key spots, gun racks, and mixed loot safe:** Keycards, keys, containers, and gun racks stay untouched. Mixed spots keep their full share of non-ammo barter and med loot, and custom cardboard boxes sell to traders without cluttering the Flea Market (unpacked rounds still trade normally).
- **Server Information Center (SIC) web UI & live reload:** Open **BOOBS** (`/boobs`) from SPT's web dashboard (or edit raw JSON under `/configs` → **Mods**) to switch presets, toggle ordnance categories or level scaling, tune caliber and map multipliers, search ammo boxes and ordnance by name or ID, and apply changes live on your next raid. Saves minimal overrides to `config.user.jsonc` without touching `config.jsonc` comments, warns before and after saving startup-only changes, flags `/configs` drift, and resets `config.user.jsonc` via a confirmed **Reset Overrides** action.

## Pick a preset

`Balanced` is active out of the box and fits a standard wipe. Switch presets live in SPT's Server Information Center (`/boobs`), or change `"preset"` in `config.user.jsonc` (or `config.jsonc`) and restart the server:

| Preset | Base Spawn Mult | Level Scaling | Curve (min / full / max) | Feel |
| :--- | :---: | :---: | :---: | :--- |
| `Classic` | 1.0x | Off *(opt-in)* | Static *(1 / 24 / 42 if on)* | Jehree's v3.2.1 flat weights (set `enableLevelScaling: true` to add progression) |
| `Hardcore` | 0.75x | On | 1 / 30 / 48 | Scarcer boxes, tighter early AP limits, slower late-wipe ramp |
| **`Balanced`** *(default)* | 1.0x | On | 1 / 24 / 42 | Early flesh and mid-tier ammo that opens into late-wipe AP |
| `Abundant` | 1.4x | On | 1 / 18 / 36 | More frequent boxes with higher AP and ordnance odds |
| `Custom` | Custom | Custom | Configurable | Full control via the `custom` block in `config.jsonc` |

## Install

1. Stop your SPT server.
2. Extract `BOOBS-5.1.0.zip` into your SPT root folder (the folder with `EscapeFromTarkov.exe` and `SPT_Runtime/`) so the mod lands at `SPT_Runtime/user/mods/BOOBS/`.
3. Check that all 7 files (`BOOBS.dll`, `LICENSE.txt`, `config.jsonc`, `data/ammo_catalog.jsonc`, `schemas/config.schema.json`, `schemas/config.user.schema.json`, and `schemas/ammo_catalog.schema.json`) are in that folder.
4. Start the server and look for `[BOOBS] Ready v5.1.0 (...)` in the console (it prints active box/ordnance counts and any non-default overrides).

> [!NOTE]
> FIKA Co-op: Install on the SPT server host only. Clients and Headless machines don't need BOOBS.

## Tweaking config (Web UI or `config.user.jsonc`)

Use SPT's Server Information Center (**BOOBS** at `/boobs`, or `/configs` → **Mods** for raw JSON and Section 5 `custom` tables) to edit settings live without restarting for most changes. Updates overwrite `config.jsonc`; personal overrides live in `config.user.jsonc`, which updates never touch. For manual edits, remove the leading `//` on any line in `config.user.jsonc` and restart the server:

```jsonc
{
  "$schema": "./schemas/config.user.schema.json",
  "preset": "Balanced",
  "spawnChanceMultiplier": 1.15,

  // Optional: also replace loose single-round spawnpoints (default: false)
  "includeLooseAmmoSpawnpoints": false,

  // Optional per-map multipliers ("factory" covers day + night + event; "labs" covers dark + event; set a key to null to clear a base entry)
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

- **Quick toggles:** `enabled`, `enableGrenades`, `enableUglShells`, `enableFlares`, `enableAutoDiscovery`, and `debugLogs` live at the top of `config.jsonc` and apply on every preset.
- **Maps and calibers:** In `mapMultipliers`, `"factory"` covers day, night, and event Factory unless you set `"factory_day"`, `"factory_night"`, or `"factory_event"`, and `"laboratory"` (or `"labs"`) covers `"laboratory_dark"` and `"laboratory_event"` unless overridden. All 18 raid map slugs (tutorial `sandbox_start` is skipped automatically) and 31 caliber/category keys (use `"UGL"` for 40mm shells and `"12x70"` / `"20x70"` / `"23x75"` for shotguns) are listed inside `config.jsonc`.
- **Per-item overrides and blacklist:** Pass 24-hex item IDs from `data/ammo_catalog.jsonc` or the [SPT Item Finder](https://db.sp-tarkov.com/) in `itemMultipliers`, `excludedItems`, or `includedItems` (`excludedItems` always wins if both are set). Entries in `spawnpointItemBlacklist` inside `config.user.jsonc` append onto the 4 built-in keycard, key, and container protections (`null` clears the list).
- **Safe edits and autocomplete:** A typo or wrong value type falls back only for that field and prints a `"did you mean"` hint in the console instead of throwing out the rest of your settings. Broken JSON leaves both files untouched on disk and falls back to defaults. Editors like VS Code read the schemas in `schemas/` for autocomplete and hover tooltips.

## Mod compatibility

- **Loot and Flea mods:** Tested alongside `SVM`, `Lots of Loot Redux`, `Custom Loot Pool`, `Ultimate Loot Editor`, and `Live Flea Prices`.
- **Custom weapons, ammo, ordnance, and maps:** Picks up playable ammo and ordnance from packs like `WTT-CommonLib`, `Lots of Ammo`, `Make Shotguns Great Again`, `WTT-Legends`, `9x39 Pack`, `CSGas`, `AmmoStats`, and `Lotus` (including rounds whose weapon filters are wired at `PostLoad`), and runs cleanly with `SPT-MapVariants`.
- **AI and ballistics mods:** Tested with `SAIN`, `QuestingBots`, `LootingBots`, `MoreBotsAPI`, `ProgressiveBotSystem`, `HardcoreLoot`, and `P.L.A.T.E.`. If a realism or ballistics mod changes bullet stats, BOOBS re-tiers affected rounds automatically (except on `Classic`, which keeps Jehree's static tiers).
- **FIKA Co-op:** Scales loot to your active human PMC squad average and ignores Headless host profiles.
- **Disabling mid-wipe:** Set `"enabled": false` to stop all loot changes (or `"enableAutoDiscovery": false` to stop spawning uncurated modded ammo) while keeping existing stash boxes working.

<details>
<summary>Technical compatibility notes (FIKA squad timing, loose containers, and ballistics)</summary>

- **FIKA Raid 1 vs. map transits:** On P2P-hosted FIKA sessions, Raid 1 scales to the host's PMC level because FIKA generates initial map loot when the lobby is created before guests join. Subsequent map transits average the full joined human squad. Headless-hosted Raid 1 falls back to logged-in human sessions rather than the level-1 Headless profile.
- **Loose containers:** BOOBS only edits world loose-loot spawnpoints. Mods that populate loose backpacks or ammo cases from the global item database (such as `Lots of Loot Redux`) can still roll filled BOOBS boxes naturally while custom boxes remain excluded from the Flea Market.
- **Late modded ammo and ballistics:** BOOBS runs a second discovery pass right before profile load (pre-registering dormant save-safe box templates for priced modded ammo), then promotes weapon-wired rounds and refreshes stat tiers at `PostLoad + 100,000` (`1,100,000`) after frameworks like `WTT-CommonLib` and ballistics overhauls like `P.L.A.T.E.` finish editing filters and bullet stats. Rounds with no compatible gun installed stay dormant and never spawn.

</details>

## How this is built

AI writes the code; I handle the design, testing, and maintenance.

## Credits, license, and deeper docs

- Jehree: original creator of BOOBS (SPT 3.11 and 4.0), curated boxes catalog, preserved item IDs, and `Classic` preset weights.
- TerribleTurtle: SPT 4.1 & 5.0 (`.NET 10`) port, Server Information Center web UI, modded ammo auto-discovery, and level-scaling presets.

Licensed under MIT. See [LICENSE.txt](LICENSE.txt).

- [How It Works & Math Reference](docs/how-it-works.md): preset matrix, box and ordnance weight math, mixed-spot probability table, modded ammo discovery rules, and FIKA level tracking.
- [Building, Testing & Releasing](CONTRIBUTING.md): `.NET 10` build and test commands, live `SPT_Data` parity checks, and release automation.
- [Report a Bug](https://github.com/TerribleTurtle/SPT-BOOBS/issues/new?template=bug_report.yml): open an issue with your SPT version, active preset, and `[BOOBS]` server console log.
