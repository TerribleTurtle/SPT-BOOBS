using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SPTarkov.Common.Models.Logging;
using SPTarkov.Server.Core.Models.Common;

namespace BOOBS.Core;

public static partial class ConfigLoader
{
    public static ResolvedSettings Resolve(BoobsConfig raw, ISptLogger<ConfigProvider>? logger = null) =>
        ResolveCore(raw, ConfigOverlayProvenance.Empty, logger);

    internal static PresetDefinition ResolveEffectivePresetDefaults(
        string? rawPreset,
        CustomPresetConfig? custom)
    {
        PresetName preset = ParsePreset(rawPreset, ConfigOverlayProvenance.Empty, logger: null);
        PresetDefinition baseDef = BoobsConstants.GetPresetDefinition(preset);
        if (preset != PresetName.Custom || custom == null)
        {
            return baseDef;
        }

        ResolvedSettings resolved = ResolveCore(
            new BoobsConfig { Preset = nameof(PresetName.Custom), Custom = custom },
            ConfigOverlayProvenance.Empty,
            logger: null);

        return new PresetDefinition(
            BaseSpawnChanceMultiplier: resolved.BaseSpawnChanceMultiplier,
            EnableLevelScaling: resolved.EnableLevelScaling,
            IncludeLooseAmmoSpawnpoints: resolved.IncludeLooseAmmoSpawnpoints,
            LevelCurve: resolved.LevelCurve,
            DefaultModdedCaliberWeight: resolved.DefaultModdedCaliberWeight,
            CaliberWeights: resolved.CaliberWeights,
            TierMultipliers: resolved.TierMultipliers);
    }

    private static ResolvedSettings ResolveCore(
        BoobsConfig raw,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        LogUnknownExtensionKeys(raw.ExtensionData, scopeKey: "root", scopeSuffix: null, provenance, logger);
        if (raw.Custom != null)
        {
            LogCustomExtensionKeys(raw.Custom, provenance, logger);
        }

        PresetName preset = ParsePreset(raw.Preset, provenance, logger);
        PresetDefinition baseDef = BoobsConstants.GetPresetDefinition(preset);
        CustomPresetConfig? custom = preset == PresetName.Custom ? (raw.Custom ?? new CustomPresetConfig()) : null;

        if (preset == PresetName.Custom)
        {
            LogCustomSection3Overrides(raw, provenance, logger);
        }
        else if (raw.Custom != null && provenance.IsFromOverlay("custom"))
        {
            logger?.Warning(
                $"[{BoobsConstants.ModName}] 'custom' block in {UserConfigFileName} is ignored because active preset is '{preset}' (set \"preset\": \"Custom\" to activate 'custom.*' settings).");
        }

        double baseSpawnChance = custom?.BaseSpawnChanceMultiplier.HasValue == true
            ? SanitizeNonNegative(
                custom.BaseSpawnChanceMultiplier.Value,
                baseDef.BaseSpawnChanceMultiplier,
                "custom.baseSpawnChanceMultiplier",
                provenance,
                logger)
            : baseDef.BaseSpawnChanceMultiplier;

        double spawnChanceMult = SanitizeNonNegative(
            raw.SpawnChanceMultiplier,
            BoobsConstants.DefaultSpawnChanceMultiplier,
            "spawnChanceMultiplier",
            provenance,
            logger);

        bool enableLevelScaling = raw.EnableLevelScaling ?? custom?.EnableLevelScaling ?? baseDef.EnableLevelScaling;
        bool includeLooseAmmo = raw.IncludeLooseAmmoSpawnpoints ?? custom?.IncludeLooseAmmoSpawnpoints ?? baseDef.IncludeLooseAmmoSpawnpoints;
        LevelCurveSettings levelCurve = ResolveLevelCurve(custom?.LevelCurve, baseDef.LevelCurve, provenance, logger);

        double defaultModdedCaliberWeight = custom?.DefaultModdedCaliberWeight.HasValue == true
            ? SanitizeNonNegative(
                custom.DefaultModdedCaliberWeight.Value,
                baseDef.DefaultModdedCaliberWeight,
                "custom.defaultModdedCaliberWeight",
                provenance,
                logger)
            : baseDef.DefaultModdedCaliberWeight;

        FrozenDictionary<string, double> caliberWeights = ResolveCaliberWeights(
            custom?.CaliberWeights,
            baseDef.CaliberWeights,
            provenance,
            logger);

        TierMultipliersSettings tierMultipliers = ResolveTierMultipliers(
            custom?.TierMultipliers,
            baseDef.TierMultipliers,
            provenance,
            logger);

        FrozenDictionary<string, double> mapMultipliers = ResolveNamedMultipliers(
            raw.MapMultipliers,
            "mapMultipliers",
            provenance,
            logger,
            canonicalizeMapSlugs: true);

        FrozenDictionary<string, double> caliberMultipliers = ResolveNamedMultipliers(
            raw.CaliberMultipliers,
            "caliberMultipliers",
            provenance,
            logger);

        var (excludedItems, includedItems, itemMultipliers) = ResolvePerItemOverrides(
            raw.ExcludedItems,
            raw.IncludedItems,
            raw.ItemMultipliers,
            provenance,
            logger);

        FrozenSet<MongoId> spawnpointBlacklist = ResolveSpawnpointBlacklist(
            raw.SpawnpointItemBlacklist,
            provenance,
            logger);

        return new ResolvedSettings(
            Enabled: raw.Enabled,
            Preset: preset,
            BaseSpawnChanceMultiplier: baseSpawnChance,
            SpawnChanceMultiplier: spawnChanceMult,
            EnableGrenades: raw.EnableGrenades,
            EnableUglShells: raw.EnableUglShells,
            EnableFlares: raw.EnableFlares,
            EnableAutoDiscovery: raw.EnableAutoDiscovery,
            DebugLogs: raw.DebugLogs,
            EnableLevelScaling: enableLevelScaling,
            IncludeLooseAmmoSpawnpoints: includeLooseAmmo,
            LevelCurve: levelCurve,
            DefaultModdedCaliberWeight: defaultModdedCaliberWeight,
            CaliberWeights: caliberWeights,
            TierMultipliers: tierMultipliers,
            MapMultipliers: mapMultipliers,
            CaliberMultipliers: caliberMultipliers,
            ItemMultipliers: itemMultipliers,
            ExcludedItems: excludedItems,
            IncludedItems: includedItems,
            SpawnpointItemBlacklist: spawnpointBlacklist);
    }

