// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using CheatL.Core;
using Microsoft.Diagnostics.Runtime;

namespace CheatL.GodotProbe.DotNet;

internal sealed record DotNetInventoryItemCandidate(
    string LogicalName,
    string DisplayName,
    string SourceDetail,
    string GroupLabel,
    DotNetScalarCandidate QuantityCandidate,
    IReadOnlyList<DotNetScalarCandidate> SyncMirrorCandidates,
    int SlotOrder,
    int EvidenceRank = 10,
    DotNetScalarCandidate? ClearBoolOnPositiveWrite = null,
    bool InitiallyPositive = true);

internal sealed record DotNetWatchedInventoryCounter(
    string Key,
    DotNetScalarCandidate CounterCandidate,
    long ExpectedValue);

internal static partial class DotNetClrRuntimeDiscovery
{
    const int MaxClrInventoryItems = 256;
    const int MaxClrInventoryElementsPerContainer = 256;
    const int MaxClrInventoryDepth = 10;
    const int MaxClrInventoryHops = 16;
    const int ClrInventoryTimeBudgetMs = 450;

    static readonly string[] ClrInventoryTraverseKeywords =
    [
        "game", "world", "player", "hero", "character", "party", "run", "session", "profile", "save",
        "bank", "inventory", "bag", "backpack", "warehouse", "storage", "stash", "vault", "chest", "depot",
        "pouch", "satchel", "cargo", "crate", "locker", "container", "tab", "tabs", "slot", "slots",
        "stack", "stacks", "item", "items", "equip", "gear", "toolbelt", "loot", "hotbar", "toolbar", "belt",
        "components", "component", "entity", "entities"
    ];

    static readonly string[] ClrInventoryCollectionKeywords =
    [
        "inventory", "bank", "bag", "backpack", "warehouse", "storage", "stash", "vault", "chest", "depot",
        "pouch", "satchel", "cargo", "crate", "locker", "container", "itemstack", "itemstacks", "itemslot",
        "itemslots", "items", "slots", "stacks", "equip", "gear", "consumable", "material", "loot",
        "hotbar", "quickslot", "toolbar", "belt", "relic", "potion", "card", "deck"
    ];

    static readonly string[] ClrInventorySkipBranchTokens =
    [
        "eventhandler", "delegate", "weakreference", "registry", "database", "config",
        "sortoption", "sortorder", "customsort", "defaultsort", "statistics", "statistic",
        "eventlog", "serializer", "modifier", "completion", "recipe", "recipes",
        "catalog", "template", "placeholder", "recentlyadded", "selecteditem", "selectedstack",
        "lockeditem", "defaultitemtab", "itemtablookup", "itemfound", "purchaseable",
        "history", "pool", "prefab", "icon", "sprite", "texture", "audio", "sound",
        "render", "shader", "mesh", "camera", "canvas", "tooltip", "modal", "menu",
        "popup", "toast", "widget", "footer", "header", "sidebar", "logger", "tween",
        "offlineprogress", "offlinesnapshot", "bulksaletracker", "costtracker",
        "associatedtag", "requirements", "sellsfor", "droptable", "loottable",
        "droppool", "lootpool", "codex", "encyclopedia", "handbook", "almanac", "gallery",
        "timeandweather", "layout", "quests", "shop", "presence", "notification",
        "wallet", "currency", "currencies", "equipmentgrid", "grid"
    ];

    static readonly string[] ClrInventoryLookupMetaTokens =
    [
        "lookup", "cache", "index", "sort", "order", "default", "tablookup", "found", "history", "count", "stat"
    ];

    static readonly HashSet<string> ClrItemQuantityNames = new(StringComparer.Ordinal)
    {
        "quantity", "count", "amount", "qty", "stack", "stacksize", "stackcount",
        "num", "number", "charges", "uses", "usesleft", "remaining", "durability"
    };

    static readonly string[] ClrItemQuantityExcludedPrefixes =
    [
        "max", "min", "base", "sell", "buy", "cost", "price", "tmp", "temp",
        "selected", "need", "require", "drop", "shop", "show", "upgrade", "last", "prev", "total"
    ];

    static readonly string[] ClrItemRefFieldNames =
    [
        "item", "itemdata", "iteminfo", "itemdef", "basedata", "definition", "data",
        "resource", "template", "so", "config", "entry", "goods", "material", "prop", "card", "relic"
    ];

    static readonly string[] ClrItemDisplayStringFieldNames =
    [
        "displayname", "localizedname", "itemname", "title", "name", "localid", "id", "key", "code", "slug"
    ];

    sealed class ClrInventoryCollector
    {
        public List<DotNetInventoryItemCandidate> Items { get; } = [];
        public List<DotNetWatchedInventoryCounter> WatchedCounters { get; } = [];
        public HashSet<ulong> SeenValueAddresses { get; } = [];
        public HashSet<ulong> SeenContainers { get; } = [];
        public HashSet<string> SeenLogicalNames { get; } = new(StringComparer.Ordinal);
        public HashSet<string> SeenCounterKeys { get; } = new(StringComparer.Ordinal);
        public Stopwatch Watch { get; } = Stopwatch.StartNew();

        public bool IsExhausted =>
            Items.Count >= MaxClrInventoryItems || Watch.ElapsedMilliseconds >= ClrInventoryTimeBudgetMs;

        public void WatchCounter(string key, DotNetScalarCandidate candidate, long expectedValue)
        {
            if (WatchedCounters.Count >= 32 || !SeenCounterKeys.Add(key)) return;
            WatchedCounters.Add(new DotNetWatchedInventoryCounter(key, candidate, expectedValue));
        }

        public string UniqueLogicalName(string desired)
        {
            if (SeenLogicalNames.Add(desired)) return desired;
            for (int n = 2; n < 1024; n++)
            {
                string next = $"{desired}_{n}";
                if (SeenLogicalNames.Add(next)) return next;
            }
            return $"{desired}_{Items.Count}";
        }
    }

    static void CollectClrInventories(
        ClrRuntime runtime,
        IMemorySource liveSource,
        IReadOnlyList<DotNetDiscoveredObject> rankedObjects,
        out IReadOnlyList<DotNetInventoryItemCandidate> items,
        out IReadOnlyList<DotNetWatchedInventoryCounter> watchedCounters)
    {
        var collector = new ClrInventoryCollector();
        var visitedRootAddrs = new HashSet<ulong>();

        // Pass 1: GC-safe rooted gameplay objects (static singletons + verified strong GCHandles).
        int rootedChecked = 0;
        foreach (var obj in rankedObjects)
        {
            if (collector.IsExhausted || rootedChecked >= 8) break;
            if (obj.RootKind != DotNetBindingKind.RootedChain || obj.PrimaryAddress < 0x10000UL) continue;
            if (!TryReadLiveU64(liveSource, obj.PrimaryAddress, out ulong rootAddr) || !IsValidManagedPointer(rootAddr))
                continue;
            if (!visitedRootAddrs.Add(rootAddr)) continue;
            ClrObject rootObj;
            try { rootObj = runtime.Heap.GetObject(rootAddr); }
            catch { continue; }
            if (!rootObj.IsValid || rootObj.IsNull || rootObj.Type == null) continue;
            if (!TryReadLiveU64(liveSource, rootAddr, out ulong liveMt) || liveMt != rootObj.Type.MethodTable) continue;

            rootedChecked++;
            var visited = new HashSet<ulong>();
            WalkObjectForInventory(
                runtime, liveSource, rootObj,
                DotNetBindingKind.RootedChain, obj.PrimaryAddress, [],
                ShortTypeName(rootObj.Type.Name ?? "Root"),
                depth: 0, visited, collector);
        }

        // Pass 2: fallback to DirectHeapObject roots only when rooted traversal found zero items.
        if (collector.Items.Count == 0 && !collector.IsExhausted)
        {
            int directChecked = 0;
            foreach (var obj in rankedObjects)
            {
                if (collector.IsExhausted || directChecked >= 6) break;
                if (obj.RootKind != DotNetBindingKind.DirectHeapObject || !IsValidManagedPointer(obj.PrimaryAddress)) continue;
                if (!visitedRootAddrs.Add(obj.PrimaryAddress)) continue;
                ClrObject rootObj;
                try { rootObj = runtime.Heap.GetObject(obj.PrimaryAddress); }
                catch { continue; }
                if (!rootObj.IsValid || rootObj.IsNull || rootObj.Type == null) continue;
                if (!TryReadLiveU64(liveSource, obj.PrimaryAddress, out ulong liveMt) || liveMt != rootObj.Type.MethodTable) continue;

                directChecked++;
                var visited = new HashSet<ulong>();
                WalkObjectForInventory(
                    runtime, liveSource, rootObj,
                    DotNetBindingKind.DirectHeapObject, 0, [],
                    ShortTypeName(rootObj.Type.Name ?? "Root"),
                    depth: 0, visited, collector);
            }
        }

        // Keep held items (>0) cleanly ahead of named zero-quantity/placeholder slots while preserving slot order in each tier.
        items = collector.Items
            .OrderBy(static i => i.InitiallyPositive ? 0 : 1)
            .ThenBy(static i => i.SlotOrder)
            .ToArray();
        watchedCounters = collector.WatchedCounters.ToArray();
    }

