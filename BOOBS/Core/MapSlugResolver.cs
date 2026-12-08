using System.Collections.Frozen;

namespace BOOBS.Core;

/// <summary>
/// Resolves all 18 playable SPT 5.0 EFT location IDs, PascalCase <c>LocationTable</c> property keys,
/// friendly config slugs, aliases (such as <c>labs</c>), overarching <c>factory</c> (covering
/// <c>factory_day</c>, <c>factory_night</c>, and <c>factory_event</c> unless overridden specifically),
/// <c>laboratory</c>/<c>labs</c> variant inheritance (<c>laboratory_dark</c> and <c>laboratory_event</c>),
/// tutorial <c>sandbox_start</c> identification, and modded map IDs case-insensitively.
/// </summary>
public static class MapSlugResolver
{
    public const string TutorialSandboxStartMapId = "sandbox_start";

    private const string OverarchingFactorySlug = "factory";
    private const string ParentLaboratorySlug = "laboratory";

    private readonly record struct PlayableMapDefinition(
        string LocationId,
        string CanonicalSlug,
        string? ExtraAlias = null);

    private static readonly FrozenDictionary<string, string> LocationTablePropertyToMapId =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Factory4Day"] = "factory4_day",
            ["Factory4Night"] = "factory4_night",
            ["FactoryEvent"] = "factory_event",
            ["LaboratoryDark"] = "laboratory_dark",
            ["LaboratoryEvent"] = "laboratory_event",
            ["SandboxHigh"] = "sandbox_high",
            ["SandboxStart"] = TutorialSandboxStartMapId,
            ["TerminalUi"] = "terminal_ui"
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly PlayableMapDefinition[] PlayableMaps =
    [
        new("bigmap", "customs"),
        new("factory4_day", "factory_day"),
        new("factory4_night", "factory_night"),
        new("factory_event", "factory_event"),
        new("icebreaker", "icebreaker"),
        new("interchange", "interchange"),
        new("laboratory", "laboratory", ExtraAlias: "labs"),
        new("laboratory_dark", "laboratory_dark"),
        new("laboratory_event", "laboratory_event"),
        new("labyrinth", "labyrinth"),
        new("lighthouse", "lighthouse"),
        new("rezervbase", "reserve"),
        new("sandbox", "ground_zero"),
        new("sandbox_high", "ground_zero_high"),
        new("shoreline", "shoreline"),
        new("tarkovstreets", "streets"),
        new("terminal", "terminal"),
        new("woods", "woods")
    ];

    /// <summary>
    /// All 18 playable SPT 5.0 internal location IDs mapped to their canonical friendly config slugs.
    /// </summary>
    public static readonly FrozenDictionary<string, string> PlayableLocationIdToFriendlySlug;

    private static readonly FrozenDictionary<string, string> AliasToCanonicalSlug;

    private static readonly FrozenDictionary<string, string[]> AliasesByCanonicalSlug;

