using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SPTarkov.Common.Models.Logging;
using SPTarkov.Server.Core.Models.Common;

namespace BOOBS.Core;

public static partial class ConfigLoader
{
    internal static void MergeJsonObject(
        JsonObject target,
        JsonObject overlay,
        bool caseInsensitiveKeys = false,
        bool isRoot = true,
        bool canonicalizeMapSlugs = false)
    {
        HashSet<string>? existingKeys = caseInsensitiveKeys
            ? target.Select(static kv => kv.Key).ToHashSet(StringComparer.Ordinal)
            : null;

        foreach (KeyValuePair<string, JsonNode?> kvp in overlay)
        {
            if (isRoot && string.Equals(kvp.Key, "$schema", StringComparison.Ordinal))
            {
                continue;
            }

            if (isRoot && string.Equals(kvp.Key, "spawnpointItemBlacklist", StringComparison.Ordinal))
            {
                if (kvp.Value is null)
                {
                    target[kvp.Key] = new JsonArray();
                    continue;
                }

                if (kvp.Value is JsonArray overlayBlacklist)
                {
                    bool baseOmitted = !target.TryGetPropertyValue(kvp.Key, out JsonNode? baseBlacklistNode);
                    target[kvp.Key] = MergeSpawnpointBlacklistArray(baseBlacklistNode, baseOmitted, overlayBlacklist);
                    continue;
                }
            }

            if (kvp.Value is JsonObject overlayChild)
            {
                bool childCaseInsensitive = IsCaseInsensitiveOverrideMap(kvp.Key);
                bool childCanonicalizeMapSlugs = isRoot && string.Equals(kvp.Key, "mapMultipliers", StringComparison.Ordinal);

                if (target[kvp.Key] is not JsonObject targetChild)
                {
                    if (!target.TryGetPropertyValue(kvp.Key, out JsonNode? existingNode) || existingNode is null)
                    {
                        targetChild = [];
                        target[kvp.Key] = targetChild;
                    }
                    else
                    {
                        target[kvp.Key] = overlayChild.DeepClone();
                        continue;
                    }
                }

                MergeJsonObject(targetChild, overlayChild, childCaseInsensitive, isRoot: false, childCanonicalizeMapSlugs);
                continue;
            }

            if (existingKeys != null)
            {
                string trimmedOverlayKey = kvp.Key.Trim();
                string overlayCanonical = canonicalizeMapSlugs
                    ? MapSlugResolver.CanonicalizeMapSlug(trimmedOverlayKey)
                    : trimmedOverlayKey;

                List<string>? matches = null;
                foreach (string existing in existingKeys)
                {
                    string existingComparable = canonicalizeMapSlugs
                        ? MapSlugResolver.CanonicalizeMapSlug(existing)
                        : existing.Trim();

                    if (string.Equals(existingComparable, overlayCanonical, StringComparison.OrdinalIgnoreCase))
                    {
                        matches ??= [];
                        matches.Add(existing);
                    }
                }

                if (matches != null)
                {
                    foreach (string match in matches)
                    {
                        target.Remove(match);
                        existingKeys.Remove(match);
                    }
                }

                // In case-insensitive override maps, setting a key to null removes the base entry cleanly.
                if (kvp.Value is null)
                {
                    continue;
                }

                target[kvp.Key] = kvp.Value.DeepClone();
                existingKeys.Add(kvp.Key);
            }
            else
            {
                target[kvp.Key] = kvp.Value?.DeepClone();
            }
        }
    }