    static void WalkObjectForInventory(
        ClrRuntime runtime,
        IMemorySource liveSource,
        ClrObject obj,
        DotNetBindingKind bindingKind,
        ulong rootSlotAddress,
        IReadOnlyList<DotNetPointerHop> prefixChain,
        string pathHint,
        int depth,
        HashSet<ulong> visited,
        ClrInventoryCollector collector)
    {
        if (collector.IsExhausted || depth > MaxClrInventoryDepth || prefixChain.Count > MaxClrInventoryHops) return;
        if (!obj.IsValid || obj.IsNull || obj.Type == null) return;
        if (obj.Type.IsFree || obj.Type.IsString || obj.Type.IsPrimitive || obj.Type.IsEnum) return;
        if (!visited.Add(obj.Address)) return;

        ulong objMt = obj.Type.MethodTable;
        if (objMt == 0) return;

        string typeName = obj.Type.Name ?? "";
        if (obj.IsArray)
        {
            WalkArrayForInventory(runtime, liveSource, obj, bindingKind, rootSlotAddress, prefixChain, pathHint, depth, visited, collector);
            return;
        }
        if (typeName.StartsWith("System.Collections.", StringComparison.Ordinal))
        {
            WalkCollectionForInventory(runtime, liveSource, obj, bindingKind, rootSlotAddress, prefixChain, pathHint, depth, visited, collector);
            return;
        }
        if (typeName.StartsWith("System.", StringComparison.Ordinal)
            || typeName.StartsWith("Microsoft.", StringComparison.Ordinal)
            || typeName.StartsWith("Godot.", StringComparison.Ordinal))
            return;

        System.Collections.Immutable.ImmutableArray<ClrInstanceField> fields;
        try { fields = obj.Type.Fields; }
        catch { return; }
        if (fields.Length == 0) return;

        string shortOwner = ShortTypeName(typeName);
        var listLikeContainers = new List<(string CleanName, ulong ChildAddr, int Offset, ClrObject ChildObj, IReadOnlyList<DotNetPointerHop> Chain)>();
        var dictContainers = new List<(string CleanName, ulong ChildAddr, int Offset, ClrObject ChildObj, IReadOnlyList<DotNetPointerHop> Chain)>();
        var childBranches = new List<(string CleanName, ulong ChildAddr, int Offset, int Priority, ClrObject ChildObj, IReadOnlyList<DotNetPointerHop> Chain)>();

        int scanned = 0;
        foreach (var field in fields)
        {
            if (++scanned > 256 || collector.IsExhausted) break;
            if (!field.IsObjectReference || field.Name is not { Length: > 0 } rawName) continue;
            string cleanName = CleanFieldName(rawName);
            if (cleanName.Length == 0) continue;

            ulong fieldAddr;
            try { fieldAddr = field.GetAddress(obj.Address, interior: false); }
            catch { continue; }
            if (fieldAddr < obj.Address || fieldAddr - obj.Address > 0x10000UL) continue;
            int offset = (int)(fieldAddr - obj.Address);

            if (!TryReadLiveU64(liveSource, fieldAddr, out ulong childAddr) || !IsValidManagedPointer(childAddr))
                continue;

            ClrObject child;
            try { child = runtime.Heap.GetObject(childAddr); }
            catch { continue; }
            if (!child.IsValid || child.IsNull || child.Type == null) continue;
            if (child.Type.IsFree || child.Type.IsString || child.Type.IsPrimitive || child.Type.IsEnum) continue;

            string childTypeName = child.Type.Name ?? "";
            if (IsDelegateType(child.Type)) continue;

            // Unwrap transparent managed single-reference wrappers (e.g. NetRef<Inventory>, NetRef<NetArray<...>>, NetRoot<T>)
            // while recording the intermediate pointer hop so GC-safe chain tracking stays intact!
            IReadOnlyList<DotNetPointerHop> fieldPrefix = AppendHop(prefixChain, new DotNetPointerHop(objMt, NextFieldOffset: offset));
            ClrObject effectiveChild = child;
            for (int wrapStep = 0; wrapStep < 2 && fieldPrefix.Count < MaxClrInventoryHops; wrapStep++)
            {
                if (!TryReadLiveU64(liveSource, effectiveChild.Address, out ulong wMt) || wMt != effectiveChild.Type!.MethodTable)
                    break;
                if (!TryUnwrapManagedReferenceWrapper(runtime, liveSource, effectiveChild, out ClrObject unwrapped, out int wrapValOff))
                    break;
                fieldPrefix = AppendHop(fieldPrefix, new DotNetPointerHop(wMt, NextFieldOffset: wrapValOff));
                effectiveChild = unwrapped;
            }
            if (!effectiveChild.IsValid || effectiveChild.IsNull || effectiveChild.Type == null) continue;
            if (effectiveChild.Type.IsFree || effectiveChild.Type.IsString || effectiveChild.Type.IsPrimitive || effectiveChild.Type.IsEnum) continue;
            if (IsDelegateType(effectiveChild.Type)) continue;

            string effectiveTypeName = effectiveChild.Type.Name ?? "";
            bool isListOrArray = effectiveChild.IsArray
                || effectiveTypeName.StartsWith("System.Collections.Generic.List<", StringComparison.Ordinal)
                || effectiveTypeName.StartsWith("System.Collections.ObjectModel.ReadOnlyCollection<", StringComparison.Ordinal);
            bool isDict = effectiveTypeName.StartsWith("System.Collections.Generic.Dictionary<", StringComparison.Ordinal)
                || effectiveTypeName.StartsWith("System.Collections.ObjectModel.ReadOnlyDictionary<", StringComparison.Ordinal);

            if (isDict)
            {
                if (TryReadLiveU64(liveSource, effectiveChild.Address, out ulong childMt) && childMt == effectiveChild.Type.MethodTable)
                    dictContainers.Add((cleanName, effectiveChild.Address, offset, effectiveChild, fieldPrefix));
                continue;
            }

            if (ShouldSkipInventoryBranch(cleanName, effectiveTypeName)
                || IsStaticReadOnlyCatalogCollection(cleanName, effectiveTypeName))
                continue;

            if (isListOrArray)
            {
                if (TryReadLiveU64(liveSource, effectiveChild.Address, out ulong childMt) && childMt == effectiveChild.Type.MethodTable)
                    listLikeContainers.Add((cleanName, effectiveChild.Address, offset, effectiveChild, fieldPrefix));
                continue;
            }

            if (!IsCandidateGameType(effectiveChild.Type)) continue;
            if (!TryReadLiveU64(liveSource, effectiveChild.Address, out ulong liveChildMt) || liveChildMt != effectiveChild.Type.MethodTable)
                continue;

            int pri = ScoreInventoryTraversalBranch(cleanName, effectiveTypeName, depth, shortOwner, pathHint);
            if (pri > 0)
                childBranches.Add((cleanName, effectiveChild.Address, offset, pri, effectiveChild, fieldPrefix));
        }

        // Pass A: try extracting item stacks from list/array collections owned directly by `obj`
        // (and pair with any sibling lookup cache dictionary on `obj`!).
        int itemsBeforeLists = collector.Items.Count;
        foreach (var (cleanName, _, offset, childObj, colChain) in listLikeContainers)
        {
            if (collector.IsExhausted) break;
            if (!IsClrInventoryCollectionField(shortOwner, cleanName, childObj.Type?.Name ?? "", pathHint))
            {
                // Still allow descending into tab/component/entity lists (e.g., _inventoryTabs)
                int pri = ScoreInventoryTraversalBranch(cleanName, childObj.Type?.Name ?? "", depth, shortOwner, pathHint);
                if (pri > 0)
                    childBranches.Add((cleanName, childObj.Address, offset, pri + 10, childObj, colChain));
                continue;
            }

            int beforeThis = collector.Items.Count;
            TryExtractListOrArrayInventory(
                runtime, liveSource, obj, objMt, prefixChain, dictContainers,
                childObj, bindingKind, rootSlotAddress, colChain,
                $"{pathHint}.{cleanName}", collector);

            // If this list did not directly hold item stacks (e.g. List<BankTabInventory>), recurse into its elements!
            if (collector.Items.Count == beforeThis)
            {
                int pri = ScoreInventoryTraversalBranch(cleanName, childObj.Type?.Name ?? "", depth, shortOwner, pathHint);
                if (pri > 0)
                    childBranches.Add((cleanName, childObj.Address, offset, pri + 15, childObj, colChain));
            }
        }

        bool ownerYieldedListItems = collector.Items.Count > itemsBeforeLists;

        // Pass B: inspect dictionaries on `obj` (skip lookup/cache dicts when Pass A already extracted the primary stacks).
        foreach (var (cleanName, _, _, childObj, dictChain) in dictContainers)
        {
            if (collector.IsExhausted) break;
            if (ShouldSkipInventoryBranch(cleanName, childObj.Type?.Name ?? "")
                || IsStaticReadOnlyCatalogCollection(cleanName, childObj.Type?.Name ?? ""))
                continue;

            string dictType = childObj.Type?.Name ?? "";

            if (!ownerYieldedListItems
                && IsClrInventoryCollectionField(shortOwner, cleanName, dictType, pathHint)
                && !IsClrInventoryLookupOrMetaDict(cleanName, dictType))
            {
                int beforeDict = collector.Items.Count;
                TryExtractDictionaryInventory(
                    runtime, liveSource, childObj, bindingKind, rootSlotAddress, dictChain,
                    $"{pathHint}.{cleanName}", collector);
                if (collector.Items.Count > beforeDict)
                    continue;
            }

            // Otherwise allow descending through structural component maps (e.g. _components["Inventory"]).
            if (!IsClrInventoryLookupOrMetaDict(cleanName, dictType)
                && ScoreInventoryTraversalBranch(cleanName, dictType, depth, shortOwner, pathHint) > 0)
            {
                WalkCollectionForInventory(
                    runtime, liveSource, childObj, bindingKind, rootSlotAddress, dictChain,
                    $"{pathHint}.{cleanName}", depth + 1, visited, collector);
            }
        }

        // Pass C: descend into prioritized gameplay/container child objects.
        foreach (var (cleanName, _, _, _, childObj, nextChain) in childBranches.OrderByDescending(static b => b.Priority))
        {
            if (collector.IsExhausted) break;
            WalkObjectForInventory(
                runtime, liveSource, childObj, bindingKind, rootSlotAddress, nextChain,
                $"{pathHint}.{cleanName}", depth + 1, visited, collector);
        }
    }