    static MapSlugResolver()
    {
        Dictionary<string, string> playableById = new(PlayableMaps.Length, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string[]> aliasesByCanonical = new(PlayableMaps.Length, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> aliasToCanonical = new(StringComparer.OrdinalIgnoreCase)
        {
            [OverarchingFactorySlug] = OverarchingFactorySlug
        };

        foreach (PlayableMapDefinition map in PlayableMaps)
        {
            playableById[map.LocationId] = map.CanonicalSlug;

            List<string> aliases = [map.CanonicalSlug];
            if (!string.Equals(map.LocationId, map.CanonicalSlug, StringComparison.OrdinalIgnoreCase))
            {
                aliases.Add(map.LocationId);
            }

            if (!string.IsNullOrWhiteSpace(map.ExtraAlias))
            {
                aliases.Add(map.ExtraAlias);
            }

            foreach (var (propertyName, mappedLocationId) in LocationTablePropertyToMapId.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                if (string.Equals(mappedLocationId, map.LocationId, StringComparison.OrdinalIgnoreCase)
                    && !aliases.Contains(propertyName, StringComparer.OrdinalIgnoreCase))
                {
                    aliases.Add(propertyName);
                }
            }

            string[] aliasArray = [.. aliases];
            aliasesByCanonical[map.CanonicalSlug] = aliasArray;
            foreach (string alias in aliasArray)
            {
                aliasToCanonical[alias] = map.CanonicalSlug;
            }
        }

        PlayableLocationIdToFriendlySlug = playableById.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        AliasesByCanonicalSlug = aliasesByCanonical.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        AliasToCanonicalSlug = aliasToCanonical.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Normalizes PascalCase <c>LocationTable</c> property keys (such as <c>Factory4Day</c>, <c>LaboratoryDark</c>,
    /// <c>SandboxStart</c>, or <c>TerminalUi</c>) into their snake_case EFT location IDs, preserving other IDs trimmed as-is.
    /// </summary>
    public static string NormalizeLocationId(string? rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId))
        {
            return string.Empty;
        }

        string trimmed = rawId.Trim();
        return LocationTablePropertyToMapId.TryGetValue(trimmed, out string? mapped)
            ? mapped
            : trimmed;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="rawMapId"/> refers to EFT's Ground Zero tutorial
    /// location (<c>sandbox_start</c> / <c>SandboxStart</c>).
    /// </summary>
    public static bool IsTutorialMapId(string? rawMapId) =>
        !string.IsNullOrWhiteSpace(rawMapId)
        && string.Equals(
            NormalizeLocationId(rawMapId),
            TutorialSandboxStartMapId,
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Converts an EFT location ID, PascalCase <c>LocationTable</c> property key, or known alias
    /// (for example <c>bigmap</c>, <c>FactoryEvent</c>, <c>labs</c>) into its canonical friendly slug,
    /// preserving unknown or modded map IDs trimmed as-is.
    /// </summary>
    public static string CanonicalizeMapSlug(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            return string.Empty;
        }

        string normalized = NormalizeLocationId(rawKey);
        return AliasToCanonicalSlug.TryGetValue(normalized, out string? canonical)
            ? canonical
            : normalized;
    }

    /// <summary>
    /// Adds the raw location ID, normalized EFT ID, canonical friendly slug, recognized 1:1 aliases,
    /// and inherited variant parent slugs (<c>factory</c> or <c>laboratory</c>/<c>labs</c>) for <paramref name="rawId"/>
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

        string normalized = NormalizeLocationId(trimmed);
        slugs.Add(normalized);

        string canonical = CanonicalizeMapSlug(normalized);
        slugs.Add(canonical);

        if (AliasesByCanonicalSlug.TryGetValue(canonical, out string[]? aliases))
        {
            foreach (string alias in aliases)
            {
                slugs.Add(alias);
            }
        }

        if (IsFactoryVariantCanonicalSlug(canonical))
        {
            slugs.Add(OverarchingFactorySlug);
        }
        else if (IsLaboratoryVariantCanonicalSlug(canonical)
                 && AliasesByCanonicalSlug.TryGetValue(ParentLaboratorySlug, out string[]? labAliases))
        {
            foreach (string labAlias in labAliases)
            {
                slugs.Add(labAlias);
            }
        }
    }

    /// <summary>
    /// Resolves the configured <c>mapMultipliers</c> value for a map, checking exact ID, normalized EFT ID,
    /// canonical friendly slug, and 1:1 aliases across <paramref name="mapId"/> and optional
    /// <paramref name="fallbackMapKey"/>, then falling back to parent variant multipliers (<c>factory</c> for
    /// Factory variants and <c>laboratory</c>/<c>labs</c> for Labs variants).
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

        bool hasDistinctFallback = !string.IsNullOrWhiteSpace(fallbackMapKey)
            && !string.Equals(fallbackMapKey.Trim(), mapId?.Trim(), StringComparison.OrdinalIgnoreCase);
        if (hasDistinctFallback
            && TryResolveSingleMapMultiplier(fallbackMapKey, mapMultipliers, out double fallback))
        {
            return fallback;
        }

        if (TryResolveVariantParentMultiplier(mapId, mapMultipliers, out double primaryParent))
        {
            return primaryParent;
        }

        if (hasDistinctFallback
            && TryResolveVariantParentMultiplier(fallbackMapKey, mapMultipliers, out double fallbackParent))
        {
            return fallbackParent;
        }

        return BoobsConstants.NeutralMultiplier;
    }

    private static bool TryResolveVariantParentMultiplier(
        string? rawMapId,
        FrozenDictionary<string, double> mapMultipliers,
        out double multiplier)
    {
        string canonical = CanonicalizeMapSlug(rawMapId);
        if (IsFactoryVariantCanonicalSlug(canonical)
            && TryGetCaseInsensitive(mapMultipliers, OverarchingFactorySlug, out multiplier))
        {
            return true;
        }

        if (IsLaboratoryVariantCanonicalSlug(canonical)
            && TryResolveSingleMapMultiplier(ParentLaboratorySlug, mapMultipliers, out multiplier))
        {
            return true;
        }

        multiplier = BoobsConstants.NeutralMultiplier;
        return false;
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

        string normalized = NormalizeLocationId(trimmed);
        if (!string.Equals(normalized, trimmed, StringComparison.OrdinalIgnoreCase)
            && TryGetCaseInsensitive(mapMultipliers, normalized, out multiplier))
        {
            return true;
        }

        string canonical = CanonicalizeMapSlug(normalized);
        if (!string.Equals(canonical, trimmed, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(canonical, normalized, StringComparison.OrdinalIgnoreCase)
            && TryGetCaseInsensitive(mapMultipliers, canonical, out multiplier))
        {
            return true;
        }

        if (AliasesByCanonicalSlug.TryGetValue(canonical, out string[]? aliases))
        {
            foreach (string alias in aliases)
            {
                if (string.Equals(alias, trimmed, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(alias, normalized, StringComparison.OrdinalIgnoreCase)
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

    private static bool IsFactoryVariantCanonicalSlug(string canonicalSlug) =>
        string.Equals(canonicalSlug, "factory_day", StringComparison.OrdinalIgnoreCase)
        || string.Equals(canonicalSlug, "factory_night", StringComparison.OrdinalIgnoreCase)
        || string.Equals(canonicalSlug, "factory_event", StringComparison.OrdinalIgnoreCase);

    private static bool IsLaboratoryVariantCanonicalSlug(string canonicalSlug) =>
        string.Equals(canonicalSlug, "laboratory_dark", StringComparison.OrdinalIgnoreCase)
        || string.Equals(canonicalSlug, "laboratory_event", StringComparison.OrdinalIgnoreCase);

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
