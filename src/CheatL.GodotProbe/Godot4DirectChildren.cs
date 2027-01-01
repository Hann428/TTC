// SPDX-License-Identifier: GPL-3.0-or-later
namespace CheatL.GodotProbe;

public sealed partial class Godot4Session
{
    readonly Godot4DirectChildren directChildren = new();

    static Godot4ParentLayout? GetParentLayout(Godot4Reader reader, BoundedReader budget)
    {
        try { return budget.ReadWithin(64 * 1024, .06, reader.ReadParentLayout); }
        catch (TimeoutException) { return null; }
    }

    sealed record NestedComponent(Godot4Object Parent, Godot4Object Child);

    sealed class Godot4DirectChildren
    {
        const int LinkedCapacity = 128;
        readonly Dictionary<ulong, Godot4Object> linked = [];
        (Godot4Table Table, Godot4Object Actor, ulong SelectedId, int Offset)? binding;
        const int NestedParentCapacity = 48;
        const int NestedCapacity = 64;
        const int SceneCapacity = 12;
        readonly Dictionary<ulong, Godot4Object> sceneChildren = [];
        readonly Dictionary<ulong, NestedComponent> nested = [];
        Godot4Object[] nestedParents = [];
        Dictionary<ulong, Godot4Object> parentAddresses = [];
        Godot4Object? scene;
        uint nestedCursor;
        uint cursor;
        bool completed;
        bool hadUnreadableSlots;

        internal void Clear()
        {
            binding = null;
            cursor = 0;
            completed = false;
            hadUnreadableSlots = false;
            linked.Clear();
            sceneChildren.Clear();
            nested.Clear();
            nestedParents = [];
            parentAddresses.Clear();
            scene = null;
            nestedCursor = 0;
        }

        internal bool CanObserve(Godot4Table table, Godot4ParentLayout layout)
            => completed && binding is { } current && current.Table == table && current.Offset == layout.Offset;

        internal void Observe(Godot4Reader reader, (ulong Id, ulong Object) entry, Func<Godot4Object, bool> couldBeNode)
        {
            if (binding is not { } current) return;
            ulong parent = reader.ReadParentAddress(entry.Object, current.Offset);
            if (parent == current.Actor.Address && !linked.ContainsKey(entry.Id)
                && Resolve(reader, current.Table, entry, current.Actor, current.SelectedId, couldBeNode) is { } component)
                Keep(linked, component, LinkedCapacity);
            else if (scene != null && parent == scene.Address && !sceneChildren.ContainsKey(entry.Id)
                && Resolve(reader, current.Table, entry, scene, current.Actor.Id, couldBeNode, IsSceneManager) is { } manager)
                Keep(sceneChildren, manager, SceneCapacity);
            else if (nestedCursor >= current.Table.Maximum && !nested.ContainsKey(entry.Id)
                && ResolveNested(reader, current.Table, entry, parent, couldBeNode) is { } descendant)
                KeepNested(descendant);
        }