    static void WalkCollectionForInventory(
        ClrRuntime runtime,
        IMemorySource liveSource,
        ClrObject colObj,
        DotNetBindingKind bindingKind,
        ulong rootSlotAddress,
        IReadOnlyList<DotNetPointerHop> prefixChain,
        string pathHint,
        int depth,
        HashSet<ulong> visited,
        ClrInventoryCollector collector)
    {
        if (collector.IsExhausted || depth > MaxClrInventoryDepth || prefixChain.Count > MaxClrInventoryHops) return;
        string tn = colObj.Type?.Name ?? "";

        if (tn.StartsWith("System.Collections.ObjectModel.ReadOnlyCollection<", StringComparison.Ordinal))
        {
            if (TryUnwrapReferenceField(runtime, liveSource, colObj, "list", out ClrObject inner, out int off))
            {
                var nextChain = AppendHop(prefixChain, new DotNetPointerHop(colObj.Type!.MethodTable, NextFieldOffset: off));
                WalkCollectionForInventory(runtime, liveSource, inner, bindingKind, rootSlotAddress, nextChain, pathHint, depth, visited, collector);
            }
            return;
        }

        if (tn.StartsWith("System.Collections.ObjectModel.ReadOnlyDictionary<", StringComparison.Ordinal))
        {
            if (TryUnwrapReferenceField(runtime, liveSource, colObj, "m_dictionary", out ClrObject inner, out int off)
                || TryUnwrapReferenceField(runtime, liveSource, colObj, "_dictionary", out inner, out off))
            {
                var nextChain = AppendHop(prefixChain, new DotNetPointerHop(colObj.Type!.MethodTable, NextFieldOffset: off));
                WalkCollectionForInventory(runtime, liveSource, inner, bindingKind, rootSlotAddress, nextChain, pathHint, depth, visited, collector);
            }
            return;
        }

        if (tn.StartsWith("System.Collections.Generic.List<", StringComparison.Ordinal))
        {
            if (!TryReadListBacking(runtime, liveSource, colObj, out ClrObject arrObj, out int itemsOff, out int sizeOff, out int liveSize))
                return;
            int take = Math.Min(liveSize, 32);
            var listChain = AppendHop(prefixChain, new DotNetPointerHop(
                colObj.Type!.MethodTable, NextFieldOffset: itemsOff, ListSizeFieldOffset: sizeOff, MinListSize: 1));
            WalkArrayForInventory(runtime, liveSource, arrObj, bindingKind, rootSlotAddress, listChain,
                pathHint, depth, visited, collector, maxItems: take, listHopIndex: listChain.Count - 1);
            return;
        }

        if (tn.StartsWith("System.Collections.Generic.Dictionary<", StringComparison.Ordinal))
        {
            if (!TryReadDictionaryBacking(runtime, liveSource, colObj,
                    out ClrObject arrObj, out int entriesOff, out int countOff, out int liveCount,
                    out var nextF, out var keyF, out var valF))
                return;
            if (!valF.IsObjectReference) return;

            var dictHop = new DotNetPointerHop(colObj.Type!.MethodTable, NextFieldOffset: entriesOff,
                ListSizeFieldOffset: countOff, MinListSize: 1);
            var entriesPrefix = AppendHop(prefixChain, dictHop);
            int scanLimit = Math.Min(arrObj.AsArray().Length, liveCount);

            var candidates = new List<(int Index, int Priority, string KeyLabel, int NextOff, int KeyOff, ulong KeyBits, int KeySize, int ValOff, ClrObject ValObj)>();
            for (int i = 0; i < scanLimit && candidates.Count < 48; i++)
            {
                if (!TryReadDictionaryEntry(runtime, liveSource, arrObj, i, nextF, keyF, valF,
                        out int nextOff, out int keyOff, out ulong keyBits, out int keySize, out string keyLabel,
                        out int valOff, out ClrObject valObj, out _, out _))
                    continue;
                if (!valObj.IsValid || valObj.IsNull || valObj.Type == null) continue;
                if (ShouldSkipInventoryBranch(keyLabel, valObj.Type.Name ?? "")) continue;
                int pri = ScoreInventoryTraversalBranch(keyLabel, valObj.Type.Name ?? "", depth);
                if (pri <= 0) continue;
                candidates.Add((i, pri, keyLabel, nextOff, keyOff, keyBits, keySize, valOff, valObj));
            }

            foreach (var e in candidates.OrderByDescending(static c => c.Priority).Take(12))
            {
                if (collector.IsExhausted) break;
                var arrHop = new DotNetPointerHop(
                    arrObj.Type!.MethodTable, NextFieldOffset: e.ValOff, MinArrayLength: e.Index + 1,
                    EntryNextFieldOffset: e.NextOff, EntryKeyFieldOffset: e.KeyOff,
                    ExpectedEntryKeyU64: e.KeyBits, EntryKeyByteSize: e.KeySize);
                var nextChain = AppendHop(entriesPrefix, arrHop);
                WalkObjectForInventory(runtime, liveSource, e.ValObj, bindingKind, rootSlotAddress, nextChain,
                    $"{pathHint}.{e.KeyLabel}", depth + 1, visited, collector);
            }
        }
    }

    static void WalkArrayForInventory(
        ClrRuntime runtime,
        IMemorySource liveSource,
        ClrObject arrObj,
        DotNetBindingKind bindingKind,
        ulong rootSlotAddress,
        IReadOnlyList<DotNetPointerHop> prefixChain,
        string pathHint,
        int depth,
        HashSet<ulong> visited,
        ClrInventoryCollector collector,
        int maxItems = 24,
        int listHopIndex = -1)
    {
        if (collector.IsExhausted || arrObj.Type?.ComponentType is not { IsObjectReference: true }) return;
        int arrLen;
        try { arrLen = arrObj.AsArray().Length; }
        catch { return; }
        if (arrLen <= 0 || arrLen > 4096) return;
        int take = Math.Min(arrLen, maxItems);

        for (int i = 0; i < take && !collector.IsExhausted; i++)
        {
            ulong elemSlotAddr;
            try { elemSlotAddr = arrObj.Type.GetArrayElementAddress(arrObj.Address, i); }
            catch { break; }
            if (elemSlotAddr < arrObj.Address || elemSlotAddr - arrObj.Address > 0x40000UL) break;
            int elemOff = (int)(elemSlotAddr - arrObj.Address);

            if (!TryReadLiveU64(liveSource, elemSlotAddr, out ulong elemAddr) || !IsValidManagedPointer(elemAddr))
                continue;
            ClrObject elemObj;
            try { elemObj = runtime.Heap.GetObject(elemAddr); }
            catch { continue; }
            if (!elemObj.IsValid || elemObj.IsNull || elemObj.Type == null) continue;
            if (!IsCandidateGameType(elemObj.Type)) continue;
            if (!TryReadLiveU64(liveSource, elemAddr, out ulong elemMt) || elemMt != elemObj.Type.MethodTable) continue;

            IReadOnlyList<DotNetPointerHop> elemPrefix = prefixChain;
            if (listHopIndex >= 0 && listHopIndex < prefixChain.Count)
            {
                var updated = prefixChain.ToArray();
                updated[listHopIndex] = updated[listHopIndex] with { MinListSize = i + 1 };
                elemPrefix = updated;
            }
            var nextChain = AppendHop(elemPrefix, new DotNetPointerHop(
                arrObj.Type.MethodTable, NextFieldOffset: elemOff, MinArrayLength: i + 1));
            WalkObjectForInventory(runtime, liveSource, elemObj, bindingKind, rootSlotAddress, nextChain,
                $"{pathHint}[{i}]", depth + 1, visited, collector);
        }
    }

