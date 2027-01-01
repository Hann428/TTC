// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;

namespace CheatL.GodotProbe;

internal sealed record Unreal427Property(string Name, string Type, int Offset, int ElementSize, int ArraySize, ulong Descriptor);
internal sealed record Unreal427FlattenedScalar(string RelativePath, int ByteOffset, Unreal427Property Property,
    NumberKind Kind, byte[] Bytes, double Value);
internal sealed record Unreal427MapEntry(string Key, ulong ValueAddress, IReadOnlyList<Godot4MemoryGuard>? KeyGuards = null);
internal sealed record Unreal427Map(Unreal427Property ValueProperty, IReadOnlyList<Unreal427MapEntry> Entries,
    IReadOnlyList<Godot4MemoryGuard> Guards);
internal sealed record Unreal427SubsystemEntry(Unreal427Object Instance, string ClassName, string PackageName,
    IReadOnlyList<Godot4MemoryGuard> Guards);
internal sealed record Unreal427Boolean(Unreal427Property Field, byte[] Bytes);
internal sealed record Unreal427FunctionIndex(Unreal427Object Class, ulong First,
    IReadOnlyList<(string Name, Unreal427Object Method)> Methods);
internal sealed record Unreal427PropertyIndex(Unreal427Object Class, ulong First, int Size,
    IReadOnlyList<Unreal427Property> Fields);
internal sealed record Unreal427Object(ulong Address, int Index, int Serial, ulong Class, ulong Outer,
    uint NameId, uint NameNumber, uint Flags)
{
    internal bool IsInstance => (Flags & 0x18030) == 0; // default, archetype, or being destroyed
}

internal sealed record UnrealPropertyLayout(
    bool TaggedOwner,
    int NextOffset,
    int NameOffset,
    int ArrayDimOffset,
    int ElementSizeOffset,
    int PropertyFlagsOffset,
    int OffsetInternalOffset,
    int TailOffset,
    bool TailVerified = false)
{
    internal int FieldReadSize => Math.Max(
        Math.Max(OffsetInternalOffset + sizeof(int), PropertyFlagsOffset + sizeof(ulong)),
        Math.Max(NameOffset + 2 * sizeof(uint), NextOffset + sizeof(ulong)));

    internal bool MatchesOwner(byte[] entry, ulong expectedOwner, bool expectUObject)
    {
        ulong rawOwner = BoundedReader.U64(entry, 16);
        if (TaggedOwner)
            return (rawOwner & ~1UL) == expectedOwner && (rawOwner & 1UL) == (expectUObject ? 1UL : 0UL);
        return rawOwner == expectedOwner && entry[24] == (byte)(expectUObject ? 1 : 0);
    }
}