        internal IReadOnlyList<Godot4Object> Find(Godot4Reader reader, Godot4Table table, BoundedReader budget,
            Godot4Object actor, Godot4Object selected, bool activeScene, Godot4ParentLayout layout, Godot4DiscoveryPlan plan,
            Func<Godot4Object, bool> couldBeNode, out string progress,
            out IReadOnlyList<NestedComponent> descendants, out IReadOnlyList<Godot4Object> managers)
        {
            var current = (Table: table, Actor: actor, SelectedId: selected.Id, Offset: layout.Offset);
            Godot4Object? liveScene = activeScene ? selected : null;
            if (binding != current || scene != liveScene)
            {
                Clear();
                binding = current;
                scene = liveScene;
            }

            descendants = [];
            managers = [];
            var verifiedManagers = new Dictionary<ulong, Godot4Object>();
            var verifiedNested = new Dictionary<ulong, NestedComponent>();
            var verified = new Dictionary<ulong, Godot4Object>();
            bool limited = false;
            try
            {
                budget.ReadWithin(512 * 1024, .2, () =>
                {
                    foreach (var child in Ordered(linked.Values))
                    {
                        if (!budget.HasReadBudget()) { limited = true; break; }
                        if (reader.Live(table, child.Id, child.Address)
                            && reader.MatchesParentAddress(child.Address, layout.Offset, actor.Address))
                            verified[child.Id] = child;
                        else
                            linked.Remove(child.Id);
                    }
                    foreach (var manager in Ordered(sceneChildren.Values))
                    {
                        if (!budget.HasReadBudget()) { limited = true; break; }
                        if (scene != null && reader.Live(table, manager.Id, manager.Address)
                            && reader.MatchesParentAddress(manager.Address, layout.Offset, scene.Address))
                            verifiedManagers[manager.Id] = manager;
                        else
                            sceneChildren.Remove(manager.Id);
                    }
                    return true;
                });
            }
            catch (TimeoutException) { limited = true; }

            bool firstLevelAlreadyComplete = completed;
            if (!completed)
            {
                limited |= Scan(reader, table, budget, plan, ref cursor, entry =>
                {
                    ulong parent = reader.ReadParentAddress(entry.Object, layout.Offset);
                    if (parent == actor.Address && !verified.ContainsKey(entry.Id)
                        && Resolve(reader, table, entry, actor, selected.Id, couldBeNode) is { } child)
                    {
                        Keep(linked, child, LinkedCapacity);
                        if (linked.ContainsKey(child.Id)) verified[child.Id] = child;
                    }
                    else if (liveScene != null && parent == liveScene.Address && !verifiedManagers.ContainsKey(entry.Id)
                        && Resolve(reader, table, entry, liveScene, actor.Id, couldBeNode, IsSceneManager) is { } manager)
                    {
                        Keep(sceneChildren, manager, SceneCapacity);
                        if (sceneChildren.ContainsKey(manager.Id)) verifiedManagers[manager.Id] = manager;
                    }
                });
                completed = cursor >= table.Maximum;
            }

            if (completed)
            {
                // A fresh pass handles descendants that occupy earlier table slots than their parents.
                // Newly discovered parents restart this bounded pass without dropping other live links.
                var knownParents = linked.Values.Where(item => IsNativeContainer(item) || !IsBaseNode(item))
                    .OrderBy(item => !IsNativeContainer(item)).ThenBy(Priority).Take(NestedParentCapacity).ToArray();
                if (!knownParents.SequenceEqual(nestedParents))
                {
                    nestedParents = knownParents;
                    parentAddresses = knownParents.GroupBy(item => item.Address).Where(group => group.Count() == 1)
                        .ToDictionary(group => group.Key, group => group.Single());
                    nestedCursor = 0;
                }
                if (nestedParents.Length > 0)
                {
                    try
                    {
                        budget.ReadWithin(512 * 1024, .2, () =>
                        {
                            foreach (var descendant in nested.Values.ToArray())
                            {
                                if (!budget.HasReadBudget()) { limited = true; break; }
                                if (!parentAddresses.TryGetValue(descendant.Parent.Address, out var parent)
                                    || !SameStorageOwner(descendant.Parent, parent))
                                    nested.Remove(descendant.Child.Id);
                                else if (verified.ContainsKey(descendant.Parent.Id))
                                {
                                    if (reader.Live(table, descendant.Child.Id, descendant.Child.Address)
                                        && reader.MatchesParentAddress(descendant.Child.Address, layout.Offset, descendant.Parent.Address))
                                        verifiedNested[descendant.Child.Id] = descendant;
                                    else
                                        nested.Remove(descendant.Child.Id);
                                }
                            }
                            return true;
                        });
                    }
                    catch (TimeoutException) { limited = true; }
                    if (firstLevelAlreadyComplete && nestedCursor < table.Maximum)
                        limited |= Scan(reader, table, budget, plan, ref nestedCursor, entry =>
                        {
                            if (verifiedNested.ContainsKey(entry.Id)) return;
                            ulong parent = reader.ReadParentAddress(entry.Object, layout.Offset);
                            if (ResolveNested(reader, table, entry, parent, couldBeNode) is not { } descendant) return;
                            KeepNested(descendant);
                            if (nested.ContainsKey(entry.Id) && verified.ContainsKey(descendant.Parent.Id))
                                verifiedNested[entry.Id] = descendant;
                        }, secondLevel: true);
                }
            }

            if (!reader.ParentLayoutIsCurrent(layout))
            {
                Clear();
                progress = "玩家组件：父指针元数据已变化，等待重新核对";
                return [];
            }
            string finished = hadUnreadableSlots ? "直接父指针首扫到达表尾，部分槽位暂不可读" : "直接父指针首扫完成";
            progress = completed ? $"玩家组件：{finished} · 已核对 {verified.Count} 个直接子节点"
                : $"玩家组件：直接父指针扫描 {cursor}/{table.Maximum}";
            descendants = verifiedNested.Values.Where(item => nested.ContainsKey(item.Child.Id))
                .OrderBy(item => Priority(item.Child)).ToArray();
            managers = Ordered(verifiedManagers.Values.Where(item => sceneChildren.ContainsKey(item.Id)));
            if (completed && nestedParents.Length > 0)
                progress += $" · 二级组件 {nestedCursor}/{table.Maximum} · 已核对 {descendants.Count} 个";
            if (limited) progress += " · 本轮达到读取上限，后续轮询继续";
            return Ordered(verified.Values.Where(child => linked.ContainsKey(child.Id)));
        }

