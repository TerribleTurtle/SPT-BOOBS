using System.Collections.Frozen;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;

namespace BOOBS.Core;

/// <summary>
/// Centralized branding metadata, SPT 5.0 lifecycle priorities, baseclass IDs,
/// deterministic ID namespace, safety clamps, and built-in balance presets.
/// </summary>
public static class BoobsConstants
{
    // =========================================================================
    // 1. BRANDING & VERSIONING (single-file co-authorship / publishing surface)
    // =========================================================================

    public const string ModGuid = "com.jehree.boobs";
    public const string ModName = "BOOBS";
    public const string ModAuthor = "Jehree";
    public const string ModVersion = "5.1.0";
    public const string SptVersionRange = "~5.0.0";
    public const string ModLicense = "MIT";
    public const string ModUrl = "https://sp-mod.com/mod/981/balanced-overhaul-of-bullet-spawns-boobs";

    public const string SicHomePageRoute = "/boobs";
    public const string SicHomePageDescription =
        "Configure ammo box & ordnance presets, level scaling, caliber & map multipliers, and per-item overrides.";
    public const string SicConfigEditorId = "boobs";
    public const string SicConfigEditorDisplayName = ModName;

    public static readonly string[] ModContributors = ["TerribleTurtle"];

    public const int CurrentConfigVersion = 1;
    public const int CurrentCatalogVersion = 1;
    public const string EmbeddedDefaultConfigResourceName = "BOOBS.default_config.jsonc";
    public const string EmbeddedDefaultCatalogResourceName = "BOOBS.default_ammo_catalog.jsonc";

    /// <summary>
    /// Fixed SHA-256 hash prefix for auto-discovered custom ammo box MongoIDs so saves stay deterministic across restarts.
    /// </summary>
    public const string DeterministicIdNamespace = "com.jehree.boobs:ammobox:v1:";

    // =========================================================================
    // 2. SPT 5.0 LIFECYCLE PRIORITIES
    // =========================================================================

    /// <summary>Runs at 499,950 (before HandbookCallbacks = 500,000) to register custom boxes.</summary>
    public const int EarlyLoadPriority = OnLoadOrder.HandbookCallbacks - 50;

    /// <summary>Runs at 599,990 (immediately before SaveCallbacks = 600,000 ProfilesLoaded lock) for late modded ammo catch-up.</summary>
    public const int PreSaveCatchupPriority = OnLoadOrder.SaveCallbacks - 10;

    /// <summary>Runs at 1,100,000 (PostLoad + 100,000) after PostLoad mods (such as WTT-ServerCommonLib at 1,000,000 and ballistics/realism overhauls like P.L.A.T.E. at 1,009,000) to promote deferred modded ammo, refresh stats, and attach LooseLoot transformers.</summary>
    public const int LateLoadPriority = OnLoadOrder.PostLoad + 100_000;

    /// <summary>StaticRouter priority for solo/FIKA PMC level tracking.</summary>
    public const int SessionRouterPriority = 0;

    // =========================================================================
    // 3. EFT BASECLASS & DEFAULT BLACKLIST MONGO IDS
    // =========================================================================

    public static readonly MongoId AmmoBaseclassId = new("5485a8684bdc2da71d8b4567");
    public static readonly MongoId AmmoBoxBaseclassId = new("543be5cb4bdc2deb348b4568");
    public static readonly MongoId ThrowWeapBaseclassId = new("543be6564bdc2df4348b4568");
    public static readonly MongoId WeaponBaseclassId = new("5422acb9af1c889c16000029");
    public static readonly MongoId MagazineBaseclassId = new("5448bc234bdc2d3c308b4569");
    public static readonly MongoId GrenadeLauncherBaseclassId = new("5447bedf4bdc2d87278b4568");

    public static readonly MongoId KeycardBaseclassId = new("5c164d2286f774194c5e69fa");
    public static readonly MongoId KeyMechanicalBaseclassId = new("5c99f98d86f7745c314214b3");
    public static readonly MongoId SimpleContainerBaseclassId = new("5795f317245977243854e041");
    public static readonly MongoId LockableContainerBaseclassId = new("5671435f4bdc2d96058b4569");

    public static readonly FrozenSet<MongoId> DefaultSpawnpointItemBlacklist = new HashSet<MongoId>
    {
        KeycardBaseclassId,
        KeyMechanicalBaseclassId,
        SimpleContainerBaseclassId,
        LockableContainerBaseclassId
    }.ToFrozenSet();

    // =========================================================================
    // 4. SAFETY CLAMPS & TUNING CONSTANTS
    // =========================================================================

    public const double NeutralMultiplier = 1.0;
    public const double DefaultSpawnChanceMultiplier = 1.0;
    public const double MaxPerItemMultiplier = 1000.0;
    public const double DefaultModdedCaliberWeight = 0.70;
    public const double CaliberWeightScaleFactor = 10_000.0;