    static void TryExtractListOrArrayInventory(
        ClrRuntime runtime,
        IMemorySource liveSource,
        ClrObject ownerObj,
        ulong ownerMt,
        IReadOnlyList<DotNetPointerHop> ownerPrefixChain,
        IReadOnlyList<(string CleanName, ulong ChildAddr, int Offset, ClrObject ChildObj, IReadOnlyList<DotNetPointerHop> Chain)> siblingDicts,
        ClrObject colObj,
        DotNetBindingKind bindingKind,
        ulong rootSlotAddress,
        IReadOnlyList<DotNetPointerHop> colPrefixChain,
        string pathHint,
        ClrInventoryCollector collector)
    {
        ClrObject current = colObj;
        IReadOnlyList<DotNetPointerHop> chain = colPrefixChain;

        string tn = current.Type?.Name ?? "";
        if (tn.StartsWith("System.Collections.ObjectModel.ReadOnlyCollection<", StringComparison.Ordinal))
        {
            if (!TryUnwrapReferenceField(runtime, liveSource, current, "list", out ClrObject inner, out int listOff))
                return;
            chain = AppendHop(chain, new DotNetPointerHop(current.Type!.MethodTable, NextFieldOffset: listOff));
            current = inner;
            tn = current.Type?.Name ?? "";
        }

        ClrObject arrObj;
        int liveCount;
        int listHopIndex = -1;
        DotNetScalarCandidate? sizeWatchCandidate = null;
        if (tn.StartsWith("System.Collections.Generic.List<", StringComparison.Ordinal))
        {
            if (!TryReadListBacking(runtime, liveSource, current, out arrObj, out int itemsOff, out int sizeOff, out liveCount))
                return;
            if (bindingKind == DotNetBindingKind.RootedChain)
            {
                var sizeChain = AppendHop(chain, new DotNetPointerHop(current.Type!.MethodTable, NextFieldOffset: -1));
                sizeWatchCandidate = new DotNetScalarCandidate(
                    Name: $"{pathHint}._size", SourceName: "_size", ValueType: "Int32", ByteSize: 4,
                    BindingKind: bindingKind, StaticFieldAddress: 0, RootSlotAddress: rootSlotAddress,
                    Chain: sizeChain, DirectObjectAddress: 0, DirectExpectedMethodTable: 0,
                    LeafFieldOffset: sizeOff, FieldScore: 0, OriginTag: "背包计数");
            }
            chain = AppendHop(chain, new DotNetPointerHop(
                current.Type!.MethodTable, NextFieldOffset: itemsOff, ListSizeFieldOffset: sizeOff, MinListSize: 1));
            listHopIndex = chain.Count - 1;
        }
        else if (current.IsArray)
        {
            arrObj = current;
            try { liveCount = arrObj.AsArray().Length; }
            catch { return; }
            if (liveCount <= 0 || liveCount > 4096) return;
        }
        else
        {
            return;
        }

        if (arrObj.Type?.ComponentType is not { IsObjectReference: true }) return;
        if (!collector.SeenContainers.Add(arrObj.Address)) return;

        int arrLen;
        try { arrLen = arrObj.AsArray().Length; }
        catch { return; }
        int scanCap = Math.Min(Math.Min(arrLen, liveCount), MaxClrInventoryElementsPerContainer);
        if (scanCap <= 0) return;

        string groupLabel = InferClrInventoryGroupLabel(pathHint);
        string pathTag = SanitizeInventoryPathTag(pathHint);
        int startCount = collector.Items.Count;
        int addedFromThis = 0;
        int positiveFromThis = 0;
        int placeholderFromThis = 0;

        for (int i = 0; i < scanCap && !collector.IsExhausted; i++)
        {
            ulong elemSlotAddr;
            try { elemSlotAddr = arrObj.Type.GetArrayElementAddress(arrObj.Address, i); }
            catch { break; }
            if (elemSlotAddr < arrObj.Address || elemSlotAddr - arrObj.Address > 0x40000UL) break;
            int elemOff = (int)(elemSlotAddr - arrObj.Address);

            if (!TryReadLiveU64(liveSource, elemSlotAddr, out ulong elemAddr) || !IsValidManagedPointer(elemAddr))
                continue;
            ClrObject elemObj;
            try { elemObj = runtime.Heap.GetObject(elemAddr); }
            catch { continue; }
            if (!elemObj.IsValid || elemObj.IsNull || elemObj.Type == null || elemObj.Type.IsFree || elemObj.Type.IsString)
                continue;
            if (!TryReadLiveU64(liveSource, elemAddr, out ulong elemMt) || elemMt != elemObj.Type.MethodTable)
                continue;

            // Unwrap transparent managed single-reference wrappers on list/array elements (e.g. List<NetRef<Item>> -> Item).
            List<DotNetPointerHop>? elemWrapHops = null;
            for (int w = 0; w < 2; w++)
            {
                if (!TryUnwrapManagedReferenceWrapper(runtime, liveSource, elemObj, out ClrObject unwrappedElem, out int wrapValOff))
                    break;
                elemWrapHops ??= [];
                elemWrapHops.Add(new DotNetPointerHop(elemMt, NextFieldOffset: wrapValOff));
                elemObj = unwrappedElem;
                elemAddr = elemObj.Address;
                elemMt = elemObj.Type!.MethodTable;
            }
            if (!elemObj.IsValid || elemObj.IsNull || elemObj.Type == null || elemObj.Type.IsFree || elemObj.Type.IsString)
                continue;

            bool isPlaceholder = TryFindPlaceholderFlagOffset(elemObj, out string placeholderFieldName, out int placeholderOffset);

            if (!TryFindItemQuantityField(runtime, elemObj, liveSource,
                    out string qtyFieldName, out int qtyOffset, out ulong qtyLiveAddr,
                    out string qtyType, out int qtySize, out long qtyValue,
                    out int qtyWrapFieldOff, out ulong qtyWrapMt, out ulong qtyLeafOwnerAddr, out var qtySiblingMirrors,
                    allowZero: true))
                continue;

            if (!TryExtractItemIdentity(runtime, elemObj, liveSource,
                    out string itemKey, out string displayName,
                    out int guardFieldOffset, out ulong guardExpectedU64, out int guardByteSize, out ulong itemDefPtr))
                continue;

            if (!collector.SeenValueAddresses.Add(qtyLiveAddr))
                continue;

            IReadOnlyList<DotNetPointerHop> elemPrefix = chain;
            if (listHopIndex >= 0 && listHopIndex < chain.Count)
            {
                var updated = chain.ToArray();
                updated[listHopIndex] = updated[listHopIndex] with { MinListSize = i + 1 };
                elemPrefix = updated;
            }
            var arrHop = new DotNetPointerHop(arrObj.Type.MethodTable, NextFieldOffset: elemOff, MinArrayLength: i + 1);
            var runningChain = AppendHop(elemPrefix, arrHop);
            if (elemWrapHops != null)
            {
                foreach (var wh in elemWrapHops)
                    runningChain = AppendHop(runningChain, wh);
            }

            IReadOnlyList<DotNetPointerHop> elemEntityChain = AppendHop(runningChain, new DotNetPointerHop(
                elemMt,
                NextFieldOffset: -1,
                EntryKeyFieldOffset: guardFieldOffset,
                ExpectedEntryKeyU64: guardExpectedU64,
                EntryKeyByteSize: guardByteSize));

            IReadOnlyList<DotNetPointerHop> fullQtyChain = qtyWrapFieldOff >= 0
                ? AppendHop(
                    AppendHop(runningChain, new DotNetPointerHop(
                        elemMt,
                        NextFieldOffset: qtyWrapFieldOff,
                        EntryKeyFieldOffset: guardFieldOffset,
                        ExpectedEntryKeyU64: guardExpectedU64,
                        EntryKeyByteSize: guardByteSize)),
                    new DotNetPointerHop(qtyWrapMt, NextFieldOffset: -1))
                : elemEntityChain;

            string logicalName = collector.UniqueLogicalName($"clr.inv.{pathTag}.{itemKey}#{i}");
            var qtyCandidate = new DotNetScalarCandidate(
                Name: logicalName,
                SourceName: qtyFieldName,
                ValueType: qtyType,
                ByteSize: qtySize,
                BindingKind: bindingKind,
                StaticFieldAddress: 0,
                RootSlotAddress: bindingKind == DotNetBindingKind.RootedChain ? rootSlotAddress : 0,
                Chain: bindingKind == DotNetBindingKind.RootedChain ? fullQtyChain : [],
                DirectObjectAddress: bindingKind == DotNetBindingKind.DirectHeapObject ? qtyLeafOwnerAddr : 0,
                DirectExpectedMethodTable: bindingKind == DotNetBindingKind.DirectHeapObject ? (qtyWrapFieldOff >= 0 ? qtyWrapMt : elemMt) : 0,
                LeafFieldOffset: qtyOffset,
                FieldScore: qtyValue > 0 ? 80 : 60,
                OriginTag: qtyWrapFieldOff >= 0 ? "托管包装背包链" : "托管背包链",
                LabelPrefix: displayName,
                SiblingMirrorOffsets: qtySiblingMirrors.Count > 0 ? qtySiblingMirrors : null);

            DotNetScalarCandidate? clearFlagCand = isPlaceholder && placeholderOffset >= 0
                ? new DotNetScalarCandidate(
                    Name: $"flag.{logicalName}.{placeholderFieldName}",
                    SourceName: placeholderFieldName,
                    ValueType: "Bool",
                    ByteSize: 1,
                    BindingKind: bindingKind,
                    StaticFieldAddress: 0,
                    RootSlotAddress: bindingKind == DotNetBindingKind.RootedChain ? rootSlotAddress : 0,
                    Chain: bindingKind == DotNetBindingKind.RootedChain ? elemEntityChain : [],
                    DirectObjectAddress: bindingKind == DotNetBindingKind.DirectHeapObject ? elemAddr : 0,
                    DirectExpectedMethodTable: bindingKind == DotNetBindingKind.DirectHeapObject ? elemMt : 0,
                    LeafFieldOffset: placeholderOffset,
                    FieldScore: 0,
                    OriginTag: "占位解除标志",
                    LabelPrefix: displayName)
                : null;

            var mirrors = itemDefPtr != 0 && bindingKind == DotNetBindingKind.RootedChain
                ? FindSiblingCacheMirrors(runtime, liveSource, ownerObj, ownerMt, ownerPrefixChain, siblingDicts,
                    rootSlotAddress, itemDefPtr, qtyValue, qtyLiveAddr)
                : [];

            collector.Items.Add(new DotNetInventoryItemCandidate(
                LogicalName: logicalName,
                DisplayName: displayName,
                SourceDetail: $"{pathHint}[{i}].{qtyFieldName}",
                GroupLabel: groupLabel,
                QuantityCandidate: qtyCandidate,
                SyncMirrorCandidates: mirrors,
                SlotOrder: collector.Items.Count,
                EvidenceRank: mirrors.Count > 0 ? 12 : 10,
                ClearBoolOnPositiveWrite: clearFlagCand,
                InitiallyPositive: qtyValue > 0));
            addedFromThis++;
            if (qtyValue > 0) positiveFromThis++;
            if (isPlaceholder) placeholderFromThis++;
        }

        // Discard unowned static all-zero catalog lists (>=4 items with zero held & zero placeholder slots).
        if (addedFromThis >= 4 && positiveFromThis == 0 && placeholderFromThis == 0)
        {
            collector.Items.RemoveRange(startCount, collector.Items.Count - startCount);
            return;
        }

        if (addedFromThis > 0 && sizeWatchCandidate != null)
            collector.WatchCounter($"list:{arrObj.Address:X}", sizeWatchCandidate, liveCount);
    }

