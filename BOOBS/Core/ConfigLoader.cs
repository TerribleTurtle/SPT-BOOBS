using System.Collections.Frozen;
using System.Collections.Immutable;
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
          "$schema": "./schemas/config.user.schema.json",

          // Personal BOOBS overrides (this file is never overwritten by mod updates).
          // Uncomment any setting below to override config.jsonc, then restart the SPT server.
          //
          // Presets: "Classic" (v3.2.1 static parity; scales if enableLevelScaling: true) | "Hardcore" | "Balanced" (default) | "Abundant" | "Custom"
          // "enabled": true,
          // "preset": "Hardcore",
          // "spawnChanceMultiplier": 1.0,
          // "enableGrenades": true,
          // "enableUglShells": true,
          // "enableFlares": true,
          // "enableAutoDiscovery": true,
          // "debugLogs": false,
          // "enableLevelScaling": true,
          // "includeLooseAmmoSpawnpoints": false,
          //
          // Map slugs: "factory" covers day + night unless overridden by "factory_day"/"factory_night" ("labs" == "laboratory").
          // "mapMultipliers": { "factory": 1.15, "reserve": 1.25 },
          //
          // Caliber/category keys: use "UGL" for 40mm launcher shells and "12x70"/"20x70"/"23x75" for shotgun shells.
          // "caliberMultipliers": { "5_45x39": 1.2 },
          // "itemMultipliers": {},
          // "excludedItems": [],
          // "includedItems": [],
          //
          // Appends onto the 4 built-in key/keycard/container protections (set to null to clear completely).
          // "spawnpointItemBlacklist": []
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

        if (File.Exists(legacyConfigPath))
        {
            logger?.Info(
                $"[{BoobsConstants.ModName}] Legacy {LegacyConfigFileName} detected alongside {BaseConfigFileName}; BOOBS v4.0.0+ reads {BaseConfigFileName} and {UserConfigFileName} ({LegacyConfigFileName} is ignored and can be safely deleted).");
        }

        (JsonObject baseObj, BoobsConfig baseConfig) = LoadBaseConfig(configPath, logger);
        BoobsConfig effectiveConfig;
        ConfigOverlayProvenance provenance = ConfigOverlayProvenance.Empty;
        if (!File.Exists(userConfigPath))
        {
            string userTemplateText = DefaultUserConfigTemplate.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
            TryWriteFileUtf8NoBom(userConfigPath, userTemplateText, logger);
            effectiveConfig = baseConfig;
        }
        else
        {
            (effectiveConfig, provenance) = TryApplyUserOverrides(baseObj, baseConfig, userConfigPath, logger);
        }

        ResolvedSettings resolved = ResolveCore(effectiveConfig, provenance, logger);
        if (!provenance.IsEmpty)
        {
            ProvenanceBySettings.AddOrUpdate(resolved, provenance);
        }

        return resolved;
    }

    internal static bool IsSettingFromUserOverlay(ResolvedSettings settings, string fieldPath) =>
        ProvenanceBySettings.TryGetValue(settings, out ConfigOverlayProvenance? prov)
        && prov.IsFromOverlay(fieldPath);

    internal static string GetSettingSourceFile(ResolvedSettings settings, string fieldPath) =>
        IsSettingFromUserOverlay(settings, fieldPath)
            ? UserConfigFileName
            : BaseConfigFileName;

    internal static string GetMapMultiplierSourceFile(ResolvedSettings settings, string mapKey) =>
        GetSettingSourceFile(settings, $"mapMultipliers.{mapKey.Trim()}");

    internal static string GetCaliberMultiplierSourceFile(ResolvedSettings settings, string caliberKey) =>
        GetSettingSourceFile(settings, $"caliberMultipliers.{caliberKey.Trim()}");

    private static (JsonObject BaseObj, BoobsConfig BaseConfig) LoadBaseConfig(
        string configPath,
        ISptLogger<ConfigProvider>? logger)
    {
        if (!File.Exists(configPath))
        {
            (JsonObject defaultObj, BoobsConfig defaultConfig) = LoadEmbeddedDefaultBase(out string defaultText);
            TryWriteFileUtf8NoBom(configPath, defaultText, logger);
            return (defaultObj, defaultConfig);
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
            return LoadEmbeddedDefaultBase(out _);
        }

        JsonObject parsedObj;
        try
        {
            if (JsonNode.Parse(existingText, nodeOptions: null, JsoncDocumentOptions) is not JsonObject obj)
            {
                throw new JsonException("Expected a JSON object at config root.");
            }

            parsedObj = obj;
        }
        catch (Exception ex)
        {
            logger?.Warning(
                $"[{BoobsConstants.ModName}] Malformed or invalid {BaseConfigFileName} ({FormatJsonParseError(ex)}); leaving file untouched and using default Balanced settings.");
            return LoadEmbeddedDefaultBase(out _);
        }

        if (!parsedObj.TryGetPropertyValue("configVersion", out JsonNode? verNode)
            || !IsJsonInt32(verNode, out int verInt)
            || verInt != BoobsConstants.CurrentConfigVersion)
        {
            string verDesc = verNode is null
                ? (parsedObj.ContainsKey("configVersion") ? "null" : "missing")
                : FormatJsonNodePreview(verNode);
            logger?.Warning(
                $"[{BoobsConstants.ModName}] Unsupported or missing configVersion ({verDesc}, expected {BoobsConstants.CurrentConfigVersion}) in {BaseConfigFileName}; leaving file untouched and using default Balanced settings. Delete or rename {BaseConfigFileName} and restart the server to generate a fresh v{BoobsConstants.CurrentConfigVersion} file.");
            return LoadEmbeddedDefaultBase(out _);
        }

        JsonObject baseObj = SanitizeConfigObject(
            parsedObj,
            scopeKey: "root",
            fieldPrefix: string.Empty,
            sourceFileName: BaseConfigFileName,
            fallbackLabel: "default value",
            logger: logger);

        try
        {
            BoobsConfig? parsed = baseObj.Deserialize<BoobsConfig>(JsoncOptions);
            if (parsed == null)
            {
                logger?.Warning(
                    $"[{BoobsConstants.ModName}] Malformed or invalid {BaseConfigFileName} (deserialized to null); leaving file untouched and using default Balanced settings.");
                return LoadEmbeddedDefaultBase(out _);
            }

            return (baseObj, parsed);
        }
        catch (Exception ex)
        {
            logger?.Warning(
                $"[{BoobsConstants.ModName}] Malformed or invalid {BaseConfigFileName} ({FormatJsonParseError(ex)}); leaving file untouched and using default Balanced settings.");
            return LoadEmbeddedDefaultBase(out _);
        }
    }

    private static (JsonObject BaseObj, BoobsConfig BaseConfig) LoadEmbeddedDefaultBase(out string defaultText)
    {
        defaultText = ReadEmbeddedDefaultConfig();
        JsonObject defaultObj = JsonNode.Parse(defaultText, nodeOptions: null, JsoncDocumentOptions) as JsonObject ?? [];
        BoobsConfig defaultConfig = defaultObj.Deserialize<BoobsConfig>(JsoncOptions) ?? new BoobsConfig();
        return (defaultObj, defaultConfig);
    }

    private static (BoobsConfig Config, ConfigOverlayProvenance Provenance) TryApplyUserOverrides(
        JsonObject baseObj,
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
                $"[{BoobsConstants.ModName}] Malformed or invalid {UserConfigFileName} ({FormatJsonParseError(ex)}); leaving files untouched and using {BaseConfigFileName}.");
            return (baseConfig, ConfigOverlayProvenance.Empty);
        }

        if (userNode is not JsonObject userObj)
        {
            logger?.Warning(
                $"[{BoobsConstants.ModName}] Invalid root value in {UserConfigFileName} (expected a JSON object); leaving files untouched and using {BaseConfigFileName}.");
            return (baseConfig, ConfigOverlayProvenance.Empty);
        }

        if (userObj.TryGetPropertyValue("configVersion", out JsonNode? userVerNode))
        {
            if (!IsJsonInt32(userVerNode, out int verInt) || verInt != BoobsConstants.CurrentConfigVersion)
            {
                string verDesc = FormatJsonNodePreview(userVerNode);
                logger?.Warning(
                    $"[{BoobsConstants.ModName}] Unsupported or invalid configVersion ({verDesc}, expected {BoobsConstants.CurrentConfigVersion}) in {UserConfigFileName}; leaving files untouched and using {BaseConfigFileName}.");
                return (baseConfig, ConfigOverlayProvenance.Empty);
            }
        }

        if (!HasAnyEffectiveOverride(userObj))
        {
            return (baseConfig, ConfigOverlayProvenance.Empty);
        }

        JsonObject sanitizedUserObj = SanitizeConfigObject(
            userObj,
            scopeKey: "root",
            fieldPrefix: string.Empty,
            sourceFileName: UserConfigFileName,
            fallbackLabel: $"{BaseConfigFileName} value",
            logger: logger);
        if (!HasAnyEffectiveOverride(sanitizedUserObj))
        {
            return (baseConfig, ConfigOverlayProvenance.Empty);
        }

        ConfigOverlayProvenance provenance = ConfigOverlayProvenance.FromUserObject(sanitizedUserObj);
        MergeJsonObject(baseObj, sanitizedUserObj, caseInsensitiveKeys: false);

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
        bool isRoot = true,
        bool canonicalizeMapSlugs = false)
    {
        HashSet<string>? existingKeys = caseInsensitiveKeys
            ? target.Select(static kv => kv.Key).ToHashSet(StringComparer.Ordinal)
            : null;

        foreach (KeyValuePair<string, JsonNode?> kvp in overlay)
        {
            if (isRoot && string.Equals(kvp.Key, "$schema", StringComparison.Ordinal))
            {
                continue;
            }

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

            if (kvp.Value is JsonObject overlayChild)
            {
                bool childCaseInsensitive = IsCaseInsensitiveOverrideMap(kvp.Key);
                bool childCanonicalizeMapSlugs = isRoot && string.Equals(kvp.Key, "mapMultipliers", StringComparison.Ordinal);

                if (target[kvp.Key] is not JsonObject targetChild)
                {
                    if (!target.TryGetPropertyValue(kvp.Key, out JsonNode? existingNode) || existingNode is null)
                    {
                        targetChild = [];
                        target[kvp.Key] = targetChild;
                    }
                    else
                    {
                        target[kvp.Key] = overlayChild.DeepClone();
                        continue;
                    }
                }

                MergeJsonObject(targetChild, overlayChild, childCaseInsensitive, isRoot: false, childCanonicalizeMapSlugs);
                continue;
            }

            if (existingKeys != null)
            {
                string trimmedOverlayKey = kvp.Key.Trim();
                string overlayCanonical = canonicalizeMapSlugs
                    ? MapSlugResolver.CanonicalizeMapSlug(trimmedOverlayKey)
                    : trimmedOverlayKey;

                List<string>? matches = null;
                foreach (string existing in existingKeys)
                {
                    string existingComparable = canonicalizeMapSlugs
                        ? MapSlugResolver.CanonicalizeMapSlug(existing)
                        : existing.Trim();

                    if (string.Equals(existingComparable, overlayCanonical, StringComparison.OrdinalIgnoreCase))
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
            foreach (MongoId defaultId in BoobsConstants.DefaultSpawnpointItemBlacklist)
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
        else if (raw.Custom != null && provenance.IsFromOverlay("custom"))
        {
            logger?.Warning(
                $"[{BoobsConstants.ModName}] 'custom' block in {UserConfigFileName} is ignored because active preset is '{preset}' (set \"preset\": \"Custom\" to activate 'custom.*' settings).");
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
            logger,
            canonicalizeMapSlugs: true);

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
        if (trimmed.Length > 0
            && !char.IsAsciiDigit(trimmed[0])
            && trimmed[0] is not ('+' or '-')
            && !trimmed.Contains(',', StringComparison.Ordinal)
            && Enum.TryParse(trimmed, ignoreCase: true, out PresetName parsedPreset)
            && Enum.IsDefined(parsedPreset))
        {
            return parsedPreset;
        }

        string sourceFile = provenance.ResolveSourceFile("preset");
        string? suggestion = SuggestClosestKey(trimmed, ValidPresetNames);
        string didYouMean = suggestion != null ? $" (did you mean '{suggestion}'?)" : string.Empty;
        logger?.Warning(
            $"[{BoobsConstants.ModName}] Unknown preset '{rawPreset}' in {sourceFile}{didYouMean}; falling back to 'Balanced'. Valid presets: Classic, Hardcore, Balanced, Abundant, Custom.");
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
        ISptLogger<ConfigProvider>? logger,
        bool canonicalizeMapSlugs = false)
    {
        Dictionary<string, double> resolved = new(StringComparer.OrdinalIgnoreCase);
        if (raw is not { Count: > 0 })
        {
            return resolved.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        }

        Dictionary<string, string>? storedKeyByCanonical = canonicalizeMapSlugs
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : null;

        foreach (var (rawKey, rawVal) in raw)
        {
            if (string.IsNullOrWhiteSpace(rawKey))
            {
                string blankSrc = provenance.ResolveSourceFile($"{fieldLabel}.");
                logger?.Warning($"[{BoobsConstants.ModName}] Ignoring blank key in {fieldLabel} ({blankSrc}).");
                continue;
            }

            string key = rawKey.Trim();
            string? canonicalKey = canonicalizeMapSlugs
                ? MapSlugResolver.CanonicalizeMapSlug(key)
                : null;

            if (storedKeyByCanonical != null
                && canonicalKey != null
                && storedKeyByCanonical.TryGetValue(canonicalKey, out string? priorKey))
            {
                resolved.Remove(priorKey);
                storedKeyByCanonical.Remove(canonicalKey);
            }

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

            if (storedKeyByCanonical != null && canonicalKey != null)
            {
                storedKeyByCanonical[canonicalKey] = key;
            }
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
                string exclSrc = provenance.ResolveSourceFile($"excludedItems.{conflict}");
                string inclSrc = provenance.ResolveSourceFile($"includedItems.{conflict}");
                string conflictMessage = string.Equals(exclSrc, inclSrc, StringComparison.Ordinal)
                    ? $"[{BoobsConstants.ModName}] Item '{conflict}' appears in both excludedItems and includedItems in {exclSrc}; excludedItems wins."
                    : $"[{BoobsConstants.ModName}] Item '{conflict}' appears in both excludedItems ({exclSrc}) and includedItems ({inclSrc}); excludedItems wins.";
                logger?.Warning(conflictMessage);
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
                        string exclSrc = provenance.ResolveSourceFile($"excludedItems.{id}");
                        string overlapMsg = string.Equals(exclSrc, entrySource, StringComparison.Ordinal)
                            ? $"[{BoobsConstants.ModName}] Item '{id}' appears in both excludedItems and itemMultipliers ({FormatConfigNumber(sanitized)}x) in {entrySource}; excludedItems wins and the multiplier is ignored."
                            : $"[{BoobsConstants.ModName}] Item '{id}' appears in both excludedItems ({exclSrc}) and itemMultipliers ({FormatConfigNumber(sanitized)}x in {entrySource}); excludedItems wins and the multiplier is ignored.";
                        logger?.Warning(overlapMsg);
                    }

                    continue;
                }

                if (sanitized <= 0.0)
                {
                    resolvedMultipliers.Remove(id);
                    foldedZeroExcluded.Add(id);
                    if (included.Remove(id))
                    {
                        string inclSrc = provenance.ResolveSourceFile($"includedItems.{id}");
                        string zeroConflictMsg = string.Equals(entrySource, inclSrc, StringComparison.Ordinal)
                            ? $"[{BoobsConstants.ModName}] Item '{id}' has itemMultipliers = 0 and also appears in includedItems in {entrySource}; exclusion wins."
                            : $"[{BoobsConstants.ModName}] Item '{id}' has itemMultipliers = 0 ({entrySource}) and also appears in includedItems ({inclSrc}); exclusion wins.";
                        logger?.Warning(zeroConflictMsg);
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
                    string blankSrc = provenance.ResolveSourceFile($"{fieldName}.");
                    logger?.Warning($"[{BoobsConstants.ModName}] Ignoring null or empty entry in {fieldName} ({blankSrc}).");
                }

                continue;
            }

            string entrySrc = provenance.ResolveSourceFile($"{fieldName}.{entry.Trim()}");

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
        if (logger == null || raw.Custom == null)
        {
            return;
        }

        List<string> baseOverrides = new(2);
        List<string> userOverrides = new(2);
        if (raw.EnableLevelScaling.HasValue
            && raw.Custom.EnableLevelScaling.HasValue
            && raw.EnableLevelScaling.Value != raw.Custom.EnableLevelScaling.Value)
        {
            if (provenance.IsFromOverlay("enableLevelScaling"))
            {
                userOverrides.Add("enableLevelScaling");
            }
            else
            {
                baseOverrides.Add("enableLevelScaling");
            }
        }

        if (raw.IncludeLooseAmmoSpawnpoints.HasValue
            && raw.Custom.IncludeLooseAmmoSpawnpoints.HasValue
            && raw.IncludeLooseAmmoSpawnpoints.Value != raw.Custom.IncludeLooseAmmoSpawnpoints.Value)
        {
            if (provenance.IsFromOverlay("includeLooseAmmoSpawnpoints"))
            {
                userOverrides.Add("includeLooseAmmoSpawnpoints");
            }
            else
            {
                baseOverrides.Add("includeLooseAmmoSpawnpoints");
            }
        }

        if (baseOverrides.Count > 0)
        {
            logger.Warning(
                $"[{BoobsConstants.ModName}] Preset is 'Custom', but top-level Section 3 setting(s) [{string.Join(", ", baseOverrides)}] in {BaseConfigFileName} are non-null and override matching 'custom.*' values. Set them to null in Section 3 to use your 'custom' block values.");
        }

        if (userOverrides.Count > 0)
        {
            logger.Warning(
                $"[{BoobsConstants.ModName}] Preset is 'Custom', but top-level setting(s) [{string.Join(", ", userOverrides)}] in {UserConfigFileName} are non-null and override matching 'custom.*' values. Set them to null or remove them from {UserConfigFileName} to use your 'custom' block values.");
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

        ImmutableArray<string> validScopeKeys = GetValidKeysForScope(scopeKey);
        List<string> baseKeys = [];
        List<string> overlayKeys = [];

        foreach (string key in extensionData.Keys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            string? suggestion = SuggestClosestKey(key, validScopeKeys);
            string formatted = suggestion != null
                ? $"{key} (did you mean '{suggestion}'?)"
                : key;

            if (provenance.IsScopeKeyFromOverlay(scopeKey, key))
            {
                overlayKeys.Add(formatted);
            }
            else
            {
                baseKeys.Add(formatted);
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
                $"[{BoobsConstants.ModName}] Unrecognized setting(s) in {overlayScopeLabel}: [{string.Join(", ", overlayKeys)}]. Check spelling against schemas/config.user.schema.json.");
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

    private static readonly string[] ValidPresetNames = Enum.GetNames<PresetName>();

    private enum OverlayFieldKind
    {
        IgnoredMeta,
        ConfigVersion,
        NonNullBool,
        NullableBool,
        NonNullString,
        NonNullDouble,
        NullableDouble,
        NullableInt32,
        NullableDoubleMap,
        NullableStringList,
        NestedObject
    }

    private readonly record struct OverlayFieldSpec(OverlayFieldKind Kind, string? ChildScope = null);

    private static readonly FrozenDictionary<string, FrozenDictionary<string, OverlayFieldSpec>> ScopeFieldSpecs =
        new Dictionary<string, FrozenDictionary<string, OverlayFieldSpec>>(StringComparer.Ordinal)
        {
            ["root"] = new Dictionary<string, OverlayFieldSpec>(StringComparer.Ordinal)
            {
                ["$schema"] = new(OverlayFieldKind.IgnoredMeta),
                ["configVersion"] = new(OverlayFieldKind.ConfigVersion),
                ["enabled"] = new(OverlayFieldKind.NonNullBool),
                ["preset"] = new(OverlayFieldKind.NonNullString),
                ["spawnChanceMultiplier"] = new(OverlayFieldKind.NonNullDouble),
                ["enableGrenades"] = new(OverlayFieldKind.NonNullBool),
                ["enableUglShells"] = new(OverlayFieldKind.NonNullBool),
                ["enableFlares"] = new(OverlayFieldKind.NonNullBool),
                ["enableAutoDiscovery"] = new(OverlayFieldKind.NonNullBool),
                ["debugLogs"] = new(OverlayFieldKind.NonNullBool),
                ["enableLevelScaling"] = new(OverlayFieldKind.NullableBool),
                ["includeLooseAmmoSpawnpoints"] = new(OverlayFieldKind.NullableBool),
                ["mapMultipliers"] = new(OverlayFieldKind.NullableDoubleMap),
                ["caliberMultipliers"] = new(OverlayFieldKind.NullableDoubleMap),
                ["itemMultipliers"] = new(OverlayFieldKind.NullableDoubleMap),
                ["excludedItems"] = new(OverlayFieldKind.NullableStringList),
                ["includedItems"] = new(OverlayFieldKind.NullableStringList),
                ["spawnpointItemBlacklist"] = new(OverlayFieldKind.NullableStringList),
                ["custom"] = new(OverlayFieldKind.NestedObject, "custom")
            }.ToFrozenDictionary(StringComparer.Ordinal),
            ["custom"] = new Dictionary<string, OverlayFieldSpec>(StringComparer.Ordinal)
            {
                ["baseSpawnChanceMultiplier"] = new(OverlayFieldKind.NullableDouble),
                ["enableLevelScaling"] = new(OverlayFieldKind.NullableBool),
                ["includeLooseAmmoSpawnpoints"] = new(OverlayFieldKind.NullableBool),
                ["levelCurve"] = new(OverlayFieldKind.NestedObject, "custom.levelCurve"),
                ["defaultModdedCaliberWeight"] = new(OverlayFieldKind.NullableDouble),
                ["caliberWeights"] = new(OverlayFieldKind.NullableDoubleMap),
                ["tierMultipliers"] = new(OverlayFieldKind.NestedObject, "custom.tierMultipliers")
            }.ToFrozenDictionary(StringComparer.Ordinal),
            ["custom.levelCurve"] = new Dictionary<string, OverlayFieldSpec>(StringComparer.Ordinal)
            {
                ["minLevel"] = new(OverlayFieldKind.NullableInt32),
                ["fullLevel"] = new(OverlayFieldKind.NullableInt32),
                ["maxLevel"] = new(OverlayFieldKind.NullableInt32),
                ["penMediumAtMin"] = new(OverlayFieldKind.NullableDouble),
                ["penHighAtMin"] = new(OverlayFieldKind.NullableDouble),
                ["penVeryHighAtMin"] = new(OverlayFieldKind.NullableDouble),
                ["highLooseAtMin"] = new(OverlayFieldKind.NullableDouble),
                ["highTierAtMax"] = new(OverlayFieldKind.NullableDouble)
            }.ToFrozenDictionary(StringComparer.Ordinal),
            ["custom.tierMultipliers"] = new Dictionary<string, OverlayFieldSpec>(StringComparer.Ordinal)
            {
                ["default"] = new(OverlayFieldKind.NestedObject, "custom.tierMultipliers.default"),
                ["shell"] = new(OverlayFieldKind.NestedObject, "custom.tierMultipliers.shell"),
                ["looseItem"] = new(OverlayFieldKind.NestedObject, "custom.tierMultipliers.looseItem")
            }.ToFrozenDictionary(StringComparer.Ordinal),
            ["custom.tierMultipliers.default"] = new Dictionary<string, OverlayFieldSpec>(StringComparer.Ordinal)
            {
                ["Crap"] = new(OverlayFieldKind.NullableDouble),
                ["FleshMedium"] = new(OverlayFieldKind.NullableDouble),
                ["FleshHigh"] = new(OverlayFieldKind.NullableDouble),
                ["PenMedium"] = new(OverlayFieldKind.NullableDouble),
                ["PenHigh"] = new(OverlayFieldKind.NullableDouble),
                ["PenVeryHigh"] = new(OverlayFieldKind.NullableDouble)
            }.ToFrozenDictionary(StringComparer.Ordinal),
            ["custom.tierMultipliers.shell"] = new Dictionary<string, OverlayFieldSpec>(StringComparer.Ordinal)
            {
                ["Crap"] = new(OverlayFieldKind.NullableDouble),
                ["PenMedium"] = new(OverlayFieldKind.NullableDouble),
                ["FleshMedium"] = new(OverlayFieldKind.NullableDouble),
                ["FleshHigh"] = new(OverlayFieldKind.NullableDouble),
                ["PenHigh"] = new(OverlayFieldKind.NullableDouble),
                ["Util"] = new(OverlayFieldKind.NullableDouble)
            }.ToFrozenDictionary(StringComparer.Ordinal),
            ["custom.tierMultipliers.looseItem"] = new Dictionary<string, OverlayFieldSpec>(StringComparer.Ordinal)
            {
                ["Low"] = new(OverlayFieldKind.NullableDouble),
                ["Medium"] = new(OverlayFieldKind.NullableDouble),
                ["High"] = new(OverlayFieldKind.NullableDouble)
            }.ToFrozenDictionary(StringComparer.Ordinal)
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static ImmutableArray<string> GetValidKeysForScope(string scopeKey) =>
        ScopeFieldSpecs.TryGetValue(scopeKey, out FrozenDictionary<string, OverlayFieldSpec>? specs)
            ? specs.Keys
            : [];

    private static bool HasAnyEffectiveOverride(JsonObject obj)
    {
        foreach (var (key, _) in obj)
        {
            if (!string.Equals(key, "$schema", StringComparison.Ordinal)
                && !string.Equals(key, "configVersion", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static JsonObject SanitizeConfigObject(
        JsonObject source,
        string scopeKey,
        string fieldPrefix,
        string sourceFileName,
        string fallbackLabel,
        ISptLogger<ConfigProvider>? logger)
    {
        JsonObject sanitized = [];
        ScopeFieldSpecs.TryGetValue(scopeKey, out FrozenDictionary<string, OverlayFieldSpec>? scopeSpecs);

        foreach (var (key, value) in source)
        {
            string fieldPath = string.IsNullOrEmpty(fieldPrefix) ? key : $"{fieldPrefix}.{key}";
            if (scopeSpecs == null || !scopeSpecs.TryGetValue(key, out OverlayFieldSpec spec))
            {
                // Preserve unrecognized keys so [JsonExtensionData] diagnostics can warn with "did you mean" hints.
                sanitized[key] = value?.DeepClone();
                continue;
            }

            switch (spec.Kind)
            {
                case OverlayFieldKind.IgnoredMeta:
                    continue;

                case OverlayFieldKind.ConfigVersion:
                    sanitized[key] = value?.DeepClone();
                    break;

                case OverlayFieldKind.NonNullBool:
                    if (IsJsonBool(value))
                    {
                        sanitized[key] = value!.DeepClone();
                    }
                    else
                    {
                        LogDroppedConfigField(fieldPath, value, "boolean", sourceFileName, fallbackLabel, logger);
                    }
                    break;

                case OverlayFieldKind.NullableBool:
                    if (value is null || IsJsonBool(value))
                    {
                        sanitized[key] = value?.DeepClone();
                    }
                    else
                    {
                        LogDroppedConfigField(fieldPath, value, "boolean or null", sourceFileName, fallbackLabel, logger);
                    }
                    break;

                case OverlayFieldKind.NonNullString:
                    if (IsJsonString(value))
                    {
                        sanitized[key] = value!.DeepClone();
                    }
                    else
                    {
                        LogDroppedConfigField(fieldPath, value, "string", sourceFileName, fallbackLabel, logger);
                    }
                    break;

                case OverlayFieldKind.NonNullDouble:
                    if (IsFiniteJsonDouble(value))
                    {
                        sanitized[key] = value!.DeepClone();
                    }
                    else
                    {
                        LogDroppedConfigField(fieldPath, value, "number", sourceFileName, fallbackLabel, logger);
                    }
                    break;

                case OverlayFieldKind.NullableDouble:
                    if (value is null || IsFiniteJsonDouble(value))
                    {
                        sanitized[key] = value?.DeepClone();
                    }
                    else
                    {
                        LogDroppedConfigField(fieldPath, value, "number or null", sourceFileName, fallbackLabel, logger);
                    }
                    break;

                case OverlayFieldKind.NullableInt32:
                    if (value is null || IsJsonInt32(value, out _))
                    {
                        sanitized[key] = value?.DeepClone();
                    }
                    else
                    {
                        LogDroppedConfigField(fieldPath, value, "integer or null", sourceFileName, fallbackLabel, logger);
                    }
                    break;

                case OverlayFieldKind.NullableDoubleMap:
                    if (value is null)
                    {
                        sanitized[key] = null;
                    }
                    else if (value is JsonObject mapObj)
                    {
                        JsonObject sanitizedMap = [];
                        foreach (var (entryKey, entryVal) in mapObj)
                        {
                            string entryPath = $"{fieldPath}.{entryKey}";
                            if (entryVal is null || IsFiniteJsonDouble(entryVal))
                            {
                                sanitizedMap[entryKey] = entryVal?.DeepClone();
                            }
                            else
                            {
                                LogDroppedConfigField(entryPath, entryVal, "number or null", sourceFileName, fallbackLabel, logger);
                            }
                        }

                        if (mapObj.Count == 0 || sanitizedMap.Count > 0)
                        {
                            sanitized[key] = sanitizedMap;
                        }
                    }
                    else
                    {
                        LogDroppedConfigField(fieldPath, value, "object or null", sourceFileName, fallbackLabel, logger);
                    }
                    break;

                case OverlayFieldKind.NullableStringList:
                    if (value is null)
                    {
                        sanitized[key] = null;
                    }
                    else if (value is JsonArray listArr)
                    {
                        JsonArray sanitizedArr = [];
                        List<(int Index, JsonNode? Item)>? invalidEntries = null;
                        for (int i = 0; i < listArr.Count; i++)
                        {
                            JsonNode? item = listArr[i];
                            if (item is null || IsJsonString(item))
                            {
                                sanitizedArr.Add(item?.DeepClone());
                            }
                            else
                            {
                                invalidEntries ??= [];
                                invalidEntries.Add((i, item));
                            }
                        }

                        bool keptArray = listArr.Count == 0 || sanitizedArr.Count > 0;
                        if (invalidEntries != null)
                        {
                            string actionSuffix = keptArray
                                ? "ignoring invalid entry."
                                : $"ignoring invalid entry and keeping {fallbackLabel}.";
                            foreach (var (index, badItem) in invalidEntries)
                            {
                                logger?.Warning(
                                    $"[{BoobsConstants.ModName}] Invalid value for '{fieldPath}[{index.ToString(CultureInfo.InvariantCulture)}]' ({FormatJsonNodePreview(badItem)}, expected string) in {sourceFileName}; {actionSuffix}");
                            }
                        }

                        if (keptArray)
                        {
                            sanitized[key] = sanitizedArr;
                        }
                    }
                    else
                    {
                        LogDroppedConfigField(fieldPath, value, "array of strings or null", sourceFileName, fallbackLabel, logger);
                    }
                    break;

                case OverlayFieldKind.NestedObject:
                    if (value is null)
                    {
                        sanitized[key] = null;
                    }
                    else if (value is JsonObject childObj)
                    {
                        JsonObject sanitizedChild = SanitizeConfigObject(
                            childObj,
                            scopeKey: spec.ChildScope!,
                            fieldPrefix: fieldPath,
                            sourceFileName: sourceFileName,
                            fallbackLabel: fallbackLabel,
                            logger: logger);
                        if (childObj.Count == 0 || sanitizedChild.Count > 0)
                        {
                            sanitized[key] = sanitizedChild;
                        }
                    }
                    else
                    {
                        LogDroppedConfigField(fieldPath, value, "object or null", sourceFileName, fallbackLabel, logger);
                    }
                    break;
            }
        }

        return sanitized;
    }

    private static void LogDroppedConfigField(
        string fieldPath,
        JsonNode? badValue,
        string expectedType,
        string sourceFileName,
        string fallbackLabel,
        ISptLogger<ConfigProvider>? logger) =>
        logger?.Warning(
            $"[{BoobsConstants.ModName}] Invalid value for '{fieldPath}' ({FormatJsonNodePreview(badValue)}, expected {expectedType}) in {sourceFileName}; keeping {fallbackLabel}.");

    private static string FormatJsonNodePreview(JsonNode? node)
    {
        if (node is null)
        {
            return "null";
        }

        string raw = node.ToJsonString();
        return raw.Length <= 48 ? raw : $"{raw[..45]}...";
    }

    private static bool IsJsonBool(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False;

    private static bool IsJsonString(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String;

    private static bool IsJsonInt32(JsonNode? node, out int result)
    {
        result = 0;
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number)
        {
            return false;
        }

        if (v.TryGetValue<JsonElement>(out JsonElement el))
        {
            return el.TryGetInt32(out result);
        }

        return v.TryGetValue(out result);
    }

    private static bool IsFiniteJsonDouble(JsonNode? node)
    {
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number)
        {
            return false;
        }

        if (v.TryGetValue<JsonElement>(out JsonElement el))
        {
            return el.TryGetDouble(out double d) && double.IsFinite(d);
        }

        if (v.TryGetValue<double>(out double direct))
        {
            return double.IsFinite(direct);
        }

        return v.TryGetValue<int>(out _) || v.TryGetValue<long>(out _);
    }

    private static string FormatJsonParseError(Exception ex)
    {
        if (ex is JsonException jsonEx && jsonEx.LineNumber.HasValue)
        {
            long line = jsonEx.LineNumber.Value + 1;
            long column = (jsonEx.BytePositionInLine ?? 0) + 1;
            string coreMessage = jsonEx.Message;
            int lineIdx = coreMessage.IndexOf("LineNumber:", StringComparison.Ordinal);
            if (lineIdx >= 0)
            {
                coreMessage = coreMessage[..lineIdx].TrimEnd(' ', '|');
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"line {line}, column {column}: {coreMessage}");
        }

        return ex.Message;
    }

    internal static string? SuggestClosestKey(string? rawInput, IEnumerable<string> candidates)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return null;
        }

        string trimmed = rawInput.Trim();
        string normInput = NormalizeIdentifier(trimmed);
        if (normInput.Length == 0)
        {
            return null;
        }

        string lowerInput = trimmed.ToLowerInvariant();
        string? bestMatch = null;
        int bestDistance = int.MaxValue;

        foreach (string candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            string normCandidate = NormalizeIdentifier(candidate);
            if (string.Equals(normInput, normCandidate, StringComparison.Ordinal))
            {
                return candidate;
            }

            string lowerCandidate = candidate.Trim().ToLowerInvariant();
            int minLen = Math.Min(lowerInput.Length, lowerCandidate.Length);
            if (minLen < 2)
            {
                continue;
            }

            int maxLen = Math.Max(lowerInput.Length, lowerCandidate.Length);
            int maxAllowed = maxLen switch
            {
                <= 3 => 1,
                <= 6 => 2,
                <= 12 => 3,
                _ => Math.Min(4, maxLen / 4)
            };

            if (Math.Abs(lowerInput.Length - lowerCandidate.Length) > maxAllowed)
            {
                continue;
            }

            int dist = ComputeDamerauLevenshtein(lowerInput, lowerCandidate);
            if (dist <= maxAllowed && dist < bestDistance)
            {
                bestDistance = dist;
                bestMatch = candidate;
            }
        }

        return bestMatch;
    }

    private static string NormalizeIdentifier(string value)
    {
        StringBuilder sb = new(value.Length);
        foreach (char ch in value)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        return sb.ToString();
    }

    private static int ComputeDamerauLevenshtein(string a, string b)
    {
        int n = a.Length;
        int m = b.Length;
        int[,] dp = new int[n + 1, m + 1];

        for (int i = 0; i <= n; i++)
        {
            dp[i, 0] = i;
        }

        for (int j = 0; j <= m; j++)
        {
            dp[0, j] = j;
        }

        for (int i = 1; i <= n; i++)
        {
            for (int j = 1; j <= m; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                int best = Math.Min(
                    Math.Min(dp[i - 1, j] + 1, dp[i, j - 1] + 1),
                    dp[i - 1, j - 1] + cost);

                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                {
                    best = Math.Min(best, dp[i - 2, j - 2] + 1);
                }

                dp[i, j] = best;
            }
        }

        return dp[n, m];
    }

    private static bool IsMongoIdListField(string propertyName) =>
        propertyName is "excludedItems" or "includedItems" or "spawnpointItemBlacklist";

    private sealed class ConfigOverlayProvenance
    {
        public static readonly ConfigOverlayProvenance Empty = new();

        private readonly HashSet<string> _exactFieldPaths = new(StringComparer.Ordinal);
        private readonly HashSet<string> _caseInsensitiveMapPaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<string>> _scopeKeys = new(StringComparer.Ordinal);

        public bool IsEmpty =>
            _exactFieldPaths.Count == 0
            && _caseInsensitiveMapPaths.Count == 0
            && _scopeKeys.Count == 0;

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

        private void WalkObject(
            JsonObject obj,
            string scopePrefix,
            string fieldPrefix,
            bool caseInsensitiveChildren)
        {
            HashSet<string>? keysAtScope = null;

            foreach (var (key, node) in obj)
            {
                if (string.IsNullOrEmpty(fieldPrefix) && string.Equals(key, "$schema", StringComparison.Ordinal))
                {
                    continue;
                }

                if (keysAtScope == null && !_scopeKeys.TryGetValue(scopePrefix, out keysAtScope))
                {
                    keysAtScope = new HashSet<string>(StringComparer.Ordinal);
                    _scopeKeys[scopePrefix] = keysAtScope;
                }

                keysAtScope.Add(key);
                string normalizedLeaf = caseInsensitiveChildren ? key.Trim() : key;
                string dotted = string.IsNullOrEmpty(fieldPrefix)
                    ? normalizedLeaf
                    : $"{fieldPrefix}.{normalizedLeaf}";

                if (node is not null)
                {
                    if (caseInsensitiveChildren)
                    {
                        _caseInsensitiveMapPaths.Add(dotted);
                    }
                    else
                    {
                        _exactFieldPaths.Add(dotted);
                    }
                }

                if (string.IsNullOrEmpty(fieldPrefix)
                    && IsMongoIdListField(key)
                    && node is JsonArray idArr)
                {
                    foreach (JsonNode? item in idArr)
                    {
                        if (item is JsonValue v
                            && v.GetValueKind() == JsonValueKind.String
                            && v.TryGetValue<string>(out string? str))
                        {
                            if (string.IsNullOrWhiteSpace(str))
                            {
                                _exactFieldPaths.Add($"{key}.");
                            }
                            else
                            {
                                _caseInsensitiveMapPaths.Add($"{key}.{str.Trim()}");
                            }
                        }
                        else if (item is null)
                        {
                            _exactFieldPaths.Add($"{key}.");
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