    public static bool TryParseMongoId(string? raw, out MongoId id)
    {
        id = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        if (trimmed.Length != 24)
        {
            return false;
        }

        for (int i = 0; i < trimmed.Length; i++)
        {
            if (!Uri.IsHexDigit(trimmed[i]))
            {
                return false;
            }
        }

        id = new MongoId(trimmed.ToLowerInvariant());
        return true;
    }

    internal static bool TryParseNamedEnum<TEnum>(string? raw, bool ignoreCase, out TEnum value)
        where TEnum : struct, Enum
    {
        value = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        char first = trimmed[0];
        if (char.IsAsciiDigit(first) || first is '+' or '-' || trimmed.Contains(',', StringComparison.Ordinal))
        {
            return false;
        }

        return Enum.TryParse(trimmed, ignoreCase, out value) && Enum.IsDefined(value);
    }

    private static PresetName ParsePreset(
        string? rawPreset,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        if (TryParseNamedEnum(rawPreset, ignoreCase: true, out PresetName parsedPreset))
        {
            return parsedPreset;
        }

        string trimmed = rawPreset?.Trim() ?? string.Empty;
        string sourceFile = provenance.ResolveSourceFile("preset");
        string? suggestion = SuggestClosestKey(trimmed, ValidPresetNames);
        string didYouMean = suggestion != null ? $" (did you mean '{suggestion}'?)" : string.Empty;
        logger?.Warning(
            $"[{BoobsConstants.ModName}] Unknown preset '{rawPreset}' in {sourceFile}{didYouMean}; falling back to 'Balanced'. Valid presets: Classic, Hardcore, Balanced, Abundant, Custom.");
        return PresetName.Balanced;
    }

