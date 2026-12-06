using System.Collections.Frozen;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;

namespace BOOBS.Core;

public interface IConfigProvider
{
    ResolvedSettings Settings { get; }
    string ModDirectory { get; }
}

/// <summary>
/// Loads, validates, and resolves <c>config.jsonc</c> (<c>configVersion: 1</c>) plus optional
/// <c>config.user.jsonc</c> overrides merged at the JSON DOM layer, writing the embedded default
/// only when <c>config.jsonc</c> is missing, leaving malformed or unsupported files untouched on disk,
/// and warning on unrecognized <c>[JsonExtensionData]</c> keys.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed class ConfigProvider : IConfigProvider
{
    public ResolvedSettings Settings { get; }
    public string ModDirectory { get; }

    public ConfigProvider(ISptLogger<ConfigProvider> logger)
    {
        try
        {
            string? asmDir = Path.GetDirectoryName(typeof(ConfigProvider).Assembly.Location);
            ModDirectory = !string.IsNullOrWhiteSpace(asmDir) ? asmDir : AppContext.BaseDirectory;
            Settings = ConfigLoader.Load(ModDirectory, logger);
        }
        catch (Exception ex)
        {
            ModDirectory ??= AppContext.BaseDirectory;
            logger?.Error(
                $"[{BoobsConstants.ModName}] Unhandled error initializing ConfigProvider ({ex.Message}); falling back to default Balanced settings.");
            Settings = ConfigLoader.Resolve(new BoobsConfig(), logger);
        }
    }

    internal ConfigProvider(ResolvedSettings settings, string modDirectory)
    {
        Settings = settings;
        ModDirectory = modDirectory;
    }
}

public static class ConfigLoader
{
    private const string BaseConfigFileName = "config.jsonc";
    private const string UserConfigFileName = "config.user.jsonc";
    private const string LegacyConfigFileName = "config.json";

    private static readonly ConditionalWeakTable<ResolvedSettings, ConfigOverlayProvenance> ProvenanceBySettings = new();

    private const string DefaultUserConfigTemplate = """
        {
          // Personal BOOBS overrides (this file is never overwritten by mod updates).
          // Uncomment any setting below to override config.jsonc, then restart the SPT server.
          //
          // Presets: "Classic" (v3.2.1 flat) | "Hardcore" | "Balanced" (default) | "Abundant" | "Custom"
          // "enabled": true,
          // "preset": "Hardcore",
          // "spawnChanceMultiplier": 1.0,
          // "enableGrenades": true,
          // "enableUglShells": true,
          // "enableFlares": true,
          // "enableAutoDiscovery": true,
          // "debugLogs": false,
          // "includeLooseAmmoSpawnpoints": false,
          // "mapMultipliers": { "reserve": 1.25 },
          // "caliberMultipliers": { "5_45x39": 1.2 },
          // "itemMultipliers": {},
          // "excludedItems": [],
          // "includedItems": []
        }
        """;

