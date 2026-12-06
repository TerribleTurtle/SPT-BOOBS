using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using BOOBS.Core;
using BOOBS.Progression;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Tables;

namespace BOOBS.Loot;

public interface ILooseLootTransformer
{
    void Register(string mapId, Location location, string? fallbackMapKey = null);

    LooseLoot Transform(
        string mapId,
        LooseLoot looseLoot,
        ResolvedSettings settings,
        int? partyLevel,
        string? fallbackMapKey = null);
}

/// <summary>
/// Idempotent raid-time <see cref="LooseLoot"/> transformer backed by a <see cref="ConditionalWeakTable{TKey, TValue}"/>
/// baseline snapshot and <see cref="TemplateTraversal"/> ancestor classification. Preserves
/// <c>SpawnpointsForced</c>, <c>IsAlwaysSpawn</c>, and blacklisted key/container spots, filters ammo-box and
/// loose-round spots strictly on root items (<c>string.IsNullOrEmpty(ParentId)</c>), omits matched non-guaranteed
/// spots when scaled probability <c>&lt;= 0.0</c>, and returns cloned <see cref="Spawnpoint"/> and
/// <see cref="SpawnpointTemplate"/> records so in-place raid generation never mutates cached baselines.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed class LooseLootTransformer : ILooseLootTransformer
{
    private sealed record CachedTraversal(
        Dictionary<MongoId, TemplateItem> SourceItems,
        int SourceCount,
        TemplateTraversal Traversal);

    private sealed record SpawnpointBaseline(
        Spawnpoint Source,
        SptLootItem[]? OriginalItems,
        LooseLootItemDistribution[]? OriginalItemDistribution,
        double? BaseProbability,
        bool IsAlwaysSpawn,
        bool HasRootAmmoBox,
        bool HasRootLooseAmmo,
        ImmutableArray<MongoId> AllItemTemplates);

    private sealed record LooseLootBaseline(
        SpawnpointBaseline[] Entries);

    internal readonly record struct TransformStats(
        int TotalSpawnpoints,
        int MatchedAmmoBoxSpots,
        int MatchedLooseRoundOnlySpots,
        int BlacklistedCandidateSpots,
        int OmittedZeroProbSpots,
        int PoolItemCount,
        double MapMultiplier);

    private readonly ConditionalWeakTable<LooseLoot, LooseLootBaseline> _baselines = new();
    private readonly Lock _traversalLock = new();
    private readonly IConfigProvider _configProvider;
    private readonly ILootWeightCalculator _weightCalculator;
    private readonly ISessionLevelTracker _sessionLevelTracker;
    private readonly TemplateTable _templateTable;
    private readonly ISptLogger<LooseLootTransformer> _logger;

    private CachedTraversal? _cachedTraversal;

    public LooseLootTransformer(
        IConfigProvider configProvider,
        ILootWeightCalculator weightCalculator,
        ISessionLevelTracker sessionLevelTracker,
        TemplateTable templateTable,
        ISptLogger<LooseLootTransformer> logger)
    {
        ArgumentNullException.ThrowIfNull(configProvider);
        ArgumentNullException.ThrowIfNull(weightCalculator);
        ArgumentNullException.ThrowIfNull(sessionLevelTracker);
        ArgumentNullException.ThrowIfNull(templateTable);
        ArgumentNullException.ThrowIfNull(logger);

        _configProvider = configProvider;
        _weightCalculator = weightCalculator;
        _sessionLevelTracker = sessionLevelTracker;
        _templateTable = templateTable;
        _logger = logger;
    }

    public void Register(string mapId, Location location, string? fallbackMapKey = null)
    {
        if (location?.LooseLoot == null)
        {
            return;
        }

        location.LooseLoot.AddTransformer(looseLoot =>
        {
            if (looseLoot == null)
            {
                return looseLoot;
            }

            try
            {
                ResolvedSettings settings = _configProvider.Settings;
                if (!settings.Enabled)
                {
                    return looseLoot;
                }

                int? partyLevel = settings.EnableLevelScaling
                    ? _sessionLevelTracker.GetCurrentPartyLevel()
                    : null;

                LooseLoot transformed = TransformCore(
                    mapId,
                    looseLoot,
                    settings,
                    partyLevel,
                    fallbackMapKey,
                    out TransformStats stats);

                if (settings.DebugLogs)
                {
                    string slug = MapSlugResolver.CanonicalizeMapSlug(mapId);
                    string levelDesc = partyLevel?.ToString(CultureInfo.InvariantCulture) ?? "neutral";
                    _logger.Info(string.Create(
                        CultureInfo.InvariantCulture,
                        $"[{BoobsConstants.ModName}] Transformed LooseLoot for '{slug}' (ammoBoxSpots: {stats.MatchedAmmoBoxSpots}, looseRoundSpots: {stats.MatchedLooseRoundOnlySpots}, blacklisted: {stats.BlacklistedCandidateSpots}, omittedZeroProb: {stats.OmittedZeroProbSpots}, poolItems: {stats.PoolItemCount}, mapMult: {stats.MapMultiplier:0.###}x, partyLevel: {levelDesc})."));
                }

                return transformed;
            }
            catch (Exception ex)
            {
                _logger.Error($"[{BoobsConstants.ModName}] Error transforming LooseLoot for map '{mapId}': {ex}");
                return looseLoot;
            }
        });
    }

    public LooseLoot Transform(
        string mapId,
        LooseLoot looseLoot,
        ResolvedSettings settings,
        int? partyLevel,
        string? fallbackMapKey = null)
    {
        ArgumentNullException.ThrowIfNull(looseLoot);
        ArgumentNullException.ThrowIfNull(settings);

        if (!settings.Enabled)
        {
            return looseLoot;
        }

        return TransformCore(mapId, looseLoot, settings, partyLevel, fallbackMapKey, out _);
    }

    internal LooseLoot TransformWithStats(
        string mapId,
        LooseLoot looseLoot,
        ResolvedSettings settings,
        int? partyLevel,
        out TransformStats stats,
        string? fallbackMapKey = null)
    {
        ArgumentNullException.ThrowIfNull(looseLoot);
        ArgumentNullException.ThrowIfNull(settings);

        if (!settings.Enabled)
        {
            stats = default;
            return looseLoot;
        }

        return TransformCore(mapId, looseLoot, settings, partyLevel, fallbackMapKey, out stats);
    }

    private LooseLoot TransformCore(
        string mapId,
        LooseLoot looseLoot,
        ResolvedSettings settings,
        int? partyLevel,
        string? fallbackMapKey,
        out TransformStats stats)
    {
        if (looseLoot.Spawnpoints == null && !_baselines.TryGetValue(looseLoot, out _))
        {
            stats = default;
            return looseLoot;
        }

        WeightedLootPool pool = _weightCalculator.ComputePool(settings, partyLevel);
        double mapMultiplier = MapSlugResolver.ResolveMapMultiplier(mapId, settings.MapMultipliers, fallbackMapKey);

        if (pool.IsEmpty)
        {
            stats = new TransformStats(
                TotalSpawnpoints: looseLoot.Spawnpoints?.Count() ?? 0,
                MatchedAmmoBoxSpots: 0,
                MatchedLooseRoundOnlySpots: 0,
                BlacklistedCandidateSpots: 0,
                OmittedZeroProbSpots: 0,
                PoolItemCount: 0,
                MapMultiplier: mapMultiplier);
            return looseLoot;
        }

        TemplateTraversal traversal = GetOrBuildTraversal();
        LooseLootBaseline baseline = _baselines.GetValue(looseLoot, ll => CaptureBaseline(ll, traversal));

        double combinedProbMultiplier = settings.BaseSpawnChanceMultiplier * settings.SpawnChanceMultiplier * mapMultiplier;
        FrozenSet<MongoId> blacklist = settings.SpawnpointItemBlacklist;
        bool includeLooseAmmo = settings.IncludeLooseAmmoSpawnpoints;

        List<Spawnpoint> outputSpawnpoints = new(baseline.Entries.Length);
        int matchedAmmoBoxSpots = 0;
        int matchedLooseRoundOnlySpots = 0;
        int blacklistedCandidateSpots = 0;
        int omittedZeroProbSpots = 0;

        foreach (SpawnpointBaseline entry in baseline.Entries)
        {
            bool isAmmoBoxCandidate = entry.HasRootAmmoBox;
            bool isLooseRoundOnlyCandidate = !entry.HasRootAmmoBox && entry.HasRootLooseAmmo;
            bool isTargetCandidate = isAmmoBoxCandidate || (includeLooseAmmo && isLooseRoundOnlyCandidate);

            if (!isTargetCandidate || entry.Source.Template == null)
            {
                outputSpawnpoints.Add(CloneUnmatchedSpawnpoint(entry));
                continue;
            }

            if (IsBlacklisted(entry.AllItemTemplates, blacklist, traversal))
            {
                blacklistedCandidateSpots++;
                outputSpawnpoints.Add(CloneUnmatchedSpawnpoint(entry));
                continue;
            }

            double? newProbability;
            if (entry.IsAlwaysSpawn)
            {
                newProbability = entry.BaseProbability;
            }
            else
            {
                double scaled = (entry.BaseProbability ?? 0.0) * combinedProbMultiplier;
                if (!double.IsFinite(scaled) || scaled <= 0.0)
                {
                    omittedZeroProbSpots++;
                    continue;
                }

                newProbability = Math.Clamp(scaled, 0.0, 1.0);
            }

            if (isAmmoBoxCandidate)
            {
                matchedAmmoBoxSpots++;
            }
            else
            {
                matchedLooseRoundOnlySpots++;
            }

            BuildPoolItemsForSpawnpoint(pool, out List<SptLootItem> pointItems, out List<LooseLootItemDistribution> itemDistribution);

            outputSpawnpoints.Add(entry.Source with
            {
                Probability = newProbability,
                Template = entry.Source.Template with
                {
                    Items = pointItems
                },
                ItemDistribution = itemDistribution
            });
        }

        stats = new TransformStats(
            TotalSpawnpoints: baseline.Entries.Length,
            MatchedAmmoBoxSpots: matchedAmmoBoxSpots,
            MatchedLooseRoundOnlySpots: matchedLooseRoundOnlySpots,
            BlacklistedCandidateSpots: blacklistedCandidateSpots,
            OmittedZeroProbSpots: omittedZeroProbSpots,
            PoolItemCount: pool.TotalCount,
            MapMultiplier: mapMultiplier);

        return looseLoot with
        {
            Spawnpoints = outputSpawnpoints
        };
    }

    private static LooseLootBaseline CaptureBaseline(LooseLoot looseLoot, TemplateTraversal traversal)
    {
        Spawnpoint[] rawSpawnpoints = looseLoot.Spawnpoints?.Where(static sp => sp != null).ToArray() ?? [];
        SpawnpointBaseline[] entries = new SpawnpointBaseline[rawSpawnpoints.Length];
        HashSet<MongoId> uniqueTemplates = [];

        for (int i = 0; i < rawSpawnpoints.Length; i++)
        {
            Spawnpoint sp = rawSpawnpoints[i];
            SptLootItem[]? originalItems = sp.Template?.Items?.ToArray();
            LooseLootItemDistribution[]? originalDist = sp.ItemDistribution?.ToArray();

            bool hasRootAmmoBox = false;
            bool hasRootLooseAmmo = false;
            uniqueTemplates.Clear();

            if (originalItems != null)
            {
                foreach (SptLootItem item in originalItems)
                {
                    if (item == null || item.Template.IsEmpty)
                    {
                        continue;
                    }

                    MongoId tpl = item.Template;
                    uniqueTemplates.Add(tpl);

                    // Ammo-box and loose-round spot classification checks ONLY root items so
                    // child cartridges inside spawned weapons/magazines never hijack gun racks.
                    if (string.IsNullOrEmpty(item.ParentId))
                    {
                        if (tpl == BoobsConstants.AmmoBoxBaseclassId
                            || traversal.IsDescendantOf(tpl, BoobsConstants.AmmoBoxBaseclassId))
                        {
                            hasRootAmmoBox = true;
                        }
                        else if (tpl == BoobsConstants.AmmoBaseclassId
                                 || traversal.IsDescendantOf(tpl, BoobsConstants.AmmoBaseclassId))
                        {
                            hasRootLooseAmmo = true;
                        }
                    }
                }
            }

            entries[i] = new SpawnpointBaseline(
                Source: sp,
                OriginalItems: originalItems,
                OriginalItemDistribution: originalDist,
                BaseProbability: sp.Probability,
                IsAlwaysSpawn: sp.Template?.IsAlwaysSpawn == true,
                HasRootAmmoBox: hasRootAmmoBox,
                HasRootLooseAmmo: hasRootLooseAmmo,
                AllItemTemplates: uniqueTemplates.Count > 0 ? [.. uniqueTemplates] : []);
        }

        return new LooseLootBaseline(entries);
    }

    private static Spawnpoint CloneUnmatchedSpawnpoint(SpawnpointBaseline entry)
    {
        SpawnpointTemplate? clonedTemplate = entry.Source.Template == null
            ? null
            : entry.Source.Template with
            {
                Items = entry.OriginalItems != null ? [.. entry.OriginalItems] : null
            };

        List<LooseLootItemDistribution>? clonedDist = entry.OriginalItemDistribution != null
            ? [.. entry.OriginalItemDistribution]
            : null;

        return entry.Source with
        {
            Template = clonedTemplate,
            ItemDistribution = clonedDist
        };
    }

    private static bool IsBlacklisted(
        ImmutableArray<MongoId> allItemTemplates,
        FrozenSet<MongoId> blacklist,
        TemplateTraversal traversal)
    {
        if (blacklist.Count == 0 || allItemTemplates.IsDefaultOrEmpty)
        {
            return false;
        }

        foreach (MongoId tpl in allItemTemplates)
        {
            if (blacklist.Contains(tpl))
            {
                return true;
            }

            foreach (MongoId blockedAncestor in blacklist)
            {
                if (traversal.IsDescendantOf(tpl, blockedAncestor))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void BuildPoolItemsForSpawnpoint(
        WeightedLootPool pool,
        out List<SptLootItem> pointItems,
        out List<LooseLootItemDistribution> itemDistribution)
    {
        int itemCapacity = (pool.AmmoBoxes.Length * 2) + pool.LooseItems.Length;
        pointItems = new List<SptLootItem>(itemCapacity);
        itemDistribution = new List<LooseLootItemDistribution>(pool.TotalCount);

        foreach (WeightedAmmoBoxEntry entry in pool.AmmoBoxes)
        {
            MongoId pointId = new();
            int stackCount = Math.Max(1, entry.Box.BulletCount);

            pointItems.Add(new SptLootItem
            {
                Id = pointId,
                ComposedKey = pointId,
                Template = entry.Box.BoxMongoId,
                Upd = new Upd
                {
                    StackObjectsCount = 1
                }
            });

            pointItems.Add(new SptLootItem
            {
                Id = new MongoId(),
                ParentId = pointId,
                Template = entry.Box.BulletId,
                SlotId = "cartridges",
                Upd = new Upd
                {
                    StackObjectsCount = stackCount
                }
            });

            itemDistribution.Add(new LooseLootItemDistribution
            {
                ComposedKey = new ComposedKey
                {
                    Key = pointId
                },
                RelativeProbability = entry.Weight
            });
        }

        foreach (WeightedLooseItemEntry entry in pool.LooseItems)
        {
            MongoId pointId = new();

            pointItems.Add(new SptLootItem
            {
                Id = pointId,
                ComposedKey = pointId,
                Template = entry.Item.ItemId,
                Upd = new Upd
                {
                    StackObjectsCount = 1
                }
            });

            itemDistribution.Add(new LooseLootItemDistribution
            {
                ComposedKey = new ComposedKey
                {
                    Key = pointId
                },
                RelativeProbability = entry.Weight
            });
        }
    }

    private TemplateTraversal GetOrBuildTraversal()
    {
        Dictionary<MongoId, TemplateItem> items = _templateTable.Items;
        int count = items.Count;

        CachedTraversal? existing = Volatile.Read(ref _cachedTraversal);
        if (existing != null && ReferenceEquals(existing.SourceItems, items) && existing.SourceCount == count)
        {
            return existing.Traversal;
        }

        lock (_traversalLock)
        {
            if (_cachedTraversal != null
                && ReferenceEquals(_cachedTraversal.SourceItems, items)
                && _cachedTraversal.SourceCount == count)
            {
                return _cachedTraversal.Traversal;
            }

            TemplateTraversal built = new(items);
            _cachedTraversal = new CachedTraversal(items, count, built);
            return built;
        }
    }
}
