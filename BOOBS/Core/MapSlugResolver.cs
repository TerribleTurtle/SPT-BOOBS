using System.Collections.Frozen;

namespace BOOBS.Core;

/// <summary>
/// Resolves all 13 playable SPT 4.1.6 EFT location IDs, friendly config slugs, aliases (such as <c>labs</c>),
/// overarching <c>factory</c> (covering both day and night Factory unless overridden specifically),
/// and modded map IDs case-insensitively for <c>mapMultipliers</c> lookup and diagnostics.
/// </summary>
public static class MapSlugResolver
{
    private const string OverarchingFactorySlug = "factory";
    /// <summary>
    /// All 13 playable SPT 4.1.6 internal location IDs mapped to their canonical friendly config slugs.
    /// </summary>
    public static readonly FrozenDictionary<string, string> PlayableLocationIdToFriendlySlug =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["bigmap"] = "customs",
            ["factory4_day"] = "factory_day",
            ["factory4_night"] = "factory_night",
            ["interchange"] = "interchange",
            ["laboratory"] = "laboratory",
            ["labyrinth"] = "labyrinth",
            ["lighthouse"] = "lighthouse",
            ["rezervbase"] = "reserve",
            ["sandbox"] = "ground_zero",
            ["sandbox_high"] = "ground_zero_high",
            ["shoreline"] = "shoreline",
            ["tarkovstreets"] = "streets",
            ["woods"] = "woods"
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> AliasToCanonicalSlug =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["bigmap"] = "customs",
            ["customs"] = "customs",
            ["factory"] = OverarchingFactorySlug,
            ["factory4_day"] = "factory_day",
            ["factory_day"] = "factory_day",
            ["factory4_night"] = "factory_night",
            ["factory_night"] = "factory_night",
            ["interchange"] = "interchange",
            ["laboratory"] = "laboratory",
            ["labs"] = "laboratory",
            ["labyrinth"] = "labyrinth",
            ["lighthouse"] = "lighthouse",
            ["rezervbase"] = "reserve",
            ["reserve"] = "reserve",
            ["sandbox"] = "ground_zero",
            ["ground_zero"] = "ground_zero",
            ["sandbox_high"] = "ground_zero_high",
            ["ground_zero_high"] = "ground_zero_high",
            ["shoreline"] = "shoreline",
            ["tarkovstreets"] = "streets",
            ["streets"] = "streets",
            ["woods"] = "woods"
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string[]> AliasesByCanonicalSlug =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["customs"] = ["customs", "bigmap"],
            ["factory_day"] = ["factory_day", "factory4_day"],
            ["factory_night"] = ["factory_night", "factory4_night"],
            ["interchange"] = ["interchange"],
            ["laboratory"] = ["laboratory", "labs"],
            ["labyrinth"] = ["labyrinth"],
            ["lighthouse"] = ["lighthouse"],
            ["reserve"] = ["reserve", "rezervbase"],
            ["ground_zero"] = ["ground_zero", "sandbox"],
            ["ground_zero_high"] = ["ground_zero_high", "sandbox_high"],
            ["shoreline"] = ["shoreline"],
            ["streets"] = ["streets", "tarkovstreets"],
            ["woods"] = ["woods"]
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Converts an EFT location ID or known alias (for example <c>bigmap</c>, <c>labs</c>) into its canonical
    /// friendly slug, preserving unknown or modded map IDs trimmed as-is.
    /// </summary>
    public static string CanonicalizeMapSlug(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            return string.Empty;
        }

