using System.Collections.Frozen;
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
        FrozenSet<MongoId> RegisteredIds,
        FrozenDictionary<MongoId, RegisteredBoxRecord> RecordsById);

    private static readonly RegistrationState EmptyState = new(
        FrozenSet<MongoId>.Empty,
        FrozenDictionary<MongoId, RegisteredBoxRecord>.Empty);

    private readonly Lock _sync = new();
    private readonly IAmmoCatalogService _catalogService;
    private readonly TemplateTable _templateTable;
    private readonly LocaleService _localeService;
    private readonly CustomItemService _customItemService;
    private readonly ISptLogger<CustomAmmoBoxService> _logger;

    private readonly HashSet<MongoId> _registeredIds = [];
    private readonly Dictionary<MongoId, RegisteredBoxRecord> _recordsById = [];
    private RegistrationState _state = EmptyState;

    public IReadOnlySet<MongoId> RegisteredBoxIds => Volatile.Read(ref _state).RegisteredIds;
    public FrozenDictionary<MongoId, RegisteredBoxRecord> RegisteredBoxesById => Volatile.Read(ref _state).RecordsById;

    public CustomAmmoBoxService(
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
            IReadOnlyList<ResolvedAmmoBox> desiredBoxes = _catalogService.AllTemplateAmmoBoxes;
            if (desiredBoxes.Count == 0)
            {
                return new BoxRegistrationSummary(0, _registeredIds.Count);
            }

            List<ResolvedAmmoBox> pending = [];
            foreach (ResolvedAmmoBox box in desiredBoxes)
            {
                if (!_registeredIds.Contains(box.BoxMongoId))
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

            Dictionary<string, string>? englishLocales = TryGetEnglishLocaleDb();
            CuratedCatalog curatedCatalog = _catalogService.CuratedCatalog;
            BoxTypeDefinition defaultBoxType = curatedCatalog.BoxTypes["Default"];

            int newlyRegistered = 0;
            foreach (ResolvedAmmoBox box in pending)
            {
                if (items.ContainsKey(box.BoxMongoId))
                {
                    _logger.Warning(
                        $"[{BoobsConstants.ModName}] Custom ammo box ID '{box.BoxMongoId}' for '{box.Key}' already exists in TemplateTable.Items; skipping duplicate registration.");
                    continue;
                }

                BoxTypeDefinition boxTypeDef = curatedCatalog.BoxTypes.GetValueOrDefault(box.BoxType, defaultBoxType);
                var (donorId, matchKind, prefabPath, prefabRcid, slotProto) = SelectBestDonor(
                    box,
                    boxTypeDef,
                    donorsByBullet,
                    donorsByCaliber,
                    fallbackDonorId);

                items.TryGetValue(box.BulletId, out TemplateItem? bulletTpl);
                LocaleDetails localeDetails = BuildBoxLocaleDetails(box, bulletTpl, englishLocales);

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
                    ShortName = localeDetails.ShortName,
                    Description = localeDetails.Description,
                    Width = boxTypeDef.Width,
                    Height = boxTypeDef.Height,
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
                    Locales = new Dictionary<string, LocaleDetails>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["en"] = localeDetails
                    },
                    OverrideProperties = overrides
                };

                CreateItemResult result = _customItemService.CreateItemFromClone(
                    cloneDetails,
                    typeof(CustomAmmoBoxService).Assembly);

                if (!result.Success)
                {
                    string errJoined = result.Errors is { Count: > 0 }
                        ? string.Join("; ", result.Errors)
                        : "unknown error";
                    _logger.Warning(
                        $"[{BoobsConstants.ModName}] Failed registering custom box '{box.Key}' ({box.BoxMongoId}): {errJoined}");
                    continue;
                }

                _registeredIds.Add(box.BoxMongoId);
                _recordsById[box.BoxMongoId] = new RegisteredBoxRecord(
                    BoxMongoId: box.BoxMongoId,
                    BulletId: box.BulletId,
                    DonorTemplateId: donorId,
                    MatchKind: matchKind,
                    PrefabPath: prefabPath,
                    Width: boxTypeDef.Width,
                    Height: boxTypeDef.Height,
                    BulletCount: box.BulletCount);
                newlyRegistered++;
            }

            if (newlyRegistered > 0)
            {
                RegistrationState next = new(
                    _registeredIds.ToFrozenSet(),
                    _recordsById.ToFrozenDictionary());
                Volatile.Write(ref _state, next);
            }

            return new BoxRegistrationSummary(newlyRegistered, _registeredIds.Count);
        }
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
        string SlotPrototype)
        SelectBestDonor(
            ResolvedAmmoBox box,
            BoxTypeDefinition boxTypeDef,
            Dictionary<MongoId, List<DonorCandidate>> byBullet,
            Dictionary<string, List<DonorCandidate>> byCaliber,
            MongoId fallbackDonorId)
    {
        if (byBullet.TryGetValue(box.BulletId, out List<DonorCandidate>? bulletCandidates))
        {
            DonorCandidate? exactGrid = bulletCandidates
                .Where(c => c.Width == boxTypeDef.Width && c.Height == boxTypeDef.Height)
                .OrderBy(c => Math.Abs(c.MaxCount - box.BulletCount))
                .ThenBy(static c => c.DonorId)
                .FirstOrDefault();

            if (exactGrid != null)
            {
                return (
                    exactGrid.DonorId,
                    DonorMatchKind.ExactBulletAndGrid,
                    exactGrid.PrefabPath,
                    exactGrid.PrefabRcid,
                    exactGrid.StackSlotPrototype);
            }

            DonorCandidate bestAnyGrid = bulletCandidates
                .OrderBy(c => Math.Abs(c.MaxCount - box.BulletCount))
                .ThenBy(static c => c.DonorId)
                .First();

            return (
                bestAnyGrid.DonorId,
                DonorMatchKind.ExactBulletAnyGrid,
                bestAnyGrid.PrefabPath,
                bestAnyGrid.PrefabRcid,
                bestAnyGrid.StackSlotPrototype);
        }

        if (byCaliber.TryGetValue(box.Caliber, out List<DonorCandidate>? caliberCandidates))
        {
            DonorCandidate? siblingMatch = caliberCandidates
                .Where(c => c.Width == boxTypeDef.Width && c.Height == boxTypeDef.Height)
                .OrderBy(c => Math.Abs(c.MaxCount - box.BulletCount))
                .ThenBy(static c => c.DonorId)
                .FirstOrDefault();

            if (siblingMatch != null)
            {
                return (
                    siblingMatch.DonorId,
                    DonorMatchKind.CaliberSiblingMatchingGrid,
                    siblingMatch.PrefabPath,
                    siblingMatch.PrefabRcid,
                    siblingMatch.StackSlotPrototype);
            }
        }

        return (
            fallbackDonorId,
            DonorMatchKind.FallbackBoxTypeBundle,
            boxTypeDef.BundlePath,
            string.Empty,
            DefaultStackSlotPrototype);
    }

    private Dictionary<string, string>? TryGetEnglishLocaleDb()
    {
        try
        {
            return _localeService.GetLocaleDb("en");
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or NullReferenceException)
        {
            _logger.Warning($"[{BoobsConstants.ModName}] English locale DB unavailable during box generation ({ex.Message}); using template property names.");
            return null;
        }
    }

    private static LocaleDetails BuildBoxLocaleDetails(
        ResolvedAmmoBox box,
        TemplateItem? bulletTpl,
        Dictionary<string, string>? englishLocales)
    {
        string bulletName = LookupNonEmptyLocale(englishLocales, $"{box.BulletId} Name")
            ?? NonEmptyOrNull(bulletTpl?.Properties?.Name)
            ?? box.Key;

        string bulletShortName = LookupNonEmptyLocale(englishLocales, $"{box.BulletId} ShortName")
            ?? NonEmptyOrNull(bulletTpl?.Properties?.ShortName)
            ?? box.Key;

        string caliberShortLabel = ExtractCaliberShortLabel(bulletName, box.Caliber);
        string shortName = $"{bulletShortName} - {caliberShortLabel}";
        string baseName = $"Cardboard box holding {bulletName} rounds.";
        string description = string.Equals(box.Key, "Disk", StringComparison.OrdinalIgnoreCase)
            ? $"{baseName} The disk ammo box is incredibly rare! You should probably keep it as a collectors item..."
            : baseName;

        return new LocaleDetails
        {
            Name = baseName,
            ShortName = shortName,
            Description = description
        };
    }

    private static string ExtractCaliberShortLabel(string bulletName, string fallbackCaliber)
    {
        string trimmed = bulletName.Trim();
        int spaceIdx = trimmed.IndexOf(' ', StringComparison.Ordinal);
        if (spaceIdx > 0)
        {
            string firstToken = trimmed[..spaceIdx].Replace("mm", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
            if (firstToken.Length > 0)
            {
                return firstToken;
            }
        }

        return fallbackCaliber.Replace('_', '.');
    }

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