    private static LevelCurveSettings ResolveLevelCurve(
        LevelCurveDto? dto,
        LevelCurveSettings fallback,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        if (dto == null)
        {
            return fallback;
        }

        int minL = Math.Max(BoobsConstants.MinPlayerLevel, dto.MinLevel ?? fallback.MinLevel);
        if (dto.MinLevel.HasValue && dto.MinLevel.Value < BoobsConstants.MinPlayerLevel)
        {
            string src = provenance.ResolveSourceFile("custom.levelCurve.minLevel");
            logger?.Warning(
                $"[{BoobsConstants.ModName}] 'custom.levelCurve.minLevel' ({dto.MinLevel.Value.ToString(CultureInfo.InvariantCulture)}) in {src} is below {BoobsConstants.MinPlayerLevel} and was clamped to {minL.ToString(CultureInfo.InvariantCulture)}.");
        }

        int fullL = Math.Max(minL, dto.FullLevel ?? fallback.FullLevel);
        if (dto.FullLevel.HasValue && dto.FullLevel.Value < minL)
        {
            string src = provenance.ResolveSourceFile("custom.levelCurve.fullLevel");
            logger?.Warning(
                $"[{BoobsConstants.ModName}] 'custom.levelCurve.fullLevel' ({dto.FullLevel.Value.ToString(CultureInfo.InvariantCulture)}) in {src} is below minLevel ({minL.ToString(CultureInfo.InvariantCulture)}) and was clamped to {fullL.ToString(CultureInfo.InvariantCulture)}.");
        }

        int maxL = Math.Max(fullL, dto.MaxLevel ?? fallback.MaxLevel);
        if (dto.MaxLevel.HasValue && dto.MaxLevel.Value < fullL)
        {
            string src = provenance.ResolveSourceFile("custom.levelCurve.maxLevel");
            logger?.Warning(
                $"[{BoobsConstants.ModName}] 'custom.levelCurve.maxLevel' ({dto.MaxLevel.Value.ToString(CultureInfo.InvariantCulture)}) in {src} is below fullLevel ({fullL.ToString(CultureInfo.InvariantCulture)}) and was clamped to {maxL.ToString(CultureInfo.InvariantCulture)}.");
        }

        return new LevelCurveSettings(
            MinLevel: minL,
            FullLevel: fullL,
            MaxLevel: maxL,
            PenMediumAtMin: SanitizeNonNegative(dto.PenMediumAtMin ?? fallback.PenMediumAtMin, fallback.PenMediumAtMin, "custom.levelCurve.penMediumAtMin", provenance, logger),
            PenHighAtMin: SanitizeNonNegative(dto.PenHighAtMin ?? fallback.PenHighAtMin, fallback.PenHighAtMin, "custom.levelCurve.penHighAtMin", provenance, logger),
            PenVeryHighAtMin: SanitizeNonNegative(dto.PenVeryHighAtMin ?? fallback.PenVeryHighAtMin, fallback.PenVeryHighAtMin, "custom.levelCurve.penVeryHighAtMin", provenance, logger),
            HighLooseAtMin: SanitizeNonNegative(dto.HighLooseAtMin ?? fallback.HighLooseAtMin, fallback.HighLooseAtMin, "custom.levelCurve.highLooseAtMin", provenance, logger),
            HighTierAtMax: SanitizeNonNegative(dto.HighTierAtMax ?? fallback.HighTierAtMax, fallback.HighTierAtMax, "custom.levelCurve.highTierAtMax", provenance, logger));
    }

