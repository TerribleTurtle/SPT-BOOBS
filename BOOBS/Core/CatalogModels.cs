using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SPTarkov.Common.Models.Logging;
using SPTarkov.Server.Core.Models.Common;

namespace BOOBS.Core;

public enum AmmoCategoryType
{
    Default,
    Shell,
    LooseItem
}

public enum AmmoTier
{
    Crap,
    FleshMedium,
    FleshHigh,
    PenMedium,
    PenHigh,
    PenVeryHigh,
    Util
}

public enum LooseItemCategory
{
    Grenades,
    UGL,
    Flares
}

public enum LooseItemTier
{
    Low,
    Medium,
    High
}

public sealed record BoxTypeDefinition(
    string TypeName,
    string BundlePath,
    int Width,
    int Height);

public sealed record CuratedAmmoBox(
    string Key,
    MongoId BoxMongoId,
    MongoId BulletId,
    string Caliber,
    string BoxType,
    int BulletCount,
    AmmoTier Tier)
{
    public AmmoCategoryType CategoryType =>
        string.Equals(BoxType, "Shell", StringComparison.OrdinalIgnoreCase)
            ? AmmoCategoryType.Shell
            : AmmoCategoryType.Default;
}

public sealed record CuratedLooseItem(
    string Key,
    MongoId ItemId,
    LooseItemCategory Category,
    LooseItemTier Tier);

public sealed record CuratedCatalog(
    int CatalogVersion,
    FrozenDictionary<string, BoxTypeDefinition> BoxTypes,
    FrozenDictionary<string, string> CaliberAliases,
    ImmutableArray<CuratedAmmoBox> AmmoBoxes,
    ImmutableArray<CuratedLooseItem> LooseItems,
    FrozenDictionary<MongoId, CuratedAmmoBox> AmmoBoxesByBulletId,
    FrozenDictionary<string, CuratedAmmoBox> AmmoBoxesByKey,
    FrozenDictionary<MongoId, CuratedAmmoBox> AmmoBoxesByBoxId,
    FrozenDictionary<MongoId, CuratedLooseItem> LooseItemsByItemId);

// =============================================================================
// JSONC DESERIALIZATION MODELS (catalogVersion: 1)
// =============================================================================

public sealed class AmmoCatalogDto
{
    [JsonPropertyName("$schema")]
    public string? Schema { get; set; }

    [JsonPropertyName("catalogVersion")]
    public int? CatalogVersion { get; set; }

    [JsonPropertyName("boxTypes")]
    public Dictionary<string, BoxTypeInfoDto>? BoxTypes { get; set; }

    [JsonPropertyName("caliberAliases")]
    public Dictionary<string, string>? CaliberAliases { get; set; }

    [JsonPropertyName("ammoBoxes")]
    public List<AmmoBoxEntryDto>? AmmoBoxes { get; set; }