    static void TryExtractDictionaryInventory(
        ClrRuntime runtime,
        IMemorySource liveSource,
        ClrObject dictObj,
        DotNetBindingKind bindingKind,
        ulong rootSlotAddress,
        IReadOnlyList<DotNetPointerHop> dictPrefixChain,
        string pathHint,
        ClrInventoryCollector collector)
    {
        ClrObject current = dictObj;
        IReadOnlyList<DotNetPointerHop> chain = dictPrefixChain;
        string tn = current.Type?.Name ?? "";
        if (tn.StartsWith("System.Collections.ObjectModel.ReadOnlyDictionary<", StringComparison.Ordinal))
        {
            if (!TryUnwrapReferenceField(runtime, liveSource, current, "m_dictionary", out ClrObject inner, out int dOff)
                && !TryUnwrapReferenceField(runtime, liveSource, current, "_dictionary", out inner, out dOff))
                return;
            chain = AppendHop(chain, new DotNetPointerHop(current.Type!.MethodTable, NextFieldOffset: dOff));
            current = inner;
        }

        if (!TryReadDictionaryBacking(runtime, liveSource, current,
                out ClrObject arrObj, out int entriesOff, out int countOff, out int liveCount,
                out var nextF, out var keyF, out var valF))
            return;
        if (!collector.SeenContainers.Add(arrObj.Address)) return;

        int arrLen;
        try { arrLen = arrObj.AsArray().Length; }
        catch { return; }
        int scanCap = Math.Min(Math.Min(arrLen, liveCount), MaxClrInventoryElementsPerContainer);
        if (scanCap <= 0) return;

        var dictHop = new DotNetPointerHop(current.Type!.MethodTable, NextFieldOffset: entriesOff,
            ListSizeFieldOffset: countOff, MinListSize: 1);
        var entriesPrefix = AppendHop(chain, dictHop);
        string groupLabel = InferClrInventoryGroupLabel(pathHint);
        string pathTag = SanitizeInventoryPathTag(pathHint);
        int startCount = collector.Items.Count;
        int added = 0;
        int positiveAdded = 0;
        int placeholderAdded = 0;

        for (int i = 0; i < scanCap && !collector.IsExhausted; i++)
        {
            if (!TryReadDictionaryEntry(runtime, liveSource, arrObj, i, nextF, keyF, valF,
                    out int nextOff, out int keyOff, out ulong keyBits, out int keySize, out string keyLabel,
                    out int valOff, out ClrObject valObj, out string valScalarType, out int valScalarSize))
                continue;
            if (string.IsNullOrWhiteSpace(keyLabel) || IsStaticCatalogOrPlumbingBranch(keyLabel, null))
                continue;
            // Numeric-only dictionary keys (e.g. grid index 0/1/2) without an inner item identity are layout counts, not named items.
            bool keyIsNumericOnly = keyLabel.All(char.IsAsciiDigit);

            if (valObj.IsValid && !valObj.IsNull && valObj.Type != null)
            {
                List<DotNetPointerHop>? valWrapHops = null;
                for (int w = 0; w < 2; w++)
                {
                    if (!TryUnwrapManagedReferenceWrapper(runtime, liveSource, valObj, out ClrObject unwrappedVal, out int wrapValOff))
                        break;
                    valWrapHops ??= [];
                    valWrapHops.Add(new DotNetPointerHop(valObj.Type!.MethodTable, NextFieldOffset: wrapValOff));
                    valObj = unwrappedVal;
                }
                if (!valObj.IsValid || valObj.IsNull || valObj.Type == null) continue;

                bool isPlaceholder = TryFindPlaceholderFlagOffset(valObj, out string placeholderFieldName, out int placeholderOffset);
                if (!TryFindItemQuantityField(runtime, valObj, liveSource,
                        out string qtyFieldName, out int qtyOffset, out ulong qtyLiveAddr,
                        out string qtyType, out int qtySize, out long qtyValue,
                        out int qtyWrapFieldOff, out ulong qtyWrapMt, out ulong qtyLeafOwnerAddr, out var qtySiblingMirrors,
                        allowZero: true))
                    continue;
                string itemDisplay = keyLabel;
                if (keyIsNumericOnly)
                {
                    if (!TryExtractItemIdentity(runtime, valObj, liveSource, out _, out string innerName, out _, out _, out _, out _)
                        || string.IsNullOrWhiteSpace(innerName) || innerName.All(char.IsAsciiDigit))
                        continue;
                    itemDisplay = innerName;
                }
                if (!collector.SeenValueAddresses.Add(qtyLiveAddr)) continue;

                var arrHop = new DotNetPointerHop(arrObj.Type!.MethodTable, NextFieldOffset: valOff, MinArrayLength: i + 1,
                    EntryNextFieldOffset: nextOff, EntryKeyFieldOffset: keyOff,
                    ExpectedEntryKeyU64: keyBits, EntryKeyByteSize: keySize);
                var runningChain = AppendHop(entriesPrefix, arrHop);
                if (valWrapHops != null)
                {
                    foreach (var wh in valWrapHops)
                        runningChain = AppendHop(runningChain, wh);
                }
                var entityChain = AppendHop(runningChain, new DotNetPointerHop(valObj.Type.MethodTable, NextFieldOffset: -1));
                var fullQtyChain = qtyWrapFieldOff >= 0
                    ? AppendHop(
                        AppendHop(runningChain, new DotNetPointerHop(valObj.Type.MethodTable, NextFieldOffset: qtyWrapFieldOff)),
                        new DotNetPointerHop(qtyWrapMt, NextFieldOffset: -1))
                    : entityChain;

                string logicalName = collector.UniqueLogicalName($"clr.inv.{pathTag}.{SanitizeKeySegment(itemDisplay) ?? keyLabel}#{i}");
                var qtyCandidate = new DotNetScalarCandidate(
                    Name: logicalName, SourceName: qtyFieldName, ValueType: qtyType, ByteSize: qtySize,
                    BindingKind: bindingKind, StaticFieldAddress: 0,
                    RootSlotAddress: bindingKind == DotNetBindingKind.RootedChain ? rootSlotAddress : 0,
                    Chain: bindingKind == DotNetBindingKind.RootedChain ? fullQtyChain : [],
                    DirectObjectAddress: bindingKind == DotNetBindingKind.DirectHeapObject ? qtyLeafOwnerAddr : 0,
                    DirectExpectedMethodTable: bindingKind == DotNetBindingKind.DirectHeapObject ? (qtyWrapFieldOff >= 0 ? qtyWrapMt : valObj.Type.MethodTable) : 0,
                    LeafFieldOffset: qtyOffset, FieldScore: qtyValue > 0 ? 80 : 60, OriginTag: "托管字典背包", LabelPrefix: itemDisplay,
                    SiblingMirrorOffsets: qtySiblingMirrors.Count > 0 ? qtySiblingMirrors : null);
                DotNetScalarCandidate? clearFlag = isPlaceholder && placeholderOffset >= 0
                    ? new DotNetScalarCandidate(
                        Name: $"flag.{logicalName}.{placeholderFieldName}", SourceName: placeholderFieldName,
                        ValueType: "Bool", ByteSize: 1, BindingKind: bindingKind, StaticFieldAddress: 0,
                        RootSlotAddress: bindingKind == DotNetBindingKind.RootedChain ? rootSlotAddress : 0,
                        Chain: bindingKind == DotNetBindingKind.RootedChain ? entityChain : [],
                        DirectObjectAddress: bindingKind == DotNetBindingKind.DirectHeapObject ? valObj.Address : 0,
                        DirectExpectedMethodTable: bindingKind == DotNetBindingKind.DirectHeapObject ? valObj.Type.MethodTable : 0,
                        LeafFieldOffset: placeholderOffset, FieldScore: 0, OriginTag: "占位解除标志", LabelPrefix: itemDisplay)
                    : null;
                collector.Items.Add(new DotNetInventoryItemCandidate(
                    logicalName, itemDisplay, $"{pathHint}[{itemDisplay}].{qtyFieldName}", groupLabel,
                    qtyCandidate, [], collector.Items.Count, 10, clearFlag, InitiallyPositive: qtyValue > 0));
                added++;
                if (qtyValue > 0) positiveAdded++;
                if (isPlaceholder) placeholderAdded++;
            }
            else if (!keyIsNumericOnly && valScalarSize > 0 && valScalarType != "Bool")
            {
                ulong valAddr = arrObj.Address + (ulong)valOff;
                if (!TryPeekLiveDouble(liveSource, valAddr, valScalarType, valScalarSize, out double dv)
                    || !double.IsFinite(dv) || dv < 0d || dv > 999_999_999d || Math.Truncate(dv) != dv)
                    continue;
                if (!collector.SeenValueAddresses.Add(valAddr)) continue;

                var leafHop = new DotNetPointerHop(arrObj.Type!.MethodTable, NextFieldOffset: -1, MinArrayLength: i + 1,
                    EntryNextFieldOffset: nextOff, EntryKeyFieldOffset: keyOff,
                    ExpectedEntryKeyU64: keyBits, EntryKeyByteSize: keySize);
                var fullChain = AppendHop(entriesPrefix, leafHop);

                string logicalName = collector.UniqueLogicalName($"clr.inv.{pathTag}.{keyLabel}#{i}");
                var qtyCandidate = new DotNetScalarCandidate(
                    Name: logicalName, SourceName: keyLabel, ValueType: valScalarType, ByteSize: valScalarSize,
                    BindingKind: bindingKind, StaticFieldAddress: 0,
                    RootSlotAddress: bindingKind == DotNetBindingKind.RootedChain ? rootSlotAddress : 0,
                    Chain: bindingKind == DotNetBindingKind.RootedChain ? fullChain : [],
                    DirectObjectAddress: bindingKind == DotNetBindingKind.DirectHeapObject ? arrObj.Address : 0,
                    DirectExpectedMethodTable: bindingKind == DotNetBindingKind.DirectHeapObject ? arrObj.Type.MethodTable : 0,
                    LeafFieldOffset: valOff, FieldScore: dv > 0 ? 80 : 60, OriginTag: "托管字典背包", LabelPrefix: keyLabel);
                collector.Items.Add(new DotNetInventoryItemCandidate(
                    logicalName, keyLabel, $"{pathHint}[{keyLabel}]", groupLabel,
                    qtyCandidate, [], collector.Items.Count, 10, InitiallyPositive: dv > 0));
                added++;
                if (dv > 0) positiveAdded++;
            }
        }

        if (added >= 4 && positiveAdded == 0 && placeholderAdded == 0)
        {
            collector.Items.RemoveRange(startCount, collector.Items.Count - startCount);
            return;
        }

        if (added > 0 && bindingKind == DotNetBindingKind.RootedChain)
        {
            var cntChain = AppendHop(chain, new DotNetPointerHop(current.Type.MethodTable, NextFieldOffset: -1));
            collector.WatchCounter($"dict:{arrObj.Address:X}", new DotNetScalarCandidate(
                Name: $"{pathHint}._count", SourceName: "_count", ValueType: "Int32", ByteSize: 4,
                BindingKind: bindingKind, StaticFieldAddress: 0, RootSlotAddress: rootSlotAddress,
                Chain: cntChain, DirectObjectAddress: 0, DirectExpectedMethodTable: 0,
                LeafFieldOffset: countOff, FieldScore: 0, OriginTag: "背包字典计数"), liveCount);
        }
    }

    static IReadOnlyList<DotNetScalarCandidate> FindSiblingCacheMirrors(
        ClrRuntime runtime,
        IMemorySource liveSource,
        ClrObject ownerObj,
        ulong ownerMt,
        IReadOnlyList<DotNetPointerHop> ownerPrefixChain,
        IReadOnlyList<(string CleanName, ulong ChildAddr, int Offset, ClrObject ChildObj, IReadOnlyList<DotNetPointerHop> Chain)> siblingDicts,
        ulong rootSlotAddress,
        ulong itemDefPtr,
        long stackQuantity,
        ulong primaryQtyAddr)
    {
        if (siblingDicts.Count == 0 || itemDefPtr == 0) return [];
        List<DotNetScalarCandidate>? mirrors = null;

        foreach (var (dictName, _, _, rawDictObj, dictChain) in siblingDicts)
        {
            string dLow = dictName.ToLowerInvariant();
            if (dLow.Contains("sort", StringComparison.Ordinal) || dLow.Contains("order", StringComparison.Ordinal)
                || dLow.Contains("tab", StringComparison.Ordinal) || dLow.Contains("default", StringComparison.Ordinal))
                continue;

            ClrObject dictObj = rawDictObj;
            IReadOnlyList<DotNetPointerHop> chain = dictChain;

            string tn = dictObj.Type?.Name ?? "";
            if (tn.StartsWith("System.Collections.ObjectModel.ReadOnlyDictionary<", StringComparison.Ordinal))
            {
                if (!TryUnwrapReferenceField(runtime, liveSource, dictObj, "m_dictionary", out ClrObject inner, out int innerOff)
                    && !TryUnwrapReferenceField(runtime, liveSource, dictObj, "_dictionary", out inner, out innerOff))
                    continue;
                chain = AppendHop(chain, new DotNetPointerHop(dictObj.Type!.MethodTable, NextFieldOffset: innerOff));
                dictObj = inner;
            }

            if (!TryReadDictionaryBacking(runtime, liveSource, dictObj,
                    out ClrObject arrObj, out int entriesOff, out int countOff, out int liveCount,
                    out var nextF, out var keyF, out var valF))
                continue;
            if (!keyF.IsObjectReference) continue;

            int arrLen;
            try { arrLen = arrObj.AsArray().Length; }
            catch { continue; }
            int scanCap = Math.Min(arrLen, liveCount);

            for (int i = 0; i < scanCap; i++)
            {
                ulong elemAddr;
                try { elemAddr = arrObj.Type!.GetArrayElementAddress(arrObj.Address, i); }
                catch { break; }
                if (elemAddr < arrObj.Address || elemAddr - arrObj.Address > 0x80000UL) break;

                ulong nextAddr, keyAddr, valAddr;
                try
                {
                    nextAddr = nextF.GetAddress(elemAddr, interior: true);
                    keyAddr = keyF.GetAddress(elemAddr, interior: true);
                    valAddr = valF.GetAddress(elemAddr, interior: true);
                }
                catch { continue; }

                byte[] nextBuf = new byte[4];
                if (!liveSource.Read(nextAddr, nextBuf, 4) || BinaryPrimitives.ReadInt32LittleEndian(nextBuf) < -1)
                    continue;
                if (!TryReadLiveU64(liveSource, keyAddr, out ulong kPtr) || kPtr != itemDefPtr)
                    continue;

                int nextOff = (int)(nextAddr - arrObj.Address);
                int keyOff = (int)(keyAddr - arrObj.Address);
                int valOff = (int)(valAddr - arrObj.Address);
                var dictHop = new DotNetPointerHop(dictObj.Type!.MethodTable, NextFieldOffset: entriesOff,
                    ListSizeFieldOffset: countOff, MinListSize: 1);
                var entriesPrefix = AppendHop(chain, dictHop);

                if (valF.IsObjectReference)
                {
                    if (!TryReadLiveU64(liveSource, valAddr, out ulong vPtr) || !IsValidManagedPointer(vPtr)) break;
                    ClrObject vObj;
                    try { vObj = runtime.Heap.GetObject(vPtr); }
                    catch { break; }
                    if (!vObj.IsValid || vObj.IsNull || vObj.Type == null) break;
                    if (!TryReadLiveU64(liveSource, vPtr, out ulong vMt) || vMt != vObj.Type.MethodTable) break;
                    if (!TryFindItemQuantityField(runtime, vObj, liveSource,
                            out string mField, out int mOff, out ulong mAddr,
                            out string mType, out int mSize, out long mQty,
                            out int mWrapOff, out ulong mWrapMt, out _, out var mSiblingMirrors, allowZero: true))
                        break;
                    if (mAddr == primaryQtyAddr || mQty < stackQuantity) break;

                    var arrHop = new DotNetPointerHop(arrObj.Type.MethodTable, NextFieldOffset: valOff, MinArrayLength: i + 1,
                        EntryNextFieldOffset: nextOff, EntryKeyFieldOffset: keyOff,
                        ExpectedEntryKeyU64: itemDefPtr, EntryKeyByteSize: 8);
                    IReadOnlyList<DotNetPointerHop> mirrorChain = mWrapOff >= 0
                        ? AppendHop(AppendHop(AppendHop(entriesPrefix, arrHop), new DotNetPointerHop(vMt, NextFieldOffset: mWrapOff)),
                            new DotNetPointerHop(mWrapMt, NextFieldOffset: -1))
                        : AppendHop(AppendHop(entriesPrefix, arrHop), new DotNetPointerHop(vMt, NextFieldOffset: -1));
                    mirrors ??= [];
                    mirrors.Add(new DotNetScalarCandidate(
                        Name: $"mirror.{dictName}.{mField}", SourceName: mField, ValueType: mType, ByteSize: mSize,
                        BindingKind: DotNetBindingKind.RootedChain, StaticFieldAddress: 0, RootSlotAddress: rootSlotAddress,
                        Chain: mirrorChain,
                        DirectObjectAddress: 0, DirectExpectedMethodTable: 0, LeafFieldOffset: mOff,
                        FieldScore: 0, OriginTag: "背包缓存同步",
                        SiblingMirrorOffsets: mSiblingMirrors.Count > 0 ? mSiblingMirrors : null));
                }
                else if (TryMapScalarType(valF.ElementType, out string mType, out int mSize)
                    && mType is "Int32" or "Int64" or "UInt32" or "UInt64")
                {
                    if (valAddr == primaryQtyAddr) break;
                    if (!TryPeekLiveDouble(liveSource, valAddr, mType, mSize, out double mdv)
                        || !double.IsFinite(mdv) || mdv < stackQuantity)
                        break;
                    var leafHop = new DotNetPointerHop(arrObj.Type.MethodTable, NextFieldOffset: -1, MinArrayLength: i + 1,
                        EntryNextFieldOffset: nextOff, EntryKeyFieldOffset: keyOff,
                        ExpectedEntryKeyU64: itemDefPtr, EntryKeyByteSize: 8);
                    mirrors ??= [];
                    mirrors.Add(new DotNetScalarCandidate(
                        Name: $"mirror.{dictName}", SourceName: dictName, ValueType: mType, ByteSize: mSize,
                        BindingKind: DotNetBindingKind.RootedChain, StaticFieldAddress: 0, RootSlotAddress: rootSlotAddress,
                        Chain: AppendHop(entriesPrefix, leafHop),
                        DirectObjectAddress: 0, DirectExpectedMethodTable: 0, LeafFieldOffset: valOff,
                        FieldScore: 0, OriginTag: "背包缓存同步"));
                }
                break;
            }
        }
        return mirrors ?? [];
    }

