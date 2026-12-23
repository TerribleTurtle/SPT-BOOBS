using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using BOOBS.Catalog;
using BOOBS.Core;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils.Json;

namespace BOOBS.Web;

public enum BoobsCatalogItemKind
{
    AmmoBox,
    Grenades,
    UGL,
    Flares
}

public sealed record BoobsCatalogItemView(
    string PrimaryId,
    string? SecondaryBoxId,
    string DisplayName,
    string Key,
    BoobsCatalogItemKind Kind,
    string CaliberOrCategory,
    string TierLabel,
    bool IsTopTier,
    int? BulletCount,
    bool IsCurated,
    bool IsShotgun);

public sealed record SaveConfigResult(
    ResolvedSettings Settings,
    bool RestartRequired,
    IReadOnlyList<string> RestartReasons,
    bool HasUserOverrides);

/// <summary>
/// Manages comment-preserving persistence to <c>config.user.jsonc</c>, atomic runtime settings swaps
/// on <see cref="IConfigProvider"/>, catalog display metadata, and startup-vs-live restart detection
/// for the Server Information Center.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed class BoobsConfigService
{
    private const string UserConfigHeaderComment =
        "// BOOBS user overrides (managed via Server Information Center; config.jsonc comments remain untouched).";

    private const string UserConfigSchemaPath = "./schemas/config.user.schema.json";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        PropertyNameCaseInsensitive = false
    };

    private static readonly string[] ManagedScalarAndNullableFields =
    [
        "enabled",
        "preset",
        "spawnChanceMultiplier",
        "enableGrenades",
        "enableUglShells",
        "enableFlares",
        "enableAutoDiscovery",
        "debugLogs",
        "enableLevelScaling",
        "includeLooseAmmoSpawnpoints"
    ];

    private readonly Lock _sync = new();
    private readonly IConfigProvider _configProvider;
    private readonly IAmmoCatalogService? _ammoCatalog;
    private readonly TemplateTable? _templateTable;
    private readonly LocaleTable? _localeTable;
    private readonly ISptLogger<ConfigProvider> _logger;
    private BoobsConfig _currentRuntimeRaw;

    public BoobsConfigService(
        IConfigProvider configProvider,
        IAmmoCatalogService ammoCatalog,
        TemplateTable templateTable,
        LocaleTable localeTable,
        ISptLogger<ConfigProvider> logger)
        : this(
            configProvider,
            logger,
            ammoCatalog ?? throw new ArgumentNullException(nameof(ammoCatalog)),
            templateTable ?? throw new ArgumentNullException(nameof(templateTable)),
            localeTable ?? throw new ArgumentNullException(nameof(localeTable)))
    {
    }

    internal BoobsConfigService(
        IConfigProvider configProvider,
        ISptLogger<ConfigProvider> logger,
        IAmmoCatalogService? ammoCatalog = null,
        TemplateTable? templateTable = null,
        LocaleTable? localeTable = null)
    {
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _ammoCatalog = ammoCatalog;
        _templateTable = templateTable;
        _localeTable = localeTable;
        _currentRuntimeRaw = ConfigLoader.LoadEffectiveRawConfig(_configProvider.ModDirectory, _logger);
    }

    public ResolvedSettings CurrentSettings => _configProvider.Settings;
    public ResolvedSettings StartupSettings => _configProvider.StartupSettings;
    public string ModDirectory => _configProvider.ModDirectory;
    public string UserConfigPath => System.IO.Path.Combine(_configProvider.ModDirectory, ConfigLoader.UserConfigFileName);
    public bool HasUserOverrides
    {
        get
        {
            lock (_sync)
            {
                return ConfigLoader.HasActiveUserOverrides(_configProvider.ModDirectory);
            }
        }
    }

    /// <summary>
    /// Returns an isolated deep clone of the currently active runtime configuration, safe for concurrent
    /// serialization or editing across multiple Blazor circuits without torn reads.
    /// </summary>
    public BoobsConfig CreateRuntimeRawSnapshot()
    {
        lock (_sync)
        {
            return CloneRawConfig(_currentRuntimeRaw);
        }
    }

    public BoobsConfig LoadEffectiveRawConfig()
    {
        lock (_sync)
        {
            return ConfigLoader.LoadEffectiveRawConfig(_configProvider.ModDirectory, _logger);
        }
    }

    public BoobsConfig LoadBaseRawConfig()
    {
        lock (_sync)
        {
            return ConfigLoader.LoadBaseRawConfig(_configProvider.ModDirectory, _logger);
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when live in-memory settings differ from the effective configuration on disk
    /// (for example, after an unapplied Save or unsaved Apply in SIC's built-in <c>/configs</c> editor).
    /// </summary>
    public bool HasRuntimeDiskDivergence()
    {
        lock (_sync)
        {
            BoobsConfig diskRaw = ConfigLoader.LoadEffectiveRawConfig(_configProvider.ModDirectory, logger: null);
            JsonObject runtimeObj = BuildCanonicalComparisonNode(_currentRuntimeRaw);
            JsonObject diskObj = BuildCanonicalComparisonNode(diskRaw);
            return !AreJsonValuesEquivalent(runtimeObj, diskObj);
        }
    }

    public IReadOnlyList<string> GetPendingRestartReasons() =>
        GetPendingRestartReasons(_configProvider.StartupSettings, _configProvider.Settings, IsIdInActiveCatalog);

    public IReadOnlyList<string> GetPendingRestartReasonsForDraft(BoobsConfig draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ResolvedSettings draftResolved = ConfigLoader.Resolve(CloneRawConfig(draft), logger: null);
        return GetPendingRestartReasons(_configProvider.StartupSettings, draftResolved, IsIdInActiveCatalog);
    }

    public SaveConfigResult SaveAndApply(BoobsConfig edited, bool includeCustomBlock = false)
    {
        ArgumentNullException.ThrowIfNull(edited);

        lock (_sync)
        {
            WriteUserOverridesCore(edited, includeCustomBlock);
            BoobsConfig effectiveRaw = ConfigLoader.LoadEffectiveRawConfig(_configProvider.ModDirectory, _logger);
            ResolvedSettings resolved = ApplyResolvedLocked(effectiveRaw);
            IReadOnlyList<string> restartReasons = GetPendingRestartReasons(
                _configProvider.StartupSettings,
                resolved,
                IsIdInActiveCatalog);
            return new SaveConfigResult(
                resolved,
                restartReasons.Count > 0,
                restartReasons,
                ConfigLoader.HasActiveUserOverrides(_configProvider.ModDirectory));
        }
    }

    public void SaveToDiskOnly(BoobsConfig edited, bool includeCustomBlock = true)
    {
        ArgumentNullException.ThrowIfNull(edited);

        lock (_sync)
        {
            WriteUserOverridesCore(edited, includeCustomBlock);
        }
    }

    public BoobsConfig ApplyToRuntimeOnly(BoobsConfig edited)
    {
        ArgumentNullException.ThrowIfNull(edited);

        lock (_sync)
        {
            BoobsConfig snapshot = CloneRawConfig(edited);
            // Match config.user.jsonc semantics where explicit null clears spawnpointItemBlacklist to empty.
            snapshot.SpawnpointItemBlacklist ??= [];
            _ = ApplyResolvedLocked(snapshot);
            return CloneRawConfig(_currentRuntimeRaw);
        }
    }

    public SaveConfigResult ResetToDefaults()
    {
        lock (_sync)
        {
            WriteFileAtomically(UserConfigPath, ConfigLoader.GetDefaultUserConfigTemplateText());

            BoobsConfig baseRaw = ConfigLoader.LoadEffectiveRawConfig(_configProvider.ModDirectory, _logger);
            ResolvedSettings resolved = ApplyResolvedLocked(baseRaw);
            IReadOnlyList<string> restartReasons = GetPendingRestartReasons(
                _configProvider.StartupSettings,
                resolved,
                IsIdInActiveCatalog);
            _logger.Info($"[{BoobsConstants.ModName}] Reset user overrides in {ConfigLoader.UserConfigFileName} and reloaded {ConfigLoader.BaseConfigFileName} live.");
            return new SaveConfigResult(
                resolved,
                restartReasons.Count > 0,
                restartReasons,
                ConfigLoader.HasActiveUserOverrides(_configProvider.ModDirectory));
        }
    }

    public IReadOnlyList<BoobsCatalogItemView> GetCatalogItemsSnapshot()
    {
        Dictionary<string, string>? enLocales = TryGetEnglishLocaleDb();
        Dictionary<MongoId, TemplateItem>? items = _templateTable?.Items;

        IReadOnlyList<ResolvedAmmoBox> boxes = _ammoCatalog?.AmmoBoxes ?? [];
        IReadOnlyList<ResolvedLooseItem> looseItems = _ammoCatalog?.LooseItems ?? [];

        List<BoobsCatalogItemView> results = new(Math.Max(boxes.Count + looseItems.Count, 220));

        if (boxes.Count > 0 || looseItems.Count > 0)
        {
            foreach (ResolvedAmmoBox box in boxes)
            {
                string displayName = ResolveItemDisplayName(box.BulletId, box.Key, enLocales, items);
                results.Add(new BoobsCatalogItemView(
                    PrimaryId: box.BulletId.ToString(),
                    SecondaryBoxId: box.BoxMongoId.ToString(),
                    DisplayName: displayName,
                    Key: box.Key,
                    Kind: BoobsCatalogItemKind.AmmoBox,
                    CaliberOrCategory: box.Caliber,
                    TierLabel: FormatAmmoTierLabel(box.Tier),
                    IsTopTier: box.Tier is AmmoTier.PenVeryHigh or AmmoTier.PenHigh,
                    BulletCount: box.BulletCount,
                    IsCurated: box.IsCurated,
                    IsShotgun: box.CategoryType == AmmoCategoryType.Shell));
            }

            foreach (ResolvedLooseItem loose in looseItems)
            {
                string displayName = ResolveItemDisplayName(loose.ItemId, loose.Key, enLocales, items);
                results.Add(new BoobsCatalogItemView(
                    PrimaryId: loose.ItemId.ToString(),
                    SecondaryBoxId: null,
                    DisplayName: displayName,
                    Key: loose.Key,
                    Kind: MapLooseKind(loose.Category),
                    CaliberOrCategory: loose.Category.ToString(),
                    TierLabel: loose.Tier.ToString(),
                    IsTopTier: loose.Tier == LooseItemTier.High,
                    BulletCount: null,
                    IsCurated: loose.IsCurated,
                    IsShotgun: false));
            }

            return results;
        }

        // Pre-hydration fallback: return curated catalog so the SIC page stays populated even before hydration.
        CuratedCatalog curated = _ammoCatalog?.CuratedCatalog ?? CuratedCatalogLoader.Load(_configProvider.ModDirectory);
        foreach (CuratedAmmoBox box in curated.AmmoBoxes)
        {
            string displayName = ResolveItemDisplayName(box.BulletId, box.Key, enLocales, items);
            results.Add(new BoobsCatalogItemView(
                PrimaryId: box.BulletId.ToString(),
                SecondaryBoxId: box.BoxMongoId.ToString(),
                DisplayName: displayName,
                Key: box.Key,
                Kind: BoobsCatalogItemKind.AmmoBox,
                CaliberOrCategory: box.Caliber,
                TierLabel: FormatAmmoTierLabel(box.Tier),
                IsTopTier: box.Tier is AmmoTier.PenVeryHigh or AmmoTier.PenHigh,
                BulletCount: box.BulletCount,
                IsCurated: true,
                IsShotgun: box.CategoryType == AmmoCategoryType.Shell));
        }

        foreach (CuratedLooseItem loose in curated.LooseItems)
        {
            string displayName = ResolveItemDisplayName(loose.ItemId, loose.Key, enLocales, items);
            results.Add(new BoobsCatalogItemView(
                PrimaryId: loose.ItemId.ToString(),
                SecondaryBoxId: null,
                DisplayName: displayName,
                Key: loose.Key,
                Kind: MapLooseKind(loose.Category),
                CaliberOrCategory: loose.Category.ToString(),
                TierLabel: loose.Tier.ToString(),
                IsTopTier: loose.Tier == LooseItemTier.High,
                BulletCount: null,
                IsCurated: true,
                IsShotgun: false));
        }

        return results;
    }

    public IReadOnlyList<string> GetDiscoveredModdedCalibers()
    {
        if (_ammoCatalog == null || _ammoCatalog.AmmoBoxes.Count == 0)
        {
            return [];
        }

        HashSet<string> modded = new(StringComparer.OrdinalIgnoreCase);
        foreach (ResolvedAmmoBox box in _ammoCatalog.AmmoBoxes)
        {
            if (!BoobsConstants.DefaultCaliberWeights.ContainsKey(box.Caliber))
            {
                modded.Add(box.Caliber);
            }
        }

        return modded.OrderBy(static c => c, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static IReadOnlyList<string> GetPendingRestartReasons(
        ResolvedSettings startup,
        ResolvedSettings current,
        Func<MongoId, bool>? isInActiveCatalog = null)
    {
        ArgumentNullException.ThrowIfNull(startup);
        ArgumentNullException.ThrowIfNull(current);

        List<string> reasons = [];

        if (!startup.Enabled && current.Enabled)
        {
            reasons.Add("BOOBS booted disabled (enabled: false) — restart SPT so loose loot hooks attach across raid maps.");
            return reasons;
        }

        if (!current.Enabled)
        {
            return reasons;
        }

        if (!startup.EnableAutoDiscovery && current.EnableAutoDiscovery)
        {
            reasons.Add("Modded ammo auto-discovery was disabled at server startup — save and restart SPT so auto-discovered modded ammo boxes and ordnance enter the active loot pool.");
        }

        if (current.IncludedItems.Count > 0)
        {
            bool hasUnregisteredNewInclude = false;
            foreach (MongoId id in current.IncludedItems)
            {
                if (startup.IncludedItems.Contains(id))
                {
                    continue;
                }

                if (isInActiveCatalog != null && isInActiveCatalog(id))
                {
                    continue;
                }

                hasUnregisteredNewInclude = true;
                break;
            }

            if (hasUnregisteredNewInclude)
            {
                reasons.Add("Newly added includedItems entries require restarting SPT so BOOBS hydrates and registers their templates before profile load.");
            }
        }

        return reasons;
    }

    public static BoobsConfig CloneRawConfig(BoobsConfig source)
    {
        ArgumentNullException.ThrowIfNull(source);
        string json = JsonSerializer.Serialize(source, WriteOptions);
        BoobsConfig clone = JsonSerializer.Deserialize<BoobsConfig>(json, ConfigLoader.JsoncOptions)
            ?? new BoobsConfig();
        clone.ConfigVersion ??= BoobsConstants.CurrentConfigVersion;
        return clone;
    }

    internal static void CopyRawConfigFields(BoobsConfig source, BoobsConfig target)
    {
        target.Schema = source.Schema;
        target.ConfigVersion = source.ConfigVersion;
        target.Enabled = source.Enabled;
        target.Preset = source.Preset;
        target.SpawnChanceMultiplier = source.SpawnChanceMultiplier;
        target.EnableGrenades = source.EnableGrenades;
        target.EnableUglShells = source.EnableUglShells;
        target.EnableFlares = source.EnableFlares;
        target.EnableAutoDiscovery = source.EnableAutoDiscovery;
        target.DebugLogs = source.DebugLogs;
        target.EnableLevelScaling = source.EnableLevelScaling;
        target.IncludeLooseAmmoSpawnpoints = source.IncludeLooseAmmoSpawnpoints;
        target.MapMultipliers = source.MapMultipliers != null
            ? new Dictionary<string, double?>(source.MapMultipliers, StringComparer.OrdinalIgnoreCase)
            : null;
        target.CaliberMultipliers = source.CaliberMultipliers != null
            ? new Dictionary<string, double?>(source.CaliberMultipliers, StringComparer.OrdinalIgnoreCase)
            : null;
        target.ItemMultipliers = source.ItemMultipliers != null
            ? new Dictionary<string, double?>(source.ItemMultipliers, StringComparer.OrdinalIgnoreCase)
            : null;
        target.ExcludedItems = source.ExcludedItems != null ? [.. source.ExcludedItems] : null;
        target.IncludedItems = source.IncludedItems != null ? [.. source.IncludedItems] : null;
        target.SpawnpointItemBlacklist = source.SpawnpointItemBlacklist != null ? [.. source.SpawnpointItemBlacklist] : null;
        target.Custom = CloneCustomConfig(source.Custom);
        target.ExtensionData = null;
    }

    private bool IsIdInActiveCatalog(MongoId id)
    {
        if (_ammoCatalog == null)
        {
            return false;
        }

        return _ammoCatalog.AmmoBoxesByBoxId.ContainsKey(id)
            || _ammoCatalog.AmmoBoxesByBulletId.ContainsKey(id)
            || _ammoCatalog.LooseItemsByItemId.ContainsKey(id);
    }

    private ResolvedSettings ApplyResolvedLocked(BoobsConfig effectiveRaw)
    {
        effectiveRaw.ConfigVersion = BoobsConstants.CurrentConfigVersion;
        ResolvedSettings resolved = ConfigLoader.Resolve(effectiveRaw, _logger);
        _configProvider.UpdateSettings(resolved);
        _currentRuntimeRaw = CloneRawConfig(effectiveRaw);

        _logger.Info(
            string.Create(
                CultureInfo.InvariantCulture,
                $"[{BoobsConstants.ModName}] Applied live configuration update (enabled: {resolved.Enabled}, preset: {resolved.Preset}, spawnMult: {resolved.SpawnChanceMultiplier:0.0###}x, levelScaling: {(resolved.EnableLevelScaling ? "on" : "off")}, excluded: {resolved.ExcludedItems.Count}, itemMults: {resolved.ItemMultipliers.Count})."));

        return resolved;
    }

    private void WriteUserOverridesCore(BoobsConfig edited, bool includeCustomBlock)
    {
        BoobsConfig baseRaw = ConfigLoader.LoadBaseRawConfig(_configProvider.ModDirectory, _logger);
        JsonObject baseObj = JsonSerializer.SerializeToNode(baseRaw, WriteOptions) as JsonObject
            ?? [];
        JsonObject userObj = ConfigLoader.TryParseNormalizedUserConfigObject(_configProvider.ModDirectory, _logger)
            ?? [];

        BoobsConfig sanitizedEdited = CloneRawConfig(edited);
        sanitizedEdited.ConfigVersion = BoobsConstants.CurrentConfigVersion;

        JsonObject editedObj = JsonSerializer.SerializeToNode(sanitizedEdited, WriteOptions) as JsonObject
            ?? [];

        foreach (string field in ManagedScalarAndNullableFields)
        {
            JsonNode? baseVal = baseObj[field];
            JsonNode? editedVal = editedObj[field];

            if (AreJsonValuesEquivalent(baseVal, editedVal))
            {
                userObj.Remove(field);
            }
            else
            {
                userObj[field] = editedVal?.DeepClone();
            }
        }

        UpdateMapMultipliersOverlay(userObj, baseRaw.MapMultipliers, sanitizedEdited.MapMultipliers);
        UpdateCaliberMultipliersOverlay(userObj, baseRaw.CaliberMultipliers, sanitizedEdited.CaliberMultipliers);
        UpdateItemMultipliersOverlay(userObj, baseRaw.ItemMultipliers, sanitizedEdited.ItemMultipliers);
        UpdateMongoIdListOverlay(userObj, "excludedItems", baseRaw.ExcludedItems, sanitizedEdited.ExcludedItems);
        UpdateMongoIdListOverlay(userObj, "includedItems", baseRaw.IncludedItems, sanitizedEdited.IncludedItems);

        if (includeCustomBlock)
        {
            UpdateSpawnpointBlacklistOverlay(userObj, baseRaw.SpawnpointItemBlacklist, sanitizedEdited.SpawnpointItemBlacklist, _logger);
            UpdateCustomBlockOverlay(userObj, baseObj["custom"], editedObj["custom"]);
        }

        userObj.Remove("$schema");
        userObj.Remove("configVersion");

        if (userObj.Count == 0)
        {
            WriteFileAtomically(UserConfigPath, ConfigLoader.GetDefaultUserConfigTemplateText());
            return;
        }

        JsonObject orderedOutput = new()
        {
            ["$schema"] = UserConfigSchemaPath,
            ["configVersion"] = BoobsConstants.CurrentConfigVersion
        };

        foreach (KeyValuePair<string, JsonNode?> kvp in userObj)
        {
            orderedOutput[kvp.Key] = kvp.Value?.DeepClone();
        }

        string serialized = orderedOutput.ToJsonString(WriteOptions).Replace("\r\n", "\n", StringComparison.Ordinal);
        string content = $"{UserConfigHeaderComment}\n{serialized}\n";
        WriteFileAtomically(UserConfigPath, content);
    }

    private static void UpdateCustomBlockOverlay(JsonObject userObj, JsonNode? baseCustom, JsonNode? editedCustom)
    {
        if (AreJsonValuesEquivalent(baseCustom, editedCustom))
        {
            userObj.Remove("custom");
            return;
        }

        if (baseCustom is JsonObject baseCustomObj && editedCustom is JsonObject editedCustomObj)
        {
            JsonObject? diff = ComputeMinimalObjectDiff(baseCustomObj, editedCustomObj);
            if (diff is { Count: > 0 })
            {
                userObj["custom"] = diff;
            }
            else
            {
                userObj.Remove("custom");
            }

            return;
        }

        userObj["custom"] = editedCustom?.DeepClone();
    }

    private static JsonObject? ComputeMinimalObjectDiff(
        JsonObject baseObj,
        JsonObject editedObj,
        bool caseInsensitiveKeys = false)
    {
        JsonObject diff = [];
        StringComparer comparer = caseInsensitiveKeys ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        Dictionary<string, (string Key, JsonNode? Value)> baseLookup = new(comparer);
        foreach (var (k, v) in baseObj)
        {
            baseLookup[k] = (k, v);
        }

        Dictionary<string, (string Key, JsonNode? Value)> editedLookup = new(comparer);
        foreach (var (k, v) in editedObj)
        {
            editedLookup[k] = (k, v);
        }

        foreach (string lookupKey in baseLookup.Keys.Union(editedLookup.Keys, comparer))
        {
            bool inBase = baseLookup.TryGetValue(lookupKey, out var baseEntry);
            bool inEdited = editedLookup.TryGetValue(lookupKey, out var editedEntry);
            string outputKey = inEdited ? editedEntry.Key : baseEntry.Key;

            if (!inEdited)
            {
                if (inBase && baseEntry.Value is not null)
                {
                    diff[outputKey] = null;
                }

                continue;
            }

            if (inBase && baseEntry.Value is JsonObject baseChild && editedEntry.Value is JsonObject editedChild)
            {
                bool childCaseInsensitive = string.Equals(outputKey, "caliberWeights", StringComparison.Ordinal);
                JsonObject? childDiff = ComputeMinimalObjectDiff(baseChild, editedChild, childCaseInsensitive);
                if (childDiff is { Count: > 0 })
                {
                    diff[outputKey] = childDiff;
                }
            }
            else if (!inBase || !AreJsonValuesEquivalent(baseEntry.Value, editedEntry.Value))
            {
                diff[outputKey] = editedEntry.Value?.DeepClone();
            }
        }

        return diff.Count > 0 ? diff : null;
    }

    internal static double GetInheritedParentMapMultiplier(string slug, IReadOnlyDictionary<string, double> maps)
    {
        string canonical = MapSlugResolver.CanonicalizeMapSlug(slug);
        if (canonical is "factory_day" or "factory_night" or "factory_event")
        {
            return maps.TryGetValue("factory", out double factoryMult)
                ? factoryMult
                : BoobsConstants.NeutralMultiplier;
        }

        if (canonical is "laboratory_dark" or "laboratory_event")
        {
            return maps.TryGetValue("laboratory", out double labMult)
                ? labMult
                : BoobsConstants.NeutralMultiplier;
        }

        return BoobsConstants.NeutralMultiplier;
    }

    private static void UpdateMapMultipliersOverlay(
        JsonObject userObj,
        Dictionary<string, double?>? baseMaps,
        Dictionary<string, double?>? editedMaps)
    {
        Dictionary<string, double> baseNormalized = NormalizeMapDictionary(baseMaps);
        Dictionary<string, double> editedNormalized = NormalizeMapDictionary(editedMaps);

        JsonObject diff = [];
        foreach (string slug in baseNormalized.Keys.Union(editedNormalized.Keys, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(static s => s, StringComparer.OrdinalIgnoreCase))
        {
            bool inBase = baseNormalized.TryGetValue(slug, out double baseVal);
            bool inEdited = editedNormalized.TryGetValue(slug, out double editedVal);

            if (inEdited)
            {
                double editedParent = GetInheritedParentMapMultiplier(slug, editedNormalized);
                if (inBase)
                {
                    if (!NumbersClose(baseVal, editedVal))
                    {
                        diff[slug] = editedVal;
                    }
                }
                else if (!NumbersClose(editedVal, editedParent))
                {
                    diff[slug] = editedVal;
                }
            }
            else if (inBase)
            {
                // Explicit null removes the inherited base entry from config.jsonc cleanly (even if 1.0x overriding a parent).
                diff[slug] = null;
            }
        }

        if (diff.Count > 0)
        {
            userObj["mapMultipliers"] = diff;
        }
        else
        {
            userObj.Remove("mapMultipliers");
        }
    }

    private static void UpdateCaliberMultipliersOverlay(
        JsonObject userObj,
        Dictionary<string, double?>? baseCalibers,
        Dictionary<string, double?>? editedCalibers)
    {
        Dictionary<string, double> baseNormalized = NormalizeCaliberDictionary(baseCalibers);
        Dictionary<string, double> editedNormalized = NormalizeCaliberDictionary(editedCalibers);

        JsonObject diff = [];
        foreach (string key in baseNormalized.Keys.Union(editedNormalized.Keys, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(static k => k, StringComparer.OrdinalIgnoreCase))
        {
            bool inBase = baseNormalized.TryGetValue(key, out double baseVal);
            bool inEdited = editedNormalized.TryGetValue(key, out double editedVal);

            if (inEdited)
            {
                double effectiveBase = inBase ? baseVal : BoobsConstants.NeutralMultiplier;
                if (!NumbersClose(effectiveBase, editedVal) || (!inBase && !NumbersClose(editedVal, BoobsConstants.NeutralMultiplier)))
                {
                    diff[key] = editedVal;
                }
            }
            else if (inBase)
            {
                diff[key] = null;
            }
        }

        if (diff.Count > 0)
        {
            userObj["caliberMultipliers"] = diff;
        }
        else
        {
            userObj.Remove("caliberMultipliers");
        }
    }

    private static void UpdateItemMultipliersOverlay(
        JsonObject userObj,
        Dictionary<string, double?>? baseItemMults,
        Dictionary<string, double?>? editedItemMults)
    {
        Dictionary<string, double> baseNormalized = NormalizeItemMultiplierDictionary(baseItemMults);
        Dictionary<string, double> editedNormalized = NormalizeItemMultiplierDictionary(editedItemMults);

        JsonObject diff = [];
        foreach (string id in baseNormalized.Keys.Union(editedNormalized.Keys, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(static k => k, StringComparer.Ordinal))
        {
            bool inBase = baseNormalized.TryGetValue(id, out double baseVal);
            bool inEdited = editedNormalized.TryGetValue(id, out double editedVal);

            if (inEdited)
            {
                if (!inBase || !NumbersClose(baseVal, editedVal))
                {
                    diff[id] = editedVal;
                }
            }
            else if (inBase)
            {
                // Explicit null clears an itemMultipliers entry inherited from config.jsonc.
                diff[id] = null;
            }
        }

        if (diff.Count > 0)
        {
            userObj["itemMultipliers"] = diff;
        }
        else
        {
            userObj.Remove("itemMultipliers");
        }
    }

    private static void UpdateMongoIdListOverlay(
        JsonObject userObj,
        string propertyName,
        List<string?>? baseList,
        List<string?>? editedList)
    {
        string[] baseIds = NormalizeMongoIdList(baseList);
        string[] editedIds = NormalizeMongoIdList(editedList);

        if (baseIds.SequenceEqual(editedIds, StringComparer.OrdinalIgnoreCase))
        {
            userObj.Remove(propertyName);
            return;
        }

        JsonArray arr = [];
        foreach (string id in editedIds)
        {
            arr.Add(id);
        }

        userObj[propertyName] = arr;
    }

    private static void UpdateSpawnpointBlacklistOverlay(
        JsonObject userObj,
        List<string?>? baseBlacklist,
        List<string?>? editedBlacklist,
        ISptLogger<ConfigProvider>? logger)
    {
        string[] baseIds = baseBlacklist == null
            ? BoobsConstants.DefaultSpawnpointItemBlacklist.Select(static id => id.ToString()).OrderBy(static s => s, StringComparer.Ordinal).ToArray()
            : NormalizeMongoIdList(baseBlacklist);
        string[] editedIds = editedBlacklist == null
            ? []
            : NormalizeMongoIdList(editedBlacklist);

        if (baseIds.SequenceEqual(editedIds, StringComparer.OrdinalIgnoreCase))
        {
            userObj.Remove("spawnpointItemBlacklist");
            return;
        }

        if (editedIds.Length == 0 && baseIds.Length > 0)
        {
            // Explicit null clears the inherited base blacklist cleanly on reload.
            userObj["spawnpointItemBlacklist"] = null;
            return;
        }

        HashSet<string> baseSet = new(baseIds, StringComparer.OrdinalIgnoreCase);
        bool isSupersetOfBase = baseIds.All(id => editedIds.Contains(id, StringComparer.OrdinalIgnoreCase));
        if (!isSupersetOfBase)
        {
            logger?.Warning(
                $"[{BoobsConstants.ModName}] spawnpointItemBlacklist in {ConfigLoader.UserConfigFileName} appends onto {ConfigLoader.BaseConfigFileName} (set spawnpointItemBlacklist to null to clear completely, or edit {ConfigLoader.BaseConfigFileName} to remove individual built-in protections).");
        }

        IEnumerable<string> toEmit = isSupersetOfBase
            ? editedIds.Where(id => !baseSet.Contains(id))
            : editedIds;

        JsonArray arr = [];
        foreach (string id in toEmit)
        {
            arr.Add(id);
        }

        userObj["spawnpointItemBlacklist"] = arr;
    }

    private static Dictionary<string, double> NormalizeMapDictionary(Dictionary<string, double?>? raw)
    {
        Dictionary<string, double> result = new(StringComparer.OrdinalIgnoreCase);
        if (raw == null)
        {
            return result;
        }

        foreach (var (key, rawVal) in raw)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            string canonical = MapSlugResolver.CanonicalizeMapSlug(key);
            if (!rawVal.HasValue)
            {
                result.Remove(canonical);
                continue;
            }

            double value = rawVal.Value;
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                continue;
            }

            result[canonical] = Math.Max(0.0, value);
        }

        return result;
    }

    private static Dictionary<string, double> NormalizeCaliberDictionary(Dictionary<string, double?>? raw)
    {
        Dictionary<string, double> result = new(StringComparer.OrdinalIgnoreCase);
        if (raw == null)
        {
            return result;
        }

        foreach (var (key, rawVal) in raw)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            string trimmed = key.Trim();
            if (!rawVal.HasValue)
            {
                result.Remove(trimmed);
                continue;
            }

            double value = rawVal.Value;
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                continue;
            }

            result[trimmed] = Math.Max(0.0, value);
        }

        return result;
    }

    private static string[] NormalizeMongoIdList(List<string?>? raw)
    {
        if (raw is not { Count: > 0 })
        {
            return [];
        }

        HashSet<string> set = new(StringComparer.OrdinalIgnoreCase);
        foreach (string? entry in raw)
        {
            if (ConfigLoader.TryParseMongoId(entry, out MongoId id))
            {
                set.Add(id.ToString());
            }
        }

        return set.OrderBy(static id => id, StringComparer.Ordinal).ToArray();
    }

    private static Dictionary<string, double> NormalizeItemMultiplierDictionary(Dictionary<string, double?>? raw)
    {
        Dictionary<string, double> result = new(StringComparer.OrdinalIgnoreCase);
        if (raw == null)
        {
            return result;
        }

        foreach (var (rawKey, rawVal) in raw)
        {
            if (!ConfigLoader.TryParseMongoId(rawKey, out MongoId id))
            {
                continue;
            }

            string idText = id.ToString();
            if (!rawVal.HasValue)
            {
                result.Remove(idText);
                continue;
            }

            double val = rawVal.Value;
            if (double.IsNaN(val) || double.IsInfinity(val))
            {
                continue;
            }

            result[idText] = Math.Clamp(val, 0.0, BoobsConstants.MaxPerItemMultiplier);
        }

        return result;
    }

    private Dictionary<string, string>? TryGetEnglishLocaleDb()
    {
        try
        {
            if (_localeTable?.Global != null
                && _localeTable.Global.TryGetValue("en", out LazyLoad<GlobalLocaleDictionary>? enLazy))
            {
                return enLazy?.Value;
            }
        }
        catch
        {
            // Fall back cleanly to template names or catalog keys if locale DB is unavailable
        }

        return null;
    }

    private static string ResolveItemDisplayName(
        MongoId itemId,
        string fallbackKey,
        Dictionary<string, string>? enLocales,
        Dictionary<MongoId, TemplateItem>? items)
    {
        if (enLocales != null
            && enLocales.TryGetValue($"{itemId} Name", out string? locName)
            && !string.IsNullOrWhiteSpace(locName))
        {
            return locName.Trim();
        }

        if (items != null
            && items.TryGetValue(itemId, out TemplateItem? tpl)
            && !string.IsNullOrWhiteSpace(tpl?.Properties?.Name))
        {
            return tpl.Properties.Name.Trim();
        }

        return fallbackKey;
    }

    private static BoobsCatalogItemKind MapLooseKind(LooseItemCategory category) => category switch
    {
        LooseItemCategory.Grenades => BoobsCatalogItemKind.Grenades,
        LooseItemCategory.UGL => BoobsCatalogItemKind.UGL,
        LooseItemCategory.Flares => BoobsCatalogItemKind.Flares,
        _ => BoobsCatalogItemKind.Grenades
    };

    private static string FormatAmmoTierLabel(AmmoTier tier) => tier switch
    {
        AmmoTier.Crap => "Crap",
        AmmoTier.FleshMedium => "Flesh Med",
        AmmoTier.FleshHigh => "Flesh High",
        AmmoTier.PenMedium => "Pen Med",
        AmmoTier.PenHigh => "Pen High",
        AmmoTier.PenVeryHigh => "Pen Very High",
        AmmoTier.Util => "Utility",
        _ => tier.ToString()
    };

    private static CustomPresetConfig? CloneCustomConfig(CustomPresetConfig? custom)
    {
        if (custom == null)
        {
            return null;
        }

        string json = JsonSerializer.Serialize(custom, WriteOptions);
        return JsonSerializer.Deserialize<CustomPresetConfig>(json, ConfigLoader.JsoncOptions);
    }

    private static JsonObject BuildCanonicalComparisonNode(BoobsConfig config)
    {
        BoobsConfig normalized = CloneRawConfig(config);
        normalized.Schema = null;
        normalized.ConfigVersion = BoobsConstants.CurrentConfigVersion;
        normalized.Preset = ConfigLoader.TryParseNamedEnum(normalized.Preset, ignoreCase: true, out PresetName parsedPreset)
            ? parsedPreset.ToString()
            : normalized.Preset;

        normalized.MapMultipliers = NormalizeMapDictionary(normalized.MapMultipliers)
            .OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static kv => kv.Key, static kv => (double?)kv.Value, StringComparer.OrdinalIgnoreCase);

        normalized.CaliberMultipliers = NormalizeCaliberDictionary(normalized.CaliberMultipliers)
            .OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static kv => kv.Key, static kv => (double?)kv.Value, StringComparer.OrdinalIgnoreCase);

        normalized.ItemMultipliers = NormalizeItemMultiplierDictionary(normalized.ItemMultipliers)
            .OrderBy(static kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(static kv => kv.Key, static kv => (double?)kv.Value, StringComparer.OrdinalIgnoreCase);

        normalized.ExcludedItems = NormalizeMongoIdList(normalized.ExcludedItems).Cast<string?>().ToList();
        normalized.IncludedItems = NormalizeMongoIdList(normalized.IncludedItems).Cast<string?>().ToList();
        normalized.SpawnpointItemBlacklist = normalized.SpawnpointItemBlacklist == null
            ? []
            : NormalizeMongoIdList(normalized.SpawnpointItemBlacklist).Cast<string?>().ToList();

        if (normalized.Custom?.CaliberWeights != null)
        {
            normalized.Custom.CaliberWeights = NormalizeCaliberDictionary(normalized.Custom.CaliberWeights)
                .OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static kv => kv.Key, static kv => (double?)kv.Value, StringComparer.OrdinalIgnoreCase);
        }

        JsonObject obj = JsonSerializer.SerializeToNode(normalized, WriteOptions) as JsonObject ?? [];
        obj.Remove("$schema");
        return obj;
    }

    private static bool AreJsonValuesEquivalent(JsonNode? a, JsonNode? b, bool caseInsensitiveObjectKeys = false)
    {
        if (a is null && b is null)
        {
            return true;
        }

        if (a is null || b is null)
        {
            return false;
        }

        if (a is JsonValue va && b is JsonValue vb
            && va.TryGetValue<double>(out double da)
            && vb.TryGetValue<double>(out double db))
        {
            return NumbersClose(da, db);
        }

        if (a is JsonObject objA && b is JsonObject objB)
        {
            if (objA.Count != objB.Count)
            {
                return false;
            }

            StringComparer comparer = caseInsensitiveObjectKeys ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            Dictionary<string, JsonNode?> lookupB = new(comparer);
            foreach (var (k, v) in objB)
            {
                lookupB[k] = v;
            }

            foreach (var (k, v) in objA)
            {
                if (!lookupB.TryGetValue(k, out JsonNode? valB))
                {
                    return false;
                }

                bool childCaseInsensitive = k is "mapMultipliers" or "caliberMultipliers" or "itemMultipliers" or "caliberWeights";
                if (!AreJsonValuesEquivalent(v, valB, childCaseInsensitive))
                {
                    return false;
                }
            }

            return true;
        }

        if (a is JsonArray arrA && b is JsonArray arrB)
        {
            if (arrA.Count != arrB.Count)
            {
                return false;
            }

            for (int i = 0; i < arrA.Count; i++)
            {
                if (!AreJsonValuesEquivalent(arrA[i], arrB[i]))
                {
                    return false;
                }
            }

            return true;
        }

        return JsonNode.DeepEquals(a, b);
    }

    private static bool NumbersClose(double a, double b) => Math.Abs(a - b) <= 1e-9;

    private static void WriteFileAtomically(string targetPath, string content)
    {
        string? directory = System.IO.Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, content, Utf8NoBom);
            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort cleanup if move succeeded or file is locked
                }
            }
        }
    }
}
