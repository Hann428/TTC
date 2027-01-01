// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using CheatL.Core;

namespace CheatL.GodotProbe.Unity;

internal static partial class UnityMonoRuntimeDiscovery
{
    const int MaxMonoInventoryItems = 512;
    const int MaxMonoInventoryElementsPerContainer = 512;

    internal sealed record MonoInventoryItemSpec(
        string LogicalName,
        string DisplayName,
        string SourceDetail,
        string GroupLabel,
        string TargetType,
        byte MonoType,
        ulong ValueAddress,
        ulong ElementAddress,
        int SlotIndex,
        IReadOnlyList<Godot4MemoryGuard> Guards,
        int EvidenceRank = 10,
        long ItemId = 0);

    internal sealed class MonoInventoryCollector
    {
        public List<MonoInventoryItemSpec> Items { get; } = [];
        public HashSet<ulong> SeenValueAddresses { get; } = [];
        public HashSet<ulong> SeenContainers { get; } = [];
        public List<(ulong CountAddress, int Count)> WatchedCounts { get; } = [];

        public void WatchCount(ulong countAddr, int count)
        {
            if (countAddr == 0 || WatchedCounts.Count >= 64) return;
            foreach (var existing in WatchedCounts)
                if (existing.CountAddress == countAddr) return;
            WatchedCounts.Add((countAddr, count));
        }
    }

    static readonly string[] MonoInventoryFieldKeywords =
    [
        "inventory", "bag", "backpack", "pouch", "satchel", "items", "itemlist", "itemslot", "slots",
        "consumable", "potion", "relic", "trinket", "equipment", "equip", "weapon", "armor", "gear",
        "card", "deck", "spell", "rune", "gem", "material", "ingredient", "cargo", "loot", "prop",
        "hotbar", "quickslot", "toolbar", "belt", "stock", "warehouse", "storage", "stash", "parts", "pack",
        "charm", "talisman", "scroll", "book", "manual", "rare", "treasure", "lure", "bait",
        "herb", "medicine", "pill", "elixir", "food", "seed", "ore", "crystal", "fragment", "shard", "token", "badge", "ticket"
    ];

    static readonly string[] MonoInventoryExcludedSuffixes =
    [
        "types", "bytype", "category", "categories", "summary", "totals", "counts",
        "order", "history", "log", "logs", "pool", "prefab", "prefabs",
        "icon", "icons", "sprite", "sprites", "audio", "sound", "mesh", "material_assets",
        "recipe", "recipes", "catalog", "database", "allitems", "itemdb", "template", "templates",
        "datalist", "attrlist", "skillitems", "upgradedatalist", "makematerials"
    ];

    static readonly string[] MonoItemQuantityExcludedNames =
    [
        "tmpcount", "tempcount", "makingcount", "makecount", "choosecount", "selectcount", "selectedcount",
        "maxcount", "mincount", "upgradecount", "maxupgradecount", "lastupgradecount", "maxattrcount",
        "stucount", "battlecarrycount", "sellcount", "buycount", "needcount", "requirecount",
        "costcount", "dropcount", "shopcount", "shownum", "maxstack", "maxamount"
    ];

    static readonly string[] MonoItemQuantityKeywords =
    [
        "count", "amount", "quantity", "qty", "stack", "stacksize", "stackcount",
        "num", "number", "charges", "uses", "usesleft", "remaining", "durability", "ammo"
    ];

    static readonly string[] MonoItemNameKeywords =
    [
        "displayname", "itemname", "localizedname", "title", "name", "itemid", "key", "id", "code", "slug"
    ];

    static readonly string[] MonoItemNestedDefKeywords =
    [
        "itemdata", "iteminfo", "itemdef", "basedata", "packobject", "definition", "config", "template", "data", "item", "info", "so"
    ];

    internal static bool IsMonoInventoryCollectionField(string ownerClassName, string fieldName)
    {
        string f = fieldName.TrimStart('_').ToLowerInvariant();
        string c = ownerClassName.ToLowerInvariant();
        if (f.Length < 3) return false;
        if (c.Contains("config", StringComparison.Ordinal)
            || c.Contains("constant", StringComparison.Ordinal)
            || c.Contains("catalog", StringComparison.Ordinal)
            || c.Contains("database", StringComparison.Ordinal)
            || c.Contains("mappoint", StringComparison.Ordinal)
            || c.Contains("droptable", StringComparison.Ordinal)
            || c.Contains("loottable", StringComparison.Ordinal))
            return false;
        if (f.Contains("history", StringComparison.Ordinal)
            || f.Contains("upgradedata", StringComparison.Ordinal)
            || f.Contains("makematerial", StringComparison.Ordinal)
            || f.Contains("gallery", StringComparison.Ordinal)
            || f.Contains("codex", StringComparison.Ordinal)
            || f.Contains("encyclopedia", StringComparison.Ordinal)
            || f.Contains("handbook", StringComparison.Ordinal)
            || f.Contains("almanac", StringComparison.Ordinal)
            || f.Contains("gettimes", StringComparison.Ordinal)
            || f.Contains("usetimes", StringComparison.Ordinal)
            || f.Contains("poolof", StringComparison.Ordinal)
            || f.Contains("droppool", StringComparison.Ordinal)
            || f.Contains("lootpool", StringComparison.Ordinal))
            return false;
        foreach (string bad in MonoInventoryExcludedSuffixes)
        {
            if (f.EndsWith(bad, StringComparison.Ordinal) || f.Contains("_" + bad, StringComparison.Ordinal))
                return false;
        }
        if (InferUnityClassTopology(ownerClassName) == "tool")
            return false;

        foreach (string kw in MonoInventoryFieldKeywords)
        {
            if (f.Contains(kw, StringComparison.Ordinal))
                return true;
        }
        if ((c.Contains("inventory", StringComparison.Ordinal) || c.Contains("bag", StringComparison.Ordinal)
            || c.Contains("backpack", StringComparison.Ordinal) || c.Contains("stash", StringComparison.Ordinal)
            || c.Contains("warehouse", StringComparison.Ordinal) || c.Contains("storage", StringComparison.Ordinal)
            || c.Contains("package", StringComparison.Ordinal) || c.Contains("delivery", StringComparison.Ordinal)
            || c.Contains("cargo", StringComparison.Ordinal) || c.Contains("crate", StringComparison.Ordinal)
            || c.Contains("chest", StringComparison.Ordinal) || c.Contains("vault", StringComparison.Ordinal)
            || c.Contains("depot", StringComparison.Ordinal) || c.Contains("locker", StringComparison.Ordinal)
            || c.Contains("container", StringComparison.Ordinal))
            && (f is "list" or "entries" or "map" or "dict" or "table" or "elements" or "contents"
                or "grid" or "grids" or "cell" or "cells" or "box" or "boxes" or "stack" or "stacks"
                or "bin" or "bins" or "pocket" or "pockets" or "bay" or "bays" or "tray" or "trays"
                or "rack" or "racks" or "compartments" or "chambers" or "data" or "array"))
        {
            return true;
        }
        return false;
    }

