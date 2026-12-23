using System.Globalization;
using System.Text;
using BOOBS.Catalog;
using BOOBS.Core;
using BOOBS.Features;
using BOOBS.Loot;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Web;

namespace BOOBS;

public record ModMetadata : IModMetadata, IModBlazorMetadata
{
    public string ModGuid { get; init; } = BoobsConstants.ModGuid;
    public string Name { get; init; } = BoobsConstants.ModName;
    public string Author { get; init; } = BoobsConstants.ModAuthor;
    public SemanticVersioning.Version Version { get; init; } = new(BoobsConstants.ModVersion);
    public SemanticVersioning.Range SptVersion { get; init; } = new(BoobsConstants.SptVersionRange);
    public List<string>? Incompatibilities { get; init; }
    public Dictionary<string, SemanticVersioning.Range>? ModDependencies { get; init; }
    public string? Url { get; init; } = BoobsConstants.ModUrl;
    public bool HasPrepatcher { get; init; }
    public string License { get; init; } = BoobsConstants.ModLicense;
    public List<string>? Contributors { get; init; } = [.. BoobsConstants.ModContributors];
    public string? WWWRootUrl { get; init; }
    public string? HomePage { get; init; } = BoobsConstants.SicHomePageRoute;
    public string? HomePageDescription { get; init; } = BoobsConstants.SicHomePageDescription;
}

/// <summary>
/// Early startup phase (<c>499,950</c> = <see cref="OnLoadOrder.HandbookCallbacks"/> - <c>50</c>):
/// hydrates curated + auto-discovered playable ammo/loose items and registers deterministic custom
/// ammo boxes before SPT builds Handbook/Trader caches. Always registers templates for all playable
/// ammo even when <c>enabled: false</c> or <c>enableAutoDiscovery: false</c> so profiles holding
/// BOOBS boxes in Stash never fail save load.
/// </summary>
[Injectable(TypePriority = BoobsConstants.EarlyLoadPriority)]
public sealed class BoobsEarlyPlugin : IOnLoad
{
    private readonly IConfigProvider _configProvider;
    private readonly IAmmoCatalogService _ammoCatalogService;
    private readonly ICustomAmmoBoxService _customAmmoBoxService;
    private readonly ISptLogger<BoobsEarlyPlugin> _logger;

    public BoobsEarlyPlugin(
        IConfigProvider configProvider,
        IAmmoCatalogService ammoCatalogService,
        ICustomAmmoBoxService customAmmoBoxService,
        ISptLogger<BoobsEarlyPlugin> logger)
    {
        ArgumentNullException.ThrowIfNull(configProvider);
        ArgumentNullException.ThrowIfNull(ammoCatalogService);
        ArgumentNullException.ThrowIfNull(customAmmoBoxService);
        ArgumentNullException.ThrowIfNull(logger);

        _configProvider = configProvider;
        _ammoCatalogService = ammoCatalogService;
        _customAmmoBoxService = customAmmoBoxService;
        _logger = logger;
    }

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            ResolvedSettings settings = _configProvider.Settings;
            CatalogHydrationDelta delta = _ammoCatalogService.HydrateOrCatchUp();
            BoxRegistrationSummary summary = _customAmmoBoxService.RegisterPendingBoxes();

