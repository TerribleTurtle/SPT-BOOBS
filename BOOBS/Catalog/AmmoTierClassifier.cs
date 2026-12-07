using BOOBS.Core;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;

namespace BOOBS.Catalog;

/// <summary>
/// Stat-based tier and box-capacity classifier for auto-discovered EFT 4.1+ and modded
/// rounds, shotgun shells, grenades, underbarrel shells, and flares.
/// </summary>
public static class AmmoTierClassifier
{
    public static AmmoTier ClassifyAmmoTier(TemplateItem tpl, AmmoCategoryType categoryType)
    {
        ArgumentNullException.ThrowIfNull(tpl);

        TemplateItemProperties? props = tpl.Properties;
        int pen = props?.PenetrationPower ?? 0;
        double damage = props?.Damage ?? 0.0;

        if (categoryType == AmmoCategoryType.Shell)
        {
            if (damage <= 15.0 || props?.IsLightAndSoundShot == true)
            {
                return AmmoTier.Util;
            }

            if (pen >= 28)
            {
                return AmmoTier.PenHigh;
            }

            if (pen >= 20)
            {
                return AmmoTier.PenMedium;
            }

            double totalDamage = ComputeEffectiveDamage(props, AmmoCategoryType.Shell);
            if (totalDamage >= 320.0)
            {
                return AmmoTier.FleshHigh;
            }

            if (totalDamage >= 210.0)
            {
                return AmmoTier.FleshMedium;
            }

            return AmmoTier.Crap;
        }

        if (pen >= 48)
        {
            return AmmoTier.PenVeryHigh;
        }

        if (pen >= 37)
        {
            return AmmoTier.PenHigh;
        }

        if (pen >= 25)
        {
            return AmmoTier.PenMedium;
        }

        if (damage >= 80.0)
        {
            return AmmoTier.FleshHigh;
        }

        if (damage >= 65.0)
        {
            return AmmoTier.FleshMedium;
        }

        return AmmoTier.Crap;
    }

    internal static double ComputeEffectiveDamage(
        TemplateItemProperties? props,
        AmmoCategoryType categoryType)
    {
        double damage = props?.Damage ?? 0.0;
        if (categoryType != AmmoCategoryType.Shell)
        {
            return damage;
        }

        double projectiles = Math.Max(1.0, props?.ProjectileCount ?? props?.BuckshotBullets ?? 1.0);
        return damage * projectiles;
    }

    public static string ResolveBoxType(
        string canonicalCaliber,
        TemplateItem tpl,
        IReadOnlyDictionary<string, string> caliberDefaultBoxTypes,
        IReadOnlySet<string>? shotgunCalibers = null)
    {
        ArgumentNullException.ThrowIfNull(canonicalCaliber);
        ArgumentNullException.ThrowIfNull(tpl);
        ArgumentNullException.ThrowIfNull(caliberDefaultBoxTypes);

        if (caliberDefaultBoxTypes.TryGetValue(canonicalCaliber, out string? siblingBoxType))
        {
            return siblingBoxType;
        }

        if ((shotgunCalibers != null && shotgunCalibers.Contains(canonicalCaliber))
            || string.Equals(tpl.Properties?.AmmoType, "buckshot", StringComparison.OrdinalIgnoreCase))
        {
            return "Shell";
        }

        int stackMax = tpl.Properties?.StackMaxSize ?? 30;
        return stackMax is > 0 and <= 20 ? "Large" : "Medium";
    }

    public static int ComputeAutoBulletCount(
        TemplateItem tpl,
        AmmoTier tier,
        int? siblingMedianCapacity)
    {
        ArgumentNullException.ThrowIfNull(tpl);

        int anchor = siblingMedianCapacity
            ?? (tpl.Properties?.StackMaxSize is > 0 ? tpl.Properties.StackMaxSize.Value : 30);

        double taper = tier switch
        {
            AmmoTier.PenVeryHigh => 0.50,
            AmmoTier.PenHigh => 0.75,
            _ => 1.00
        };

        int raw = (int)Math.Round(anchor * taper, MidpointRounding.AwayFromZero);
        return Math.Clamp(raw, BoobsConstants.MinAutoBoxBulletCount, BoobsConstants.MaxAutoBoxBulletCount);
    }

    public static LooseItemTier ClassifyLooseItemTier(
        TemplateItem tpl,
        LooseItemCategory category)
    {
        ArgumentNullException.ThrowIfNull(tpl);

        TemplateItemProperties? props = tpl.Properties;
        return category switch
        {
            LooseItemCategory.Grenades => ClassifyGrenadeTier(props),
            LooseItemCategory.UGL => ClassifyUglTier(props),
            LooseItemCategory.Flares => ClassifyFlareTier(tpl.Name),
            _ => LooseItemTier.Medium
        };
    }

    private static LooseItemTier ClassifyGrenadeTier(TemplateItemProperties? props)
    {
        int fragments = props?.FragmentsCount ?? 0;
        if (fragments <= 0)
        {
            return LooseItemTier.Low;
        }

        double fuze = props?.FuzeArmTimeSec ?? 3.5;
        if ((fuze >= 0.0 && fuze <= 2.5) || fragments >= 95)
        {
            return LooseItemTier.High;
        }

        return LooseItemTier.Medium;
    }

    private static LooseItemTier ClassifyUglTier(TemplateItemProperties? props)
    {
        int fragments = props?.FragmentsCount ?? 0;
        double damage = props?.Damage ?? 0.0;
        if (props?.IsLightAndSoundShot == true || (fragments <= 0 && damage < 170.0))
        {
            return LooseItemTier.Low;
        }

        double fuze = props?.FuzeArmTimeSec ?? 0.26;
        if (fragments > 0 && fuze >= 0.0 && fuze <= 0.10)
        {
            return LooseItemTier.High;
        }

        return LooseItemTier.Medium;
    }

    private static LooseItemTier ClassifyFlareTier(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return LooseItemTier.Low;
        }

        if (rawName.Contains("red", StringComparison.OrdinalIgnoreCase)
            || rawName.Contains("acidgreen", StringComparison.OrdinalIgnoreCase)
            || rawName.Contains("blue", StringComparison.OrdinalIgnoreCase)
            || rawName.Contains("airdrop", StringComparison.OrdinalIgnoreCase))
        {
            return LooseItemTier.High;
        }

        if (rawName.Contains("green", StringComparison.OrdinalIgnoreCase))
        {
            return LooseItemTier.Medium;
        }

        return LooseItemTier.Low;
    }
}