    static bool TryFindItemQuantityField(
        ClrRuntime runtime,
        ClrObject obj,
        IMemorySource liveSource,
        out string fieldName,
        out int fieldOffset,
        out ulong liveAddr,
        out string valueType,
        out int byteSize,
        out long liveQuantity,
        out int wrapperFieldOffset,
        out ulong wrapperMethodTable,
        out ulong leafOwnerAddress,
        out IReadOnlyList<int> siblingMirrorOffsets,
        bool allowZero = false)
    {
        fieldName = "";
        fieldOffset = -1;
        liveAddr = 0;
        valueType = "";
        byteSize = 0;
        liveQuantity = 0;
        wrapperFieldOffset = -1;
        wrapperMethodTable = 0;
        leafOwnerAddress = obj.Address;
        siblingMirrorOffsets = [];

        if (obj.Type == null) return false;
        int bestRank = int.MinValue;
        double minAllowed = allowZero ? 0d : 1d;

        foreach (var f in obj.Type.Fields)
        {
            if (f.Name is not { Length: > 0 } rawName) continue;
            string clean = CleanFieldName(rawName);
            string unwrappedClean = UnwrapWrapperMemberName(clean);
            string low = unwrappedClean.ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
            if (!ClrItemQuantityNames.Contains(low)) continue;
            if (ClrItemQuantityExcludedPrefixes.Any(p => low.StartsWith(p, StringComparison.Ordinal))) continue;

            ulong addr;
            try { addr = f.GetAddress(obj.Address, interior: false); }
            catch { continue; }
            if (addr < obj.Address || addr - obj.Address > 0x4000UL) continue;

            int rank = low switch
            {
                "quantity" or "qty" => 100,
                "count" or "amount" => 95,
                "stack" or "stacksize" or "stackcount" => 90,
                _ => 70
            };

            if (TryMapScalarType(f.ElementType, out string st, out int sz) && st != "Bool"
                && st is "Int32" or "Int64" or "UInt32" or "UInt64" or "Int16" or "UInt16")
            {
                if (!TryPeekLiveDouble(liveSource, addr, st, sz, out double dv)
                    || !double.IsFinite(dv) || dv < minAllowed || dv > 999_999_999d || Math.Truncate(dv) != dv)
                    continue;
                if (rank > bestRank)
                {
                    bestRank = rank;
                    fieldName = clean;
                    fieldOffset = (int)(addr - obj.Address);
                    liveAddr = addr;
                    valueType = st;
                    byteSize = sz;
                    liveQuantity = (long)dv;
                    wrapperFieldOffset = -1;
                    wrapperMethodTable = 0;
                    leafOwnerAddress = obj.Address;
                    siblingMirrorOffsets = [];
                }
            }
            else if (f.IsObjectReference)
            {
                if (!TryReadLiveU64(liveSource, addr, out ulong wrapAddr) || !IsValidManagedPointer(wrapAddr))
                    continue;
                ClrObject wrapObj;
                try { wrapObj = runtime.Heap.GetObject(wrapAddr); }
                catch { continue; }
                if (!wrapObj.IsValid || wrapObj.IsNull || wrapObj.Type == null) continue;
                if (!TryReadLiveU64(liveSource, wrapAddr, out ulong wrapMt) || wrapMt != wrapObj.Type.MethodTable)
                    continue;
                if (!TryInspectManagedScalarWrapper(wrapObj, liveSource,
                    out string wst, out int wsz, out int wValOff, out ulong wValAddr, out var wMirrors))
                    continue;
                if (wst is not ("Int32" or "Int64" or "UInt32" or "UInt64" or "Int16" or "UInt16"))
                    continue;
                if (!TryPeekLiveDouble(liveSource, wValAddr, wst, wsz, out double dv)
                    || !double.IsFinite(dv) || dv < minAllowed || dv > 999_999_999d || Math.Truncate(dv) != dv)
                    continue;
                if (rank > bestRank)
                {
                    bestRank = rank;
                    fieldName = clean;
                    fieldOffset = wValOff;
                    liveAddr = wValAddr;
                    valueType = wst;
                    byteSize = wsz;
                    liveQuantity = (long)dv;
                    wrapperFieldOffset = (int)(addr - obj.Address);
                    wrapperMethodTable = wrapMt;
                    leafOwnerAddress = wrapAddr;
                    siblingMirrorOffsets = wMirrors;
                }
            }
        }
        return bestRank > int.MinValue;
    }

    static bool TryExtractItemIdentity(
        ClrRuntime runtime,
        ClrObject stackObj,
        IMemorySource liveSource,
        out string itemKey,
        out string displayName,
        out int guardFieldOffset,
        out ulong guardExpectedU64,
        out int guardByteSize,
        out ulong itemDefPtr)
    {
        itemKey = "";
        displayName = "";
        guardFieldOffset = -1;
        guardExpectedU64 = 0;
        guardByteSize = 0;
        itemDefPtr = 0;

        if (stackObj.Type == null) return false;

        // 1. Prefer a nested Item / ItemData / Definition reference (strongest identity + 8-byte pointer guard!).
        foreach (var f in stackObj.Type.Fields)
        {
            if (!f.IsObjectReference || f.Name is not { Length: > 0 } rawName) continue;
            string cleanLow = CleanFieldName(rawName).ToLowerInvariant();
            if (!ClrItemRefFieldNames.Contains(cleanLow, StringComparer.Ordinal)) continue;

            ulong fAddr;
            try { fAddr = f.GetAddress(stackObj.Address, interior: false); }
            catch { continue; }
            if (fAddr < stackObj.Address || fAddr - stackObj.Address > 0x4000UL) continue;
            if (!TryReadLiveU64(liveSource, fAddr, out ulong refPtr) || !IsValidManagedPointer(refPtr)) continue;

            ClrObject refObj;
            try { refObj = stackObj.Type.Heap.GetObject(refPtr); }
            catch { continue; }
            if (!refObj.IsValid || refObj.IsNull || refObj.Type == null || refObj.Type.IsString) continue;

            string? extracted = ReadBestItemString(runtime, liveSource, refObj, out _, out _);
            if (!string.IsNullOrWhiteSpace(extracted))
            {
                displayName = extracted;
                itemKey = SanitizeKeySegment(extracted) ?? "Item";
                guardFieldOffset = (int)(fAddr - stackObj.Address);
                guardExpectedU64 = refPtr;
                guardByteSize = 8;
                itemDefPtr = refPtr;
                return true;
            }
        }

        // 2. Direct string OR managed string-wrapper display name / ID on the stack object itself.
        string? directName = ReadBestItemString(runtime, liveSource, stackObj, out int stableNameRefOffset, out ulong stableNameRefPtr);
        if (!string.IsNullOrWhiteSpace(directName))
        {
            displayName = directName;
            itemKey = SanitizeKeySegment(directName) ?? "Item";
            // If an integer ItemId sibling exists, bind it as a slot identity guard; otherwise bind the stable name wrapper/ref pointer.
            foreach (var f in stackObj.Type.Fields)
            {
                if (f.Name is not { Length: > 0 } rn) continue;
                string cl = CleanFieldName(rn).ToLowerInvariant();
                if (cl is not ("itemid" or "id" or "typeid" or "cfgid" or "configid" or "defid")) continue;
                if (!TryMapScalarType(f.ElementType, out _, out int sz) || sz is not (4 or 8)) continue;
                ulong idAddr;
                try { idAddr = f.GetAddress(stackObj.Address, interior: false); }
                catch { continue; }
                byte[] ib = new byte[sz];
                if (!liveSource.Read(idAddr, ib, sz)) continue;
                guardFieldOffset = (int)(idAddr - stackObj.Address);
                guardExpectedU64 = sz == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(ib) : BinaryPrimitives.ReadUInt32LittleEndian(ib);
                guardByteSize = sz;
                break;
            }
            if (guardFieldOffset < 0 && stableNameRefOffset >= 0 && IsValidManagedPointer(stableNameRefPtr))
            {
                guardFieldOffset = stableNameRefOffset;
                guardExpectedU64 = stableNameRefPtr;
                guardByteSize = 8;
            }
            return true;
        }

        return false;
    }

