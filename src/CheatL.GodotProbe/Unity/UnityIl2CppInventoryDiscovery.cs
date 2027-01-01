// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using CheatL.Core;
using static CheatL.GodotProbe.Unity.UnityMonoRuntimeDiscovery;

namespace CheatL.GodotProbe.Unity;

internal static partial class UnityIl2CppRuntimeDiscovery
{
    const byte MonoTypeString = 0x0E;
    const int Il2CppStringLengthOffset = 0x10;
    const int Il2CppStringCharsOffset = 0x14;
    const int MaxInventoryItems = 400;
    const int MaxInventoryElementsPerContainer = 256;
    const int MaxCatalogEntriesPerContainer = 16384;
    const int MaxNestedCatalogTables = 96;
    const int MaxNestedCatalogEntriesPerTable = 2048;

    internal sealed record SlotCountBinding(
        bool IsList,
        ulong ContainerAddress,
        ulong ItemsArrayAddress,
        int ItemsArrayLength,
        ulong SizeAddress,
        ulong VersionAddress,
        ulong TemplateElementAddress,
        ulong TemplateElementKlass,
        int IdFieldOffset,
        long ItemId,
        int DuraFieldOffset,
        byte DuraMonoType,
        IReadOnlyList<Godot4MemoryGuard> ContainerGuards,
        bool RequireZeroDura = true,
        byte IdFieldMonoType = MonoTypeI4);

    internal sealed record InventoryItemSpec(
        string LogicalName,
        string DisplayName,
        string SourceDetail,
        string GroupLabel,
        string TargetType,
        byte MonoType,
        ulong ValueAddress,
        ulong ElementAddress,
        long ItemId,
        int ConfigMaxStack,
        string QuantityKind,
        IReadOnlyList<Godot4MemoryGuard> Guards,
        SlotCountBinding? SlotCount = null,
        int EvidenceRank = 10);

