using System.Collections.Frozen;
using System.Collections.Immutable;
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
    private readonly FrozenSet<MongoId> _concreteItemIds;
    private readonly Lazy<FrozenDictionary<MongoId, ImmutableArray<MongoId>>> _concreteDescendantsByAncestor;

    public TemplateTraversal(IReadOnlyDictionary<MongoId, TemplateItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        Dictionary<MongoId, FrozenSet<MongoId>> map = new(items.Count);
        HashSet<MongoId> concreteItems = new(items.Count);
        HashSet<MongoId> visited = new(BoobsConstants.MaxTemplateParentTraversalDepth + 1);
        List<MongoId> chain = new(BoobsConstants.MaxTemplateParentTraversalDepth);

        foreach (var (itemId, itemTpl) in items)
        {
            if (itemId.IsEmpty)
            {
                continue;
            }

            if (itemTpl != null && string.Equals(itemTpl.Type, "Item", StringComparison.OrdinalIgnoreCase))
            {
                concreteItems.Add(itemId);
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
        _concreteItemIds = concreteItems.ToFrozenSet();
        _concreteDescendantsByAncestor = new Lazy<FrozenDictionary<MongoId, ImmutableArray<MongoId>>>(
            BuildConcreteDescendantsIndex,
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public static bool IsNode(TemplateItem? tpl) =>
        tpl != null && string.Equals(tpl.Type, "Node", StringComparison.OrdinalIgnoreCase);

    public bool IsDescendantOf(MongoId itemId, MongoId ancestorId) =>
        !itemId.IsEmpty
        && !ancestorId.IsEmpty
        && _ancestorsByItem.TryGetValue(itemId, out FrozenSet<MongoId>? ancestors)
        && ancestors.Contains(ancestorId);

    public bool IsConcreteItemDescendantOf(MongoId itemId, TemplateItem? tpl, MongoId ancestorId) =>
        tpl != null
        && string.Equals(tpl.Type, "Item", StringComparison.OrdinalIgnoreCase)
        && IsDescendantOf(itemId, ancestorId);

    public ImmutableArray<MongoId> GetConcreteDescendantsOf(MongoId ancestorId)
    {
        if (ancestorId.IsEmpty)
        {
            return [];
        }

        return _concreteDescendantsByAncestor.Value.TryGetValue(ancestorId, out ImmutableArray<MongoId> descendants)
            ? descendants
            : [];
    }

    private FrozenDictionary<MongoId, ImmutableArray<MongoId>> BuildConcreteDescendantsIndex()
    {
        Dictionary<MongoId, List<MongoId>> byAncestor = [];
        foreach (MongoId itemId in _concreteItemIds)
        {
            if (!_ancestorsByItem.TryGetValue(itemId, out FrozenSet<MongoId>? ancestors))
            {
                continue;
            }

            foreach (MongoId ancestorId in ancestors)
            {
                if (!byAncestor.TryGetValue(ancestorId, out List<MongoId>? list))
                {
                    list = [];
                    byAncestor[ancestorId] = list;
                }

                list.Add(itemId);
            }
        }

        Dictionary<MongoId, ImmutableArray<MongoId>> result = new(byAncestor.Count);
        foreach (var (ancestorId, list) in byAncestor)
        {
            list.Sort();
            result[ancestorId] = [.. list];
        }

        return result.ToFrozenDictionary();
    }
}