    private static FrozenDictionary<string, double> ResolveCaliberWeights(
        Dictionary<string, double?>? rawWeights,
        FrozenDictionary<string, double> fallback,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        if (rawWeights is not { Count: > 0 })
        {
            return fallback;
        }

        Dictionary<string, double> resolved = new(fallback, StringComparer.OrdinalIgnoreCase);
        foreach (var (rawKey, rawVal) in rawWeights)
        {
            if (string.IsNullOrWhiteSpace(rawKey))
            {
                string blankSrc = provenance.ResolveSourceFile("custom.caliberWeights.");
                logger?.Warning($"[{BoobsConstants.ModName}] Ignoring blank key in custom.caliberWeights ({blankSrc}).");
                continue;
            }

            string key = rawKey.Trim();
            if (!rawVal.HasValue)
            {
                // Null clears a custom override back to preset default (or removes a custom-only caliber).
                if (fallback.TryGetValue(key, out double defaultVal))
                {
                    resolved[key] = defaultVal;
                }
                else
                {
                    resolved.Remove(key);
                }

                continue;
            }

            double defaultFallback = fallback.GetValueOrDefault(key, BoobsConstants.DefaultModdedCaliberWeight);
            resolved[key] = SanitizeNonNegative(
                rawVal.Value,
                defaultFallback,
                $"custom.caliberWeights.{key}",
                provenance,
                logger);
        }

        return resolved.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static TierMultipliersSettings ResolveTierMultipliers(
        TierMultipliersDto? dto,
        TierMultipliersSettings fallback,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        if (dto == null)
        {
            return fallback;
        }

        DefaultTierMultipliers defTiers = dto.Default == null
            ? fallback.Default
            : new DefaultTierMultipliers(
                Crap: SanitizeNonNegative(dto.Default.Crap ?? fallback.Default.Crap, fallback.Default.Crap, "custom.tierMultipliers.default.Crap", provenance, logger),
                FleshMedium: SanitizeNonNegative(dto.Default.FleshMedium ?? fallback.Default.FleshMedium, fallback.Default.FleshMedium, "custom.tierMultipliers.default.FleshMedium", provenance, logger),
                FleshHigh: SanitizeNonNegative(dto.Default.FleshHigh ?? fallback.Default.FleshHigh, fallback.Default.FleshHigh, "custom.tierMultipliers.default.FleshHigh", provenance, logger),
                PenMedium: SanitizeNonNegative(dto.Default.PenMedium ?? fallback.Default.PenMedium, fallback.Default.PenMedium, "custom.tierMultipliers.default.PenMedium", provenance, logger),
                PenHigh: SanitizeNonNegative(dto.Default.PenHigh ?? fallback.Default.PenHigh, fallback.Default.PenHigh, "custom.tierMultipliers.default.PenHigh", provenance, logger),
                PenVeryHigh: SanitizeNonNegative(dto.Default.PenVeryHigh ?? fallback.Default.PenVeryHigh, fallback.Default.PenVeryHigh, "custom.tierMultipliers.default.PenVeryHigh", provenance, logger));

        ShellTierMultipliers shellTiers = dto.Shell == null
            ? fallback.Shell
            : new ShellTierMultipliers(
                Crap: SanitizeNonNegative(dto.Shell.Crap ?? fallback.Shell.Crap, fallback.Shell.Crap, "custom.tierMultipliers.shell.Crap", provenance, logger),
                PenMedium: SanitizeNonNegative(dto.Shell.PenMedium ?? fallback.Shell.PenMedium, fallback.Shell.PenMedium, "custom.tierMultipliers.shell.PenMedium", provenance, logger),
                FleshMedium: SanitizeNonNegative(dto.Shell.FleshMedium ?? fallback.Shell.FleshMedium, fallback.Shell.FleshMedium, "custom.tierMultipliers.shell.FleshMedium", provenance, logger),
                FleshHigh: SanitizeNonNegative(dto.Shell.FleshHigh ?? fallback.Shell.FleshHigh, fallback.Shell.FleshHigh, "custom.tierMultipliers.shell.FleshHigh", provenance, logger),
                PenHigh: SanitizeNonNegative(dto.Shell.PenHigh ?? fallback.Shell.PenHigh, fallback.Shell.PenHigh, "custom.tierMultipliers.shell.PenHigh", provenance, logger),
                Util: SanitizeNonNegative(dto.Shell.Util ?? fallback.Shell.Util, fallback.Shell.Util, "custom.tierMultipliers.shell.Util", provenance, logger));

        LooseItemTierMultipliers looseTiers = dto.LooseItem == null
            ? fallback.LooseItem
            : new LooseItemTierMultipliers(
                Low: SanitizeNonNegative(dto.LooseItem.Low ?? fallback.LooseItem.Low, fallback.LooseItem.Low, "custom.tierMultipliers.looseItem.Low", provenance, logger),
                Medium: SanitizeNonNegative(dto.LooseItem.Medium ?? fallback.LooseItem.Medium, fallback.LooseItem.Medium, "custom.tierMultipliers.looseItem.Medium", provenance, logger),
                High: SanitizeNonNegative(dto.LooseItem.High ?? fallback.LooseItem.High, fallback.LooseItem.High, "custom.tierMultipliers.looseItem.High", provenance, logger));

        return new TierMultipliersSettings(defTiers, shellTiers, looseTiers);
    }

    private static FrozenDictionary<string, double> ResolveNamedMultipliers(
        Dictionary<string, double?>? raw,
        string fieldLabel,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger,
        bool canonicalizeMapSlugs = false)
    {
        Dictionary<string, double> resolved = new(StringComparer.OrdinalIgnoreCase);
        if (raw is not { Count: > 0 })
        {
            return resolved.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        }

        Dictionary<string, string>? storedKeyByCanonical = canonicalizeMapSlugs
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : null;

        foreach (var (rawKey, rawVal) in raw)
        {
            if (string.IsNullOrWhiteSpace(rawKey))
            {
                string blankSrc = provenance.ResolveSourceFile($"{fieldLabel}.");
                logger?.Warning($"[{BoobsConstants.ModName}] Ignoring blank key in {fieldLabel} ({blankSrc}).");
                continue;
            }

            string key = rawKey.Trim();
            string? canonicalKey = canonicalizeMapSlugs
                ? MapSlugResolver.CanonicalizeMapSlug(key)
                : null;

            if (storedKeyByCanonical != null
                && canonicalKey != null
                && storedKeyByCanonical.TryGetValue(canonicalKey, out string? priorKey))
            {
                resolved.Remove(priorKey);
                storedKeyByCanonical.Remove(canonicalKey);
            }

            if (!rawVal.HasValue)
            {
                resolved.Remove(key);
                continue;
            }

            resolved[key] = SanitizeNonNegative(
                rawVal.Value,
                BoobsConstants.NeutralMultiplier,
                $"{fieldLabel}.{key}",
                provenance,
                logger);

            if (storedKeyByCanonical != null && canonicalKey != null)
            {
                storedKeyByCanonical[canonicalKey] = key;
            }
        }

        return resolved.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static (
        FrozenSet<MongoId> ExcludedItems,
        FrozenSet<MongoId> IncludedItems,
        FrozenDictionary<MongoId, double> ItemMultipliers)
        ResolvePerItemOverrides(
            List<string?>? rawExcluded,
            List<string?>? rawIncluded,
            Dictionary<string, double?>? rawItemMultipliers,
            ConfigOverlayProvenance provenance,
            ISptLogger<ConfigProvider>? logger)
    {
        HashSet<MongoId> excluded = ParseMongoIdList(rawExcluded, "excludedItems", provenance, logger);
        HashSet<MongoId> included = ParseMongoIdList(rawIncluded, "includedItems", provenance, logger);

        if (excluded.Count > 0 && included.Count > 0)
        {
            List<MongoId> conflicts = [.. included.Where(excluded.Contains)];
            foreach (MongoId conflict in conflicts)
            {
                included.Remove(conflict);
                string exclSrc = provenance.ResolveSourceFile($"excludedItems.{conflict}");
                string inclSrc = provenance.ResolveSourceFile($"includedItems.{conflict}");
                string conflictMessage = string.Equals(exclSrc, inclSrc, StringComparison.Ordinal)
                    ? $"[{BoobsConstants.ModName}] Item '{conflict}' appears in both excludedItems and includedItems in {exclSrc}; excludedItems wins."
                    : $"[{BoobsConstants.ModName}] Item '{conflict}' appears in both excludedItems ({exclSrc}) and includedItems ({inclSrc}); excludedItems wins.";
                logger?.Warning(conflictMessage);
            }
        }

        HashSet<MongoId> foldedZeroExcluded = [];
        Dictionary<MongoId, double> resolvedMultipliers = [];

        if (rawItemMultipliers is { Count: > 0 })
        {
            HashSet<MongoId> seenIds = [];
            HashSet<string> warnedMalformed = new(StringComparer.Ordinal);
            HashSet<MongoId> warnedDuplicates = [];
            HashSet<MongoId> warnedOverlaps = [];

            foreach (var (rawKey, rawVal) in rawItemMultipliers)
            {
                string trimmedRawKey = rawKey?.Trim() ?? string.Empty;
                string entrySource = provenance.ResolveSourceFile($"itemMultipliers.{trimmedRawKey}");

                if (!TryParseMongoId(rawKey, out MongoId id))
                {
                    if (warnedMalformed.Add(rawKey ?? string.Empty))
                    {
                        logger?.Warning(
                            $"[{BoobsConstants.ModName}] Ignoring malformed MongoId '{rawKey}' in itemMultipliers ({entrySource}; expected a 24-character hex template ID).");
                    }

                    continue;
                }

                if (!seenIds.Add(id) && warnedDuplicates.Add(id))
                {
                    logger?.Warning(
                        $"[{BoobsConstants.ModName}] Duplicate MongoId '{id}' in itemMultipliers ({entrySource}); using latest value.");
                }

                if (!rawVal.HasValue)
                {
                    resolvedMultipliers.Remove(id);
                    foldedZeroExcluded.Remove(id);
                    continue;
                }

                double sanitized = SanitizeRange(
                    rawVal.Value,
                    fallback: BoobsConstants.NeutralMultiplier,
                    min: 0.0,
                    max: BoobsConstants.MaxPerItemMultiplier,
                    fieldName: $"itemMultipliers.{rawKey}",
                    sourceLookupPath: $"itemMultipliers.{trimmedRawKey}",
                    provenance: provenance,
                    logger: logger);

                if (excluded.Contains(id))
                {
                    resolvedMultipliers.Remove(id);
                    if (sanitized > 0.0 && warnedOverlaps.Add(id))
                    {
                        string exclSrc = provenance.ResolveSourceFile($"excludedItems.{id}");
                        string overlapMsg = string.Equals(exclSrc, entrySource, StringComparison.Ordinal)
                            ? $"[{BoobsConstants.ModName}] Item '{id}' appears in both excludedItems and itemMultipliers ({FormatConfigNumber(sanitized)}x) in {entrySource}; excludedItems wins and the multiplier is ignored."
                            : $"[{BoobsConstants.ModName}] Item '{id}' appears in both excludedItems ({exclSrc}) and itemMultipliers ({FormatConfigNumber(sanitized)}x in {entrySource}); excludedItems wins and the multiplier is ignored.";
                        logger?.Warning(overlapMsg);
                    }

                    continue;
                }

                if (sanitized <= 0.0)
                {
                    resolvedMultipliers.Remove(id);
                    foldedZeroExcluded.Add(id);
                    if (included.Remove(id))
                    {
                        string inclSrc = provenance.ResolveSourceFile($"includedItems.{id}");
                        string zeroConflictMsg = string.Equals(entrySource, inclSrc, StringComparison.Ordinal)
                            ? $"[{BoobsConstants.ModName}] Item '{id}' has itemMultipliers = 0 and also appears in includedItems in {entrySource}; exclusion wins."
                            : $"[{BoobsConstants.ModName}] Item '{id}' has itemMultipliers = 0 ({entrySource}) and also appears in includedItems ({inclSrc}); exclusion wins.";
                        logger?.Warning(zeroConflictMsg);
                    }
                }
                else
                {
                    foldedZeroExcluded.Remove(id);
                    resolvedMultipliers[id] = sanitized;
                }
            }
        }

        if (foldedZeroExcluded.Count > 0)
        {
            excluded.UnionWith(foldedZeroExcluded);
        }

        return (excluded.ToFrozenSet(), included.ToFrozenSet(), resolvedMultipliers.ToFrozenDictionary());
    }

    private static FrozenSet<MongoId> ResolveSpawnpointBlacklist(
        List<string?>? rawBlacklist,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        if (rawBlacklist == null)
        {
            return BoobsConstants.DefaultSpawnpointItemBlacklist;
        }

        return ParseMongoIdList(rawBlacklist, "spawnpointItemBlacklist", provenance, logger).ToFrozenSet();
    }

    private static HashSet<MongoId> ParseMongoIdList(
        List<string?>? rawList,
        string fieldName,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        HashSet<MongoId> result = [];
        if (rawList is not { Count: > 0 })
        {
            return result;
        }

        bool warnedNullOrEmpty = false;
        HashSet<string> warnedMalformed = new(StringComparer.Ordinal);
        HashSet<MongoId> warnedDuplicates = [];

        foreach (string? entry in rawList)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                if (!warnedNullOrEmpty)
                {
                    warnedNullOrEmpty = true;
                    string blankSrc = provenance.ResolveSourceFile($"{fieldName}.");
                    logger?.Warning($"[{BoobsConstants.ModName}] Ignoring null or empty entry in {fieldName} ({blankSrc}).");
                }

                continue;
            }

            string entrySrc = provenance.ResolveSourceFile($"{fieldName}.{entry.Trim()}");

            if (!TryParseMongoId(entry, out MongoId id))
            {
                if (warnedMalformed.Add(entry))
                {
                    logger?.Warning(
                        $"[{BoobsConstants.ModName}] Ignoring malformed MongoId '{entry}' in {fieldName} ({entrySrc}; expected a 24-character hex template ID).");
                }

                continue;
            }

            if (!result.Add(id) && warnedDuplicates.Add(id))
            {
                logger?.Warning($"[{BoobsConstants.ModName}] Duplicate MongoId '{id}' in {fieldName} ({entrySrc}); keeping single entry.");
            }
        }

        return result;
    }

