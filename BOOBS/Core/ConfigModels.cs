using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;
using SPTarkov.Server.Core.Models.Common;

namespace BOOBS.Core;

public enum PresetName
{
    Classic,
    Hardcore,
    Balanced,
    Abundant,
    Custom
}

public sealed record LevelCurveSettings(
    int MinLevel,
    int FullLevel,
    int MaxLevel,
    double PenMediumAtMin,
    double PenHighAtMin,
    double PenVeryHighAtMin,
    double HighLooseAtMin,
    double HighTierAtMax);

public sealed record DefaultTierMultipliers(
    double Crap,
    double FleshMedium,
    double FleshHigh,
    double PenMedium,
    double PenHigh,
    double PenVeryHigh)
{
    public double ForTier(AmmoTier tier) => tier switch
    {
        AmmoTier.Crap => Crap,
        AmmoTier.FleshMedium => FleshMedium,
        AmmoTier.FleshHigh => FleshHigh,
        AmmoTier.PenMedium => PenMedium,
        AmmoTier.PenHigh => PenHigh,
        AmmoTier.PenVeryHigh => PenVeryHigh,
        _ => 0.0
    };
}

public sealed record ShellTierMultipliers(
    double Crap,
    double PenMedium,
    double FleshMedium,
    double FleshHigh,
    double PenHigh,
    double Util)
{
    public double ForTier(AmmoTier tier) => tier switch
    {
        AmmoTier.Crap => Crap,
        AmmoTier.PenMedium => PenMedium,
        AmmoTier.FleshMedium => FleshMedium,
        AmmoTier.FleshHigh => FleshHigh,
        AmmoTier.PenHigh => PenHigh,
        AmmoTier.Util => Util,
        _ => 0.0
    };
}

public sealed record LooseItemTierMultipliers(
    double Low,
    double Medium,
    double High)
{
    public double ForTier(LooseItemTier tier) => tier switch
    {
        LooseItemTier.Low => Low,
        LooseItemTier.Medium => Medium,
        LooseItemTier.High => High,
        _ => 0.0
    };
}

public sealed record TierMultipliersSettings(
    DefaultTierMultipliers Default,
    ShellTierMultipliers Shell,
    LooseItemTierMultipliers LooseItem);

public sealed record PresetDefinition(
    PresetName Name,
    double BaseSpawnChanceMultiplier,
    bool EnableLevelScaling,
    bool IncludeLooseAmmoSpawnpoints,
    LevelCurveSettings LevelCurve,
    double DefaultModdedCaliberWeight,
    FrozenDictionary<string, double> CaliberWeights,
    TierMultipliersSettings TierMultipliers);

/// <summary>
/// Fully resolved, sanitized, immutable configuration snapshot consumed at startup and per raid.
/// </summary>
public sealed record ResolvedSettings(
    bool Enabled,
    PresetName Preset,
    double BaseSpawnChanceMultiplier,
    double SpawnChanceMultiplier,
    bool EnableGrenades,
    bool EnableUglShells,
    bool EnableFlares,
    bool EnableAutoDiscovery,
    bool DebugLogs,
    bool EnableLevelScaling,
    bool IncludeLooseAmmoSpawnpoints,
    LevelCurveSettings LevelCurve,
    double DefaultModdedCaliberWeight,
    FrozenDictionary<string, double> CaliberWeights,
    TierMultipliersSettings TierMultipliers,
    FrozenDictionary<string, double> MapMultipliers,
    FrozenDictionary<string, double> CaliberMultipliers,
    FrozenDictionary<MongoId, double> ItemMultipliers,
    FrozenSet<MongoId> ExcludedItems,
    FrozenSet<MongoId> IncludedItems,
    FrozenSet<MongoId> SpawnpointItemBlacklist)
{
    public bool IsItemExcluded(MongoId itemId) => ExcludedItems.Contains(itemId);

    public double GetItemMultiplier(MongoId itemId) =>
        ExcludedItems.Contains(itemId)
            ? 0.0
            : ItemMultipliers.GetValueOrDefault(itemId, BoobsConstants.NeutralMultiplier);

    public double GetCaliberMultiplier(string caliber) =>
        CaliberMultipliers.GetValueOrDefault(caliber, BoobsConstants.NeutralMultiplier);
}

// =============================================================================
// JSONC DESERIALIZATION MODELS (configVersion: 1)
// =============================================================================

public abstract class BoobsOverrideOptions
{
    [JsonPropertyName("enableLevelScaling")]
    public bool? EnableLevelScaling { get; set; }