    static string? ReadBestItemString(
        ClrRuntime runtime,
        IMemorySource liveSource,
        ClrObject obj,
        out int stableWrapperRefOffset,
        out ulong stableWrapperRefPtr)
    {
        stableWrapperRefOffset = -1;
        stableWrapperRefPtr = 0;
        if (!obj.IsValid || obj.IsNull || obj.Type == null) return null;
        if (obj.Type.IsString) return CleanItemDisplayLabel(obj.AsString(96));

        int bestPri = int.MaxValue;
        string? best = null;
        foreach (var f in obj.Type.Fields)
        {
            if (!f.IsObjectReference || f.Name is not { Length: > 0 } rawName) continue;
            string clean = CleanFieldName(rawName);
            string unwrapped = UnwrapWrapperMemberName(clean);
            string cl = unwrapped.ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
            int pri = Array.IndexOf(ClrItemDisplayStringFieldNames, cl);
            if (pri < 0) continue;

            ulong fAddr;
            try { fAddr = f.GetAddress(obj.Address, interior: false); }
            catch { continue; }
            if (fAddr < obj.Address || fAddr - obj.Address > 0x4000UL) continue;
            if (!TryReadLiveU64(liveSource, fAddr, out ulong refPtr) || !IsValidManagedPointer(refPtr)) continue;

            ClrObject so;
            try { so = runtime.Heap.GetObject(refPtr); }
            catch { continue; }
            if (!so.IsValid || so.IsNull || so.Type == null) continue;

            bool isWrapper = !so.Type.IsString && IsManagedStringWrapper(so);
            if (!TryReadManagedStringOrWrapper(runtime, liveSource, so, out string? rawStr)) continue;
            string? label = CleanItemDisplayLabel(rawStr);
            if (string.IsNullOrWhiteSpace(label)) continue;

            // Record a stable string-wrapper reference (e.g. NetString allocated in item ctor) for slot-swap guarding.
            if (isWrapper && stableWrapperRefOffset < 0)
            {
                stableWrapperRefOffset = (int)(fAddr - obj.Address);
                stableWrapperRefPtr = refPtr;
            }
            if (pri < bestPri)
            {
                bestPri = pri;
                best = label;
            }
        }
        return best;
    }

