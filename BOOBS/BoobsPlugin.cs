using System.Globalization;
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

namespace BOOBS;

public record ModMetadata : IModMetadata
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
                _logger.Warning(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"[{BoobsConstants.ModName}] Mod is disabled in config.jsonc (enabled: false). Registered {summary.TotalRegisteredCount} custom ammo box template(s) for save-file safety; loose loot spawns will not be modified."));
                return Task.CompletedTask;
            }

            if (settings.DebugLogs)
            {
                _logger.Info(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"[{BoobsConstants.ModName}] Early load complete: {delta.TotalAmmoBoxes} boxed ammo, {delta.TotalLooseItems} loose items, {summary.NewlyRegisteredCount} custom box(es) registered."));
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
            ResolvedSettings settings = _configProvider.Settings;
            CatalogHydrationDelta delta = _ammoCatalogService.HydrateOrCatchUp();
            BoxRegistrationSummary summary = _customAmmoBoxService.RegisterPendingBoxes();

            if (summary.NewlyRegisteredCount > 0 || delta.NewLooseItemsAdded > 0 || settings.DebugLogs)
            {
                _logger.Info(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"[{BoobsConstants.ModName}] Pre-save catch-up registered {summary.NewlyRegisteredCount} late modded box(es) and {delta.NewLooseItemsAdded} late loose item(s) (totals: {summary.TotalRegisteredCount} boxes, {delta.TotalLooseItems} loose items)."));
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
/// Late post-load phase (<c>1,000,000</c> = <see cref="OnLoadOrder.PostLoad"/>):
/// refreshes auto-discovered and modified curated bullet tiers after late rebalance mods, attaches
/// <see cref="ILooseLootTransformer"/> across all loaded locations, logs config override diagnostics,
/// and prints a single readiness line. Skipped when <c>enabled: false</c>.
/// </summary>
[Injectable(TypePriority = BoobsConstants.LateLoadPriority)]
public sealed class BoobsLatePlugin : IOnLoad
{
    private const int MaxStartupOverridePreviewEntries = 10;

    private readonly IConfigProvider _configProvider;
    private readonly IAmmoCatalogService _ammoCatalogService;
    private readonly ICustomAmmoBoxService _customAmmoBoxService;
    private readonly ILooseLootTransformer _looseLootTransformer;
    private readonly LocationTable _locationTable;
    private readonly ISptLogger<BoobsLatePlugin> _logger;

    public BoobsLatePlugin(
        IConfigProvider configProvider,
        IAmmoCatalogService ammoCatalogService,
        ICustomAmmoBoxService customAmmoBoxService,
        ILooseLootTransformer looseLootTransformer,
        LocationTable locationTable,
        ISptLogger<BoobsLatePlugin> logger)
    {
        ArgumentNullException.ThrowIfNull(configProvider);
        ArgumentNullException.ThrowIfNull(ammoCatalogService);
        ArgumentNullException.ThrowIfNull(customAmmoBoxService);
        ArgumentNullException.ThrowIfNull(looseLootTransformer);
        ArgumentNullException.ThrowIfNull(locationTable);
        ArgumentNullException.ThrowIfNull(logger);

        _configProvider = configProvider;
        _ammoCatalogService = ammoCatalogService;
        _customAmmoBoxService = customAmmoBoxService;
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

            string retierSuffix = retieredCount > 0
                ? string.Create(CultureInfo.InvariantCulture, $", retiered: {retieredCount}")
                : string.Empty;

            _logger.Success(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"[{BoobsConstants.ModName}] Ready v{BoobsConstants.ModVersion} (preset: {settings.Preset}, boxes: {_customAmmoBoxService.RegisteredBoxIds.Count}, loose: {_ammoCatalogService.LooseItems.Count}, locations: {mapCount}, levelScaling: {(settings.EnableLevelScaling ? "on" : "off")}{retierSuffix})."));
        }
        catch (Exception ex)
        {
            _logger.Error($"[{BoobsConstants.ModName}] Unhandled error during PostLoad initialization: {ex}");
        }

        return Task.CompletedTask;
    }

    private static void LogOverrideDiagnostics(
        ResolvedSettings settings,
        IAmmoCatalogService ammoCatalog,
        HashSet<string> loadedMapSlugs,
        int mapCount,
        ISptLogger<BoobsLatePlugin> logger)
    {
        if (mapCount > 0 && settings.MapMultipliers.Count > 0)
        {
            foreach (string configuredMapKey in settings.MapMultipliers.Keys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase))
            {
                if (!loadedMapSlugs.Contains(configuredMapKey))
                {
                    string mapSource = ConfigLoader.GetMapMultiplierSourceFile(settings, configuredMapKey);
                    logger.Warning(
                        $"[{BoobsConstants.ModName}] mapMultipliers entry '{configuredMapKey}' in {mapSource} did not match any loaded location in LocationTable (check spelling or use a valid slug like 'customs', 'streets', 'reserve', 'ground_zero', or a loaded modded map ID).");
                }
            }
        }

        if (settings.CaliberMultipliers.Count > 0)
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

            foreach (KeyValuePair<string, double> kv in settings.CaliberMultipliers.OrderBy(static e => e.Key, StringComparer.OrdinalIgnoreCase))
            {
                string calSource = ConfigLoader.GetCaliberMultiplierSourceFile(settings, kv.Key);
                if (!knownCalibers.Contains(kv.Key))
                {
                    logger.Warning(
                        $"[{BoobsConstants.ModName}] caliberMultipliers entry '{kv.Key}' in {calSource} did not match any hydrated caliber or loose category (check spelling or confirm the modded caliber is loaded).");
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
                unresolvedIds.Add($"'{id}'");
            }
        }

        if (unresolvedIds.Count > 0)
        {
            logger.Warning(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"[{BoobsConstants.ModName}] Per-item override ID(s) absent from hydrated AmmoCatalog ({unresolvedIds.Count}): {FormatBoundedList(unresolvedIds)}. Check that each 24-hex ID matches a bullet template, custom BOOBS box MongoID, or loose grenade/UGL/flare template."));
        }

        List<string> conflictingOverrides = [];
        foreach (KeyValuePair<MongoId, double> kv in settings.ItemMultipliers.OrderBy(static e => e.Key.ToString(), StringComparer.Ordinal))
        {
            MongoId id = kv.Key;
            bool directConflict = settings.ExcludedItems.Contains(id);
            bool siblingConflict = false;

            if (!directConflict && ammoCatalog.AmmoBoxesByBoxId.TryGetValue(id, out ResolvedAmmoBox? byBox))
            {
                siblingConflict = settings.ExcludedItems.Contains(byBox.BulletId);
            }
            else if (!directConflict && ammoCatalog.AmmoBoxesByBulletId.TryGetValue(id, out ResolvedAmmoBox? byBullet))
            {
                siblingConflict = settings.ExcludedItems.Contains(byBullet.BoxMongoId);
            }

            if (directConflict || siblingConflict)
            {
                conflictingOverrides.Add(
                    string.Create(CultureInfo.InvariantCulture, $"'{id}' ({kv.Value:0.0###}x)"));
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