    public const int MinPlayerLevel = 1;
    public const int MaxTemplateParentTraversalDepth = 32;
    public const int CustomBoxHandbookPriceRoubles = 1000;
    public const int MinAutoBoxBulletCount = 5;
    public const int MaxAutoBoxBulletCount = 100;

    // =========================================================================
    // 5. CANONICAL CALIBER WEIGHTS (v3.2.1 BASELINE + 3 SPT 5.0 CALIBERS) & PRESETS
    // =========================================================================

    public static readonly FrozenDictionary<string, double> DefaultCaliberWeights =
        new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Grenades"] = 0.4,
            ["UGL"] = 0.1,
            ["Flares"] = 0.2,
            ["7_62x25"] = 0.7,
            ["7_62x39"] = 1.0,
            ["7_62x51"] = 0.8,
            ["7_62x54R"] = 0.8,
            ["6_8x51"] = 0.8,
            ["9x18"] = 0.7,
            ["9x19"] = 1.0,
            ["9x21"] = 1.0,
            ["9x39"] = 1.0,
            ["9_3x64"] = 0.6,
            ["357"] = 0.8,
            ["45"] = 1.0,
            ["4_6x30"] = 1.0,
            ["5_7x28"] = 1.0,
            ["5_45x39"] = 1.0,
            ["5_56x45"] = 1.0,
            ["5_8x42"] = 0.8,
            ["300blk"] = 1.0,
            ["308me"] = 0.7,
            ["338lapua"] = 0.3,
            ["366tkm"] = 1.0,
            ["12_7x55"] = 0.6,
            ["12x70"] = 1.0,
            ["20x70"] = 0.7,
            ["23x75"] = 1.0,
            ["50ae"] = 0.8,
            ["50bmg"] = 0.2,
            ["Disk"] = 0.05
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Curated caliber weights for v4.0.0 level-scaled presets (<c>Hardcore</c>, <c>Balanced</c>, <c>Abundant</c>),
    /// dialing down exotic/small-pool calibers (<c>6_8x51</c>, <c>23x75</c>, <c>12_7x55</c>, <c>50ae</c>, <c>4_6x30</c>, etc.)
    /// while <see cref="ClassicPreset"/> retains <see cref="DefaultCaliberWeights"/> for exact v3.2.1 parity.
    /// </summary>
    public static readonly FrozenDictionary<string, double> BalancedCaliberWeights =
        new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Grenades"] = 0.4,
            ["UGL"] = 0.1,
            ["Flares"] = 0.2,
            ["7_62x25"] = 0.7,
            ["7_62x39"] = 1.0,
            ["7_62x51"] = 0.8,
            ["7_62x54R"] = 0.8,
            ["6_8x51"] = 0.25,
            ["9x18"] = 0.7,
            ["9x19"] = 1.0,
            ["9x21"] = 0.65,
            ["9x39"] = 0.65,
            ["9_3x64"] = 0.35,
            ["357"] = 0.45,
            ["45"] = 0.85,
            ["4_6x30"] = 0.55,
            ["5_7x28"] = 0.65,
            ["5_45x39"] = 1.0,
            ["5_56x45"] = 1.0,
            ["5_8x42"] = 0.55,
            ["300blk"] = 0.70,
            ["308me"] = 0.40,
            ["338lapua"] = 0.30,
            ["366tkm"] = 0.60,
            ["12_7x55"] = 0.35,
            ["12x70"] = 1.0,
            ["20x70"] = 0.70,
            ["23x75"] = 0.35,
            ["50ae"] = 0.35,
            ["50bmg"] = 0.20,
            ["Disk"] = 0.05
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly LevelCurveSettings BalancedLevelCurve = new(
        MinLevel: 1,
        FullLevel: 24,
        MaxLevel: 42,
        PenMediumAtMin: 0.75,
        PenHighAtMin: 0.25,
        PenVeryHighAtMin: 0.08,
        HighLooseAtMin: 0.25,
        HighTierAtMax: 1.35);

    /// <summary>Exact v3.2.1 static parity preset by default (<c>EnableLevelScaling = false</c>); uses <see cref="BalancedPreset"/>'s curve when opted into <c>enableLevelScaling: true</c>.</summary>
    public static readonly PresetDefinition ClassicPreset = new(
        BaseSpawnChanceMultiplier: 1.0,
        EnableLevelScaling: false,
        IncludeLooseAmmoSpawnpoints: false,
        LevelCurve: BalancedLevelCurve,
        DefaultModdedCaliberWeight: 0.70,
        CaliberWeights: DefaultCaliberWeights,
        TierMultipliers: new TierMultipliersSettings(
            Default: new DefaultTierMultipliers(
                Crap: 1.0,
                FleshMedium: 0.8,
                FleshHigh: 0.6,
                PenMedium: 0.5,
                PenHigh: 0.2,
                PenVeryHigh: 0.1),
            Shell: new ShellTierMultipliers(
                Crap: 1.0,
                PenMedium: 0.8,
                FleshMedium: 0.6,
                FleshHigh: 0.3,
                PenHigh: 0.3,
                Util: 0.1),
            LooseItem: new LooseItemTierMultipliers(
                Low: 1.0,
                Medium: 0.6,
                High: 0.2)));