    private static void LogCustomExtensionKeys(
        CustomPresetConfig custom,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        LogUnknownExtensionKeys(custom.ExtensionData, "custom", "'custom' block", provenance, logger);
        LogUnknownExtensionKeys(custom.LevelCurve?.ExtensionData, "custom.levelCurve", "'custom.levelCurve'", provenance, logger);
        if (custom.TierMultipliers != null)
        {
            LogUnknownExtensionKeys(custom.TierMultipliers.ExtensionData, "custom.tierMultipliers", "'custom.tierMultipliers'", provenance, logger);
            LogUnknownExtensionKeys(custom.TierMultipliers.Default?.ExtensionData, "custom.tierMultipliers.default", "'custom.tierMultipliers.default'", provenance, logger);
            LogUnknownExtensionKeys(custom.TierMultipliers.Shell?.ExtensionData, "custom.tierMultipliers.shell", "'custom.tierMultipliers.shell'", provenance, logger);
            LogUnknownExtensionKeys(custom.TierMultipliers.LooseItem?.ExtensionData, "custom.tierMultipliers.looseItem", "'custom.tierMultipliers.looseItem'", provenance, logger);
        }
    }

    private static void LogCustomSection3Overrides(
        BoobsConfig raw,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        if (logger == null || raw.Custom == null)
        {
            return;
        }

        List<string> baseOverrides = new(2);
        List<string> userOverrides = new(2);
        if (raw.EnableLevelScaling.HasValue
            && raw.Custom.EnableLevelScaling.HasValue
            && raw.EnableLevelScaling.Value != raw.Custom.EnableLevelScaling.Value)
        {
            if (provenance.IsFromOverlay("enableLevelScaling"))
            {
                userOverrides.Add("enableLevelScaling");
            }
            else
            {
                baseOverrides.Add("enableLevelScaling");
            }
        }

        if (raw.IncludeLooseAmmoSpawnpoints.HasValue
            && raw.Custom.IncludeLooseAmmoSpawnpoints.HasValue
            && raw.IncludeLooseAmmoSpawnpoints.Value != raw.Custom.IncludeLooseAmmoSpawnpoints.Value)
        {
            if (provenance.IsFromOverlay("includeLooseAmmoSpawnpoints"))
            {
                userOverrides.Add("includeLooseAmmoSpawnpoints");
            }
            else
            {
                baseOverrides.Add("includeLooseAmmoSpawnpoints");
            }
        }

        if (baseOverrides.Count > 0)
        {
            logger.Warning(
                $"[{BoobsConstants.ModName}] Preset is 'Custom', but top-level Section 3 setting(s) [{string.Join(", ", baseOverrides)}] in {BaseConfigFileName} are non-null and override matching 'custom.*' values. Set them to null in Section 3 to use your 'custom' block values.");
        }

        if (userOverrides.Count > 0)
        {
            logger.Warning(
                $"[{BoobsConstants.ModName}] Preset is 'Custom', but top-level setting(s) [{string.Join(", ", userOverrides)}] in {UserConfigFileName} are non-null and override matching 'custom.*' values. Set them to null or remove them from {UserConfigFileName} to use your 'custom' block values.");
        }
    }

