# Changelog

Built on Jehree's original BOOBS (`v3.2.1` for SPT 4.0).

## [4.0.0]

SPT `4.1.x` (`.NET 10`), server-only (FIKA host only). Extract `BOOBS-4.0.0.zip` into your SPT root folder so the mod sits at `SPT_Runtime/user/mods/BOOBS/`.

### Breaking changes
- Require SPT `4.1.x` (`~4.1.0`) on `.NET 10` (`IModMetadata`); SPT 4.0 installs stay on Jehree's `v3.2.1`.
- Move install path from `SPT/user/mods/BOOBS/` to `SPT_Runtime/user/mods/BOOBS/`.
- Replace `config.json` and the 6 `db/*.json` files with `config.jsonc`, `data/ammo_catalog.jsonc`, and optional `config.user.jsonc` overrides (backed by JSON Schemas in `schemas/`). Set `"preset": "Classic"` in `config.user.jsonc` for Jehree's v3.2.1 flat weights.
- Normalize `ModGuid` from `com.jehree.BOOBS` to lowercase `com.jehree.boobs` to match Forge `Mod::GUID_REGEX`.

### Added
- Ship five presets: `Balanced` (default), `Classic` (exact v3.2.1 static parity), `Hardcore`, `Abundant`, and `Custom`.
- Add solo and FIKA co-op PMC level progression (averaging active human PMC levels while ignoring Headless hosts) with a convex AP ramp for `PenHigh`, `PenVeryHigh`, and rare explosives across a wipe.
- Auto-discover playable vanilla and modded ammo, grenades, UGL shells, and handheld flares with deterministic 24-hex SHA-256 box IDs and post-load stat tiering, filtering out shrapnel, emplacements, airsoft BBs, and unfireable items.
- Auto-generate a commented starter `config.user.jsonc` on first server start (never bundled in release zips so updates never wipe user tweaks), alongside per-map/per-caliber/per-item multipliers and optional loose single-round spawnpoint replacement (`includeLooseAmmoSpawnpoints: true`, off by default).
- Add `release.ps1` for local schema, version, Forge metadata, and POSIX `.zip` verification.

### Changed
- Inherit matching vanilla EFT `AMMO_BOX` 3D models and icons for 168 of the 173 classic boxes without mutating vanilla templates.
- Preserve all 173 classic v3.2.1 box MongoIDs and keep custom boxes registered even when `"enabled": false` so existing stashes stay safe.
- Keep custom boxes off the Flea Market while letting traders buy them and keeping unpacked rounds tradeable.
- Preserve 100% of non-ammo loot share (including multi-hop weapon/magazine trees) on mixed spawnpoints via lossless multiplier capping, preventing Labyrinth and Ground Zero box inflation while keeping `1.0x` total box counts aligned with vanilla.
- Balance v4.0.0 preset caliber weights (`BalancedCaliberWeights`), full-tier denominator flooring, and sublinear small-pool damping so bread-and-butter Tarkov calibers lead raids and small exotic/modded pools stay properly uncommon (leaving `Classic` faithful to Jehree's v3.2.1 weights).
- Clone loose-loot spawnpoint records per raid instead of mutating shared probabilities in place, preventing multi-raid spawn drift.

### Fixed
- Filter loose-loot matching to root items so weapons and magazines on gun racks are never overwritten.
- Retier `5_45x39_BP` (45 pen) from `PenMedium` to `PenHigh`, classify zero-fuze impact grenades as `High`, deduplicate `5_56x45_M856`, add `V40` and `ROP-30_WHITE`, and remap the three unfireable `patron_rsp_*` flare IDs to playable `weapon_rsp30_*` IDs.