    public static readonly JsonSerializerOptions JsoncOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = false
    };

    private static readonly JsonDocumentOptions JsoncDocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static ResolvedSettings Load(
        string modDirectory,
        ISptLogger<ConfigProvider>? logger = null)
    {
        string configPath = Path.Combine(modDirectory, BaseConfigFileName);
        string userConfigPath = Path.Combine(modDirectory, UserConfigFileName);
        string legacyConfigPath = Path.Combine(modDirectory, LegacyConfigFileName);
        string defaultText = ReadEmbeddedDefaultConfig();

        if (File.Exists(legacyConfigPath))
        {
            logger?.Info(
                $"[{BoobsConstants.ModName}] Legacy {LegacyConfigFileName} detected alongside {BaseConfigFileName}; BOOBS v4.0.0+ reads {BaseConfigFileName} and {UserConfigFileName} ({LegacyConfigFileName} is ignored and can be safely deleted).");
        }

        (string baseText, BoobsConfig baseConfig) = LoadBaseConfig(configPath, defaultText, logger);
        BoobsConfig effectiveConfig;
        ConfigOverlayProvenance provenance = ConfigOverlayProvenance.Empty;
        if (!File.Exists(userConfigPath))
        {
            TryWriteFileUtf8NoBom(userConfigPath, DefaultUserConfigTemplate + Environment.NewLine, logger);
            effectiveConfig = baseConfig;
        }
        else
        {
            (effectiveConfig, provenance) = TryApplyUserOverrides(baseText, baseConfig, userConfigPath, logger);
        }

        ResolvedSettings resolved = ResolveCore(effectiveConfig, provenance, logger);
        if (!provenance.IsEmpty)
        {
            ProvenanceBySettings.AddOrUpdate(resolved, provenance);
        }

        return resolved;
    }

    internal static string GetMapMultiplierSourceFile(ResolvedSettings settings, string mapKey) =>
        ProvenanceBySettings.TryGetValue(settings, out ConfigOverlayProvenance? prov)
            ? prov.ResolveSourceFile($"mapMultipliers.{mapKey.Trim()}")
            : BaseConfigFileName;

    internal static string GetCaliberMultiplierSourceFile(ResolvedSettings settings, string caliberKey) =>
        ProvenanceBySettings.TryGetValue(settings, out ConfigOverlayProvenance? prov)
            ? prov.ResolveSourceFile($"caliberMultipliers.{caliberKey.Trim()}")
            : BaseConfigFileName;

    private static (string BaseText, BoobsConfig BaseConfig) LoadBaseConfig(
        string configPath,
        string defaultText,
        ISptLogger<ConfigProvider>? logger)
    {
        if (!File.Exists(configPath))
        {
            TryWriteFileUtf8NoBom(configPath, defaultText, logger);
            return (defaultText, DeserializeDefault(defaultText));
        }

        string existingText;
        try
        {
            existingText = File.ReadAllText(configPath, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            logger?.Error(
                $"[{BoobsConstants.ModName}] Failed reading '{configPath}': {ex.Message}. Falling back to embedded default config.");
            return (defaultText, DeserializeDefault(defaultText));
        }

        BoobsConfig? parsed;
        try
        {
            if (JsonNode.Parse(existingText, nodeOptions: null, JsoncDocumentOptions) is not JsonObject baseObj)
            {
                throw new JsonException("Expected a JSON object at config root.");
            }

            parsed = baseObj.Deserialize<BoobsConfig>(JsoncOptions);
        }
        catch (Exception ex)
        {
            logger?.Warning(
                $"[{BoobsConstants.ModName}] Malformed or invalid {BaseConfigFileName} ({ex.Message}); leaving file untouched and using default Balanced settings.");
            return (defaultText, DeserializeDefault(defaultText));
        }

        if (parsed == null || parsed.ConfigVersion != BoobsConstants.CurrentConfigVersion)
        {
            string verDesc = parsed?.ConfigVersion?.ToString(CultureInfo.InvariantCulture) ?? "missing";
            logger?.Warning(
                $"[{BoobsConstants.ModName}] Unsupported or missing configVersion ({verDesc}, expected {BoobsConstants.CurrentConfigVersion}) in {BaseConfigFileName}; leaving file untouched and using default Balanced settings. Delete or rename {BaseConfigFileName} and restart the server to generate a fresh v{BoobsConstants.CurrentConfigVersion} file.");
            return (defaultText, DeserializeDefault(defaultText));
        }

        return (existingText, parsed);
    }

    private static (BoobsConfig Config, ConfigOverlayProvenance Provenance) TryApplyUserOverrides(
        string baseText,
        BoobsConfig baseConfig,
        string userConfigPath,
        ISptLogger<ConfigProvider>? logger)
    {
        string userText;
        try
        {
            userText = File.ReadAllText(userConfigPath, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            logger?.Warning(
                $"[{BoobsConstants.ModName}] Failed reading '{userConfigPath}' ({ex.Message}); leaving files untouched and using {BaseConfigFileName}.");
            return (baseConfig, ConfigOverlayProvenance.Empty);
        }

        JsonNode? userNode;
        try
        {
            userNode = JsonNode.Parse(userText, nodeOptions: null, JsoncDocumentOptions);
        }
        catch (Exception ex)
        {
            logger?.Warning(
                $"[{BoobsConstants.ModName}] Malformed or invalid {UserConfigFileName} ({ex.Message}); leaving files untouched and using {BaseConfigFileName}.");
            return (baseConfig, ConfigOverlayProvenance.Empty);
        }

        if (userNode is not JsonObject userObj)
        {
            logger?.Warning(
                $"[{BoobsConstants.ModName}] Invalid root value in {UserConfigFileName} (expected a JSON object); leaving files untouched and using {BaseConfigFileName}.");
            return (baseConfig, ConfigOverlayProvenance.Empty);
        }

        if (userObj.Count == 0)
        {
            return (baseConfig, ConfigOverlayProvenance.Empty);
        }

        if (userObj.TryGetPropertyValue("configVersion", out JsonNode? userVerNode))
        {
            if (userVerNode is not JsonValue verVal
                || verVal.GetValueKind() != JsonValueKind.Number
                || !verVal.TryGetValue<int>(out int verInt)
                || verInt != BoobsConstants.CurrentConfigVersion)
            {
                string verDesc = userVerNode?.ToJsonString() ?? "null";
                logger?.Warning(
                    $"[{BoobsConstants.ModName}] Unsupported or invalid configVersion ({verDesc}, expected {BoobsConstants.CurrentConfigVersion}) in {UserConfigFileName}; leaving files untouched and using {BaseConfigFileName}.");
                return (baseConfig, ConfigOverlayProvenance.Empty);
            }
        }

        if (userObj.TryGetPropertyValue("preset", out JsonNode? userPresetNode)
            && (userPresetNode is not JsonValue presetVal || presetVal.GetValueKind() != JsonValueKind.String))
        {
            string presetDesc = userPresetNode?.ToJsonString() ?? "null";
            logger?.Warning(
                $"[{BoobsConstants.ModName}] Invalid preset value ({presetDesc}, expected string) in {UserConfigFileName}; leaving files untouched and using {BaseConfigFileName}.");
            return (baseConfig, ConfigOverlayProvenance.Empty);
        }

        if (JsonNode.Parse(baseText, nodeOptions: null, JsoncDocumentOptions) is not JsonObject baseObj)
        {
            return (baseConfig, ConfigOverlayProvenance.Empty);
        }

        ConfigOverlayProvenance provenance = ConfigOverlayProvenance.FromUserObject(userObj);
        MergeJsonObject(baseObj, userObj, caseInsensitiveKeys: false);

        try
        {
            BoobsConfig? merged = baseObj.Deserialize<BoobsConfig>(JsoncOptions);
            if (merged == null)
            {
                logger?.Warning(
                    $"[{BoobsConstants.ModName}] Failed deserializing merged {UserConfigFileName}; leaving files untouched and using {BaseConfigFileName}.");
                return (baseConfig, ConfigOverlayProvenance.Empty);
            }

            logger?.Info($"[{BoobsConstants.ModName}] Applied user overrides from {UserConfigFileName}.");
            return (merged, provenance);
        }
        catch (Exception ex)
        {
            logger?.Warning(
                $"[{BoobsConstants.ModName}] Invalid setting value or type in {UserConfigFileName} ({ex.Message}); leaving files untouched and using {BaseConfigFileName}.");
            return (baseConfig, ConfigOverlayProvenance.Empty);
        }
    }

    internal static void MergeJsonObject(
        JsonObject target,
        JsonObject overlay,
        bool caseInsensitiveKeys = false,
        bool isRoot = true)
    {
        HashSet<string>? existingKeys = caseInsensitiveKeys
            ? target.Select(static kv => kv.Key).ToHashSet(StringComparer.Ordinal)
            : null;

        foreach (KeyValuePair<string, JsonNode?> kvp in overlay)
        {
            if (isRoot && string.Equals(kvp.Key, "spawnpointItemBlacklist", StringComparison.Ordinal))
            {
                if (kvp.Value is null)
                {
                    target[kvp.Key] = new JsonArray();
                    continue;
                }

                if (kvp.Value is JsonArray overlayBlacklist)
                {
                    bool baseOmitted = !target.TryGetPropertyValue(kvp.Key, out JsonNode? baseBlacklistNode);
                    target[kvp.Key] = MergeSpawnpointBlacklistArray(baseBlacklistNode, baseOmitted, overlayBlacklist);
                    continue;
                }
            }

            if (kvp.Value is JsonObject overlayChild && target[kvp.Key] is JsonObject targetChild)
            {
                bool childCaseInsensitive = IsCaseInsensitiveOverrideMap(kvp.Key);
                MergeJsonObject(targetChild, overlayChild, childCaseInsensitive, isRoot: false);
                continue;
            }

            if (existingKeys != null)
            {
                string trimmedOverlayKey = kvp.Key.Trim();
                List<string>? matches = null;
                foreach (string existing in existingKeys)
                {
                    if (string.Equals(existing.Trim(), trimmedOverlayKey, StringComparison.OrdinalIgnoreCase))
                    {
                        matches ??= [];
                        matches.Add(existing);
                    }
                }

                if (matches != null)
                {
                    foreach (string match in matches)
                    {
                        target.Remove(match);
                        existingKeys.Remove(match);
                    }
                }

                // In case-insensitive override maps, setting a key to null removes the base entry cleanly.
                if (kvp.Value is null)
                {
                    continue;
                }

                target[kvp.Key] = kvp.Value.DeepClone();
                existingKeys.Add(kvp.Key);
            }
            else
            {
                target[kvp.Key] = kvp.Value?.DeepClone();
            }
        }
    }

    private static JsonArray MergeSpawnpointBlacklistArray(
        JsonNode? baseNode,
        bool baseOmitted,
        JsonArray overlayArray)
    {
        JsonArray merged = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        if (baseNode is JsonArray baseArray)
        {
            foreach (JsonNode? entry in baseArray)
            {
                if (entry is JsonValue val
                    && val.GetValueKind() == JsonValueKind.String
                    && val.TryGetValue<string>(out string? str)
                    && !string.IsNullOrWhiteSpace(str))
                {
                    if (seen.Add(str.Trim()))
                    {
                        merged.Add(JsonValue.Create(str));
                    }
                }
                else
                {
                    merged.Add(entry?.DeepClone());
                }
            }
        }
        else if (baseOmitted || baseNode is null)
        {
            foreach (MongoId defaultId in new[]
                     {
                         BoobsConstants.KeycardBaseclassId,
                         BoobsConstants.KeyMechanicalBaseclassId,
                         BoobsConstants.SimpleContainerBaseclassId,
                         BoobsConstants.LockableContainerBaseclassId
                     })
            {
                string idStr = defaultId.ToString();
                if (seen.Add(idStr))
                {
                    merged.Add(JsonValue.Create(idStr));
                }
            }
        }

        foreach (JsonNode? entry in overlayArray)
        {
            if (entry is JsonValue val
                && val.GetValueKind() == JsonValueKind.String
                && val.TryGetValue<string>(out string? str))
            {
                if (string.IsNullOrWhiteSpace(str))
                {
                    merged.Add(JsonValue.Create(str));
                }
                else if (seen.Add(str.Trim()))
                {
                    merged.Add(JsonValue.Create(str));
                }
            }
            else
            {
                merged.Add(entry?.DeepClone());
            }
        }

        return merged;
    }

    private static bool IsCaseInsensitiveOverrideMap(string propertyName) =>
        propertyName is "mapMultipliers" or "caliberMultipliers" or "itemMultipliers" or "caliberWeights";

    private static BoobsConfig DeserializeDefault(string defaultText) =>
        JsonSerializer.Deserialize<BoobsConfig>(defaultText, JsoncOptions)
        ?? new BoobsConfig();

    public static ResolvedSettings Resolve(BoobsConfig raw, ISptLogger<ConfigProvider>? logger = null) =>
        ResolveCore(raw, ConfigOverlayProvenance.Empty, logger);

    private static ResolvedSettings ResolveCore(
        BoobsConfig raw,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        LogUnknownExtensionKeys(raw.ExtensionData, scopeKey: "root", scopeSuffix: null, provenance, logger);
        if (raw.Custom != null)
        {
            LogCustomExtensionKeys(raw.Custom, provenance, logger);
        }

        PresetName preset = ParsePreset(raw.Preset, provenance, logger);
        PresetDefinition baseDef = BoobsConstants.GetPresetDefinition(preset);
        CustomPresetConfig? custom = preset == PresetName.Custom ? (raw.Custom ?? new CustomPresetConfig()) : null;

        if (preset == PresetName.Custom)
        {
            LogCustomSection3Overrides(raw, provenance, logger);
        }

        double baseSpawnChance = custom?.BaseSpawnChanceMultiplier.HasValue == true
            ? SanitizeNonNegative(
                custom.BaseSpawnChanceMultiplier.Value,
                baseDef.BaseSpawnChanceMultiplier,
                "custom.baseSpawnChanceMultiplier",
                provenance,
                logger)
            : baseDef.BaseSpawnChanceMultiplier;

        double spawnChanceMult = SanitizeNonNegative(
            raw.SpawnChanceMultiplier,
            BoobsConstants.DefaultSpawnChanceMultiplier,
            "spawnChanceMultiplier",
            provenance,
            logger);

        bool enableLevelScaling = raw.EnableLevelScaling ?? custom?.EnableLevelScaling ?? baseDef.EnableLevelScaling;
        bool includeLooseAmmo = raw.IncludeLooseAmmoSpawnpoints ?? custom?.IncludeLooseAmmoSpawnpoints ?? baseDef.IncludeLooseAmmoSpawnpoints;
        LevelCurveSettings levelCurve = ResolveLevelCurve(custom?.LevelCurve, baseDef.LevelCurve, provenance, logger);

        double defaultModdedCaliberWeight = custom?.DefaultModdedCaliberWeight.HasValue == true
            ? SanitizeNonNegative(
                custom.DefaultModdedCaliberWeight.Value,
                baseDef.DefaultModdedCaliberWeight,
                "custom.defaultModdedCaliberWeight",
                provenance,
                logger)
            : baseDef.DefaultModdedCaliberWeight;

        FrozenDictionary<string, double> caliberWeights = ResolveCaliberWeights(
            custom?.CaliberWeights,
            baseDef.CaliberWeights,
            provenance,
            logger);

        TierMultipliersSettings tierMultipliers = ResolveTierMultipliers(
            custom?.TierMultipliers,
            baseDef.TierMultipliers,
            provenance,
            logger);

        FrozenDictionary<string, double> mapMultipliers = ResolveNamedMultipliers(
            raw.MapMultipliers,
            "mapMultipliers",
            provenance,
            logger);

        FrozenDictionary<string, double> caliberMultipliers = ResolveNamedMultipliers(
            raw.CaliberMultipliers,
            "caliberMultipliers",
            provenance,
            logger);

        var (excludedItems, includedItems, itemMultipliers) = ResolvePerItemOverrides(
            raw.ExcludedItems,
            raw.IncludedItems,
            raw.ItemMultipliers,
            provenance,
            logger);

        FrozenSet<MongoId> spawnpointBlacklist = ResolveSpawnpointBlacklist(
            raw.SpawnpointItemBlacklist,
            provenance,
            logger);

        return new ResolvedSettings(
            Enabled: raw.Enabled,
            Preset: preset,
            BaseSpawnChanceMultiplier: baseSpawnChance,
            SpawnChanceMultiplier: spawnChanceMult,
            EnableGrenades: raw.EnableGrenades,
            EnableUglShells: raw.EnableUglShells,
            EnableFlares: raw.EnableFlares,
            EnableAutoDiscovery: raw.EnableAutoDiscovery,
            DebugLogs: raw.DebugLogs,
            EnableLevelScaling: enableLevelScaling,
            IncludeLooseAmmoSpawnpoints: includeLooseAmmo,
            LevelCurve: levelCurve,
            DefaultModdedCaliberWeight: defaultModdedCaliberWeight,
            CaliberWeights: caliberWeights,
            TierMultipliers: tierMultipliers,
            MapMultipliers: mapMultipliers,
            CaliberMultipliers: caliberMultipliers,
            ItemMultipliers: itemMultipliers,
            ExcludedItems: excludedItems,
            IncludedItems: includedItems,
            SpawnpointItemBlacklist: spawnpointBlacklist);
    }

    public static bool TryParseMongoId(string? raw, out MongoId id)
    {
        id = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        if (trimmed.Length != 24)
        {
            return false;
        }

        for (int i = 0; i < trimmed.Length; i++)
        {
            if (!Uri.IsHexDigit(trimmed[i]))
            {
                return false;
            }
        }

        id = new MongoId(trimmed.ToLowerInvariant());
        return true;
    }

    public static string ReadEmbeddedDefaultConfig() =>
        ReadEmbeddedText(BoobsConstants.EmbeddedDefaultConfigResourceName);

    public static string ReadEmbeddedText(string resourceName)
    {
        Assembly asm = typeof(ConfigLoader).Assembly;
        using Stream? stream = asm.GetManifestResourceStream(resourceName);
        if (stream == null)
        {
            throw new InvalidOperationException($"Missing embedded resource '{resourceName}' in {asm.FullName}.");
        }

        using StreamReader reader = new(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static PresetName ParsePreset(
        string? rawPreset,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        string trimmed = rawPreset?.Trim() ?? string.Empty;
        if (string.Equals(trimmed, nameof(PresetName.Classic), StringComparison.OrdinalIgnoreCase))
        {
            return PresetName.Classic;
        }

        if (string.Equals(trimmed, nameof(PresetName.Hardcore), StringComparison.OrdinalIgnoreCase))
        {
            return PresetName.Hardcore;
        }

        if (string.Equals(trimmed, nameof(PresetName.Balanced), StringComparison.OrdinalIgnoreCase))
        {
            return PresetName.Balanced;
        }

        if (string.Equals(trimmed, nameof(PresetName.Abundant), StringComparison.OrdinalIgnoreCase))
        {
            return PresetName.Abundant;
        }

        if (string.Equals(trimmed, nameof(PresetName.Custom), StringComparison.OrdinalIgnoreCase))
        {
            return PresetName.Custom;
        }

        string sourceFile = provenance.ResolveSourceFile("preset");
        logger?.Warning($"[{BoobsConstants.ModName}] Unknown preset '{rawPreset}' in {sourceFile}; falling back to 'Balanced'.");
        return PresetName.Balanced;
    }

    private static LevelCurveSettings ResolveLevelCurve(
        LevelCurveDto? dto,
        LevelCurveSettings fallback,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        if (dto == null)
        {
            return fallback;
        }

        int minL = Math.Max(BoobsConstants.MinPlayerLevel, dto.MinLevel ?? fallback.MinLevel);
        if (dto.MinLevel.HasValue && dto.MinLevel.Value < BoobsConstants.MinPlayerLevel)
        {
            string src = provenance.ResolveSourceFile("custom.levelCurve.minLevel");
            logger?.Warning(
                $"[{BoobsConstants.ModName}] 'custom.levelCurve.minLevel' ({dto.MinLevel.Value.ToString(CultureInfo.InvariantCulture)}) in {src} is below {BoobsConstants.MinPlayerLevel} and was clamped to {minL.ToString(CultureInfo.InvariantCulture)}.");
        }

        int fullL = Math.Max(minL, dto.FullLevel ?? fallback.FullLevel);
        if (dto.FullLevel.HasValue && dto.FullLevel.Value < minL)
        {
            string src = provenance.ResolveSourceFile("custom.levelCurve.fullLevel");
            logger?.Warning(
                $"[{BoobsConstants.ModName}] 'custom.levelCurve.fullLevel' ({dto.FullLevel.Value.ToString(CultureInfo.InvariantCulture)}) in {src} is below minLevel ({minL.ToString(CultureInfo.InvariantCulture)}) and was clamped to {fullL.ToString(CultureInfo.InvariantCulture)}.");
        }

        int maxL = Math.Max(fullL, dto.MaxLevel ?? fallback.MaxLevel);
        if (dto.MaxLevel.HasValue && dto.MaxLevel.Value < fullL)
        {
            string src = provenance.ResolveSourceFile("custom.levelCurve.maxLevel");
            logger?.Warning(
                $"[{BoobsConstants.ModName}] 'custom.levelCurve.maxLevel' ({dto.MaxLevel.Value.ToString(CultureInfo.InvariantCulture)}) in {src} is below fullLevel ({fullL.ToString(CultureInfo.InvariantCulture)}) and was clamped to {maxL.ToString(CultureInfo.InvariantCulture)}.");
        }

        return new LevelCurveSettings(
            MinLevel: minL,
            FullLevel: fullL,
            MaxLevel: maxL,
            PenMediumAtMin: SanitizeNonNegative(dto.PenMediumAtMin ?? fallback.PenMediumAtMin, fallback.PenMediumAtMin, "custom.levelCurve.penMediumAtMin", provenance, logger),
            PenHighAtMin: SanitizeNonNegative(dto.PenHighAtMin ?? fallback.PenHighAtMin, fallback.PenHighAtMin, "custom.levelCurve.penHighAtMin", provenance, logger),
            PenVeryHighAtMin: SanitizeNonNegative(dto.PenVeryHighAtMin ?? fallback.PenVeryHighAtMin, fallback.PenVeryHighAtMin, "custom.levelCurve.penVeryHighAtMin", provenance, logger),
            HighLooseAtMin: SanitizeNonNegative(dto.HighLooseAtMin ?? fallback.HighLooseAtMin, fallback.HighLooseAtMin, "custom.levelCurve.highLooseAtMin", provenance, logger),
            HighTierAtMax: SanitizeNonNegative(dto.HighTierAtMax ?? fallback.HighTierAtMax, fallback.HighTierAtMax, "custom.levelCurve.highTierAtMax", provenance, logger));
    }

    private static FrozenDictionary<string, double> ResolveCaliberWeights(
        Dictionary<string, double?>? rawWeights,
        FrozenDictionary<string, double> fallback,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        if (rawWeights is not { Count: > 0 })
        {
            return fallback;
        }

        Dictionary<string, double> resolved = new(fallback, StringComparer.OrdinalIgnoreCase);
        foreach (var (rawKey, rawVal) in rawWeights)
        {
            if (string.IsNullOrWhiteSpace(rawKey))
            {
                string blankSrc = provenance.ResolveSourceFile("custom.caliberWeights.");
                logger?.Warning($"[{BoobsConstants.ModName}] Ignoring blank key in custom.caliberWeights ({blankSrc}).");
                continue;
            }

            string key = rawKey.Trim();
            if (!rawVal.HasValue)
            {
                // Null clears a custom override back to preset default (or removes a custom-only caliber).
                if (fallback.TryGetValue(key, out double defaultVal))
                {
                    resolved[key] = defaultVal;
                }
                else
                {
                    resolved.Remove(key);
                }

                continue;
            }

            double defaultFallback = fallback.GetValueOrDefault(key, BoobsConstants.DefaultModdedCaliberWeight);
            resolved[key] = SanitizeNonNegative(
                rawVal.Value,
                defaultFallback,
                $"custom.caliberWeights.{key}",
                provenance,
                logger);
        }

        return resolved.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static TierMultipliersSettings ResolveTierMultipliers(
        TierMultipliersDto? dto,
        TierMultipliersSettings fallback,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        if (dto == null)
        {
            return fallback;
        }

        DefaultTierMultipliers defTiers = dto.Default == null
            ? fallback.Default
            : new DefaultTierMultipliers(
                Crap: SanitizeNonNegative(dto.Default.Crap ?? fallback.Default.Crap, fallback.Default.Crap, "custom.tierMultipliers.default.Crap", provenance, logger),
                FleshMedium: SanitizeNonNegative(dto.Default.FleshMedium ?? fallback.Default.FleshMedium, fallback.Default.FleshMedium, "custom.tierMultipliers.default.FleshMedium", provenance, logger),
                FleshHigh: SanitizeNonNegative(dto.Default.FleshHigh ?? fallback.Default.FleshHigh, fallback.Default.FleshHigh, "custom.tierMultipliers.default.FleshHigh", provenance, logger),
                PenMedium: SanitizeNonNegative(dto.Default.PenMedium ?? fallback.Default.PenMedium, fallback.Default.PenMedium, "custom.tierMultipliers.default.PenMedium", provenance, logger),
                PenHigh: SanitizeNonNegative(dto.Default.PenHigh ?? fallback.Default.PenHigh, fallback.Default.PenHigh, "custom.tierMultipliers.default.PenHigh", provenance, logger),
                PenVeryHigh: SanitizeNonNegative(dto.Default.PenVeryHigh ?? fallback.Default.PenVeryHigh, fallback.Default.PenVeryHigh, "custom.tierMultipliers.default.PenVeryHigh", provenance, logger));

        ShellTierMultipliers shellTiers = dto.Shell == null
            ? fallback.Shell
            : new ShellTierMultipliers(
                Crap: SanitizeNonNegative(dto.Shell.Crap ?? fallback.Shell.Crap, fallback.Shell.Crap, "custom.tierMultipliers.shell.Crap", provenance, logger),
                PenMedium: SanitizeNonNegative(dto.Shell.PenMedium ?? fallback.Shell.PenMedium, fallback.Shell.PenMedium, "custom.tierMultipliers.shell.PenMedium", provenance, logger),
                FleshMedium: SanitizeNonNegative(dto.Shell.FleshMedium ?? fallback.Shell.FleshMedium, fallback.Shell.FleshMedium, "custom.tierMultipliers.shell.FleshMedium", provenance, logger),
                FleshHigh: SanitizeNonNegative(dto.Shell.FleshHigh ?? fallback.Shell.FleshHigh, fallback.Shell.FleshHigh, "custom.tierMultipliers.shell.FleshHigh", provenance, logger),
                PenHigh: SanitizeNonNegative(dto.Shell.PenHigh ?? fallback.Shell.PenHigh, fallback.Shell.PenHigh, "custom.tierMultipliers.shell.PenHigh", provenance, logger),
                Util: SanitizeNonNegative(dto.Shell.Util ?? fallback.Shell.Util, fallback.Shell.Util, "custom.tierMultipliers.shell.Util", provenance, logger));

        LooseItemTierMultipliers looseTiers = dto.LooseItem == null
            ? fallback.LooseItem
            : new LooseItemTierMultipliers(
                Low: SanitizeNonNegative(dto.LooseItem.Low ?? fallback.LooseItem.Low, fallback.LooseItem.Low, "custom.tierMultipliers.looseItem.Low", provenance, logger),
                Medium: SanitizeNonNegative(dto.LooseItem.Medium ?? fallback.LooseItem.Medium, fallback.LooseItem.Medium, "custom.tierMultipliers.looseItem.Medium", provenance, logger),
                High: SanitizeNonNegative(dto.LooseItem.High ?? fallback.LooseItem.High, fallback.LooseItem.High, "custom.tierMultipliers.looseItem.High", provenance, logger));

        return new TierMultipliersSettings(defTiers, shellTiers, looseTiers);
    }

    private static FrozenDictionary<string, double> ResolveNamedMultipliers(
        Dictionary<string, double?>? raw,
        string fieldLabel,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        Dictionary<string, double> resolved = new(StringComparer.OrdinalIgnoreCase);
        if (raw is not { Count: > 0 })
        {
            return resolved.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        }

        foreach (var (rawKey, rawVal) in raw)
        {
            if (string.IsNullOrWhiteSpace(rawKey))
            {
                string blankSrc = provenance.ResolveSourceFile($"{fieldLabel}.");
                logger?.Warning($"[{BoobsConstants.ModName}] Ignoring blank key in {fieldLabel} ({blankSrc}).");
                continue;
            }

            string key = rawKey.Trim();
            if (!rawVal.HasValue)
            {
                resolved.Remove(key);
                continue;
            }

            resolved[key] = SanitizeNonNegative(
                rawVal.Value,
                BoobsConstants.NeutralMultiplier,
                $"{fieldLabel}.{key}",
                provenance,
                logger);
        }

        return resolved.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static (
        FrozenSet<MongoId> ExcludedItems,
        FrozenSet<MongoId> IncludedItems,
        FrozenDictionary<MongoId, double> ItemMultipliers)
        ResolvePerItemOverrides(
            List<string?>? rawExcluded,
            List<string?>? rawIncluded,
            Dictionary<string, double?>? rawItemMultipliers,
            ConfigOverlayProvenance provenance,
            ISptLogger<ConfigProvider>? logger)
    {
        HashSet<MongoId> excluded = ParseMongoIdList(rawExcluded, "excludedItems", provenance, logger);
        HashSet<MongoId> included = ParseMongoIdList(rawIncluded, "includedItems", provenance, logger);

        if (excluded.Count > 0 && included.Count > 0)
        {
            List<MongoId> conflicts = [.. included.Where(excluded.Contains)];
            foreach (MongoId conflict in conflicts)
            {
                included.Remove(conflict);
                logger?.Warning(
                    $"[{BoobsConstants.ModName}] Item '{conflict}' appears in both excludedItems and includedItems; excludedItems wins.");
            }
        }

        HashSet<MongoId> foldedZeroExcluded = [];
        Dictionary<MongoId, double> resolvedMultipliers = [];

        if (rawItemMultipliers is { Count: > 0 })
        {
            HashSet<MongoId> seenIds = [];
            HashSet<string> warnedMalformed = new(StringComparer.Ordinal);
            HashSet<MongoId> warnedDuplicates = [];
            HashSet<MongoId> warnedOverlaps = [];

            foreach (var (rawKey, rawVal) in rawItemMultipliers)
            {
                string trimmedRawKey = rawKey?.Trim() ?? string.Empty;
                string entrySource = provenance.ResolveSourceFile($"itemMultipliers.{trimmedRawKey}");

                if (!TryParseMongoId(rawKey, out MongoId id))
                {
                    if (warnedMalformed.Add(rawKey ?? string.Empty))
                    {
                        logger?.Warning(
                            $"[{BoobsConstants.ModName}] Ignoring malformed MongoId '{rawKey}' in itemMultipliers ({entrySource}; expected a 24-character hex template ID).");
                    }

                    continue;
                }

                if (!seenIds.Add(id) && warnedDuplicates.Add(id))
                {
                    logger?.Warning(
                        $"[{BoobsConstants.ModName}] Duplicate MongoId '{id}' in itemMultipliers ({entrySource}); using latest value.");
                }

                if (!rawVal.HasValue)
                {
                    resolvedMultipliers.Remove(id);
                    foldedZeroExcluded.Remove(id);
                    continue;
                }

                double sanitized = SanitizeRange(
                    rawVal.Value,
                    fallback: BoobsConstants.NeutralMultiplier,
                    min: 0.0,
                    max: BoobsConstants.MaxPerItemMultiplier,
                    fieldName: $"itemMultipliers.{rawKey}",
                    sourceLookupPath: $"itemMultipliers.{trimmedRawKey}",
                    provenance: provenance,
                    logger: logger);

                if (excluded.Contains(id))
                {
                    resolvedMultipliers.Remove(id);
                    if (sanitized > 0.0 && warnedOverlaps.Add(id))
                    {
                        logger?.Warning(
                            $"[{BoobsConstants.ModName}] Item '{id}' appears in both excludedItems and itemMultipliers ({FormatConfigNumber(sanitized)}x); excludedItems wins and the multiplier is ignored.");
                    }

                    continue;
                }

                if (sanitized <= 0.0)
                {
                    resolvedMultipliers.Remove(id);
                    foldedZeroExcluded.Add(id);
                    if (included.Remove(id))
                    {
                        logger?.Warning(
                            $"[{BoobsConstants.ModName}] Item '{id}' has itemMultipliers = 0 and also appears in includedItems; exclusion wins.");
                    }
                }
                else
                {
                    foldedZeroExcluded.Remove(id);
                    resolvedMultipliers[id] = sanitized;
                }
            }
        }

        if (foldedZeroExcluded.Count > 0)
        {
            excluded.UnionWith(foldedZeroExcluded);
        }

        return (excluded.ToFrozenSet(), included.ToFrozenSet(), resolvedMultipliers.ToFrozenDictionary());
    }

    private static FrozenSet<MongoId> ResolveSpawnpointBlacklist(
        List<string?>? rawBlacklist,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        if (rawBlacklist == null)
        {
            return BoobsConstants.DefaultSpawnpointItemBlacklist;
        }

        return ParseMongoIdList(rawBlacklist, "spawnpointItemBlacklist", provenance, logger).ToFrozenSet();
    }

    private static HashSet<MongoId> ParseMongoIdList(
        List<string?>? rawList,
        string fieldName,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        HashSet<MongoId> result = [];
        if (rawList is not { Count: > 0 })
        {
            return result;
        }

        bool isBlacklist = string.Equals(fieldName, "spawnpointItemBlacklist", StringComparison.Ordinal);
        string listSource = provenance.ResolveSourceFile(fieldName);

        bool warnedNullOrEmpty = false;
        HashSet<string> warnedMalformed = new(StringComparer.Ordinal);
        HashSet<MongoId> warnedDuplicates = [];

        foreach (string? entry in rawList)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                if (!warnedNullOrEmpty)
                {
                    warnedNullOrEmpty = true;
                    string blankSrc = isBlacklist ? provenance.ResolveBlacklistBlankSource() : listSource;
                    logger?.Warning($"[{BoobsConstants.ModName}] Ignoring null or empty entry in {fieldName} ({blankSrc}).");
                }

                continue;
            }

            string entrySrc = isBlacklist
                ? provenance.ResolveBlacklistEntrySource(entry)
                : listSource;

            if (!TryParseMongoId(entry, out MongoId id))
            {
                if (warnedMalformed.Add(entry))
                {
                    logger?.Warning(
                        $"[{BoobsConstants.ModName}] Ignoring malformed MongoId '{entry}' in {fieldName} ({entrySrc}; expected a 24-character hex template ID).");
                }

                continue;
            }

            if (!result.Add(id) && warnedDuplicates.Add(id))
            {
                logger?.Warning($"[{BoobsConstants.ModName}] Duplicate MongoId '{id}' in {fieldName} ({entrySrc}); keeping single entry.");
            }
        }

        return result;
    }

    private static void LogCustomExtensionKeys(
        CustomPresetConfig custom,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        LogUnknownExtensionKeys(custom.ExtensionData, "custom", "'custom' block", provenance, logger);
        LogUnknownExtensionKeys(custom.LevelCurve?.ExtensionData, "custom.levelCurve", "'custom.levelCurve'", provenance, logger);
        if (custom.TierMultipliers != null)
        {
            LogUnknownExtensionKeys(custom.TierMultipliers.ExtensionData, "custom.tierMultipliers", "'custom.tierMultipliers'", provenance, logger);
            LogUnknownExtensionKeys(custom.TierMultipliers.Default?.ExtensionData, "custom.tierMultipliers.default", "'custom.tierMultipliers.default'", provenance, logger);
            LogUnknownExtensionKeys(custom.TierMultipliers.Shell?.ExtensionData, "custom.tierMultipliers.shell", "'custom.tierMultipliers.shell'", provenance, logger);
            LogUnknownExtensionKeys(custom.TierMultipliers.LooseItem?.ExtensionData, "custom.tierMultipliers.looseItem", "'custom.tierMultipliers.looseItem'", provenance, logger);
        }
    }

    private static void LogCustomSection3Overrides(
        BoobsConfig raw,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        if (logger == null)
        {
            return;
        }

        List<string> overrides = new(2);
        bool anyFromUser = false;
        if (raw.EnableLevelScaling.HasValue)
        {
            overrides.Add("enableLevelScaling");
            anyFromUser |= provenance.IsFromOverlay("enableLevelScaling");
        }

        if (raw.IncludeLooseAmmoSpawnpoints.HasValue)
        {
            overrides.Add("includeLooseAmmoSpawnpoints");
            anyFromUser |= provenance.IsFromOverlay("includeLooseAmmoSpawnpoints");
        }

        if (overrides.Count > 0)
        {
            string sourceFile = anyFromUser ? UserConfigFileName : BaseConfigFileName;
            logger.Warning(
                $"[{BoobsConstants.ModName}] Preset is 'Custom', but top-level Section 3 setting(s) [{string.Join(", ", overrides)}] in {sourceFile} are non-null and override matching 'custom.*' values. Set them to null in Section 3 to use your 'custom' block values.");
        }
    }

    private static void LogUnknownExtensionKeys(
        Dictionary<string, JsonElement>? extensionData,
        string scopeKey,
        string? scopeSuffix,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        if (extensionData is not { Count: > 0 } || logger == null)
        {
            return;
        }

        List<string> baseKeys = [];
        List<string> overlayKeys = [];

        foreach (string key in extensionData.Keys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            if (provenance.IsScopeKeyFromOverlay(scopeKey, key))
            {
                overlayKeys.Add(key);
            }
            else
            {
                baseKeys.Add(key);
            }
        }

        if (baseKeys.Count > 0)
        {
            string baseScopeLabel = scopeSuffix == null
                ? $"root {BaseConfigFileName}"
                : $"{BaseConfigFileName} {scopeSuffix}";
            logger.Warning(
                $"[{BoobsConstants.ModName}] Unrecognized setting(s) in {baseScopeLabel}: [{string.Join(", ", baseKeys)}]. Check spelling against schemas/config.schema.json.");
        }

        if (overlayKeys.Count > 0)
        {
            string overlayScopeLabel = scopeSuffix == null
                ? $"root {UserConfigFileName}"
                : $"{UserConfigFileName} {scopeSuffix}";
            logger.Warning(
                $"[{BoobsConstants.ModName}] Unrecognized setting(s) in {overlayScopeLabel}: [{string.Join(", ", overlayKeys)}]. Check spelling against schemas/config.schema.json.");
        }
    }

    private static void TryWriteFileUtf8NoBom(string path, string content, ISptLogger<ConfigProvider>? logger)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception ex)
        {
            logger?.Warning($"[{BoobsConstants.ModName}] Could not write '{path}': {ex.Message}");
        }
    }

    private static double SanitizeNonNegative(
        double value,
        double fallback,
        string fieldName,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        string sourceFile = provenance.ResolveSourceFile(fieldName);
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            double resolved = Math.Max(0.0, fallback);
            logger?.Warning(
                $"[{BoobsConstants.ModName}] Invalid non-finite value for '{fieldName}' in {sourceFile}; using {FormatConfigNumber(resolved)}.");
            return resolved;
        }

        if (value < 0.0)
        {
            logger?.Warning(
                $"[{BoobsConstants.ModName}] '{fieldName}' ({FormatConfigNumber(value)}) in {sourceFile} is negative and was clamped to 0.0.");
            return 0.0;
        }

        return value;
    }

    private static double SanitizeRange(
        double value,
        double fallback,
        double min,
        double max,
        string fieldName,
        string sourceLookupPath,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        string sourceFile = provenance.ResolveSourceFile(sourceLookupPath);
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            double resolved = Math.Clamp(fallback, min, max);
            logger?.Warning(
                $"[{BoobsConstants.ModName}] Invalid non-finite value for '{fieldName}' in {sourceFile}; using {FormatConfigNumber(resolved)}.");
            return resolved;
        }

        if (value < min || value > max)
        {
            double clamped = Math.Clamp(value, min, max);
            logger?.Warning(
                $"[{BoobsConstants.ModName}] '{fieldName}' ({FormatConfigNumber(value)}) in {sourceFile} is outside [{FormatConfigNumber(min)}..{FormatConfigNumber(max)}] and was clamped to {FormatConfigNumber(clamped)}.");
            return clamped;
        }

        return value;
    }

    private static string FormatConfigNumber(double value) =>
        value.ToString("0.0###", CultureInfo.InvariantCulture);

    private sealed class ConfigOverlayProvenance
    {
        public static readonly ConfigOverlayProvenance Empty = new();

        private readonly HashSet<string> _exactFieldPaths = new(StringComparer.Ordinal);
        private readonly HashSet<string> _caseInsensitiveMapPaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<string>> _scopeKeys = new(StringComparer.Ordinal);
        private readonly HashSet<string> _blacklistEntries = new(StringComparer.OrdinalIgnoreCase);
        private bool _blacklistHasBlank;

        public bool IsEmpty =>
            _exactFieldPaths.Count == 0
            && _caseInsensitiveMapPaths.Count == 0
            && _scopeKeys.Count == 0
            && _blacklistEntries.Count == 0
            && !_blacklistHasBlank;

        public static ConfigOverlayProvenance FromUserObject(JsonObject userObj)
        {
            ConfigOverlayProvenance prov = new();
            prov.WalkObject(userObj, scopePrefix: "root", fieldPrefix: string.Empty, caseInsensitiveChildren: false);
            return prov;
        }

        public bool IsFromOverlay(string fieldPath) =>
            _exactFieldPaths.Contains(fieldPath) || _caseInsensitiveMapPaths.Contains(fieldPath);

        public string ResolveSourceFile(string fieldPath) =>
            IsFromOverlay(fieldPath) ? UserConfigFileName : BaseConfigFileName;

        public bool IsScopeKeyFromOverlay(string scopeKey, string propertyName) =>
            _scopeKeys.TryGetValue(scopeKey, out HashSet<string>? keys) && keys.Contains(propertyName);

        public string ResolveBlacklistEntrySource(string rawEntry) =>
            _blacklistEntries.Contains(rawEntry.Trim()) ? UserConfigFileName : BaseConfigFileName;

        public string ResolveBlacklistBlankSource() =>
            _blacklistHasBlank ? UserConfigFileName : BaseConfigFileName;

        private void WalkObject(
            JsonObject obj,
            string scopePrefix,
            string fieldPrefix,
            bool caseInsensitiveChildren)
        {
            if (!_scopeKeys.TryGetValue(scopePrefix, out HashSet<string>? keysAtScope))
            {
                keysAtScope = new HashSet<string>(StringComparer.Ordinal);
                _scopeKeys[scopePrefix] = keysAtScope;
            }

            foreach (var (key, node) in obj)
            {
                keysAtScope.Add(key);
                string normalizedLeaf = caseInsensitiveChildren ? key.Trim() : key;
                string dotted = string.IsNullOrEmpty(fieldPrefix)
                    ? normalizedLeaf
                    : $"{fieldPrefix}.{normalizedLeaf}";

                if (caseInsensitiveChildren)
                {
                    _caseInsensitiveMapPaths.Add(dotted);
                }
                else
                {
                    _exactFieldPaths.Add(dotted);
                }

                if (string.IsNullOrEmpty(fieldPrefix)
                    && string.Equals(key, "spawnpointItemBlacklist", StringComparison.Ordinal)
                    && node is JsonArray blacklistArr)
                {
                    foreach (JsonNode? item in blacklistArr)
                    {
                        if (item is JsonValue v
                            && v.GetValueKind() == JsonValueKind.String
                            && v.TryGetValue<string>(out string? str))
                        {
                            if (string.IsNullOrWhiteSpace(str))
                            {
                                _blacklistHasBlank = true;
                            }
                            else
                            {
                                _blacklistEntries.Add(str.Trim());
                            }
                        }
                        else if (item is null)
                        {
                            _blacklistHasBlank = true;
                        }
                    }

                    continue;
                }

                if (node is JsonObject childObj)
                {
                    bool childMap = IsCaseInsensitiveOverrideMap(key);
                    WalkObject(childObj, scopePrefix: dotted, fieldPrefix: dotted, caseInsensitiveChildren: childMap);
                }
            }
        }
    }
}
