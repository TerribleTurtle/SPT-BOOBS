using System.Collections.Frozen;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;

namespace BOOBS.Core;

/// <summary>
/// Precomputed <c>O(1)</c> dictionary-backed template parent-chain index capped at
/// <see cref="BoobsConstants.MaxTemplateParentTraversalDepth"/> to guard against cyclic modded item graphs.
/// </summary>
public sealed class TemplateTraversal
{
    private readonly FrozenDictionary<MongoId, FrozenSet<MongoId>> _ancestorsByItem;

    public TemplateTraversal(IReadOnlyDictionary<MongoId, TemplateItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        Dictionary<MongoId, FrozenSet<MongoId>> map = new(items.Count);
        HashSet<MongoId> visited = new(BoobsConstants.MaxTemplateParentTraversalDepth + 1);
        List<MongoId> chain = new(BoobsConstants.MaxTemplateParentTraversalDepth);

        foreach (MongoId itemId in items.Keys)
        {
            if (itemId.IsEmpty)
            {
                continue;
            }

            visited.Clear();
            chain.Clear();
            visited.Add(itemId);

            MongoId currentId = itemId;
            for (int depth = 0; depth < BoobsConstants.MaxTemplateParentTraversalDepth; depth++)
            {
                if (!items.TryGetValue(currentId, out TemplateItem? currentTpl) || currentTpl == null)
                {
                    break;
                }

                MongoId parentId = currentTpl.Parent;
                if (parentId.IsEmpty || !visited.Add(parentId))
                {
                    break;
                }

                chain.Add(parentId);
                currentId = parentId;
            }

            if (chain.Count > 0)
            {
                map[itemId] = chain.ToFrozenSet();
            }
        }

        _ancestorsByItem = map.ToFrozenDictionary();
    }

    public bool IsDescendantOf(MongoId itemId, MongoId ancestorId) =>
        !itemId.IsEmpty
        && !ancestorId.IsEmpty
        && _ancestorsByItem.TryGetValue(itemId, out FrozenSet<MongoId>? ancestors)
        && ancestors.Contains(ancestorId);

    public bool IsConcreteItemDescendantOf(MongoId itemId, TemplateItem? tpl, MongoId ancestorId) =>
        tpl != null
        && string.Equals(tpl.Type, "Item", StringComparison.OrdinalIgnoreCase)
        && IsDescendantOf(itemId, ancestorId);
}