    static string? CleanItemDisplayLabel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        int colon = s.LastIndexOf(':');
        if (colon >= 0 && colon + 1 < s.Length)
            s = s[(colon + 1)..].Trim();
        if (s.Length is 0 or > 80) return null;
        if (s.Contains('\0') || s.Contains('\r') || s.Contains('\n')) return null;
        return s;
    }

    static bool TryFindPlaceholderFlagOffset(ClrObject obj, out string cleanFieldName, out int offset)
    {
        cleanFieldName = "";
        offset = -1;
        if (obj.Type == null) return false;
        foreach (var f in obj.Type.Fields)
        {
            if (f.ElementType != ClrElementType.Boolean || f.Name is not { Length: > 0 } rn) continue;
            string clean = CleanFieldName(rn);
            string cl = clean.ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
            if (cl is not ("isplaceholder" or "placeholder" or "isempty" or "empty")) continue;
            try
            {
                if (!f.Read<bool>(obj.Address, false)) continue;
                ulong addr = f.GetAddress(obj.Address, interior: false);
                if (addr < obj.Address || addr - obj.Address > 0x4000UL) continue;
                cleanFieldName = clean;
                offset = (int)(addr - obj.Address);
                return true;
            }
            catch { }
        }
        return false;
    }

    static bool TryUnwrapReferenceField(
        ClrRuntime runtime,
        IMemorySource liveSource,
        ClrObject obj,
        string exactFieldName,
        out ClrObject target,
        out int offset)
    {
        target = default;
        offset = -1;
        var f = obj.Type?.Fields.FirstOrDefault(x => x.Name == exactFieldName);
        if (f == null || !f.IsObjectReference) return false;
        ulong fAddr;
        try { fAddr = f.GetAddress(obj.Address, interior: false); }
        catch { return false; }
        if (fAddr < obj.Address || fAddr - obj.Address > 0x10000UL) return false;
        if (!TryReadLiveU64(liveSource, fAddr, out ulong nextAddr) || !IsValidManagedPointer(nextAddr)) return false;
        ClrObject next;
        try { next = runtime.Heap.GetObject(nextAddr); }
        catch { return false; }
        if (!next.IsValid || next.IsNull || next.Type == null) return false;
        if (!TryReadLiveU64(liveSource, nextAddr, out ulong liveMt) || liveMt != next.Type.MethodTable) return false;
        target = next;
        offset = (int)(fAddr - obj.Address);
        return true;
    }

    static bool TryReadListBacking(
        ClrRuntime runtime,
        IMemorySource liveSource,
        ClrObject listObj,
        out ClrObject arrObj,
        out int itemsOffset,
        out int sizeOffset,
        out int liveSize)
    {
        arrObj = default;
        itemsOffset = -1;
        sizeOffset = -1;
        liveSize = 0;
        if (listObj.Type == null) return false;
        var itemsF = listObj.Type.Fields.FirstOrDefault(f => f.Name == "_items");
        var sizeF = listObj.Type.Fields.FirstOrDefault(f => f.Name == "_size");
        if (itemsF == null || sizeF == null) return false;

        ulong itemsAddr, sizeAddr;
        try
        {
            itemsAddr = itemsF.GetAddress(listObj.Address, interior: false);
            sizeAddr = sizeF.GetAddress(listObj.Address, interior: false);
        }
        catch { return false; }
        if (itemsAddr < listObj.Address || itemsAddr - listObj.Address > 0x10000UL) return false;
        if (sizeAddr < listObj.Address || sizeAddr - listObj.Address > 0x10000UL) return false;

        byte[] sb = new byte[4];
        if (!liveSource.Read(sizeAddr, sb, 4)) return false;
        liveSize = BinaryPrimitives.ReadInt32LittleEndian(sb);
        if (liveSize <= 0 || liveSize > 4096) return false;

        if (!TryReadLiveU64(liveSource, itemsAddr, out ulong arrAddr) || !IsValidManagedPointer(arrAddr)) return false;
        try { arrObj = runtime.Heap.GetObject(arrAddr); }
        catch { return false; }
        if (!arrObj.IsValid || arrObj.IsNull || !arrObj.IsArray || arrObj.Type == null) return false;
        if (!TryReadLiveU64(liveSource, arrAddr, out ulong arrMt) || arrMt != arrObj.Type.MethodTable) return false;

        itemsOffset = (int)(itemsAddr - listObj.Address);
        sizeOffset = (int)(sizeAddr - listObj.Address);
        return true;
    }

    static bool TryReadDictionaryBacking(
        ClrRuntime runtime,
        IMemorySource liveSource,
        ClrObject dictObj,
        out ClrObject arrObj,
        out int entriesOffset,
        out int countOffset,
        out int liveCount,
        out ClrInstanceField nextField,
        out ClrInstanceField keyField,
        out ClrInstanceField valField)
    {
        arrObj = default;
        entriesOffset = -1;
        countOffset = -1;
        liveCount = 0;
        nextField = null!;
        keyField = null!;
        valField = null!;
        if (dictObj.Type == null) return false;
        var entriesF = dictObj.Type.Fields.FirstOrDefault(f => f.Name is "_entries" or "entries");
        var countF = dictObj.Type.Fields.FirstOrDefault(f => f.Name is "_count" or "count");
        if (entriesF == null || countF == null) return false;

        ulong entriesAddr, countAddr;
        try
        {
            entriesAddr = entriesF.GetAddress(dictObj.Address, interior: false);
            countAddr = countF.GetAddress(dictObj.Address, interior: false);
        }
        catch { return false; }
        if (entriesAddr < dictObj.Address || entriesAddr - dictObj.Address > 0x10000UL) return false;
        if (countAddr < dictObj.Address || countAddr - dictObj.Address > 0x10000UL) return false;

        byte[] cb = new byte[4];
        if (!liveSource.Read(countAddr, cb, 4)) return false;
        liveCount = BinaryPrimitives.ReadInt32LittleEndian(cb);
        if (liveCount <= 0 || liveCount > 4096) return false;

        if (!TryReadLiveU64(liveSource, entriesAddr, out ulong arrAddr) || !IsValidManagedPointer(arrAddr)) return false;
        try { arrObj = runtime.Heap.GetObject(arrAddr); }
        catch { return false; }
        if (!arrObj.IsValid || arrObj.IsNull || !arrObj.IsArray || arrObj.Type == null) return false;
        if (!TryReadLiveU64(liveSource, arrAddr, out ulong arrMt) || arrMt != arrObj.Type.MethodTable) return false;

        var entryType = arrObj.Type.ComponentType;
        if (entryType == null || !entryType.IsValueType) return false;
        var nf = entryType.Fields.FirstOrDefault(f => f.Name == "next");
        var kf = entryType.Fields.FirstOrDefault(f => f.Name == "key");
        var vf = entryType.Fields.FirstOrDefault(f => f.Name == "value");
        if (nf == null || kf == null || vf == null) return false;

        entriesOffset = (int)(entriesAddr - dictObj.Address);
        countOffset = (int)(countAddr - dictObj.Address);
        nextField = nf;
        keyField = kf;
        valField = vf;
        return true;
    }

    static bool TryReadDictionaryEntry(
        ClrRuntime runtime,
        IMemorySource liveSource,
        ClrObject arrObj,
        int index,
        ClrInstanceField nextF,
        ClrInstanceField keyF,
        ClrInstanceField valF,
        out int nextOff,
        out int keyOff,
        out ulong keyBits,
        out int keySize,
        out string keyLabel,
        out int valOff,
        out ClrObject valObj,
        out string valScalarType,
        out int valScalarSize)
    {
        nextOff = keyOff = valOff = -1;
        keyBits = 0;
        keySize = 0;
        keyLabel = "";
        valObj = default;
        valScalarType = "";
        valScalarSize = 0;

        ulong elemAddr;
        try { elemAddr = arrObj.Type!.GetArrayElementAddress(arrObj.Address, index); }
        catch { return false; }
        if (elemAddr < arrObj.Address || elemAddr - arrObj.Address > 0x80000UL) return false;

        ulong nextAddr, keyAddr, valAddr;
        try
        {
            nextAddr = nextF.GetAddress(elemAddr, interior: true);
            keyAddr = keyF.GetAddress(elemAddr, interior: true);
            valAddr = valF.GetAddress(elemAddr, interior: true);
        }
        catch { return false; }
        if (nextAddr < arrObj.Address || keyAddr < arrObj.Address || valAddr < arrObj.Address) return false;

        byte[] nextBuf = new byte[4];
        if (!liveSource.Read(nextAddr, nextBuf, 4) || BinaryPrimitives.ReadInt32LittleEndian(nextBuf) < -1)
            return false;

        nextOff = (int)(nextAddr - arrObj.Address);
        keyOff = (int)(keyAddr - arrObj.Address);
        valOff = (int)(valAddr - arrObj.Address);

        if (keyF.IsObjectReference)
        {
            if (!TryReadLiveU64(liveSource, keyAddr, out ulong kPtr) || !IsValidManagedPointer(kPtr)) return false;
            keyBits = kPtr;
            keySize = 8;
            ClrObject kObj;
            try { kObj = runtime.Heap.GetObject(kPtr); }
            catch { return false; }
            keyLabel = ReadBestItemString(runtime, liveSource, kObj, out _, out _) ?? ExtractReadableObjectKey(kObj) ?? "";
        }
        else if (TryMapScalarType(keyF.ElementType, out string kt, out int ks) && ks is 4 or 8)
        {
            byte[] kb = new byte[ks];
            if (!liveSource.Read(keyAddr, kb, ks)) return false;
            keyBits = ks == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(kb) : BinaryPrimitives.ReadUInt32LittleEndian(kb);
            keySize = ks;
            keyLabel = ks == 8
                ? (kt == "Int64" ? ((long)keyBits).ToString(CultureInfo.InvariantCulture) : keyBits.ToString(CultureInfo.InvariantCulture))
                : (kt == "Int32" ? unchecked((int)keyBits).ToString(CultureInfo.InvariantCulture) : ((uint)keyBits).ToString(CultureInfo.InvariantCulture));
        }
        else return false;

        if (valF.IsObjectReference)
        {
            if (!TryReadLiveU64(liveSource, valAddr, out ulong vPtr) || !IsValidManagedPointer(vPtr)) return false;
            ClrObject vo;
            try { vo = runtime.Heap.GetObject(vPtr); }
            catch { return false; }
            if (!vo.IsValid || vo.IsNull || vo.Type == null || vo.Type.IsFree || vo.Type.IsString) return false;
            if (!TryReadLiveU64(liveSource, vPtr, out ulong vMt) || vMt != vo.Type.MethodTable) return false;
            valObj = vo;
            return true;
        }
        if (TryMapScalarType(valF.ElementType, out string st, out int sz))
        {
            valScalarType = st;
            valScalarSize = sz;
            return true;
        }
        return false;
    }

    static bool IsClrDelegateOrEvent(string typeName) =>
        typeName.StartsWith("System.EventHandler", StringComparison.Ordinal)
        || typeName.StartsWith("System.Action", StringComparison.Ordinal)
        || typeName.StartsWith("System.Func", StringComparison.Ordinal)
        || typeName.Contains("Delegate", StringComparison.Ordinal);

    internal static bool ShouldSkipInventoryBranch(string fieldName, string? typeName)
    {
        string fComp = (fieldName ?? "").ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
        string tComp = string.IsNullOrWhiteSpace(typeName) ? "" : ShortTypeName(typeName).ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
        if (fComp is "rng" or "random" or "icon" or "background" or "namespace" or "entity" or "coresystems")
            return true;
        foreach (string tok in ClrInventorySkipBranchTokens)
        {
            if ((fComp.Length > 0 && fComp.Contains(tok, StringComparison.Ordinal))
                || (tComp.Length > 0 && tComp.Contains(tok, StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    internal static bool IsClrInventoryCollectionField(string ownerClassName, string fieldName, string collectionTypeName, string pathHint = "")
    {
        string f = (fieldName ?? "").ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
        string c = (ownerClassName ?? "").ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
        string t = (collectionTypeName ?? "").ToLowerInvariant();
        if (f.Length < 3) return false;
        if (ShouldSkipInventoryBranch(fieldName ?? "", collectionTypeName)) return false;

        foreach (string kw in ClrInventoryCollectionKeywords)
        {
            if (f.Contains(kw, StringComparison.Ordinal)) return true;
        }
        bool ownerIsContainer = c.Contains("inventory", StringComparison.Ordinal) || c.Contains("bank", StringComparison.Ordinal)
            || c.Contains("bag", StringComparison.Ordinal) || c.Contains("warehouse", StringComparison.Ordinal)
            || c.Contains("storage", StringComparison.Ordinal) || c.Contains("stash", StringComparison.Ordinal)
            || c.Contains("chest", StringComparison.Ordinal) || c.Contains("container", StringComparison.Ordinal);
        if (ownerIsContainer
            && (f is "list" or "entries" or "map" or "dict" or "elements" or "contents" or "data" or "array"
                || t.Contains("itemstack", StringComparison.Ordinal) || t.Contains("itemslot", StringComparison.Ordinal)))
        {
            return true;
        }
        // Custom list/array wrapper inside an inventory path (e.g. Inventory.Items -> NetObjectList.array -> NetArray.elements)
        string p = (pathHint ?? "").ToLowerInvariant();
        bool pathIsInventory = p.Contains("inventory", StringComparison.Ordinal) || p.Contains("items", StringComparison.Ordinal)
            || p.Contains("bag", StringComparison.Ordinal) || p.Contains("bank", StringComparison.Ordinal)
            || p.Contains("storage", StringComparison.Ordinal) || p.Contains("stash", StringComparison.Ordinal)
            || p.Contains("chest", StringComparison.Ordinal) || p.Contains("hotbar", StringComparison.Ordinal)
            || p.Contains("slots", StringComparison.Ordinal) || p.Contains("stacks", StringComparison.Ordinal);
        bool ownerIsListWrapper = c.Contains("list", StringComparison.Ordinal) || c.Contains("array", StringComparison.Ordinal)
            || c.Contains("collection", StringComparison.Ordinal) || c.Contains("observable", StringComparison.Ordinal);
        if (pathIsInventory && ownerIsListWrapper
            && f is "elements" or "items" or "array" or "list" or "entries" or "inner" or "backing")
        {
            return true;
        }
        return false;
    }

    static bool IsClrInventoryLookupOrMetaDict(string fieldName, string typeName)
    {
        string f = (fieldName ?? "").ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
        string t = (typeName ?? "").ToLowerInvariant();
        foreach (string tok in ClrInventoryLookupMetaTokens)
        {
            if (f.Contains(tok, StringComparison.Ordinal) || t.Contains("cache", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    static int ScoreInventoryTraversalBranch(string fieldName, string typeName, int depth, string ownerShortName = "", string pathHint = "")
    {
        string f = (fieldName ?? "").ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
        string t = ShortTypeName(typeName ?? "").ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
        int score = 0;
        if (f.Contains("inventory", StringComparison.Ordinal) || f.Contains("bank", StringComparison.Ordinal)
            || f.Contains("bag", StringComparison.Ordinal) || f.Contains("warehouse", StringComparison.Ordinal)
            || f.Contains("storage", StringComparison.Ordinal) || f.Contains("stash", StringComparison.Ordinal)
            || f.Contains("itemstack", StringComparison.Ordinal) || f.Contains("itemslot", StringComparison.Ordinal)
            || t.Contains("inventory", StringComparison.Ordinal) || t.Contains("bank", StringComparison.Ordinal))
            score += 60;
        foreach (string kw in ClrInventoryTraverseKeywords)
        {
            if (f.Contains(kw, StringComparison.Ordinal) || t.Contains(kw, StringComparison.Ordinal))
            {
                score += 18;
                break;
            }
        }
        // Custom list/array wrapper sub-fields (e.g. NetObjectList.array -> NetArray, NetArray.elements -> List<T>)
        string o = (ownerShortName ?? "").ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
        string p = (pathHint ?? "").ToLowerInvariant();
        if ((o.Contains("list", StringComparison.Ordinal) || o.Contains("array", StringComparison.Ordinal)
            || o.Contains("collection", StringComparison.Ordinal) || o.Contains("inventory", StringComparison.Ordinal))
            && (p.Contains("inventory", StringComparison.Ordinal) || p.Contains("items", StringComparison.Ordinal)
                || p.Contains("bag", StringComparison.Ordinal) || p.Contains("bank", StringComparison.Ordinal)
                || p.Contains("storage", StringComparison.Ordinal) || p.Contains("stash", StringComparison.Ordinal)
                || p.Contains("slots", StringComparison.Ordinal) || p.Contains("stacks", StringComparison.Ordinal))
            && f is "array" or "elements" or "items" or "list" or "inner" or "backing")
            score += 40;
        if (score == 0 && depth <= 1) score = 8;
        return score;
    }

    internal static string InferClrInventoryGroupLabel(string pathHint)
    {
        string low = (pathHint ?? "").ToLowerInvariant();
        if (low.Contains("bank", StringComparison.Ordinal) || low.Contains("warehouse", StringComparison.Ordinal)
            || low.Contains("storage", StringComparison.Ordinal) || low.Contains("stash", StringComparison.Ordinal)
            || low.Contains("vault", StringComparison.Ordinal) || low.Contains("depot", StringComparison.Ordinal))
            return "仓库";
        if (low.Contains("equip", StringComparison.Ordinal) || low.Contains("gear", StringComparison.Ordinal)
            || low.Contains("toolbelt", StringComparison.Ordinal))
            return "装备";
        if (low.Contains("hotbar", StringComparison.Ordinal) || low.Contains("quick", StringComparison.Ordinal)
            || low.Contains("toolbar", StringComparison.Ordinal) || low.Contains("belt", StringComparison.Ordinal))
            return "快捷栏";
        return "背包";
    }

    static string SanitizeInventoryPathTag(string pathHint)
    {
        if (string.IsNullOrWhiteSpace(pathHint)) return "Bag";
        var parts = pathHint.Split(['.', '[', ']'], StringSplitOptions.RemoveEmptyEntries);
        var tail = parts.Length > 3 ? parts[^3..] : parts;
        var sb = new StringBuilder(32);
        foreach (string seg in tail)
        {
            if (sb.Length > 0) sb.Append('.');
            foreach (char c in seg)
            {
                if (char.IsLetterOrDigit(c) || c == '_') sb.Append(c);
                if (sb.Length >= 40) break;
            }
            if (sb.Length >= 40) break;
        }
        return sb.Length > 0 ? sb.ToString() : "Bag";
    }
}