    private static JsonArray MergeSpawnpointBlacklistArray(
        JsonNode? baseNode,
        bool baseOmitted,
        JsonArray overlayArray)
    {
        JsonArray merged = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        if (baseNode is JsonArray baseArray)
        {
            foreach (JsonNode? entry in baseArray)
            {
                if (entry is JsonValue val
                    && val.GetValueKind() == JsonValueKind.String
                    && val.TryGetValue<string>(out string? str)
                    && !string.IsNullOrWhiteSpace(str))
                {
                    if (seen.Add(str.Trim()))
                    {
                        merged.Add(JsonValue.Create(str));
                    }
                }
                else
                {
                    merged.Add(entry?.DeepClone());
                }
            }
        }
        else if (baseOmitted || baseNode is null)
        {
            foreach (MongoId defaultId in BoobsConstants.DefaultSpawnpointItemBlacklist)
            {
                string idStr = defaultId.ToString();
                if (seen.Add(idStr))
                {
                    merged.Add(JsonValue.Create(idStr));
                }
            }
        }

        foreach (JsonNode? entry in overlayArray)
        {
            if (entry is JsonValue val
                && val.GetValueKind() == JsonValueKind.String
                && val.TryGetValue<string>(out string? str))
            {
                if (string.IsNullOrWhiteSpace(str))
                {
                    merged.Add(JsonValue.Create(str));
                }
                else if (seen.Add(str.Trim()))
                {
                    merged.Add(JsonValue.Create(str));
                }
            }
            else
            {
                merged.Add(entry?.DeepClone());
            }
        }

        return merged;
    }

    private static bool IsCaseInsensitiveOverrideMap(string propertyName) =>
        propertyName is "mapMultipliers" or "caliberMultipliers" or "itemMultipliers" or "caliberWeights";

    private enum OverlayFieldKind
    {
        IgnoredMeta,
        ConfigVersion,
        NonNullBool,
        NullableBool,
        NonNullString,
        NonNullDouble,
        NullableDouble,
        NullableInt32,
        NullableDoubleMap,
        NullableStringList,
        NestedObject
    }

    private readonly record struct OverlayFieldSpec(OverlayFieldKind Kind, string? ChildScope = null);