    private static void LogUnknownExtensionKeys(
        Dictionary<string, JsonElement>? extensionData,
        string scopeKey,
        string? scopeSuffix,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        if (extensionData is not { Count: > 0 } || logger == null)
        {
            return;
        }

        ImmutableArray<string> validScopeKeys = GetValidKeysForScope(scopeKey);
        List<string> baseKeys = [];
        List<string> overlayKeys = [];

        foreach (string key in extensionData.Keys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            string? suggestion = SuggestClosestKey(key, validScopeKeys);
            string formatted = suggestion != null
                ? $"{key} (did you mean '{suggestion}'?)"
                : key;

            if (provenance.IsScopeKeyFromOverlay(scopeKey, key))
            {
                overlayKeys.Add(formatted);
            }
            else
            {
                baseKeys.Add(formatted);
            }
        }

        if (baseKeys.Count > 0)
        {
            string baseScopeLabel = scopeSuffix == null
                ? $"root {BaseConfigFileName}"
                : $"{BaseConfigFileName} {scopeSuffix}";
            logger.Warning(
                $"[{BoobsConstants.ModName}] Unrecognized setting(s) in {baseScopeLabel}: [{string.Join(", ", baseKeys)}]. Check spelling against schemas/config.schema.json.");
        }

        if (overlayKeys.Count > 0)
        {
            string overlayScopeLabel = scopeSuffix == null
                ? $"root {UserConfigFileName}"
                : $"{UserConfigFileName} {scopeSuffix}";
            logger.Warning(
                $"[{BoobsConstants.ModName}] Unrecognized setting(s) in {overlayScopeLabel}: [{string.Join(", ", overlayKeys)}]. Check spelling against schemas/config.user.schema.json.");
        }
    }