    internal static Godot4TrialTarget? ReadCurrentInventory(
        BoundedReader reader, MonoInventoryItemSpec spec, string inventoryIdentity, bool canEdit)
    {
        foreach (var guard in spec.Guards)
        {
            if (reader.Raw(guard.Address, guard.Bytes.Length) is not { } rawGuard
                || !rawGuard.AsSpan().SequenceEqual(guard.Bytes))
                return null;
        }
        int valueSize = spec.MonoType is MonoTypeI8 or MonoTypeU8 ? 8 : 4;
        if (reader.Raw(spec.ValueAddress, valueSize) is not { } rawVal)
            return null;

        string formatted;
        bool intOnly = true;
        double min = 0, max = int.MaxValue;
        switch (spec.MonoType)
        {
            case MonoTypeI4:
                int iv = BinaryPrimitives.ReadInt32LittleEndian(rawVal);
                if (iv < 0 || iv > 999_999_999) return null;
                formatted = iv.ToString(CultureInfo.InvariantCulture);
                break;
            case MonoTypeU4:
                uint uv = BinaryPrimitives.ReadUInt32LittleEndian(rawVal);
                if (uv > 999_999_999u) return null;
                formatted = uv.ToString(CultureInfo.InvariantCulture);
                break;
            case MonoTypeI8:
                long lv = BinaryPrimitives.ReadInt64LittleEndian(rawVal);
                if (lv < 0 || lv > 999_999_999L) return null;
                formatted = lv.ToString(CultureInfo.InvariantCulture);
                break;
            case MonoTypeU8:
                ulong ulv = BinaryPrimitives.ReadUInt64LittleEndian(rawVal);
                if (ulv > 999_999_999UL) return null;
                formatted = ulv.ToString(CultureInfo.InvariantCulture);
                break;
            case MonoTypeR4:
                float fv = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(rawVal));
                if (!float.IsFinite(fv) || fv < 0f || fv > 999_999_999f) return null;
                formatted = ((int)Math.Round(fv)).ToString(CultureInfo.InvariantCulture);
                intOnly = false;
                break;
            default:
                return null;
        }