    private static readonly FrozenDictionary<string, FrozenDictionary<string, OverlayFieldSpec>> ScopeFieldSpecs =
        new Dictionary<string, FrozenDictionary<string, OverlayFieldSpec>>(StringComparer.Ordinal)
        {
            ["root"] = new Dictionary<string, OverlayFieldSpec>(StringComparer.Ordinal)
            {
                ["$schema"] = new(OverlayFieldKind.IgnoredMeta),
                ["configVersion"] = new(OverlayFieldKind.ConfigVersion),
                ["enabled"] = new(OverlayFieldKind.NonNullBool),
                ["preset"] = new(OverlayFieldKind.NonNullString),
                ["spawnChanceMultiplier"] = new(OverlayFieldKind.NonNullDouble),
                ["enableGrenades"] = new(OverlayFieldKind.NonNullBool),
                ["enableUglShells"] = new(OverlayFieldKind.NonNullBool),
                ["enableFlares"] = new(OverlayFieldKind.NonNullBool),
                ["enableAutoDiscovery"] = new(OverlayFieldKind.NonNullBool),
                ["debugLogs"] = new(OverlayFieldKind.NonNullBool),
                ["enableLevelScaling"] = new(OverlayFieldKind.NullableBool),
                ["includeLooseAmmoSpawnpoints"] = new(OverlayFieldKind.NullableBool),
                ["mapMultipliers"] = new(OverlayFieldKind.NullableDoubleMap),
                ["caliberMultipliers"] = new(OverlayFieldKind.NullableDoubleMap),
                ["itemMultipliers"] = new(OverlayFieldKind.NullableDoubleMap),
                ["excludedItems"] = new(OverlayFieldKind.NullableStringList),
                ["includedItems"] = new(OverlayFieldKind.NullableStringList),
                ["spawnpointItemBlacklist"] = new(OverlayFieldKind.NullableStringList),
                ["custom"] = new(OverlayFieldKind.NestedObject, "custom")
            }.ToFrozenDictionary(StringComparer.Ordinal),
            ["custom"] = new Dictionary<string, OverlayFieldSpec>(StringComparer.Ordinal)
            {
                ["baseSpawnChanceMultiplier"] = new(OverlayFieldKind.NullableDouble),
                ["enableLevelScaling"] = new(OverlayFieldKind.NullableBool),
                ["includeLooseAmmoSpawnpoints"] = new(OverlayFieldKind.NullableBool),
                ["levelCurve"] = new(OverlayFieldKind.NestedObject, "custom.levelCurve"),
                ["defaultModdedCaliberWeight"] = new(OverlayFieldKind.NullableDouble),
                ["caliberWeights"] = new(OverlayFieldKind.NullableDoubleMap),
                ["tierMultipliers"] = new(OverlayFieldKind.NestedObject, "custom.tierMultipliers")
            }.ToFrozenDictionary(StringComparer.Ordinal),
            ["custom.levelCurve"] = new Dictionary<string, OverlayFieldSpec>(StringComparer.Ordinal)
            {
                ["minLevel"] = new(OverlayFieldKind.NullableInt32),
                ["fullLevel"] = new(OverlayFieldKind.NullableInt32),
                ["maxLevel"] = new(OverlayFieldKind.NullableInt32),
                ["penMediumAtMin"] = new(OverlayFieldKind.NullableDouble),
                ["penHighAtMin"] = new(OverlayFieldKind.NullableDouble),
                ["penVeryHighAtMin"] = new(OverlayFieldKind.NullableDouble),
                ["highLooseAtMin"] = new(OverlayFieldKind.NullableDouble),
                ["highTierAtMax"] = new(OverlayFieldKind.NullableDouble)
            }.ToFrozenDictionary(StringComparer.Ordinal),
            ["custom.tierMultipliers"] = new Dictionary<string, OverlayFieldSpec>(StringComparer.Ordinal)
            {
                ["default"] = new(OverlayFieldKind.NestedObject, "custom.tierMultipliers.default"),
                ["shell"] = new(OverlayFieldKind.NestedObject, "custom.tierMultipliers.shell"),
                ["looseItem"] = new(OverlayFieldKind.NestedObject, "custom.tierMultipliers.looseItem")
            }.ToFrozenDictionary(StringComparer.Ordinal),
            ["custom.tierMultipliers.default"] = new Dictionary<string, OverlayFieldSpec>(StringComparer.Ordinal)
            {
                ["Crap"] = new(OverlayFieldKind.NullableDouble),
                ["FleshMedium"] = new(OverlayFieldKind.NullableDouble),
                ["FleshHigh"] = new(OverlayFieldKind.NullableDouble),
                ["PenMedium"] = new(OverlayFieldKind.NullableDouble),
                ["PenHigh"] = new(OverlayFieldKind.NullableDouble),
                ["PenVeryHigh"] = new(OverlayFieldKind.NullableDouble)
            }.ToFrozenDictionary(StringComparer.Ordinal),
            ["custom.tierMultipliers.shell"] = new Dictionary<string, OverlayFieldSpec>(StringComparer.Ordinal)
            {
                ["Crap"] = new(OverlayFieldKind.NullableDouble),
                ["PenMedium"] = new(OverlayFieldKind.NullableDouble),
                ["FleshMedium"] = new(OverlayFieldKind.NullableDouble),
                ["FleshHigh"] = new(OverlayFieldKind.NullableDouble),
                ["PenHigh"] = new(OverlayFieldKind.NullableDouble),
                ["Util"] = new(OverlayFieldKind.NullableDouble)
            }.ToFrozenDictionary(StringComparer.Ordinal),
            ["custom.tierMultipliers.looseItem"] = new Dictionary<string, OverlayFieldSpec>(StringComparer.Ordinal)
            {
                ["Low"] = new(OverlayFieldKind.NullableDouble),
                ["Medium"] = new(OverlayFieldKind.NullableDouble),
                ["High"] = new(OverlayFieldKind.NullableDouble)
            }.ToFrozenDictionary(StringComparer.Ordinal)
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static ImmutableArray<string> GetValidKeysForScope(string scopeKey) =>
        ScopeFieldSpecs.TryGetValue(scopeKey, out FrozenDictionary<string, OverlayFieldSpec>? specs)
            ? specs.Keys
            : [];

    private static bool HasAnyEffectiveOverride(JsonObject obj)
    {
        foreach (var (key, _) in obj)
        {
            if (!string.Equals(key, "$schema", StringComparison.Ordinal)
                && !string.Equals(key, "configVersion", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static JsonObject SanitizeConfigObject(
        JsonObject source,
        string scopeKey,
        string fieldPrefix,
        string sourceFileName,
        string fallbackLabel,
        ISptLogger<ConfigProvider>? logger)
    {
        JsonObject sanitized = [];
        ScopeFieldSpecs.TryGetValue(scopeKey, out FrozenDictionary<string, OverlayFieldSpec>? scopeSpecs);

        foreach (var (key, value) in source)
        {
            string fieldPath = string.IsNullOrEmpty(fieldPrefix) ? key : $"{fieldPrefix}.{key}";
            if (scopeSpecs == null || !scopeSpecs.TryGetValue(key, out OverlayFieldSpec spec))
            {
                // Preserve unrecognized keys so [JsonExtensionData] diagnostics can warn with "did you mean" hints.
                sanitized[key] = value?.DeepClone();
                continue;
            }

            switch (spec.Kind)
            {
                case OverlayFieldKind.IgnoredMeta:
                    continue;

                case OverlayFieldKind.ConfigVersion:
                    sanitized[key] = value?.DeepClone();
                    break;

                case OverlayFieldKind.NonNullBool:
                    if (IsJsonBool(value))
                    {
                        sanitized[key] = value!.DeepClone();
                    }
                    else
                    {
                        LogDroppedConfigField(fieldPath, value, "boolean", sourceFileName, fallbackLabel, logger);
                    }
                    break;

                case OverlayFieldKind.NullableBool:
                    if (value is null || IsJsonBool(value))
                    {
                        sanitized[key] = value?.DeepClone();
                    }
                    else
                    {
                        LogDroppedConfigField(fieldPath, value, "boolean or null", sourceFileName, fallbackLabel, logger);
                    }
                    break;

                case OverlayFieldKind.NonNullString:
                    if (IsJsonString(value))
                    {
                        sanitized[key] = value!.DeepClone();
                    }
                    else
                    {
                        LogDroppedConfigField(fieldPath, value, "string", sourceFileName, fallbackLabel, logger);
                    }
                    break;

                case OverlayFieldKind.NonNullDouble:
                    if (IsFiniteJsonDouble(value))
                    {
                        sanitized[key] = value!.DeepClone();
                    }
                    else
                    {
                        LogDroppedConfigField(fieldPath, value, "number", sourceFileName, fallbackLabel, logger);
                    }
                    break;

                case OverlayFieldKind.NullableDouble:
                    if (value is null || IsFiniteJsonDouble(value))
                    {
                        sanitized[key] = value?.DeepClone();
                    }
                    else
                    {
                        LogDroppedConfigField(fieldPath, value, "number or null", sourceFileName, fallbackLabel, logger);
                    }
                    break;

                case OverlayFieldKind.NullableInt32:
                    if (value is null || IsJsonInt32(value, out _))
                    {
                        sanitized[key] = value?.DeepClone();
                    }
                    else
                    {
                        LogDroppedConfigField(fieldPath, value, "integer or null", sourceFileName, fallbackLabel, logger);
                    }
                    break;

                case OverlayFieldKind.NullableDoubleMap:
                    if (value is null)
                    {
                        sanitized[key] = null;
                    }
                    else if (value is JsonObject mapObj)
                    {
                        JsonObject sanitizedMap = [];
                        foreach (var (entryKey, entryVal) in mapObj)
                        {
                            string entryPath = $"{fieldPath}.{entryKey}";
                            if (entryVal is null || IsFiniteJsonDouble(entryVal))
                            {
                                sanitizedMap[entryKey] = entryVal?.DeepClone();
                            }
                            else
                            {
                                LogDroppedConfigField(entryPath, entryVal, "number or null", sourceFileName, fallbackLabel, logger);
                            }
                        }

                        if (mapObj.Count == 0 || sanitizedMap.Count > 0)
                        {
                            sanitized[key] = sanitizedMap;
                        }
                    }
                    else
                    {
                        LogDroppedConfigField(fieldPath, value, "object or null", sourceFileName, fallbackLabel, logger);
                    }
                    break;

                case OverlayFieldKind.NullableStringList:
                    if (value is null)
                    {
                        sanitized[key] = null;
                    }
                    else if (value is JsonArray listArr)
                    {
                        JsonArray sanitizedArr = [];
                        List<(int Index, JsonNode? Item)>? invalidEntries = null;
                        for (int i = 0; i < listArr.Count; i++)
                        {
                            JsonNode? item = listArr[i];
                            if (item is null || IsJsonString(item))
                            {
                                sanitizedArr.Add(item?.DeepClone());
                            }
                            else
                            {
                                invalidEntries ??= [];
                                invalidEntries.Add((i, item));
                            }
                        }

                        bool keptArray = listArr.Count == 0 || sanitizedArr.Count > 0;
                        if (invalidEntries != null)
                        {
                            string actionSuffix = keptArray
                                ? "ignoring invalid entry."
                                : $"ignoring invalid entry and keeping {fallbackLabel}.";
                            foreach (var (index, badItem) in invalidEntries)
                            {
                                logger?.Warning(
                                    $"[{BoobsConstants.ModName}] Invalid value for '{fieldPath}[{index.ToString(CultureInfo.InvariantCulture)}]' ({FormatJsonNodePreview(badItem)}, expected string) in {sourceFileName}; {actionSuffix}");
                            }
                        }

                        if (keptArray)
                        {
                            sanitized[key] = sanitizedArr;
                        }
                    }
                    else
                    {
                        LogDroppedConfigField(fieldPath, value, "array of strings or null", sourceFileName, fallbackLabel, logger);
                    }
                    break;

                case OverlayFieldKind.NestedObject:
                    if (value is null)
                    {
                        sanitized[key] = null;
                    }
                    else if (value is JsonObject childObj)
                    {
                        JsonObject sanitizedChild = SanitizeConfigObject(
                            childObj,
                            scopeKey: spec.ChildScope!,
                            fieldPrefix: fieldPath,
                            sourceFileName: sourceFileName,
                            fallbackLabel: fallbackLabel,
                            logger: logger);
                        if (childObj.Count == 0 || sanitizedChild.Count > 0)
                        {
                            sanitized[key] = sanitizedChild;
                        }
                    }
                    else
                    {
                        LogDroppedConfigField(fieldPath, value, "object or null", sourceFileName, fallbackLabel, logger);
                    }
                    break;
            }
        }

        return sanitized;
    }

    private static void LogDroppedConfigField(
        string fieldPath,
        JsonNode? badValue,
        string expectedType,
        string sourceFileName,
        string fallbackLabel,
        ISptLogger<ConfigProvider>? logger) =>
        logger?.Warning(
            $"[{BoobsConstants.ModName}] Invalid value for '{fieldPath}' ({FormatJsonNodePreview(badValue)}, expected {expectedType}) in {sourceFileName}; keeping {fallbackLabel}.");

    private static string FormatJsonNodePreview(JsonNode? node)
    {
        if (node is null)
        {
            return "null";
        }

        string raw = node.ToJsonString();
        return raw.Length <= 48 ? raw : $"{raw[..45]}...";
    }

    private static bool IsJsonBool(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False;

    private static bool IsJsonString(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String;

    private static bool IsJsonInt32(JsonNode? node, out int result)
    {
        result = 0;
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number)
        {
            return false;
        }

        if (v.TryGetValue<JsonElement>(out JsonElement el))
        {
            return el.TryGetInt32(out result);
        }

        return v.TryGetValue(out result);
    }

    private static bool IsFiniteJsonDouble(JsonNode? node)
    {
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number)
        {
            return false;
        }

        if (v.TryGetValue<JsonElement>(out JsonElement el))
        {
            return el.TryGetDouble(out double d) && double.IsFinite(d);
        }

        if (v.TryGetValue<double>(out double direct))
        {
            return double.IsFinite(direct);
        }

        return v.TryGetValue<int>(out _) || v.TryGetValue<long>(out _);
    }

    private static bool IsMongoIdListField(string propertyName) =>
        propertyName is "excludedItems" or "includedItems" or "spawnpointItemBlacklist";
}
