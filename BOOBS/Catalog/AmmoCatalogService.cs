using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text;
using BOOBS.Core;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Tables;

namespace BOOBS.Catalog;

public sealed record ResolvedAmmoBox(
    string Key,
    MongoId BoxMongoId,
    MongoId BulletId,
    string Caliber,
    string BoxType,
    int BulletCount,
    AmmoTier Tier,
    bool IsCurated)
{
    public AmmoCategoryType CategoryType =>
        string.Equals(BoxType, "Shell", StringComparison.OrdinalIgnoreCase)
            ? AmmoCategoryType.Shell
            : AmmoCategoryType.Default;
}

public sealed record ResolvedLooseItem(
    string Key,
    MongoId ItemId,
    LooseItemCategory Category,
    LooseItemTier Tier,
    bool IsCurated);

public sealed record CatalogHydrationDelta(
    int NewAmmoBoxesAdded,
    int NewLooseItemsAdded,
    int TotalAmmoBoxes,
    int TotalLooseItems);

public interface IAmmoCatalogService
{
    CuratedCatalog CuratedCatalog { get; }
    IReadOnlyList<ResolvedAmmoBox> AmmoBoxes { get; }
    IReadOnlyList<ResolvedAmmoBox> AllTemplateAmmoBoxes => AmmoBoxes;
    IReadOnlyList<ResolvedLooseItem> LooseItems { get; }
    FrozenDictionary<MongoId, ResolvedAmmoBox> AmmoBoxesByBoxId { get; }
    FrozenDictionary<MongoId, ResolvedAmmoBox> AmmoBoxesByBulletId { get; }
    FrozenDictionary<MongoId, ResolvedAmmoBox> AllTemplateAmmoBoxesByBoxId => AmmoBoxesByBoxId;
    FrozenDictionary<MongoId, ResolvedAmmoBox> AllTemplateAmmoBoxesByBulletId => AmmoBoxesByBulletId;
    FrozenDictionary<MongoId, ResolvedLooseItem> LooseItemsByItemId { get; }
    int PostLoadPromotedCount => 0;
    CatalogHydrationDelta HydrateOrCatchUp();
    int RefreshStatsAtPostLoad();
}

