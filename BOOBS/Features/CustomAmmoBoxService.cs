using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BOOBS.Catalog;
using BOOBS.Core;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Services.Locales;
using SPTarkov.Server.Core.Services.Modding.Custom;
using SPTarkov.Server.Core.Utils.Json;

namespace BOOBS.Features;

public enum DonorMatchKind
{
    ExactBulletAndGrid,
    ExactBulletAnyGrid,
    CaliberSiblingMatchingGrid,
    FallbackBoxTypeBundle
}

public sealed record RegisteredBoxRecord(
    MongoId BoxMongoId,
    MongoId BulletId,
    MongoId DonorTemplateId,
    DonorMatchKind MatchKind,
    string PrefabPath,
    int Width,
    int Height,
    int BulletCount);

public sealed record BoxRegistrationSummary(
    int NewlyRegisteredCount,
    int TotalRegisteredCount);

public interface ICustomAmmoBoxService
{
    bool HasRunRegistration => RegisteredBoxIds.Count > 0;
    IReadOnlySet<MongoId> RegisteredBoxIds { get; }
    FrozenDictionary<MongoId, RegisteredBoxRecord> RegisteredBoxesById { get; }
    BoxRegistrationSummary RegisterPendingBoxes();
}

/// <summary>
/// Registers custom BOOBS ammo box templates via <see cref="CustomItemService.CreateItemFromClone"/>
/// before <c>SaveCallbacks</c> (<c>600,000</c>), inheriting authentic non-<c>_damaged</c> vanilla/modded
/// <c>AMMO_BOX</c> prefabs without mutating donor templates and enforcing SPT 4.1.6 Flea/Handbook policy.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed class CustomAmmoBoxService : ICustomAmmoBoxService
{
    private const string AmmoPacksHandbookParentId = "5b47574386f77428ca22b33c";
    private const string DefaultStackSlotPrototype = "5748538b2459770af276a261";
    private const string StackSlotIdNamespace = "com.jehree.boobs:stackslot:v1:";

    private static readonly FrozenDictionary<string, string> CanonicalCaliberShortLabels =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["45"] = ".45",
            ["357"] = ".357",
            ["7_62x25"] = "7.62x25",
            ["9x18"] = "9x18",
            ["9x19"] = "9x19",
            ["9x21"] = "9x21",
            ["4_6x30"] = "4.6x30",
            ["5_7x28"] = "5.7x28",
            ["5_45x39"] = "5.45x39",
            ["5_56x45"] = "5.56x45",
            ["300blk"] = ".300",
            ["7_62x39"] = "7.62x39",
            ["7_62x51"] = "7.62x51",
            ["7_62x54R"] = "7.62x54R",
            ["338lapua"] = ".338",
            ["9x39"] = "9x39",
            ["366tkm"] = ".366",
            ["12_7x55"] = "12.7x55",
            ["12x70"] = "12/70",
            ["20x70"] = "20/70",
            ["23x75"] = "23x75",
            ["6_8x51"] = "6.8x51",
            ["50ae"] = ".50 AE",
            ["50bmg"] = ".50 BMG",
            ["Disk"] = "20x1"
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private sealed record DonorCandidate(
        MongoId DonorId,
        MongoId BulletId,
        string CanonicalCaliber,
        int Width,
        int Height,
        int MaxCount,
        string PrefabPath,
        string PrefabRcid,
        string StackSlotPrototype);

    private sealed record RegistrationState(
        bool HasRunRegistration,
        FrozenSet<MongoId> RegisteredIds,
        FrozenDictionary<MongoId, RegisteredBoxRecord> RecordsById);

    private static readonly RegistrationState EmptyState = new(
        false,
        FrozenSet<MongoId>.Empty,
        FrozenDictionary<MongoId, RegisteredBoxRecord>.Empty);

    private readonly Lock _sync = new();
    private readonly IAmmoCatalogService _catalogService;
    private readonly TemplateTable _templateTable;
    private readonly LocaleTable? _localeTable;
    private readonly LocaleService _localeService;
    private readonly CustomItemService _customItemService;
    private readonly ISptLogger<CustomAmmoBoxService> _logger;

    private readonly HashSet<MongoId> _registeredIds = [];
    private readonly HashSet<MongoId> _attemptedIds = [];
    private readonly Dictionary<MongoId, RegisteredBoxRecord> _recordsById = [];
    private RegistrationState _state = EmptyState;

    public bool HasRunRegistration => Volatile.Read(ref _state).HasRunRegistration;
    public IReadOnlySet<MongoId> RegisteredBoxIds => Volatile.Read(ref _state).RegisteredIds;
    public FrozenDictionary<MongoId, RegisteredBoxRecord> RegisteredBoxesById => Volatile.Read(ref _state).RecordsById;

    public CustomAmmoBoxService(
        IAmmoCatalogService catalogService,
        TemplateTable templateTable,
        LocaleTable localeTable,
        LocaleService localeService,
        CustomItemService customItemService,
        ISptLogger<CustomAmmoBoxService> logger)
    {
        ArgumentNullException.ThrowIfNull(catalogService);
        ArgumentNullException.ThrowIfNull(templateTable);
        ArgumentNullException.ThrowIfNull(localeTable);
        ArgumentNullException.ThrowIfNull(localeService);
        ArgumentNullException.ThrowIfNull(customItemService);
        ArgumentNullException.ThrowIfNull(logger);

        _catalogService = catalogService;
        _templateTable = templateTable;
        _localeTable = localeTable;
        _localeService = localeService;
        _customItemService = customItemService;
        _logger = logger;
    }

    internal CustomAmmoBoxService(
        IAmmoCatalogService catalogService,
        TemplateTable templateTable,
        LocaleService localeService,
        CustomItemService customItemService,
        ISptLogger<CustomAmmoBoxService> logger)
    {
        ArgumentNullException.ThrowIfNull(catalogService);
        ArgumentNullException.ThrowIfNull(templateTable);
        ArgumentNullException.ThrowIfNull(localeService);
        ArgumentNullException.ThrowIfNull(customItemService);
        ArgumentNullException.ThrowIfNull(logger);

        _catalogService = catalogService;
        _templateTable = templateTable;
        _localeService = localeService;
        _customItemService = customItemService;
        _logger = logger;
    }

    public BoxRegistrationSummary RegisterPendingBoxes()
    {
        lock (_sync)
        {
            int newlyRegistered = 0;
            try
            {
                IReadOnlyList<ResolvedAmmoBox> desiredBoxes = _catalogService.AllTemplateAmmoBoxes;
                if (desiredBoxes.Count == 0)
                {
                    return new BoxRegistrationSummary(0, _registeredIds.Count);
                }

                List<ResolvedAmmoBox> pending = [];
                foreach (ResolvedAmmoBox box in desiredBoxes)
                {
                    if (!_attemptedIds.Contains(box.BoxMongoId))
                    {
                        pending.Add(box);
                    }
                }

                if (pending.Count == 0)
                {
                    return new BoxRegistrationSummary(0, _registeredIds.Count);
                }

                if (_customItemService.ProfilesLoaded)
                {
                    _logger.Error(
                        $"[{BoobsConstants.ModName}] Cannot register {pending.Count} custom ammo box(es) because CustomItemService.ProfilesLoaded is already true.");
                    return new BoxRegistrationSummary(0, _registeredIds.Count);
                }

                Dictionary<MongoId, TemplateItem> items = _templateTable.Items;
                TemplateTraversal traversal = new(items);
                var (donorsByBullet, donorsByCaliber, fallbackDonorId) = SnapshotAvailableDonors(items, traversal);
                if (fallbackDonorId.IsEmpty)
                {
                    _logger.Error(
                        $"[{BoobsConstants.ModName}] No AMMO_BOX donor template was found in TemplateTable.Items; skipping custom box registration.");
                    return new BoxRegistrationSummary(0, _registeredIds.Count);
                }

                (Dictionary<string, string>? englishLocales, Dictionary<string, Dictionary<string, string>?> localeDbsByKey, List<string> globalOnlyLocaleKeys) =
                    SnapshotGlobalLocales();
                CuratedCatalog curatedCatalog = _catalogService.CuratedCatalog;
                BoxTypeDefinition defaultBoxType = curatedCatalog.BoxTypes["Default"];

                List<(string BoxId, Dictionary<string, LocaleDetails> AllLocales, LocaleDetails EnglishFallback)>? globalOnlyRegistered =
                    globalOnlyLocaleKeys.Count > 0 && _localeTable?.Global != null
                        ? []
                        : null;

                try
                {
                    foreach (ResolvedAmmoBox box in pending)
                    {
                        if (items.ContainsKey(box.BoxMongoId))
                        {
                            _attemptedIds.Add(box.BoxMongoId);
                            _logger.Warning(
                                $"[{BoobsConstants.ModName}] Custom ammo box ID '{box.BoxMongoId}' for '{box.Key}' already exists in TemplateTable.Items; skipping duplicate registration.");
                            continue;
                        }

                        BoxTypeDefinition boxTypeDef = curatedCatalog.BoxTypes.GetValueOrDefault(box.BoxType, defaultBoxType);
                        var (donorId, matchKind, prefabPath, prefabRcid, slotProto, resolvedWidth, resolvedHeight) = SelectBestDonor(
                            box,
                            boxTypeDef,
                            donorsByBullet,
                            donorsByCaliber,
                            fallbackDonorId);

                        items.TryGetValue(box.BulletId, out TemplateItem? bulletTpl);
                        LocaleDetails englishLocaleDetails = BuildBoxLocaleDetails(
                            box,
                            bulletTpl,
                            englishLocales,
                            englishLocales,
                            isEnglishLocale: true);
                        Dictionary<string, LocaleDetails> allLocales = BuildAllLocaleDetails(
                            box,
                            bulletTpl,
                            englishLocales,
                            englishLocaleDetails,
                            localeDbsByKey);

                        SlotFilter freshFilter = new()
                        {
                            Filter = [box.BulletId]
                        };

                        StackSlot freshStackSlot = new()
                        {
                            Id = ComputeDeterministicSlotId(box.BoxMongoId),
                            Name = "cartridges",
                            Parent = box.BoxMongoId.ToString(),
                            MaxCount = box.BulletCount,
                            Prototype = slotProto,
                            Properties = new StackSlotProperties
                            {
                                Filters = new List<SlotFilter> { freshFilter }
                            }
                        };

                        Prefab freshPrefab = new()
                        {
                            Path = prefabPath,
                            Rcid = prefabRcid
                        };

                        TemplateItemProperties overrides = new()
                        {
                            Name = box.Key,
                            ShortName = englishLocaleDetails.ShortName,
                            Description = englishLocaleDetails.Description,
                            Width = resolvedWidth,
                            Height = resolvedHeight,
                            StackMaxSize = 1,
                            CanSellOnRagfair = false,
                            ExaminedByDefault = true,
                            Unlootable = false,
                            QuestItem = false,
                            Prefab = freshPrefab,
                            StackSlots = new List<StackSlot> { freshStackSlot }
                        };

                        NewItemFromCloneDetails cloneDetails = new()
                        {
                            ItemTplToClone = donorId,
                            ParentId = BoobsConstants.AmmoBoxBaseclassId,
                            NewId = box.BoxMongoId,
                            NewItemName = box.Key,
                            AddToHandbook = true,
                            HandbookParentId = AmmoPacksHandbookParentId,
                            HandbookPriceRoubles = BoobsConstants.CustomBoxHandbookPriceRoubles,
                            AddToFleaPriceDb = false,
                            FleaPriceRoubles = null,
                            AddToWeaponShelf = false,
                            Locales = allLocales,
                            OverrideProperties = overrides
                        };

                        CreateItemResult result = _customItemService.CreateItemFromClone(
                            cloneDetails,
                            typeof(CustomAmmoBoxService).Assembly);

                        if (!result.Success)
                        {
                            _attemptedIds.Add(box.BoxMongoId);
                            string errJoined = result.Errors is { Count: > 0 }
                                ? string.Join("; ", result.Errors)
                                : "unknown error";
                            _logger.Warning(
                                $"[{BoobsConstants.ModName}] Failed registering custom box '{box.Key}' ({box.BoxMongoId}): {errJoined}");
                            continue;
                        }

                        globalOnlyRegistered?.Add((box.BoxMongoId.ToString(), allLocales, englishLocaleDetails));

                        _attemptedIds.Add(box.BoxMongoId);
                        _registeredIds.Add(box.BoxMongoId);
                        _recordsById[box.BoxMongoId] = new RegisteredBoxRecord(
                            BoxMongoId: box.BoxMongoId,
                            BulletId: box.BulletId,
                            DonorTemplateId: donorId,
                            MatchKind: matchKind,
                            PrefabPath: prefabPath,
                            Width: resolvedWidth,
                            Height: resolvedHeight,
                            BulletCount: box.BulletCount);
                        newlyRegistered++;
                    }
                }
                finally
                {
                    if (globalOnlyRegistered is { Count: > 0 })
                    {
                        try
                        {
                            AttachGlobalOnlyLocaleTransformers(globalOnlyRegistered, globalOnlyLocaleKeys);
                        }
                        catch (Exception ex)
                        {
                            _logger.Warning(
                                $"[{BoobsConstants.ModName}] Failed attaching global-only locale transformers for registered custom boxes: {ex.Message}");
                        }
                    }
                }

                return new BoxRegistrationSummary(newlyRegistered, _registeredIds.Count);
            }
            finally
            {
                PublishRegistrationStateLocked(forcePublish: newlyRegistered > 0 || !_state.HasRunRegistration);
            }
        }
    }

    private void PublishRegistrationStateLocked(bool forcePublish)
    {
        if (!forcePublish)
        {
            return;
        }

        RegistrationState next = new(
            HasRunRegistration: true,
            RegisteredIds: _registeredIds.ToFrozenSet(),
            RecordsById: _recordsById.ToFrozenDictionary());
        Volatile.Write(ref _state, next);
    }

    private (
        Dictionary<MongoId, List<DonorCandidate>> ByBullet,
        Dictionary<string, List<DonorCandidate>> ByCaliber,
        MongoId FallbackDonorId)
        SnapshotAvailableDonors(
            Dictionary<MongoId, TemplateItem> items,
            TemplateTraversal traversal)
    {
        Dictionary<MongoId, List<DonorCandidate>> byBullet = [];
        Dictionary<string, List<DonorCandidate>> byCaliber = new(StringComparer.OrdinalIgnoreCase);
        FrozenDictionary<MongoId, ResolvedAmmoBox> ownBoxesById = _catalogService.AllTemplateAmmoBoxesByBoxId;
        FrozenDictionary<MongoId, CuratedAmmoBox> curatedBoxesById = _catalogService.CuratedCatalog.AmmoBoxesByBoxId;

        MongoId firstCleanAmmoBoxId = default;
        MongoId firstAnyAmmoBoxId = default;

        foreach (var (id, tpl) in items.OrderBy(static kv => kv.Key))
        {
            if (!traversal.IsConcreteItemDescendantOf(id, tpl, BoobsConstants.AmmoBoxBaseclassId))
            {
                continue;
            }

            if (_registeredIds.Contains(id)
                || ownBoxesById.ContainsKey(id)
                || curatedBoxesById.ContainsKey(id))
            {
                continue;
            }

            if (firstAnyAmmoBoxId.IsEmpty)
            {
                firstAnyAmmoBoxId = id;
            }

            string rawName = tpl.Name ?? string.Empty;
            if (rawName.Contains("_damaged", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            TemplateItemProperties? props = tpl.Properties;
            if (props?.Unlootable == true
                || props?.QuestItem == true
                || props?.ExaminedByDefault == false)
            {
                continue;
            }

            if (firstCleanAmmoBoxId.IsEmpty)
            {
                firstCleanAmmoBoxId = id;
            }

            string? prefabPath = props?.Prefab?.Path;
            if (string.IsNullOrWhiteSpace(prefabPath))
            {
                continue;
            }

            StackSlot? firstSlot = props?.StackSlots?.FirstOrDefault();
            SlotFilter? firstFilter = firstSlot?.Properties?.Filters?.FirstOrDefault();
            if (firstFilter?.Filter is not { Count: > 0 })
            {
                continue;
            }

            MongoId bulletId = firstFilter.Filter.OrderBy(static x => x).First();
            int width = Math.Max(1, props?.Width ?? 1);
            int height = Math.Max(1, props?.Height ?? 1);
            int maxCount = (int)Math.Round(firstSlot?.MaxCount ?? 30.0, MidpointRounding.AwayFromZero);
            string rcid = props?.Prefab?.Rcid ?? string.Empty;
            string slotProto = !string.IsNullOrWhiteSpace(firstSlot?.Prototype)
                ? firstSlot.Prototype
                : DefaultStackSlotPrototype;
            string canonicalCaliber = ResolveDonorBulletCaliber(bulletId, items);

            DonorCandidate candidate = new(
                DonorId: id,
                BulletId: bulletId,
                CanonicalCaliber: canonicalCaliber,
                Width: width,
                Height: height,
                MaxCount: maxCount,
                PrefabPath: prefabPath,
                PrefabRcid: rcid,
                StackSlotPrototype: slotProto);

            if (!byBullet.TryGetValue(bulletId, out List<DonorCandidate>? bulletList))
            {
                bulletList = [];
                byBullet[bulletId] = bulletList;
            }
            bulletList.Add(candidate);

            if (!string.IsNullOrWhiteSpace(canonicalCaliber))
            {
                if (!byCaliber.TryGetValue(canonicalCaliber, out List<DonorCandidate>? calList))
                {
                    calList = [];
                    byCaliber[canonicalCaliber] = calList;
                }
                calList.Add(candidate);
            }
        }

        MongoId fallbackId = items.ContainsKey(ItemTpl.AMMOBOX_545X39_BP_30RND)
            ? ItemTpl.AMMOBOX_545X39_BP_30RND
            : (!firstCleanAmmoBoxId.IsEmpty ? firstCleanAmmoBoxId : firstAnyAmmoBoxId);

        return (byBullet, byCaliber, fallbackId);
    }

    private string ResolveDonorBulletCaliber(MongoId bulletId, Dictionary<MongoId, TemplateItem> items)
    {
        if (_catalogService.AllTemplateAmmoBoxesByBulletId.TryGetValue(bulletId, out ResolvedAmmoBox? resolvedBox))
        {
            return resolvedBox.Caliber;
        }

        if (_catalogService.CuratedCatalog.AmmoBoxesByBulletId.TryGetValue(bulletId, out CuratedAmmoBox? curatedBox))
        {
            return curatedBox.Caliber;
        }

        if (items.TryGetValue(bulletId, out TemplateItem? bulletTpl)
            && !string.IsNullOrWhiteSpace(bulletTpl.Properties?.Caliber))
        {
            string rawCal = bulletTpl.Properties.Caliber.Trim();
            return _catalogService.CuratedCatalog.CaliberAliases.GetValueOrDefault(rawCal, rawCal);
        }

        return string.Empty;
    }

    private static (
        MongoId DonorId,
        DonorMatchKind MatchKind,
        string PrefabPath,
        string PrefabRcid,
        string SlotPrototype,
        int Width,
        int Height)
        SelectBestDonor(
            ResolvedAmmoBox box,
            BoxTypeDefinition boxTypeDef,
            Dictionary<MongoId, List<DonorCandidate>> byBullet,
            Dictionary<string, List<DonorCandidate>> byCaliber,
            MongoId fallbackDonorId)
    {
        byBullet.TryGetValue(box.BulletId, out List<DonorCandidate>? bulletCandidates);

        if (bulletCandidates != null
            && PickClosestDonor(
                bulletCandidates.Where(c => c.Width == boxTypeDef.Width && c.Height == boxTypeDef.Height),
                box.BulletCount,
                DonorMatchKind.ExactBulletAndGrid) is { } exactGrid)
        {
            return exactGrid;
        }

        if (byCaliber.TryGetValue(box.Caliber, out List<DonorCandidate>? caliberCandidates)
            && PickClosestDonor(
                caliberCandidates.Where(c => c.Width == boxTypeDef.Width && c.Height == boxTypeDef.Height),
                box.BulletCount,
                DonorMatchKind.CaliberSiblingMatchingGrid) is { } siblingMatch)
        {
            return siblingMatch;
        }

        if (bulletCandidates != null
            && PickClosestDonor(
                bulletCandidates,
                box.BulletCount,
                DonorMatchKind.ExactBulletAnyGrid) is { } bestAnyGrid)
        {
            return bestAnyGrid;
        }

        return (
            fallbackDonorId,
            DonorMatchKind.FallbackBoxTypeBundle,
            boxTypeDef.BundlePath,
            string.Empty,
            DefaultStackSlotPrototype,
            boxTypeDef.Width,
            boxTypeDef.Height);
    }

    private static (
        MongoId DonorId,
        DonorMatchKind MatchKind,
        string PrefabPath,
        string PrefabRcid,
        string SlotPrototype,
        int Width,
        int Height)?
        PickClosestDonor(
            IEnumerable<DonorCandidate> candidates,
            int bulletCount,
            DonorMatchKind matchKind)
    {
        DonorCandidate? best = candidates
            .OrderBy(c => Math.Abs(c.MaxCount - bulletCount))
            .ThenBy(static c => c.DonorId)
            .FirstOrDefault();

        return best == null
            ? null
            : (
                best.DonorId,
                matchKind,
                best.PrefabPath,
                best.PrefabRcid,
                best.StackSlotPrototype,
                best.Width,
                best.Height);
    }

    private (
        Dictionary<string, string>? EnglishLocales,
        Dictionary<string, Dictionary<string, string>?> LocaleDbsByKey,
        List<string> GlobalOnlyLocaleKeys)
        SnapshotGlobalLocales()
    {
        Dictionary<string, Dictionary<string, string>?> localeDbsByKey = new(StringComparer.OrdinalIgnoreCase);
        List<string> globalOnlyKeys = [];

        HashSet<string>? registeredLanguages = _localeTable?.Languages != null
            ? _localeTable.Languages.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        if (_localeTable?.Global is { Count: > 0 } globalMap)
        {
            foreach (var (langKey, lazyDict) in globalMap)
            {
                if (string.IsNullOrWhiteSpace(langKey))
                {
                    continue;
                }

                if (registeredLanguages == null || !registeredLanguages.Contains(langKey))
                {
                    globalOnlyKeys.Add(langKey);
                }

                try
                {
                    localeDbsByKey[langKey] = lazyDict?.Value;
                }
                catch (Exception ex)
                {
                    _logger.Warning(
                        $"[{BoobsConstants.ModName}] Locale '{langKey}' DB unavailable during box generation ({ex.Message}); falling back to 'en' locale strings.");
                    localeDbsByKey[langKey] = null;
                }
            }
        }

        if (!localeDbsByKey.TryGetValue("en", out Dictionary<string, string>? englishLocales) || englishLocales == null)
        {
            englishLocales = TryGetEnglishLocaleDb();
            localeDbsByKey["en"] = englishLocales;
        }

        return (englishLocales, localeDbsByKey, globalOnlyKeys);
    }

    private Dictionary<string, string>? TryGetEnglishLocaleDb()
    {
        try
        {
            return _localeService.GetLocaleDb("en");
        }
        catch (Exception ex)
        {
            _logger.Warning($"[{BoobsConstants.ModName}] English locale DB unavailable during box generation ({ex.Message}); using template property names.");
            return null;
        }
    }

    private static Dictionary<string, LocaleDetails> BuildAllLocaleDetails(
        ResolvedAmmoBox box,
        TemplateItem? bulletTpl,
        Dictionary<string, string>? englishLocales,
        LocaleDetails englishLocaleDetails,
        Dictionary<string, Dictionary<string, string>?> localeDbsByKey)
    {
        Dictionary<string, LocaleDetails> locales = new(localeDbsByKey.Count + 1, StringComparer.OrdinalIgnoreCase)
        {
            ["en"] = englishLocaleDetails
        };

        foreach (var (langKey, localeDb) in localeDbsByKey)
        {
            if (string.Equals(langKey, "en", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            locales[langKey] = BuildBoxLocaleDetails(
                box,
                bulletTpl,
                localeDb,
                englishLocales,
                isEnglishLocale: false);
        }

        return locales;
    }

    private void AttachGlobalOnlyLocaleTransformers(
        List<(string BoxId, Dictionary<string, LocaleDetails> AllLocales, LocaleDetails EnglishFallback)> registeredBatch,
        List<string> globalOnlyLocaleKeys)
    {
        if (registeredBatch.Count == 0 || globalOnlyLocaleKeys.Count == 0 || _localeTable?.Global == null)
        {
            return;
        }

        foreach (string langKey in globalOnlyLocaleKeys)
        {
            if (!_localeTable.Global.TryGetValue(langKey, out LazyLoad<GlobalLocaleDictionary>? lazyDict)
                || lazyDict == null)
            {
                continue;
            }

            List<(string BoxId, LocaleDetails Details)> entriesForLang = new(registeredBatch.Count);
            foreach (var (boxId, allLocales, englishFallback) in registeredBatch)
            {
                LocaleDetails details = allLocales.GetValueOrDefault(langKey, englishFallback);
                if (details.Name != null)
                {
                    entriesForLang.Add((boxId, details));
                }
            }

            if (entriesForLang.Count == 0)
            {
                continue;
            }

            (string BoxId, LocaleDetails Details)[] snapshot = entriesForLang.ToArray();
            lazyDict.AddTransformer(localeData =>
            {
                if (localeData != null)
                {
                    foreach (var (boxId, details) in snapshot)
                    {
                        localeData[$"{boxId} Name"] = details.Name!;
                        localeData[$"{boxId} ShortName"] = details.ShortName ?? string.Empty;
                        localeData[$"{boxId} Description"] = details.Description ?? string.Empty;
                    }
                }

                return localeData;
            });
        }
    }

    private static LocaleDetails BuildBoxLocaleDetails(
        ResolvedAmmoBox box,
        TemplateItem? bulletTpl,
        Dictionary<string, string>? targetLocales,
        Dictionary<string, string>? englishLocales,
        bool isEnglishLocale)
    {
        string? englishBulletName = LookupNonEmptyLocale(englishLocales, $"{box.BulletId} Name")
            ?? NonEmptyOrNull(bulletTpl?.Properties?.Name);

        string? localizedBulletName = LookupNonEmptyLocale(targetLocales, $"{box.BulletId} Name");
        string bulletName = localizedBulletName
            ?? englishBulletName
            ?? box.Key;

        string bulletShortName = LookupNonEmptyLocale(targetLocales, $"{box.BulletId} ShortName")
            ?? LookupNonEmptyLocale(englishLocales, $"{box.BulletId} ShortName")
            ?? NonEmptyOrNull(bulletTpl?.Properties?.ShortName)
            ?? box.Key;

        string caliberShortLabel = ExtractCaliberShortLabel(bulletName, englishBulletName, box.Caliber);
        string shortName = $"{bulletShortName} - {caliberShortLabel}";

        string name;
        string description;
        if (isEnglishLocale || localizedBulletName == null)
        {
            name = string.Create(CultureInfo.InvariantCulture, $"{bulletName} ammo pack ({box.BulletCount} pcs)");
            string baseDescription = string.Create(
                CultureInfo.InvariantCulture,
                $"Cardboard box holding {bulletName} rounds ({box.BulletCount} pcs).");
            description = string.Equals(box.Key, "Disk", StringComparison.OrdinalIgnoreCase)
                ? $"{baseDescription} The disk ammo box is incredibly rare! You should probably keep it as a collector's item..."
                : baseDescription;
        }
        else
        {
            name = string.Create(CultureInfo.InvariantCulture, $"{localizedBulletName} ({box.BulletCount})");
            description = name;
        }

        return new LocaleDetails
        {
            Name = name,
            ShortName = shortName,
            Description = description
        };
    }

    private static string ExtractCaliberShortLabel(
        string bulletName,
        string? englishBulletName,
        string fallbackCaliber)
    {
        if (CanonicalCaliberShortLabels.TryGetValue(fallbackCaliber, out string? canonicalLabel))
        {
            return canonicalLabel;
        }

        string? localizedToken = TryExtractLeadingCaliberToken(bulletName);
        if (localizedToken != null)
        {
            return localizedToken;
        }

        if (!string.IsNullOrWhiteSpace(englishBulletName)
            && !string.Equals(bulletName, englishBulletName, StringComparison.Ordinal))
        {
            string? englishToken = TryExtractLeadingCaliberToken(englishBulletName);
            if (englishToken != null)
            {
                return englishToken;
            }
        }

        return fallbackCaliber.Replace('_', '.');
    }

    private static string? TryExtractLeadingCaliberToken(string rawName)
    {
        string[] tokens = rawName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2)
        {
            return null;
        }

        string firstToken = StripMetricUnitSuffix(tokens[0]);
        if (firstToken.Length == 0 || !firstToken.Any(char.IsAsciiDigit))
        {
            return null;
        }

        if (tokens.Length >= 3
            && (string.Equals(tokens[1], "x", StringComparison.OrdinalIgnoreCase)
                || string.Equals(tokens[1], "×", StringComparison.Ordinal)))
        {
            string secondDim = StripMetricUnitSuffix(tokens[2]);
            if (secondDim.Length > 0 && char.IsAsciiDigit(secondDim[0]))
            {
                return $"{firstToken}x{secondDim}".Replace(',', '.');
            }
        }

        return firstToken.Replace(',', '.');
    }

    private static string StripMetricUnitSuffix(string token) =>
        token
            .Replace("mm", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("мм", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("毫米", string.Empty, StringComparison.Ordinal)
            .Trim();

    private static string? LookupNonEmptyLocale(Dictionary<string, string>? locales, string key) =>
        locales != null && locales.TryGetValue(key, out string? val) && !string.IsNullOrWhiteSpace(val)
            ? val.Trim()
            : null;

    private static string? NonEmptyOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string ComputeDeterministicSlotId(MongoId boxMongoId)
    {
        string payload = string.Concat(StackSlotIdNamespace, boxMongoId.ToString().ToLowerInvariant());
        byte[] utf8 = Encoding.UTF8.GetBytes(payload);
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(utf8, digest);
        return Convert.ToHexStringLower(digest[..12]);
    }
}