        string trimmed = rawKey.Trim();
        return AliasToCanonicalSlug.TryGetValue(trimmed, out string? canonical)
            ? canonical
            : trimmed;
    }

    /// <summary>
    /// Adds the raw location ID, canonical friendly slug, and all recognized aliases for <paramref name="rawId"/>
    /// into <paramref name="slugs"/>.
    /// </summary>
    public static void CollectMatchableMapSlugs(ISet<string> slugs, string? rawId)
    {
        ArgumentNullException.ThrowIfNull(slugs);

        if (string.IsNullOrWhiteSpace(rawId))
        {
            return;
        }

        string trimmed = rawId.Trim();
        slugs.Add(trimmed);

        string canonical = CanonicalizeMapSlug(trimmed);
        slugs.Add(canonical);

        if (AliasesByCanonicalSlug.TryGetValue(canonical, out string[]? aliases))
        {
            foreach (string alias in aliases)
            {
                slugs.Add(alias);
            }
        }

        if (IsFactoryDayOrNightCanonicalSlug(canonical))
        {
            slugs.Add(OverarchingFactorySlug);
        }
    }

    /// <summary>
    /// Resolves the configured <c>mapMultipliers</c> value for a map, checking exact ID, canonical friendly slug,
    /// and recognized aliases (case-insensitively) across <paramref name="mapId"/> and optional
    /// <paramref name="fallbackMapKey"/>.
    /// </summary>
    public static double ResolveMapMultiplier(
        string? mapId,
        FrozenDictionary<string, double> mapMultipliers,
        string? fallbackMapKey = null)
    {
        ArgumentNullException.ThrowIfNull(mapMultipliers);

        if (mapMultipliers.Count == 0)
        {
            return BoobsConstants.NeutralMultiplier;
        }

        if (TryResolveSingleMapMultiplier(mapId, mapMultipliers, out double primary))
        {
            return primary;
        }

        if (!string.IsNullOrWhiteSpace(fallbackMapKey)
            && !string.Equals(fallbackMapKey.Trim(), mapId?.Trim(), StringComparison.OrdinalIgnoreCase)
            && TryResolveSingleMapMultiplier(fallbackMapKey, mapMultipliers, out double fallback))
        {
            return fallback;
        }

        if ((IsFactoryDayOrNightCanonicalSlug(CanonicalizeMapSlug(mapId))
                || IsFactoryDayOrNightCanonicalSlug(CanonicalizeMapSlug(fallbackMapKey)))
            && TryGetCaseInsensitive(mapMultipliers, OverarchingFactorySlug, out double factoryMultiplier))
        {
            return factoryMultiplier;
        }

        return BoobsConstants.NeutralMultiplier;
    }

    private static bool TryResolveSingleMapMultiplier(
        string? rawMapId,
        FrozenDictionary<string, double> mapMultipliers,
        out double multiplier)
    {
        if (string.IsNullOrWhiteSpace(rawMapId))
        {
            multiplier = BoobsConstants.NeutralMultiplier;
            return false;
        }

        string trimmed = rawMapId.Trim();
        if (TryGetCaseInsensitive(mapMultipliers, trimmed, out multiplier))
        {
            return true;
        }

        string canonical = CanonicalizeMapSlug(trimmed);
        if (!string.Equals(canonical, trimmed, StringComparison.OrdinalIgnoreCase)
            && TryGetCaseInsensitive(mapMultipliers, canonical, out multiplier))
        {
            return true;
        }

        if (AliasesByCanonicalSlug.TryGetValue(canonical, out string[]? aliases))
        {
            foreach (string alias in aliases)
            {
                if (string.Equals(alias, trimmed, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(alias, canonical, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (TryGetCaseInsensitive(mapMultipliers, alias, out multiplier))
                {
                    return true;
                }
            }
        }

        multiplier = BoobsConstants.NeutralMultiplier;
        return false;
    }

    private static bool IsFactoryDayOrNightCanonicalSlug(string canonicalSlug) =>
        string.Equals(canonicalSlug, "factory_day", StringComparison.OrdinalIgnoreCase)
        || string.Equals(canonicalSlug, "factory_night", StringComparison.OrdinalIgnoreCase);

    private static bool TryGetCaseInsensitive(
        FrozenDictionary<string, double> mapMultipliers,
        string key,
        out double value)
    {
        if (mapMultipliers.TryGetValue(key, out value))
        {
            return true;
        }

        if (ReferenceEquals(mapMultipliers.Comparer, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (var (configuredKey, configuredValue) in mapMultipliers)
        {
            if (string.Equals(configuredKey.Trim(), key, StringComparison.OrdinalIgnoreCase))
            {
                value = configuredValue;
                return true;
            }
        }

        value = BoobsConstants.NeutralMultiplier;
        return false;
    }
}