        bool Scan(Godot4Reader reader, Godot4Table table, BoundedReader budget, Godot4DiscoveryPlan plan,
            ref uint slot, Action<(ulong Id, ulong Object)> examine, bool secondLevel = false)
        {
            var scan = plan.Budget(firstSweep: true);
            uint position = slot;
            uint slotLimit = Math.Max(16384u, scan.Slots);
            uint block = secondLevel ? Math.Min(scan.Block, 256u) : scan.Block;
            uint end = position + Math.Min(slotLimit, table.Maximum - position);
            try
            {
                return !budget.ReadWithin(scan.Bytes, Math.Min(.8, scan.Seconds), () =>
                {
                    while (position < end && budget.HasReadBudget())
                    {
                        uint blockEnd = position + Math.Min(block, end - position);
                        foreach (var entry in reader.Slots(table, position, blockEnd - position, MarkUnreadable))
                        {
                            position = (uint)(entry.Id & 0xffffff);
                            if (!budget.HasReadBudget()) return false;
                            examine(entry);
                            position++;
                        }
                        position = blockEnd;
                    }
                    return position == end;
                });
            }
            catch (TimeoutException) { return true; }
            finally { slot = position; }

            void MarkUnreadable() => hadUnreadableSlots = true;
        }

        static Godot4Object? Resolve(Godot4Reader reader, Godot4Table table,
            (ulong Id, ulong Object) entry, Godot4Object parent, ulong excludedId,
            Func<Godot4Object, bool> couldBeNode, Func<Godot4Object, bool>? include = null)
        {
            if (entry.Id == parent.Id || entry.Id == excludedId
                || reader.Inspect(table, entry.Id, entry.Object) is not { } child
                || !couldBeNode(child) || IsUtilityComponent(child) || include != null && !include(child)
                || !SameStorageOwner(parent, reader.Parent(table, child, out _))) return null;
            return child;
        }

        NestedComponent? ResolveNested(Godot4Reader reader, Godot4Table table,
            (ulong Id, ulong Object) entry, ulong parentAddress, Func<Godot4Object, bool> couldBeNode)
        {
            if (binding is not { } current || entry.Id == current.Actor.Id || entry.Id == current.SelectedId
                || linked.ContainsKey(entry.Id) || !parentAddresses.TryGetValue(parentAddress, out var parent)
                || Resolve(reader, table, entry, parent, current.Actor.Id, couldBeNode,
                    candidate => !IsBaseNode(candidate)) is not { } descendant) return null;
            return new(parent, descendant);
        }

        void KeepNested(NestedComponent descendant)
        {
            if (nested.Count >= NestedCapacity && !nested.ContainsKey(descendant.Child.Id))
            {
                var lowest = nested.Values.MaxBy(item => Priority(item.Child))!;
                if (Priority(descendant.Child).CompareTo(Priority(lowest.Child)) >= 0) return;
                nested.Remove(lowest.Child.Id);
            }
            nested[descendant.Child.Id] = descendant;
        }

        static void Keep(Dictionary<ulong, Godot4Object> records, Godot4Object child, int capacity)
        {
            if (records.Count >= capacity && !records.ContainsKey(child.Id))
            {
                var lowest = records.Values.MaxBy(Priority)!;
                if (Priority(child).CompareTo(Priority(lowest)) >= 0) return;
                records.Remove(lowest.Id);
            }
            records[child.Id] = child;
        }

        static bool IsBaseNode(Godot4Object item) => item.InstanceOffset < 0
            && item.ScriptPath.StartsWith("native://", StringComparison.Ordinal)
            && Godot4LinkedFieldNames.IsEngineBaseClass(item.ScriptPath["native://".Length..]);

        static bool IsNativeContainer(Godot4Object item) => item.InstanceOffset < 0
            && item.ScriptPath is "native://Node" or "native://Node2D" or "native://Node3D";

        static (int Kind, ulong Id) Priority(Godot4Object item) =>
            (IsBaseNode(item) ? 8 : LinkedComponentPriority(item), item.Id);

        static Godot4Object[] Ordered(IEnumerable<Godot4Object> records) => records.OrderBy(Priority).ToArray();
    }
}
