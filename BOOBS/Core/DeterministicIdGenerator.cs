using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;

namespace BOOBS.Core;

/// <summary>
/// Preserves all 173 historical <c>mongo_mappings.json</c> IDs plus the 13 hash-minted SPT 5.0 curated
/// entries and computes deterministic 24-hex SHA-256 IDs (<c>com.jehree.boobs:ammobox:v1:&lt;bulletId&gt;</c>)
/// with deterministic <c>:counter</c> collision fallback for auto-discovered rounds.
/// </summary>
public sealed class DeterministicIdGenerator
{
    private readonly Dictionary<MongoId, MongoId> _assignedByBulletId;
    private readonly HashSet<MongoId> _assignedBoxIds;

    public DeterministicIdGenerator(CuratedCatalog curatedCatalog)
    {
        ArgumentNullException.ThrowIfNull(curatedCatalog);

        _assignedByBulletId = new Dictionary<MongoId, MongoId>(curatedCatalog.AmmoBoxes.Length + 32);
        _assignedBoxIds = new HashSet<MongoId>(curatedCatalog.AmmoBoxes.Length + 32);

        foreach (CuratedAmmoBox box in curatedCatalog.AmmoBoxes)
        {
            _assignedByBulletId[box.BulletId] = box.BoxMongoId;
            _assignedBoxIds.Add(box.BoxMongoId);
        }
    }

    public MongoId GetOrAssignBoxId(
        MongoId bulletId,
        IReadOnlyDictionary<MongoId, TemplateItem> existingTemplates)
    {
        ArgumentNullException.ThrowIfNull(existingTemplates);

        if (_assignedByBulletId.TryGetValue(bulletId, out MongoId existing))
        {
            return existing;
        }

        MongoId assigned = FindAvailableBoxId(bulletId, existingTemplates);
        _assignedBoxIds.Add(assigned);
        _assignedByBulletId[bulletId] = assigned;
        return assigned;
    }

    public MongoId PeekBoxId(
        MongoId bulletId,
        IReadOnlyDictionary<MongoId, TemplateItem> existingTemplates)
    {
        ArgumentNullException.ThrowIfNull(existingTemplates);

        return _assignedByBulletId.TryGetValue(bulletId, out MongoId existing)
            ? existing
            : FindAvailableBoxId(bulletId, existingTemplates);
    }

    private MongoId FindAvailableBoxId(
        MongoId bulletId,
        IReadOnlyDictionary<MongoId, TemplateItem> existingTemplates)
    {
        for (int counter = 0; ; counter++)
        {
            MongoId candidate = ComputeHashId(bulletId, counter);
            if (!_assignedBoxIds.Contains(candidate) && !existingTemplates.ContainsKey(candidate))
            {
                return candidate;
            }
        }
    }

    public static MongoId ComputeHashId(MongoId bulletId, int collisionCounter = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(collisionCounter);

        string normalizedBullet = bulletId.ToString().ToLowerInvariant();
        string payload = collisionCounter == 0
            ? string.Concat(BoobsConstants.DeterministicIdNamespace, normalizedBullet)
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{BoobsConstants.DeterministicIdNamespace}{normalizedBullet}:{collisionCounter}");

        return new MongoId(ComputeSha256Hex24(payload));
    }

    internal static string ComputeSha256Hex24(string payload)
    {
        ArgumentNullException.ThrowIfNull(payload);

        byte[] utf8 = Encoding.UTF8.GetBytes(payload);
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(utf8, digest);
        return Convert.ToHexStringLower(digest[..12]);
    }
}
