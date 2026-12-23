using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;

namespace BOOBS.Core;

public interface IConfigProvider
{
    ResolvedSettings Settings { get; }
    ResolvedSettings StartupSettings { get; }
    string ModDirectory { get; }
    void UpdateSettings(ResolvedSettings nextSettings);
}

/// <summary>
/// Loads, validates, and resolves <c>config.jsonc</c> (<c>configVersion: 1</c>) plus optional
/// <c>config.user.jsonc</c> overrides merged at the JSON DOM layer, writing the embedded default
/// only when <c>config.jsonc</c> is missing, leaving malformed or unsupported files untouched on disk,
/// warning on unrecognized <c>[JsonExtensionData]</c> keys, and supporting atomic runtime settings swaps.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed class ConfigProvider : IConfigProvider
{
    private ResolvedSettings _settings;

    public ResolvedSettings Settings => Volatile.Read(ref _settings);
    public ResolvedSettings StartupSettings { get; }
    public string ModDirectory { get; }

    public ConfigProvider(ISptLogger<ConfigProvider> logger)
        : this(logger, ResolveDefaultModDirectory, ConfigLoader.Load)
    {
    }

    internal ConfigProvider(
        ISptLogger<ConfigProvider>? logger,
        Func<string> resolveModDirectory,
        Func<string, ISptLogger<ConfigProvider>?, ResolvedSettings> loadSettings)
    {
        try
        {
            string? resolvedDir = resolveModDirectory();
            ModDirectory = !string.IsNullOrWhiteSpace(resolvedDir) ? resolvedDir : AppContext.BaseDirectory;
            _settings = loadSettings(ModDirectory, logger);
        }
        catch (Exception ex)
        {
            ModDirectory ??= AppContext.BaseDirectory;
            logger?.Error(
                $"[{BoobsConstants.ModName}] Unhandled error initializing ConfigProvider ({ex.Message}); falling back to default Balanced settings.");
            _settings = ConfigLoader.Resolve(new BoobsConfig(), logger);
        }

        StartupSettings = _settings;
    }

    internal ConfigProvider(ResolvedSettings settings, string modDirectory)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        StartupSettings = settings;
        ModDirectory = modDirectory;
    }

    public void UpdateSettings(ResolvedSettings nextSettings)
    {
        ArgumentNullException.ThrowIfNull(nextSettings);
        Volatile.Write(ref _settings, nextSettings);
    }

    private static string ResolveDefaultModDirectory()
    {
        string? asmDir = Path.GetDirectoryName(typeof(ConfigProvider).Assembly.Location);
        return !string.IsNullOrWhiteSpace(asmDir) ? asmDir : AppContext.BaseDirectory;
    }
}

public static partial class ConfigLoader
{
    public const string BaseConfigFileName = "config.jsonc";
    public const string UserConfigFileName = "config.user.jsonc";
    private const string LegacyConfigFileName = "config.json";

    private static readonly ConditionalWeakTable<ResolvedSettings, ConfigOverlayProvenance> ProvenanceBySettings = new();

    private const string DefaultUserConfigTemplate = """
        {
          "$schema": "./schemas/config.user.schema.json",

          // Personal BOOBS overrides (never overwritten by mod updates).
          // Edit live via SPT's Server Information Center (/boobs), or remove the leading // on any line below and restart the SPT server.
          // See config.jsonc for all map slugs, caliber keys, and the Section 5 "custom" block.
          //
          // Presets: "Classic" (Jehree's v3.2.1 flat weights) | "Hardcore" | "Balanced" (default) | "Abundant" | "Custom"
          // "enabled": true,
          // "preset": "Hardcore",
          // "spawnChanceMultiplier": 1.0,
          // "enableGrenades": true,
          // "enableUglShells": true,
          // "enableFlares": true,
          // "enableAutoDiscovery": true,
          // "debugLogs": false,
          //
          // null = inherit the active preset (leave commented or null so Classic/Custom keep their own setting).
          // "enableLevelScaling": null,
          // "includeLooseAmmoSpawnpoints": null,
          //
          // Map overrides: "factory" covers day + night + factory_event; "laboratory"/"labs" also covers laboratory_dark + laboratory_event (set a key to null to clear a base entry).
          // "mapMultipliers": { "factory": 1.15, "reserve": 1.25 },
          //
          // Caliber/category overrides: "UGL" = 40mm launcher shells; "12x70"/"20x70"/"23x75" = shotgun shells.
          // "caliberMultipliers": { "5_45x39": 1.2 },
          //
          // Per-item 24-hex IDs (find IDs in data/ammo_catalog.jsonc or https://db.sp-tarkov.com/).
          // "itemMultipliers": {},
          // "excludedItems": [],
          // "includedItems": [],
          //
          // Appends onto the 4 built-in key/keycard/container protections (set to null to clear completely).
          // "spawnpointItemBlacklist": []
        }
        """;