/// <summary>
/// Consolidates the 186 curated ammo boxes and 32 curated loose items with
/// playable SPT 5.0+ / modded auto-discovery, delta catch-up before <c>SaveCallbacks</c>,
/// and post-load stat tier refreshes.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed class AmmoCatalogService : IAmmoCatalogService
{
    private const int MaxWeaponSlotTraversalDepth = 4;

    private static readonly MongoId ShotgunBaseclassId = new("5447b6094bdc2dc3278b4567");
    private static readonly MongoId LauncherModBaseclassId = new("55818b014bdc2ddc698b456b");
    private static readonly MongoId AirsoftBbItemId = new("6241c316234b593b5676b637");

    private readonly record struct CuratedBulletBaseline(
        int PenetrationPower,
        double TotalDamage,
        bool IsLightAndSoundShot,
        AmmoTier BaselineAutoTier);

    private readonly record struct WeaponSlotWalkContext(
        Dictionary<MongoId, TemplateItem> Items,
        TemplateTraversal Traversal,
        Dictionary<(MongoId ModId, bool IsLauncher, bool IsShotgun), int> VisitedModMinDepth,
        Dictionary<MongoId, bool> CompatibleMagazines,
        HashSet<MongoId> ShotgunMagazines,
        HashSet<MongoId> NonShotgunMagazines,
        HashSet<MongoId> CompatibleLauncherMods,
        HashSet<MongoId> StandardGunAmmo,
        HashSet<MongoId> LauncherAmmo,
        HashSet<MongoId> ShotgunGunAmmo,
        HashSet<MongoId> NonShotgunGunAmmo);

    private static readonly FrozenSet<string> StationaryCalibers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Caliber127x108",
        "Caliber30x29"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ExcludedAmmoCalibers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Caliber127x108",
        "Caliber30x29",
        "Caliber725",
        "Caliber6mm"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private sealed record CatalogStateSnapshot(
        ImmutableArray<ResolvedAmmoBox> AmmoBoxes,
        ImmutableArray<ResolvedAmmoBox> AllTemplateAmmoBoxes,
        ImmutableArray<ResolvedLooseItem> LooseItems,
        FrozenDictionary<MongoId, ResolvedAmmoBox> AmmoBoxesByBoxId,
        FrozenDictionary<MongoId, ResolvedAmmoBox> AmmoBoxesByBulletId,
        FrozenDictionary<MongoId, ResolvedAmmoBox> AllTemplateAmmoBoxesByBoxId,
        FrozenDictionary<MongoId, ResolvedAmmoBox> AllTemplateAmmoBoxesByBulletId,
        FrozenDictionary<MongoId, ResolvedLooseItem> LooseItemsByItemId,
        FrozenSet<MongoId> PlayableAmmoIds,
        FrozenSet<MongoId> RejectedAmmoIds);

    private static readonly CatalogStateSnapshot EmptyState = new(
        [],
        [],
        [],
        FrozenDictionary<MongoId, ResolvedAmmoBox>.Empty,
        FrozenDictionary<MongoId, ResolvedAmmoBox>.Empty,
        FrozenDictionary<MongoId, ResolvedAmmoBox>.Empty,
        FrozenDictionary<MongoId, ResolvedAmmoBox>.Empty,
        FrozenDictionary<MongoId, ResolvedLooseItem>.Empty,
        FrozenSet<MongoId>.Empty,
        FrozenSet<MongoId>.Empty);

    private readonly Lock _sync = new();
    private readonly IConfigProvider _configProvider;
    private readonly TemplateTable _templateTable;
    private readonly ISptLogger<AmmoCatalogService> _logger;
    private readonly DeterministicIdGenerator _idGenerator;
    private readonly FrozenDictionary<string, string> _caliberDefaultBoxTypes;
    private readonly FrozenDictionary<string, int> _caliberSiblingMedianCapacities;

    private readonly List<ResolvedAmmoBox> _orderedBoxes = [];
    private readonly List<ResolvedAmmoBox> _allTemplateBoxes = [];
    private readonly List<ResolvedLooseItem> _orderedLooseItems = [];
    private readonly Dictionary<MongoId, int> _boxIndexByBulletId = [];
    private readonly Dictionary<MongoId, int> _allTemplateBoxIndexByBulletId = [];
    private readonly Dictionary<MongoId, CuratedBulletBaseline> _curatedBulletBaselines = [];
    private readonly Dictionary<MongoId, int> _looseIndexByItemId = [];
    private readonly HashSet<string> _usedBoxKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _usedLooseKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<MongoId> _deferredCandidateBulletIds = [];
    private int _postLoadPromotedCount;

    private CatalogStateSnapshot _snapshot = EmptyState;

    public CuratedCatalog CuratedCatalog { get; }
    public IReadOnlyList<ResolvedAmmoBox> AmmoBoxes => Volatile.Read(ref _snapshot).AmmoBoxes;
    public IReadOnlyList<ResolvedAmmoBox> AllTemplateAmmoBoxes => Volatile.Read(ref _snapshot).AllTemplateAmmoBoxes;
    public IReadOnlyList<ResolvedLooseItem> LooseItems => Volatile.Read(ref _snapshot).LooseItems;
    public FrozenDictionary<MongoId, ResolvedAmmoBox> AmmoBoxesByBoxId => Volatile.Read(ref _snapshot).AmmoBoxesByBoxId;
    public FrozenDictionary<MongoId, ResolvedAmmoBox> AmmoBoxesByBulletId => Volatile.Read(ref _snapshot).AmmoBoxesByBulletId;
    public FrozenDictionary<MongoId, ResolvedAmmoBox> AllTemplateAmmoBoxesByBoxId => Volatile.Read(ref _snapshot).AllTemplateAmmoBoxesByBoxId;
    public FrozenDictionary<MongoId, ResolvedAmmoBox> AllTemplateAmmoBoxesByBulletId => Volatile.Read(ref _snapshot).AllTemplateAmmoBoxesByBulletId;
    public FrozenDictionary<MongoId, ResolvedLooseItem> LooseItemsByItemId => Volatile.Read(ref _snapshot).LooseItemsByItemId;
    public IReadOnlySet<MongoId> PlayableAmmoIds => Volatile.Read(ref _snapshot).PlayableAmmoIds;
    public IReadOnlySet<MongoId> RejectedAmmoIds => Volatile.Read(ref _snapshot).RejectedAmmoIds;
    public int PostLoadPromotedCount => Volatile.Read(ref _postLoadPromotedCount);

    public AmmoCatalogService(
        IConfigProvider configProvider,
        TemplateTable templateTable,
        ISptLogger<AmmoCatalogService> logger)
    {
        ArgumentNullException.ThrowIfNull(configProvider);
        ArgumentNullException.ThrowIfNull(templateTable);
        ArgumentNullException.ThrowIfNull(logger);

        _configProvider = configProvider;
        _templateTable = templateTable;
        _logger = logger;

        CuratedCatalog = CuratedCatalogLoader.Load(
            configProvider.ModDirectory,
            msg => _logger.Warning(msg));
        _idGenerator = new DeterministicIdGenerator(CuratedCatalog);
        (_caliberDefaultBoxTypes, _caliberSiblingMedianCapacities) = PrecomputeCaliberSiblingDefaults(CuratedCatalog);
    }

    public CatalogHydrationDelta HydrateOrCatchUp()
    {
        lock (_sync)
        {
            ResolvedSettings settings = _configProvider.Settings;
            Dictionary<MongoId, TemplateItem> items = _templateTable.Items;
            TemplateTraversal traversal = new(items);
            Dictionary<MongoId, double> handbookPrices = BuildHandbookPriceLookup(_templateTable.Handbook);

            var (standardGunAmmo, launcherAmmo, rawShotgunWeaponCalibers, shotgunOnlyGunAmmo) =
                BuildPlayableAmmoReferenceSets(items, traversal);

            int newBoxes = 0;
            int newLoose = 0;

            // 1. Always register curated Classic ammo boxes present in TemplateTable.Items (100% save-file safety).
            foreach (CuratedAmmoBox curated in CuratedCatalog.AmmoBoxes)
            {
                if (_allTemplateBoxIndexByBulletId.ContainsKey(curated.BulletId))
                {
                    continue;
                }

                if (!items.TryGetValue(curated.BulletId, out TemplateItem? curatedBulletTpl))
                {
                    _logger.Warning(
                        $"[{BoobsConstants.ModName}] Curated bullet '{curated.Key}' ({curated.BulletId}) was not found in TemplateTable.Items.");
                    continue;
                }

                MongoId boxId = _idGenerator.GetOrAssignBoxId(curated.BulletId, items);
                ResolvedAmmoBox curatedResolved = new(
                    Key: curated.Key,
                    BoxMongoId: boxId,
                    BulletId: curated.BulletId,
                    Caliber: curated.Caliber,
                    BoxType: curated.BoxType,
                    BulletCount: curated.BulletCount,
                    Tier: curated.Tier,
                    IsCurated: true);
                _curatedBulletBaselines[curated.BulletId] = CaptureCuratedBulletBaseline(
                    curatedBulletTpl,
                    curatedResolved.CategoryType);
                AddBoxLocked(curatedResolved, includeInActiveLootPool: true);
                newBoxes++;
            }

            // 2. Register curated loose items present in TemplateTable.Items.
            foreach (CuratedLooseItem curatedLoose in CuratedCatalog.LooseItems)
            {
                if (_looseIndexByItemId.ContainsKey(curatedLoose.ItemId))
                {
                    continue;
                }

                if (!items.ContainsKey(curatedLoose.ItemId))
                {
                    _logger.Warning(
                        $"[{BoobsConstants.ModName}] Curated loose item '{curatedLoose.Key}' ({curatedLoose.ItemId}) was not found in TemplateTable.Items.");
                    continue;
                }

                AddLooseItemLocked(new ResolvedLooseItem(
                    Key: curatedLoose.Key,
                    ItemId: curatedLoose.ItemId,
                    Category: curatedLoose.Category,
                    Tier: curatedLoose.Tier,
                    IsCurated: true));
                newLoose++;
            }

            // 3. Evaluate all concrete AMMO templates in deterministic MongoId order.
            //    Always discover playable AMMO templates for custom box registration (save-file safety
            //    even when enableAutoDiscovery: false), while gating active loot-pool inclusion below.
            HashSet<MongoId> playableAmmoIds = [];
            HashSet<MongoId> rejectedAmmoIds = [];
            HashSet<string> shotgunCalibers = new(StringComparer.OrdinalIgnoreCase);
            foreach (string rawShotgunCal in rawShotgunWeaponCalibers)
            {
                shotgunCalibers.Add(ResolveCanonicalCaliber(rawShotgunCal));
            }

            KeyValuePair<MongoId, TemplateItem>[] sortedItems = [.. items.OrderBy(static kv => kv.Key)];
            List<(MongoId Id, TemplateItem Tpl, bool ExplicitlyIncludedByBullet)> uncuratedPlayableAmmo = [];
            List<(MongoId Id, TemplateItem Tpl, bool ExplicitlyIncludedByBullet)> promotedDeferredAmmo = [];
            List<(MongoId Id, TemplateItem Tpl)> deferredBoxCandidates = [];
            bool hasIncludedItems = settings.IncludedItems.Count > 0;

            foreach (var (id, tpl) in sortedItems)
            {
                if (!traversal.IsConcreteItemDescendantOf(id, tpl, BoobsConstants.AmmoBaseclassId))
                {
                    continue;
                }

                bool explicitlyIncludedByBullet = hasIncludedItems && settings.IncludedItems.Contains(id);
                bool explicitlyIncludedByBox = !explicitlyIncludedByBullet
                    && hasIncludedItems
                    && !IsLooseAmmoCaliberOrLauncherOnly(id, tpl, standardGunAmmo, launcherAmmo)
                    && settings.IncludedItems.Contains(_idGenerator.PeekBoxId(id, items));
                bool eligible = explicitlyIncludedByBullet
                    || explicitlyIncludedByBox
                    || IsAutoEligiblePlayableAmmo(id, tpl, handbookPrices, standardGunAmmo, launcherAmmo);

                if (!eligible)
                {
                    rejectedAmmoIds.Add(id);
                    if (!_allTemplateBoxIndexByBulletId.ContainsKey(id)
                        && !_looseIndexByItemId.ContainsKey(id)
                        && IsDeferredBoxCandidate(id, tpl, handbookPrices))
                    {
                        deferredBoxCandidates.Add((id, tpl));
                    }

                    continue;
                }

                playableAmmoIds.Add(id);

                string rawCal = tpl.Properties?.Caliber?.Trim() ?? string.Empty;
                string canonicalCal = ResolveCanonicalCaliber(rawCal);
                if (string.Equals(tpl.Properties?.AmmoType, "buckshot", StringComparison.OrdinalIgnoreCase)
                    || shotgunOnlyGunAmmo.Contains(id)
                    || HasShotgunCaliberHint(rawCal, canonicalCal))
                {
                    shotgunCalibers.Add(canonicalCal);
                }

                if (_deferredCandidateBulletIds.Contains(id))
                {
                    promotedDeferredAmmo.Add((id, tpl, explicitlyIncludedByBullet));
                    continue;
                }

                if (_allTemplateBoxIndexByBulletId.ContainsKey(id) || _looseIndexByItemId.ContainsKey(id))
                {
                    continue;
                }

                uncuratedPlayableAmmo.Add((id, tpl, explicitlyIncludedByBullet));
            }

            // 4a. Promote any deferred candidates that became weapon-referenced between early load and catch-up.
            foreach (var (bulletId, bulletTpl, explicitlyIncludedByBullet) in promotedDeferredAmmo)
            {
                _deferredCandidateBulletIds.Remove(bulletId);
                bool isLauncherOnlyShell = launcherAmmo.Contains(bulletId) && !standardGunAmmo.Contains(bulletId);
                if (isLauncherOnlyShell)
                {
                    if ((settings.EnableAutoDiscovery || explicitlyIncludedByBullet) && !_looseIndexByItemId.ContainsKey(bulletId))
                    {
                        AddLooseItemLocked(BuildAutoLooseItem(bulletId, bulletTpl, LooseItemCategory.UGL));
                        newLoose++;
                    }

                    continue;
                }

                if (_allTemplateBoxIndexByBulletId.TryGetValue(bulletId, out int existingIdx))
                {
                    ResolvedAmmoBox refreshed = RefreshAutoBoxClassification(
                        _allTemplateBoxes[existingIdx],
                        bulletTpl,
                        shotgunCalibers);
                    _allTemplateBoxes[existingIdx] = refreshed;

                    bool includeInActivePool = settings.EnableAutoDiscovery
                        || explicitlyIncludedByBullet
                        || settings.IncludedItems.Contains(refreshed.BoxMongoId);
                    if (includeInActivePool && !_boxIndexByBulletId.ContainsKey(bulletId))
                    {
                        _boxIndexByBulletId[bulletId] = _orderedBoxes.Count;
                        _orderedBoxes.Add(refreshed);
                        newBoxes++;
                    }
                }
            }

            // 4b. Route newly discovered playable AMMO to Flares, UGL, or boxed calibers.
            foreach (var (bulletId, bulletTpl, explicitlyIncludedByBullet) in uncuratedPlayableAmmo)
            {
                string rawCaliber = bulletTpl.Properties?.Caliber?.Trim() ?? string.Empty;
                if (string.Equals(rawCaliber, "Caliber26x75", StringComparison.OrdinalIgnoreCase))
                {
                    if (settings.EnableAutoDiscovery || explicitlyIncludedByBullet)
                    {
                        AddLooseItemLocked(BuildAutoLooseItem(bulletId, bulletTpl, LooseItemCategory.Flares));
                        newLoose++;
                    }

                    continue;
                }

                bool isLauncherOnlyShell = launcherAmmo.Contains(bulletId) && !standardGunAmmo.Contains(bulletId);
                if (string.Equals(rawCaliber, "Caliber40x46", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(rawCaliber, "Caliber40mmRU", StringComparison.OrdinalIgnoreCase)
                    || isLauncherOnlyShell)
                {
                    if (settings.EnableAutoDiscovery || explicitlyIncludedByBullet)
                    {
                        AddLooseItemLocked(BuildAutoLooseItem(bulletId, bulletTpl, LooseItemCategory.UGL));
                        newLoose++;
                    }

                    continue;
                }

                ResolvedAmmoBox autoBox = BuildAutoResolvedAmmoBox(bulletId, bulletTpl, items, shotgunCalibers);
                bool includeInActivePool = settings.EnableAutoDiscovery
                    || explicitlyIncludedByBullet
                    || settings.IncludedItems.Contains(autoBox.BoxMongoId);

                AddBoxLocked(autoBox, includeInActiveLootPool: includeInActivePool);
                if (includeInActivePool)
                {
                    newBoxes++;
                }
            }

            // 4c. Pre-register dormant save-safe box templates for priced, non-excluded modded AMMO whose weapon
            //     filters may be patched later at PostLoad (e.g. WTT-ServerCommonLib addCaliberToAllCloneLocations).
            //     These never enter the active loot pool unless confirmed fireable at PostLoad.
            foreach (var (bulletId, bulletTpl) in deferredBoxCandidates)
            {
                ResolvedAmmoBox dormantBox = BuildAutoResolvedAmmoBox(bulletId, bulletTpl, items, shotgunCalibers);
                AddBoxLocked(dormantBox, includeInActiveLootPool: false);
                _deferredCandidateBulletIds.Add(bulletId);
            }

            // 5. Evaluate uncurated ThrowWeap grenades & GrenadeLauncher handheld flares.
            foreach (var (id, tpl) in sortedItems)
            {
                if (_looseIndexByItemId.ContainsKey(id) || _allTemplateBoxIndexByBulletId.ContainsKey(id))
                {
                    continue;
                }

                bool explicitlyIncluded = settings.IncludedItems.Contains(id);
                if (!settings.EnableAutoDiscovery && !explicitlyIncluded)
                {
                    continue;
                }

                if (traversal.IsConcreteItemDescendantOf(id, tpl, BoobsConstants.ThrowWeapBaseclassId))
                {
                    if (explicitlyIncluded || IsAutoEligibleThrowWeap(id, tpl, handbookPrices))
                    {
                        AddLooseItemLocked(BuildAutoLooseItem(id, tpl, LooseItemCategory.Grenades));
                        newLoose++;
                    }

                    continue;
                }

                if (traversal.IsConcreteItemDescendantOf(id, tpl, BoobsConstants.GrenadeLauncherBaseclassId)
                    && tpl.Properties?.Unlootable != true
                    && tpl.Properties?.QuestItem != true
                    && !HasReloadableWeaponSlots(tpl.Properties)
                    && (explicitlyIncluded || IsAutoEligibleHandheldFlare(id, tpl, handbookPrices)))
                {
                    AddLooseItemLocked(BuildAutoLooseItem(id, tpl, LooseItemCategory.Flares));
                    newLoose++;
                }
            }

            PublishSnapshotLocked(playableAmmoIds, rejectedAmmoIds);

            return new CatalogHydrationDelta(
                NewAmmoBoxesAdded: newBoxes,
                NewLooseItemsAdded: newLoose,
                TotalAmmoBoxes: _orderedBoxes.Count,
                TotalLooseItems: _orderedLooseItems.Count);
        }
    }

    public int RefreshStatsAtPostLoad()
    {
        lock (_sync)
        {
            ResolvedSettings settings = _configProvider.Settings;
            bool allowCuratedRetier = settings.Preset != PresetName.Classic;
            Dictionary<MongoId, TemplateItem> items = _templateTable.Items;
            int updatedCount = 0;
            int promotedCount = 0;
            bool snapshotDirty = false;

            HashSet<MongoId> playableAmmoIds = [.. _snapshot.PlayableAmmoIds];
            HashSet<MongoId> rejectedAmmoIds = [.. _snapshot.RejectedAmmoIds];
            HashSet<MongoId> newlyPromotedBulletIds = [];

            // 1. Re-scan weapon & magazine filters at PostLoad+100,000 to catch deferred caliber patching
            //    (e.g. WTT-ServerCommonLib's addCaliberToAllCloneLocations which runs at PostLoad = 1,000,000).
            bool hasLooseRejectedCandidates = false;
            foreach (MongoId rejectedId in rejectedAmmoIds)
            {
                if (items.TryGetValue(rejectedId, out TemplateItem? rejTpl)
                    && IsFixedLooseAmmoCaliber(rejTpl.Properties?.Caliber))
                {
                    hasLooseRejectedCandidates = true;
                    break;
                }
            }

            if (_deferredCandidateBulletIds.Count > 0 || hasLooseRejectedCandidates)
            {
                TemplateTraversal traversal = new(items);
                var (standardGunAmmo, launcherAmmo, rawShotgunWeaponCalibers, shotgunOnlyGunAmmo) =
                    BuildPlayableAmmoReferenceSets(items, traversal);

                HashSet<string> shotgunCalibers = new(StringComparer.OrdinalIgnoreCase);
                foreach (string rawShotgunCal in rawShotgunWeaponCalibers)
                {
                    shotgunCalibers.Add(ResolveCanonicalCaliber(rawShotgunCal));
                }

                foreach (MongoId shotgunBulletId in shotgunOnlyGunAmmo)
                {
                    if (items.TryGetValue(shotgunBulletId, out TemplateItem? shotgunTpl))
                    {
                        string rawCal = shotgunTpl.Properties?.Caliber?.Trim() ?? string.Empty;
                        shotgunCalibers.Add(ResolveCanonicalCaliber(rawCal));
                    }
                }

                if (_deferredCandidateBulletIds.Count > 0)
                {
                    MongoId[] deferredOrdered = [.. _deferredCandidateBulletIds.OrderBy(static id => id)];
                    foreach (MongoId bulletId in deferredOrdered)
                    {
                        bool inStandard = standardGunAmmo.Contains(bulletId);
                        bool inLauncher = launcherAmmo.Contains(bulletId);
                        if (!inStandard && !inLauncher)
                        {
                            continue;
                        }

                        if (!items.TryGetValue(bulletId, out TemplateItem? bulletTpl))
                        {
                            continue;
                        }

                        _deferredCandidateBulletIds.Remove(bulletId);
                        rejectedAmmoIds.Remove(bulletId);
                        playableAmmoIds.Add(bulletId);
                        snapshotDirty = true;

                        string rawCal = bulletTpl.Properties?.Caliber?.Trim() ?? string.Empty;
                        string canonicalCal = ResolveCanonicalCaliber(rawCal);
                        if (string.Equals(bulletTpl.Properties?.AmmoType, "buckshot", StringComparison.OrdinalIgnoreCase)
                            || shotgunOnlyGunAmmo.Contains(bulletId)
                            || HasShotgunCaliberHint(rawCal, canonicalCal))
                        {
                            shotgunCalibers.Add(canonicalCal);
                        }

                        bool isLauncherOnlyShell = inLauncher && !inStandard;
                        if (isLauncherOnlyShell)
                        {
                            if (settings.EnableAutoDiscovery && !_looseIndexByItemId.ContainsKey(bulletId))
                            {
                                AddLooseItemLocked(BuildAutoLooseItem(bulletId, bulletTpl, LooseItemCategory.UGL));
                                promotedCount++;
                            }

                            continue;
                        }

                        if (_allTemplateBoxIndexByBulletId.TryGetValue(bulletId, out int tplIdx))
                        {
                            ResolvedAmmoBox refreshed = RefreshAutoBoxClassification(
                                _allTemplateBoxes[tplIdx],
                                bulletTpl,
                                shotgunCalibers);
                            _allTemplateBoxes[tplIdx] = refreshed;
                            newlyPromotedBulletIds.Add(bulletId);

                            if (settings.EnableAutoDiscovery && !_boxIndexByBulletId.ContainsKey(bulletId))
                            {
                                _boxIndexByBulletId[bulletId] = _orderedBoxes.Count;
                                _orderedBoxes.Add(refreshed);
                                promotedCount++;
                            }
                        }
                    }
                }

                if (hasLooseRejectedCandidates)
                {
                    Dictionary<MongoId, double> handbookPrices = BuildHandbookPriceLookup(_templateTable.Handbook);
                    MongoId[] looseCandidates = [.. rejectedAmmoIds.OrderBy(static id => id)];
                    foreach (MongoId bulletId in looseCandidates)
                    {
                        if (!(standardGunAmmo.Contains(bulletId) || launcherAmmo.Contains(bulletId)))
                        {
                            continue;
                        }

                        if (!items.TryGetValue(bulletId, out TemplateItem? bulletTpl)
                            || !IsFixedLooseAmmoCaliber(bulletTpl.Properties?.Caliber)
                            || !PassesStaticAutoAmmoChecks(bulletId, bulletTpl, handbookPrices))
                        {
                            continue;
                        }

                        rejectedAmmoIds.Remove(bulletId);
                        playableAmmoIds.Add(bulletId);
                        snapshotDirty = true;

                        if (settings.EnableAutoDiscovery && !_looseIndexByItemId.ContainsKey(bulletId))
                        {
                            string rawCal = bulletTpl.Properties?.Caliber?.Trim() ?? string.Empty;
                            LooseItemCategory category = string.Equals(rawCal, "Caliber26x75", StringComparison.OrdinalIgnoreCase)
                                ? LooseItemCategory.Flares
                                : LooseItemCategory.UGL;
                            AddLooseItemLocked(BuildAutoLooseItem(bulletId, bulletTpl, category));
                            promotedCount++;
                        }
                    }
                }
            }

            // 2. Refresh ammo box & ordnance tiers after late ballistics/realism mods.
            for (int i = 0; i < _allTemplateBoxes.Count; i++)
            {
                ResolvedAmmoBox current = _allTemplateBoxes[i];
                if (newlyPromotedBulletIds.Contains(current.BulletId))
                {
                    continue;
                }

                if (!items.TryGetValue(current.BulletId, out TemplateItem? tpl))
                {
                    continue;
                }

                if (current.IsCurated)
                {
                    if (!allowCuratedRetier
                        || !_curatedBulletBaselines.TryGetValue(current.BulletId, out CuratedBulletBaseline baseline)
                        || !HasMaterialBallisticsChange(baseline, tpl, current.CategoryType))
                    {
                        continue;
                    }
                }

                AmmoTier refreshedTier = AmmoTierClassifier.ClassifyAmmoTier(tpl, current.CategoryType);
                if (refreshedTier != current.Tier)
                {
                    ResolvedAmmoBox updated = current with { Tier = refreshedTier };
                    _allTemplateBoxes[i] = updated;
                    snapshotDirty = true;
                    if (_boxIndexByBulletId.TryGetValue(current.BulletId, out int activeIdx))
                    {
                        _orderedBoxes[activeIdx] = updated;
                        updatedCount++;
                    }
                }
            }

            for (int i = 0; i < _orderedLooseItems.Count; i++)
            {
                ResolvedLooseItem current = _orderedLooseItems[i];
                if (current.IsCurated || !items.TryGetValue(current.ItemId, out TemplateItem? tpl))
                {
                    continue;
                }

                LooseItemTier refreshedTier = AmmoTierClassifier.ClassifyLooseItemTier(tpl, current.Category);
                if (refreshedTier != current.Tier)
                {
                    _orderedLooseItems[i] = current with { Tier = refreshedTier };
                    snapshotDirty = true;
                    updatedCount++;
                }
            }

            Volatile.Write(ref _postLoadPromotedCount, promotedCount);

            if (snapshotDirty)
            {
                PublishSnapshotLocked(playableAmmoIds, rejectedAmmoIds);
            }

            return updatedCount;
        }
    }

    private ResolvedAmmoBox BuildAutoResolvedAmmoBox(
        MongoId bulletId,
        TemplateItem bulletTpl,
        Dictionary<MongoId, TemplateItem> items,
        HashSet<string> shotgunCalibers)
    {
        string rawCaliber = bulletTpl.Properties?.Caliber?.Trim() ?? string.Empty;
        string canonicalCaliber = ResolveCanonicalCaliber(rawCaliber);
        string boxType = AmmoTierClassifier.ResolveBoxType(
            canonicalCaliber,
            bulletTpl,
            _caliberDefaultBoxTypes,
            shotgunCalibers);
        AmmoCategoryType categoryType = string.Equals(boxType, "Shell", StringComparison.OrdinalIgnoreCase)
            ? AmmoCategoryType.Shell
            : AmmoCategoryType.Default;
        AmmoTier tier = AmmoTierClassifier.ClassifyAmmoTier(bulletTpl, categoryType);
        int? siblingMedian = _caliberSiblingMedianCapacities.TryGetValue(canonicalCaliber, out int med)
            ? med
            : null;
        int bulletCount = AmmoTierClassifier.ComputeAutoBulletCount(bulletTpl, tier, siblingMedian);
        MongoId boxMongoId = _idGenerator.GetOrAssignBoxId(bulletId, items);
        string uniqueKey = AllocateUniqueKey(
            $"AUTO_{canonicalCaliber}_{SanitizeIdentifier(bulletTpl.Name, bulletId)}",
            bulletId,
            _usedBoxKeys);

        return new ResolvedAmmoBox(
            Key: uniqueKey,
            BoxMongoId: boxMongoId,
            BulletId: bulletId,
            Caliber: canonicalCaliber,
            BoxType: boxType,
            BulletCount: bulletCount,
            Tier: tier,
            IsCurated: false);
    }

    private ResolvedAmmoBox RefreshAutoBoxClassification(
        ResolvedAmmoBox existing,
        TemplateItem bulletTpl,
        HashSet<string> shotgunCalibers)
    {
        string boxType = AmmoTierClassifier.ResolveBoxType(
            existing.Caliber,
            bulletTpl,
            _caliberDefaultBoxTypes,
            shotgunCalibers);
        AmmoCategoryType categoryType = string.Equals(boxType, "Shell", StringComparison.OrdinalIgnoreCase)
            ? AmmoCategoryType.Shell
            : AmmoCategoryType.Default;
        AmmoTier tier = AmmoTierClassifier.ClassifyAmmoTier(bulletTpl, categoryType);
        return existing with { BoxType = boxType, Tier = tier };
    }

    private void AddBoxLocked(ResolvedAmmoBox box, bool includeInActiveLootPool)
    {
        _usedBoxKeys.Add(box.Key);
        _allTemplateBoxIndexByBulletId[box.BulletId] = _allTemplateBoxes.Count;
        _allTemplateBoxes.Add(box);

        if (includeInActiveLootPool)
        {
            _boxIndexByBulletId[box.BulletId] = _orderedBoxes.Count;
            _orderedBoxes.Add(box);
        }
    }

    private void AddLooseItemLocked(ResolvedLooseItem item)
    {
        _usedLooseKeys.Add(item.Key);
        _looseIndexByItemId[item.ItemId] = _orderedLooseItems.Count;
        _orderedLooseItems.Add(item);
    }

    private ResolvedLooseItem BuildAutoLooseItem(
        MongoId itemId,
        TemplateItem tpl,
        LooseItemCategory category)
    {
        LooseItemTier tier = AmmoTierClassifier.ClassifyLooseItemTier(tpl, category);
        string key = AllocateUniqueKey(
            $"AUTO_{category}_{SanitizeIdentifier(tpl.Name, itemId)}",
            itemId,
            _usedLooseKeys);
        return new ResolvedLooseItem(key, itemId, category, tier, IsCurated: false);
    }

    private void PublishSnapshotLocked(
        IEnumerable<MongoId> playableAmmoIds,
        IEnumerable<MongoId> rejectedAmmoIds)
    {
        Dictionary<MongoId, ResolvedAmmoBox> byBoxId = new(_orderedBoxes.Count);
        Dictionary<MongoId, ResolvedAmmoBox> byBulletId = new(_orderedBoxes.Count);
        foreach (ResolvedAmmoBox box in _orderedBoxes)
        {
            byBoxId[box.BoxMongoId] = box;
            byBulletId[box.BulletId] = box;
        }

        Dictionary<MongoId, ResolvedAmmoBox> allByBoxId = new(_allTemplateBoxes.Count);
        Dictionary<MongoId, ResolvedAmmoBox> allByBulletId = new(_allTemplateBoxes.Count);
        foreach (ResolvedAmmoBox box in _allTemplateBoxes)
        {
            allByBoxId[box.BoxMongoId] = box;
            allByBulletId[box.BulletId] = box;
        }

        Dictionary<MongoId, ResolvedLooseItem> byLooseId = new(_orderedLooseItems.Count);
        foreach (ResolvedLooseItem item in _orderedLooseItems)
        {
            byLooseId[item.ItemId] = item;
        }

        CatalogStateSnapshot next = new(
            AmmoBoxes: [.. _orderedBoxes],
            AllTemplateAmmoBoxes: [.. _allTemplateBoxes],
            LooseItems: [.. _orderedLooseItems],
            AmmoBoxesByBoxId: byBoxId.ToFrozenDictionary(),
            AmmoBoxesByBulletId: byBulletId.ToFrozenDictionary(),
            AllTemplateAmmoBoxesByBoxId: allByBoxId.ToFrozenDictionary(),
            AllTemplateAmmoBoxesByBulletId: allByBulletId.ToFrozenDictionary(),
            LooseItemsByItemId: byLooseId.ToFrozenDictionary(),
            PlayableAmmoIds: playableAmmoIds.ToFrozenSet(),
            RejectedAmmoIds: rejectedAmmoIds.ToFrozenSet());

        Volatile.Write(ref _snapshot, next);
    }

    private static (
        HashSet<MongoId> StandardGunAmmo,
        HashSet<MongoId> LauncherAmmo,
        HashSet<string> ShotgunWeaponCalibers,
        HashSet<MongoId> ShotgunOnlyGunAmmo)
        BuildPlayableAmmoReferenceSets(
            Dictionary<MongoId, TemplateItem> items,
            TemplateTraversal traversal)
    {
        HashSet<MongoId> standardGunAmmo = [];
        HashSet<MongoId> launcherAmmo = [];
        HashSet<string> shotgunWeaponCalibers = new(StringComparer.OrdinalIgnoreCase);
        HashSet<MongoId> shotgunGunAmmo = [];
        HashSet<MongoId> nonShotgunGunAmmo = [];
        Dictionary<MongoId, bool> compatibleMagazines = [];
        HashSet<MongoId> shotgunMagazines = [];
        HashSet<MongoId> nonShotgunMagazines = [];
        HashSet<MongoId> compatibleLauncherMods = [];
        Dictionary<(MongoId ModId, bool IsLauncher, bool IsShotgun), int> visitedModMinDepth = [];

        WeaponSlotWalkContext walkCtx = new(
            items,
            traversal,
            visitedModMinDepth,
            compatibleMagazines,
            shotgunMagazines,
            nonShotgunMagazines,
            compatibleLauncherMods,
            standardGunAmmo,
            launcherAmmo,
            shotgunGunAmmo,
            nonShotgunGunAmmo);

        foreach (var (weaponId, weaponTpl) in items)
        {
            if (!traversal.IsConcreteItemDescendantOf(weaponId, weaponTpl, BoobsConstants.WeaponBaseclassId))
            {
                continue;
            }

            TemplateItemProperties? props = weaponTpl.Properties;
            if (props?.Unlootable == true || props?.IsStationaryWeapon == true)
            {
                continue;
            }

            if (IsStationaryCaliber(props?.AmmoCaliber) || IsStationaryCaliber(props?.Caliber))
            {
                continue;
            }

            bool isLauncherWeapon = traversal.IsDescendantOf(weaponId, BoobsConstants.GrenadeLauncherBaseclassId)
                || string.Equals(props?.WeapClass, "grenadeLauncher", StringComparison.OrdinalIgnoreCase);
            bool isShotgunWeapon = !isLauncherWeapon
                && (traversal.IsDescendantOf(weaponId, ShotgunBaseclassId)
                    || string.Equals(props?.WeapClass, "shotgun", StringComparison.OrdinalIgnoreCase));

            if (isShotgunWeapon)
            {
                if (!string.IsNullOrWhiteSpace(props?.AmmoCaliber))
                {
                    shotgunWeaponCalibers.Add(props.AmmoCaliber.Trim());
                }

                if (!string.IsNullOrWhiteSpace(props?.Caliber))
                {
                    shotgunWeaponCalibers.Add(props.Caliber.Trim());
                }
            }

            HashSet<MongoId> targetAmmoSet = isLauncherWeapon ? launcherAmmo : standardGunAmmo;
            HashSet<MongoId>? classAmmoSet = isLauncherWeapon
                ? null
                : (isShotgunWeapon ? shotgunGunAmmo : nonShotgunGunAmmo);

            CollectSlotFilterAmmo(props?.Chambers, items, traversal, targetAmmoSet, classAmmoSet);
            CollectSlotFilterAmmo(props?.Cartridges, items, traversal, targetAmmoSet, classAmmoSet);

            WalkWeaponAttachmentSlots(props?.Slots, in walkCtx, isLauncherWeapon, isShotgunWeapon, depth: 1);
        }

        foreach (var (magId, isLauncherOnlyMag) in compatibleMagazines)
        {
            if (!items.TryGetValue(magId, out TemplateItem? magTpl))
            {
                continue;
            }

            TemplateItemProperties? magProps = magTpl.Properties;
            if (magProps?.Unlootable == true || magProps?.IsMagazineForStationaryWeapon == true)
            {
                continue;
            }

            HashSet<MongoId> targetAmmoSet = isLauncherOnlyMag ? launcherAmmo : standardGunAmmo;
            HashSet<MongoId>? secondarySet = null;
            HashSet<MongoId>? tertiarySet = null;
            if (!isLauncherOnlyMag)
            {
                if (shotgunMagazines.Contains(magId))
                {
                    secondarySet = shotgunGunAmmo;
                }

                if (nonShotgunMagazines.Contains(magId))
                {
                    if (secondarySet == null)
                    {
                        secondarySet = nonShotgunGunAmmo;
                    }
                    else
                    {
                        tertiarySet = nonShotgunGunAmmo;
                    }
                }
            }

            CollectSlotFilterAmmo(magProps?.Cartridges, items, traversal, targetAmmoSet, secondarySet, tertiarySet);
            CollectSlotFilterAmmo(magProps?.Chambers, items, traversal, targetAmmoSet, secondarySet, tertiarySet);
        }

        foreach (MongoId launcherModId in compatibleLauncherMods)
        {
            if (!items.TryGetValue(launcherModId, out TemplateItem? modTpl) || modTpl.Properties?.Unlootable == true)
            {
                continue;
            }

            CollectSlotFilterAmmo(modTpl.Properties?.Chambers, items, traversal, launcherAmmo);
            CollectSlotFilterAmmo(modTpl.Properties?.Cartridges, items, traversal, launcherAmmo);
        }

        shotgunGunAmmo.ExceptWith(nonShotgunGunAmmo);
        return (standardGunAmmo, launcherAmmo, shotgunWeaponCalibers, shotgunGunAmmo);
    }

    private static void WalkWeaponAttachmentSlots(
        IEnumerable<Slot>? slots,
        in WeaponSlotWalkContext ctx,
        bool isLauncherWeapon,
        bool isShotgunWeapon,
        int depth)
    {
        if (slots == null || depth > MaxWeaponSlotTraversalDepth)
        {
            return;
        }

        HashSet<MongoId> targetAmmoSet = isLauncherWeapon ? ctx.LauncherAmmo : ctx.StandardGunAmmo;
        HashSet<MongoId>? classAmmoSet = isLauncherWeapon
            ? null
            : (isShotgunWeapon ? ctx.ShotgunGunAmmo : ctx.NonShotgunGunAmmo);

        foreach (Slot slot in slots)
        {
            if (slot?.Properties?.Filters == null)
            {
                continue;
            }

            foreach (SlotFilter filter in slot.Properties.Filters)
            {
                if (filter?.Filter == null)
                {
                    continue;
                }

                foreach (MongoId candidateId in filter.Filter)
                {
                    if (!ctx.Items.TryGetValue(candidateId, out TemplateItem? candidateTpl))
                    {
                        continue;
                    }

                    if (TemplateTraversal.IsNode(candidateTpl))
                    {
                        if (!TryEnterAttachmentAtDepth(ctx.VisitedModMinDepth, (candidateId, isLauncherWeapon, isShotgunWeapon), depth))
                        {
                            continue;
                        }

                        foreach (MongoId descendantId in ctx.Traversal.GetConcreteDescendantsOf(candidateId))
                        {
                            if (ctx.Items.TryGetValue(descendantId, out TemplateItem? descTpl))
                            {
                                ProcessWeaponSlotCandidate(
                                    descendantId,
                                    descTpl,
                                    in ctx,
                                    isLauncherWeapon,
                                    isShotgunWeapon,
                                    depth,
                                    targetAmmoSet,
                                    classAmmoSet);
                            }
                        }

                        continue;
                    }

                    ProcessWeaponSlotCandidate(
                        candidateId,
                        candidateTpl,
                        in ctx,
                        isLauncherWeapon,
                        isShotgunWeapon,
                        depth,
                        targetAmmoSet,
                        classAmmoSet);
                }
            }
        }
    }

    private static void ProcessWeaponSlotCandidate(
        MongoId candidateId,
        TemplateItem candidateTpl,
        in WeaponSlotWalkContext ctx,
        bool isLauncherWeapon,
        bool isShotgunWeapon,
        int depth,
        HashSet<MongoId> targetAmmoSet,
        HashSet<MongoId>? classAmmoSet)
    {
        TemplateItemProperties? candProps = candidateTpl.Properties;
        if (candProps?.Unlootable == true || candProps?.IsStationaryWeapon == true)
        {
            return;
        }

        if (ctx.Traversal.IsConcreteItemDescendantOf(candidateId, candidateTpl, BoobsConstants.MagazineBaseclassId))
        {
            if (ctx.CompatibleMagazines.TryGetValue(candidateId, out bool existingLauncherOnly))
            {
                ctx.CompatibleMagazines[candidateId] = existingLauncherOnly && isLauncherWeapon;
            }
            else
            {
                ctx.CompatibleMagazines[candidateId] = isLauncherWeapon;
            }

            if (!isLauncherWeapon)
            {
                if (isShotgunWeapon)
                {
                    ctx.ShotgunMagazines.Add(candidateId);
                }
                else
                {
                    ctx.NonShotgunMagazines.Add(candidateId);
                }
            }
        }
        else if (ctx.Traversal.IsConcreteItemDescendantOf(candidateId, candidateTpl, LauncherModBaseclassId))
        {
            ctx.CompatibleLauncherMods.Add(candidateId);
            if (depth < MaxWeaponSlotTraversalDepth
                && candProps?.Slots != null
                && TryEnterAttachmentAtDepth(ctx.VisitedModMinDepth, (candidateId, true, false), depth))
            {
                WalkWeaponAttachmentSlots(
                    candProps.Slots,
                    in ctx,
                    isLauncherWeapon: true,
                    isShotgunWeapon: false,
                    depth: depth + 1);
            }
        }
        else if (ctx.Traversal.IsConcreteItemDescendantOf(candidateId, candidateTpl, BoobsConstants.AmmoBaseclassId))
        {
            targetAmmoSet.Add(candidateId);
            classAmmoSet?.Add(candidateId);
        }
        else
        {
            CollectSlotFilterAmmo(candProps?.Chambers, ctx.Items, ctx.Traversal, targetAmmoSet, classAmmoSet);
            CollectSlotFilterAmmo(candProps?.Cartridges, ctx.Items, ctx.Traversal, targetAmmoSet, classAmmoSet);

            if (depth < MaxWeaponSlotTraversalDepth
                && candProps?.Slots != null
                && TryEnterAttachmentAtDepth(ctx.VisitedModMinDepth, (candidateId, isLauncherWeapon, isShotgunWeapon), depth))
            {
                WalkWeaponAttachmentSlots(
                    candProps.Slots,
                    in ctx,
                    isLauncherWeapon,
                    isShotgunWeapon,
                    depth: depth + 1);
            }
        }
    }

    private static bool TryEnterAttachmentAtDepth(
        Dictionary<(MongoId ModId, bool IsLauncher, bool IsShotgun), int> visitedModMinDepth,
        (MongoId ModId, bool IsLauncher, bool IsShotgun) key,
        int depth)
    {
        if (visitedModMinDepth.TryGetValue(key, out int prevDepth) && prevDepth <= depth)
        {
            return false;
        }

        visitedModMinDepth[key] = depth;
        return true;
    }

    private static void CollectSlotFilterAmmo(
        IEnumerable<Slot>? slots,
        Dictionary<MongoId, TemplateItem> items,
        TemplateTraversal traversal,
        HashSet<MongoId> targetAmmoSet,
        HashSet<MongoId>? secondaryAmmoSet = null,
        HashSet<MongoId>? tertiaryAmmoSet = null)
    {
        if (slots == null)
        {
            return;
        }

        foreach (Slot slot in slots)
        {
            if (slot?.Properties?.Filters == null)
            {
                continue;
            }

            foreach (SlotFilter filter in slot.Properties.Filters)
            {
                if (filter?.Filter == null)
                {
                    continue;
                }

                foreach (MongoId candidateId in filter.Filter)
                {
                    if (!items.TryGetValue(candidateId, out TemplateItem? candidateTpl))
                    {
                        continue;
                    }

                    if (traversal.IsConcreteItemDescendantOf(candidateId, candidateTpl, BoobsConstants.AmmoBaseclassId))
                    {
                        AddAmmoToSets(candidateId, targetAmmoSet, secondaryAmmoSet, tertiaryAmmoSet);
                        continue;
                    }

                    if (TemplateTraversal.IsNode(candidateTpl))
                    {
                        foreach (MongoId descendantId in traversal.GetConcreteDescendantsOf(candidateId))
                        {
                            if (items.TryGetValue(descendantId, out TemplateItem? descTpl)
                                && traversal.IsConcreteItemDescendantOf(descendantId, descTpl, BoobsConstants.AmmoBaseclassId))
                            {
                                AddAmmoToSets(descendantId, targetAmmoSet, secondaryAmmoSet, tertiaryAmmoSet);
                            }
                        }
                    }
                }
            }
        }
    }

    private static void AddAmmoToSets(
        MongoId ammoId,
        HashSet<MongoId> targetAmmoSet,
        HashSet<MongoId>? secondaryAmmoSet,
        HashSet<MongoId>? tertiaryAmmoSet)
    {
        targetAmmoSet.Add(ammoId);
        secondaryAmmoSet?.Add(ammoId);
        tertiaryAmmoSet?.Add(ammoId);
    }

    private static bool IsFixedLooseAmmoCaliber(string? rawCaliber)
    {
        string trimmed = rawCaliber?.Trim() ?? string.Empty;
        return string.Equals(trimmed, "Caliber26x75", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Caliber40x46", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Caliber40mmRU", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLooseAmmoCaliberOrLauncherOnly(
        MongoId bulletId,
        TemplateItem bulletTpl,
        HashSet<MongoId> standardGunAmmo,
        HashSet<MongoId> launcherAmmo) =>
        IsFixedLooseAmmoCaliber(bulletTpl.Properties?.Caliber)
        || (launcherAmmo.Contains(bulletId) && !standardGunAmmo.Contains(bulletId));

    private static CuratedBulletBaseline CaptureCuratedBulletBaseline(
        TemplateItem tpl,
        AmmoCategoryType categoryType)
    {
        TemplateItemProperties? props = tpl.Properties;
        int pen = props?.PenetrationPower ?? 0;
        double totalDamage = AmmoTierClassifier.ComputeEffectiveDamage(props, categoryType);
        bool isLightAndSound = props?.IsLightAndSoundShot == true;
        AmmoTier baselineAutoTier = AmmoTierClassifier.ClassifyAmmoTier(tpl, categoryType);
        return new CuratedBulletBaseline(pen, totalDamage, isLightAndSound, baselineAutoTier);
    }

    private static bool HasMaterialBallisticsChange(
        CuratedBulletBaseline baseline,
        TemplateItem liveTpl,
        AmmoCategoryType categoryType)
    {
        CuratedBulletBaseline live = CaptureCuratedBulletBaseline(liveTpl, categoryType);
        int penDelta = Math.Abs(live.PenetrationPower - baseline.PenetrationPower);
        double totalDamageDelta = Math.Abs(live.TotalDamage - baseline.TotalDamage);
        bool flashChanged = live.IsLightAndSoundShot != baseline.IsLightAndSoundShot;

        bool crossedTierBoundary = live.BaselineAutoTier != baseline.BaselineAutoTier
            && (penDelta >= 1 || totalDamageDelta >= 1.0 || flashChanged);
        bool majorStatRework = penDelta >= 5 || totalDamageDelta >= 15.0 || flashChanged;
        return crossedTierBoundary || majorStatRework;
    }

    private static bool HasShotgunCaliberHint(string rawCaliber, string canonicalCaliber) =>
        ContainsShotgunCaliberToken(rawCaliber) || ContainsShotgunCaliberToken(canonicalCaliber);

    private static bool ContainsShotgunCaliberToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string trimmed = value.Trim();
        if (trimmed.Contains("gauge", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("bore", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("shotgun", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("410", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (trimmed.EndsWith("ga", StringComparison.OrdinalIgnoreCase) && trimmed.Length >= 3)
        {
            return char.IsAsciiDigit(trimmed[^3]);
        }

        if ((trimmed[^1] is 'g' or 'G') && trimmed.Length >= 2)
        {
            return char.IsAsciiDigit(trimmed[^2]);
        }

        return false;
    }

    private static bool PassesStaticAutoAmmoChecks(
        MongoId id,
        TemplateItem tpl,
        Dictionary<MongoId, double> handbookPrices)
    {
        TemplateItemProperties? props = tpl.Properties;
        if (props?.Unlootable == true || props?.QuestItem == true)
        {
            return false;
        }

        string name = tpl.Name ?? string.Empty;
        if (name.StartsWith("shrapnel", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (id == AirsoftBbItemId || IsExcludedAmmoCaliber(props?.Caliber))
        {
            return false;
        }

        return handbookPrices.TryGetValue(id, out double price) && price > 0.0;
    }

    private static bool IsDeferredBoxCandidate(
        MongoId id,
        TemplateItem tpl,
        Dictionary<MongoId, double> handbookPrices) =>
        PassesStaticAutoAmmoChecks(id, tpl, handbookPrices)
        && !IsFixedLooseAmmoCaliber(tpl.Properties?.Caliber);

    private static bool IsAutoEligiblePlayableAmmo(
        MongoId id,
        TemplateItem tpl,
        Dictionary<MongoId, double> handbookPrices,
        HashSet<MongoId> standardGunAmmo,
        HashSet<MongoId> launcherAmmo) =>
        PassesStaticAutoAmmoChecks(id, tpl, handbookPrices)
        && (standardGunAmmo.Contains(id) || launcherAmmo.Contains(id));

    internal static bool IsAutoEligibleThrowWeap(
        MongoId id,
        TemplateItem tpl,
        Dictionary<MongoId, double> handbookPrices)
    {
        ArgumentNullException.ThrowIfNull(tpl);
        ArgumentNullException.ThrowIfNull(handbookPrices);

        TemplateItemProperties? props = tpl.Properties;
        if (props?.Unlootable == true || props?.QuestItem == true)
        {
            return false;
        }

        ReadOnlySpan<char> name = (tpl.Name ?? string.Empty).AsSpan().Trim();
        if (name.EndsWith("_event", StringComparison.OrdinalIgnoreCase)
            || EndsWithHalloweenEventSuffix(name))
        {
            return false;
        }

        return handbookPrices.TryGetValue(id, out double price) && price > 0.0;
    }

    private static bool EndsWithHalloweenEventSuffix(ReadOnlySpan<char> name)
    {
        int digitStart = name.Length;
        while (digitStart > 0 && char.IsAsciiDigit(name[digitStart - 1]))
        {
            digitStart--;
        }

        return digitStart < name.Length
            && name[..digitStart].EndsWith("_hell", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAutoEligibleHandheldFlare(
        MongoId id,
        TemplateItem tpl,
        Dictionary<MongoId, double> handbookPrices)
    {
        string name = tpl.Name ?? string.Empty;
        if (!name.StartsWith("weapon_rsp30_", StringComparison.OrdinalIgnoreCase)
            && !name.StartsWith("weapon_rop30_", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return handbookPrices.TryGetValue(id, out double price) && price > 0.0;
    }

    private static bool HasReloadableWeaponSlots(TemplateItemProperties? props) =>
        props?.Chambers?.Any() == true
        || props?.Slots?.Any() == true
        || props?.Cartridges?.Any() == true;

    private string ResolveCanonicalCaliber(string rawCaliber)
    {
        if (string.IsNullOrWhiteSpace(rawCaliber))
        {
            return "ModdedAmmo";
        }

        return CuratedCatalog.CaliberAliases.TryGetValue(rawCaliber, out string? mapped)
            ? mapped
            : rawCaliber;
    }

    private static bool IsStationaryCaliber(string? caliber) =>
        !string.IsNullOrWhiteSpace(caliber) && StationaryCalibers.Contains(caliber.Trim());

    private static bool IsExcludedAmmoCaliber(string? caliber) =>
        !string.IsNullOrWhiteSpace(caliber) && ExcludedAmmoCalibers.Contains(caliber.Trim());

    private static Dictionary<MongoId, double> BuildHandbookPriceLookup(HandbookBase? handbook)
    {
        Dictionary<MongoId, double> prices = [];
        if (handbook?.Items == null)
        {
            return prices;
        }

        foreach (HandbookItem entry in handbook.Items)
        {
            if (entry?.Price is > 0.0)
            {
                prices[entry.Id] = entry.Price.Value;
            }
        }

        return prices;
    }

    private static (FrozenDictionary<string, string> DefaultBoxTypes, FrozenDictionary<string, int> MedianCapacities)
        PrecomputeCaliberSiblingDefaults(CuratedCatalog catalog)
    {
        Dictionary<string, List<CuratedAmmoBox>> byCaliber = new(StringComparer.OrdinalIgnoreCase);
        foreach (CuratedAmmoBox box in catalog.AmmoBoxes)
        {
            if (!byCaliber.TryGetValue(box.Caliber, out List<CuratedAmmoBox>? list))
            {
                list = [];
                byCaliber[box.Caliber] = list;
            }

            list.Add(box);
        }

        Dictionary<string, string> boxTypes = new(byCaliber.Count, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> medians = new(byCaliber.Count, StringComparer.OrdinalIgnoreCase);

        foreach (var (caliber, boxes) in byCaliber)
        {
            string dominantBoxType = boxes
                .GroupBy(static b => b.BoxType, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(static g => g.Count())
                .ThenBy(static g => g.Key, StringComparer.OrdinalIgnoreCase)
                .First()
                .Key;

            List<int> sortedCounts = boxes
                .Select(static b => b.BulletCount)
                .OrderBy(static c => c)
                .ToList();

            int mid = sortedCounts.Count / 2;
            int median = sortedCounts.Count % 2 == 1
                ? sortedCounts[mid]
                : (int)Math.Round((sortedCounts[mid - 1] + sortedCounts[mid]) / 2.0, MidpointRounding.AwayFromZero);

            boxTypes[caliber] = dominantBoxType;
            medians[caliber] = median;
        }

        return (
            boxTypes.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            medians.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase));
    }

    private static string SanitizeIdentifier(string? rawName, MongoId fallbackId)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return fallbackId.ToString()[..8];
        }

        StringBuilder sb = new(rawName.Length);
        foreach (char ch in rawName.Trim())
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-')
            {
                sb.Append(ch);
            }
            else if (sb.Length > 0 && sb[^1] != '_')
            {
                sb.Append('_');
            }
        }

        string cleaned = sb.ToString().Trim('_');
        return cleaned.Length > 0 ? cleaned : fallbackId.ToString()[..8];
    }

    private static string AllocateUniqueKey(string baseKey, MongoId id, HashSet<string> usedKeys)
    {
        if (!usedKeys.Contains(baseKey))
        {
            return baseKey;
        }

        string withSuffix = $"{baseKey}_{id.ToString()[..6]}";
        if (!usedKeys.Contains(withSuffix))
        {
            return withSuffix;
        }

        return $"{baseKey}_{id}";
    }
}