    private static double SanitizeNonNegative(
        double value,
        double fallback,
        string fieldName,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        string sourceFile = provenance.ResolveSourceFile(fieldName);
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            double resolved = Math.Max(0.0, fallback);
            logger?.Warning(
                $"[{BoobsConstants.ModName}] Invalid non-finite value for '{fieldName}' in {sourceFile}; using {FormatConfigNumber(resolved)}.");
            return resolved;
        }

        if (value < 0.0)
        {
            logger?.Warning(
                $"[{BoobsConstants.ModName}] '{fieldName}' ({FormatConfigNumber(value)}) in {sourceFile} is negative and was clamped to 0.0.");
            return 0.0;
        }

        return value;
    }

    private static double SanitizeRange(
        double value,
        double fallback,
        double min,
        double max,
        string fieldName,
        string sourceLookupPath,
        ConfigOverlayProvenance provenance,
        ISptLogger<ConfigProvider>? logger)
    {
        string sourceFile = provenance.ResolveSourceFile(sourceLookupPath);
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            double resolved = Math.Clamp(fallback, min, max);
            logger?.Warning(
                $"[{BoobsConstants.ModName}] Invalid non-finite value for '{fieldName}' in {sourceFile}; using {FormatConfigNumber(resolved)}.");
            return resolved;
        }

        if (value < min || value > max)
        {
            double clamped = Math.Clamp(value, min, max);
            logger?.Warning(
                $"[{BoobsConstants.ModName}] '{fieldName}' ({FormatConfigNumber(value)}) in {sourceFile} is outside [{FormatConfigNumber(min)}..{FormatConfigNumber(max)}] and was clamped to {FormatConfigNumber(clamped)}.");
            return clamped;
        }

        return value;
    }

    private static string FormatConfigNumber(double value) =>
        value.ToString("0.0###", CultureInfo.InvariantCulture);

    private static readonly string[] ValidPresetNames = Enum.GetNames<PresetName>();

    internal static string? SuggestClosestKey(string? rawInput, IEnumerable<string> candidates)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return null;
        }

        string trimmed = rawInput.Trim();
        string normInput = NormalizeIdentifier(trimmed);
        if (normInput.Length == 0)
        {
            return null;
        }

        string lowerInput = trimmed.ToLowerInvariant();
        string? bestMatch = null;
        int bestDistance = int.MaxValue;

        foreach (string candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            string normCandidate = NormalizeIdentifier(candidate);
            if (string.Equals(normInput, normCandidate, StringComparison.Ordinal))
            {
                return candidate;
            }

            string lowerCandidate = candidate.Trim().ToLowerInvariant();
            int minLen = Math.Min(lowerInput.Length, lowerCandidate.Length);
            if (minLen < 2)
            {
                continue;
            }

            int maxLen = Math.Max(lowerInput.Length, lowerCandidate.Length);
            int maxAllowed = maxLen switch
            {
                <= 3 => 1,
                <= 6 => 2,
                <= 12 => 3,
                _ => Math.Min(4, maxLen / 4)
            };

            if (Math.Abs(lowerInput.Length - lowerCandidate.Length) > maxAllowed)
            {
                continue;
            }

            int dist = ComputeDamerauLevenshtein(lowerInput, lowerCandidate);
            if (dist <= maxAllowed && dist < bestDistance)
            {
                bestDistance = dist;
                bestMatch = candidate;
            }
        }

        return bestMatch;
    }

    private static string NormalizeIdentifier(string value)
    {
        StringBuilder sb = new(value.Length);
        foreach (char ch in value)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        return sb.ToString();
    }

    private static int ComputeDamerauLevenshtein(string a, string b)
    {
        int n = a.Length;
        int m = b.Length;
        int[,] dp = new int[n + 1, m + 1];

        for (int i = 0; i <= n; i++)
        {
            dp[i, 0] = i;
        }

        for (int j = 0; j <= m; j++)
        {
            dp[0, j] = j;
        }

        for (int i = 1; i <= n; i++)
        {
            for (int j = 1; j <= m; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                int best = Math.Min(
                    Math.Min(dp[i - 1, j] + 1, dp[i, j - 1] + 1),
                    dp[i - 1, j - 1] + cost);

                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                {
                    best = Math.Min(best, dp[i - 2, j - 2] + 1);
                }

                dp[i, j] = best;
            }
        }

        return dp[n, m];
    }
}