            if (!settings.Enabled)
            {
                string enabledSource = ConfigLoader.GetSettingSourceFile(settings, "enabled");
                _logger.Warning(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"[{BoobsConstants.ModName}] Mod is disabled in {enabledSource} (enabled: false). Registered {summary.TotalRegisteredCount} custom ammo box template(s) for save-file safety; loose loot spawns will not be modified."));
                return Task.CompletedTask;
            }

            if (settings.DebugLogs)
            {
                _logger.Info(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"[{BoobsConstants.ModName}] Early load complete: {delta.TotalAmmoBoxes} boxed ammo, {delta.TotalLooseItems} ordnance, {summary.NewlyRegisteredCount} custom box(es) registered."));
            }
        }
        catch (Exception ex)
        {
            _logger.Error($"[{BoobsConstants.ModName}] Unhandled error during early initialization: {ex}");
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// Pre-save catch-up phase (<c>599,990</c> = <see cref="OnLoadOrder.SaveCallbacks"/> - <c>10</c>):
/// runs delta catalog hydration and custom box registration immediately before SPT sets
/// <c>CustomItemService.ProfilesLoaded = true</c> at <c>600,000</c>, picking up late modded ammo
/// added in <c>499,951..599,989</c>. Runs even when <c>enabled: false</c> or
/// <c>enableAutoDiscovery: false</c> for save-file safety.
/// </summary>
[Injectable(TypePriority = BoobsConstants.PreSaveCatchupPriority)]
public sealed class BoobsPreSavePlugin : IOnLoad
{
    private readonly IConfigProvider _configProvider;
    private readonly IAmmoCatalogService _ammoCatalogService;
    private readonly ICustomAmmoBoxService _customAmmoBoxService;
    private readonly ISptLogger<BoobsPreSavePlugin> _logger;

    public BoobsPreSavePlugin(
        IConfigProvider configProvider,
        IAmmoCatalogService ammoCatalogService,
        ICustomAmmoBoxService customAmmoBoxService,
        ISptLogger<BoobsPreSavePlugin> logger)
    {
        ArgumentNullException.ThrowIfNull(configProvider);
        ArgumentNullException.ThrowIfNull(ammoCatalogService);
        ArgumentNullException.ThrowIfNull(customAmmoBoxService);
        ArgumentNullException.ThrowIfNull(logger);

        _configProvider = configProvider;
        _ammoCatalogService = ammoCatalogService;
        _customAmmoBoxService = customAmmoBoxService;
        _logger = logger;
    }

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            _ = _configProvider.Settings;
            CatalogHydrationDelta delta = _ammoCatalogService.HydrateOrCatchUp();
            BoxRegistrationSummary summary = _customAmmoBoxService.RegisterPendingBoxes();

            if (summary.NewlyRegisteredCount > 0 || delta.NewLooseItemsAdded > 0)
            {
                _logger.Info(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"[{BoobsConstants.ModName}] Registered {summary.NewlyRegisteredCount} late modded box(es) and {delta.NewLooseItemsAdded} late ordnance item(s) before profile load (totals: {summary.TotalRegisteredCount} boxes, {delta.TotalLooseItems} ordnance)."));
            }
        }
        catch (Exception ex)
        {
            _logger.Error($"[{BoobsConstants.ModName}] Unhandled error during pre-save catch-up: {ex}");
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// Late post-load phase (<c>1,100,000</c> = <see cref="OnLoadOrder.PostLoad"/> + <c>100,000</c>):
/// promotes deferred modded ammo wired at <c>PostLoad</c>, refreshes auto-discovered and modified
/// curated bullet tiers after late ballistics overhauls, attaches <see cref="ILooseLootTransformer"/>
/// across all loaded locations, logs config override diagnostics, and prints a single readiness line.
/// Skipped when <c>enabled: false</c>.
/// </summary>
[Injectable(TypePriority = BoobsConstants.LateLoadPriority)]
public sealed class BoobsLatePlugin : IOnLoad
{
    private const int MaxStartupOverridePreviewEntries = 10;

    private readonly IConfigProvider _configProvider;
    private readonly IAmmoCatalogService _ammoCatalogService;
    private readonly ICustomAmmoBoxService _customAmmoBoxService;
    private readonly ILootWeightCalculator _lootWeightCalculator;
    private readonly ILooseLootTransformer _looseLootTransformer;
    private readonly LocationTable _locationTable;
    private readonly ISptLogger<BoobsLatePlugin> _logger;

    public BoobsLatePlugin(
        IConfigProvider configProvider,
        IAmmoCatalogService ammoCatalogService,
        ICustomAmmoBoxService customAmmoBoxService,
        ILootWeightCalculator lootWeightCalculator,
        ILooseLootTransformer looseLootTransformer,
        LocationTable locationTable,
        ISptLogger<BoobsLatePlugin> logger)
    {
        ArgumentNullException.ThrowIfNull(configProvider);
        ArgumentNullException.ThrowIfNull(ammoCatalogService);
        ArgumentNullException.ThrowIfNull(customAmmoBoxService);
        ArgumentNullException.ThrowIfNull(lootWeightCalculator);
        ArgumentNullException.ThrowIfNull(looseLootTransformer);
        ArgumentNullException.ThrowIfNull(locationTable);
        ArgumentNullException.ThrowIfNull(logger);

        _configProvider = configProvider;
        _ammoCatalogService = ammoCatalogService;
        _customAmmoBoxService = customAmmoBoxService;
        _lootWeightCalculator = lootWeightCalculator;
        _looseLootTransformer = looseLootTransformer;
        _locationTable = locationTable;
        _logger = logger;
    }

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            ResolvedSettings settings = _configProvider.Settings;
            if (!settings.Enabled)
            {
                return Task.CompletedTask;
            }

            int retieredCount = 0;
            try
            {
                retieredCount = _ammoCatalogService.RefreshStatsAtPostLoad();
                if (_ammoCatalogService.PostLoadPromotedCount > 0 && settings.DebugLogs)
                {
                    _logger.Info(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"[{BoobsConstants.ModName}] Activated {_ammoCatalogService.PostLoadPromotedCount} deferred modded ammo item(s) wired at PostLoad."));
                }
            }
            catch (Exception ex)
            {
                _logger.Error($"[{BoobsConstants.ModName}] Error refreshing post-load bullet stats: {ex}");
            }

            int mapCount = 0;
            HashSet<string> loadedMapSlugs = new(StringComparer.OrdinalIgnoreCase);

            foreach (KeyValuePair<string, Location> entry in _locationTable.GetDictionary())
            {
                string mapKey = entry.Key;
                Location? location = entry.Value;
                if (location?.LooseLoot == null)
                {
                    continue;
                }

                string resolvedMapId = !string.IsNullOrWhiteSpace(location.Base?.Id)
                    ? location.Base.Id
                    : mapKey;

                if (MapSlugResolver.IsTutorialMapId(resolvedMapId)
                    || MapSlugResolver.IsTutorialMapId(mapKey))
                {
                    continue;
                }

                MapSlugResolver.CollectMatchableMapSlugs(loadedMapSlugs, resolvedMapId);
                MapSlugResolver.CollectMatchableMapSlugs(loadedMapSlugs, mapKey);

                try
                {
                    _looseLootTransformer.Register(resolvedMapId, location, mapKey);
                    mapCount++;
                }
                catch (Exception ex)
                {
                    _logger.Error($"[{BoobsConstants.ModName}] Failed registering LooseLootTransformer on map '{mapKey}': {ex}");
                }
            }

            try
            {
                LogOverrideDiagnostics(settings, _ammoCatalogService, loadedMapSlugs, mapCount, _logger);
            }
            catch (Exception ex)
            {
                _logger.Error($"[{BoobsConstants.ModName}] Error validating config override diagnostics at PostLoad: {ex}");
            }

            int registeredBoxes = _customAmmoBoxService.RegisteredBoxIds.Count;
            int activeBoxes = registeredBoxes;
            int activeOrdnance = _ammoCatalogService.LooseItems.Count;
            try
            {
                WeightedLootPool activePool = _lootWeightCalculator.ComputePool(settings, partyLevel: null);
                activeBoxes = activePool.AmmoBoxes.Length;
                activeOrdnance = activePool.LooseItems.Length;
            }
            catch (Exception ex)
            {
                _logger.Error($"[{BoobsConstants.ModName}] Error computing active spawn pool counts at PostLoad: {ex}");
            }

            string boxesSummary = activeBoxes == registeredBoxes
                ? string.Create(CultureInfo.InvariantCulture, $"boxes: {registeredBoxes}")
                : string.Create(CultureInfo.InvariantCulture, $"boxes: {registeredBoxes} ({activeBoxes} active)");

            string overrideSuffix = BuildNonDefaultOverrideSuffix(settings);
            string retierSuffix = retieredCount > 0
                ? string.Create(CultureInfo.InvariantCulture, $", retiered: {retieredCount}")
                : string.Empty;

            _logger.Success(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"[{BoobsConstants.ModName}] Ready v{BoobsConstants.ModVersion} (preset: {settings.Preset}, {boxesSummary}, ordnance: {activeOrdnance}, locations: {mapCount}, levelScaling: {(settings.EnableLevelScaling ? "on" : "off")}{overrideSuffix}{retierSuffix})."));
        }
        catch (Exception ex)
        {
            _logger.Error($"[{BoobsConstants.ModName}] Unhandled error during PostLoad initialization: {ex}");
        }

        return Task.CompletedTask;
    }

    private static string BuildNonDefaultOverrideSuffix(ResolvedSettings settings)
    {
        StringBuilder sb = new();
        if (Math.Abs(settings.SpawnChanceMultiplier - BoobsConstants.DefaultSpawnChanceMultiplier) > 1e-9)
        {
            sb.Append(CultureInfo.InvariantCulture, $", mult: {settings.SpawnChanceMultiplier:0.0###}x");
        }

        if (settings.IncludeLooseAmmoSpawnpoints)
        {
            sb.Append(", looseRounds: on");
        }

        if (!settings.EnableAutoDiscovery)
        {
            sb.Append(", autoDiscovery: off");
        }

        List<string>? disabledOrdnance = null;
        if (!settings.EnableGrenades)
        {
            (disabledOrdnance ??= []).Add("grenades");
        }

        if (!settings.EnableUglShells)
        {
            (disabledOrdnance ??= []).Add("UGL");
        }

        if (!settings.EnableFlares)
        {
            (disabledOrdnance ??= []).Add("flares");
        }

        if (disabledOrdnance is { Count: > 0 })
        {
            sb.Append(", disabled: ");
            sb.Append(string.Join('/', disabledOrdnance));
        }

        List<string>? overrides = null;
        if (settings.MapMultipliers.Count > 0)
        {
            (overrides ??= []).Add(FormatCount(settings.MapMultipliers.Count, "map", "maps"));
        }

        if (settings.CaliberMultipliers.Count > 0)
        {
            (overrides ??= []).Add(FormatCount(settings.CaliberMultipliers.Count, "caliber", "calibers"));
        }

        if (settings.ItemMultipliers.Count > 0)
        {
            (overrides ??= []).Add(FormatCount(settings.ItemMultipliers.Count, "item", "items"));
        }

        if (settings.ExcludedItems.Count > 0)
        {
            (overrides ??= []).Add(string.Create(CultureInfo.InvariantCulture, $"{settings.ExcludedItems.Count} excluded"));
        }

        if (settings.IncludedItems.Count > 0)
        {
            (overrides ??= []).Add(string.Create(CultureInfo.InvariantCulture, $"{settings.IncludedItems.Count} included"));
        }

        if (overrides is { Count: > 0 })
        {
            sb.Append(", overrides: ");
            sb.Append(string.Join('/', overrides));
        }

        return sb.ToString();
    }

    private static string FormatCount(int count, string singular, string plural) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? singular : plural)}");

    private static void LogOverrideDiagnostics(
        ResolvedSettings settings,
        IAmmoCatalogService ammoCatalog,
        HashSet<string> loadedMapSlugs,
        int mapCount,
        ISptLogger<BoobsLatePlugin> logger)
    {
        if (mapCount > 0 && settings.MapMultipliers.Count > 0)
        {
            List<string> mapCandidates = BuildMapSuggestionCandidates(loadedMapSlugs);
            foreach (string configuredMapKey in settings.MapMultipliers.Keys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase))
            {
                if (!loadedMapSlugs.Contains(configuredMapKey))
                {
                    string mapSource = ConfigLoader.GetMapMultiplierSourceFile(settings, configuredMapKey);
                    string? mapSuggestion = IsKnownVanillaMapSlugOrAlias(configuredMapKey)
                        ? null
                        : ConfigLoader.SuggestClosestKey(configuredMapKey, mapCandidates);
                    string didYouMean = mapSuggestion != null && !string.Equals(mapSuggestion, configuredMapKey, StringComparison.OrdinalIgnoreCase)
                        ? $" (did you mean '{mapSuggestion}'?)"
                        : string.Empty;
                    logger.Warning(
                        $"[{BoobsConstants.ModName}] mapMultipliers entry '{configuredMapKey}' in {mapSource} did not match any loaded map{didYouMean} (check spelling or use a valid slug like 'customs', 'factory', 'streets', 'reserve', 'ground_zero', 'labs', or a loaded modded map ID).");
                }
            }
        }

        bool hasHydratedCatalog = ammoCatalog.AmmoBoxes.Count > 0 || ammoCatalog.LooseItems.Count > 0;
        if (hasHydratedCatalog && (settings.CaliberMultipliers.Count > 0 || settings.Preset == PresetName.Custom))
        {
            HashSet<string> knownCalibers = new(StringComparer.OrdinalIgnoreCase)
            {
                nameof(LooseItemCategory.Grenades),
                nameof(LooseItemCategory.UGL),
                nameof(LooseItemCategory.Flares)
            };

            foreach (ResolvedAmmoBox box in ammoCatalog.AmmoBoxes)
            {
                knownCalibers.Add(box.Caliber);
            }

            string[] sortedKnownCalibers = knownCalibers
                .OrderBy(static k => k, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            foreach (KeyValuePair<string, double> kv in settings.CaliberMultipliers.OrderBy(static e => e.Key, StringComparer.OrdinalIgnoreCase))
            {
                string calSource = ConfigLoader.GetCaliberMultiplierSourceFile(settings, kv.Key);
                if (!knownCalibers.Contains(kv.Key))
                {
                    string calHint = BuildCaliberKeyHint(kv.Key, ammoCatalog, sortedKnownCalibers);
                    logger.Warning(
                        $"[{BoobsConstants.ModName}] caliberMultipliers entry '{kv.Key}' in {calSource} did not match any known caliber or ordnance category{calHint} (check spelling or confirm the modded caliber is loaded).");
                    continue;
                }

                if (kv.Value > 0.0 && IsDisabledLooseCategory(kv.Key, settings))
                {
                    logger.Warning(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"[{BoobsConstants.ModName}] caliberMultipliers in {calSource} sets '{kv.Key}' = {kv.Value:0.0###}x, but that category is currently disabled in config."));
                }
            }

            if (settings.Preset == PresetName.Custom)
            {
                foreach (KeyValuePair<string, double> kv in settings.CaliberWeights.OrderBy(static e => e.Key, StringComparer.OrdinalIgnoreCase))
                {
                    string fieldPath = $"custom.caliberWeights.{kv.Key.Trim()}";
                    string weightSource = ConfigLoader.GetSettingSourceFile(settings, fieldPath);
                    if (!knownCalibers.Contains(kv.Key))
                    {
                        string calHint = BuildCaliberKeyHint(kv.Key, ammoCatalog, sortedKnownCalibers);
                        logger.Warning(
                            $"[{BoobsConstants.ModName}] custom.caliberWeights entry '{kv.Key}' in {weightSource} did not match any known caliber or ordnance category{calHint} (check spelling or confirm the modded caliber is loaded).");
                        continue;
                    }

                    if (kv.Value > 0.0 && IsDisabledLooseCategory(kv.Key, settings))
                    {
                        bool isExplicitOverride = ConfigLoader.IsSettingFromUserOverlay(settings, fieldPath)
                            || !BoobsConstants.BalancedCaliberWeights.TryGetValue(kv.Key, out double baselineWeight)
                            || Math.Abs(kv.Value - baselineWeight) > 1e-9;
                        if (isExplicitOverride)
                        {
                            logger.Warning(
                                string.Create(
                                    CultureInfo.InvariantCulture,
                                    $"[{BoobsConstants.ModName}] custom.caliberWeights in {weightSource} sets '{kv.Key}' = {kv.Value:0.0###}x, but that category is currently disabled in config."));
                        }
                    }
                }
            }
        }

        if (settings.ExcludedItems.Count == 0
            && settings.IncludedItems.Count == 0
            && settings.ItemMultipliers.Count == 0)
        {
            return;
        }

        List<string> unresolvedIds = [];
        HashSet<MongoId> activeRequiredIds = [.. settings.IncludedItems, .. settings.ItemMultipliers.Keys];
        foreach (MongoId id in settings.ExcludedItems
                     .Concat(settings.IncludedItems)
                     .Concat(settings.ItemMultipliers.Keys)
                     .Distinct()
                     .OrderBy(static id => id.ToString(), StringComparer.Ordinal))
        {
            bool known = activeRequiredIds.Contains(id)
                ? (ammoCatalog.AmmoBoxesByBoxId.ContainsKey(id)
                    || ammoCatalog.AmmoBoxesByBulletId.ContainsKey(id)
                    || ammoCatalog.LooseItemsByItemId.ContainsKey(id))
                : (ammoCatalog.AllTemplateAmmoBoxesByBoxId.ContainsKey(id)
                    || ammoCatalog.AllTemplateAmmoBoxesByBulletId.ContainsKey(id)
                    || ammoCatalog.LooseItemsByItemId.ContainsKey(id));

            if (!known)
            {
                string itemSource = ResolveUnresolvedItemSourceLabel(settings, id);
                unresolvedIds.Add($"'{id}' ({itemSource})");
            }
        }

        if (unresolvedIds.Count > 0)
        {
            logger.Warning(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"[{BoobsConstants.ModName}] Per-item override ID(s) did not match any known bullet, custom ammo box, or ordnance item ({unresolvedIds.Count}): {FormatBoundedList(unresolvedIds)}. Check that each 24-hex ID matches a loaded bullet template, BOOBS custom box ID, or grenade/UGL/flare template."));
        }

        List<string> conflictingOverrides = [];
        foreach (KeyValuePair<MongoId, double> kv in settings.ItemMultipliers.OrderBy(static e => e.Key.ToString(), StringComparer.Ordinal))
        {
            MongoId id = kv.Key;
            MongoId? excludedId = null;

            if (settings.ExcludedItems.Contains(id))
            {
                excludedId = id;
            }
            else if (ammoCatalog.AmmoBoxesByBoxId.TryGetValue(id, out ResolvedAmmoBox? byBox)
                     && settings.ExcludedItems.Contains(byBox.BulletId))
            {
                excludedId = byBox.BulletId;
            }
            else if (ammoCatalog.AmmoBoxesByBulletId.TryGetValue(id, out ResolvedAmmoBox? byBullet)
                     && settings.ExcludedItems.Contains(byBullet.BoxMongoId))
            {
                excludedId = byBullet.BoxMongoId;
            }

            if (excludedId.HasValue)
            {
                string multSource = ConfigLoader.GetSettingSourceFile(settings, $"itemMultipliers.{id}");
                string exclSource = ResolveExclusionSourceFile(settings, excludedId.Value);
                string formattedConflict = string.Equals(multSource, exclSource, StringComparison.Ordinal)
                    ? string.Create(CultureInfo.InvariantCulture, $"'{id}' ({kv.Value:0.0###}x in {multSource})")
                    : string.Create(CultureInfo.InvariantCulture, $"'{id}' ({kv.Value:0.0###}x in {multSource}, excluded in {exclSource})");
                conflictingOverrides.Add(formattedConflict);
            }
        }

        if (conflictingOverrides.Count > 0)
        {
            logger.Warning(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"[{BoobsConstants.ModName}] itemMultipliers entry/entries are also excluded via excludedItems (exclusion wins, weight = 0): {FormatBoundedList(conflictingOverrides)}."));
        }
    }

    private static List<string> BuildMapSuggestionCandidates(HashSet<string> loadedMapSlugs)
    {
        List<string> ordered = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        void AddIfLoaded(string candidate)
        {
            if (!string.IsNullOrWhiteSpace(candidate)
                && loadedMapSlugs.Contains(candidate)
                && seen.Add(candidate))
            {
                ordered.Add(candidate);
            }
        }

        AddIfLoaded("factory");
        AddIfLoaded("labs");
        foreach (string friendly in MapSlugResolver.PlayableLocationIdToFriendlySlug.Values.OrderBy(static s => s, StringComparer.OrdinalIgnoreCase))
        {
            AddIfLoaded(friendly);
        }

        foreach (string rawId in MapSlugResolver.PlayableLocationIdToFriendlySlug.Keys.OrderBy(static s => s, StringComparer.OrdinalIgnoreCase))
        {
            AddIfLoaded(rawId);
        }

        foreach (string loaded in loadedMapSlugs.OrderBy(static s => s, StringComparer.OrdinalIgnoreCase))
        {
            AddIfLoaded(loaded);
        }

        return ordered;
    }

    private static bool IsKnownVanillaMapSlugOrAlias(string rawKey)
    {
        string trimmed = rawKey.Trim();
        if (string.Equals(trimmed, "factory", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string normalized = MapSlugResolver.NormalizeLocationId(trimmed);
        string canonical = MapSlugResolver.CanonicalizeMapSlug(normalized);
        return !string.Equals(canonical, normalized, StringComparison.OrdinalIgnoreCase)
            || MapSlugResolver.PlayableLocationIdToFriendlySlug.Values.Contains(canonical, StringComparer.OrdinalIgnoreCase);
    }

    private static string BuildCaliberKeyHint(
        string rawKey,
        IAmmoCatalogService ammoCatalog,
        IReadOnlyList<string> sortedKnownCalibers)
    {
        string trimmed = rawKey.Trim();
        if (string.Equals(trimmed, "shell", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "shells", StringComparison.OrdinalIgnoreCase))
        {
            return " (did you mean 'UGL' for underbarrel grenade shells, or '12x70'/'20x70'/'23x75' for shotgun shells?)";
        }

        if (trimmed.Contains("ugl", StringComparison.OrdinalIgnoreCase))
        {
            return " (did you mean 'UGL'?)";
        }

        if (ammoCatalog.CuratedCatalog.CaliberAliases.TryGetValue(trimmed, out string? mappedCaliber))
        {
            return $" (did you mean '{mappedCaliber}'?)";
        }

        string? closest = ConfigLoader.SuggestClosestKey(trimmed, sortedKnownCalibers);
        return closest != null
            ? $" (did you mean '{closest}'?)"
            : string.Empty;
    }

    private static string ResolveExclusionSourceFile(ResolvedSettings settings, MongoId excludedId) =>
        ConfigLoader.IsSettingFromUserOverlay(settings, $"excludedItems.{excludedId}")
        || (!settings.ItemMultipliers.ContainsKey(excludedId)
            && ConfigLoader.IsSettingFromUserOverlay(settings, $"itemMultipliers.{excludedId}"))
            ? "config.user.jsonc"
            : "config.jsonc";

    private static string ResolveUnresolvedItemSourceLabel(ResolvedSettings settings, MongoId id)
    {
        bool fromBase = false;
        bool fromUser = false;

        void RecordSource(string sourceFile)
        {
            if (string.Equals(sourceFile, "config.user.jsonc", StringComparison.Ordinal))
            {
                fromUser = true;
            }
            else
            {
                fromBase = true;
            }
        }

        if (settings.ExcludedItems.Contains(id))
        {
            RecordSource(ResolveExclusionSourceFile(settings, id));
        }

        if (settings.IncludedItems.Contains(id))
        {
            RecordSource(ConfigLoader.GetSettingSourceFile(settings, $"includedItems.{id}"));
        }

        if (settings.ItemMultipliers.ContainsKey(id))
        {
            RecordSource(ConfigLoader.GetSettingSourceFile(settings, $"itemMultipliers.{id}"));
        }

        return (fromBase, fromUser) switch
        {
            (true, true) => "config.jsonc, config.user.jsonc",
            (false, true) => "config.user.jsonc",
            _ => "config.jsonc"
        };
    }

    private static bool IsDisabledLooseCategory(string key, ResolvedSettings settings) =>
        (string.Equals(key, nameof(LooseItemCategory.Grenades), StringComparison.OrdinalIgnoreCase) && !settings.EnableGrenades)
        || (string.Equals(key, nameof(LooseItemCategory.UGL), StringComparison.OrdinalIgnoreCase) && !settings.EnableUglShells)
        || (string.Equals(key, nameof(LooseItemCategory.Flares), StringComparison.OrdinalIgnoreCase) && !settings.EnableFlares);

    private static string FormatBoundedList(List<string> items)
    {
        if (items.Count <= MaxStartupOverridePreviewEntries)
        {
            return string.Join(", ", items);
        }

        int extra = items.Count - MaxStartupOverridePreviewEntries;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{string.Join(", ", items.Take(MaxStartupOverridePreviewEntries))}, (+{extra} more)");
    }
}