// Win64 cooked UE 4.25-4.27 and UE 5.0-5.5 use UStruct base chain and standard or case-preserving FName ABI,
// with runtime-calibrated FField/FProperty offsets for UE4/UE5 FFieldVariant and tail shifts.
internal sealed class Unreal427Reflection(Unreal427Runtime runtime, BoundedReader reader,
    Dictionary<ulong, Unreal427FunctionIndex>? functionIndex = null,
    Dictionary<ulong, Unreal427PropertyIndex>? propertyIndex = null,
    UnrealPropertyLayout? propertyLayout = null)
{
    const int ObjectsPerChunk = 65536;
    const int SlotsPerRead = 1024;
    const int MaximumProperties = 1024;
    const int MaximumClassDepth = 48;
    const uint Retiring = 0x30000000; // EInternalObjectFlags::Unreachable | PendingKill

    int ObjectBias => runtime.Names.CasePreserving ? 8 : 0;
    int ObjectHeaderSize => runtime.Names.CasePreserving ? 48 : 40;
    int ItemSerialOffset => runtime.ItemStride >= 24 ? 16 : 12;
    int ItemGuardSize => Math.Min(runtime.ItemStride, 20);
    int NextFieldOffset => 40 + ObjectBias;
    int SuperStructOffset => 64 + ObjectBias;
    int ChildrenOffset => 72 + ObjectBias;
    int ChildPropertiesOffset => 80 + ObjectBias;
    int PropertiesSizeOffset => 88 + ObjectBias;
    int ScriptArrayOffset => 96 + ObjectBias;
    int NameNumberOffset => runtime.Names.CasePreserving ? 8 : 4;

    static readonly UnrealPropertyLayout[] CandidateLayouts =
    [
        // Classic UE 4.25 - 4.27 & UE 5.0 (16-byte FFieldVariant, Offset@0x4C, Tail@0x78)
        new(TaggedOwner: false, NextOffset: 32, NameOffset: 40, ArrayDimOffset: 56, ElementSizeOffset: 60,
            PropertyFlagsOffset: 64, OffsetInternalOffset: 76, TailOffset: 120),
        // Compact UE 5.1 - 5.5 (8-byte tagged FFieldVariant, Offset@0x44, Tail@0x70)
        new(TaggedOwner: true, NextOffset: 24, NameOffset: 32, ArrayDimOffset: 48, ElementSizeOffset: 52,
            PropertyFlagsOffset: 56, OffsetInternalOffset: 68, TailOffset: 112),
        // Compact UE 5.3 - 5.5 with shifted Offset_Internal@0x4C (ArrayDim@48, ElementSize@52, Offset@76, Tail@120)
        new(TaggedOwner: true, NextOffset: 24, NameOffset: 32, ArrayDimOffset: 48, ElementSizeOffset: 52,
            PropertyFlagsOffset: 56, OffsetInternalOffset: 76, TailOffset: 120),
        // Compact UE 5.x with +8 FProperty body shift (ArrayDim@56, ElementSize@60, Offset@76, Tail@120)
        new(TaggedOwner: true, NextOffset: 24, NameOffset: 32, ArrayDimOffset: 56, ElementSizeOffset: 60,
            PropertyFlagsOffset: 64, OffsetInternalOffset: 76, TailOffset: 120),
        // Compact UE 5.x with +4 shift before Offset_Internal
        new(TaggedOwner: true, NextOffset: 24, NameOffset: 32, ArrayDimOffset: 48, ElementSizeOffset: 52,
            PropertyFlagsOffset: 56, OffsetInternalOffset: 72, TailOffset: 116),
        // Classic 16-byte FFieldVariant with +4 shift before Offset_Internal
        new(TaggedOwner: false, NextOffset: 32, NameOffset: 40, ArrayDimOffset: 56, ElementSizeOffset: 60,
            PropertyFlagsOffset: 64, OffsetInternalOffset: 80, TailOffset: 124),
        // Classic 16-byte FFieldVariant with compact FProperty body
        new(TaggedOwner: false, NextOffset: 32, NameOffset: 40, ArrayDimOffset: 52, ElementSizeOffset: 56,
            PropertyFlagsOffset: 60, OffsetInternalOffset: 72, TailOffset: 116),
    ];

    static readonly int[] CandidateTailOffsets = [112, 120, 128, 116, 124, 104, 136];
    static readonly HashSet<string> CalibrationEngineNames = new(StringComparer.Ordinal)
    {
        "GameInstance", "WorldSettings", "PlayerController", "Controller",
        "Actor", "Pawn", "GameViewportClient", "GameEngine"
    };
    static readonly HashSet<string> CalibrationCoreStructNames = new(StringComparer.Ordinal)
    {
        "Vector", "LinearColor"
    };

    readonly Dictionary<ulong, IReadOnlyList<Unreal427Object>?> ancestors = [];
    readonly Dictionary<ulong, IReadOnlyList<Unreal427Property>?> declared = [];
    readonly Dictionary<ulong, (int Size, IReadOnlyList<Unreal427Property> Fields)?> structures = [];
    readonly Dictionary<ulong, Unreal427FunctionIndex> functions = functionIndex ?? [];
    UnrealPropertyLayout? calibratedLayout = propertyLayout;
    bool scannedCalibrationStructs;
    int? objectCount;
    ulong? transientPackageAddress;

    internal UnrealPropertyLayout? CalibratedLayout => calibratedLayout;
    internal int ObjectHeaderBytes => ObjectHeaderSize;
    internal int ObjectCountTotal => ObjectCount();

    internal int? ClassPropertiesSize(ulong classAddress)
    {
        if (!BoundedReader.Pointer(classAddress)
            || reader.Read(classAddress + (uint)PropertiesSizeOffset, sizeof(int)) is not { Length: 4 } bytes)
            return null;
        int size = BitConverter.ToInt32(bytes);
        return size >= ObjectHeaderSize && size <= 1048576 ? size : null;
    }

    internal bool IsTransientPackage(ulong address)
    {
        if (address == 0) return false;
        if (transientPackageAddress is { } known) return address == known;
        if (ReadObject(address) is { NameNumber: 0 } pkg && Name(pkg) == "/Engine/Transient")
        {
            transientPackageAddress = address;
            return true;
        }
        return false;
    }

    internal IReadOnlyDictionary<string, ulong>? FindNativeClasses(params string[] expected)
    {
        if (expected.Length == 0) return null;
        var requested = expected.ToHashSet(StringComparer.Ordinal);
        var classes = new Dictionary<string, ulong>(StringComparer.Ordinal);
        var classTypes = new Dictionary<ulong, bool>();
        var objectHeader = new byte[ObjectHeaderSize];
        int consecutiveFailures = 0;
        foreach (var (index, address, _) in LiveSlots())
        {
            if (!reader.RawInto(address, objectHeader, objectHeader.Length))
            {
                if (++consecutiveFailures >= 64) return null;
                continue;
            }
            consecutiveFailures = 0;
            if (BoundedReader.U32(objectHeader, 12) != (uint)index)
                continue;
            ulong type = BoundedReader.U64(objectHeader, 16);
            if (!classTypes.TryGetValue(type, out bool native))
            {
                native = IsNativeClassType(type);
                classTypes.Add(type, native);
            }
            if (!native || runtime.Names.Resolve(reader, BoundedReader.U32(objectHeader, 24)) is not { } name
                || !requested.Contains(name))
                continue;
            if (!classes.TryAdd(name, address)) return null;
            if (classes.Count == requested.Count) break;
        }
        return classes.Count == requested.Count ? classes : null;
    }

    bool IsNativeClassType(ulong address) => BoundedReader.Pointer(address)
        && reader.Read(address + 24, sizeof(uint)) is { } header
        && runtime.Names.Resolve(reader, BoundedReader.U32(header)) == "Class";

    IEnumerable<(int Index, ulong Address, int Serial)> LiveSlots(int startSlot = 0, int maxSlots = int.MaxValue)
    {
        int total = ObjectCount();
        ulong chunks = reader.Q(runtime.ObjectTable);
        if (total == 0 || !BoundedReader.Pointer(chunks)) throw new InvalidDataException("Unreadable Unreal registry.");
        int end = (int)Math.Min((long)total, (long)Math.Max(0, startSlot) + maxSlots);
        for (int index = Math.Max(0, startSlot); index < end;)
        {
            ulong chunk = reader.Q(chunks + (uint)(index / ObjectsPerChunk) * sizeof(ulong));
            if (!BoundedReader.Pointer(chunk)) throw new InvalidDataException("Unreadable Unreal registry chunk.");
            int slot = index % ObjectsPerChunk;
            int count = Math.Min(Math.Min(SlotsPerRead, ObjectsPerChunk - slot), end - index);
            if (reader.Raw(chunk + (uint)(slot * runtime.ItemStride), count * runtime.ItemStride) is not { } rows)
                throw new InvalidDataException("Unable to complete the Unreal registry sample.");
            for (int i = 0; i < count; i++)
            {
                int offset = i * runtime.ItemStride;
                ulong address = BoundedReader.U64(rows, offset);
                uint flags = BoundedReader.U32(rows, offset + sizeof(ulong));
                if ((flags & Retiring) == 0 && BoundedReader.Pointer(address))
                    yield return (index + i, address, BitConverter.ToInt32(rows, offset + ItemSerialOffset));
            }
            index += count;
        }
    }

    internal Unreal427Object? ReadObject(ulong address, List<Godot4MemoryGuard>? guards = null)
    {
        if (!BoundedReader.Pointer(address)
            || reader.Read(address, ObjectHeaderSize) is not { } header)
            return null;
        int index = BitConverter.ToInt32(header, 12);
        if (index < 0 || index >= ObjectCount())
            return null;
        ulong chunks = reader.Q(runtime.ObjectTable);
        if (!BoundedReader.Pointer(chunks)) return null;
        ulong chunk = reader.Q(chunks + (uint)(index / ObjectsPerChunk) * sizeof(ulong));
        if (!BoundedReader.Pointer(chunk)) return null;
        ulong slot = chunk + (uint)((index % ObjectsPerChunk) * runtime.ItemStride);
        if (reader.Read(slot, ItemGuardSize) is not { } item || BoundedReader.U64(item) != address
            || (BoundedReader.U32(item, 8) & Retiring) != 0)
            return null;
        guards?.Add(new(address + 12, header[12..]));
        guards?.Add(new(slot, item));
        return ObjectFromHeader(address, index, BitConverter.ToInt32(item, ItemSerialOffset), header);
    }

    int ObjectCount()
    {
        if (objectCount is { } cached) return cached;
        if (reader.Read(runtime.ObjectTable + 16, 8) is not { } data) return 0;
        int capacity = BitConverter.ToInt32(data), current = BitConverter.ToInt32(data, 4);
        objectCount = current > 0 && current <= capacity && capacity <= 512 * ObjectsPerChunk ? current : 0;
        return objectCount.Value;
    }

    Unreal427Object ObjectFromHeader(ulong address, int index, int serial, byte[] header) =>
        new(address, index, serial, BoundedReader.U64(header, 16), BoundedReader.U64(header, 32 + ObjectBias),
            BoundedReader.U32(header, 24), BoundedReader.U32(header, 24 + NameNumberOffset), BoundedReader.U32(header, 8));

    internal string? Name(Unreal427Object value) => ResolveName(value.NameId, value.NameNumber);

    string? ResolveName(uint id, uint number)
    {
        if (number > int.MaxValue || runtime.Names.Resolve(reader, id) is not { } name) return null;
        return number == 0 ? name : FormattableString.Invariant($"{name}_{number - 1}");
    }

    internal IReadOnlyList<Unreal427Object>? FindEngineInstances(string type, int maximum) =>
        FindEngineInstancesInRange(type, maximum, 0, int.MaxValue);

    internal IReadOnlyList<Unreal427Object>? FindEngineInstancesInRange(string type, int maximum, int startSlot, int endSlot)
    {
        if (maximum <= 0 || endSlot <= startSlot) return null;
        var result = new List<Unreal427Object>();
        var types = new Dictionary<ulong, bool>();
        var header = new byte[ObjectHeaderSize];
        int consecutiveFailures = 0;
        int maxCount = endSlot == int.MaxValue ? int.MaxValue : endSlot - startSlot;
        foreach (var (index, address, serial) in LiveSlots(startSlot, maxCount))
        {
            if (!reader.RawInto(address, header, header.Length))
            {
                if (++consecutiveFailures >= 64) return null;
                continue;
            }
            consecutiveFailures = 0;
            if (BoundedReader.U32(header, 12) != (uint)index) continue;
            var value = ObjectFromHeader(address, index, serial, header);
            if (!value.IsInstance) continue;
            if (!types.TryGetValue(value.Class, out bool matches))
            {
                matches = IsEngineType(value, type);
                types.Add(value.Class, matches);
            }
            if (!matches) continue;
            if (result.Count == maximum) return null;
            result.Add(value);
        }
        return result;
    }

    // Fast path for large UE4/UE5 worlds: locate global UEngine* (GEngine) pointers directly in writable .data sections
    // and verify each candidate back through GUObjectArray before checking its class hierarchy.
    internal IReadOnlyList<Unreal427Object>? FindGlobalEngineInstances(string type, int maximum)
    {
        if (maximum <= 0 || runtime.DataRegions is not { Count: > 0 } regions) return null;
        int total = ObjectCount();
        if (total <= 0) return null;
        ulong chunks = reader.Q(runtime.ObjectTable);
        if (!BoundedReader.Pointer(chunks)) return null;

        const int blockSize = 64 * 1024;
        const int maxUniquePointers = 65536;
        const long maxReadBytes = 10L * 1024 * 1024;
        const double maxElapsedMs = 450;
        long startBytes = reader.Bytes;
        double startTime = reader.Watch.Elapsed.TotalMilliseconds;

        var seen = new HashSet<ulong>();
        var result = new List<Unreal427Object>();
        var types = new Dictionary<ulong, bool>();
        var header = new byte[ObjectHeaderSize];

        foreach (var region in regions)
        {
            for (int offset = 0; offset <= region.Length - sizeof(ulong); offset += blockSize)
            {
                if (reader.Bytes - startBytes >= maxReadBytes
                    || reader.Watch.Elapsed.TotalMilliseconds - startTime >= maxElapsedMs
                    || seen.Count >= maxUniquePointers)
                    return result;
                int len = Math.Min(blockSize, region.Length - offset);
                if (reader.Raw(region.Address + (uint)offset, len) is not { } bytes) continue;
                for (int slot = 0; slot <= bytes.Length - sizeof(ulong); slot += sizeof(ulong))
                {
                    ulong ptr = BoundedReader.U64(bytes, slot);
                    if (!BoundedReader.Pointer(ptr) || (ptr & 7UL) != 0) continue;
                    if (runtime.ImageEnd > runtime.ImageStart && ptr >= runtime.ImageStart && ptr < runtime.ImageEnd) continue;
                    if (!seen.Add(ptr)) continue;
                    if (seen.Count >= maxUniquePointers || reader.Bytes - startBytes >= maxReadBytes
                        || reader.Watch.Elapsed.TotalMilliseconds - startTime >= maxElapsedMs)
                        return result;
                    if (!reader.RawInto(ptr, header, header.Length)) continue;
                    int idx = BitConverter.ToInt32(header, 12);
                    if ((uint)idx >= (uint)total) continue;
                    uint flags = BoundedReader.U32(header, 8);
                    if ((flags & 0x18030) != 0) continue;
                    ulong cls = BoundedReader.U64(header, 16);
                    if (!BoundedReader.Pointer(cls)) continue;
                    if (ReadObject(ptr) is not { IsInstance: true } verified) continue;
                    if (!types.TryGetValue(verified.Class, out bool matches))
                    {
                        matches = IsEngineType(verified, type);
                        types.Add(verified.Class, matches);
                    }
                    if (!matches) continue;
                    if (result.Count == maximum) return null;
                    result.Add(verified);
                }
            }
        }
        return result;
    }

    internal bool IsEngineType(Unreal427Object value, string type) =>
        Ancestors(value.Class)?.Any(item => IsNativeType(item, type, "/Script/Engine")) == true;

    internal bool IsOwnedSubobject(Unreal427Object parent, Unreal427Object candidate, ulong alternateOwnerAddress = 0,
        bool allowTransient = false)
    {
        if (!candidate.IsInstance || IsClassMetadata(candidate.Class)) return false;
        bool directOwner = candidate.Outer == parent.Address
            || (alternateOwnerAddress != 0 && candidate.Outer == alternateOwnerAddress);
        bool transientOwner = !directOwner && allowTransient && IsTransientPackage(candidate.Outer);
        if (!directOwner && !transientOwner) return false;
        if (transientOwner)
        {
            return !IsEngineType(candidate, "Actor")
                && !IsEngineType(candidate, "World")
                && !IsEngineType(candidate, "Level")
                && !IsEngineType(candidate, "Controller")
                && !IsEngineType(candidate, "PlayerState");
        }
        return IsEngineType(candidate, "ActorComponent")
            || (!IsEngineType(candidate, "Actor")
                && !IsEngineType(candidate, "World")
                && !IsEngineType(candidate, "Level"));
    }

    // Generic UE 4.22-5.5 FObjectSubsystemCollection discovery on UWorld and UGameInstance.
    // Locates the embedded TMap<UClass*, USubsystem*> structurally via the triple invariant:
    // valid FScriptSparseArray header + every sampled entry has key == val->Class && val->Outer == owner.
    internal IReadOnlyList<Unreal427SubsystemEntry> ReadSubsystemCollection(Unreal427Object owner)
    {
        int propSize = ClassPropertiesSize(owner.Class) ?? 0xA00;
        int scanBytes = Math.Clamp(propSize + 64, 0x200, 0x1800);
        if (reader.Read(owner.Address, scanBytes) is not { Length: >= 0x80 } ownerBytes)
            return [];

        for (int off = ObjectHeaderSize; off <= ownerBytes.Length - 56; off += sizeof(ulong))
        {
            ulong data = BoundedReader.U64(ownerBytes, off);
            int arrayNum = BitConverter.ToInt32(ownerBytes, off + 8);
            int arrayMax = BitConverter.ToInt32(ownerBytes, off + 12);
            ulong secondaryBits = BoundedReader.U64(ownerBytes, off + 32);
            int numBits = BitConverter.ToInt32(ownerBytes, off + 40);
            int maxBits = BitConverter.ToInt32(ownerBytes, off + 44);
            int firstFree = BitConverter.ToInt32(ownerBytes, off + 48);
            int numFree = BitConverter.ToInt32(ownerBytes, off + 52);

            if (arrayNum is < 2 or > 256 || arrayMax < arrayNum || arrayMax > Math.Max(64, 4 * 256)
                || numBits != arrayNum || maxBits < numBits || maxBits > Math.Max(128, 4 * 256)
                || numFree < 0 || numFree > arrayNum
                || (numFree == 0 ? firstFree != -1 : (firstFree < 0 || firstFree >= arrayNum))
                || !BoundedReader.Pointer(data))
                continue;

            int activeCount = arrayNum - numFree;
            if (activeCount < 2) continue;

            byte[] bitBytes;
            int bitBaseOffset;
            Godot4MemoryGuard? secondaryGuard = null;
            if (maxBits <= 128 && secondaryBits == 0)
            {
                bitBytes = ownerBytes;
                bitBaseOffset = off + 16;
            }
            else if (maxBits > 128 && BoundedReader.Pointer(secondaryBits))
            {
                int words = (numBits + 31) / 32;
                if (reader.Read(secondaryBits, words * sizeof(uint)) is not { } secondary) continue;
                bitBytes = secondary;
                bitBaseOffset = 0;
                secondaryGuard = new(secondaryBits, secondary);
            }
            else continue;

            var allocated = new List<int>(activeCount);
            for (int slot = 0; slot < arrayNum; slot++)
            {
                uint word = BoundedReader.U32(bitBytes, bitBaseOffset + (slot >> 5) * sizeof(uint));
                if ((word & (1u << (slot & 31))) != 0) allocated.Add(slot);
            }
            if (allocated.Count != activeCount) continue;

            const int entryStride = 24; // UClass* Key(8) + USubsystem* Value(8) + HashNextId(4) + HashIndex(4)
            if (reader.Read(data, arrayNum * entryStride) is not { } entriesRaw) continue;

            // Verify sample entries against the triple invariant before accepting this TMap.
            int sampleLimit = Math.Min(allocated.Count, 12);
            int verified = 0;
            bool rejected = false;
            for (int i = 0; i < sampleLimit; i++)
            {
                int slot = allocated[i];
                ulong key = BoundedReader.U64(entriesRaw, slot * entryStride);
                ulong val = BoundedReader.U64(entriesRaw, slot * entryStride + 8);
                if (!BoundedReader.Pointer(key) || !BoundedReader.Pointer(val)) { rejected = true; break; }
                if (ReadObject(val) is not { IsInstance: true } valObj || valObj.Class != key || valObj.Outer != owner.Address)
                {
                    rejected = true;
                    break;
                }
                if (!IsClassMetadata(key))
                {
                    if (ReadObject(key) is not { } keyObj || !IsClassMetadata(keyObj.Class))
                    {
                        rejected = true;
                        break;
                    }
                }
                verified++;
            }
            if (rejected || verified < 2) continue;

            var baseGuards = new List<Godot4MemoryGuard>
            {
                new(owner.Address + (uint)off, ownerBytes[off..(off + 56)])
            };
            if (secondaryGuard != null) baseGuards.Add(secondaryGuard);

            var results = new List<Unreal427SubsystemEntry>(allocated.Count);
            foreach (int slot in allocated)
            {
                int byteOff = slot * entryStride;
                ulong key = BoundedReader.U64(entriesRaw, byteOff);
                ulong val = BoundedReader.U64(entriesRaw, byteOff + 8);
                if (!BoundedReader.Pointer(key) || !BoundedReader.Pointer(val)) continue;
                var itemGuards = new List<Godot4MemoryGuard>(baseGuards)
                {
                    new(data + (uint)byteOff, entriesRaw[byteOff..(byteOff + 16)])
                };
                if (ReadObject(val, itemGuards) is not { IsInstance: true } valObj
                    || valObj.Class != key || valObj.Outer != owner.Address)
                    continue;
                if (ReadObject(key) is not { } keyObj || Name(keyObj) is not { Length: > 0 } className)
                    continue;
                string pkgName = ReadObject(keyObj.Outer) is { } pkgObj ? (Name(pkgObj) ?? "") : "";
                results.Add(new(valObj, className, pkgName, itemGuards));
            }
            if (results.Count >= 2) return results;
        }
        return [];
    }

    bool IsNativeType(Unreal427Object value, string name, string package) =>
        value.NameNumber == 0 && Name(value) == name
        && ReadObject(value.Outer) is { } outer && outer.NameNumber == 0 && Name(outer) == package;

    IReadOnlyList<Unreal427Object>? Ancestors(ulong type)
    {
        if (ancestors.TryGetValue(type, out var cached)) return cached;
        var result = ReadAncestors(type);
        ancestors.Add(type, result);
        return result;
    }

    IReadOnlyList<Unreal427Object>? ReadAncestors(ulong type)
    {
        var result = new List<Unreal427Object>();
        var visited = new HashSet<ulong>();
        while (type != 0)
        {
            if (visited.Count == MaximumClassDepth || !visited.Add(type) || ReadObject(type) is not { } entry
                || !IsClassMetadata(entry.Class) || ReadPointer(type + (uint)SuperStructOffset) is not { } super)
                return null;
            result.Add(entry);
            type = super;
        }
        return result;
    }

    bool IsClassMetadata(ulong address)
    {
        for (int depth = 0; depth < MaximumClassDepth; depth++)
        {
            if (ReadObject(address) is not { } type) return false;
            if (IsNativeType(type, "Class", "/Script/CoreUObject")) return true;
            address = ReadPointer(address + (uint)SuperStructOffset) ?? 0;
        }
        return false;
    }

    ulong? ReadPointer(ulong address) => reader.Read(address, sizeof(ulong)) is { } data
        ? BoundedReader.U64(data) : null;

    internal ulong? Reference(Unreal427Object value, string name, List<Godot4MemoryGuard>? guards = null)
        => Property(value, name) is { } field ? Reference(value, field, guards) : null;

    internal ulong? Reference(Unreal427Object value, Unreal427Property field, List<Godot4MemoryGuard>? guards = null) =>
        Reference(value.Address, field, guards);

    internal ulong? Reference(ulong container, Unreal427Property field, List<Godot4MemoryGuard>? guards = null) =>
        field is { Type: "ObjectProperty", ArraySize: 1, ElementSize: sizeof(ulong) }
            ? ReadGuardedPointer(container + (uint)field.Offset, guards) : null;

    ulong? ReadGuardedPointer(ulong address, List<Godot4MemoryGuard>? guards)
    {
        if (guards == null) return ReadPointer(address);
        if (reader.Read(address, sizeof(ulong)) is not { } bytes) return null;
        guards.Add(new(address, bytes));
        return BoundedReader.U64(bytes);
    }

    internal (NumberKind Kind, byte[] Bytes, double Value)? Scalar(Unreal427Object value, Unreal427Property field,
        out bool unreadable) => Scalar(value.Address, field, out unreadable);

    internal (NumberKind Kind, byte[] Bytes, double Value)? Scalar(ulong container, Unreal427Property field, out bool unreadable)
    {
        unreadable = false;
        if (field.ArraySize != 1) return null;
        NumberKind? kind = (field.Type, field.ElementSize) switch
        {
            ("FloatProperty", 4) => NumberKind.Float32,
            ("DoubleProperty", 8) => NumberKind.Float64,
            ("IntProperty", 4) => NumberKind.Int32,
            ("Int64Property", 8) => NumberKind.Int64,
            ("Int16Property", 2) => NumberKind.Int16,
            ("UInt16Property", 2) => NumberKind.UInt16,
            ("ByteProperty", 1) => NumberKind.Byte,
            _ => null
        };
        if (kind == null) return null;
        if (reader.Read(container + (uint)field.Offset, field.ElementSize) is not { } bytes)
        {
            unreadable = true;
            return null;
        }
        double number = kind switch
        {
            NumberKind.Float32 => BitConverter.ToSingle(bytes),
            NumberKind.Float64 => BitConverter.ToDouble(bytes),
            NumberKind.Int64 => BitConverter.ToInt64(bytes),
            NumberKind.Int16 => BitConverter.ToInt16(bytes),
            NumberKind.UInt16 => BitConverter.ToUInt16(bytes),
            NumberKind.Byte => bytes[0],
            _ => BitConverter.ToInt32(bytes)
        };
        return double.IsFinite(number) ? (kind.Value, bytes, number) : null;
    }

    internal (string FieldType, byte[] Bytes, double Value, bool IsInteger, double Min, double Max)? ExtendedUnsignedOrSignedScalar(
        ulong container, Unreal427Property field, out bool unreadable)
    {
        unreadable = false;
        if (field.ArraySize != 1) return null;
        (string typeName, double min, double max)? spec = (field.Type, field.ElementSize) switch
        {
            ("UInt32Property", 4) => ("UInt32", 0d, uint.MaxValue),
            ("UInt64Property", 8) => ("UInt64", 0d, 9_007_199_254_740_991d),
            ("Int8Property", 1) => ("SByte", sbyte.MinValue, sbyte.MaxValue),
            _ => null
        };
        if (spec == null) return null;
        if (reader.Read(container + (uint)field.Offset, field.ElementSize) is not { } bytes)
        {
            unreadable = true;
            return null;
        }
        double value = spec.Value.typeName switch
        {
            "UInt32" => BitConverter.ToUInt32(bytes),
            "UInt64" => BitConverter.ToUInt64(bytes),
            _ => unchecked((sbyte)bytes[0])
        };
        return double.IsFinite(value) ? (spec.Value.typeName, bytes, value, true, spec.Value.min, spec.Value.max) : null;
    }

    internal (ulong Address, byte[] Bytes, byte BitMask)? BoolStorage(
        ulong container, Unreal427Property field, ICollection<Godot4MemoryGuard>? guards = null)
    {
        if (field is not { Type: "BoolProperty", ArraySize: 1, ElementSize: 1 })
            return null;
        var layout = EnsureLayoutForDescriptor(field.Descriptor);
        if (layout == null) return null;
        if (!layout.TailVerified)
        {
            TryVerifyTailOffset([field]);
            layout = calibratedLayout!;
        }
        if (reader.Read(field.Descriptor + (uint)layout.TailOffset, 4) is not { Length: 4 } mask)
            return null;
        // Full-byte bool (C++ `bool` / Blueprint bool): [FieldSize=1, ByteOffset=0, ByteMask=1, FieldMask=255]
        if (mask is [1, 0, 1, 255])
        {
            ulong addr = container + (uint)field.Offset;
            if (reader.Read(addr, 1) is not ([0 or 1] and var fullBytes)) return null;
            guards?.Add(new(field.Descriptor + (uint)layout.TailOffset, mask));
            return (addr, fullBytes, 0);
        }
        // Single-bit C++ bitfield bool (e.g. `uint8 bGodMode : 1;`): [FieldSize=1, ByteOffset, ByteMask (power of 2), FieldMask == ByteMask]
        byte fieldSize = mask[0], byteOffset = mask[1], byteMask = mask[2], fieldMask = mask[3];
        if (fieldSize == 1 && byteMask != 0 && fieldMask == byteMask && (byteMask & (byteMask - 1)) == 0)
        {
            ulong addr = container + (uint)field.Offset + byteOffset;
            if (reader.Read(addr, 1) is not { Length: 1 } bitBytes) return null;
            guards?.Add(new(field.Descriptor + (uint)layout.TailOffset, mask));
            return (addr, bitBytes, byteMask);
        }
        return null;
    }

    internal byte[]? FullByteBool(ulong container, Unreal427Property field, ICollection<Godot4MemoryGuard>? guards = null)
    {
        if (field is not { Type: "BoolProperty", ArraySize: 1, ElementSize: 1 })
            return null;
        var layout = EnsureLayoutForDescriptor(field.Descriptor);
        if (layout == null) return null;
        if (!layout.TailVerified)
        {
            TryVerifyTailOffset([field]);
            layout = calibratedLayout!;
        }
        if (reader.Read(field.Descriptor + (uint)layout.TailOffset, 4) is not ([1, 0, 1, 255] and var mask)
            || reader.Read(container + (uint)field.Offset, 1) is not ([0 or 1] and var bytes))
            return null;
        guards?.Add(new(field.Descriptor + (uint)layout.TailOffset, mask));
        return bytes;
    }

    internal Unreal427Boolean? DirectBooleanSetter(Unreal427Object owner, IReadOnlyList<Unreal427Property> fields,
        IReadOnlySet<string> setters, List<Godot4MemoryGuard> guards)
    {
        var layout = EnsureLayout(owner.Class);
        if (layout == null) return null;
        var methods = Functions(owner.Class);
        if (methods == null) return null;
        var matches = methods.Methods.Where(entry => setters.Contains(entry.Name)).Select(entry => entry.Method)
            .Take(2).ToArray();
        if (matches is not [var method]) return null;
        if (ReadObject(method.Address, guards) != method)
        {
            functions.Remove(owner.Class);
            return null;
        }

        int scriptArray = ScriptArrayOffset; // UStruct::Script
        int childProperties = ChildPropertiesOffset;
        const int assignmentSize = 22;
        if (reader.Read(method.Address + (uint)scriptArray, 16) is not { } script
            || BitConverter.ToInt32(script, 8) != assignmentSize || BitConverter.ToInt32(script, 12) < assignmentSize
            || !BoundedReader.Pointer(BoundedReader.U64(script))
            || reader.Read(BoundedReader.U64(script), assignmentSize) is not { } code
            || !IsDirectBooleanAssignment(code))
            return null;

        ulong destination = BoundedReader.U64(code, 2);
        ulong parameter = BoundedReader.U64(code, 11);
        const ulong parameterFlags = 0x580; // Parm, OutParm, ReturnParm
        if (fields.FirstOrDefault(field => field.Descriptor == destination)
                is not { Type: "BoolProperty", ArraySize: 1, ElementSize: 1 } toggle)
            return null;
        if (!layout.TailVerified)
        {
            TryVerifyTailOffset([toggle]);
            layout = calibratedLayout!;
        }
        if (reader.Q(method.Address + (uint)childProperties) != parameter
            || !BoundedReader.Pointer(parameter) || reader.Read(parameter, layout.FieldReadSize) is not { } argument
            || !layout.MatchesOwner(argument, method.Address, expectUObject: true)
            || BoundedReader.U64(argument, layout.NextOffset) != 0
            || BitConverter.ToInt32(argument, layout.ArrayDimOffset) != 1
            || BitConverter.ToInt32(argument, layout.ElementSizeOffset) != 1
            || BitConverter.ToInt32(argument, layout.OffsetInternalOffset) != 0
            || (BoundedReader.U64(argument, layout.PropertyFlagsOffset) & parameterFlags) != 0x80
            || BoundedReader.U64(argument, 8) != reader.Q(destination + 8)
            || reader.Read(destination + (uint)layout.TailOffset, 4) is not ([1, 0, 1, 255] and var mask)
            || reader.Read(owner.Address + (uint)toggle.Offset, 1) is not ([0 or 1] and var bytes))
            return null;

        guards.Add(new(method.Address + (uint)scriptArray, script));
        guards.Add(new(BoundedReader.U64(script), code));
        guards.Add(new(destination + (uint)layout.TailOffset, mask));
        return new(toggle, bytes);
    }

    // EX_LetBool(EX_InstanceVariable, EX_LocalVariable), EX_Return(EX_Nothing), EX_EndOfScript.
    internal static bool IsDirectBooleanAssignment(byte[] code) =>
        code is [0x14, 0x01, _, _, _, _, _, _, _, _, 0x00, _, _, _, _, _, _, _, _, 0x04, 0x0B, 0x53];

    Unreal427FunctionIndex? Functions(ulong type)
    {
        if (ReadObject(type) is not { } owner || ReadPointer(type + (uint)ChildrenOffset) is not { } first) return null;
        if (functions.TryGetValue(type, out var cached) && cached.Class == owner && cached.First == first) return cached;
        if (ReadFunctions(type, first) is not { } methods) return null;
        var result = new Unreal427FunctionIndex(owner, first, methods);
        if (functions.Count >= 4) functions.Clear();
        functions[type] = result;
        return result;
    }

    IReadOnlyList<(string Name, Unreal427Object Method)>? ReadFunctions(ulong type, ulong child)
    {
        int nextField = NextFieldOffset;
        var result = new List<(string Name, Unreal427Object Method)>();
        var visited = new HashSet<ulong>();
        var classes = new Dictionary<ulong, bool>();
        while (child != 0)
        {
            if (visited.Count == 512 || !visited.Add(child) || ReadObject(child) is not { } field
                || field.Outer != type || ReadPointer(child + (uint)nextField) is not { } next)
                return null;
            if (!classes.TryGetValue(field.Class, out bool function))
            {
                function = ReadObject(field.Class) is { } kind && IsNativeType(kind, "Function", "/Script/CoreUObject");
                classes.Add(field.Class, function);
            }
            if (function && Name(field) is { } name) result.Add((EngineFieldNames.Normalize(name), field));
            child = next;
        }
        return result;
    }

    internal ulong? SingleObjectArray(Unreal427Object value, string name, List<Godot4MemoryGuard>? guards = null)
        => Property(value, name) is { } field && ObjectArray(value, field, 1, guards) is [var item] ? item : null;

    internal IReadOnlyList<ulong>? ObjectArray(Unreal427Object value, Unreal427Property field, int maximum,
        List<Godot4MemoryGuard>? guards = null)
        => ObjectArray(value.Address, field, maximum, guards);

    internal (ulong DataAddress, IReadOnlyList<ulong> Elements, Godot4MemoryGuard DataPointerGuard)?
        ObjectArrayWithDataAddress(ulong container, Unreal427Property field, int maximum)
    {
        if (maximum is < 1 or > 128 || ArrayInner(field) is not { Type: "ObjectProperty", ElementSize: sizeof(ulong) }
            || ReadArray(container + (uint)field.Offset, maximum) is not { } array)
            return null;
        var dataPtrGuard = new Godot4MemoryGuard(container + (uint)field.Offset, array.Header.Bytes[..sizeof(ulong)]);
        if (array.Count == 0) return (array.Data, [], dataPtrGuard);
        if (reader.Read(array.Data, array.Count * sizeof(ulong)) is not { } entries) return null;
        var members = new ulong[array.Count];
        for (int index = 0; index < members.Length; index++)
            members[index] = BoundedReader.U64(entries, index * sizeof(ulong));
        return (array.Data, members, dataPtrGuard);
    }

    internal IReadOnlyList<ulong>? ObjectArray(ulong container, Unreal427Property field, int maximum,
        List<Godot4MemoryGuard>? guards = null)
    {
        if (maximum is < 1 or > 128 || ArrayInner(field) is not { Type: "ObjectProperty", ElementSize: sizeof(ulong) }
            || ReadArray(container + (uint)field.Offset, maximum) is not { } array)
            return null;

        guards?.Add(array.Header);
        if (array.Count == 0) return [];
        if (reader.Read(array.Data, array.Count * sizeof(ulong)) is not { } entries) return null;
        guards?.Add(new(array.Data, entries));
        var members = new ulong[array.Count];
        for (int index = 0; index < members.Length; index++)
            members[index] = BoundedReader.U64(entries, index * sizeof(ulong));
        return members;
    }

    internal (ulong Data, int Count, int Stride, Godot4MemoryGuard Header, IReadOnlyList<Unreal427Property> Fields)?
        StructArray(ulong container, Unreal427Property field)
    {
        if (ArrayInner(field) is not { Type: "StructProperty" } inner
            || ReadArray(container + (uint)field.Offset, 128) is not { Count: > 0 } array
            || StructMembers(inner) is not { Count: > 0 } fields)
            return null;
        return (array.Data, array.Count, inner.ElementSize, array.Header, fields);
    }

    internal IReadOnlyList<Unreal427Property>? StructArraySchema(Unreal427Property field) =>
        ArrayInner(field) is { Type: "StructProperty", ElementSize: >= 1 and <= 65536 } inner
            ? StructMembers(inner) : null;

    internal IReadOnlyList<Unreal427Object> FindClassNameMatches(Func<string, bool> classNamePredicate,
        int maxClasses, int maxInstances, BoundedReader budget, double maxMs)
    {
        if (maxClasses <= 0 || maxInstances <= 0) return [];
        double startTime = budget.Watch.Elapsed.TotalMilliseconds;
        long startBytes = budget.Bytes;
        const long maxBytes = 6 * 1024 * 1024;
        if (budget.Bytes >= 48L * 1024 * 1024) return [];
        var matchedClasses = new Dictionary<ulong, bool>();
        int matchedClassCount = 0;
        var results = new List<Unreal427Object>();
        var header = new byte[ObjectHeaderSize];
        int consecutiveFailures = 0;

        foreach (var (index, address, serial) in LiveSlots())
        {
            if (results.Count >= maxInstances || budget.Bytes - startBytes >= maxBytes
                || budget.Bytes >= 52L * 1024 * 1024
                || budget.Watch.Elapsed.TotalMilliseconds - startTime >= maxMs)
                break;
            if (!reader.RawInto(address, header, header.Length))
            {
                if (++consecutiveFailures >= 64) break;
                continue;
            }
            consecutiveFailures = 0;
            if (BoundedReader.U32(header, 12) != (uint)index) continue;
            uint flags = BoundedReader.U32(header, 8);
            if ((flags & 0x18030) != 0) continue; // skip CDO / archetype / retiring
            ulong cls = BoundedReader.U64(header, 16);
            if (!matchedClasses.TryGetValue(cls, out bool keep))
            {
                keep = matchedClassCount < maxClasses && ReadObject(cls) is { } clsObj
                    && Name(clsObj) is { Length: > 0 } clsName && classNamePredicate(clsName);
                matchedClasses.Add(cls, keep);
                if (keep) matchedClassCount++;
            }
            if (!keep) continue;
            results.Add(ObjectFromHeader(address, index, serial, header));
        }
        return results;
    }

    internal IReadOnlyList<Unreal427Object> FindInstancesByClasses(HashSet<ulong> targetClasses,
        int maxInstances, BoundedReader budget, double maxMs)
    {
        if (targetClasses.Count == 0 || maxInstances <= 0) return [];
        double startTime = budget.Watch.Elapsed.TotalMilliseconds;
        long startBytes = budget.Bytes;
        const long maxBytes = 6 * 1024 * 1024;
        if (budget.Bytes >= 48L * 1024 * 1024) return [];
        var results = new List<Unreal427Object>();
        var header = new byte[ObjectHeaderSize];
        int consecutiveFailures = 0;

        foreach (var (index, address, serial) in LiveSlots())
        {
            if (results.Count >= maxInstances || budget.Bytes - startBytes >= maxBytes
                || budget.Bytes >= 52L * 1024 * 1024
                || budget.Watch.Elapsed.TotalMilliseconds - startTime >= maxMs)
                break;
            if (!reader.RawInto(address, header, header.Length))
            {
                if (++consecutiveFailures >= 64) break;
                continue;
            }
            consecutiveFailures = 0;
            if (BoundedReader.U32(header, 12) != (uint)index) continue;
            uint flags = BoundedReader.U32(header, 8);
            if ((flags & 0x18030) != 0) continue;
            ulong cls = BoundedReader.U64(header, 16);
            if (!targetClasses.Contains(cls)) continue;
            results.Add(ObjectFromHeader(address, index, serial, header));
        }
        return results;
    }

    internal Unreal427Map? Map(ulong container, Unreal427Property field, int maximum, int entryLimit)
    {
        if (maximum is < 1 or > 128 || entryLimit <= 0
            || field is not { Type: "MapProperty", ArraySize: 1, ElementSize: 80 })
            return null;
        var layout = EnsureLayoutForDescriptor(field.Descriptor);
        if (layout == null) return null;
        if (!layout.TailVerified)
        {
            TryVerifyTailOffset([field]);
            layout = calibratedLayout!;
        }
        if (ReadMapDescriptor(field.Descriptor, field.Name, layout, layout.TailOffset) is not
            {
                Key: var keyProp, Value: var valueProp, ValueOffset: var valueOffset, SetSize: var setSize
            })
            return null;

        // UE 4.27/UE 5 FScriptMap / FScriptSet wraps FScriptSparseArray (56 bytes):
        // Data(16) + AllocationFlags(InlineData[4]=16, SecondaryData=8, NumBits=4, MaxBits=4) + FirstFree(4) + NumFree(4).
        ulong storage = container + (uint)field.Offset;
        if (reader.Read(storage, 56) is not { } header) return null;
        ulong data = BoundedReader.U64(header, 0);
        int arrayNum = BitConverter.ToInt32(header, 8);
        int arrayMax = BitConverter.ToInt32(header, 12);
        ulong secondaryBits = BoundedReader.U64(header, 32);
        int numBits = BitConverter.ToInt32(header, 40);
        int maxBits = BitConverter.ToInt32(header, 44);
        int firstFree = BitConverter.ToInt32(header, 48);
        int numFree = BitConverter.ToInt32(header, 52);

        if (arrayNum < 0 || arrayNum > maximum || arrayMax < arrayNum || arrayMax > Math.Max(64, 4 * maximum)
            || numBits != arrayNum || maxBits < numBits || maxBits > Math.Max(128, 4 * maximum)
            || numFree < 0 || numFree > arrayNum
            || (numFree == 0 ? firstFree != -1 : (firstFree < 0 || firstFree >= arrayNum)))
            return null;

        var guards = new List<Godot4MemoryGuard> { new(storage, header) };
        int activeCount = arrayNum - numFree;
        if (activeCount == 0) return new(valueProp with { Offset = 0 }, [], guards);
        if (!BoundedReader.Pointer(data)) return null;

        byte[] bitBytes;
        int bitBaseOffset;
        if (maxBits <= 128 && secondaryBits == 0)
        {
            bitBytes = header;
            bitBaseOffset = 16;
        }
        else if (maxBits > 128 && BoundedReader.Pointer(secondaryBits))
        {
            int words = (numBits + 31) / 32;
            if (reader.Read(secondaryBits, words * sizeof(uint)) is not { } secondary) return null;
            guards.Add(new(secondaryBits, secondary));
            bitBytes = secondary;
            bitBaseOffset = 0;
        }
        else
            return null;

        var allocated = new List<int>(activeCount);
        for (int slot = 0; slot < arrayNum; slot++)
        {
            uint word = BoundedReader.U32(bitBytes, bitBaseOffset + (slot >> 5) * sizeof(uint));
            if ((word & (1u << (slot & 31))) != 0) allocated.Add(slot);
        }
        if (allocated.Count != activeCount) return null;

        var entries = new List<Unreal427MapEntry>(Math.Min(allocated.Count, entryLimit));
        var usedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (int slot in allocated)
        {
            if (entries.Count >= entryLimit) break;
            ulong elementAddress = data + (ulong)slot * (uint)setSize;
            string key = ReadMapKey(elementAddress, keyProp, slot, out var keyGuards);
            if (!usedKeys.Add(key)) key = FormattableString.Invariant($"{key}#{slot}");
            entries.Add(new(key, elementAddress + (uint)valueOffset, keyGuards));
        }
        return new(valueProp with { Offset = 0 }, entries, guards);
    }

    (Unreal427Property Key, Unreal427Property Value, int ValueOffset, int SetSize)? ReadMapDescriptor(
        ulong descriptor, string fieldName, UnrealPropertyLayout layout, int tailOffset)
    {
        if (reader.Read(descriptor + (uint)tailOffset, 40) is not { } layoutBytes)
            return null;
        ulong keyDescriptor = BoundedReader.U64(layoutBytes, 0);
        ulong valueDescriptor = BoundedReader.U64(layoutBytes, 8);
        int valueOffset = BitConverter.ToInt32(layoutBytes, 16);
        int hashNextIdOffset = BitConverter.ToInt32(layoutBytes, 20);
        int hashIndexOffset = BitConverter.ToInt32(layoutBytes, 24);
        int setSize = BitConverter.ToInt32(layoutBytes, 28);
        int sparseAlignment = BitConverter.ToInt32(layoutBytes, 32);
        int sparseSize = BitConverter.ToInt32(layoutBytes, 36);

        if (ReadInnerProperty(keyDescriptor, descriptor, fieldName + ".Key", 0, layout) is not { } keyProp
            || ReadInnerProperty(valueDescriptor, descriptor, fieldName + ".Value", valueOffset, layout) is not { } valueProp
            || keyProp.ElementSize <= 0 || valueProp.ElementSize <= 0
            || valueOffset < keyProp.ElementSize || valueOffset > 65536
            || hashNextIdOffset < valueOffset + valueProp.ElementSize
            || hashNextIdOffset > 65536 - 2 * sizeof(int)
            || hashIndexOffset != hashNextIdOffset + sizeof(int)
            || setSize < hashIndexOffset + sizeof(int) || setSize != sparseSize || setSize > 65536
            || sparseAlignment is < 1 or > 256 || (sparseAlignment & (sparseAlignment - 1)) != 0
            || (setSize % sparseAlignment) != 0)
            return null;
        return (keyProp, valueProp, valueOffset, setSize);
    }

    string ReadMapKey(ulong keyAddress, Unreal427Property keyProp, int slot, out List<Godot4MemoryGuard> keyGuards)
    {
        keyGuards = [];
        int expectedNameWidth = runtime.Names.CasePreserving ? 12 : 8;
        if (keyProp.Type == "NameProperty" && keyProp.ElementSize == expectedNameWidth
            && reader.Read(keyAddress, expectedNameWidth) is { } nameBytes
            && ResolveName(BoundedReader.U32(nameBytes, 0), BoundedReader.U32(nameBytes, NameNumberOffset)) is { Length: > 0 } resolvedName)
        {
            keyGuards.Add(new(keyAddress, nameBytes));
            return SanitizeMapKey(resolvedName, slot);
        }
        if (keyProp is { Type: "ObjectProperty", ElementSize: 8 }
            && reader.Read(keyAddress, 8) is { } objPtrBytes
            && BoundedReader.U64(objPtrBytes, 0) is > 0 and var keyObjAddress)
        {
            var objGuards = new List<Godot4MemoryGuard> { new(keyAddress, objPtrBytes) };
            if (ReadObject(keyObjAddress, objGuards) is { IsInstance: true } keyObj
                && Name(keyObj) is { Length: > 0 } keyObjName)
            {
                keyGuards.AddRange(objGuards);
                return SanitizeMapKey(keyObjName, slot);
            }
        }
        if (keyProp is { Type: "ClassProperty", ElementSize: 8 }
            && reader.Read(keyAddress, 8) is { } clsPtrBytes
            && BoundedReader.U64(clsPtrBytes, 0) is > 0 and var keyClsAddress)
        {
            var clsGuards = new List<Godot4MemoryGuard> { new(keyAddress, clsPtrBytes) };
            if (ReadObject(keyClsAddress, clsGuards) is { } keyCls
                && IsClassMetadata(keyCls.Class)
                && Name(keyCls) is { Length: > 0 } keyClsName)
            {
                keyGuards.AddRange(clsGuards);
                return SanitizeMapKey(keyClsName, slot);
            }
        }
        if (keyProp is { Type: "EnumProperty", ElementSize: 1 or 2 or 4 }
            && reader.Read(keyAddress, keyProp.ElementSize) is { } enumBytes)
        {
            keyGuards.Add(new(keyAddress, enumBytes));
            long enumVal = keyProp.ElementSize switch
            {
                1 => enumBytes[0],
                2 => BitConverter.ToInt16(enumBytes),
                _ => BitConverter.ToInt32(enumBytes)
            };
            return FormattableString.Invariant($"{enumVal}");
        }
        if (keyProp is { Type: "IntProperty", ElementSize: 4 } && reader.Read(keyAddress, 4) is { } i32)
        {
            keyGuards.Add(new(keyAddress, i32));
            return FormattableString.Invariant($"{BitConverter.ToInt32(i32)}");
        }
        if (keyProp is { Type: "UInt32Property", ElementSize: 4 } && reader.Read(keyAddress, 4) is { } u32)
        {
            keyGuards.Add(new(keyAddress, u32));
            return FormattableString.Invariant($"{BitConverter.ToUInt32(u32)}");
        }
        if (keyProp is { Type: "Int64Property", ElementSize: 8 } && reader.Read(keyAddress, 8) is { } i64)
        {
            keyGuards.Add(new(keyAddress, i64));
            return FormattableString.Invariant($"{BitConverter.ToInt64(i64)}");
        }
        if (keyProp is { Type: "ByteProperty", ElementSize: 1 } && reader.Read(keyAddress, 1) is { } b8)
        {
            keyGuards.Add(new(keyAddress, b8));
            return FormattableString.Invariant($"{b8[0]}");
        }
        if (keyProp is { Type: "StructProperty", ElementSize: 16 } && reader.Read(keyAddress, 16) is { } guidBytes)
        {
            keyGuards.Add(new(keyAddress, guidBytes));
            return FormattableString.Invariant(
                $"{BoundedReader.U32(guidBytes, 0):X8}-{BoundedReader.U32(guidBytes, 4):X8}-{BoundedReader.U32(guidBytes, 8):X8}-{BoundedReader.U32(guidBytes, 12):X8}");
        }
        if (keyProp.ElementSize is >= 1 and <= 64 && reader.Read(keyAddress, keyProp.ElementSize) is { } rawKey)
            keyGuards.Add(new(keyAddress, rawKey));
        return FormattableString.Invariant($"#{slot}");
    }

    static string SanitizeMapKey(string raw, int slot)
    {
        if (raw.Length > 48) raw = raw[..48];
        foreach (char ch in raw)
            if (char.IsControl(ch) || ch is '[' or ']') return FormattableString.Invariant($"#{slot}");
        return raw;
    }

    Unreal427Property? ReadInnerProperty(ulong address, ulong ownerDescriptor, string name, int allowedOffset,
        UnrealPropertyLayout layout)
    {
        if (!BoundedReader.Pointer(address)
            || reader.Read(address, layout.FieldReadSize) is not { } inner
            || !layout.MatchesOwner(inner, ownerDescriptor, expectUObject: false)
            || BitConverter.ToInt32(inner, layout.ArrayDimOffset) != 1)
            return null;
        int offset = BitConverter.ToInt32(inner, layout.OffsetInternalOffset);
        int width = BitConverter.ToInt32(inner, layout.ElementSizeOffset);
        if ((offset != 0 && offset != allowedOffset) || width is < 1 or > 65536
            || ReadFieldClassType(BoundedReader.U64(inner, 8)) is not { } type
            || !IsCompatiblePropertyWidth(type, width))
            return null;
        return new(name, type, offset, width, 1, address);
    }

    string? ReadFieldClassType(ulong fieldClass) =>
        BoundedReader.Pointer(fieldClass)
        && reader.Read(fieldClass, sizeof(uint)) is { } kind
        && runtime.Names.Resolve(reader, BoundedReader.U32(kind)) is { Length: > 0 } type
            ? type : null;

    internal bool Matches(Godot4MemoryGuard guard) =>
        reader.Raw(guard.Address, guard.Bytes.Length) is { } current && current.AsSpan().SequenceEqual(guard.Bytes);

    (ulong Data, int Count, Godot4MemoryGuard Header)? ReadArray(ulong storage, int maximum)
    {
        if (reader.Read(storage, 16) is not { } bytes) return null;
        ulong data = BoundedReader.U64(bytes);
        int count = BitConverter.ToInt32(bytes, 8), capacity = BitConverter.ToInt32(bytes, 12);
        if (count < 0 || count > maximum || capacity < count || capacity > Math.Max(64, 4 * maximum)
            || count > 0 && !BoundedReader.Pointer(data))
            return null;
        return (data, count, new(storage, bytes));
    }

    Unreal427Property? ArrayInner(Unreal427Property field)
    {
        if (field is not { Type: "ArrayProperty", ArraySize: 1, ElementSize: 16 })
            return null;
        var layout = EnsureLayoutForDescriptor(field.Descriptor);
        if (layout == null) return null;
        if (!layout.TailVerified)
        {
            TryVerifyTailOffset([field]);
            layout = calibratedLayout!;
        }
        return ReadArrayDescriptor(field, layout, layout.TailOffset);
    }

    Unreal427Property? ReadArrayDescriptor(Unreal427Property field, UnrealPropertyLayout layout, int tailOffset,
        bool allowShiftedInner = true)
    {
        if (reader.Read(field.Descriptor + (uint)tailOffset, 16) is not { Length: 16 } tail)
            return null;
        // Classic UE 4.25-5.2: FProperty* Inner (+0), EArrayPropertyFlags ArrayFlags (+8) == 0.
        if (BoundedReader.U32(tail, 8) == 0
            && ReadInnerProperty(BoundedReader.U64(tail, 0), field.Descriptor, field.Name, 0, layout) is { } classic)
            return classic;
        // UE 5.3-5.5+: EArrayPropertyFlags ArrayFlags (+0) == 0, FProperty* Inner (+8).
        if (allowShiftedInner && BoundedReader.U32(tail, 0) == 0
            && ReadInnerProperty(BoundedReader.U64(tail, 8), field.Descriptor, field.Name, 0, layout) is { } shifted)
            return shifted;
        return null;
    }

    internal IReadOnlyList<Unreal427Property>? StructMembers(Unreal427Property field)
    {
        if (field is not { Type: "StructProperty", ArraySize: 1, ElementSize: >= 1 and <= 65536 })
            return null;
        var layout = EnsureLayoutForDescriptor(field.Descriptor);
        if (layout == null) return null;
        if (!layout.TailVerified)
        {
            TryVerifyTailOffset([field]);
            layout = calibratedLayout!;
        }
        if (ReadPointer(field.Descriptor + (uint)layout.TailOffset) is not { } type || !BoundedReader.Pointer(type))
            return null;
        if (!structures.TryGetValue(type, out var result))
            structures[type] = result = ReadStruct(type);
        return result is { } shape && shape.Size == field.ElementSize ? shape.Fields : null;
    }

    internal IReadOnlyList<Unreal427FlattenedScalar> FlattenStructScalars(
        ulong container, Unreal427Property structField, int maxDepth = 4, int maxScalars = 64)
    {
        if (maxDepth <= 0 || maxScalars <= 0 || structField.Type != "StructProperty")
            return [];
        var leaves = new List<Unreal427FlattenedScalar>();
        Flatten(container + (uint)structField.Offset, structField.Offset, structField, "", 0);
        return leaves;

        void Flatten(ulong baseAddress, int baseOffset, Unreal427Property current, string prefix, int depth)
        {
            if (depth >= maxDepth || leaves.Count >= maxScalars) return;
            if (StructMembers(current) is not { Count: > 0 } members) return;
            foreach (var member in members)
            {
                if (leaves.Count >= maxScalars) break;
                string relPath = prefix.Length == 0 ? member.Name : $"{prefix}.{member.Name}";
                int fullOffset = baseOffset + member.Offset;
                if (member.Type == "StructProperty")
                    Flatten(baseAddress + (uint)member.Offset, fullOffset, member, relPath, depth + 1);
                else if (Scalar(baseAddress, member, out _) is { } scalar)
                    leaves.Add(new(relPath, fullOffset, member, scalar.Kind, scalar.Bytes, scalar.Value));
            }
        }
    }

    (int Size, IReadOnlyList<Unreal427Property> Fields)? ReadStruct(ulong address)
    {
        int sizeOffset = PropertiesSizeOffset;
        var fields = new Dictionary<string, Unreal427Property>(StringComparer.Ordinal);
        var visited = new HashSet<ulong>();
        int extent = 0;
        while (address != 0)
        {
            if (!visited.Add(address) || visited.Count > MaximumClassDepth || ReadObject(address) is not { } structure
                || Ancestors(structure.Class)?.Any(type => IsNativeType(type, "ScriptStruct", "/Script/CoreUObject")) != true
                || reader.Read(address + (uint)sizeOffset, 8) is not { } layout
                || ReadPointer(address + (uint)SuperStructOffset) is not { } super)
                return null;
            int size = BitConverter.ToInt32(layout), alignment = BitConverter.ToInt32(layout, 4);
            if (size is < 1 or > 65536 || alignment is < 1 or > 256 || (alignment & (alignment - 1)) != 0)
                return null;
            int aligned = (size + alignment - 1) & -alignment;
            if (extent == 0) extent = aligned;
            if (aligned > extent || ReadDeclaredProperties(address, structure.Class) is not { } members)
                return null;
            foreach (var member in members) fields.TryAdd(member.Name, member);
            address = super;
        }
        return (extent, fields.Values.ToArray());
    }

    internal Unreal427Property? Property(Unreal427Object value, string name)
    {
        if (Ancestors(value.Class) is not { } types) return null;
        foreach (var type in types)
        {
            if (DeclaredProperties(type.Address) is not { } fields) return null;
            var property = fields.FirstOrDefault(field => field.Name == name);
            if (property != null) return property;
        }
        return null;
    }

    internal IReadOnlyList<Unreal427Property>? Properties(Unreal427Object value)
    {
        if (Ancestors(value.Class) is not { } types) return null;
        var fields = new Dictionary<string, Unreal427Property>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            if (DeclaredProperties(type.Address) is not { } block) return null;
            foreach (var field in block) fields.TryAdd(field.Name, field);
        }
        return fields.Values.ToArray();
    }

    internal IReadOnlyList<Unreal427Property>? DeclaredProperties(ulong owner)
    {
        if (declared.TryGetValue(owner, out var cached)) return cached;
        var result = ReadDeclaredProperties(owner);
        declared.Add(owner, result);
        return result;
    }

    IReadOnlyList<Unreal427Property>? ReadDeclaredProperties(ulong owner, ulong scriptStructClass = 0)
    {
        int structChildProperties = ChildPropertiesOffset;
        int structPropertiesSize = PropertiesSizeOffset;
        if (!BoundedReader.Pointer(owner)
            || reader.Read(owner, structPropertiesSize + sizeof(int)) is not { } structure)
            return null;
        ulong metadataClass = BoundedReader.U64(structure, 16);
        bool scriptStruct = scriptStructClass != 0;
        if (scriptStruct ? metadataClass != scriptStructClass : !IsClassMetadata(metadataClass)) return null;
        int size = BitConverter.ToInt32(structure, structPropertiesSize);
        if (size < (scriptStruct ? 1 : ObjectHeaderSize) || size > 1048576) return null;
        ulong first = BoundedReader.U64(structure, structChildProperties);
        var declaringClass = propertyIndex == null ? null : ReadObject(owner);
        if (declaringClass != null && propertyIndex!.TryGetValue(owner, out var cached)
            && cached.Class == declaringClass && cached.First == first && cached.Size == size)
        {
            if (first != 0 && calibratedLayout == null)
                EnsureLayout(owner, scriptStruct);
            if (calibratedLayout is { TailVerified: false } && cached.Fields.Count > 0)
                TryVerifyTailOffset(cached.Fields);
            return cached.Fields;
        }
        if (first == 0)
        {
            if (declaringClass != null)
            {
                if (propertyIndex!.Count >= 2048) propertyIndex.Clear();
                propertyIndex[owner] = new(declaringClass, first, size, []);
            }
            return [];
        }

        var layout = EnsureLayout(owner, scriptStruct);
        if (layout == null) return null;

        var result = new List<Unreal427Property>();
        var visited = new HashSet<ulong>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        ulong field = first;
        while (field != 0)
        {
            if (visited.Count == MaximumProperties || !visited.Add(field) || !BoundedReader.Pointer(field)
                || reader.Read(field, layout.FieldReadSize) is not { } entry
                || !layout.MatchesOwner(entry, owner, expectUObject: true))
                return null;

            int count = BitConverter.ToInt32(entry, layout.ArrayDimOffset);
            int width = BitConverter.ToInt32(entry, layout.ElementSizeOffset);
            int offset = BitConverter.ToInt32(entry, layout.OffsetInternalOffset);
            if (ReadFieldClassType(BoundedReader.U64(entry, 8)) is not { } type
                || ResolveName(BoundedReader.U32(entry, layout.NameOffset), BoundedReader.U32(entry, layout.NameOffset + NameNumberOffset)) is not { } name
                || !names.Add(name) || offset < 0 || count <= 0 || width <= 0 || (long)width * count > size - offset)
                return null;
            result.Add(new(name, type, offset, width, count, field));
            field = BoundedReader.U64(entry, layout.NextOffset);
        }
        if (!layout.TailVerified && result.Count > 0)
            TryVerifyTailOffset(result);
        if (declaringClass != null)
        {
            if (propertyIndex!.Count >= 2048) propertyIndex.Clear();
            propertyIndex[owner] = new(declaringClass, first, size, result);
        }
        return result;
    }

    UnrealPropertyLayout? EnsureLayoutForDescriptor(ulong descriptor)
    {
        if (calibratedLayout != null) return calibratedLayout;
        if (descriptor != 0 && BoundedReader.Pointer(descriptor) && reader.Read(descriptor, 32) is { } entry)
        {
            ulong rawOwner = BoundedReader.U64(entry, 16);
            if (entry[24] == 1 && BoundedReader.Pointer(rawOwner) && EnsureLayout(rawOwner) is { } classic)
                return classic;
            if ((rawOwner & 1UL) == 1UL && BoundedReader.Pointer(rawOwner & ~1UL)
                && EnsureLayout(rawOwner & ~1UL) is { } compact)
                return compact;
        }
        return EnsureLayout();
    }

    UnrealPropertyLayout? EnsureLayout(ulong hintOwner = 0, bool hintIsScriptStruct = false)
    {
        if (calibratedLayout != null) return calibratedLayout;

        var probes = new List<(ulong Owner, int Size, ulong First, bool IsScriptStruct)>();
        var seenProbes = new HashSet<ulong>();
        AddProbeStruct(hintOwner, hintIsScriptStruct);
        if (!hintIsScriptStruct && hintOwner != 0 && Ancestors(hintOwner) is { } chain)
        {
            foreach (var ancestor in chain)
            {
                if (probes.Count >= 4) break;
                AddProbeStruct(ancestor.Address, false);
            }
        }

        var matches = ScoreCoreCandidates(probes);
        if (matches.Count != 1)
        {
            foreach (var native in FindCalibrationNativeStructs())
            {
                if (seenProbes.Add(native.Owner))
                    probes.Add(native);
            }
            if (probes.Count > 0)
                matches = ScoreCoreCandidates(probes);
        }

        if (matches.Count == 0) return null;
        calibratedLayout = matches.OrderByDescending(item => item.Score).First().Layout;
        return calibratedLayout;

        void AddProbeStruct(ulong candidateOwner, bool isScriptStruct)
        {
            int structChildProperties = ChildPropertiesOffset;
            int structPropertiesSize = PropertiesSizeOffset;
            if (candidateOwner == 0 || !seenProbes.Add(candidateOwner) || !BoundedReader.Pointer(candidateOwner)
                || reader.Read(candidateOwner, structPropertiesSize + sizeof(int)) is not { } structure)
                return;
            int size = BitConverter.ToInt32(structure, structPropertiesSize);
            ulong first = BoundedReader.U64(structure, structChildProperties);
            if (first != 0 && size >= (isScriptStruct ? 1 : ObjectHeaderSize) && size <= 1048576)
                probes.Add((candidateOwner, size, first, isScriptStruct));
        }
    }

    List<(UnrealPropertyLayout Layout, int Score)> ScoreCoreCandidates(
        List<(ulong Owner, int Size, ulong First, bool IsScriptStruct)> probes)
    {
        var matches = new List<(UnrealPropertyLayout Layout, int Score)>();
        if (probes.Count == 0) return matches;
        foreach (var candidate in CandidateLayouts)
        {
            if (MatchesCoreCandidate(candidate, probes, out int score))
                matches.Add((candidate, score));
        }
        return matches;
    }

    bool MatchesCoreCandidate(UnrealPropertyLayout candidate,
        List<(ulong Owner, int Size, ulong First, bool IsScriptStruct)> probes, out int totalScore)
    {
        totalScore = 0;
        foreach (var (owner, size, first, isScriptStruct) in probes)
        {
            var visited = new HashSet<ulong>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            var nonBoolOffsets = new HashSet<int>();
            int nonBoolCount = 0;
            ulong field = first;
            while (field != 0)
            {
                if (visited.Count == MaximumProperties || !visited.Add(field) || !BoundedReader.Pointer(field)
                    || reader.Read(field, candidate.FieldReadSize) is not { } entry
                    || !candidate.MatchesOwner(entry, owner, expectUObject: true))
                    return false;

                int count = BitConverter.ToInt32(entry, candidate.ArrayDimOffset);
                int width = BitConverter.ToInt32(entry, candidate.ElementSizeOffset);
                int offset = BitConverter.ToInt32(entry, candidate.OffsetInternalOffset);
                if (ReadFieldClassType(BoundedReader.U64(entry, 8)) is not { } type
                    || !type.EndsWith("Property", StringComparison.Ordinal)
                    || !IsCompatiblePropertyWidth(type, width)
                    || ResolveName(BoundedReader.U32(entry, candidate.NameOffset),
                        BoundedReader.U32(entry, candidate.NameOffset + NameNumberOffset)) is not { Length: > 0 } name
                    || !names.Add(name)
                    || offset < (isScriptStruct ? 0 : ObjectHeaderSize)
                    || count is <= 0 or > 4096 || width is <= 0 or > 65536
                    || (long)width * count > size - offset)
                    return false;

                if (type != "BoolProperty")
                {
                    nonBoolCount++;
                    nonBoolOffsets.Add(offset);
                }
                field = BoundedReader.U64(entry, candidate.NextOffset);
            }
            if (visited.Count == 0) return false;
            if (isScriptStruct && nonBoolCount >= 2 && nonBoolOffsets.Count <= 1)
                return false;
            totalScore += visited.Count;
        }
        return totalScore > 0;
    }

    IReadOnlyList<(ulong Owner, int Size, ulong First, bool IsScriptStruct)> FindCalibrationNativeStructs()
    {
        if (scannedCalibrationStructs) return [];
        scannedCalibrationStructs = true;
        int structChildProperties = ChildPropertiesOffset;
        int structPropertiesSize = PropertiesSizeOffset;
        var results = new List<(ulong Owner, int Size, ulong First, bool IsScriptStruct)>();
        var classKinds = new Dictionary<ulong, int>(); // 0=other, 1=Class, 2=ScriptStruct
        var header = new byte[ObjectHeaderSize];
        int consecutiveFailures = 0;
        long startBytes = reader.Bytes;
        double startTime = reader.Watch.Elapsed.TotalMilliseconds;
        try
        {
            // Native /Script/Engine and /Script/CoreUObject classes/structs are registered during startup
            // inside the earliest GUObjectArray chunks; cap to first 2 chunks and 4 MiB so large UE5 worlds never stall.
            foreach (var (index, address, _) in LiveSlots(0, 2 * ObjectsPerChunk))
            {
                if (results.Count >= 4 || reader.Bytes - startBytes >= 4 * 1024 * 1024
                    || reader.Watch.Elapsed.TotalMilliseconds - startTime >= 250)
                    break;
                if (!reader.RawInto(address, header, header.Length))
                {
                    if (++consecutiveFailures >= 64) break;
                    continue;
                }
                consecutiveFailures = 0;
                if (BoundedReader.U32(header, 12) != (uint)index) continue;
                ulong type = BoundedReader.U64(header, 16);
                if (!classKinds.TryGetValue(type, out int kind))
                {
                    kind = IsNativeClassType(type) ? 1
                        : ReadObject(type) is { } typeObj && IsNativeType(typeObj, "ScriptStruct", "/Script/CoreUObject") ? 2 : 0;
                    classKinds.Add(type, kind);
                }
                if (kind == 0 || BoundedReader.U32(header, 24 + NameNumberOffset) != 0) continue;
                if (runtime.Names.Resolve(reader, BoundedReader.U32(header, 24)) is not { } name) continue;
                bool match = kind == 1 ? CalibrationEngineNames.Contains(name) : CalibrationCoreStructNames.Contains(name);
                if (!match) continue;
                string expectedPackage = kind == 1 ? "/Script/Engine" : "/Script/CoreUObject";
                if (ReadObject(BoundedReader.U64(header, 32 + ObjectBias)) is not { NameNumber: 0 } outer
                    || Name(outer) != expectedPackage)
                    continue;
                if (reader.Read(address, structPropertiesSize + sizeof(int)) is not { } structHeader) continue;
                int size = BitConverter.ToInt32(structHeader, structPropertiesSize);
                ulong first = BoundedReader.U64(structHeader, structChildProperties);
                if (first != 0 && size >= (kind == 2 ? 1 : ObjectHeaderSize) && size <= 1048576)
                    results.Add((address, size, first, kind == 2));
            }
        }
        catch (InvalidDataException)
        {
            return results;
        }
        return results;
    }

    void TryVerifyTailOffset(IReadOnlyList<Unreal427Property> fields)
    {
        if (calibratedLayout is not { TailVerified: false } current) return;
        bool hasTailCandidate = false;
        foreach (var field in fields)
        {
            if (field.Type is "ArrayProperty" or "MapProperty" or "StructProperty" or "BoolProperty")
            {
                hasTailCandidate = true;
                break;
            }
        }
        if (!hasTailCandidate) return;

        var candidates = new List<int>(CandidateTailOffsets.Length + 1) { current.TailOffset };
        foreach (int offset in CandidateTailOffsets)
            if (!candidates.Contains(offset))
                candidates.Add(offset);

        int bestTail = current.TailOffset;
        int bestScore = 0;
        foreach (int tailOffset in candidates)
        {
            int score = ScoreTailOffset(fields, current, tailOffset);
            if (score > bestScore)
            {
                bestScore = score;
                bestTail = tailOffset;
            }
        }
        // Require structural proof (Array/Map/Struct = +10) or >=3 corroborated BoolProperty masks (+6)
        // so a single noisy 4-byte pattern cannot permanently lock TailVerified to the wrong offset.
        if (bestScore >= 6)
            calibratedLayout = current with { TailOffset = bestTail, TailVerified = true };
    }

    int ScoreTailOffset(IReadOnlyList<Unreal427Property> fields, UnrealPropertyLayout layout, int tailOffset)
    {
        int score = 0;
        foreach (var field in fields)
        {
            if (field is { Type: "ArrayProperty", ArraySize: 1, ElementSize: 16 }
                && ReadArrayDescriptor(field, layout, tailOffset, allowShiftedInner: false) != null)
                score += 10;
            else if (field is { Type: "MapProperty", ArraySize: 1, ElementSize: 80 }
                && ReadMapDescriptor(field.Descriptor, field.Name, layout, tailOffset) != null)
                score += 10;
            else if (field is { Type: "StructProperty", ArraySize: 1, ElementSize: >= 1 and <= 65536 }
                && IsValidScriptStructTail(field.Descriptor, field.ElementSize, tailOffset))
                score += 10;
            else if (field is { Type: "BoolProperty", ArraySize: 1, ElementSize: 1 }
                && reader.Read(field.Descriptor + (uint)tailOffset, 4) is { } mask
                && mask[0] == 1 && mask[1] == 0 && mask[2] != 0 && (mask[2] & (mask[2] - 1)) == 0
                && (mask[3] == 255 || mask[3] == mask[2]))
                score += 2;
        }
        return score;
    }

    bool IsValidScriptStructTail(ulong descriptor, int expectedSize, int tailOffset)
    {
        int sizeOffset = PropertiesSizeOffset;
        if (ReadPointer(descriptor + (uint)tailOffset) is not { } structPtr || !BoundedReader.Pointer(structPtr)
            || ReadObject(structPtr) is not { } structure
            || Ancestors(structure.Class)?.Any(type => IsNativeType(type, "ScriptStruct", "/Script/CoreUObject")) != true
            || reader.Read(structPtr + (uint)sizeOffset, 8) is not { } layout)
            return false;
        int size = BitConverter.ToInt32(layout), alignment = BitConverter.ToInt32(layout, 4);
        if (size is < 1 or > 65536 || alignment is < 1 or > 256 || (alignment & (alignment - 1)) != 0)
            return false;
        int aligned = (size + alignment - 1) & -alignment;
        return aligned == expectedSize;
    }

    static bool IsCompatiblePropertyWidth(string type, int width) => type switch
    {
        "BoolProperty" or "ByteProperty" => width == 1,
        "Int16Property" or "UInt16Property" => width == 2,
        "IntProperty" or "UInt32Property" or "FloatProperty" => width == 4,
        "NameProperty" => width is 8 or 12,
        "Int64Property" or "UInt64Property" or "DoubleProperty"
            or "ObjectProperty" or "ClassProperty"
            or "WeakObjectProperty" or "LazyObjectProperty" => width == 8,
        "ArrayProperty" or "StrProperty" => width == 16,
        "MapProperty" => width == 80,
        _ => true
    };
}