    /// <summary>Scarcer spawns, stricter early-wipe AP suppression, slower late-wipe ramp.</summary>
    public static readonly PresetDefinition HardcorePreset = new(
        BaseSpawnChanceMultiplier: 0.75,
        EnableLevelScaling: true,
        IncludeLooseAmmoSpawnpoints: false,
        LevelCurve: new LevelCurveSettings(
            MinLevel: 1,
            FullLevel: 30,
            MaxLevel: 48,
            PenMediumAtMin: 0.60,
            PenHighAtMin: 0.15,
            PenVeryHighAtMin: 0.04,
            HighLooseAtMin: 0.15,
            HighTierAtMax: 1.15),
        DefaultModdedCaliberWeight: 0.55,
        CaliberWeights: BalancedCaliberWeights,
        TierMultipliers: new TierMultipliersSettings(
            Default: new DefaultTierMultipliers(
                Crap: 1.0,
                FleshMedium: 0.75,
                FleshHigh: 0.45,
                PenMedium: 0.40,
                PenHigh: 0.12,
                PenVeryHigh: 0.04),
            Shell: new ShellTierMultipliers(
                Crap: 1.0,
                PenMedium: 0.70,
                FleshMedium: 0.55,
                FleshHigh: 0.25,
                PenHigh: 0.18,
                Util: 0.08),
            LooseItem: new LooseItemTierMultipliers(
                Low: 1.0,
                Medium: 0.45,
                High: 0.10)));

    /// <summary>Default v4.0.0 preset with smooth solo/FIKA PMC level progression.</summary>
    public static readonly PresetDefinition BalancedPreset = new(
        BaseSpawnChanceMultiplier: 1.0,
        EnableLevelScaling: true,
        IncludeLooseAmmoSpawnpoints: false,
        LevelCurve: BalancedLevelCurve,
        DefaultModdedCaliberWeight: 0.70,
        CaliberWeights: BalancedCaliberWeights,
        TierMultipliers: new TierMultipliersSettings(
            Default: new DefaultTierMultipliers(
                Crap: 1.0,
                FleshMedium: 0.80,
                FleshHigh: 0.55,
                PenMedium: 0.50,
                PenHigh: 0.20,
                PenVeryHigh: 0.08),
            Shell: new ShellTierMultipliers(
                Crap: 1.0,
                PenMedium: 0.80,
                FleshMedium: 0.60,
                FleshHigh: 0.30,
                PenHigh: 0.30,
                Util: 0.10),
            LooseItem: new LooseItemTierMultipliers(
                Low: 1.0,
                Medium: 0.60,
                High: 0.20)));

    /// <summary>Generous ammo spawns and richer AP/explosive availability across all levels.</summary>
    public static readonly PresetDefinition AbundantPreset = new(
        BaseSpawnChanceMultiplier: 1.40,
        EnableLevelScaling: true,
        IncludeLooseAmmoSpawnpoints: false,
        LevelCurve: new LevelCurveSettings(
            MinLevel: 1,
            FullLevel: 18,
            MaxLevel: 36,
            PenMediumAtMin: 0.85,
            PenHighAtMin: 0.45,
            PenVeryHighAtMin: 0.20,
            HighLooseAtMin: 0.45,
            HighTierAtMax: 1.50),
        DefaultModdedCaliberWeight: 0.85,
        CaliberWeights: BalancedCaliberWeights,
        TierMultipliers: new TierMultipliersSettings(
            Default: new DefaultTierMultipliers(
                Crap: 1.0,
                FleshMedium: 0.85,
                FleshHigh: 0.65,
                PenMedium: 0.65,
                PenHigh: 0.35,
                PenVeryHigh: 0.18),
            Shell: new ShellTierMultipliers(
                Crap: 1.0,
                PenMedium: 0.85,
                FleshMedium: 0.65,
                FleshHigh: 0.40,
                PenHigh: 0.45,
                Util: 0.15),
            LooseItem: new LooseItemTierMultipliers(
                Low: 1.0,
                Medium: 0.75,
                High: 0.35)));

    public static PresetDefinition GetPresetDefinition(PresetName preset) => preset switch
    {
        PresetName.Classic => ClassicPreset,
        PresetName.Hardcore => HardcorePreset,
        PresetName.Balanced => BalancedPreset,
        PresetName.Abundant => AbundantPreset,
        PresetName.Custom => BalancedPreset,
        _ => BalancedPreset
    };
}