        string fp = FormattableString.Invariant($"unity:mono:item:{spec.ElementAddress:X}:{spec.ValueAddress:X}:{spec.TargetType}");
        var field = new EngineAttribute(
            Name: spec.LogicalName,
            Value: formatted,
            Type: spec.TargetType,
            Label: spec.DisplayName,
            Note: $"Unity Mono 活体背包条目（{spec.SourceDetail} · 托管对象链与槽位守卫，零注入）",
            CanTrialWrite: canEdit,
            SourceName: spec.DisplayName,
            Group: spec.GroupLabel,
            ReferenceObjectId: $"0x{spec.ElementAddress:X}",
            EditScope: canEdit ? "源头属性" : "",
            ObservedTotalValue: "",
            EvidenceRank: spec.EvidenceRank,
            WriteUnavailableReason: "",
            CanLock: canEdit)
        {
            ShowInQuickPanel = true,
            LiveLockTarget = canEdit,
            Structure = new AttributeStructure(OwnerClassToken: "monobag", Topology: "inventory_item", StorageKind: spec.TargetType)
        };
        var storage = new Godot4Storage(spec.ValueAddress, rawVal, field, ContextGuards: spec.Guards);
        var target = new Godot4TrialTarget(inventoryIdentity, fp, storage, min, max, intOnly);
        string? binding = canEdit ? Godot4Trial.StorageBinding(target) : null;
        return target with { Storage = storage with { Field = field with { StorageBinding = binding } } };
    }

    internal static bool TryCollectMonoArrayInventory(
        BoundedReader reader, MonoLayout layout,
        string ownerClsName, string fieldName,
        ulong arraySlotAddr,
        IReadOnlyList<Godot4MemoryGuard>? baseGuards,
        MonoInventoryCollector collector,
        MonoParallelNameCatalog? nameCatalog)
    {
        if (collector.Items.Count >= MaxMonoInventoryItems || !IsMonoInventoryCollectionField(ownerClsName, fieldName))
            return false;
        if (!TryReadU64(reader, arraySlotAddr, out ulong arrPtr) || !BoundedReader.Pointer(arrPtr))
            return false;
        if (!collector.SeenContainers.Add(arrPtr))
            return false;
        if (!TryReadU64(reader, arrPtr, out ulong arrVt) || !BoundedReader.Pointer(arrVt))
            return false;
        if (!TryReadU64(reader, arrPtr + ManagedArrayLengthOffset, out ulong arrLen)
            || arrLen == 0 || arrLen > MaxMonoInventoryElementsPerContainer)
            return false;

        int startCount = collector.Items.Count;
        int added = 0;
        var containerGuards = new List<Godot4MemoryGuard>((baseGuards?.Count ?? 0) + 3);
        if (baseGuards != null) containerGuards.AddRange(baseGuards);
        AddU64Guard(containerGuards, arraySlotAddr, arrPtr);
        AddU64Guard(containerGuards, arrPtr, arrVt);
        AddU64Guard(containerGuards, arrPtr + ManagedArrayLengthOffset, arrLen);

        int scanCap = (int)Math.Min(arrLen, (ulong)MaxMonoInventoryElementsPerContainer);
        if (TryReadU64(reader, arrVt, out ulong arrKlass) && BoundedReader.Pointer(arrKlass)
            && TryResolveMonoInlineStructArray(reader, layout, arrKlass, out ulong structElemKlass, out int structElemStride))
        {
            return TryCollectMonoInlineStructArrayInventory(
                reader, layout, ownerClsName, fieldName, arrPtr, scanCap,
                structElemKlass, structElemStride, containerGuards, collector, nameCatalog);
        }

        for (int idx = 0; idx < scanCap && collector.Items.Count < MaxMonoInventoryItems; idx++)
        {
            ulong elemSlot = arrPtr + ManagedArrayDataOffset + (ulong)(idx * 8);
            if (!TryReadU64(reader, elemSlot, out ulong elemPtr) || !BoundedReader.Pointer(elemPtr))
                continue;
            if (TryCollectMonoInventoryElementObject(
                reader, layout, ownerClsName, fieldName, idx,
                elemSlot, elemPtr, containerGuards, collector, nameCatalog))
            {
                added++;
            }
        }
        if (added >= 4)
        {
            bool anyPositive = false;
            for (int k = startCount; k < collector.Items.Count; k++)
            {
                var it = collector.Items[k];
                if (reader.Raw(it.ValueAddress, it.MonoType is MonoTypeI8 or MonoTypeU8 ? 8 : 4) is { } rv)
                {
                    bool pos = it.MonoType switch
                    {
                        MonoTypeI4 => BinaryPrimitives.ReadInt32LittleEndian(rv) > 0,
                        MonoTypeU4 => BinaryPrimitives.ReadUInt32LittleEndian(rv) > 0,
                        MonoTypeI8 => BinaryPrimitives.ReadInt64LittleEndian(rv) > 0,
                        MonoTypeR4 => BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(rv)) > 0f,
                        _ => false
                    };
                    if (pos) { anyPositive = true; break; }
                }
            }
            if (!anyPositive)
            {
                collector.Items.RemoveRange(startCount, collector.Items.Count - startCount);
                return false;
            }
        }
        return added > 0;
    }

    static bool TryCollectMonoListInventory(
        BoundedReader reader, MonoLayout layout,
        string ownerClsName, string fieldName,
        ulong listSlotAddr, ulong listPtr, ulong listVt, ulong listKlass,
        IReadOnlyList<Godot4MemoryGuard>? baseGuards,
        MonoInventoryCollector collector,
        MonoParallelNameCatalog? nameCatalog)
    {
        if (collector.Items.Count >= MaxMonoInventoryItems || !IsMonoInventoryCollectionField(ownerClsName, fieldName))
            return false;
        if (!collector.SeenContainers.Add(listPtr))
            return false;
        if (!TryResolveMonoListLayout(reader, layout, listKlass, out int itemsOff, out int sizeOff))
            return false;
        if (!TryReadI32(reader, listPtr + (uint)sizeOff, out int listSize)
            || listSize <= 0 || listSize > 8192)
            return false;
        if (!TryReadU64(reader, listPtr + (uint)itemsOff, out ulong arrPtr) || !BoundedReader.Pointer(arrPtr))
            return false;
        if (!TryReadU64(reader, arrPtr, out ulong arrVt) || !BoundedReader.Pointer(arrVt))
            return false;
        if (!TryReadU64(reader, arrPtr + ManagedArrayLengthOffset, out ulong arrLen)
            || arrLen < (ulong)listSize || arrLen > 16384)
            return false;

        collector.WatchCount(listPtr + (uint)sizeOff, listSize);

        var containerGuards = new List<Godot4MemoryGuard>((baseGuards?.Count ?? 0) + 5);
        if (baseGuards != null) containerGuards.AddRange(baseGuards);
        AddU64Guard(containerGuards, listSlotAddr, listPtr);
        AddU64Guard(containerGuards, listPtr, listVt);
        AddU64Guard(containerGuards, listPtr + (uint)itemsOff, arrPtr);
        AddU64Guard(containerGuards, arrPtr, arrVt);
        AddU64Guard(containerGuards, arrPtr + ManagedArrayLengthOffset, arrLen);

        int startCount = collector.Items.Count;
        int added = 0;
        int scanCap = Math.Min(listSize, MaxMonoInventoryElementsPerContainer);
        if (TryReadU64(reader, arrVt, out ulong arrKlass) && BoundedReader.Pointer(arrKlass)
            && TryResolveMonoInlineStructArray(reader, layout, arrKlass, out ulong structElemKlass, out int structElemStride))
        {
            return TryCollectMonoInlineStructArrayInventory(
                reader, layout, ownerClsName, fieldName, arrPtr, scanCap,
                structElemKlass, structElemStride, containerGuards, collector, nameCatalog);
        }

        for (int idx = 0; idx < scanCap && collector.Items.Count < MaxMonoInventoryItems; idx++)
        {
            ulong elemSlot = arrPtr + ManagedArrayDataOffset + (ulong)(idx * 8);
            if (!TryReadU64(reader, elemSlot, out ulong elemPtr) || !BoundedReader.Pointer(elemPtr))
                continue;
            if (TryCollectMonoInventoryElementObject(
                reader, layout, ownerClsName, fieldName, idx,
                elemSlot, elemPtr, containerGuards, collector, nameCatalog))
            {
                added++;
            }
        }
        // Discard all-zero unowned catalog/blueprint lists (e.g. LegendWeaponMgr._weaponList with 16 zeros).
        if (added >= 4)
        {
            bool anyPositive = false;
            for (int k = startCount; k < collector.Items.Count; k++)
            {
                var it = collector.Items[k];
                if (reader.Raw(it.ValueAddress, it.MonoType is MonoTypeI8 or MonoTypeU8 ? 8 : 4) is { } rv)
                {
                    bool pos = it.MonoType switch
                    {
                        MonoTypeI4 => BinaryPrimitives.ReadInt32LittleEndian(rv) > 0,
                        MonoTypeU4 => BinaryPrimitives.ReadUInt32LittleEndian(rv) > 0,
                        MonoTypeI8 => BinaryPrimitives.ReadInt64LittleEndian(rv) > 0,
                        MonoTypeR4 => BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(rv)) > 0f,
                        _ => false
                    };
                    if (pos) { anyPositive = true; break; }
                }
            }
            if (!anyPositive)
            {
                collector.Items.RemoveRange(startCount, collector.Items.Count - startCount);
                return false;
            }
        }
        return added > 0;
    }

    static bool TryCollectMonoDictionaryInventory(
        BoundedReader reader, MonoLayout layout,
        string ownerClsName, string fieldName,
        ulong dictSlotAddr, ulong dictPtr, ulong dictVt, ulong dictKlass,
        IReadOnlyList<Godot4MemoryGuard>? baseGuards,
        MonoInventoryCollector collector,
        MonoParallelNameCatalog? nameCatalog)
    {
        if (collector.Items.Count >= MaxMonoInventoryItems || !IsMonoInventoryCollectionField(ownerClsName, fieldName))
            return false;
        if (!collector.SeenContainers.Add(dictPtr))
            return false;

        if (!TryResolveMonoDictLayout(reader, layout, dictKlass,
            out int entriesOff, out int countOff, out int entryStride,
            out int hashOff, out int nextOff, out int keyOff, out byte keyKind,
            out int valOff, out byte valKind))
            return false;

        if (valKind is not (MonoTypeI4 or MonoTypeU4 or MonoTypeI8 or MonoTypeR4))
            return false;
        if (keyKind is not (MonoTypeString or MonoTypeClass or MonoTypeGenericInst or MonoTypeI4))
            return false;

        if (!TryReadI32(reader, dictPtr + (uint)countOff, out int dictCount)
            || dictCount <= 0 || dictCount > MaxMonoInventoryElementsPerContainer)
            return false;
        if (!TryReadU64(reader, dictPtr + (uint)entriesOff, out ulong entriesPtr) || !BoundedReader.Pointer(entriesPtr))
            return false;
        if (!TryReadU64(reader, entriesPtr, out ulong entriesVt) || !BoundedReader.Pointer(entriesVt))
            return false;
        if (!TryReadU64(reader, entriesPtr + ManagedArrayLengthOffset, out ulong entriesLen)
            || entriesLen < (ulong)dictCount || entriesLen > 4096)
            return false;

        collector.WatchCount(dictPtr + (uint)countOff, dictCount);

        string targetType = valKind switch
        {
            MonoTypeI4 => "Int32",
            MonoTypeU4 => "UInt32",
            MonoTypeI8 => "Int64",
            MonoTypeR4 => "Float32",
            _ => ""
        };
        if (targetType.Length == 0) return false;

        int added = 0;
        for (int idx = 0; idx < dictCount && collector.Items.Count < MaxMonoInventoryItems; idx++)
        {
            ulong entryBase = entriesPtr + ManagedArrayDataOffset + (ulong)(idx * entryStride);
            if (!TryReadI32(reader, entryBase + (uint)hashOff, out int hash) || hash < 0)
                continue;
            if (nextOff >= 0 && (!TryReadI32(reader, entryBase + (uint)nextOff, out int nextVal) || nextVal < -1))
                continue;

            ulong valAddr = entryBase + (uint)valOff;
            if (!collector.SeenValueAddresses.Add(valAddr))
                continue;

            string? itemName = null;
            var guards = new List<Godot4MemoryGuard>((baseGuards?.Count ?? 0) + 10);
            if (baseGuards != null) guards.AddRange(baseGuards);
            AddU64Guard(guards, dictSlotAddr, dictPtr);
            AddU64Guard(guards, dictPtr, dictVt);
            AddU64Guard(guards, dictPtr + (uint)entriesOff, entriesPtr);
            AddU64Guard(guards, entriesPtr, entriesVt);
            AddU64Guard(guards, entriesPtr + ManagedArrayLengthOffset, entriesLen);
            AddI32Guard(guards, entryBase + (uint)hashOff, hash);

            if (keyKind == MonoTypeString)
            {
                if (!TryReadU64(reader, entryBase + (uint)keyOff, out ulong strPtr) || !BoundedReader.Pointer(strPtr))
                    continue;
                itemName = ReadMonoManagedString(reader, strPtr, 80);
                if (string.IsNullOrWhiteSpace(itemName)) continue;
                AddU64Guard(guards, entryBase + (uint)keyOff, strPtr);
                if (reader.Raw(strPtr + 0x10, 4) is { } lenBytes)
                    guards.Add(new Godot4MemoryGuard(strPtr + 0x10, lenBytes));
            }
            else if (keyKind is MonoTypeClass or MonoTypeGenericInst)
            {
                if (!TryReadU64(reader, entryBase + (uint)keyOff, out ulong keyObj) || !BoundedReader.Pointer(keyObj))
                    continue;
                if (!TryReadU64(reader, keyObj, out ulong keyVt) || !BoundedReader.Pointer(keyVt))
                    continue;
                if (!TryReadU64(reader, keyVt, out ulong keyKlass) || !BoundedReader.Pointer(keyKlass))
                    continue;
                itemName = TryReadMonoItemDisplayName(reader, layout, keyObj, keyKlass, nameCatalog, out _);
                if (string.IsNullOrWhiteSpace(itemName)) continue;
                AddU64Guard(guards, entryBase + (uint)keyOff, keyObj);
                AddU64Guard(guards, keyObj, keyVt);
            }
            else if (keyKind == MonoTypeI4)
            {
                if (!TryReadI32(reader, entryBase + (uint)keyOff, out int keyId) || keyId < 0)
                    continue;
                itemName = nameCatalog?.TryResolveById(fieldName, ownerClsName, keyId)
                    ?? FormattableString.Invariant($"#{keyId}");
                AddI32Guard(guards, entryBase + (uint)keyOff, keyId);
                if (string.IsNullOrWhiteSpace(itemName)) continue;
                string cleanKeyInt = SanitizeMonoInventoryKey(itemName);
                string logicalInt = FormattableString.Invariant($"mono.inv.{ownerClsName}.{fieldName}.{cleanKeyInt}_{idx}");
                collector.Items.Add(new MonoInventoryItemSpec(
                    LogicalName: logicalInt,
                    DisplayName: itemName,
                    SourceDetail: $"{ownerClsName}.{fieldName}[{idx}]",
                    GroupLabel: "背包道具",
                    TargetType: targetType,
                    MonoType: valKind,
                    ValueAddress: valAddr,
                    ElementAddress: entryBase,
                    SlotIndex: idx,
                    Guards: guards,
                    EvidenceRank: 11,
                    ItemId: keyId));
                added++;
                continue;
            }

            if (string.IsNullOrWhiteSpace(itemName)) continue;
            string cleanKey = SanitizeMonoInventoryKey(itemName);
            string logical = FormattableString.Invariant($"mono.inv.{ownerClsName}.{fieldName}.{cleanKey}_{idx}");
            collector.Items.Add(new MonoInventoryItemSpec(
                LogicalName: logical,
                DisplayName: itemName,
                SourceDetail: $"{ownerClsName}.{fieldName}[{idx}]",
                GroupLabel: "背包道具",
                TargetType: targetType,
                MonoType: valKind,
                ValueAddress: valAddr,
                ElementAddress: entryBase,
                SlotIndex: idx,
                Guards: guards,
                EvidenceRank: 11));
            added++;
        }

        return added > 0;
    }

    static bool TryResolveMonoInlineStructArray(
        BoundedReader reader, MonoLayout layout, ulong arrKlass,
        out ulong elemKlass, out int elemStride)
    {
        elemKlass = 0;
        elemStride = 0;
        if (layout.ClassElementClassOffset < 0 || layout.ClassInstanceSizeOffset < 0 || layout.ClassParentOffset < 0)
            return false;
        if (!TryReadU64(reader, arrKlass + (uint)layout.ClassElementClassOffset, out elemKlass)
            || !BoundedReader.Pointer(elemKlass))
            return false;
        if (!TryReadU64(reader, elemKlass + (uint)layout.ClassParentOffset, out ulong parentKlass)
            || !BoundedReader.Pointer(parentKlass))
            return false;
        string? pName = ReadCString(reader,
            TryReadU64(reader, parentKlass + (uint)layout.ClassNameOffset, out ulong pn) ? pn : 0, 64);
        if (!string.Equals(pName, "ValueType", StringComparison.Ordinal))
            return false;
        if (!TryReadI32(reader, elemKlass + (uint)layout.ClassInstanceSizeOffset, out int instSz))
            return false;
        int stride = instSz - MonoObjectHeaderBytes;
        if (stride < 8 || stride > 256) return false;
        elemStride = stride;
        return true;
    }

    static bool TryCollectMonoInlineStructArrayInventory(
        BoundedReader reader, MonoLayout layout,
        string ownerClsName, string fieldName, ulong arrPtr, int scanCap,
        ulong elemKlass, int elemStride,
        IReadOnlyList<Godot4MemoryGuard> containerGuards,
        MonoInventoryCollector collector,
        MonoParallelNameCatalog? nameCatalog)
    {
        if (!TryReadMonoClassFieldCount(reader, layout, elemKlass, out int fCount)
            || fCount <= 0 || fCount > 64
            || !TryReadU64(reader, elemKlass + (uint)layout.ClassFieldsOffset, out ulong fBase)
            || !BoundedReader.Pointer(fBase))
            return false;

        int qtyRel = -1, qtyPrio = -1;
        byte qtyType = 0;
        int idRel = -1;
        bool idIs64 = false;
        int nameRel = -1, namePrio = -1;

        for (int i = 0; i < fCount; i++)
        {
            ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
            if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fp) || fp != elemKlass) break;
            if (!TryReadU64(reader, fPtr, out ulong tp) || !BoundedReader.Pointer(tp)) continue;
            if (!TryReadU16(reader, tp + (uint)layout.TypeAttrsOffset, out ushort attrs)
                || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
            if (!TryReadI8(reader, tp + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0) continue;
            if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int rawOff)
                || rawOff < MonoObjectHeaderBytes) continue;
            int relOff = rawOff - MonoObjectHeaderBytes;
            if (relOff < 0 || relOff >= elemStride) continue;

            string fn = NormalizeFieldName(
                ReadCString(reader, TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 64));
            if (string.IsNullOrEmpty(fn)) continue;
            string fl = fn.TrimStart('_').ToLowerInvariant();
            if (fl.StartsWith("m_", StringComparison.Ordinal) && fl.Length > 2) fl = fl[2..];

            byte mt = (byte)tk;
            if (mt is MonoTypeI4 or MonoTypeU4 or MonoTypeI8 or MonoTypeU8 or MonoTypeR4)
            {
                int sz = mt is MonoTypeI8 or MonoTypeU8 ? 8 : 4;
                if (relOff + sz > elemStride) continue;
                bool excludedQty = false;
                foreach (string exq in MonoItemQuantityExcludedNames)
                {
                    if (fl == exq || fl.EndsWith(exq, StringComparison.Ordinal)) { excludedQty = true; break; }
                }
                if (!excludedQty)
                {
                    for (int k = 0; k < MonoItemQuantityKeywords.Length; k++)
                    {
                        string qk = MonoItemQuantityKeywords[k];
                        if (fl == qk || fl.EndsWith(qk, StringComparison.Ordinal))
                        {
                            int p = MonoItemQuantityKeywords.Length - k + (fl == qk ? 20 : 0);
                            if (p > qtyPrio) { qtyPrio = p; qtyRel = relOff; qtyType = mt; }
                            break;
                        }
                    }
                }
                if (idRel < 0 && (fl is "id" or "itemid" or "configid" or "templateid" or "dataid" or "cfgid"))
                {
                    idRel = relOff;
                    idIs64 = mt is MonoTypeI8 or MonoTypeU8;
                }
            }
            else if (mt == MonoTypeString && relOff + 8 <= elemStride)
            {
                for (int k = 0; k < MonoItemNameKeywords.Length; k++)
                {
                    string nk = MonoItemNameKeywords[k];
                    if (fl == nk || fl.EndsWith(nk, StringComparison.Ordinal))
                    {
                        int p = MonoItemNameKeywords.Length - k + (fl == nk ? 20 : 0);
                        if (p > namePrio) { namePrio = p; nameRel = relOff; }
                        break;
                    }
                }
            }
        }

        if (qtyRel < 0 || qtyType == 0) return false;
        string targetType = qtyType switch
        {
            MonoTypeI4 => "Int32",
            MonoTypeU4 => "UInt32",
            MonoTypeI8 => "Int64",
            MonoTypeU8 => "UInt64",
            MonoTypeR4 => "Float32",
            _ => ""
        };
        if (targetType.Length == 0) return false;

        byte[]? raw = reader.Raw(arrPtr + ManagedArrayDataOffset, scanCap * elemStride);
        if (raw == null) return false;

        int startCount = collector.Items.Count;
        int added = 0;
        for (int idx = 0; idx < scanCap && collector.Items.Count < MaxMonoInventoryItems; idx++)
        {
            int rowOff = idx * elemStride;
            ulong slotBase = arrPtr + ManagedArrayDataOffset + (ulong)rowOff;
            ulong valAddr = slotBase + (ulong)qtyRel;

            long qtyVal = qtyType switch
            {
                MonoTypeI4 => BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(rowOff + qtyRel, 4)),
                MonoTypeU4 => BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(rowOff + qtyRel, 4)),
                MonoTypeI8 => BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(rowOff + qtyRel, 8)),
                MonoTypeU8 => (long)Math.Min(BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(rowOff + qtyRel, 8)), (ulong)long.MaxValue),
                MonoTypeR4 => (long)Math.Round(BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(rowOff + qtyRel, 4)))),
                _ => -1
            };
            if (qtyVal < 0 || qtyVal > 999_999_999L) continue;

            long itemId = 0;
            if (idRel >= 0)
            {
                if (idIs64)
                {
                    ulong u64 = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(rowOff + idRel, 8));
                    if (u64 > 0 && u64 <= long.MaxValue) itemId = (long)u64;
                }
                else
                {
                    int i32 = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(rowOff + idRel, 4));
                    if (i32 > 0) itemId = i32;
                }
            }

            string? displayName = null;
            ulong nameStrPtr = 0;
            if (nameRel >= 0)
            {
                nameStrPtr = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(rowOff + nameRel, 8));
                if (BoundedReader.Pointer(nameStrPtr))
                    displayName = ReadMonoManagedString(reader, nameStrPtr, 80);
            }
            if (qtyVal == 0 && itemId <= 0 && string.IsNullOrEmpty(displayName))
                continue;
            if (!collector.SeenValueAddresses.Add(valAddr))
                continue;

            if (string.IsNullOrWhiteSpace(displayName) && itemId > 0)
                displayName = (itemId <= int.MaxValue ? nameCatalog?.TryResolveById(fieldName, ownerClsName, (int)itemId) : null)
                    ?? FormattableString.Invariant($"道具 #{itemId}");
            if (string.IsNullOrWhiteSpace(displayName))
                displayName = FormattableString.Invariant($"槽位 {idx + 1}");

            var guards = new List<Godot4MemoryGuard>(containerGuards.Count + 2);
            guards.AddRange(containerGuards);
            if (idRel >= 0 && itemId > 0)
            {
                if (idIs64) AddU64Guard(guards, slotBase + (ulong)idRel, (ulong)itemId);
                else AddI32Guard(guards, slotBase + (ulong)idRel, (int)itemId);
            }
            if (!string.IsNullOrEmpty(displayName) && BoundedReader.Pointer(nameStrPtr))
                AddU64Guard(guards, slotBase + (ulong)nameRel, nameStrPtr);

            string cleanKey = SanitizeMonoInventoryKey(displayName);
            string logical = FormattableString.Invariant($"mono.inv.{ownerClsName}.{fieldName}.{idx}_{cleanKey}");
            collector.Items.Add(new MonoInventoryItemSpec(
                LogicalName: logical,
                DisplayName: displayName,
                SourceDetail: $"{ownerClsName}.{fieldName}[{idx}]",
                GroupLabel: "背包道具",
                TargetType: targetType,
                MonoType: qtyType,
                ValueAddress: valAddr,
                ElementAddress: slotBase,
                SlotIndex: idx,
                Guards: guards,
                EvidenceRank: 11,
                ItemId: itemId));
            added++;
        }

        if (added >= 4)
        {
            bool anyPositive = false;
            for (int k = startCount; k < collector.Items.Count; k++)
            {
                var it = collector.Items[k];
                if (reader.Raw(it.ValueAddress, it.MonoType is MonoTypeI8 or MonoTypeU8 ? 8 : 4) is { } rv)
                {
                    bool pos = it.MonoType switch
                    {
                        MonoTypeI4 => BinaryPrimitives.ReadInt32LittleEndian(rv) > 0,
                        MonoTypeU4 => BinaryPrimitives.ReadUInt32LittleEndian(rv) > 0,
                        MonoTypeI8 => BinaryPrimitives.ReadInt64LittleEndian(rv) > 0,
                        MonoTypeR4 => BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(rv)) > 0f,
                        _ => false
                    };
                    if (pos) { anyPositive = true; break; }
                }
            }
            if (!anyPositive)
            {
                collector.Items.RemoveRange(startCount, collector.Items.Count - startCount);
                return false;
            }
        }
        return added > 0;
    }

    static bool TryCollectMonoInventoryElementObject(
        BoundedReader reader, MonoLayout layout,
        string ownerClsName, string fieldName, int slotIndex,
        ulong elemSlotAddr, ulong elemPtr,
        IReadOnlyList<Godot4MemoryGuard> containerGuards,
        MonoInventoryCollector collector,
        MonoParallelNameCatalog? nameCatalog)
    {
        if (!TryReadU64(reader, elemPtr, out ulong elemVt) || !BoundedReader.Pointer(elemVt))
            return false;
        if (!TryReadU64(reader, elemVt, out ulong elemKlass) || !BoundedReader.Pointer(elemKlass))
            return false;

        int qtyOff = -1;
        byte qtyType = 0;
        int qtyPrio = -1;
        int intIdOff = -1;
        long intIdVal = 0;
        bool intIdIs64 = false;
        string? displayName = null;
        int namePrio = -1;

        ulong curKlass = elemKlass;
        for (int depth = 0; depth < 6 && BoundedReader.Pointer(curKlass); depth++)
        {
            if (TryReadMonoClassFieldCount(reader, layout, curKlass, out int fCount)
                && fCount > 0 && fCount <= 128
                && TryReadU64(reader, curKlass + (uint)layout.ClassFieldsOffset, out ulong fBase)
                && BoundedReader.Pointer(fBase))
            {
                for (int i = 0; i < fCount; i++)
                {
                    ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fp) || fp != curKlass)
                        break;
                    if (!TryReadU64(reader, fPtr, out ulong tp) || !BoundedReader.Pointer(tp))
                        continue;
                    if (!TryReadU16(reader, tp + (uint)layout.TypeAttrsOffset, out ushort attrs)
                        || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0)
                        continue;
                    if (!TryReadI8(reader, tp + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0)
                        continue;
                    if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff)
                        || fOff < MonoObjectHeaderBytes || fOff >= 0x400)
                        continue;

                    string fn = NormalizeFieldName(
                        ReadCString(reader, TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 64));
                    if (string.IsNullOrEmpty(fn)) continue;
                    string fl = fn.TrimStart('_').ToLowerInvariant();
                    if (fl.StartsWith("m_", StringComparison.Ordinal) && fl.Length > 2) fl = fl[2..];

                    byte mt = (byte)tk;
                    if (mt is MonoTypeI4 or MonoTypeU4 or MonoTypeI8 or MonoTypeU8 or MonoTypeR4)
                    {
                        bool excludedQty = false;
                        foreach (string exq in MonoItemQuantityExcludedNames)
                        {
                            if (fl == exq || fl.EndsWith(exq, StringComparison.Ordinal))
                            {
                                excludedQty = true;
                                break;
                            }
                        }
                        if (!excludedQty)
                        {
                            for (int k = 0; k < MonoItemQuantityKeywords.Length; k++)
                            {
                                string qk = MonoItemQuantityKeywords[k];
                                if (fl == qk || fl.EndsWith(qk, StringComparison.Ordinal))
                                {
                                    int p = MonoItemQuantityKeywords.Length - k + (fl == qk ? 20 : 0);
                                    if (p > qtyPrio)
                                    {
                                        qtyPrio = p;
                                        qtyOff = fOff;
                                        qtyType = mt;
                                    }
                                    break;
                                }
                            }
                        }
                        if (intIdOff < 0 && (fl == "id" || fl == "itemid" || fl == "configid" || fl == "templateid" || fl == "dataid" || fl == "cfgid"))
                        {
                            if (mt == MonoTypeI4 && TryReadI32(reader, elemPtr + (uint)fOff, out int id32) && id32 > 0)
                            {
                                intIdOff = fOff;
                                intIdVal = id32;
                                intIdIs64 = false;
                            }
                            else if (mt is MonoTypeI8 or MonoTypeU8
                                && TryReadU64(reader, elemPtr + (uint)fOff, out ulong id64)
                                && id64 > 0 && id64 <= long.MaxValue)
                            {
                                intIdOff = fOff;
                                intIdVal = (long)id64;
                                intIdIs64 = true;
                            }
                        }
                    }
                    else if (mt == MonoTypeString)
                    {
                        for (int k = 0; k < MonoItemNameKeywords.Length; k++)
                        {
                            string nk = MonoItemNameKeywords[k];
                            if (fl == nk || fl.EndsWith(nk, StringComparison.Ordinal))
                            {
                                int p = MonoItemNameKeywords.Length - k + (fl == nk ? 20 : 0);
                                if (p > namePrio
                                    && TryReadU64(reader, elemPtr + (uint)fOff, out ulong strPtr)
                                    && BoundedReader.Pointer(strPtr)
                                    && ReadMonoManagedString(reader, strPtr, 80) is { Length: > 0 } s)
                                {
                                    namePrio = p;
                                    displayName = s;
                                }
                                break;
                            }
                        }
                    }
                    else if (mt is MonoTypeClass or MonoTypeGenericInst && namePrio < 10)
                    {
                        foreach (string dk in MonoItemNestedDefKeywords)
                        {
                            if (fl == dk || fl.EndsWith(dk, StringComparison.Ordinal))
                            {
                                if (TryReadU64(reader, elemPtr + (uint)fOff, out ulong defPtr) && BoundedReader.Pointer(defPtr)
                                    && TryReadU64(reader, defPtr, out ulong defVt) && BoundedReader.Pointer(defVt)
                                    && TryReadU64(reader, defVt, out ulong defKlass) && BoundedReader.Pointer(defKlass))
                                {
                                    string? nestedName = TryReadMonoItemDisplayName(reader, layout, defPtr, defKlass, nameCatalog, out _);
                                    if (!string.IsNullOrWhiteSpace(nestedName))
                                    {
                                        displayName = nestedName;
                                        namePrio = 10;
                                    }
                                }
                                break;
                            }
                        }
                    }
                }
            }
            if (layout.ClassParentOffset < 0
                || !TryReadU64(reader, curKlass + (uint)layout.ClassParentOffset, out ulong parent)
                || !BoundedReader.Pointer(parent) || parent == curKlass)
                break;
            curKlass = parent;
        }

        if (qtyOff < 0 || qtyType == 0)
            return false;

        if (string.IsNullOrWhiteSpace(displayName) && intIdOff >= 0)
            displayName = (intIdVal is > 0 and <= int.MaxValue ? nameCatalog?.TryResolveById(fieldName, ownerClsName, (int)intIdVal) : null)
                ?? FormattableString.Invariant($"道具 #{intIdVal}");
        if (string.IsNullOrWhiteSpace(displayName))
            displayName = FormattableString.Invariant($"槽位 {slotIndex + 1}");

        ulong valAddr = elemPtr + (uint)qtyOff;
        if (!collector.SeenValueAddresses.Add(valAddr))
            return false;

        string targetType = qtyType switch
        {
            MonoTypeI4 => "Int32",
            MonoTypeU4 => "UInt32",
            MonoTypeI8 => "Int64",
            MonoTypeU8 => "UInt64",
            MonoTypeR4 => "Float32",
            _ => ""
        };
        if (targetType.Length == 0) return false;

        var guards = new List<Godot4MemoryGuard>(containerGuards.Count + 4);
        guards.AddRange(containerGuards);
        AddU64Guard(guards, elemSlotAddr, elemPtr);
        AddU64Guard(guards, elemPtr, elemVt);
        if (intIdOff >= 0)
        {
            if (intIdIs64) AddU64Guard(guards, elemPtr + (uint)intIdOff, (ulong)intIdVal);
            else AddI32Guard(guards, elemPtr + (uint)intIdOff, (int)intIdVal);
        }

        string cleanKey = SanitizeMonoInventoryKey(displayName);
        string logical = FormattableString.Invariant($"mono.inv.{ownerClsName}.{fieldName}.{slotIndex}_{cleanKey}");
        collector.Items.Add(new MonoInventoryItemSpec(
            LogicalName: logical,
            DisplayName: displayName,
            SourceDetail: $"{ownerClsName}.{fieldName}[{slotIndex}]",
            GroupLabel: "背包道具",
            TargetType: targetType,
            MonoType: qtyType,
            ValueAddress: valAddr,
            ElementAddress: elemPtr,
            SlotIndex: slotIndex,
            Guards: guards,
            EvidenceRank: 11));
        return true;
    }

    static string? TryReadMonoItemDisplayName(
        BoundedReader reader, MonoLayout layout, ulong objPtr, ulong objKlass,
        MonoParallelNameCatalog? nameCatalog, out int resolvedId)
    {
        resolvedId = 0;
        string? best = null;
        int bestPrio = -1;
        ulong cur = objKlass;
        for (int d = 0; d < 4 && BoundedReader.Pointer(cur); d++)
        {
            if (TryReadMonoClassFieldCount(reader, layout, cur, out int fCount)
                && fCount > 0 && fCount <= 96
                && TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fBase)
                && BoundedReader.Pointer(fBase))
            {
                for (int i = 0; i < fCount; i++)
                {
                    ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fp) || fp != cur) break;
                    if (!TryReadU64(reader, fPtr, out ulong tp) || !BoundedReader.Pointer(tp)) continue;
                    if (!TryReadU16(reader, tp + (uint)layout.TypeAttrsOffset, out ushort attrs)
                        || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
                    if (!TryReadI8(reader, tp + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0) continue;
                    if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff)
                        || fOff < MonoObjectHeaderBytes || fOff >= 0x400) continue;

                    string fn = NormalizeFieldName(
                        ReadCString(reader, TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 64));
                    if (string.IsNullOrEmpty(fn)) continue;
                    string fl = fn.ToLowerInvariant();
                    if ((byte)tk == MonoTypeString)
                    {
                        for (int k = 0; k < MonoItemNameKeywords.Length; k++)
                        {
                            string nk = MonoItemNameKeywords[k];
                            if (fl == nk || fl.EndsWith(nk, StringComparison.Ordinal))
                            {
                                int p = MonoItemNameKeywords.Length - k + (fl == nk ? 20 : 0);
                                if (p > bestPrio
                                    && TryReadU64(reader, objPtr + (uint)fOff, out ulong strPtr)
                                    && BoundedReader.Pointer(strPtr)
                                    && ReadMonoManagedString(reader, strPtr, 80) is { Length: > 0 } s)
                                {
                                    bestPrio = p;
                                    best = s;
                                }
                                break;
                            }
                        }
                    }
                    else if ((byte)tk == MonoTypeI4 && resolvedId == 0 && (fl == "id" || fl == "itemid"))
                    {
                        if (TryReadI32(reader, objPtr + (uint)fOff, out int idv) && idv > 0)
                            resolvedId = idv;
                    }
                }
            }
            if (layout.ClassParentOffset < 0
                || !TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong parent)
                || !BoundedReader.Pointer(parent) || parent == cur)
                break;
            cur = parent;
        }
        if (string.IsNullOrWhiteSpace(best) && resolvedId > 0)
            best = nameCatalog?.TryResolveById("items", "item", resolvedId);
        return best;
    }

    static bool TryResolveMonoListLayout(BoundedReader reader, MonoLayout layout, ulong listKlass, out int itemsOff, out int sizeOff)
    {
        itemsOff = -1;
        sizeOff = -1;
        if (!TryReadMonoClassFieldCount(reader, layout, listKlass, out int fCount)
            || fCount <= 0 || fCount > 32
            || !TryReadU64(reader, listKlass + (uint)layout.ClassFieldsOffset, out ulong fBase)
            || !BoundedReader.Pointer(fBase))
            return false;

        for (int i = 0; i < fCount; i++)
        {
            ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
            if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fp) || fp != listKlass) break;
            if (!TryReadU64(reader, fPtr, out ulong tp) || !BoundedReader.Pointer(tp)) continue;
            if (!TryReadU16(reader, tp + (uint)layout.TypeAttrsOffset, out ushort attrs)
                || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
            if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff)
                || fOff < MonoObjectHeaderBytes || fOff >= 0x80) continue;
            string? fn = ReadCString(reader, TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 32);
            if (fn == "_items") itemsOff = fOff;
            else if (fn == "_size") sizeOff = fOff;
        }
        return itemsOff >= MonoObjectHeaderBytes && sizeOff >= MonoObjectHeaderBytes;
    }

    static bool TryResolveMonoDictLayout(
        BoundedReader reader, MonoLayout layout, ulong dictKlass,
        out int entriesOff, out int countOff, out int entryStride,
        out int hashOff, out int nextOff, out int keyOff, out byte keyKind,
        out int valOff, out byte valKind)
    {
        entriesOff = -1; countOff = -1; entryStride = 0;
        hashOff = -1; nextOff = -1; keyOff = -1; keyKind = 0; valOff = -1; valKind = 0;

        if (!TryReadMonoClassFieldCount(reader, layout, dictKlass, out int fCount)
            || fCount <= 0 || fCount > 48
            || !TryReadU64(reader, dictKlass + (uint)layout.ClassFieldsOffset, out ulong fBase)
            || !BoundedReader.Pointer(fBase))
            return false;

        ulong entriesTypeData = 0;
        for (int i = 0; i < fCount; i++)
        {
            ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
            if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fp) || fp != dictKlass) break;
            if (!TryReadU64(reader, fPtr, out ulong tp) || !BoundedReader.Pointer(tp)) continue;
            if (!TryReadU16(reader, tp + (uint)layout.TypeAttrsOffset, out ushort attrs)
                || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
            if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff)
                || fOff < MonoObjectHeaderBytes || fOff >= 0x100) continue;
            string? fn = ReadCString(reader, TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 32);
            if (fn is "_entries" or "entries")
            {
                entriesOff = fOff;
                if (layout.TypeDataOffset >= 0)
                    TryReadU64(reader, tp + (uint)layout.TypeDataOffset, out entriesTypeData);
            }
            else if (fn is "_count" or "count")
            {
                countOff = fOff;
            }
        }
        if (entriesOff < MonoObjectHeaderBytes || countOff < MonoObjectHeaderBytes)
            return false;

        // Inspect Entry struct fields via entriesTypeData (if it points to Entry class or Entry[] with element_class)
        ulong entryKlass = entriesTypeData;
        if (BoundedReader.Pointer(entryKlass) && layout.ClassElementClassOffset >= 0
            && TryReadU64(reader, entryKlass + (uint)layout.ClassElementClassOffset, out ulong elemK)
            && BoundedReader.Pointer(elemK))
        {
            entryKlass = elemK;
        }
        if (!BoundedReader.Pointer(entryKlass)
            || !TryReadMonoClassFieldCount(reader, layout, entryKlass, out int efCount)
            || efCount is < 3 or > 16
            || !TryReadU64(reader, entryKlass + (uint)layout.ClassFieldsOffset, out ulong efBase)
            || !BoundedReader.Pointer(efBase))
            return false;

        int maxEnd = 0;
        for (int i = 0; i < efCount; i++)
        {
            ulong fPtr = efBase + (ulong)(i * layout.FieldStructSize);
            if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fp) || fp != entryKlass) break;
            if (!TryReadU64(reader, fPtr, out ulong tp) || !BoundedReader.Pointer(tp)) continue;
            if (!TryReadI8(reader, tp + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0) continue;
            if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int rawOff) || rawOff < MonoObjectHeaderBytes) continue;
            int relOff = rawOff - MonoObjectHeaderBytes; // ValueType field offsets include 0x10 boxed header
            string? fn = ReadCString(reader, TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 32);
            if (fn is "hashCode" or "hash") { hashOff = relOff; maxEnd = Math.Max(maxEnd, relOff + 4); }
            else if (fn == "next") { nextOff = relOff; maxEnd = Math.Max(maxEnd, relOff + 4); }
            else if (fn == "key") { keyOff = relOff; keyKind = (byte)tk; maxEnd = Math.Max(maxEnd, relOff + (keyKind is MonoTypeI4 or MonoTypeU4 ? 4 : 8)); }
            else if (fn == "value") { valOff = relOff; valKind = (byte)tk; maxEnd = Math.Max(maxEnd, relOff + (valKind is MonoTypeI8 or MonoTypeU8 ? 8 : 4)); }
        }
        if (hashOff < 0 || keyOff < 0 || valOff < 0)
            return false;
        entryStride = (maxEnd + 7) & ~7;
        return entryStride is >= 16 and <= 64;
    }

    static string? ReadMonoManagedString(BoundedReader reader, ulong strPtr, int maxChars)
    {
        if (!TryReadI32(reader, strPtr + 0x10, out int len) || len <= 0 || len > maxChars)
            return null;
        byte[]? raw = reader.Raw(strPtr + 0x14, len * 2);
        if (raw == null || raw.Length != len * 2) return null;
        string s = Encoding.Unicode.GetString(raw).Trim();
        if (s.Length == 0) return null;
        foreach (char c in s)
        {
            if (char.IsControl(c)) return null;
        }
        return s;
    }

    static string SanitizeMonoInventoryKey(string raw)
    {
        var sb = new StringBuilder(Math.Min(raw.Length, 40));
        foreach (char c in raw)
        {
            if (char.IsLetterOrDigit(c) || c == '_') sb.Append(c);
            else if (c is ' ' or '-' or '.') sb.Append('_');
            if (sb.Length >= 40) break;
        }
        return sb.Length > 0 ? sb.ToString() : "item";
    }
}