    internal static string GetDefaultUserConfigTemplateText() =>
        DefaultUserConfigTemplate.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

    public static BoobsConfig LoadBaseRawConfig(
        string modDirectory,
        ISptLogger<ConfigProvider>? logger = null)
    {
        string configPath = Path.Combine(modDirectory, BaseConfigFileName);
        (_, BoobsConfig baseConfig) = LoadBaseConfig(configPath, logger);
        baseConfig.ConfigVersion ??= BoobsConstants.CurrentConfigVersion;
        return baseConfig;
    }

    public static BoobsConfig LoadEffectiveRawConfig(
        string modDirectory,
        ISptLogger<ConfigProvider>? logger = null)
    {
        string configPath = Path.Combine(modDirectory, BaseConfigFileName);
        string userConfigPath = Path.Combine(modDirectory, UserConfigFileName);

        (JsonObject baseObj, BoobsConfig baseConfig) = LoadBaseConfig(configPath, logger);
        BoobsConfig effectiveConfig = File.Exists(userConfigPath)
            ? TryApplyUserOverrides(baseObj, baseConfig, userConfigPath, logger).Config
            : baseConfig;
        effectiveConfig.ConfigVersion ??= BoobsConstants.CurrentConfigVersion;
        return effectiveConfig;
    }

    internal static bool HasActiveUserOverrides(string modDirectory)
    {
        string userConfigPath = Path.Combine(modDirectory, UserConfigFileName);
        if (!File.Exists(userConfigPath))
        {
            return false;
        }

        try
        {
            string userText = File.ReadAllText(userConfigPath, Encoding.UTF8);
            if (JsonNode.Parse(userText, nodeOptions: null, JsoncDocumentOptions) is not JsonObject userObj)
            {
                return false;
            }

            if (userObj.TryGetPropertyValue("configVersion", out JsonNode? verNode)
                && (!IsJsonInt32(verNode, out int verInt) || verInt != BoobsConstants.CurrentConfigVersion))
            {
                return false;
            }

            return HasAnyEffectiveOverride(userObj);
        }
        catch
        {
            return false;
        }
    }

    internal static JsonObject? TryParseNormalizedUserConfigObject(
        string modDirectory,
        ISptLogger<ConfigProvider>? logger = null)
    {
        string userConfigPath = Path.Combine(modDirectory, UserConfigFileName);
        if (!File.Exists(userConfigPath))
        {
            return null;
        }

        try
        {
            string userText = File.ReadAllText(userConfigPath, Encoding.UTF8);
            if (JsonNode.Parse(userText, nodeOptions: null, JsoncDocumentOptions) is not JsonObject userObj)
            {
                return null;
            }

            if (userObj.TryGetPropertyValue("configVersion", out JsonNode? userVerNode))
            {
                if (!IsJsonInt32(userVerNode, out int verInt) || verInt != BoobsConstants.CurrentConfigVersion)
                {
                    logger?.Warning(
                        $"[{BoobsConstants.ModName}] Ignoring incompatible configVersion in existing {UserConfigFileName} when writing fresh v{BoobsConstants.CurrentConfigVersion} overrides.");
                    return null;
                }
            }

            return SanitizeConfigObject(
                userObj,
                scopeKey: "root",
                fieldPrefix: string.Empty,
                sourceFileName: UserConfigFileName,
                fallbackLabel: $"{BaseConfigFileName} value",
                logger: logger);
        }
        catch (Exception ex)
        {
            logger?.Warning($"[{BoobsConstants.ModName}] Could not parse existing {UserConfigFileName} ({ex.Message}); rewriting clean overrides.");
            return null;
        }
    }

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