    [JsonPropertyName("includeLooseAmmoSpawnpoints")]
    public bool? IncludeLooseAmmoSpawnpoints { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class BoobsConfig : BoobsOverrideOptions
{
    [JsonPropertyName("$schema")]
    public string? Schema { get; set; }

    [JsonPropertyName("configVersion")]
    public int? ConfigVersion { get; set; }

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("preset")]
    public string Preset { get; set; } = nameof(PresetName.Balanced);

    [JsonPropertyName("spawnChanceMultiplier")]
    public double SpawnChanceMultiplier { get; set; } = BoobsConstants.DefaultSpawnChanceMultiplier;

    [JsonPropertyName("enableGrenades")]
    public bool EnableGrenades { get; set; } = true;

    [JsonPropertyName("enableUglShells")]
    public bool EnableUglShells { get; set; } = true;

    [JsonPropertyName("enableFlares")]
    public bool EnableFlares { get; set; } = true;

    [JsonPropertyName("enableAutoDiscovery")]
    public bool EnableAutoDiscovery { get; set; } = true;

    [JsonPropertyName("debugLogs")]
    public bool DebugLogs { get; set; }

    [JsonPropertyName("mapMultipliers")]
    public Dictionary<string, double?>? MapMultipliers { get; set; }

    [JsonPropertyName("caliberMultipliers")]
    public Dictionary<string, double?>? CaliberMultipliers { get; set; }

    [JsonPropertyName("itemMultipliers")]
    public Dictionary<string, double?>? ItemMultipliers { get; set; }

    [JsonPropertyName("excludedItems")]
    public List<string?>? ExcludedItems { get; set; }

    [JsonPropertyName("includedItems")]
    public List<string?>? IncludedItems { get; set; }

    [JsonPropertyName("spawnpointItemBlacklist")]
    public List<string?>? SpawnpointItemBlacklist { get; set; }

    [JsonPropertyName("custom")]
    public CustomPresetConfig? Custom { get; set; }
}

public sealed class CustomPresetConfig : BoobsOverrideOptions
{
    [JsonPropertyName("baseSpawnChanceMultiplier")]
    public double? BaseSpawnChanceMultiplier { get; set; }

    [JsonPropertyName("levelCurve")]
    public LevelCurveDto? LevelCurve { get; set; }

    [JsonPropertyName("defaultModdedCaliberWeight")]
    public double? DefaultModdedCaliberWeight { get; set; }

    [JsonPropertyName("caliberWeights")]
    public Dictionary<string, double?>? CaliberWeights { get; set; }

    [JsonPropertyName("tierMultipliers")]
    public TierMultipliersDto? TierMultipliers { get; set; }
}

public sealed class LevelCurveDto
{
    [JsonPropertyName("minLevel")]
    public int? MinLevel { get; set; }

    [JsonPropertyName("fullLevel")]
    public int? FullLevel { get; set; }

    [JsonPropertyName("maxLevel")]
    public int? MaxLevel { get; set; }

    [JsonPropertyName("penMediumAtMin")]
    public double? PenMediumAtMin { get; set; }

    [JsonPropertyName("penHighAtMin")]
    public double? PenHighAtMin { get; set; }

    [JsonPropertyName("penVeryHighAtMin")]
    public double? PenVeryHighAtMin { get; set; }

    [JsonPropertyName("highLooseAtMin")]
    public double? HighLooseAtMin { get; set; }

    [JsonPropertyName("highTierAtMax")]
    public double? HighTierAtMax { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class TierMultipliersDto
{
    [JsonPropertyName("default")]
    public DefaultTierMultipliersDto? Default { get; set; }

    [JsonPropertyName("shell")]
    public ShellTierMultipliersDto? Shell { get; set; }

    [JsonPropertyName("looseItem")]
    public LooseItemTierMultipliersDto? LooseItem { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class DefaultTierMultipliersDto
{
    [JsonPropertyName("Crap")]
    public double? Crap { get; set; }

    [JsonPropertyName("FleshMedium")]
    public double? FleshMedium { get; set; }

    [JsonPropertyName("FleshHigh")]
    public double? FleshHigh { get; set; }

    [JsonPropertyName("PenMedium")]
    public double? PenMedium { get; set; }

    [JsonPropertyName("PenHigh")]
    public double? PenHigh { get; set; }

    [JsonPropertyName("PenVeryHigh")]
    public double? PenVeryHigh { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class ShellTierMultipliersDto
{
    [JsonPropertyName("Crap")]
    public double? Crap { get; set; }

    [JsonPropertyName("PenMedium")]
    public double? PenMedium { get; set; }

    [JsonPropertyName("FleshMedium")]
    public double? FleshMedium { get; set; }

    [JsonPropertyName("FleshHigh")]
    public double? FleshHigh { get; set; }

    [JsonPropertyName("PenHigh")]
    public double? PenHigh { get; set; }

    [JsonPropertyName("Util")]
    public double? Util { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class LooseItemTierMultipliersDto
{
    [JsonPropertyName("Low")]
    public double? Low { get; set; }

    [JsonPropertyName("Medium")]
    public double? Medium { get; set; }

    [JsonPropertyName("High")]
    public double? High { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}
