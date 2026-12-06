using System.Collections.Frozen;
using System.Globalization;
using System.Reflection;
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

    private const string DefaultUserConfigTemplate = """
        {
          // Personal BOOBS overrides (this file is never overwritten by mod updates).
          // Uncomment any setting below to override config.jsonc, then restart the SPT server.
          //
          // Presets: "Classic" (v3.2.1 flat) | "Hardcore" | "Balanced" (default) | "Abundant" | "Custom"
          // "preset": "Hardcore",
          // "spawnChanceMultiplier": 1.0,
          // "enableGrenades": true,
          // "enableUglShells": true,
          // "enableFlares": true,
          // "includeLooseAmmoSpawnpoints": false,
          // "mapMultipliers": { "reserve": 1.25 },
          // "caliberMultipliers": { "5_45x39": 1.2 },
          // "excludedItems": []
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
        string defaultText = ReadEmbeddedDefaultConfig();

        (string baseText, BoobsConfig baseConfig) = LoadBaseConfig(configPath, defaultText, logger);
        BoobsConfig effectiveConfig;
        if (!File.Exists(userConfigPath))
        {
            TryWriteFileUtf8NoBom(userConfigPath, DefaultUserConfigTemplate + Environment.NewLine, logger);
            effectiveConfig = baseConfig;
        }
        else
        {
            effectiveConfig = TryApplyUserOverrides(baseText, baseConfig, userConfigPath, logger);
        }

        return Resolve(effectiveConfig, logger);
    }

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

    private static BoobsConfig TryApplyUserOverrides(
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
            return baseConfig;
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
            return baseConfig;
        }

        if (userNode is not JsonObject userObj)
        {
            logger?.Warning(
                $"[{BoobsConstants.ModName}] Invalid root value in {UserConfigFileName} (expected a JSON object); leaving files untouched and using {BaseConfigFileName}.");
            return baseConfig;
        }

        if (userObj.Count == 0)
        {
            return baseConfig;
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
                return baseConfig;
            }
        }

        if (userObj.TryGetPropertyValue("preset", out JsonNode? userPresetNode)
            && (userPresetNode is not JsonValue presetVal || presetVal.GetValueKind() != JsonValueKind.String))
        {
            string presetDesc = userPresetNode?.ToJsonString() ?? "null";
            logger?.Warning(
                $"[{BoobsConstants.ModName}] Invalid preset value ({presetDesc}, expected string) in {UserConfigFileName}; leaving files untouched and using {BaseConfigFileName}.");
            return baseConfig;
        }

        if (JsonNode.Parse(baseText, nodeOptions: null, JsoncDocumentOptions) is not JsonObject baseObj)
        {
            return baseConfig;
        }

        MergeJsonObject(baseObj, userObj, caseInsensitiveKeys: false);

        try
        {
            BoobsConfig? merged = baseObj.Deserialize<BoobsConfig>(JsoncOptions);
            if (merged == null)
            {
                logger?.Warning(
                    $"[{BoobsConstants.ModName}] Failed deserializing merged {UserConfigFileName}; leaving files untouched and using {BaseConfigFileName}.");
                return baseConfig;
            }

            logger?.Info($"[{BoobsConstants.ModName}] Applied user overrides from {UserConfigFileName}.");
            return merged;
        }
        catch (Exception ex)
        {
            logger?.Warning(
                $"[{BoobsConstants.ModName}] Invalid setting value or type in {UserConfigFileName} ({ex.Message}); leaving files untouched and using {BaseConfigFileName}.");
            return baseConfig;
        }
    }

    internal static void MergeJsonObject(JsonObject target, JsonObject overlay, bool caseInsensitiveKeys = false)
    {
        HashSet<string>? existingKeys = caseInsensitiveKeys
            ? target.Select(static kv => kv.Key).ToHashSet(StringComparer.Ordinal)
            : null;

        foreach (KeyValuePair<string, JsonNode?> kvp in overlay)
        {
            if (kvp.Value is JsonObject overlayChild && target[kvp.Key] is JsonObject targetChild)
            {
                bool childCaseInsensitive = IsCaseInsensitiveOverrideMap(kvp.Key);
                MergeJsonObject(targetChild, overlayChild, childCaseInsensitive);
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

    private static bool IsCaseInsensitiveOverrideMap(string propertyName) =>
        propertyName is "mapMultipliers" or "caliberMultipliers" or "itemMultipliers" or "caliberWeights";

    private static BoobsConfig DeserializeDefault(string defaultText) =>
        JsonSerializer.Deserialize<BoobsConfig>(defaultText, JsoncOptions)
        ?? new BoobsConfig();

    public static ResolvedSettings Resolve(BoobsConfig raw, ISptLogger<ConfigProvider>? logger = null)
    {
        LogUnknownExtensionKeys(raw.ExtensionData, "root config.jsonc", logger);
        if (raw.Custom != null)
        {
            LogCustomExtensionKeys(raw.Custom, logger);
        }

        PresetName preset = ParsePreset(raw.Preset, logger);
        PresetDefinition baseDef = BoobsConstants.GetPresetDefinition(preset);
        CustomPresetConfig? custom = preset == PresetName.Custom ? (raw.Custom ?? new CustomPresetConfig()) : null;

        if (preset == PresetName.Custom)
        {
            LogCustomSection3Overrides(raw, logger);
        }

        double baseSpawnChance = custom?.BaseSpawnChanceMultiplier.HasValue == true
            ? SanitizeNonNegative(
                custom.BaseSpawnChanceMultiplier.Value,
                baseDef.BaseSpawnChanceMultiplier,
                "custom.baseSpawnChanceMultiplier",
                logger)
            : baseDef.BaseSpawnChanceMultiplier;

        double spawnChanceMult = SanitizeNonNegative(
            raw.SpawnChanceMultiplier,
            BoobsConstants.DefaultSpawnChanceMultiplier,
            "spawnChanceMultiplier",
            logger);

        bool enableLevelScaling = raw.EnableLevelScaling ?? custom?.EnableLevelScaling ?? baseDef.EnableLevelScaling;
        bool includeLooseAmmo = raw.IncludeLooseAmmoSpawnpoints ?? custom?.IncludeLooseAmmoSpawnpoints ?? baseDef.IncludeLooseAmmoSpawnpoints;
        LevelCurveSettings levelCurve = ResolveLevelCurve(custom?.LevelCurve, baseDef.LevelCurve, logger);

        double defaultModdedCaliberWeight = custom?.DefaultModdedCaliberWeight.HasValue == true
            ? SanitizeNonNegative(
                custom.DefaultModdedCaliberWeight.Value,
                baseDef.DefaultModdedCaliberWeight,
                "custom.defaultModdedCaliberWeight",
                logger)
            : baseDef.DefaultModdedCaliberWeight;

        FrozenDictionary<string, double> caliberWeights = ResolveCaliberWeights(
            custom?.CaliberWeights,
            baseDef.CaliberWeights,
            logger);

        TierMultipliersSettings tierMultipliers = ResolveTierMultipliers(
            custom?.TierMultipliers,
            baseDef.TierMultipliers,
            logger);

        FrozenDictionary<string, double> mapMultipliers = ResolveNamedMultipliers(
            raw.MapMultipliers,
            "mapMultipliers",
            logger);

        FrozenDictionary<string, double> caliberMultipliers = ResolveNamedMultipliers(
            raw.CaliberMultipliers,
            "caliberMultipliers",
            logger);

        var (excludedItems, includedItems, itemMultipliers) = ResolvePerItemOverrides(
            raw.ExcludedItems,
            raw.IncludedItems,
            raw.ItemMultipliers,
            logger);

        FrozenSet<MongoId> spawnpointBlacklist = ResolveSpawnpointBlacklist(
            raw.SpawnpointItemBlacklist,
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

    private static PresetName ParsePreset(string? rawPreset, ISptLogger<ConfigProvider>? logger)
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

        logger?.Warning($"[{BoobsConstants.ModName}] Unknown preset '{rawPreset}' in {BaseConfigFileName}; falling back to 'Balanced'.");
        return PresetName.Balanced;
    }

    private static LevelCurveSettings ResolveLevelCurve(
        LevelCurveDto? dto,
        LevelCurveSettings fallback,
        ISptLogger<ConfigProvider>? logger)
    {
        if (dto == null)
        {
            return fallback;
        }

        int minL = Math.Max(BoobsConstants.MinPlayerLevel, dto.MinLevel ?? fallback.MinLevel);
        if (dto.MinLevel.HasValue && dto.MinLevel.Value < BoobsConstants.MinPlayerLevel)
        {
            logger?.Warning(
                $"[{BoobsConstants.ModName}] 'custom.levelCurve.minLevel' ({dto.MinLevel.Value.ToString(CultureInfo.InvariantCulture)}) is below {BoobsConstants.MinPlayerLevel} and was clamped to {minL.ToString(CultureInfo.InvariantCulture)}.");
        }

        int fullL = Math.Max(minL, dto.FullLevel ?? fallback.FullLevel);
        if (dto.FullLevel.HasValue && dto.FullLevel.Value < minL)
        {
            logger?.Warning(
                $"[{BoobsConstants.ModName}] 'custom.levelCurve.fullLevel' ({dto.FullLevel.Value.ToString(CultureInfo.InvariantCulture)}) is below minLevel ({minL.ToString(CultureInfo.InvariantCulture)}) and was clamped to {fullL.ToString(CultureInfo.InvariantCulture)}.");
        }

        int maxL = Math.Max(fullL, dto.MaxLevel ?? fallback.MaxLevel);
        if (dto.MaxLevel.HasValue && dto.MaxLevel.Value < fullL)
        {
            logger?.Warning(
                $"[{BoobsConstants.ModName}] 'custom.levelCurve.maxLevel' ({dto.MaxLevel.Value.ToString(CultureInfo.InvariantCulture)}) is below fullLevel ({fullL.ToString(CultureInfo.InvariantCulture)}) and was clamped to {maxL.ToString(CultureInfo.InvariantCulture)}.");
        }

        return new LevelCurveSettings(
            MinLevel: minL,
            FullLevel: fullL,
            MaxLevel: maxL,
            PenMediumAtMin: SanitizeNonNegative(dto.PenMediumAtMin ?? fallback.PenMediumAtMin, fallback.PenMediumAtMin, "custom.levelCurve.penMediumAtMin", logger),
            PenHighAtMin: SanitizeNonNegative(dto.PenHighAtMin ?? fallback.PenHighAtMin, fallback.PenHighAtMin, "custom.levelCurve.penHighAtMin", logger),
            PenVeryHighAtMin: SanitizeNonNegative(dto.PenVeryHighAtMin ?? fallback.PenVeryHighAtMin, fallback.PenVeryHighAtMin, "custom.levelCurve.penVeryHighAtMin", logger),
            HighLooseAtMin: SanitizeNonNegative(dto.HighLooseAtMin ?? fallback.HighLooseAtMin, fallback.HighLooseAtMin, "custom.levelCurve.highLooseAtMin", logger),
            HighTierAtMax: SanitizeNonNegative(dto.HighTierAtMax ?? fallback.HighTierAtMax, fallback.HighTierAtMax, "custom.levelCurve.highTierAtMax", logger));
    }

    private static FrozenDictionary<string, double> ResolveCaliberWeights(
        Dictionary<string, double?>? rawWeights,
        FrozenDictionary<string, double> fallback,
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
                logger?.Warning($"[{BoobsConstants.ModName}] Ignoring blank key in custom.caliberWeights.");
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
                logger);
        }

        return resolved.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static TierMultipliersSettings ResolveTierMultipliers(
        TierMultipliersDto? dto,
        TierMultipliersSettings fallback,
        ISptLogger<ConfigProvider>? logger)
    {
        if (dto == null)
        {
            return fallback;
        }

        DefaultTierMultipliers defTiers = dto.Default == null
            ? fallback.Default
            : new DefaultTierMultipliers(
                Crap: SanitizeNonNegative(dto.Default.Crap ?? fallback.Default.Crap, fallback.Default.Crap, "custom.tierMultipliers.default.Crap", logger),
                FleshMedium: SanitizeNonNegative(dto.Default.FleshMedium ?? fallback.Default.FleshMedium, fallback.Default.FleshMedium, "custom.tierMultipliers.default.FleshMedium", logger),
                FleshHigh: SanitizeNonNegative(dto.Default.FleshHigh ?? fallback.Default.FleshHigh, fallback.Default.FleshHigh, "custom.tierMultipliers.default.FleshHigh", logger),
                PenMedium: SanitizeNonNegative(dto.Default.PenMedium ?? fallback.Default.PenMedium, fallback.Default.PenMedium, "custom.tierMultipliers.default.PenMedium", logger),
                PenHigh: SanitizeNonNegative(dto.Default.PenHigh ?? fallback.Default.PenHigh, fallback.Default.PenHigh, "custom.tierMultipliers.default.PenHigh", logger),
                PenVeryHigh: SanitizeNonNegative(dto.Default.PenVeryHigh ?? fallback.Default.PenVeryHigh, fallback.Default.PenVeryHigh, "custom.tierMultipliers.default.PenVeryHigh", logger));

        ShellTierMultipliers shellTiers = dto.Shell == null
            ? fallback.Shell
            : new ShellTierMultipliers(
                Crap: SanitizeNonNegative(dto.Shell.Crap ?? fallback.Shell.Crap, fallback.Shell.Crap, "custom.tierMultipliers.shell.Crap", logger),
                PenMedium: SanitizeNonNegative(dto.Shell.PenMedium ?? fallback.Shell.PenMedium, fallback.Shell.PenMedium, "custom.tierMultipliers.shell.PenMedium", logger),
                FleshMedium: SanitizeNonNegative(dto.Shell.FleshMedium ?? fallback.Shell.FleshMedium, fallback.Shell.FleshMedium, "custom.tierMultipliers.shell.FleshMedium", logger),
                FleshHigh: SanitizeNonNegative(dto.Shell.FleshHigh ?? fallback.Shell.FleshHigh, fallback.Shell.FleshHigh, "custom.tierMultipliers.shell.FleshHigh", logger),
                PenHigh: SanitizeNonNegative(dto.Shell.PenHigh ?? fallback.Shell.PenHigh, fallback.Shell.PenHigh, "custom.tierMultipliers.shell.PenHigh", logger),
                Util: SanitizeNonNegative(dto.Shell.Util ?? fallback.Shell.Util, fallback.Shell.Util, "custom.tierMultipliers.shell.Util", logger));

        LooseItemTierMultipliers looseTiers = dto.LooseItem == null
            ? fallback.LooseItem
            : new LooseItemTierMultipliers(
                Low: SanitizeNonNegative(dto.LooseItem.Low ?? fallback.LooseItem.Low, fallback.LooseItem.Low, "custom.tierMultipliers.looseItem.Low", logger),
                Medium: SanitizeNonNegative(dto.LooseItem.Medium ?? fallback.LooseItem.Medium, fallback.LooseItem.Medium, "custom.tierMultipliers.looseItem.Medium", logger),
                High: SanitizeNonNegative(dto.LooseItem.High ?? fallback.LooseItem.High, fallback.LooseItem.High, "custom.tierMultipliers.looseItem.High", logger));

        return new TierMultipliersSettings(defTiers, shellTiers, looseTiers);
    }

    private static FrozenDictionary<string, double> ResolveNamedMultipliers(
        Dictionary<string, double?>? raw,
        string fieldLabel,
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
                logger?.Warning($"[{BoobsConstants.ModName}] Ignoring blank key in {fieldLabel}.");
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
            ISptLogger<ConfigProvider>? logger)
    {
        HashSet<MongoId> excluded = ParseMongoIdList(rawExcluded, "excludedItems", logger);
        HashSet<MongoId> included = ParseMongoIdList(rawIncluded, "includedItems", logger);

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
                if (!TryParseMongoId(rawKey, out MongoId id))
                {
                    if (warnedMalformed.Add(rawKey ?? string.Empty))
                    {
                        logger?.Warning(
                            $"[{BoobsConstants.ModName}] Ignoring malformed MongoId '{rawKey}' in itemMultipliers (expected a 24-character hex template ID).");
                    }

                    continue;
                }

                if (!seenIds.Add(id) && warnedDuplicates.Add(id))
                {
                    logger?.Warning(
                        $"[{BoobsConstants.ModName}] Duplicate MongoId '{id}' in itemMultipliers; using latest value.");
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
        ISptLogger<ConfigProvider>? logger)
    {
        if (rawBlacklist == null)
        {
            return BoobsConstants.DefaultSpawnpointItemBlacklist;
        }

        return ParseMongoIdList(rawBlacklist, "spawnpointItemBlacklist", logger).ToFrozenSet();
    }

    private static HashSet<MongoId> ParseMongoIdList(
        List<string?>? rawList,
        string fieldName,
        ISptLogger<ConfigProvider>? logger)
    {
        HashSet<MongoId> result = [];
        if (rawList is not { Count: > 0 })
        {
            return result;
        }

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
                    logger?.Warning($"[{BoobsConstants.ModName}] Ignoring null or empty entry in {fieldName}.");
                }

                continue;
            }

            if (!TryParseMongoId(entry, out MongoId id))
            {
                if (warnedMalformed.Add(entry))
                {
                    logger?.Warning(
                        $"[{BoobsConstants.ModName}] Ignoring malformed MongoId '{entry}' in {fieldName} (expected a 24-character hex template ID).");
                }

                continue;
            }

            if (!result.Add(id) && warnedDuplicates.Add(id))
            {
                logger?.Warning($"[{BoobsConstants.ModName}] Duplicate MongoId '{id}' in {fieldName}; keeping single entry.");
            }
        }

        return result;
    }

    private static void LogCustomExtensionKeys(CustomPresetConfig custom, ISptLogger<ConfigProvider>? logger)
    {
        LogUnknownExtensionKeys(custom.ExtensionData, "config.jsonc 'custom' block", logger);
        LogUnknownExtensionKeys(custom.LevelCurve?.ExtensionData, "config.jsonc 'custom.levelCurve'", logger);
        if (custom.TierMultipliers != null)
        {
            LogUnknownExtensionKeys(custom.TierMultipliers.ExtensionData, "config.jsonc 'custom.tierMultipliers'", logger);
            LogUnknownExtensionKeys(custom.TierMultipliers.Default?.ExtensionData, "config.jsonc 'custom.tierMultipliers.default'", logger);
            LogUnknownExtensionKeys(custom.TierMultipliers.Shell?.ExtensionData, "config.jsonc 'custom.tierMultipliers.shell'", logger);
            LogUnknownExtensionKeys(custom.TierMultipliers.LooseItem?.ExtensionData, "config.jsonc 'custom.tierMultipliers.looseItem'", logger);
        }
    }

    private static void LogCustomSection3Overrides(BoobsConfig raw, ISptLogger<ConfigProvider>? logger)
    {
        if (logger == null)
        {
            return;
        }

        List<string> overrides = new(2);
        if (raw.EnableLevelScaling.HasValue) overrides.Add("enableLevelScaling");
        if (raw.IncludeLooseAmmoSpawnpoints.HasValue) overrides.Add("includeLooseAmmoSpawnpoints");

        if (overrides.Count > 0)
        {
            logger.Warning(
                $"[{BoobsConstants.ModName}] Preset is 'Custom', but top-level Section 3 setting(s) [{string.Join(", ", overrides)}] are non-null and override matching 'custom.*' values. Set them to null in Section 3 to use your 'custom' block values.");
        }
    }

    private static void LogUnknownExtensionKeys(
        Dictionary<string, JsonElement>? extensionData,
        string scopeLabel,
        ISptLogger<ConfigProvider>? logger)
    {
        if (extensionData is not { Count: > 0 } || logger == null)
        {
            return;
        }

        string keysJoined = string.Join(", ", extensionData.Keys.OrderBy(static k => k, StringComparer.Ordinal));
        logger.Warning(
            $"[{BoobsConstants.ModName}] Unrecognized setting(s) in {scopeLabel}: [{keysJoined}]. Check spelling against schemas/config.schema.json.");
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
        ISptLogger<ConfigProvider>? logger)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            double resolved = Math.Max(0.0, fallback);
            logger?.Warning(
                $"[{BoobsConstants.ModName}] Invalid non-finite value for '{fieldName}' in {BaseConfigFileName}; using {FormatConfigNumber(resolved)}.");
            return resolved;
        }

        if (value < 0.0)
        {
            logger?.Warning(
                $"[{BoobsConstants.ModName}] '{fieldName}' ({FormatConfigNumber(value)}) in {BaseConfigFileName} is negative and was clamped to 0.0.");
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
        ISptLogger<ConfigProvider>? logger)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            double resolved = Math.Clamp(fallback, min, max);
            logger?.Warning(
                $"[{BoobsConstants.ModName}] Invalid non-finite value for '{fieldName}' in {BaseConfigFileName}; using {FormatConfigNumber(resolved)}.");
            return resolved;
        }

        if (value < min || value > max)
        {
            double clamped = Math.Clamp(value, min, max);
            logger?.Warning(
                $"[{BoobsConstants.ModName}] '{fieldName}' ({FormatConfigNumber(value)}) in {BaseConfigFileName} is outside [{FormatConfigNumber(min)}..{FormatConfigNumber(max)}] and was clamped to {FormatConfigNumber(clamped)}.");
            return clamped;
        }

        return value;
    }

    private static string FormatConfigNumber(double value) =>
        value.ToString("0.0###", CultureInfo.InvariantCulture);
}