    [JsonPropertyName("looseItems")]
    public List<LooseItemEntryDto>? LooseItems { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class BoxTypeInfoDto
{
    [JsonPropertyName("bundlePath")]
    public string? BundlePath { get; set; }

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class AmmoBoxEntryDto
{
    [JsonPropertyName("key")]
    public string? Key { get; set; }

    [JsonPropertyName("boxMongoId")]
    public string? BoxMongoId { get; set; }

    [JsonPropertyName("bulletId")]
    public string? BulletId { get; set; }

    [JsonPropertyName("caliber")]
    public string? Caliber { get; set; }

    [JsonPropertyName("boxType")]
    public string? BoxType { get; set; }

    [JsonPropertyName("bulletCount")]
    public int BulletCount { get; set; }

    [JsonPropertyName("tier")]
    public string? Tier { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class LooseItemEntryDto
{
    [JsonPropertyName("key")]
    public string? Key { get; set; }

    [JsonPropertyName("itemId")]
    public string? ItemId { get; set; }

    [JsonPropertyName("category")]
    public string? Category { get; set; }

    [JsonPropertyName("tier")]
    public string? Tier { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>
/// Fault-tolerant loader for <c>data/ammo_catalog.jsonc</c> with embedded resource fallback.
/// </summary>
public static class CuratedCatalogLoader
{
    public const string CatalogRelativePath = "data/ammo_catalog.jsonc";

    public static CuratedCatalog Load(string modDirectory, Action<string>? warn = null)
    {
        string catalogPath = Path.Combine(modDirectory, "data", "ammo_catalog.jsonc");
        if (File.Exists(catalogPath))
        {
            try
            {
                string diskText = File.ReadAllText(catalogPath, Encoding.UTF8);
                return ParseAndValidate(diskText, CatalogRelativePath, warn);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                warn?.Invoke(
                    $"[{BoobsConstants.ModName}] Malformed or unsupported '{CatalogRelativePath}' ({ex.Message}); leaving file untouched and using embedded default catalog.");
            }
        }

        return LoadEmbeddedDefault(warn);
    }

    public static CuratedCatalog LoadEmbeddedDefault(Action<string>? warn = null)
    {
        string embeddedText = ConfigLoader.ReadEmbeddedText(BoobsConstants.EmbeddedDefaultCatalogResourceName);
        return ParseAndValidate(embeddedText, BoobsConstants.EmbeddedDefaultCatalogResourceName, warn);
    }

    public static CuratedCatalog ParseAndValidate(
        string jsoncText,
        string sourceLabel,
        Action<string>? warn = null)
    {
        AmmoCatalogDto dto = JsonSerializer.Deserialize<AmmoCatalogDto>(jsoncText, ConfigLoader.JsoncOptions)
                             ?? throw new InvalidDataException($"Catalog '{sourceLabel}' deserialized to null.");

        if (dto.CatalogVersion != BoobsConstants.CurrentCatalogVersion)
        {
            string verDesc = dto.CatalogVersion?.ToString(CultureInfo.InvariantCulture) ?? "missing";
            throw new InvalidDataException(
                $"Unsupported catalogVersion ({verDesc}, expected {BoobsConstants.CurrentCatalogVersion}) in '{sourceLabel}'.");
        }

        LogExtensionKeys(dto.ExtensionData, sourceLabel, warn);

        Dictionary<string, BoxTypeDefinition> boxTypes = BuildBoxTypes(dto.BoxTypes, sourceLabel, warn);
        Dictionary<string, string> caliberAliases = BuildCaliberAliases(dto.CaliberAliases, sourceLabel);
        List<CuratedAmmoBox> ammoBoxes = BuildAmmoBoxes(dto.AmmoBoxes, boxTypes, sourceLabel, warn);
        List<CuratedLooseItem> looseItems = BuildLooseItems(dto.LooseItems, sourceLabel, warn);

        Dictionary<MongoId, CuratedAmmoBox> byBullet = new(ammoBoxes.Count);
        Dictionary<string, CuratedAmmoBox> byKey = new(ammoBoxes.Count, StringComparer.OrdinalIgnoreCase);
        Dictionary<MongoId, CuratedAmmoBox> byBoxId = new(ammoBoxes.Count);
        foreach (CuratedAmmoBox box in ammoBoxes)
        {
            byBullet[box.BulletId] = box;
            byKey[box.Key] = box;
            byBoxId[box.BoxMongoId] = box;
        }

        Dictionary<MongoId, CuratedLooseItem> byLooseId = new(looseItems.Count);
        foreach (CuratedLooseItem item in looseItems)
        {
            byLooseId[item.ItemId] = item;
        }

        return new CuratedCatalog(
            CatalogVersion: BoobsConstants.CurrentCatalogVersion,
            BoxTypes: boxTypes.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            CaliberAliases: caliberAliases.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            AmmoBoxes: [.. ammoBoxes],
            LooseItems: [.. looseItems],
            AmmoBoxesByBulletId: byBullet.ToFrozenDictionary(),
            AmmoBoxesByKey: byKey.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            AmmoBoxesByBoxId: byBoxId.ToFrozenDictionary(),
            LooseItemsByItemId: byLooseId.ToFrozenDictionary());
    }

    private static Dictionary<string, BoxTypeDefinition> BuildBoxTypes(
        Dictionary<string, BoxTypeInfoDto>? raw,
        string sourceLabel,
        Action<string>? warn)
    {
        if (raw is not { Count: > 0 })
        {
            throw new InvalidDataException($"Catalog '{sourceLabel}' is missing 'boxTypes'.");
        }

        Dictionary<string, BoxTypeDefinition> result = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (typeName, info) in raw)
        {
            if (string.IsNullOrWhiteSpace(typeName) || info == null)
            {
                throw new InvalidDataException($"Invalid boxType entry in '{sourceLabel}'.");
            }

            LogExtensionKeys(info.ExtensionData, $"{sourceLabel}:boxTypes.{typeName}", warn);

            if (string.IsNullOrWhiteSpace(info.BundlePath) || info.Width < 1 || info.Height < 1)
            {
                throw new InvalidDataException($"BoxType '{typeName}' in '{sourceLabel}' has invalid bundlePath or grid size.");
            }

            result[typeName.Trim()] = new BoxTypeDefinition(typeName.Trim(), info.BundlePath.Trim(), info.Width, info.Height);
        }

        string[] requiredTypes = ["Default", "Small", "Medium", "Large", "Shell", "Lapua"];
        foreach (string req in requiredTypes)
        {
            if (!result.ContainsKey(req))
            {
                throw new InvalidDataException($"Catalog '{sourceLabel}' is missing required boxType '{req}'.");
            }
        }

        return result;
    }

    private static Dictionary<string, string> BuildCaliberAliases(
        Dictionary<string, string>? raw,
        string sourceLabel)
    {
        if (raw is not { Count: > 0 })
        {
            throw new InvalidDataException($"Catalog '{sourceLabel}' is missing 'caliberAliases'.");
        }

        Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (eftCaliber, canonical) in raw)
        {
            if (string.IsNullOrWhiteSpace(eftCaliber) || string.IsNullOrWhiteSpace(canonical))
            {
                throw new InvalidDataException($"Blank caliberAlias entry in '{sourceLabel}'.");
            }

            result[eftCaliber.Trim()] = canonical.Trim();
        }

        return result;
    }

    private static List<CuratedAmmoBox> BuildAmmoBoxes(
        List<AmmoBoxEntryDto>? raw,
        Dictionary<string, BoxTypeDefinition> boxTypes,
        string sourceLabel,
        Action<string>? warn)
    {
        if (raw is not { Count: > 0 })
        {
            throw new InvalidDataException($"Catalog '{sourceLabel}' has no 'ammoBoxes'.");
        }

        List<CuratedAmmoBox> list = new(raw.Count);
        HashSet<string> seenKeys = new(StringComparer.OrdinalIgnoreCase);
        HashSet<MongoId> seenBoxIds = [];
        HashSet<MongoId> seenBullets = [];

        for (int i = 0; i < raw.Count; i++)
        {
            AmmoBoxEntryDto entry = raw[i]
                ?? throw new InvalidDataException($"Null ammoBox entry at index {i} in '{sourceLabel}'.");

            LogExtensionKeys(entry.ExtensionData, $"{sourceLabel}:ammoBoxes[{i}]", warn);

            if (string.IsNullOrWhiteSpace(entry.Key)
                || string.IsNullOrWhiteSpace(entry.Caliber)
                || string.IsNullOrWhiteSpace(entry.BoxType)
                || string.IsNullOrWhiteSpace(entry.Tier))
            {
                throw new InvalidDataException($"Incomplete ammoBox entry at index {i} in '{sourceLabel}'.");
            }

            string key = entry.Key.Trim();
            string caliber = entry.Caliber.Trim();
            string boxType = entry.BoxType.Trim();

            if (!ConfigLoader.TryParseMongoId(entry.BoxMongoId, out MongoId boxMongoId))
            {
                throw new InvalidDataException($"Invalid boxMongoId '{entry.BoxMongoId}' for box '{key}' in '{sourceLabel}'.");
            }

            if (!ConfigLoader.TryParseMongoId(entry.BulletId, out MongoId bulletId))
            {
                throw new InvalidDataException($"Invalid bulletId '{entry.BulletId}' for box '{key}' in '{sourceLabel}'.");
            }

            if (!boxTypes.ContainsKey(boxType))
            {
                throw new InvalidDataException($"Unknown boxType '{boxType}' for box '{key}' in '{sourceLabel}'.");
            }

            if (entry.BulletCount < 1)
            {
                throw new InvalidDataException($"Invalid bulletCount {entry.BulletCount} for box '{key}' in '{sourceLabel}'.");
            }

            if (!TryParseNamedEnum(entry.Tier, out AmmoTier tier))
            {
                throw new InvalidDataException($"Unknown tier '{entry.Tier}' for box '{key}' in '{sourceLabel}'.");
            }

            bool isShell = string.Equals(boxType, "Shell", StringComparison.OrdinalIgnoreCase);
            if (isShell && tier == AmmoTier.PenVeryHigh)
            {
                throw new InvalidDataException($"Shell box '{key}' cannot use tier 'PenVeryHigh' in '{sourceLabel}'.");
            }

            if (!isShell && tier == AmmoTier.Util)
            {
                throw new InvalidDataException($"Default box '{key}' cannot use Shell-only tier 'Util' in '{sourceLabel}'.");
            }

            if (!seenKeys.Add(key))
            {
                throw new InvalidDataException($"Duplicate ammoBox key '{key}' in '{sourceLabel}'.");
            }

            if (!seenBoxIds.Add(boxMongoId))
            {
                throw new InvalidDataException($"Duplicate boxMongoId '{boxMongoId}' for box '{key}' in '{sourceLabel}'.");
            }

            if (!seenBullets.Add(bulletId))
            {
                throw new InvalidDataException($"Duplicate bulletId '{bulletId}' for box '{key}' in '{sourceLabel}'.");
            }

            list.Add(new CuratedAmmoBox(key, boxMongoId, bulletId, caliber, boxType, entry.BulletCount, tier));
        }

        return list;
    }

    private static List<CuratedLooseItem> BuildLooseItems(
        List<LooseItemEntryDto>? raw,
        string sourceLabel,
        Action<string>? warn)
    {
        if (raw is not { Count: > 0 })
        {
            throw new InvalidDataException($"Catalog '{sourceLabel}' has no 'looseItems'.");
        }

        List<CuratedLooseItem> list = new(raw.Count);
        HashSet<string> seenKeys = new(StringComparer.OrdinalIgnoreCase);
        HashSet<MongoId> seenItemIds = [];

        for (int i = 0; i < raw.Count; i++)
        {
            LooseItemEntryDto entry = raw[i]
                ?? throw new InvalidDataException($"Null looseItem entry at index {i} in '{sourceLabel}'.");

            LogExtensionKeys(entry.ExtensionData, $"{sourceLabel}:looseItems[{i}]", warn);

            if (string.IsNullOrWhiteSpace(entry.Key)
                || string.IsNullOrWhiteSpace(entry.Category)
                || string.IsNullOrWhiteSpace(entry.Tier))
            {
                throw new InvalidDataException($"Incomplete looseItem entry at index {i} in '{sourceLabel}'.");
            }

            string key = entry.Key.Trim();
            if (!ConfigLoader.TryParseMongoId(entry.ItemId, out MongoId itemId))
            {
                throw new InvalidDataException($"Invalid itemId '{entry.ItemId}' for looseItem '{key}' in '{sourceLabel}'.");
            }

            if (!TryParseNamedEnum(entry.Category, out LooseItemCategory category))
            {
                throw new InvalidDataException($"Unknown category '{entry.Category}' for looseItem '{key}' in '{sourceLabel}'.");
            }

            if (!TryParseNamedEnum(entry.Tier, out LooseItemTier tier))
            {
                throw new InvalidDataException($"Unknown tier '{entry.Tier}' for looseItem '{key}' in '{sourceLabel}'.");
            }

            if (!seenKeys.Add(key))
            {
                throw new InvalidDataException($"Duplicate looseItem key '{key}' in '{sourceLabel}'.");
            }

            if (!seenItemIds.Add(itemId))
            {
                throw new InvalidDataException($"Duplicate looseItem itemId '{itemId}' for '{key}' in '{sourceLabel}'.");
            }

            list.Add(new CuratedLooseItem(key, itemId, category, tier));
        }

        return list;
    }

    private static bool TryParseNamedEnum<TEnum>(string? raw, out TEnum value)
        where TEnum : struct, Enum
    {
        value = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        char first = trimmed[0];
        if (char.IsAsciiDigit(first) || first is '+' or '-')
        {
            return false;
        }

        return Enum.TryParse(trimmed, ignoreCase: false, out value) && Enum.IsDefined(value);
    }

    private static void LogExtensionKeys(
        Dictionary<string, JsonElement>? extensionData,
        string scopeLabel,
        Action<string>? warn)
    {
        if (extensionData is not { Count: > 0 } || warn == null)
        {
            return;
        }

        string keysJoined = string.Join(", ", extensionData.Keys.OrderBy(static k => k, StringComparer.Ordinal));
        warn($"[{BoobsConstants.ModName}] Unrecognized catalog field(s) in {scopeLabel}: [{keysJoined}]. Check schemas/ammo_catalog.schema.json.");
    }
}