    internal static Godot4TrialTarget? ReadCurrentInventory(
        BoundedReader reader, Il2CppLayout layout, InventoryItemSpec spec, string inventoryIdentity, bool canEdit)
    {
        if (spec.SlotCount is { } slot)
            return ReadCurrentSlotCountInventory(reader, layout, spec, slot, inventoryIdentity, canEdit);

        foreach (var guard in spec.Guards)
        {
            if (reader.Raw(guard.Address, guard.Bytes.Length) is not { } rawGuard
                || !rawGuard.AsSpan().SequenceEqual(guard.Bytes))
                return null;
        }
        int valueSize = spec.MonoType switch
        {
            MonoTypeI8 or MonoTypeU8 => 8,
            _ => 4
        };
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
            case MonoTypeR4:
                float fv = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(rawVal));
                if (!float.IsFinite(fv) || fv < 0f || fv > 999_999_999f) return null;
                formatted = ((int)Math.Round(fv)).ToString(CultureInfo.InvariantCulture);
                intOnly = false;
                break;
            default:
                return null;
        }

        string fp = FormattableString.Invariant($"unity:il2cpp:item:{spec.ElementAddress:X}:{spec.ValueAddress:X}:{spec.TargetType}");
        var field = new EngineAttribute(
            Name: spec.LogicalName,
            Value: formatted,
            Type: spec.TargetType,
            Label: spec.DisplayName,
            Note: $"Unity IL2CPP 活体背包条目（{spec.SourceDetail} · 托管对象链与道具 ID 守卫，零注入）",
            CanTrialWrite: canEdit,
            SourceName: spec.DisplayName,
            Group: spec.GroupLabel,
            ReferenceObjectId: $"0x{spec.ElementAddress:X}",
            EditScope: canEdit ? "源头属性" : "",
            ObservedTotalValue: spec.ConfigMaxStack > 0 ? spec.ConfigMaxStack.ToString(CultureInfo.InvariantCulture) : "",
            EvidenceRank: spec.EvidenceRank,
            WriteUnavailableReason: "",
            CanLock: canEdit)
        {
            ShowInQuickPanel = true,
            LiveLockTarget = canEdit,
            Structure = new AttributeStructure(OwnerClassToken: "il2cppbag", Topology: "inventory_item", StorageKind: spec.TargetType)
        };
        var storage = new Godot4Storage(spec.ValueAddress, rawVal, field, ContextGuards: spec.Guards);
        var target = new Godot4TrialTarget(inventoryIdentity, fp, storage, min, max, intOnly);
        string? binding = canEdit ? Godot4Trial.StorageBinding(target) : null;
        return target with { Storage = storage with { Field = field with { StorageBinding = binding } } };
    }

    static Godot4TrialTarget? ReadCurrentSlotCountInventory(
        BoundedReader reader, Il2CppLayout layout, InventoryItemSpec spec, SlotCountBinding slot,
        string inventoryIdentity, bool canEdit)
    {
        if (!TryInspectLiveSlotContainer(reader, layout, slot, out int liveSize, out int freeSlots, out var matchingIndices, out ulong liveTemplate))
            return null;
        if (matchingIndices.Count == 0 && liveTemplate == 0)
            return null;

        int liveCount = matchingIndices.Count;
        int maxSafe = liveCount + freeSlots;
        byte[] rawCount = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(rawCount, liveCount);
        ulong anchorAddr = slot.IsList ? slot.SizeAddress : slot.ItemsArrayAddress;
        string fp = FormattableString.Invariant($"unity:il2cpp:slot:{slot.ContainerAddress:X}:{slot.ItemId}:{slot.TemplateElementKlass:X}");
        var field = new EngineAttribute(
            Name: spec.LogicalName,
            Value: liveCount.ToString(CultureInfo.InvariantCulture),
            Type: "Int32",
            Label: spec.DisplayName,
            Note: $"Unity IL2CPP 非堆叠道具格数（{spec.SourceDetail} · 当前 {liveCount} 格，底层数组空余 {freeSlots} 格，上限 {maxSafe}；增删后重开或整理背包刷新显示，零注入）",
            CanTrialWrite: canEdit,
            SourceName: spec.DisplayName,
            Group: spec.GroupLabel,
            ReferenceObjectId: $"0x{slot.ContainerAddress:X}",
            EditScope: canEdit ? "背包槽位" : "",
            ObservedTotalValue: maxSafe > 0 ? maxSafe.ToString(CultureInfo.InvariantCulture) : "",
            EvidenceRank: spec.EvidenceRank,
            WriteUnavailableReason: "",
            CanLock: false)
        {
            ShowInQuickPanel = true,
            LiveLockTarget = false,
            Structure = new AttributeStructure(OwnerClassToken: "il2cppbag", Topology: "inventory_item", StorageKind: "Int32")
        };
        var storage = new Godot4Storage(anchorAddr, rawCount, field, ContextGuards: slot.ContainerGuards);
        var target = new Godot4TrialTarget(inventoryIdentity, fp, storage, 0, Math.Max(liveCount, maxSafe), true);
        string? binding = canEdit ? Godot4Trial.StorageBinding(target) : null;
        return target with { Storage = storage with { Field = field with { StorageBinding = binding } } };
    }

    internal static EngineWriteResult ExecuteSlotCountWrite(
        IMemorySource source, Il2CppLayout layout, InventoryItemSpec spec, EngineWriteRequest edit)
    {
        if (spec.SlotCount is not { } slot)
            return new(false, false, "该道具不支持槽位增删写入。");
        if (!int.TryParse(edit.NewValue?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int desired)
            || desired < 0 || desired > 999)
            return new(false, false, "请输入 0 到 999 之间的整数格数。");

        var budget = new BoundedReader(source, 4 * 1048576, 3);
        if (!TryInspectLiveSlotContainer(budget, layout, slot, out int liveSize, out int freeSlots, out var matchingIndices, out ulong liveTemplate))
            return new(false, false, "背包容器对象或底层数组守卫校验失败（可能已切场景或扩容），已拒绝写入。");

        int liveCount = matchingIndices.Count;
        if (int.TryParse(edit.ExpectedValue?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int expectedBefore)
            && expectedBefore != liveCount)
            return new(false, false, $"背包当前格数已变为 {liveCount}（与面板显示 {expectedBefore} 不一致），已取消写入。");

        if (desired == liveCount)
            return new(false, true, "目标格数与当前一致，未执行写入。");

        if (desired > liveCount)
        {
            int delta = desired - liveCount;
            if (liveTemplate == 0)
                return new(false, false, "未找到有效的模板道具对象实例，无法安全添加。");
            if (delta > freeSlots)
            {
                int maxNow = liveCount + freeSlots;
                return new(false, false,
                    $"当前背包底层数组仅剩 {freeSlots} 个空余容量槽位（当前占用 {liveSize}/{slot.ItemsArrayLength}），本次最多可直接增至 {maxNow} 件；如需更多，请先在游戏内再拾取 1 件道具触发数组扩容。");
            }

            if (slot.IsList)
            {
                // Verify target tail slots are clean null pointers before writing.
                byte[]? tailRaw = budget.Raw(slot.ItemsArrayAddress + ManagedArrayDataOffset + (ulong)(liveSize * 8), delta * 8);
                if (tailRaw == null)
                    return new(false, false, "无法核对底层数组尾槽，已取消写入。");
                for (int k = 0; k < delta; k++)
                {
                    if (BinaryPrimitives.ReadUInt64LittleEndian(tailRaw.AsSpan(k * 8, 8)) != 0)
                        return new(false, false, "底层数组尾槽非空，为防破坏游戏内存已拒绝写入。");
                }
                byte[] ptrBytes = new byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(ptrBytes, liveTemplate);
                for (int k = 0; k < delta; k++)
                {
                    ulong dstSlot = slot.ItemsArrayAddress + ManagedArrayDataOffset + (ulong)((liveSize + k) * 8);
                    if (!source.Write(dstSlot, ptrBytes))
                        return new(false, false, "写入背包数组槽位失败，已中止。");
                }
                byte[] newSizeBytes = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(newSizeBytes, liveSize + delta);
                if (!source.Write(slot.SizeAddress, newSizeBytes))
                    return new(false, false, "更新背包列表长度失败。");
                IncrementListVersion(source, budget, slot.VersionAddress);
            }
            else
            {
                byte[]? allRaw = budget.Raw(slot.ItemsArrayAddress + ManagedArrayDataOffset, slot.ItemsArrayLength * 8);
                if (allRaw == null)
                    return new(false, false, "无法核对固定背包数组槽位，已取消写入。");
                var emptySlots = new List<int>(delta);
                for (int i = 0; i < slot.ItemsArrayLength && emptySlots.Count < delta; i++)
                {
                    if (BinaryPrimitives.ReadUInt64LittleEndian(allRaw.AsSpan(i * 8, 8)) == 0)
                        emptySlots.Add(i);
                }
                if (emptySlots.Count < delta)
                    return new(false, false, $"固定背包数组仅剩 {emptySlots.Count} 个空格，无法添加 {delta} 件。");
                byte[] ptrBytes = new byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(ptrBytes, liveTemplate);
                foreach (int idx in emptySlots)
                {
                    if (!source.Write(slot.ItemsArrayAddress + ManagedArrayDataOffset + (ulong)(idx * 8), ptrBytes))
                        return new(false, false, "写入固定背包数组空槽失败。");
                }
            }
        }
        else
        {
            int delta = liveCount - desired;
            if (slot.IsList)
            {
                byte[]? rawPtrs = budget.Raw(slot.ItemsArrayAddress + ManagedArrayDataOffset, liveSize * 8);
                if (rawPtrs == null)
                    return new(false, false, "无法读取背包指针数组，已取消移除。");
                var ptrs = new List<ulong>(liveSize);
                for (int i = 0; i < liveSize; i++)
                    ptrs.Add(BinaryPrimitives.ReadUInt64LittleEndian(rawPtrs.AsSpan(i * 8, 8)));

                for (int k = 0; k < delta; k++)
                {
                    int removeIdx = matchingIndices[matchingIndices.Count - 1 - k];
                    if (removeIdx < 0 || removeIdx >= ptrs.Count)
                        return new(false, false, "待移除槽位索引越界，已取消写入。");
                    ptrs.RemoveAt(removeIdx);
                }
                byte[] zero8 = new byte[8];
                byte[] ptrBuf = new byte[8];
                for (int i = 0; i < ptrs.Count; i++)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(ptrBuf, ptrs[i]);
                    if (!source.Write(slot.ItemsArrayAddress + ManagedArrayDataOffset + (ulong)(i * 8), ptrBuf))
                        return new(false, false, "重排背包数组槽位失败。");
                }
                for (int i = ptrs.Count; i < liveSize; i++)
                {
                    if (!source.Write(slot.ItemsArrayAddress + ManagedArrayDataOffset + (ulong)(i * 8), zero8))
                        return new(false, false, "清理背包数组尾槽失败。");
                }
                byte[] newSizeBytes = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(newSizeBytes, ptrs.Count);
                if (!source.Write(slot.SizeAddress, newSizeBytes))
                    return new(false, false, "更新背包列表长度失败。");
                IncrementListVersion(source, budget, slot.VersionAddress);
            }
            else
            {
                byte[] zero8 = new byte[8];
                for (int k = 0; k < delta; k++)
                {
                    int removeIdx = matchingIndices[matchingIndices.Count - 1 - k];
                    if (!source.Write(slot.ItemsArrayAddress + ManagedArrayDataOffset + (ulong)(removeIdx * 8), zero8))
                        return new(false, false, "清理固定背包数组槽位失败。");
                }
            }
        }

        // Read-back verification
        var verifyBudget = new BoundedReader(source, 4 * 1048576, 3);
        if (!TryInspectLiveSlotContainer(verifyBudget, layout, slot, out _, out _, out var afterIndices, out _))
            return new(true, false, "写入后容器回读校验失败，请检查游戏背包。");
        bool matched = afterIndices.Count == desired;
        return new(true, matched, matched
            ? $"已安全更新非堆叠道具格数：{liveCount} → {afterIndices.Count}（已回读核验；游戏内重开或整理背包即可刷新显示）"
            : $"写入后回读格数为 {afterIndices.Count}（目标 {desired}），请检查游戏内状态。");
    }

    static void IncrementListVersion(IMemorySource source, BoundedReader reader, ulong versionAddress)
    {
        if (versionAddress == 0) return;
        if (TryReadI32(reader, versionAddress, out int ver))
        {
            byte[] next = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(next, unchecked(ver + 1));
            source.Write(versionAddress, next);
        }
    }

    static bool TryInspectLiveSlotContainer(
        BoundedReader reader, Il2CppLayout layout, SlotCountBinding slot,
        out int liveSize, out int freeSlots, out List<int> matchingIndices, out ulong liveTemplate)
    {
        liveSize = 0;
        freeSlots = 0;
        matchingIndices = [];
        liveTemplate = 0;

        foreach (var guard in slot.ContainerGuards)
        {
            if (reader.Raw(guard.Address, guard.Bytes.Length) is not { } rawGuard
                || !rawGuard.AsSpan().SequenceEqual(guard.Bytes))
                return false;
        }
        if (!TryReadU64(reader, slot.ItemsArrayAddress + ManagedArrayLengthOffset, out ulong arrLen)
            || (int)arrLen != slot.ItemsArrayLength || arrLen == 0 || arrLen > 16384)
            return false;

        int scanCount;
        if (slot.IsList)
        {
            if (!TryReadI32(reader, slot.SizeAddress, out liveSize) || liveSize < 0 || liveSize > slot.ItemsArrayLength)
                return false;
            scanCount = liveSize;
            freeSlots = slot.ItemsArrayLength - liveSize;
        }
        else
        {
            scanCount = slot.ItemsArrayLength;
        }

        byte[]? rawPtrs = scanCount > 0 ? reader.Raw(slot.ItemsArrayAddress + ManagedArrayDataOffset, scanCount * 8) : [];
        if (rawPtrs == null) return false;

        int nonNullCount = 0;
        for (int i = 0; i < scanCount; i++)
        {
            ulong elemPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawPtrs.AsSpan(i * 8, 8));
            if (!BoundedReader.Pointer(elemPtr))
            {
                if (!slot.IsList) freeSlots++;
                continue;
            }
            nonNullCount++;
            if (!TryReadU64(reader, elemPtr + (uint)layout.ObjectClassOffset, out ulong klass)
                || klass != slot.TemplateElementKlass)
                continue;
            if (slot.IdFieldOffset >= 0)
            {
                if (!TryReadItemIdScalar(reader, elemPtr + (uint)slot.IdFieldOffset, slot.IdFieldMonoType, out long id) || id != slot.ItemId)
                    continue;
            }
            else if (elemPtr != slot.TemplateElementAddress)
            {
                continue;
            }
            if (slot.RequireZeroDura && !IsZeroScalarAt(reader, elemPtr + (uint)slot.DuraFieldOffset, slot.DuraMonoType))
                continue;
            matchingIndices.Add(i);
            if (liveTemplate == 0) liveTemplate = elemPtr;
        }
        if (!slot.IsList) liveSize = nonNullCount;
        if (liveTemplate == 0 && TryReadU64(reader, slot.TemplateElementAddress + (uint)layout.ObjectClassOffset, out ulong tk)
            && tk == slot.TemplateElementKlass)
        {
            if (slot.IdFieldOffset < 0 || (TryReadItemIdScalar(reader, slot.TemplateElementAddress + (uint)slot.IdFieldOffset, slot.IdFieldMonoType, out long tid) && tid == slot.ItemId))
                liveTemplate = slot.TemplateElementAddress;
        }
        return true;
    }

    static bool TryReadItemIdScalar(BoundedReader reader, ulong addr, byte monoType, out long id)
    {
        id = 0;
        if (monoType is MonoTypeI8 or MonoTypeU8)
        {
            if (!TryReadU64(reader, addr, out ulong u) || u == 0 || u > long.MaxValue) return false;
            id = (long)u;
            return true;
        }
        if (TryReadI32(reader, addr, out int i) && i > 0)
        {
            id = i;
            return true;
        }
        return false;
    }

    static bool IsZeroScalarAt(BoundedReader reader, ulong addr, byte monoType)
    {
        return monoType switch
        {
            MonoTypeI4 or MonoTypeU4 => TryReadI32(reader, addr, out int v) && v == 0,
            MonoTypeI8 or MonoTypeU8 => TryReadU64(reader, addr, out ulong u) && u == 0,
            MonoTypeR4 => TryReadI32(reader, addr, out int bits) && BitConverter.Int32BitsToSingle(bits) == 0f,
            _ => false
        };
    }

    internal sealed class Il2CppInventoryCollector(BoundedReader reader, Il2CppLayout layout)
    {
        sealed record ContainerContext(
            bool IsList,
            ulong ContainerAddress,
            ulong ItemsArrayAddress,
            int ItemsArrayLength,
            ulong SizeAddress,
            ulong VersionAddress,
            IReadOnlyList<Godot4MemoryGuard> ContainerGuards);

        sealed record RawItem(
            string OwnerClass,
            string CollectionField,
            string ElemClass,
            string QuantityField,
            string QuantityKind,
            int SlotIndex,
            long ItemId,
            int MaxStack,
            string? DirectName,
            byte MonoType,
            string TargetType,
            ulong ValueAddress,
            ulong ElementAddress,
            IReadOnlyList<Godot4MemoryGuard> Guards,
            SlotCountBinding? SlotCount = null);

        sealed record ClassSchema(
            string ClassName,
            (string Name, byte Tk, int Offset)? QuantityField,
            string QuantityKind,
            (string Name, byte Tk, int Offset)? IdField,
            (string Name, int Offset)? MaxStackField,
            (string Name, int Offset)? DirectNameField,
            (string Name, int Offset)? ConfigRefField,
            (string Name, int Offset)? SlotWrapperField);

        sealed record JObjectLayout(
            int PropertiesOffset,
            int CollectionItemsOffset,
            int ListItemsOffset,
            int ListSizeOffset,
            int PropNameOffset,
            int PropContentOffset,
            int PropListTokenOffset,
            int JValueTypeOffset,
            int JValueValueOffset);

        readonly Dictionary<ulong, ClassSchema?> schemaCache = new();
        readonly Dictionary<ulong, (int IdOffset, byte IdTk, int NameOffset, int MaxStackOffset, string ClassName)?> catalogSchemaCache = new();
        readonly Dictionary<ulong, JObjectLayout?> jObjectLayoutCache = new();
        readonly List<RawItem> items = [];
        readonly HashSet<ulong> seenContainers = [];
        readonly HashSet<ulong> seenValueAddresses = [];
        readonly HashSet<(ulong Container, ulong Klass, long ItemId, string NameKey)> seenSlotGroups = [];
        readonly HashSet<ulong> seenCatalogContainers = [];
        readonly List<(string CatalogClass, int Priority, Dictionary<long, string> Names)> nameCatalogs = [];
        readonly List<(ulong CountAddress, int Count)> watchedContainerCounts = [];
        int totalNestedCatalogEntries;
        public IReadOnlyList<(ulong CountAddress, int Count)> WatchedContainerCounts => watchedContainerCounts;

        public void ConsiderList(
            string ownerCls, string parentCls, string fieldName,
            ulong listSlotAddr, ulong listPtr, ulong listKlass,
            IReadOnlyList<Godot4MemoryGuard> ownerGuards,
            bool catalogOnly = false)
        {
            bool isInv = !catalogOnly && items.Count < MaxInventoryItems && IsInventoryCollectionField(fieldName, ownerCls, parentCls);
            bool isCat = nameCatalogs.Count < 32 && IsLikelyNameCatalogField(fieldName, ownerCls, parentCls);
            if (!isInv && !isCat) return;
            if (!TryFindIl2CppInstanceFieldOffsets(reader, layout, listKlass, out int itemsOff, out int sizeOff,
                    "_items", "items", MonoTypeSzArray, "_size", "size"))
                return;
            if (!TryReadI32(reader, listPtr + (uint)sizeOff, out int size) || size <= 0)
                return;
            if (!TryReadU64(reader, listPtr + (uint)itemsOff, out ulong arrPtr) || !BoundedReader.Pointer(arrPtr))
                return;
            if (!TryReadU64(reader, arrPtr + (uint)layout.ObjectClassOffset, out ulong arrKlass) || !BoundedReader.Pointer(arrKlass))
                return;
            bool isPtrArr = IsObjectPointerArray(arrKlass);
            ulong structElemKlass = 0;
            int structElemStride = 0;
            if (!isPtrArr && (!isInv || !TryResolveInlineValueTypeArray(arrKlass, out structElemKlass, out structElemStride)))
                return;
            if (!TryReadU64(reader, arrPtr + ManagedArrayLengthOffset, out ulong arrLen) || arrLen < (ulong)size || arrLen > 16384)
                return;

            if (isInv && size <= MaxInventoryElementsPerContainer && seenContainers.Add(listPtr))
            {
                if (watchedContainerCounts.Count < 32)
                    watchedContainerCounts.Add((listPtr + (uint)sizeOff, size));
                int versionOff = TryFindOptionalIntFieldOffset(reader, layout, listKlass, "_version", "version");
                var baseGuards = new List<Godot4MemoryGuard>(ownerGuards.Count + 5);
                baseGuards.AddRange(ownerGuards);
                AddU64Guard(baseGuards, listSlotAddr, listPtr);
                AddU64Guard(baseGuards, listPtr + (uint)layout.ObjectClassOffset, listKlass);
                AddU64Guard(baseGuards, listPtr + (uint)itemsOff, arrPtr);
                AddU64Guard(baseGuards, arrPtr + (uint)layout.ObjectClassOffset, arrKlass);
                if (isPtrArr)
                {
                    var ctx = new ContainerContext(
                        IsList: true,
                        ContainerAddress: listPtr,
                        ItemsArrayAddress: arrPtr,
                        ItemsArrayLength: (int)arrLen,
                        SizeAddress: listPtr + (uint)sizeOff,
                        VersionAddress: versionOff >= 0 ? listPtr + (uint)versionOff : 0,
                        ContainerGuards: baseGuards);
                    ScanPointerArrayForInventory(ownerCls, fieldName, arrPtr, size, baseGuards, ctx);
                }
                else
                {
                    AddU64Guard(baseGuards, arrPtr + ManagedArrayLengthOffset, arrLen);
                    ScanInlineStructArrayForInventory(ownerCls, fieldName, arrPtr, size, structElemKlass, structElemStride, baseGuards);
                }
            }
            if (isPtrArr && isCat && size <= MaxCatalogEntriesPerContainer && seenCatalogContainers.Add(listPtr))
            {
                ScanPointerArrayForCatalog(arrPtr, size);
            }
        }

        public void ConsiderArray(
            string ownerCls, string parentCls, string fieldName,
            ulong arrSlotAddr,
            IReadOnlyList<Godot4MemoryGuard> ownerGuards)
        {
            bool isInv = items.Count < MaxInventoryItems && IsInventoryCollectionField(fieldName, ownerCls, parentCls);
            bool isCat = nameCatalogs.Count < 32 && IsLikelyNameCatalogField(fieldName, ownerCls, parentCls);
            if (!isInv && !isCat) return;
            if (!TryReadU64(reader, arrSlotAddr, out ulong arrPtr) || !BoundedReader.Pointer(arrPtr))
                return;
            if (!TryReadU64(reader, arrPtr + (uint)layout.ObjectClassOffset, out ulong arrKlass) || !BoundedReader.Pointer(arrKlass))
                return;
            bool isPtrArr = IsObjectPointerArray(arrKlass);
            ulong structElemKlass = 0;
            int structElemStride = 0;
            if (!isPtrArr && (!isInv || !TryResolveInlineValueTypeArray(arrKlass, out structElemKlass, out structElemStride)))
                return;
            if (!TryReadU64(reader, arrPtr + ManagedArrayLengthOffset, out ulong arrLen) || arrLen == 0 || arrLen > 16384)
                return;

            if (isInv && arrLen <= MaxInventoryElementsPerContainer && seenContainers.Add(arrPtr))
            {
                var baseGuards = new List<Godot4MemoryGuard>(ownerGuards.Count + 3);
                baseGuards.AddRange(ownerGuards);
                AddU64Guard(baseGuards, arrSlotAddr, arrPtr);
                AddU64Guard(baseGuards, arrPtr + (uint)layout.ObjectClassOffset, arrKlass);
                if (isPtrArr)
                {
                    var ctx = new ContainerContext(
                        IsList: false,
                        ContainerAddress: arrPtr,
                        ItemsArrayAddress: arrPtr,
                        ItemsArrayLength: (int)arrLen,
                        SizeAddress: 0,
                        VersionAddress: 0,
                        ContainerGuards: baseGuards);
                    ScanPointerArrayForInventory(ownerCls, fieldName, arrPtr, (int)arrLen, baseGuards, ctx);
                }
                else
                {
                    AddU64Guard(baseGuards, arrPtr + ManagedArrayLengthOffset, arrLen);
                    ScanInlineStructArrayForInventory(ownerCls, fieldName, arrPtr, (int)arrLen, structElemKlass, structElemStride, baseGuards);
                }
            }
            if (isPtrArr && isCat && arrLen <= MaxCatalogEntriesPerContainer && seenCatalogContainers.Add(arrPtr))
            {
                ScanPointerArrayForCatalog(arrPtr, (int)arrLen);
            }
        }

        public bool ConsiderDictionary(
            string ownerCls, string parentCls, string fieldName,
            ulong dictSlotAddr, ulong dictPtr, ulong dictKlass,
            IReadOnlyList<Godot4MemoryGuard> ownerGuards,
            bool catalogOnly = false)
        {
            bool isInv = !catalogOnly && items.Count < MaxInventoryItems && IsInventoryCollectionField(fieldName, ownerCls, parentCls);
            bool isCat = nameCatalogs.Count < 32 && IsLikelyNameCatalogField(fieldName, ownerCls, parentCls);
            if (!isInv && !isCat) return false;
            if (layout.ClassElementClassOffset < 0) return false;
            if (!TryFindIl2CppInstanceFieldOffsets(reader, layout, dictKlass, out int entriesOff, out int countOff,
                    "_entries", "entries", MonoTypeSzArray, "_count", "count"))
                return false;
            if (!TryReadI32(reader, dictPtr + (uint)countOff, out int count) || count <= 0 || count > 16384)
                return false;
            if (!TryReadU64(reader, dictPtr + (uint)entriesOff, out ulong entriesPtr) || !BoundedReader.Pointer(entriesPtr))
                return false;
            if (!TryReadU64(reader, entriesPtr + (uint)layout.ObjectClassOffset, out ulong entriesKlass) || !BoundedReader.Pointer(entriesKlass))
                return false;
            if (!TryReadU64(reader, entriesPtr + ManagedArrayLengthOffset, out ulong entriesLen)
                || entriesLen < (ulong)count || entriesLen > 16384)
                return false;
            if (!TryReadDictionaryRefValueLayout(entriesKlass, out int hashOff, out bool hashUnsigned,
                    out int keyOff, out byte keyTk, out int valOff, out int entryStride))
            {
                if (!isInv || count > MaxInventoryElementsPerContainer || !seenContainers.Add(dictPtr))
                    return false;
                return TryCollectObjectKeyCountInventoryDictionary(
                    ownerCls, fieldName, dictSlotAddr, dictPtr, dictKlass,
                    entriesOff, countOff, count, entriesPtr, entriesKlass, entriesLen, ownerGuards);
            }

            int invScanLimit = Math.Min((int)entriesLen, MaxInventoryElementsPerContainer);
            int catScanLimit = Math.Min((int)entriesLen, MaxCatalogEntriesPerContainer);
            int readLimit = isCat ? catScanLimit : invScanLimit;
            byte[]? rawEntries = reader.Raw(entriesPtr + ManagedArrayDataOffset, readLimit * entryStride);
            if (rawEntries == null) return false;

            if (isInv && count <= MaxInventoryElementsPerContainer && seenContainers.Add(dictPtr))
            {
                if (watchedContainerCounts.Count < 32)
                    watchedContainerCounts.Add((dictPtr + (uint)countOff, count));
                var baseGuards = new List<Godot4MemoryGuard>(ownerGuards.Count + 4);
                baseGuards.AddRange(ownerGuards);
                AddU64Guard(baseGuards, dictSlotAddr, dictPtr);
                AddU64Guard(baseGuards, dictPtr + (uint)layout.ObjectClassOffset, dictKlass);
                AddU64Guard(baseGuards, dictPtr + (uint)entriesOff, entriesPtr);
                AddU64Guard(baseGuards, entriesPtr + (uint)layout.ObjectClassOffset, entriesKlass);

                int collected = 0;
                for (int i = 0; i < invScanLimit && collected < count && items.Count < MaxInventoryItems; i++)
                {
                    int rowOff = i * entryStride;
                    int hc = BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(rowOff + hashOff, 4));
                    if (hashUnsigned ? hc == 0 : hc < 0) continue;
                    ulong valPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(rowOff + valOff, 8));
                    if (!BoundedReader.Pointer(valPtr)) continue;
                    long keyHint = ReadDictionaryIntegerKey(rawEntries, rowOff, keyOff, keyTk);
                    ulong elemSlotAddr = entriesPtr + ManagedArrayDataOffset + (ulong)(rowOff + valOff);
                    TryInspectElementForInventory(ownerCls, fieldName, i, keyHint, elemSlotAddr, valPtr, baseGuards, containerCtx: null);
                    collected++;
                }
            }

            if (isCat && count <= MaxCatalogEntriesPerContainer && seenCatalogContainers.Add(dictPtr))
            {
                ScanCatalogEntriesBuffer(rawEntries, catScanLimit, entryStride, hashOff, hashUnsigned, keyOff, keyTk, valOff, count, ownerCls, defaultPriority: 0, allowNestedDict: true);
            }
            return false;
        }

        static long ReadDictionaryIntegerKey(byte[] rawEntries, int rowOff, int keyOff, byte keyTk)
        {
            if (keyOff < 0) return 0;
            if (keyTk is MonoTypeI8 or MonoTypeU8 && rowOff + keyOff + 8 <= rawEntries.Length)
            {
                ulong u = BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(rowOff + keyOff, 8));
                return u > 0 && u <= long.MaxValue ? (long)u : 0;
            }
            if (keyTk is MonoTypeI4 or MonoTypeU4 or MonoTypeValueType && rowOff + keyOff + 4 <= rawEntries.Length)
            {
                int iv = BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(rowOff + keyOff, 4));
                return iv > 0 ? iv : 0;
            }
            return 0;
        }

        void ScanCatalogEntriesBuffer(
            byte[] rawEntries, int scanLimit, int entryStride, int hashOff, bool hashUnsigned,
            int keyOff, byte keyTk, int valOff, int count,
            string fallbackCatalogClass, int defaultPriority, bool allowNestedDict)
        {
            Dictionary<long, string>? names = null;
            string? catClsName = null;
            int catPriority = defaultPriority;
            int visited = 0;
            int nestedTablesScanned = 0;
            for (int i = 0; i < scanLimit && visited < count; i++)
            {
                int rowOff = i * entryStride;
                int hc = BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(rowOff + hashOff, 4));
                if (hashUnsigned ? hc == 0 : hc < 0) continue;
                ulong valPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(rowOff + valOff, 8));
                if (!BoundedReader.Pointer(valPtr)) continue;
                visited++;

                if (allowNestedDict && nestedTablesScanned < MaxNestedCatalogTables && totalNestedCatalogEntries < 8192
                    && TryReadU64(reader, valPtr + (uint)layout.ObjectClassOffset, out ulong valKlass)
                    && BoundedReader.Pointer(valKlass))
                {
                    string? vCls = ReadCString(reader, TryReadU64(reader, valKlass + (uint)layout.ClassNameOffset, out ulong vcn) ? vcn : 0, 96);
                    string vNs = ReadCString(reader, TryReadU64(reader, valKlass + (uint)layout.ClassNamespaceOffset, out ulong vcns) ? vcns : 0, 96) ?? "";
                    if (IsGenericDictionaryClass(vCls, vNs))
                    {
                        nestedTablesScanned++;
                        string tableKey = keyOff >= 0 && keyTk == MonoTypeString && rowOff + keyOff + 8 <= rawEntries.Length
                            ? (ReadIl2CppString(reader, BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(rowOff + keyOff, 8))) ?? "")
                            : "";
                        if (!IsSkippedNestedCatalogTable(tableKey))
                            ScanNestedCatalogDictionary(valPtr, valKlass, tableKey.Length > 0 ? tableKey : fallbackCatalogClass);
                        continue;
                    }
                }

                if (!TryExtractCatalogEntry(valPtr, out long id, out string? nm, out string? clsName))
                {
                    if (visited >= 3 && names == null && nestedTablesScanned == 0) break;
                    continue;
                }
                if (id <= 0)
                    id = ReadDictionaryIntegerKey(rawEntries, rowOff, keyOff, keyTk);
                if (id <= 0 || string.IsNullOrEmpty(nm)) continue;
                names ??= new Dictionary<long, string>();
                catClsName ??= clsName;
                catPriority = Math.Max(catPriority, ScoreCatalogClass(clsName ?? fallbackCatalogClass));
                names.TryAdd(id, nm);
            }
            if (names is { Count: >= 2 })
                nameCatalogs.Add((catClsName ?? fallbackCatalogClass, catPriority, names));
        }

        void ScanNestedCatalogDictionary(ulong dictPtr, ulong dictKlass, string tableName)
        {
            if (nameCatalogs.Count >= 64 || !seenCatalogContainers.Add(dictPtr)) return;
            if (!TryFindIl2CppInstanceFieldOffsets(reader, layout, dictKlass, out int entriesOff, out int countOff,
                    "_entries", "entries", MonoTypeSzArray, "_count", "count"))
                return;
            if (!TryReadI32(reader, dictPtr + (uint)countOff, out int count) || count < 2 || count > MaxNestedCatalogEntriesPerTable)
                return;
            if (!TryReadU64(reader, dictPtr + (uint)entriesOff, out ulong entriesPtr) || !BoundedReader.Pointer(entriesPtr))
                return;
            if (!TryReadU64(reader, entriesPtr + (uint)layout.ObjectClassOffset, out ulong entriesKlass) || !BoundedReader.Pointer(entriesKlass))
                return;
            if (!TryReadU64(reader, entriesPtr + ManagedArrayLengthOffset, out ulong entriesLen)
                || entriesLen < (ulong)count || entriesLen > 16384)
                return;
            if (!TryReadDictionaryRefValueLayout(entriesKlass, out int hashOff, out bool hashUnsigned,
                    out int keyOff, out byte keyTk, out int valOff, out int entryStride))
                return;
            int limit = Math.Min((int)entriesLen, MaxNestedCatalogEntriesPerTable);
            byte[]? rawEntries = reader.Raw(entriesPtr + ManagedArrayDataOffset, limit * entryStride);
            if (rawEntries == null) return;
            int beforeCount = nameCatalogs.Count;
            ScanCatalogEntriesBuffer(rawEntries, limit, entryStride, hashOff, hashUnsigned, keyOff, keyTk, valOff, count,
                tableName, ScoreCatalogClass(tableName), allowNestedDict: false);
            if (nameCatalogs.Count > beforeCount)
                totalNestedCatalogEntries += nameCatalogs[^1].Names.Count;
        }

        static bool IsSkippedNestedCatalogTable(string tableKey)
        {
            if (string.IsNullOrWhiteSpace(tableKey)) return false;
            string low = tableKey.ToLowerInvariant();
            if (low.Contains("material") || low.Contains("charm") || low.Contains("item") || low.Contains("prop")
                || low.Contains("rare") || low.Contains("treasure") || low.Contains("book") || low.Contains("scroll")
                || low.Contains("lure") || low.Contains("equip") || low.Contains("weapon") || low.Contains("armor")
                || low.Contains("consumable") || low.Contains("potion") || low.Contains("food") || low.Contains("cuisine")
                || low.Contains("goods") || low.Contains("relic") || low.Contains("card") || low.Contains("egg")
                || low.Contains("ornament") || low.Contains("recipe"))
                return false;
            return low.Contains("dialog") || low.Contains("language") || low.Contains("lang") || low.Contains("task")
                || low.Contains("quest") || low.Contains("npc") || low.Contains("achieve") || low.Contains("guide")
                || low.Contains("tip") || low.Contains("drop") || low.Contains("battle") || low.Contains("map")
                || low.Contains("portal") || low.Contains("bgm") || low.Contains("sound") || low.Contains("audio")
                || low.Contains("effect") || low.Contains("anim") || low.Contains("pool") || low.Contains("ground")
                || low.Contains("prefab") || low.Contains("sprite") || low.Contains("projectile") || low.Contains("buff")
                || low.Contains("ability") || low.Contains("skill") || low.Contains("monster") || low.Contains("shop")
                || low.Contains("trade") || low.Contains("sname") || low.Contains("nameconfig") || low.Contains("building");
        }

        bool TryCollectObjectKeyCountInventoryDictionary(
            string ownerCls, string fieldName,
            ulong dictSlotAddr, ulong dictPtr, ulong dictKlass,
            int entriesOff, int countOff, int count, ulong entriesPtr, ulong entriesKlass, ulong entriesLen,
            IReadOnlyList<Godot4MemoryGuard> ownerGuards)
        {
            if (!TryReadRefKeyPrimitiveValDictLayout(reader, layout, entriesKlass,
                    out int hashOff, out bool hashUnsigned, out int keyOff, out bool keyIsString,
                    out int valOff, out byte valMonoType, out var valScalar, out int stride))
                return false;
            if (valMonoType is not (MonoTypeI4 or MonoTypeU4 or MonoTypeI8))
                return false;

            int readLimit = Math.Min((int)entriesLen, MaxInventoryElementsPerContainer);
            byte[]? rawEntries = reader.Raw(entriesPtr + ManagedArrayDataOffset, readLimit * stride);
            if (rawEntries == null) return false;

            var dictGuards = new List<Godot4MemoryGuard>(ownerGuards.Count + 5);
            dictGuards.AddRange(ownerGuards);
            AddU64Guard(dictGuards, dictSlotAddr, dictPtr);
            AddU64Guard(dictGuards, dictPtr + (uint)layout.ObjectClassOffset, dictKlass);
            AddU64Guard(dictGuards, dictPtr + (uint)entriesOff, entriesPtr);
            AddU64Guard(dictGuards, entriesPtr + (uint)layout.ObjectClassOffset, entriesKlass);
            AddU64Guard(dictGuards, entriesPtr + ManagedArrayLengthOffset, entriesLen);
            if (watchedContainerCounts.Count < 32)
                watchedContainerCounts.Add((dictPtr + (uint)countOff, count));

            string cleanField = CleanBackingFieldName(fieldName);
            int startCount = items.Count;
            int emitted = 0;
            int positiveEmitted = 0;
            for (int i = 0; i < readLimit && items.Count < MaxInventoryItems; i++)
            {
                int rowOff = i * stride;
                int hc = BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(rowOff + hashOff, 4));
                if (hashUnsigned ? hc == 0 : hc < 0) continue;
                ulong keyPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(rowOff + keyOff, 8));
                if (!BoundedReader.Pointer(keyPtr)) continue;

                long qty = valMonoType switch
                {
                    MonoTypeI4 => BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(rowOff + valOff, 4)),
                    MonoTypeU4 => BinaryPrimitives.ReadUInt32LittleEndian(rawEntries.AsSpan(rowOff + valOff, 4)),
                    MonoTypeI8 => BinaryPrimitives.ReadInt64LittleEndian(rawEntries.AsSpan(rowOff + valOff, 8)),
                    _ => -1
                };
                if (qty < 0 || qty > 999_999_999) continue;

                ulong keyClass = 0, cachedSlot = 0, nativeKey = 0;
                if (!keyIsString && (!TryReadU64(reader, keyPtr + (uint)layout.ObjectClassOffset, out keyClass)
                    || !BoundedReader.Pointer(keyClass)
                    || !TryCheckUnityObjectLiveness(reader, layout, keyPtr, keyClass, out cachedSlot, out nativeKey)))
                    continue;
                string? rawKey = keyIsString
                    ? ReadIl2CppString(reader, keyPtr)
                    : (TryExtractStatKeyName(reader, layout, keyPtr, depth: 0) ?? TryReadUnityObjectNativeName(reader, layout, keyPtr));
                if (string.IsNullOrWhiteSpace(rawKey)) continue;
                string cleanKey = NormalizeResourceKeyName(rawKey);
                if (string.IsNullOrEmpty(cleanKey)) continue;

                ulong entryBase = entriesPtr + ManagedArrayDataOffset + (ulong)rowOff;
                ulong valAddr = entryBase + (uint)valOff;
                if (!seenValueAddresses.Add(valAddr)) continue;

                var entryGuards = new List<Godot4MemoryGuard>(dictGuards.Count + 4);
                entryGuards.AddRange(dictGuards);
                AddU64Guard(entryGuards, entryBase + (uint)keyOff, keyPtr);
                AddI32Guard(entryGuards, entryBase + (uint)hashOff, hc);
                if (!keyIsString) AddU64Guard(entryGuards, keyPtr + (uint)layout.ObjectClassOffset, keyClass);
                if (cachedSlot != 0) AddU64Guard(entryGuards, cachedSlot, nativeKey);

                items.Add(new RawItem(
                    ownerCls, cleanField, cleanKey, "count", "数量",
                    i, 0, 0, cleanKey,
                    valMonoType, valScalar.TargetType, valAddr, entryBase,
                    entryGuards, SlotCount: null));
                emitted++;
                if (qty > 0) positiveEmitted++;
            }
            if (emitted >= 8 && positiveEmitted == 0)
            {
                items.RemoveRange(startCount, items.Count - startCount);
                return false;
            }
            return emitted > 0;
        }

        public (IReadOnlyList<InventoryItemSpec> Specs, IReadOnlyList<Godot4TrialTarget> Targets) BuildTargets(
            string inventoryIdentity, bool canEdit)
        {
            if (items.Count == 0) return ([], []);
            var orderedCatalogs = nameCatalogs.OrderByDescending(static c => c.Priority).ToArray();
            var specs = new List<InventoryItemSpec>(items.Count);
            var targets = new List<Godot4TrialTarget>(items.Count);
            var usedNames = new HashSet<string>(StringComparer.Ordinal);

            // Sort cross-game inventory containers so active player bag always ranks ahead of hotbar/equip/storage/warehouse,
            // and keep each item's slot-count row immediately before its durability row.
            var firstItemOrder = new Dictionary<(string Collection, long ItemId), int>();
            for (int idx = 0; idx < items.Count; idx++)
            {
                if (items[idx].ItemId > 0)
                    firstItemOrder.TryAdd((items[idx].CollectionField, items[idx].ItemId), idx);
            }
            var orderedItems = items
                .Select((raw, idx) => (Raw: raw, Index: idx))
                .OrderBy(x => ContainerPriority(x.Raw.CollectionField))
                .ThenBy(x => x.Raw.ItemId > 0 && firstItemOrder.TryGetValue((x.Raw.CollectionField, x.Raw.ItemId), out int firstIdx) ? firstIdx : x.Index)
                .ThenBy(x => x.Raw.SlotCount != null ? 0 : 1)
                .ThenBy(x => x.Index)
                .Select(x => x.Raw)
                .ToArray();

            var duplicateDirectNameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in orderedItems)
            {
                if (!string.IsNullOrEmpty(raw.DirectName))
                {
                    string key = $"{raw.CollectionField}\0{raw.DirectName}";
                    duplicateDirectNameCounts[key] = duplicateDirectNameCounts.GetValueOrDefault(key) + 1;
                }
            }
            var duplicateDirectNameSeen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var raw in orderedItems)
            {
                string? resolvedName = raw.DirectName;
                if (string.IsNullOrEmpty(resolvedName) && raw.ItemId > 0)
                {
                    foreach (var cat in orderedCatalogs)
                    {
                        if (cat.Names.TryGetValue(raw.ItemId, out string? cn) && !string.IsNullOrEmpty(cn))
                        {
                            resolvedName = cn;
                            break;
                        }
                    }
                }

                string groupLabel = FormatBagGroupLabel(raw.CollectionField);
                string kindSuffix = raw.SlotCount != null ? " · 格数" : raw.QuantityKind == "dura" ? " · 耐久" : "";
                string dupSlotSuffix = "";
                if (!string.IsNullOrEmpty(raw.DirectName) && raw.ItemId <= 0)
                {
                    string dupKey = $"{raw.CollectionField}\0{raw.DirectName}";
                    if (duplicateDirectNameCounts.GetValueOrDefault(dupKey) > 1)
                    {
                        int occ = duplicateDirectNameSeen.GetValueOrDefault(dupKey) + 1;
                        duplicateDirectNameSeen[dupKey] = occ;
                        dupSlotSuffix = $" · 槽位 {occ}";
                    }
                }
                string displayName = !string.IsNullOrEmpty(resolvedName)
                    ? (raw.ItemId > 0 ? $"{resolvedName}{kindSuffix} (#{raw.ItemId})" : $"{resolvedName}{dupSlotSuffix}{kindSuffix}")
                    : (raw.ItemId > 0 ? $"{groupLabel} #{raw.ItemId}{kindSuffix}" : $"{raw.ElemClass} [{raw.SlotIndex}]{kindSuffix}");

                string prefix = raw.SlotCount != null ? "il2cpp.slot" : "il2cpp.item";
                string baseLogical = raw.ItemId > 0
                    ? $"{prefix}.{raw.CollectionField}.{raw.ItemId}"
                    : $"{prefix}.{raw.CollectionField}.slot{raw.SlotIndex}";
                string logical = usedNames.Add(baseLogical)
                    ? baseLogical
                    : $"{baseLogical}#0x{raw.ElementAddress & 0xFFFF:X}";

                var spec = new InventoryItemSpec(
                    LogicalName: logical,
                    DisplayName: displayName,
                    SourceDetail: raw.SlotCount != null
                        ? $"{raw.OwnerClass}.{raw.CollectionField} (slot-count)"
                        : $"{raw.OwnerClass}.{raw.CollectionField}[{raw.SlotIndex}].{raw.QuantityField}",
                    GroupLabel: groupLabel,
                    TargetType: raw.TargetType,
                    MonoType: raw.MonoType,
                    ValueAddress: raw.ValueAddress,
                    ElementAddress: raw.ElementAddress,
                    ItemId: raw.ItemId,
                    ConfigMaxStack: raw.MaxStack,
                    QuantityKind: raw.QuantityKind,
                    Guards: raw.Guards,
                    SlotCount: raw.SlotCount,
                    EvidenceRank: ContainerEvidenceRank(raw.CollectionField));
                if (ReadCurrentInventory(reader, layout, spec, inventoryIdentity, canEdit) is { } target)
                {
                    specs.Add(spec);
                    targets.Add(target);
                }
            }
            return (specs, targets);
        }

        bool TryResolveInlineValueTypeArray(ulong arrKlass, out ulong elemKlass, out int elemStride)
        {
            elemKlass = 0;
            elemStride = 0;
            if (layout.ClassElementClassOffset < 0) return false;
            string? arrClsName = ReadCString(reader,
                TryReadU64(reader, arrKlass + (uint)layout.ClassNameOffset, out ulong acn) ? acn : 0, 96);
            if (string.IsNullOrEmpty(arrClsName) || !arrClsName.EndsWith("[]", StringComparison.Ordinal))
                return false;
            if (TryMapPrimitiveArrayElement(arrClsName, out _, out _, out _))
                return false;
            if (arrClsName is "String[]" or "Object[]" or "Byte[]" or "Char[]" or "Boolean[]")
                return false;
            if (!TryReadU64(reader, arrKlass + (uint)layout.ClassElementClassOffset, out elemKlass)
                || !BoundedReader.Pointer(elemKlass))
                return false;
            if (layout.ClassElementSizeOffset >= 0
                && TryReadI32(reader, arrKlass + (uint)layout.ClassElementSizeOffset, out int es)
                && es is >= 8 and <= 256)
            {
                elemStride = es;
            }
            else if (layout.ClassInstanceSizeOffset >= 0
                && TryReadI32(reader, elemKlass + (uint)layout.ClassInstanceSizeOffset, out int instSz)
                && instSz - Il2CppObjectHeaderBytes is >= 8 and <= 256)
            {
                elemStride = instSz - Il2CppObjectHeaderBytes;
            }
            else
            {
                return false;
            }
            // Verify elemKlass inherits from System.ValueType (so 8-byte reference classes aren't misread as inline structs).
            if (layout.ClassParentOffset >= 0
                && TryReadU64(reader, elemKlass + (uint)layout.ClassParentOffset, out ulong parentKlass)
                && BoundedReader.Pointer(parentKlass))
            {
                string? pName = ReadCString(reader,
                    TryReadU64(reader, parentKlass + (uint)layout.ClassNameOffset, out ulong pn) ? pn : 0, 64);
                if (!string.Equals(pName, "ValueType", StringComparison.Ordinal))
                    return false;
            }
            else if (elemStride == 8)
            {
                return false;
            }
            return true;
        }

        void ScanInlineStructArrayForInventory(
            string ownerCls, string fieldName, ulong arrPtr, int count,
            ulong elemKlass, int elemStride, List<Godot4MemoryGuard> baseGuards)
        {
            var schema = GetOrAnalyzeItemSchema(elemKlass);
            if (schema?.QuantityField is not { } qty) return;
            int qtyRel = qty.Offset - Il2CppObjectHeaderBytes;
            int qtySize = qty.Tk is MonoTypeI8 or MonoTypeU8 ? 8 : 4;
            if (qtyRel < 0 || qtyRel + qtySize > elemStride) return;

            string targetType = qty.Tk switch
            {
                MonoTypeI4 => "Int32",
                MonoTypeU4 => "UInt32",
                MonoTypeI8 => "Int64",
                MonoTypeR4 => "Float32",
                _ => ""
            };
            if (targetType.Length == 0) return;

            int idRel = schema.IdField is { } idf && idf.Offset >= Il2CppObjectHeaderBytes
                && idf.Offset - Il2CppObjectHeaderBytes + (idf.Tk is MonoTypeI8 or MonoTypeU8 ? 8 : 4) <= elemStride
                ? idf.Offset - Il2CppObjectHeaderBytes : -1;
            int nameRel = schema.DirectNameField is { } nf && nf.Offset >= Il2CppObjectHeaderBytes
                && nf.Offset - Il2CppObjectHeaderBytes + 8 <= elemStride
                ? nf.Offset - Il2CppObjectHeaderBytes : -1;
            int maxRel = schema.MaxStackField is { } msf && msf.Offset >= Il2CppObjectHeaderBytes
                && msf.Offset - Il2CppObjectHeaderBytes + 4 <= elemStride
                ? msf.Offset - Il2CppObjectHeaderBytes : -1;

            int scan = Math.Min(count, MaxInventoryElementsPerContainer);
            byte[]? raw = reader.Raw(arrPtr + ManagedArrayDataOffset, scan * elemStride);
            if (raw == null) return;

            for (int i = 0; i < scan && items.Count < MaxInventoryItems; i++)
            {
                int rowOff = i * elemStride;
                ulong slotBase = arrPtr + ManagedArrayDataOffset + (ulong)rowOff;
                ulong valAddr = slotBase + (ulong)qtyRel;

                long qtyVal = qty.Tk switch
                {
                    MonoTypeI4 => BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(rowOff + qtyRel, 4)),
                    MonoTypeU4 => BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(rowOff + qtyRel, 4)),
                    MonoTypeI8 => BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(rowOff + qtyRel, 8)),
                    MonoTypeR4 => (long)Math.Round(BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(rowOff + qtyRel, 4)))),
                    _ => -1
                };
                if (qtyVal < 0 || qtyVal > 999_999_999L) continue;

                long itemId = 0;
                ulong idGuardAddr = 0;
                bool idIs64 = false;
                if (idRel >= 0 && schema.IdField is { } idField)
                {
                    if (idField.Tk is MonoTypeI8 or MonoTypeU8)
                    {
                        ulong u64 = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(rowOff + idRel, 8));
                        if (u64 > 0 && u64 <= long.MaxValue) { itemId = (long)u64; idGuardAddr = slotBase + (ulong)idRel; idIs64 = true; }
                    }
                    else
                    {
                        int i32 = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(rowOff + idRel, 4));
                        if (i32 > 0) { itemId = i32; idGuardAddr = slotBase + (ulong)idRel; }
                    }
                }

                string? directName = null;
                ulong nameStrPtr = 0;
                if (nameRel >= 0)
                {
                    nameStrPtr = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(rowOff + nameRel, 8));
                    if (BoundedReader.Pointer(nameStrPtr))
                        directName = ReadIl2CppString(reader, nameStrPtr);
                }

                if (qtyVal == 0 && itemId <= 0 && string.IsNullOrEmpty(directName))
                    continue;
                if (!seenValueAddresses.Add(valAddr))
                    continue;

                int maxStack = maxRel >= 0 ? BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(rowOff + maxRel, 4)) : 0;
                if (maxStack < 0 || maxStack > 999_999) maxStack = 0;

                var guards = new List<Godot4MemoryGuard>(baseGuards.Count + 2);
                guards.AddRange(baseGuards);
                if (idGuardAddr != 0)
                {
                    if (idIs64) AddU64Guard(guards, idGuardAddr, (ulong)itemId);
                    else AddI32Guard(guards, idGuardAddr, (int)itemId);
                }
                if (!string.IsNullOrEmpty(directName) && BoundedReader.Pointer(nameStrPtr))
                    AddU64Guard(guards, slotBase + (ulong)nameRel, nameStrPtr);

                items.Add(new RawItem(
                    ownerCls, fieldName, schema.ClassName, qty.Name, schema.QuantityKind,
                    i, itemId, maxStack, directName, qty.Tk, targetType, valAddr, slotBase, guards));
            }
        }

        void ScanPointerArrayForInventory(
            string ownerCls, string fieldName, ulong arrPtr, int count,
            List<Godot4MemoryGuard> baseGuards, ContainerContext containerCtx)
        {
            byte[]? rawPtrs = reader.Raw(arrPtr + ManagedArrayDataOffset, count * 8);
            if (rawPtrs == null) return;
            for (int i = 0; i < count && items.Count < MaxInventoryItems; i++)
            {
                ulong elemPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawPtrs.AsSpan(i * 8, 8));
                if (!BoundedReader.Pointer(elemPtr)) continue;
                ulong elemSlotAddr = arrPtr + ManagedArrayDataOffset + (ulong)(i * 8);
                TryInspectElementForInventory(ownerCls, fieldName, i, 0, elemSlotAddr, elemPtr, baseGuards, containerCtx);
            }
        }

        void ScanPointerArrayForCatalog(ulong arrPtr, int count)
        {
            byte[]? rawPtrs = reader.Raw(arrPtr + ManagedArrayDataOffset, count * 8);
            if (rawPtrs == null) return;
            Dictionary<long, string>? names = null;
            string? catClsName = null;
            int catPriority = 0;
            int checkedCount = 0;
            for (int i = 0; i < count; i++)
            {
                ulong elemPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawPtrs.AsSpan(i * 8, 8));
                if (!BoundedReader.Pointer(elemPtr)) continue;
                checkedCount++;
                if (!TryExtractCatalogEntry(elemPtr, out long id, out string? nm, out string? clsName))
                {
                    if (checkedCount >= 3 && names == null) break;
                    continue;
                }
                if (id <= 0 || string.IsNullOrEmpty(nm)) continue;
                names ??= new Dictionary<long, string>();
                catClsName ??= clsName;
                catPriority = Math.Max(catPriority, ScoreCatalogClass(clsName ?? ""));
                names.TryAdd(id, nm);
            }
            if (names is { Count: >= 2 })
                nameCatalogs.Add((catClsName ?? "", catPriority, names));
        }

        void TryInspectElementForInventory(
            string ownerCls, string fieldName, int slotIndex, long dictKeyHint,
            ulong elemSlotAddr, ulong elemPtr, List<Godot4MemoryGuard> baseGuards,
            ContainerContext? containerCtx)
        {
            if (!TryReadU64(reader, elemPtr + (uint)layout.ObjectClassOffset, out ulong elemKlass)
                || !BoundedReader.Pointer(elemKlass))
                return;

            var schema = GetOrAnalyzeItemSchema(elemKlass);
            if (schema == null) return;

            var guards = new List<Godot4MemoryGuard>(baseGuards.Count + 5);
            guards.AddRange(baseGuards);
            AddU64Guard(guards, elemSlotAddr, elemPtr);
            AddU64Guard(guards, elemPtr + (uint)layout.ObjectClassOffset, elemKlass);

            ulong targetObj = elemPtr;
            ulong targetKlass = elemKlass;
            ClassSchema targetSchema = schema;
            bool unwrapped = false;

            // Unwrap 1-hop slot wrapper (e.g., InventorySlot.item -> ItemData)
            if (targetSchema.QuantityField == null && targetSchema.SlotWrapperField is { } wrap)
            {
                ulong innerSlotAddr = elemPtr + (uint)wrap.Offset;
                if (!TryReadU64(reader, innerSlotAddr, out ulong innerPtr) || !BoundedReader.Pointer(innerPtr))
                    return;
                if (!TryReadU64(reader, innerPtr + (uint)layout.ObjectClassOffset, out ulong innerKlass)
                    || !BoundedReader.Pointer(innerKlass))
                    return;
                var innerSchema = GetOrAnalyzeItemSchema(innerKlass);
                if (innerSchema?.QuantityField == null) return;
                AddU64Guard(guards, innerSlotAddr, innerPtr);
                AddU64Guard(guards, innerPtr + (uint)layout.ObjectClassOffset, innerKlass);
                targetObj = innerPtr;
                targetKlass = innerKlass;
                targetSchema = innerSchema;
                unwrapped = true;
            }

            if (targetSchema.QuantityField is not { } qty) return;
            ulong valAddr = targetObj + (uint)qty.Offset;

            string targetType = qty.Tk switch
            {
                MonoTypeI4 => "Int32",
                MonoTypeU4 => "UInt32",
                MonoTypeI8 => "Int64",
                MonoTypeR4 => "Float32",
                _ => ""
            };
            if (targetType.Length == 0) return;

            long itemId = dictKeyHint;
            int idFieldOff = -1;
            byte idFieldTk = MonoTypeI4;
            if (targetSchema.IdField is { } idf)
            {
                ulong idAddr = targetObj + (uint)idf.Offset;
                if (idf.Tk is MonoTypeI8 or MonoTypeU8
                    && TryReadU64(reader, idAddr, out ulong parsedU64) && parsedU64 > 0 && parsedU64 <= long.MaxValue)
                {
                    itemId = (long)parsedU64;
                    idFieldOff = idf.Offset;
                    idFieldTk = idf.Tk;
                    AddU64Guard(guards, idAddr, parsedU64);
                }
                else if (idf.Tk is MonoTypeI4 or MonoTypeU4 && TryReadI32(reader, idAddr, out int parsedId) && parsedId > 0)
                {
                    itemId = parsedId;
                    idFieldOff = idf.Offset;
                    idFieldTk = idf.Tk;
                    byte[] idBytes = new byte[4];
                    BinaryPrimitives.WriteInt32LittleEndian(idBytes, parsedId);
                    guards.Add(new Godot4MemoryGuard(idAddr, idBytes));
                }
            }

            int maxStack = 0;
            if (targetSchema.MaxStackField is { } msf && TryReadI32(reader, targetObj + (uint)msf.Offset, out int ms) && ms > 0 && ms <= 999_999)
                maxStack = ms;

            string? directName = null;
            if (targetSchema.DirectNameField is { } nf && TryReadU64(reader, targetObj + (uint)nf.Offset, out ulong nameStrPtr))
            {
                directName = ReadIl2CppString(reader, nameStrPtr);
                if (!string.IsNullOrEmpty(directName) && BoundedReader.Pointer(nameStrPtr))
                    AddU64Guard(guards, targetObj + (uint)nf.Offset, nameStrPtr);
            }
            var refField = targetSchema.ConfigRefField ?? (!unwrapped ? targetSchema.SlotWrapperField : null);
            if (refField is { } cf
                && TryReadU64(reader, targetObj + (uint)cf.Offset, out ulong cfgPtr) && BoundedReader.Pointer(cfgPtr))
            {
                if (TryExtractCatalogEntry(cfgPtr, out long cfgId, out string? cfgName, out _, out int cfgMaxStack))
                {
                    if (string.IsNullOrEmpty(directName) && !string.IsNullOrEmpty(cfgName))
                        directName = cfgName;
                    if (itemId <= 0 && cfgId > 0) itemId = cfgId;
                    if (maxStack <= 0 && cfgMaxStack > 0) maxStack = cfgMaxStack;
                    AddU64Guard(guards, targetObj + (uint)cf.Offset, cfgPtr);
                }
            }

            // Cross-game slot-count add/remove support for List<T> and T[] containers:
            // - For dura == 0 non-stackable items (e.g., skill books/scrolls/keys), emit ONLY the slot-count row.
            // - For dura > 0 items (e.g., equipment/ores/talismans in bag or storage), emit ONE grouped slot-count row
            //   per (container, class, itemId) so users can duplicate/add/remove copies, PLUS keep the durability scalar row!
            if (containerCtx != null && !unwrapped && targetSchema.QuantityKind == "dura")
            {
                bool isZeroDura = IsZeroScalarAt(reader, valAddr, qty.Tk);
                string nameKey = directName ?? "";
                if (seenSlotGroups.Add((containerCtx.ContainerAddress, targetKlass, itemId, nameKey)))
                {
                    var slotBinding = new SlotCountBinding(
                        IsList: containerCtx.IsList,
                        ContainerAddress: containerCtx.ContainerAddress,
                        ItemsArrayAddress: containerCtx.ItemsArrayAddress,
                        ItemsArrayLength: containerCtx.ItemsArrayLength,
                        SizeAddress: containerCtx.SizeAddress,
                        VersionAddress: containerCtx.VersionAddress,
                        TemplateElementAddress: targetObj,
                        TemplateElementKlass: targetKlass,
                        IdFieldOffset: idFieldOff,
                        ItemId: itemId,
                        DuraFieldOffset: qty.Offset,
                        DuraMonoType: qty.Tk,
                        ContainerGuards: containerCtx.ContainerGuards,
                        RequireZeroDura: isZeroDura,
                        IdFieldMonoType: idFieldTk);

                    items.Add(new RawItem(
                        ownerCls, fieldName, targetSchema.ClassName, "slotCount", "slot",
                        slotIndex, itemId, 0, directName, MonoTypeI4, "Int32",
                        containerCtx.IsList ? containerCtx.SizeAddress : containerCtx.ItemsArrayAddress,
                        targetObj, containerCtx.ContainerGuards, slotBinding));
                }
                if (isZeroDura)
                    return;
            }

            if (!seenValueAddresses.Add(valAddr)) return;

            items.Add(new RawItem(
                ownerCls, fieldName, targetSchema.ClassName, qty.Name, targetSchema.QuantityKind,
                slotIndex, itemId, maxStack, directName, qty.Tk, targetType, valAddr, targetObj, guards));
        }

        ClassSchema? GetOrAnalyzeItemSchema(ulong klass)
        {
            if (schemaCache.TryGetValue(klass, out var cached)) return cached;
            string clsName = ReadCString(reader,
                TryReadU64(reader, klass + (uint)layout.ClassNameOffset, out ulong cn) ? cn : 0, 96) ?? "";
            string clsNs = ReadCString(reader,
                TryReadU64(reader, klass + (uint)layout.ClassNamespaceOffset, out ulong cns) ? cns : 0, 96) ?? "";
            if (string.IsNullOrWhiteSpace(clsName) || IsNoiseNamespace(clsNs) || IsVisualOrAudioNoiseField(clsName))
            {
                schemaCache[klass] = null;
                return null;
            }

            (string Name, byte Tk, int Offset)? bestQty = null;
            int bestQtyScore = 0;
            string bestQtyKind = "count";
            (string Name, byte Tk, int Offset)? bestId = null;
            int bestIdScore = 0;
            (string Name, int Offset)? bestMax = null;
            (string Name, int Offset)? bestName = null;
            int bestNameScore = 0;
            (string Name, int Offset)? bestCfgRef = null;
            (string Name, int Offset)? bestSlotWrap = null;

            ulong cur = klass;
            for (int depth = 0; depth < 4 && BoundedReader.Pointer(cur); depth++)
            {
                if (!TryReadFieldCount(reader, cur, layout, out int fCount) || fCount <= 0 || fCount > 256)
                    break;
                if (!TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fPtr) || !BoundedReader.Pointer(fPtr))
                    break;
                for (int i = 0; i < fCount; i++)
                {
                    ulong fp = fPtr + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fp + (uint)layout.FieldParentOffset, out ulong parent) || parent != cur)
                        break;
                    if (!TryReadU64(reader, fp + (uint)layout.FieldTypeOffset, out ulong tPtr) || !BoundedReader.Pointer(tPtr))
                        continue;
                    if (!TryReadU16(reader, tPtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                        || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0)
                        continue;
                    if (!TryReadI8(reader, tPtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0)
                        continue;
                    if (!TryReadI32(reader, fp + (uint)layout.FieldOffsetOffset, out int fOff)
                        || fOff < Il2CppObjectHeaderBytes || fOff > 0x400)
                        continue;
                    string? fn = ReadCString(reader,
                        TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 64);
                    if (string.IsNullOrWhiteSpace(fn)) continue;
                    string clean = CleanBackingFieldName(fn);

                    if ((byte)tk is MonoTypeI4 or MonoTypeU4 or MonoTypeI8 or MonoTypeU8 or MonoTypeR4)
                    {
                        if ((byte)tk is MonoTypeI4 or MonoTypeU4 or MonoTypeI8 or MonoTypeR4)
                        {
                            var (qScore, qKind) = ScoreQuantityField(clean);
                            if (qScore > bestQtyScore)
                            {
                                bestQtyScore = qScore;
                                bestQtyKind = qKind;
                                bestQty = (clean, (byte)tk, fOff);
                            }
                        }
                        if ((byte)tk is MonoTypeI4 or MonoTypeU4 or MonoTypeI8 or MonoTypeU8)
                        {
                            int idScore = ScoreItemIdField(clean);
                            if (idScore > bestIdScore) { bestIdScore = idScore; bestId = (clean, (byte)tk, fOff); }
                            if ((byte)tk is MonoTypeI4 or MonoTypeU4 && bestMax == null && IsMaxStackOrDuraField(clean))
                                bestMax = (clean, fOff);
                        }
                    }
                    else if ((byte)tk == MonoTypeString)
                    {
                        int ns = ScoreItemNameField(clean);
                        if (ns > bestNameScore) { bestNameScore = ns; bestName = (clean, fOff); }
                    }
                    else if ((byte)tk is MonoTypeClass or MonoTypeGenericInst)
                    {
                        string low = clean.TrimStart('_').ToLowerInvariant();
                        if (bestCfgRef == null && low is "cfg" or "config" or "basevo" or "data" or "def" or "definition" or "template" or "info" or "itemdata" or "propbase" or "propvo" or "itemdef")
                            bestCfgRef = (clean, fOff);
                        if (bestSlotWrap == null && low is "item" or "prop" or "card" or "equip" or "goods" or "inst" or "instance" or "itemdata" or "propinst" or "bagitem")
                            bestSlotWrap = (clean, fOff);
                    }
                }
                if (layout.ClassParentOffset < 0 || !TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong p))
                    break;
                cur = p;
            }

            var result = (bestQty != null || bestSlotWrap != null)
                ? new ClassSchema(clsName, bestQty, bestQtyKind, bestId, bestMax, bestName, bestCfgRef, bestSlotWrap)
                : null;
            schemaCache[klass] = result;
            return result;
        }

        bool TryExtractCatalogEntry(ulong objPtr, out long id, out string? name, out string? clsName)
            => TryExtractCatalogEntry(objPtr, out id, out name, out clsName, out _);

        bool TryExtractCatalogEntry(ulong objPtr, out long id, out string? name, out string? clsName, out int maxStack)
        {
            id = 0; name = null; clsName = null; maxStack = 0;
            if (!TryReadU64(reader, objPtr + (uint)layout.ObjectClassOffset, out ulong klass) || !BoundedReader.Pointer(klass))
                return false;
            if (!catalogSchemaCache.TryGetValue(klass, out var catSchema))
            {
                catSchema = AnalyzeCatalogSchema(klass);
                catalogSchemaCache[klass] = catSchema;
            }
            if (catSchema is { } cs)
            {
                clsName = cs.ClassName;
                if (cs.IdOffset >= 0 && TryReadItemIdScalar(reader, objPtr + (uint)cs.IdOffset, cs.IdTk, out long parsedId))
                    id = parsedId;
                if (cs.MaxStackOffset >= 0 && TryReadI32(reader, objPtr + (uint)cs.MaxStackOffset, out int ms) && ms > 0 && ms <= 999_999)
                    maxStack = ms;
                if (TryReadU64(reader, objPtr + (uint)cs.NameOffset, out ulong strPtr))
                    name = ReadIl2CppString(reader, strPtr);
                return !string.IsNullOrEmpty(name);
            }
            return TryExtractJObjectCatalogEntry(objPtr, klass, out id, out name, out clsName);
        }

        bool TryExtractJObjectCatalogEntry(ulong objPtr, ulong klass, out long id, out string? name, out string? clsName)
        {
            id = 0; name = null; clsName = null;
            if (!jObjectLayoutCache.TryGetValue(klass, out var jLayout))
            {
                jLayout = ResolveJObjectLayout(objPtr, klass);
                jObjectLayoutCache[klass] = jLayout;
            }
            if (jLayout is not { } jl) return false;
            clsName = "JObject";
            if (!TryReadU64(reader, objPtr + (uint)jl.PropertiesOffset, out ulong propsPtr) || !BoundedReader.Pointer(propsPtr))
                return false;
            if (!TryReadU64(reader, propsPtr + (uint)jl.CollectionItemsOffset, out ulong listPtr) || !BoundedReader.Pointer(listPtr))
                return false;
            if (!TryReadI32(reader, listPtr + (uint)jl.ListSizeOffset, out int sz) || sz <= 0 || sz > 64)
                return false;
            if (!TryReadU64(reader, listPtr + (uint)jl.ListItemsOffset, out ulong arrPtr) || !BoundedReader.Pointer(arrPtr))
                return false;
            int scan = Math.Min(sz, 16);
            byte[]? rawProps = reader.Raw(arrPtr + ManagedArrayDataOffset, scan * 8);
            if (rawProps == null) return false;

            int bestNameScore = 0;
            for (int i = 0; i < scan; i++)
            {
                ulong jpPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawProps.AsSpan(i * 8, 8));
                if (!BoundedReader.Pointer(jpPtr)) continue;
                if (!TryReadU64(reader, jpPtr + (uint)jl.PropNameOffset, out ulong pnPtr)) continue;
                string? propName = ReadIl2CppString(reader, pnPtr);
                if (string.IsNullOrEmpty(propName)) continue;

                int nScore = ScoreItemNameField(propName);
                int idScore = id <= 0 ? ScoreItemIdField(propName) : 0;
                if (nScore <= bestNameScore && idScore <= 0) continue;

                if (!TryReadU64(reader, jpPtr + (uint)jl.PropContentOffset, out ulong plPtr) || !BoundedReader.Pointer(plPtr))
                    continue;
                if (!TryReadU64(reader, plPtr + (uint)jl.PropListTokenOffset, out ulong jvPtr) || !BoundedReader.Pointer(jvPtr))
                    continue;
                if (!TryReadI32(reader, jvPtr + (uint)jl.JValueTypeOffset, out int valType))
                    continue;
                if (!TryReadU64(reader, jvPtr + (uint)jl.JValueValueOffset, out ulong boxedVal) || !BoundedReader.Pointer(boxedVal))
                    continue;

                // Newtonsoft.Json.Linq.JTokenType: Integer == 6, String == 8
                if (nScore > bestNameScore && valType == 8)
                {
                    if (ReadIl2CppString(reader, boxedVal) is { Length: > 0 } strVal)
                    {
                        bestNameScore = nScore;
                        name = strVal;
                    }
                }
                else if (idScore > 0 && valType == 6)
                {
                    if (TryReadU64(reader, boxedVal + Il2CppObjectHeaderBytes, out ulong rawId) && rawId > 0 && rawId <= long.MaxValue)
                        id = (long)rawId;
                }
            }
            return !string.IsNullOrEmpty(name);
        }

        JObjectLayout? ResolveJObjectLayout(ulong sampleObjPtr, ulong klass)
        {
            string? cn = ReadCString(reader, TryReadU64(reader, klass + (uint)layout.ClassNameOffset, out ulong cnPtr) ? cnPtr : 0, 64);
            string cns = ReadCString(reader, TryReadU64(reader, klass + (uint)layout.ClassNamespaceOffset, out ulong cnsPtr) ? cnsPtr : 0, 96) ?? "";
            if (!string.Equals(cn, "JObject", StringComparison.Ordinal) || !cns.Contains("Newtonsoft.Json", StringComparison.Ordinal))
                return null;
            if (!TryFindIl2CppFieldByName(reader, layout, klass, "_properties", wantStatic: false, out int propsOff, out _))
                return null;
            if (!TryReadU64(reader, sampleObjPtr + (uint)propsOff, out ulong propsPtr) || !BoundedReader.Pointer(propsPtr))
                return null;
            if (!TryReadU64(reader, propsPtr + (uint)layout.ObjectClassOffset, out ulong propsKlass) || !BoundedReader.Pointer(propsKlass))
                return null;
            if (!TryFindIl2CppFieldByName(reader, layout, propsKlass, "items", wantStatic: false, out int colItemsOff, out _))
                return null;
            if (!TryReadU64(reader, propsPtr + (uint)colItemsOff, out ulong listPtr) || !BoundedReader.Pointer(listPtr))
                return null;
            if (!TryReadU64(reader, listPtr + (uint)layout.ObjectClassOffset, out ulong listKlass) || !BoundedReader.Pointer(listKlass))
                return null;
            if (!TryFindIl2CppInstanceFieldOffsets(reader, layout, listKlass, out int listItemsOff, out int listSizeOff,
                    "_items", "items", MonoTypeSzArray, "_size", "size"))
                return null;
            if (!TryReadI32(reader, listPtr + (uint)listSizeOff, out int sz) || sz <= 0)
                return null;
            if (!TryReadU64(reader, listPtr + (uint)listItemsOff, out ulong arrPtr) || !BoundedReader.Pointer(arrPtr))
                return null;
            if (!TryReadU64(reader, arrPtr + ManagedArrayDataOffset, out ulong jp0) || !BoundedReader.Pointer(jp0))
                return null;
            if (!TryReadU64(reader, jp0 + (uint)layout.ObjectClassOffset, out ulong jpKlass) || !BoundedReader.Pointer(jpKlass))
                return null;
            if (!TryFindIl2CppFieldByName(reader, layout, jpKlass, "_name", wantStatic: false, out int propNameOff, out _)
                || !TryFindIl2CppFieldByName(reader, layout, jpKlass, "_content", wantStatic: false, out int propContentOff, out _))
                return null;
            if (!TryReadU64(reader, jp0 + (uint)propContentOff, out ulong pl0) || !BoundedReader.Pointer(pl0))
                return null;
            if (!TryReadU64(reader, pl0 + (uint)layout.ObjectClassOffset, out ulong plKlass) || !BoundedReader.Pointer(plKlass))
                return null;
            if (!TryFindIl2CppFieldByName(reader, layout, plKlass, "_token", wantStatic: false, out int plTokenOff, out _))
                return null;
            // Find any JValue inside this JObject to inspect _valueType & _value offsets dynamically
            int jvTypeOff = -1, jvValOff = -1;
            int probeN = Math.Min(sz, 12);
            for (int i = 0; i < probeN && jvTypeOff < 0; i++)
            {
                if (!TryReadU64(reader, arrPtr + ManagedArrayDataOffset + (ulong)(i * 8), out ulong jp) || !BoundedReader.Pointer(jp)) continue;
                if (!TryReadU64(reader, jp + (uint)propContentOff, out ulong pl) || !BoundedReader.Pointer(pl)) continue;
                if (!TryReadU64(reader, pl + (uint)plTokenOff, out ulong tok) || !BoundedReader.Pointer(tok)) continue;
                if (!TryReadU64(reader, tok + (uint)layout.ObjectClassOffset, out ulong tkKlass) || !BoundedReader.Pointer(tkKlass)) continue;
                string? tName = ReadCString(reader, TryReadU64(reader, tkKlass + (uint)layout.ClassNameOffset, out ulong tnPtr) ? tnPtr : 0, 64);
                if (!string.Equals(tName, "JValue", StringComparison.Ordinal)) continue;
                if (TryFindIl2CppFieldByName(reader, layout, tkKlass, "_valueType", wantStatic: false, out int vtOff, out _)
                    && TryFindIl2CppFieldByName(reader, layout, tkKlass, "_value", wantStatic: false, out int vvOff, out _))
                {
                    jvTypeOff = vtOff;
                    jvValOff = vvOff;
                }
            }
            if (jvTypeOff < 0 || jvValOff < 0) return null;
            return new JObjectLayout(propsOff, colItemsOff, listItemsOff, listSizeOff, propNameOff, propContentOff, plTokenOff, jvTypeOff, jvValOff);
        }

        (int IdOffset, byte IdTk, int NameOffset, int MaxStackOffset, string ClassName)? AnalyzeCatalogSchema(ulong klass)
        {
            string clsName = ReadCString(reader,
                TryReadU64(reader, klass + (uint)layout.ClassNameOffset, out ulong cn) ? cn : 0, 96) ?? "";
            string clsNs = ReadCString(reader,
                TryReadU64(reader, klass + (uint)layout.ClassNamespaceOffset, out ulong cns) ? cns : 0, 96) ?? "";
            if (string.IsNullOrWhiteSpace(clsName) || IsNoiseNamespace(clsNs)) return null;

            int bestIdOff = -1; byte bestIdTk = 0; int bestIdScore = 0;
            int bestNameOff = -1; int bestNameScore = 0;
            int bestMaxOff = -1;

            ulong cur = klass;
            for (int depth = 0; depth < 3 && BoundedReader.Pointer(cur); depth++)
            {
                if (!TryReadFieldCount(reader, cur, layout, out int fCount) || fCount <= 0 || fCount > 256) break;
                if (!TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fPtr) || !BoundedReader.Pointer(fPtr)) break;
                for (int i = 0; i < fCount; i++)
                {
                    ulong fp = fPtr + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fp + (uint)layout.FieldParentOffset, out ulong parent) || parent != cur) break;
                    if (!TryReadU64(reader, fp + (uint)layout.FieldTypeOffset, out ulong tPtr) || !BoundedReader.Pointer(tPtr)) continue;
                    if (!TryReadU16(reader, tPtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                        || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
                    if (!TryReadI8(reader, tPtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0) continue;
                    if (!TryReadI32(reader, fp + (uint)layout.FieldOffsetOffset, out int fOff)
                        || fOff < Il2CppObjectHeaderBytes || fOff > 0x400) continue;
                    string? fn = ReadCString(reader,
                        TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 64);
                    if (string.IsNullOrWhiteSpace(fn)) continue;
                    string clean = CleanBackingFieldName(fn);

                    if ((byte)tk is MonoTypeI4 or MonoTypeU4 or MonoTypeI8 or MonoTypeU8)
                    {
                        int s = ScoreItemIdField(clean);
                        if (s > bestIdScore) { bestIdScore = s; bestIdOff = fOff; bestIdTk = (byte)tk; }
                        if ((byte)tk is MonoTypeI4 or MonoTypeU4 && bestMaxOff < 0 && IsMaxStackOrDuraField(clean))
                            bestMaxOff = fOff;
                    }
                    else if ((byte)tk == MonoTypeString)
                    {
                        int s = ScoreItemNameField(clean);
                        if (s > bestNameScore) { bestNameScore = s; bestNameOff = fOff; }
                    }
                }
                if (layout.ClassParentOffset < 0 || !TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong p)) break;
                cur = p;
            }
            return bestNameOff >= 0 ? (bestIdOff, bestIdTk, bestNameOff, bestMaxOff, clsName) : null;
        }

        bool IsObjectPointerArray(ulong arrKlass)
        {
            string? arrClsName = ReadCString(reader,
                TryReadU64(reader, arrKlass + (uint)layout.ClassNameOffset, out ulong acn) ? acn : 0, 96);
            if (string.IsNullOrEmpty(arrClsName) || !arrClsName.EndsWith("[]", StringComparison.Ordinal))
                return false;
            if (TryMapPrimitiveArrayElement(arrClsName, out _, out _, out _))
                return false;
            if (arrClsName is "String[]" or "Object[]" or "Byte[]" or "Char[]" or "Boolean[]")
                return false;
            if (layout.ClassElementSizeOffset >= 0
                && TryReadI32(reader, arrKlass + (uint)layout.ClassElementSizeOffset, out int elemSize)
                && elemSize != 8)
                return false;
            return true;
        }

        bool TryReadDictionaryRefValueLayout(ulong entriesKlass, out int hashOff, out bool hashUnsigned,
            out int keyOff, out byte keyTk, out int valOff, out int stride)
        {
            hashOff = -1; hashUnsigned = false; keyOff = -1; keyTk = 0; valOff = -1; stride = 0;
            if (!TryReadU64(reader, entriesKlass + (uint)layout.ClassElementClassOffset, out ulong entryKlass)
                || !BoundedReader.Pointer(entryKlass))
                return false;
            if (!TryReadFieldCount(reader, entryKlass, layout, out int fCount) || fCount < 3 || fCount > 16)
                return false;
            if (!TryReadU64(reader, entryKlass + (uint)layout.ClassFieldsOffset, out ulong fPtr) || !BoundedReader.Pointer(fPtr))
                return false;

            var fields = new List<(string Name, byte Tk, int Offset)>(fCount);
            int minOff = int.MaxValue;
            for (int i = 0; i < fCount; i++)
            {
                ulong fp = fPtr + (ulong)(i * layout.FieldStructSize);
                if (!TryReadU64(reader, fp + (uint)layout.FieldParentOffset, out ulong parent) || parent != entryKlass) break;
                if (!TryReadU64(reader, fp + (uint)layout.FieldTypeOffset, out ulong tPtr) || !BoundedReader.Pointer(tPtr)) continue;
                if (!TryReadU16(reader, tPtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                    || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
                if (!TryReadI8(reader, tPtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0) continue;
                if (!TryReadI32(reader, fp + (uint)layout.FieldOffsetOffset, out int fOff) || fOff < 0 || fOff > 0x100) continue;
                string? fn = ReadCString(reader,
                    TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 64);
                if (string.IsNullOrEmpty(fn)) continue;
                fields.Add((fn, (byte)tk, fOff));
                if (fOff < minOff) minOff = fOff;
            }
            if (fields.Count < 3) return false;
            int headerSub = minOff >= Il2CppObjectHeaderBytes ? Il2CppObjectHeaderBytes : 0;
            int maxEnd = 0;
            foreach (var (fn, tk, fOff) in fields)
            {
                int uOff = fOff - headerSub;
                if (uOff < 0 || uOff > 64) return false;
                int sz = EstimateFieldByteSize(tk);
                if (fn is "hashCode" or "_hashCode") { hashOff = uOff; hashUnsigned = tk == MonoTypeU4; sz = 4; }
                else if (fn is "key" or "_key") { keyOff = uOff; keyTk = tk; }
                else if (fn is "value" or "_value")
                {
                    if (tk is not (MonoTypeClass or MonoTypeGenericInst)) return false;
                    valOff = uOff;
                    sz = 8;
                }
                if (sz <= 0) sz = 8;
                if (uOff + sz > maxEnd) maxEnd = uOff + sz;
            }
            if (hashOff < 0 || valOff < 0) return false;
            stride = ((maxEnd + 7) / 8) * 8;
            if (layout.ClassElementSizeOffset >= 0
                && TryReadI32(reader, entriesKlass + (uint)layout.ClassElementSizeOffset, out int exactStride)
                && exactStride >= maxEnd && exactStride <= 128)
                stride = exactStride;
            return stride is >= 16 and <= 128;
        }
    }

    static int TryFindOptionalIntFieldOffset(BoundedReader reader, Il2CppLayout layout, ulong klassPtr, string name, string altName)
    {
        ulong cur = klassPtr;
        for (int depth = 0; depth < 3 && BoundedReader.Pointer(cur); depth++)
        {
            if (TryReadFieldCount(reader, cur, layout, out int fCount) && fCount > 0 && fCount <= 64
                && TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fBase) && BoundedReader.Pointer(fBase))
            {
                for (int i = 0; i < fCount; i++)
                {
                    ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != cur) break;
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldTypeOffset, out ulong tPtr) || !BoundedReader.Pointer(tPtr)) continue;
                    if (!TryReadU16(reader, tPtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                        || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
                    if (!TryReadI8(reader, tPtr + (uint)layout.TypeKindOffset, out sbyte tk) || (byte)tk is not (MonoTypeI4 or MonoTypeU4)) continue;
                    if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff)
                        || fOff < Il2CppObjectHeaderBytes || fOff >= 0x100) continue;
                    string? fn = ReadCString(reader,
                        TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 64);
                    if (string.Equals(fn, name, StringComparison.Ordinal) || string.Equals(fn, altName, StringComparison.Ordinal))
                        return fOff;
                }
            }
            if (layout.ClassParentOffset < 0 || !TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong p)) break;
            cur = p;
        }
        return -1;
    }

    static string? ReadIl2CppString(BoundedReader reader, ulong strPtr)
    {
        if (!BoundedReader.Pointer(strPtr)) return null;
        if (!TryReadI32(reader, strPtr + Il2CppStringLengthOffset, out int len) || len <= 0 || len > 64)
            return null;
        byte[]? raw = reader.Raw(strPtr + Il2CppStringCharsOffset, len * 2);
        if (raw == null) return null;
        string text = Encoding.Unicode.GetString(raw).Trim();
        if (text.Length == 0) return null;
        foreach (char c in text)
        {
            if (char.IsControl(c) || c == '\uFFFD') return null;
        }
        return text;
    }

    static string CleanBackingFieldName(string raw)
    {
        if (raw.Length > 17 && raw[0] == '<')
        {
            int gt = raw.IndexOf('>');
            if (gt > 1) return raw[1..gt];
        }
        return raw;
    }

    static bool IsInventoryCollectionField(string fieldName, string ownerCls, string parentCls)
    {
        string low = CleanBackingFieldName(fieldName).ToLowerInvariant();
        string ownerLow = ownerCls.ToLowerInvariant();
        string parentLow = (parentCls ?? "").ToLowerInvariant();
        if (low.Contains("icon") || low.Contains("view") || low.Contains("panel") || low.Contains("ui")
            || low.Contains("prefab") || low.Contains("sprite") || low.Contains("sound") || low.Contains("audio")
            || low.Contains("effect") || low.Contains("anim") || low.Contains("tip") || low.Contains("shop")
            || low.Contains("drop") || low.Contains("monster") || low.Contains("enemy") || low.Contains("npc")
            || low.Contains("pool") || low.Contains("frame") || low.Contains("button") || low.Contains("text")
            || low.Contains("cfg") || low.Contains("config") || low.Contains("template") || low.Contains("all")
            || low.Contains("random") || low.Contains("spawn")
            || low.Contains("types") || low.Contains("bytype") || low.Contains("category") || low.Contains("categories")
            || low.Contains("summary") || low.Contains("totals") || low.EndsWith("type", StringComparison.Ordinal)
            || low.Contains("makable") || low.Contains("unlock") || low.Contains("research") || low.Contains("reserch")
            || low.Contains("guide") || low.Contains("achieve") || low.Contains("quest") || low.Contains("task")
            || low.Contains("event") || low.Contains("marker") || low.Contains("position")
            || low.Contains("cloth") || low.Contains("outfit") || low.Contains("avatar") || low.Contains("hair")
            || low.Contains("menu") || low.Contains("harness"))
            return false;
        if (ownerLow.Contains("view") || ownerLow.Contains("panel") || ownerLow.Contains("shop")
            || ownerLow.Contains("tip") || ownerLow.Contains("monster") || ownerLow.Contains("enemy")
            || ownerLow.Contains("objectsproperties") || ownerLow.Contains("mapobject"))
            return false;
        // Exclude world/neutral map squads (e.g. DataSquad) that are not owned by a player/hero/party container.
        if (ownerLow.Contains("squad")
            && !ownerLow.Contains("player") && !ownerLow.Contains("hero") && !ownerLow.Contains("party")
            && !parentLow.Contains("player") && !parentLow.Contains("hero") && !parentLow.Contains("party"))
            return false;

        if (low.Contains("bag") || low.Contains("inventory") || low.Contains("pocket") || low.Contains("backpack")
            || low.Contains("storeitem") || low.Contains("storage") || low.Contains("warehouse")
            || low.Contains("item") || low.Contains("prop") || low.Contains("consumable")
            || low.Contains("material") || low.Contains("ammo") || low.Contains("goods")
            || low.Contains("equip") || low.Contains("relic") || low.Contains("card")
            || low.Contains("charm") || low.Contains("talisman") || low.Contains("amulet") || low.Contains("rune")
            || low.Contains("book") || low.Contains("scroll") || low.Contains("tome")
            || low.Contains("treasure") || low.Contains("rare") || low.Contains("artifact") || low.Contains("trinket")
            || low.Contains("potion") || low.Contains("elixir") || low.Contains("herb") || low.Contains("seed")
            || low.Contains("food") || low.Contains("cuisine") || low.Contains("lure") || low.Contains("bait")
            || low.Contains("ore") || low.Contains("mineral") || low.Contains("crystal") || low.Contains("gem")
            || low.Contains("shard") || low.Contains("fragment") || low.Contains("essence") || low.Contains("ornament")
            || low.Contains("accessory") || low.Contains("weapon") || low.Contains("armor") || low.Contains("gear")
            || low.Contains("unit") || low.Contains("army") || low.Contains("squad")
            || low.Contains("troop") || low.Contains("party") || low.Contains("creature")
            || low.Contains("soldier") || low.Contains("roster") || low.Contains("garrison"))
            return true;

        if ((ownerLow.Contains("bag") || ownerLow.Contains("inventory") || ownerLow.Contains("backpack")
                || ownerLow.Contains("storage") || ownerLow.Contains("equip")
                || ownerLow.Contains("party") || ownerLow.Contains("army") || ownerLow.Contains("squad"))
            && (low.Contains("list") || low.Contains("dict") || low.Contains("slot") || low.Contains("data")
                || low.Contains("entries") || low.Contains("part") || low.Contains("stock") || low.Contains("available")))
            return true;

        return false;
    }

    static bool IsLikelyNameCatalogField(string fieldName, string ownerCls, string parentCls)
    {
        string combined = $"{ownerCls}.{parentCls}.{fieldName}".ToLowerInvariant();
        return combined.Contains("cfg") || combined.Contains("config") || combined.Contains("basevo")
            || combined.Contains("prop") || combined.Contains("item") || combined.Contains("table")
            || combined.Contains("dict") || combined.Contains("data") || combined.Contains("manager")
            || combined.Contains("mgr") || combined.Contains("db") || combined.Contains("cache");
    }

    static int ScoreCatalogClass(string clsName)
    {
        string low = clsName.ToLowerInvariant();
        if (low.Contains("prop") || low.Contains("item") || low.Contains("goods") || low.Contains("equip")
            || low.Contains("material") || low.Contains("charm") || low.Contains("talisman") || low.Contains("rare")
            || low.Contains("treasure") || low.Contains("lure") || low.Contains("book") || low.Contains("scroll"))
            return 100;
        if (low.Contains("card") || low.Contains("relic") || low.Contains("consumable") || low.Contains("bag")
            || low.Contains("potion") || low.Contains("food") || low.Contains("cuisine") || low.Contains("ornament")
            || low.Contains("weapon") || low.Contains("armor"))
            return 80;
        if (low.Contains("monster") || low.Contains("skill") || low.Contains("buff") || low.Contains("map") || low.Contains("talk")) return 10;
        return 40;
    }

    static (int Score, string Kind) ScoreQuantityField(string name)
    {
        string low = name.TrimStart('_').ToLowerInvariant();
        if (low.Contains("max") || low.Contains("limit") || low.Contains("cost") || low.Contains("price")
            || low.Contains("need") || low.Contains("req") || low.Contains("rate") || low.Contains("ratio")
            || low.Contains("weight") || low.Contains("speed") || low.Contains("time") || low.Contains("frame")
            || low.Contains("index") || low.Contains("slot") || low.Contains("seed") || low.Contains("type")
            || low.Contains("level") || low.Contains("exp") || low.Contains("luck") || low.Contains("id")
            || low.StartsWith("custom", StringComparison.Ordinal))
            return (0, "");

        if (low is "count" or "num" or "number" or "amount" or "qty" or "quantity" or "stack" or "stacks" or "stackcount"
            or "curcount" or "remaincount" or "itemcount" or "pile" or "charges" or "uses" or "ammo"
            or "leftcount" or "owncount" or "hascount" or "totalcount"
            or "unitcount" or "troopcount" or "soldiers" or "creatures" or "armycount")
            return (100, "count");
        if (low.EndsWith("count", StringComparison.Ordinal) || low.EndsWith("amount", StringComparison.Ordinal)
            || low.EndsWith("num", StringComparison.Ordinal) || low.EndsWith("stack", StringComparison.Ordinal)
            || low.EndsWith("stacks", StringComparison.Ordinal))
            return (80, "count");
        if (low is "dura" or "durability" or "curdura" or "currentdurability" or "remaindura" or "usecount")
            return (60, "dura");
        return (0, "");
    }

    static int ScoreItemIdField(string name)
    {
        string low = name.TrimStart('_').ToLowerInvariant();
        return low switch
        {
            "baseid" or "itemid" or "propid" or "cfgid" or "configid" or "templateid" or "goodsid" or "cardid" => 100,
            "id" => 70,
            _ => 0
        };
    }

    static bool IsMaxStackOrDuraField(string name)
    {
        string low = name.TrimStart('_').ToLowerInvariant();
        return low is "maxcount" or "maxstack" or "maxstacksize" or "stackmax" or "duramax" or "maxdura" or "maxdurability" or "maxamount";
    }

    static int ScoreItemNameField(string name)
    {
        string low = name.TrimStart('_').ToLowerInvariant();
        if (low.Contains("en") || low.Contains("icon") || low.Contains("res") || low.Contains("prefab")
            || low.Contains("sound") || low.Contains("path") || low.Contains("desc"))
            return 0;
        return low switch
        {
            "name" or "itemname" or "displayname" or "propname" or "cnname" or "zhname" or "unitname" => 100,
            "sid" or "configsid" or "unitsid" or "itemsid" => 85,
            "title" => 70,
            "readableid" or "itemkey" or "locakey" or "unitid" or "id" => 60,
            _ => 0
        };
    }

    static int ContainerPriority(string collectionField)
    {
        string low = CleanBackingFieldName(collectionField).ToLowerInvariant();
        if (low.Contains("sharedstore") || low.Contains("warehouse") || low.Contains("depot")) return 50;
        if (low.Contains("store") || low.Contains("storage") || low.Contains("bank") || low.Contains("stash")
            || low.Contains("vault") || low.Contains("chest")) return 40;
        if (low.Contains("card")) return 30;
        if (low.Contains("lure") || low.Contains("bait")) return 28;
        if (low.Contains("book") || low.Contains("scroll") || low.Contains("tome")) return 24;
        if (low.Contains("equip") || low.Contains("wear") || low.Contains("gear")) return 20;
        if (low.Contains("charm") || low.Contains("talisman") || low.Contains("amulet") || low.Contains("rune")) return 12;
        if (low.Contains("rare") || low.Contains("treasure") || low.Contains("artifact")) return 11;
        if (low.Contains("pocket") || low.Contains("hotbar") || low.Contains("quick") || low.Contains("belt")) return 10;
        if (low.Contains("material")) return 8;
        if (low.Contains("unit") || low.Contains("army") || low.Contains("squad") || low.Contains("troop") || low.Contains("party")) return 5;
        if (low.Contains("bag") || low.Contains("backpack") || low.Contains("inventory")) return 0;
        return 15;
    }

    static int ContainerEvidenceRank(string collectionField) => ContainerPriority(collectionField) switch
    {
        0 => 14,
        <= 10 => 13,
        <= 20 => 12,
        <= 30 => 11,
        <= 40 => 10,
        _ => 9
    };

    static string FormatBagGroupLabel(string collectionField)
    {
        string low = CleanBackingFieldName(collectionField).ToLowerInvariant();
        if (low.Contains("unit") || low.Contains("army") || low.Contains("squad") || low.Contains("troop") || low.Contains("party")) return "部队 / 兵种";
        if (low.Contains("pocket")) return "快捷栏道具";
        if (low.Contains("sharedstore") || low.Contains("warehouse")) return "共享仓库";
        if (low.Contains("store") || low.Contains("storage")) return "仓库道具";
        if (low.Contains("material")) return "材料 / 素材";
        if (low.Contains("charm") || low.Contains("talisman") || low.Contains("amulet") || low.Contains("rune")) return "符咒 / 护符";
        if (low.Contains("book") || low.Contains("scroll") || low.Contains("tome")) return "秘籍 / 卷轴";
        if (low.Contains("rare") || low.Contains("treasure") || low.Contains("artifact") || low.Contains("relic")) return "珍宝 / 稀有道具";
        if (low.Contains("lure") || low.Contains("bait") || low.Contains("potion") || low.Contains("consumable") || low.Contains("food")) return "消耗品 / 道具";
        if (low.Contains("equip")) return "装备栏";
        if (low.Contains("card")) return "卡牌/道具";
        return "背包道具";
    }
}
