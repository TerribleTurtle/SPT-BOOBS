using System.Collections.Immutable;
using BOOBS.Catalog;
using BOOBS.Core;
using BOOBS.Features;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;

namespace BOOBS.Loot;

public sealed record WeightedAmmoBoxEntry(
    ResolvedAmmoBox Box,
    double Weight);

public sealed record WeightedLooseItemEntry(
    ResolvedLooseItem Item,
    double Weight);

public sealed record WeightedLootPool(
    int? PartyLevel,
    ImmutableArray<WeightedAmmoBoxEntry> AmmoBoxes,
    ImmutableArray<WeightedLooseItemEntry> LooseItems)
{
    public int TotalCount => AmmoBoxes.Length + LooseItems.Length;
    public bool IsEmpty => TotalCount == 0;
}

public interface ILootWeightCalculator
{
    WeightedLootPool ComputePool(ResolvedSettings settings, int? partyLevel);

    WeightedLootPool ComputePool(
        IReadOnlyList<ResolvedAmmoBox> ammoBoxes,
        IReadOnlyList<ResolvedLooseItem> looseItems,
        ResolvedSettings settings,
        int? partyLevel);
}

/// <summary>
/// Computes per-item relative spawn weights for boxed ammo and curated/auto-discovered loose explosives/flares
/// from <see cref="ResolvedSettings"/> and the active raid's PMC <c>PartyLevel</c>.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed class LootWeightCalculator : ILootWeightCalculator
{
    private const double MaxEmittedWeight = 1e30;

    private readonly IAmmoCatalogService _ammoCatalog;
    private readonly ICustomAmmoBoxService? _customAmmoBoxService;

    public LootWeightCalculator(
        IAmmoCatalogService ammoCatalog,
        ICustomAmmoBoxService customAmmoBoxService)
    {
        _ammoCatalog = ammoCatalog ?? throw new ArgumentNullException(nameof(ammoCatalog));
        _customAmmoBoxService = customAmmoBoxService ?? throw new ArgumentNullException(nameof(customAmmoBoxService));
    }

    internal LootWeightCalculator(IAmmoCatalogService ammoCatalog)
    {
        _ammoCatalog = ammoCatalog ?? throw new ArgumentNullException(nameof(ammoCatalog));
    }

    public WeightedLootPool ComputePool(ResolvedSettings settings, int? partyLevel)
    {
        ArgumentNullException.ThrowIfNull(settings);
        IReadOnlySet<MongoId>? registeredBoxIds = _customAmmoBoxService is { HasRunRegistration: true }
            ? _customAmmoBoxService.RegisteredBoxIds
            : null;
        return ComputePoolCore(_ammoCatalog.AmmoBoxes, _ammoCatalog.LooseItems, settings, partyLevel, registeredBoxIds);
    }

    public WeightedLootPool ComputePool(
        IReadOnlyList<ResolvedAmmoBox> ammoBoxes,
        IReadOnlyList<ResolvedLooseItem> looseItems,
        ResolvedSettings settings,
        int? partyLevel) =>
        ComputePoolCore(ammoBoxes, looseItems, settings, partyLevel, registeredBoxIds: null);

    private static WeightedLootPool ComputePoolCore(
        IReadOnlyList<ResolvedAmmoBox> ammoBoxes,
        IReadOnlyList<ResolvedLooseItem> looseItems,
        ResolvedSettings settings,
        int? partyLevel,
        IReadOnlySet<MongoId>? registeredBoxIds)
    {
        ArgumentNullException.ThrowIfNull(ammoBoxes);
        ArgumentNullException.ThrowIfNull(looseItems);
        ArgumentNullException.ThrowIfNull(settings);

        ImmutableArray<WeightedAmmoBoxEntry>.Builder weightedBoxes =
            ImmutableArray.CreateBuilder<WeightedAmmoBoxEntry>(ammoBoxes.Count);
        ImmutableArray<WeightedLooseItemEntry>.Builder weightedLoose =
            ImmutableArray.CreateBuilder<WeightedLooseItemEntry>(looseItems.Count);

        ComputeAmmoBoxWeights(ammoBoxes, settings, partyLevel, registeredBoxIds, weightedBoxes);
        ComputeLooseItemWeights(looseItems, settings, partyLevel, weightedLoose);

        return new WeightedLootPool(
            PartyLevel: partyLevel,
            AmmoBoxes: weightedBoxes.ToImmutable(),
            LooseItems: weightedLoose.ToImmutable());
    }

    public static double ComputeAmmoLevelTierFactor(
        AmmoCategoryType categoryType,
        AmmoTier tier,
        LevelCurveSettings curve,
        bool enableLevelScaling,
        int? partyLevel)
    {
        ArgumentNullException.ThrowIfNull(curve);

        if (!enableLevelScaling || !partyLevel.HasValue)
        {
            return BoobsConstants.NeutralMultiplier;
        }

        return (categoryType, tier) switch
        {
            // Cap PenMedium at 1.0 above fullLevel so 2-tier calibers like 6_8x51 keep progressing late-wipe.
            (AmmoCategoryType.Default or AmmoCategoryType.Shell, AmmoTier.PenMedium) =>
                InterpolateCurve(partyLevel.Value, curve, curve.PenMediumAtMin, BoobsConstants.NeutralMultiplier, riseExponent: 1.0),
            (AmmoCategoryType.Default or AmmoCategoryType.Shell, AmmoTier.PenHigh) =>
                InterpolateCurve(partyLevel.Value, curve, curve.PenHighAtMin, curve.HighTierAtMax, riseExponent: 1.5),
            (AmmoCategoryType.Default, AmmoTier.PenVeryHigh) =>
                InterpolateCurve(partyLevel.Value, curve, curve.PenVeryHighAtMin, curve.HighTierAtMax, riseExponent: 2.0),
            _ => BoobsConstants.NeutralMultiplier
        };
    }

    public static double ComputeLooseLevelTierFactor(
        LooseItemTier tier,
        LevelCurveSettings curve,
        bool enableLevelScaling,
        int? partyLevel)
    {
        ArgumentNullException.ThrowIfNull(curve);

        if (!enableLevelScaling || !partyLevel.HasValue || tier != LooseItemTier.High)
        {
            return BoobsConstants.NeutralMultiplier;
        }

        return InterpolateCurve(partyLevel.Value, curve, curve.HighLooseAtMin, curve.HighTierAtMax, riseExponent: 1.5);
    }

    /// <summary>
    /// Resolves per-box item override multiplier honoring both <see cref="ResolvedAmmoBox.BoxMongoId"/> and
    /// <see cref="ResolvedAmmoBox.BulletId"/>:
    /// <list type="number">
    ///   <item><description>Exclusion (or a <c>&lt;= 0</c> multiplier) on either ID always wins (<c>0.0</c>).</description></item>
    ///   <item><description>Exact <see cref="ResolvedAmmoBox.BoxMongoId"/> multiplier takes precedence over <see cref="ResolvedAmmoBox.BulletId"/>.</description></item>
    ///   <item><description>Otherwise falls back to <see cref="ResolvedAmmoBox.BulletId"/>, or <c>1.0</c>.</description></item>
    /// </list>
    /// </summary>
    public static double ResolveBoxItemMultiplier(ResolvedAmmoBox box, ResolvedSettings settings)
    {
        ArgumentNullException.ThrowIfNull(box);
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.IsItemExcluded(box.BoxMongoId) || settings.IsItemExcluded(box.BulletId))
        {
            return 0.0;
        }

        bool hasBoxMult = settings.ItemMultipliers.TryGetValue(box.BoxMongoId, out double boxMult);
        bool hasBulletMult = settings.ItemMultipliers.TryGetValue(box.BulletId, out double bulletMult);

        if ((hasBoxMult && (!double.IsFinite(boxMult) || boxMult <= 0.0))
            || (hasBulletMult && (!double.IsFinite(bulletMult) || bulletMult <= 0.0)))
        {
            return 0.0;
        }

        if (hasBoxMult)
        {
            return boxMult;
        }

        if (hasBulletMult)
        {
            return bulletMult;
        }

        return BoobsConstants.NeutralMultiplier;
    }

    private static void ComputeAmmoBoxWeights(
        IReadOnlyList<ResolvedAmmoBox> ammoBoxes,
        ResolvedSettings settings,
        int? partyLevel,
        IReadOnlySet<MongoId>? registeredBoxIds,
        ImmutableArray<WeightedAmmoBoxEntry>.Builder output)
    {
        if (ammoBoxes.Count == 0)
        {
            return;
        }

        Dictionary<string, List<ResolvedAmmoBox>> byCaliber = new(StringComparer.OrdinalIgnoreCase);
        List<string> caliberOrder = [];

        foreach (ResolvedAmmoBox box in ammoBoxes)
        {
            if (!IsAmmoBoxSpawnEligible(box, settings))
            {
                continue;
            }

            if (registeredBoxIds != null && !registeredBoxIds.Contains(box.BoxMongoId))
            {
                continue;
            }

            if (!byCaliber.TryGetValue(box.Caliber, out List<ResolvedAmmoBox>? list))
            {
                list = [];
                byCaliber[box.Caliber] = list;
                caliberOrder.Add(box.Caliber);
            }

            list.Add(box);
        }

        foreach (string caliber in caliberOrder)
        {
            double caliberWeight = settings.CaliberWeights.TryGetValue(caliber, out double configuredWeight)
                ? configuredWeight
                : settings.DefaultModdedCaliberWeight;
            double caliberMultiplier = settings.GetCaliberMultiplier(caliber);
            double categoryTotal = caliberWeight * BoobsConstants.CaliberWeightScaleFactor;

            if (!double.IsFinite(categoryTotal) || categoryTotal <= 0.0
                || !double.IsFinite(caliberMultiplier) || caliberMultiplier <= 0.0)
            {
                continue;
            }

            List<ResolvedAmmoBox> caliberBoxes = byCaliber[caliber];
            Dictionary<(AmmoCategoryType CategoryType, AmmoTier Tier), List<ResolvedAmmoBox>> tierBuckets = [];
            List<(AmmoCategoryType CategoryType, AmmoTier Tier)> bucketOrder = [];

            foreach (ResolvedAmmoBox box in caliberBoxes)
            {
                (AmmoCategoryType, AmmoTier) key = (box.CategoryType, box.Tier);
                if (!tierBuckets.TryGetValue(key, out List<ResolvedAmmoBox>? bucket))
                {
                    bucket = [];
                    tierBuckets[key] = bucket;
                    bucketOrder.Add(key);
                }

                bucket.Add(box);
            }

            double sumBaseMult = 0.0;
            double sumEffMult = 0.0;
            bool hasLowOrMidTier = false;
            Dictionary<(AmmoCategoryType CategoryType, AmmoTier Tier), double> effByBucket = new(bucketOrder.Count);

            foreach (var bucketKey in bucketOrder)
            {
                List<ResolvedAmmoBox> bucketBoxes = tierBuckets[bucketKey];
                bool hasActiveBox = false;
                foreach (ResolvedAmmoBox box in bucketBoxes)
                {
                    if (ResolveBoxItemMultiplier(box, settings) > 0.0)
                    {
                        hasActiveBox = true;
                        break;
                    }
                }

                if (!hasActiveBox)
                {
                    effByBucket[bucketKey] = 0.0;
                    continue;
                }

                double baseMult = GetBaseAmmoTierMultiplier(bucketKey.CategoryType, bucketKey.Tier, settings.TierMultipliers);
                double levelFactor = ComputeAmmoLevelTierFactor(
                    bucketKey.CategoryType,
                    bucketKey.Tier,
                    settings.LevelCurve,
                    settings.EnableLevelScaling,
                    partyLevel);
                double effMult = baseMult * levelFactor;

                effByBucket[bucketKey] = effMult;
                sumBaseMult += baseMult;
                sumEffMult += effMult;

                if (bucketKey.Tier is not (AmmoTier.PenHigh or AmmoTier.PenVeryHigh))
                {
                    hasLowOrMidTier = true;
                }
            }

            bool isClassicParity = settings.Preset == PresetName.Classic
                && !settings.EnableLevelScaling
                && caliberBoxes.Any(static b => b.IsCurated);

            // Sublinear small-pool damping on v4.0.0 presets prevents 1-2 box exotic/modded calibers from flooding loot.
            double poolScale = isClassicParity
                ? BoobsConstants.NeutralMultiplier
                : Math.Min(BoobsConstants.NeutralMultiplier, Math.Sqrt(caliberBoxes.Count / 6.0));
            double effectiveCategoryTotal = categoryTotal * poolScale;

            // Classic preserves exact v3.2.1 sum(M_eff) normalization. v4.0.0 presets floor the denominator
            // at the full 6-tier category base sum so calibers missing Crap/Flesh tiers (e.g. 6_8x51 or
            // pure-AP modded rounds) never inflate AP weights at Level 1 or overshoot above fullLevel.
            double denominator;
            if (isClassicParity)
            {
                denominator = hasLowOrMidTier ? sumEffMult : sumBaseMult;
            }
            else
            {
                bool isShellCaliber = bucketOrder.Any(static b => b.CategoryType == AmmoCategoryType.Shell);
                double fullCategoryBaseSum = ComputeFullCategoryBaseSum(isShellCaliber, settings.TierMultipliers);
                denominator = Math.Max(sumEffMult, fullCategoryBaseSum);
            }

            if (!double.IsFinite(denominator) || denominator <= 0.0)
            {
                continue;
            }

            foreach (var bucketKey in bucketOrder)
            {
                double effMult = effByBucket[bucketKey];
                if (!double.IsFinite(effMult) || effMult <= 0.0)
                {
                    continue;
                }

                List<ResolvedAmmoBox> bucketBoxes = tierBuckets[bucketKey];
                double tierWeight = (effMult / denominator) * effectiveCategoryTotal;
                double baseItemWeight = tierWeight / bucketBoxes.Count;

                foreach (ResolvedAmmoBox box in bucketBoxes)
                {
                    double itemMult = ResolveBoxItemMultiplier(box, settings);
                    if (itemMult <= 0.0)
                    {
                        continue;
                    }

                    double finalWeight = SanitizePositiveWeight(baseItemWeight * caliberMultiplier * itemMult);
                    if (finalWeight > 0.0)
                    {
                        output.Add(new WeightedAmmoBoxEntry(box, finalWeight));
                    }
                }
            }
        }
    }

    private static void ComputeLooseItemWeights(
        IReadOnlyList<ResolvedLooseItem> looseItems,
        ResolvedSettings settings,
        int? partyLevel,
        ImmutableArray<WeightedLooseItemEntry>.Builder output)
    {
        if (looseItems.Count == 0)
        {
            return;
        }

        Dictionary<LooseItemCategory, List<ResolvedLooseItem>> byCategory = [];
        List<LooseItemCategory> categoryOrder = [];

        foreach (ResolvedLooseItem item in looseItems)
        {
            if (!IsLooseItemSpawnEligible(item, settings))
            {
                continue;
            }

            if (!byCategory.TryGetValue(item.Category, out List<ResolvedLooseItem>? list))
            {
                list = [];
                byCategory[item.Category] = list;
                categoryOrder.Add(item.Category);
            }

            list.Add(item);
        }

        foreach (LooseItemCategory category in categoryOrder)
        {
            if (!IsLooseCategoryEnabled(category, settings))
            {
                continue;
            }

            string categoryName = category.ToString();
            double categoryWeight = settings.CaliberWeights.TryGetValue(categoryName, out double configuredWeight)
                ? configuredWeight
                : settings.DefaultModdedCaliberWeight;
            double categoryMultiplier = settings.GetCaliberMultiplier(categoryName);
            double categoryTotal = categoryWeight * BoobsConstants.CaliberWeightScaleFactor;

            if (!double.IsFinite(categoryTotal) || categoryTotal <= 0.0
                || !double.IsFinite(categoryMultiplier) || categoryMultiplier <= 0.0)
            {
                continue;
            }

            List<ResolvedLooseItem> categoryItems = byCategory[category];
            Dictionary<LooseItemTier, List<ResolvedLooseItem>> tierBuckets = [];
            List<LooseItemTier> tierOrder = [];

            foreach (ResolvedLooseItem item in categoryItems)
            {
                if (!tierBuckets.TryGetValue(item.Tier, out List<ResolvedLooseItem>? bucket))
                {
                    bucket = [];
                    tierBuckets[item.Tier] = bucket;
                    tierOrder.Add(item.Tier);
                }

                bucket.Add(item);
            }

            double sumBaseMult = 0.0;
            double sumEffMult = 0.0;
            bool hasLowOrMidTier = false;
            Dictionary<LooseItemTier, double> effByTier = new(tierOrder.Count);

            foreach (LooseItemTier tier in tierOrder)
            {
                List<ResolvedLooseItem> bucketItems = tierBuckets[tier];
                bool hasActiveItem = false;
                foreach (ResolvedLooseItem item in bucketItems)
                {
                    double mult = settings.GetItemMultiplier(item.ItemId);
                    if (double.IsFinite(mult) && mult > 0.0)
                    {
                        hasActiveItem = true;
                        break;
                    }
                }

                if (!hasActiveItem)
                {
                    effByTier[tier] = 0.0;
                    continue;
                }

                double baseMult = settings.TierMultipliers.LooseItem.ForTier(tier);
                double levelFactor = ComputeLooseLevelTierFactor(
                    tier,
                    settings.LevelCurve,
                    settings.EnableLevelScaling,
                    partyLevel);
                double effMult = baseMult * levelFactor;

                effByTier[tier] = effMult;
                sumBaseMult += baseMult;
                sumEffMult += effMult;

                if (tier is not LooseItemTier.High)
                {
                    hasLowOrMidTier = true;
                }
            }

            double denominator = hasLowOrMidTier ? sumEffMult : sumBaseMult;
            if (!double.IsFinite(denominator) || denominator <= 0.0)
            {
                continue;
            }

            foreach (LooseItemTier tier in tierOrder)
            {
                double effMult = effByTier[tier];
                if (!double.IsFinite(effMult) || effMult <= 0.0)
                {
                    continue;
                }

                List<ResolvedLooseItem> bucketItems = tierBuckets[tier];
                double tierWeight = (effMult / denominator) * categoryTotal;
                double baseItemWeight = tierWeight / bucketItems.Count;

                foreach (ResolvedLooseItem item in bucketItems)
                {
                    double itemMult = settings.GetItemMultiplier(item.ItemId);
                    if (!double.IsFinite(itemMult) || itemMult <= 0.0)
                    {
                        continue;
                    }

                    double finalWeight = SanitizePositiveWeight(baseItemWeight * categoryMultiplier * itemMult);
                    if (finalWeight > 0.0)
                    {
                        output.Add(new WeightedLooseItemEntry(item, finalWeight));
                    }
                }
            }
        }
    }

    private static bool IsAmmoBoxSpawnEligible(ResolvedAmmoBox box, ResolvedSettings settings) =>
        box.IsCurated
        || settings.EnableAutoDiscovery
        || settings.IncludedItems.Contains(box.BulletId)
        || settings.IncludedItems.Contains(box.BoxMongoId);

    private static bool IsLooseItemSpawnEligible(ResolvedLooseItem item, ResolvedSettings settings) =>
        item.IsCurated
        || settings.EnableAutoDiscovery
        || settings.IncludedItems.Contains(item.ItemId);

    private static bool IsLooseCategoryEnabled(LooseItemCategory category, ResolvedSettings settings) => category switch
    {
        LooseItemCategory.Grenades => settings.EnableGrenades,
        LooseItemCategory.UGL => settings.EnableUglShells,
        LooseItemCategory.Flares => settings.EnableFlares,
        _ => false
    };

    private static double GetBaseAmmoTierMultiplier(
        AmmoCategoryType categoryType,
        AmmoTier tier,
        TierMultipliersSettings multipliers) => categoryType switch
        {
            AmmoCategoryType.Shell => multipliers.Shell.ForTier(tier),
            _ => multipliers.Default.ForTier(tier)
        };

    private static double ComputeFullCategoryBaseSum(bool isShellCaliber, TierMultipliersSettings multipliers)
    {
        if (isShellCaliber)
        {
            ShellTierMultipliers s = multipliers.Shell;
            return s.Crap + s.PenMedium + s.FleshMedium + s.FleshHigh + s.PenHigh + s.Util;
        }

        DefaultTierMultipliers d = multipliers.Default;
        return d.Crap + d.FleshMedium + d.FleshHigh + d.PenMedium + d.PenHigh + d.PenVeryHigh;
    }

    private static double InterpolateCurve(
        int partyLevel,
        LevelCurveSettings curve,
        double atMin,
        double atMax,
        double riseExponent)
    {
        int minLevel = Math.Min(curve.MinLevel, curve.MaxLevel);
        int maxLevel = Math.Max(curve.MinLevel, curve.MaxLevel);
        int fullLevel = Math.Clamp(curve.FullLevel, minLevel, maxLevel);
        int clamped = Math.Clamp(partyLevel, minLevel, maxLevel);

        if (clamped <= fullLevel)
        {
            int riseSpan = fullLevel - minLevel;
            if (riseSpan <= 0)
            {
                return BoobsConstants.NeutralMultiplier;
            }

            double t = (clamped - minLevel) / (double)riseSpan;
            double curvedT = riseExponent == 1.0 ? t : Math.Pow(t, riseExponent);
            return atMin + (curvedT * (BoobsConstants.NeutralMultiplier - atMin));
        }

        int topSpan = maxLevel - fullLevel;
        if (topSpan <= 0)
        {
            return BoobsConstants.NeutralMultiplier;
        }

        double topT = (clamped - fullLevel) / (double)topSpan;
        return BoobsConstants.NeutralMultiplier + (topT * (atMax - BoobsConstants.NeutralMultiplier));
    }

    private static double SanitizePositiveWeight(double weight)
    {
        if (double.IsNaN(weight) || weight <= 0.0)
        {
            return 0.0;
        }

        return double.IsPositiveInfinity(weight) || weight > MaxEmittedWeight
            ? MaxEmittedWeight
            : weight;
    }
}
