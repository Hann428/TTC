// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using CheatL.Core;
using CheatL.GodotProbe.Unity;
using static CheatL.GodotProbe.BoundedReader;
using static CheatL.GodotProbe.Unity.UnityMonoRuntimeDiscovery;

namespace CheatL.GodotProbe;

/// <summary>
/// Cross-engine sparse-discovery fallback: given a single verified memory address from a
/// CE-like value scan (no DR0 breakpoint required), scans backward up to 0x400 bytes to
/// recover the owning live Unity Mono / IL2CPP managed object (by validating object header ->
/// MonoVTable/Il2CppClass -> exact field offset match) or Native C++ RTTI / POD struct, and
/// surfaces all sibling live scalar fields (plus 1-hop Unity custom scalar wrappers) with
/// full read/write/lock identity guards.
/// </summary>
internal static class ReverseHostObjectResolver
{
    const int MaxBackwardScanBytes = 0x400;
    const int MaxFields = 32;
    const ushort FieldAttrStatic = 0x0010;
    const ushort FieldAttrLiteral = 0x0040;

    static readonly string[] FrameworkNamespacePrefixes =
    [
        "System", "Microsoft", "Mono", "UnityEngine", "Unity", "TMPro",
        "DG.Tweening", "Cinemachine", "FMOD", "Steamworks", "Newtonsoft"
    ];

    static bool IsValidAddress(ulong p) => p >= 0x10000UL && p < 0x0000800000000000UL;

    internal static DissectedStructResult? TryDissectFromAddress(
        IMemorySource source,
        ulong valueAddress,
        int valueSize = 4,
        string? valueTypeHint = null,
        string? anchorConcept = null,
        MonoLayout? monoLayout = null,
        UnityIl2CppRuntimeDiscovery.Il2CppLayout? il2cppLayout = null,
        RuntimePriorGuide? priorGuide = null)
    {
        if (!IsValidAddress(valueAddress))
            return null;

        var reader = new BoundedReader(source, maximumBytes: 2 * 1048576, maximumSeconds: 2);

        // 1. Unity Mono managed heap reverse-dissection
        var mLayout = monoLayout;
        if (mLayout == null && FindMonoModule(source) is { } monoMod)
            mLayout = UnityMonoRuntimeDiscovery.TryDecodeLayout(reader, monoMod);
        if (mLayout != null)
        {
            var monoRes = TryReverseMonoHostObject(source, reader, mLayout, valueAddress);
            if (monoRes != null)
                return monoRes;
        }

        // 2. Unity IL2CPP managed heap reverse-dissection
        var ilLayout = il2cppLayout;
        if (ilLayout == null && UnityIl2CppRuntimeDiscovery.FindGameAssembly(source) is { } gameAsm)
            ilLayout = UnityIl2CppRuntimeDiscovery.TryDecodeLayout(reader, gameAsm, out _);
        if (ilLayout != null)
        {
            var ilRes = TryReverseIl2CppHostObject(source, reader, ilLayout, valueAddress);
            if (ilRes != null)
                return ilRes;
        }

        // 3. Native C++ RTTI / POD struct neighbor fallback (zero DR0 required)
        return TryReverseNativeStruct(source, valueAddress, valueSize, valueTypeHint, anchorConcept, priorGuide);
    }

    static DissectedStructResult? TryReverseMonoHostObject(
        IMemorySource source,
        BoundedReader reader,
        MonoLayout layout,
        ulong valueAddress)
    {
        ulong aligned = valueAddress & ~7UL;
        ulong minObj = aligned > (ulong)MaxBackwardScanBytes ? aligned - (ulong)MaxBackwardScanBytes : 0x10000UL;

        for (ulong cand = aligned - 0x10UL; cand >= minObj && cand >= 0x10000UL; cand -= 8UL)
        {
            int delta = (int)(valueAddress - cand);
            if (delta < 0x10 || delta > MaxBackwardScanBytes) continue;

            if (!TryReadU64(reader, cand, out ulong vtPtr) || !Pointer(vtPtr)) continue;
            if (!TryReadU64(reader, vtPtr, out ulong klassPtr) || !Pointer(klassPtr)) continue;

            // Validate vtable initialized flag when available
            if (layout.VTableFlagsOffset >= 0 && layout.VTableInitializedMask != 0)
            {
                if (!TryReadU8(reader, vtPtr + (uint)layout.VTableFlagsOffset, out byte vtFlags)
                    || (vtFlags & layout.VTableInitializedMask) == 0)
                    continue;
            }

            // Validate class name & namespace
            if (!TryReadMonoClassName(reader, layout, klassPtr, out string clsName, out string clsNs))
                continue;
            if (IsFrameworkNamespace(clsNs))
                continue;

            // Cross-verify klass -> fields has at least one field whose parent == klassPtr (strong structural proof)
            var hierarchyFields = CollectMonoInstanceFields(reader, layout, klassPtr);
            if (hierarchyFields.Count == 0)
                continue;

            // Check if any scalar field sits at exact offset == delta
            int anchorIdx = -1;
            for (int i = 0; i < hierarchyFields.Count; i++)
            {
                var hf = hierarchyFields[i];
                if (hf.Offset == delta && hf.ScalarType != null)
                {
                    anchorIdx = i;
                    break;
                }
            }
            if (anchorIdx < 0)
                continue;

            string safeCls = NativeStructNeighborDissector.SanitizeIdentifier(clsName);
            var fields = new List<DissectedStructField>(Math.Min(hierarchyFields.Count, MaxFields));
            var usedOffsets = new HashSet<int>();

            // Emit anchor first, then all sibling scalars, then 1-hop custom scalar wrapper references
            var ordered = hierarchyFields
                .Select((f, idx) => (Field: f, IsAnchor: idx == anchorIdx))
                .OrderByDescending(x => x.IsAnchor)
                .ThenBy(x => x.Field.ScalarType == null ? 1 : 0)
                .ThenBy(x => x.Field.Offset);

            foreach (var (hf, isAnchor) in ordered)
            {
                if (fields.Count >= MaxFields) break;
                if (hf.Offset < 0x10 || !usedOffsets.Add(hf.Offset)) continue;

                if (hf.ScalarType != null)
                {
                    ulong fAddr = cand + (uint)hf.Offset;
                    var (min, max, intOnly) = NativeStructNeighborDissector.ScalarBounds(hf.ScalarType);
                    string fieldKey = $"{safeCls}.{hf.Name}";
                    fields.Add(new DissectedStructField(
                        hf.Offset, fAddr, hf.ScalarType, min, max, intOnly,
                        IsAnchor: isAnchor,
                        IsCodeConfirmed: true,
                        IsWriteSite: isAnchor,
                        IsPairedMax: false,
                        Label: hf.Name,
                        FieldName: fieldKey));
                }
                else if (hf.IsObjectRef)
                {
                    // Try 1-hop unwrap for custom scalar wrappers (e.g. RNumber, ReactiveProperty)
                    if (TryUnwrapMonoWrapperField(reader, layout, cand, hf.Offset, hf.Name, safeCls, out var wrappedField))
                        fields.Add(wrappedField);
                }
            }

            if (fields.Count == 0) continue;

            var chain = NativeStructNeighborDissector.TryTraceStaticPointerChain(source, cand, maxScanBytes: 4 * 1024 * 1024, maxElapsedMs: 80);
            return new DissectedStructResult(
                ObjectBase: cand,
                AnchorOffset: delta,
                BaseRegisterName: "MONO",
                RttiClassName: clsName,
                ExpectedVftable: vtPtr,
                InstructionAddress: 0,
                InstructionGuardBytes: [],
                ModuleName: "Mono反向剖析",
                ModuleRva: 0,
                Fields: fields,
                StaticPointerChain: chain);
        }

        return null;
    }

    sealed record ManagedFieldDesc(string Name, int Offset, string? ScalarType, bool IsObjectRef);

    static bool TryReadMonoClassName(BoundedReader reader, MonoLayout layout, ulong klassPtr, out string clsName, out string clsNs)
    {
        clsName = "";
        clsNs = "";
        if (!TryReadU64(reader, klassPtr + (uint)layout.ClassNameOffset, out ulong namePtr) || !IsValidAddress(namePtr))
            return false;
        string? rawName = ReadCString(reader, namePtr, 96);
        if (!IsValidManagedIdentifier(rawName))
            return false;
        clsName = rawName!;
        if (layout.ClassNamespaceOffset >= 0
            && TryReadU64(reader, klassPtr + (uint)layout.ClassNamespaceOffset, out ulong nsPtr)
            && IsValidAddress(nsPtr))
        {
            clsNs = ReadCString(reader, nsPtr, 96) ?? "";
        }
        return true;
    }

    static List<ManagedFieldDesc> CollectMonoInstanceFields(BoundedReader reader, MonoLayout layout, ulong startKlass)
    {
        var result = new List<ManagedFieldDesc>();
        var visited = new HashSet<ulong>();
        ulong cur = startKlass;
        bool verifiedAnyParent = false;

        for (int depth = 0; depth < 5 && Pointer(cur) && visited.Add(cur); depth++)
        {
            if (!TryReadU32(reader, cur + (uint)layout.ClassFieldCountOffset, out uint fCount) || fCount > 256)
                break;
            if (fCount > 0 && TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fieldsPtr) && Pointer(fieldsPtr))
            {
                for (uint i = 0; i < fCount; i++)
                {
                    ulong fp = fieldsPtr + i * (uint)layout.FieldStructSize;
                    if (!TryReadU64(reader, fp + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != cur)
                    {
                        if (i == 0 && depth == 0) return [];
                        continue;
                    }
                    verifiedAnyParent = true;
                    if (!TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fNamePtr) || !IsValidAddress(fNamePtr)) continue;
                    string? rawFieldName = ReadCString(reader, fNamePtr, 96);
                    if (string.IsNullOrWhiteSpace(rawFieldName)) continue;
                    string cleanName = CleanBackingFieldName(rawFieldName);
                    if (cleanName.Length == 0) continue;

                    if (!TryReadU64(reader, fp, out ulong typePtr) || !Pointer(typePtr)) continue;
                    if (!TryReadU16(reader, typePtr + (uint)layout.TypeAttrsOffset, out ushort attrs)) continue;
                    if ((attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
                    if (!TryReadU8(reader, typePtr + (uint)layout.TypeKindOffset, out byte kind)) continue;
                    if (!TryReadI32(reader, fp + (uint)layout.FieldOffsetOffset, out int offset)) continue;
                    if (offset < 0x10 || offset > MaxBackwardScanBytes) continue;

                    string? scalarType = MapMonoTypeKind(kind);
                    bool isObjRef = kind is MonoTypeClass or MonoTypeGenericInst;
                    if (scalarType != null || isObjRef)
                        result.Add(new ManagedFieldDesc(cleanName, offset, scalarType, isObjRef));
                }
            }
            if (layout.ClassParentOffset < 0
                || !TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong parent)
                || !Pointer(parent) || parent == cur)
                break;
            if (!TryReadMonoClassName(reader, layout, parent, out string pName, out string pNs)
                || pName is "Object" or "MonoBehaviour" or "Behaviour" or "Component" or "ScriptableObject"
                || IsFrameworkNamespace(pNs))
                break;
            cur = parent;
        }

        return verifiedAnyParent ? result : [];
    }

    static bool TryUnwrapMonoWrapperField(
        BoundedReader reader,
        MonoLayout layout,
        ulong hostObj,
        int slotOffset,
        string fieldName,
        string safeHostCls,
        out DissectedStructField wrapped)
    {
        wrapped = null!;
        ulong slotAddr = hostObj + (uint)slotOffset;
        byte[]? slotBytes = reader.Raw(slotAddr, 8);
        if (slotBytes == null) return false;
        ulong childPtr = BinaryPrimitives.ReadUInt64LittleEndian(slotBytes);
        if (!Pointer(childPtr)) return false;

        byte[]? childVtBytes = reader.Raw(childPtr, 8);
        if (childVtBytes == null) return false;
        ulong childVt = BinaryPrimitives.ReadUInt64LittleEndian(childVtBytes);
        if (!Pointer(childVt)) return false;
        if (!TryReadU64(reader, childVt, out ulong childKlass) || !Pointer(childKlass)) return false;
        if (!TryReadMonoClassName(reader, layout, childKlass, out string childClsName, out string childNs)) return false;
        if (IsFrameworkNamespace(childNs)) return false;
        if (!IsReactiveScalarWrapperClass(childClsName) && !IsPotentialCustomScalarWrapper(fieldName, childClsName))
            return false;

        var innerFields = CollectMonoInstanceFields(reader, layout, childKlass);
        ManagedFieldDesc? best = null;
        int bestScore = 0;
        int distinctScalars = 0;
        foreach (var inf in innerFields)
        {
            if (inf.ScalarType == null) continue;
            if (IsDistinctGameplayScalarName(inf.Name)) distinctScalars++;
            int sc = ScoreWrapperScalarValueFieldName(inf.Name);
            if (sc > bestScore)
            {
                bestScore = sc;
                best = inf;
            }
        }
        if (best == null || bestScore <= 0 || distinctScalars >= 2)
            return false;

        ulong valAddr = childPtr + (uint)best.Offset;
        var (min, max, intOnly) = NativeStructNeighborDissector.ScalarBounds(best.ScalarType!);
        var guards = new Godot4MemoryGuard[]
        {
            new(slotAddr, slotBytes),
            new(childPtr, childVtBytes)
        };
        wrapped = new DissectedStructField(
            slotOffset,
            valAddr,
            best.ScalarType!,
            min, max, intOnly,
            IsAnchor: false,
            IsCodeConfirmed: true,
            IsWriteSite: false,
            IsPairedMax: false,
            Label: fieldName,
            FieldName: $"{safeHostCls}.{fieldName}",
            UseAbsoluteAddress: true,
            ExtraFieldGuards: guards);
        return true;
    }

    static DissectedStructResult? TryReverseIl2CppHostObject(
        IMemorySource source,
        BoundedReader reader,
        UnityIl2CppRuntimeDiscovery.Il2CppLayout layout,
        ulong valueAddress)
    {
        if (layout.ClassNameOffset < 0 || layout.ClassFieldsOffset < 0 || layout.ClassFieldCountOffset < 0
            || layout.FieldTypeOffset < 0 || layout.FieldParentOffset < 0 || layout.FieldOffsetOffset < 0)
            return null;

        ulong aligned = valueAddress & ~7UL;
        ulong minObj = aligned > (ulong)MaxBackwardScanBytes ? aligned - (ulong)MaxBackwardScanBytes : 0x10000UL;

        for (ulong cand = aligned - 0x10UL; cand >= minObj && cand >= 0x10000UL; cand -= 8UL)
        {
            int delta = (int)(valueAddress - cand);
            if (delta < 0x10 || delta > MaxBackwardScanBytes) continue;

            if (!TryReadU64(reader, cand, out ulong klassPtr) || !Pointer(klassPtr)) continue;
            // Il2CppObject.monitor at +8 must be 0 or valid pointer
            if (!TryReadU64(reader, cand + 8, out ulong monitor) || (monitor != 0 && !Pointer(monitor))) continue;

            if (!TryReadIl2CppClassName(reader, layout, klassPtr, out string clsName, out string clsNs))
                continue;
            if (IsFrameworkNamespace(clsNs))
                continue;

            var hierarchyFields = CollectIl2CppInstanceFields(reader, layout, klassPtr);
            if (hierarchyFields.Count == 0)
                continue;

            int anchorIdx = -1;
            for (int i = 0; i < hierarchyFields.Count; i++)
            {
                if (hierarchyFields[i].Offset == delta && hierarchyFields[i].ScalarType != null)
                {
                    anchorIdx = i;
                    break;
                }
            }
            if (anchorIdx < 0)
                continue;

            string safeCls = NativeStructNeighborDissector.SanitizeIdentifier(clsName);
            var fields = new List<DissectedStructField>(Math.Min(hierarchyFields.Count, MaxFields));
            var usedOffsets = new HashSet<int>();

            var ordered = hierarchyFields
                .Select((f, idx) => (Field: f, IsAnchor: idx == anchorIdx))
                .Where(x => x.Field.ScalarType != null)
                .OrderByDescending(x => x.IsAnchor)
                .ThenBy(x => x.Field.Offset);

            foreach (var (hf, isAnchor) in ordered)
            {
                if (fields.Count >= MaxFields) break;
                if (hf.Offset < 0x10 || !usedOffsets.Add(hf.Offset)) continue;

                ulong fAddr = cand + (uint)hf.Offset;
                var (min, max, intOnly) = NativeStructNeighborDissector.ScalarBounds(hf.ScalarType!);
                fields.Add(new DissectedStructField(
                    hf.Offset, fAddr, hf.ScalarType!, min, max, intOnly,
                    IsAnchor: isAnchor,
                    IsCodeConfirmed: true,
                    IsWriteSite: isAnchor,
                    IsPairedMax: false,
                    Label: hf.Name,
                    FieldName: $"{safeCls}.{hf.Name}"));
            }

            if (fields.Count == 0) continue;

            var chain = NativeStructNeighborDissector.TryTraceStaticPointerChain(source, cand, maxScanBytes: 4 * 1024 * 1024, maxElapsedMs: 80);
            return new DissectedStructResult(
                ObjectBase: cand,
                AnchorOffset: delta,
                BaseRegisterName: "IL2CPP",
                RttiClassName: clsName,
                ExpectedVftable: klassPtr,
                InstructionAddress: 0,
                InstructionGuardBytes: [],
                ModuleName: "IL2CPP反向剖析",
                ModuleRva: 0,
                Fields: fields,
                StaticPointerChain: chain);
        }

        return null;
    }

    static bool TryReadIl2CppClassName(BoundedReader reader, UnityIl2CppRuntimeDiscovery.Il2CppLayout layout, ulong klassPtr, out string clsName, out string clsNs)
    {
        clsName = "";
        clsNs = "";
        if (!TryReadU64(reader, klassPtr + (uint)layout.ClassNameOffset, out ulong namePtr) || !IsValidAddress(namePtr))
            return false;
        string? rawName = ReadCString(reader, namePtr, 96);
        if (!IsValidManagedIdentifier(rawName))
            return false;
        clsName = rawName!;
        if (layout.ClassNamespaceOffset >= 0
            && TryReadU64(reader, klassPtr + (uint)layout.ClassNamespaceOffset, out ulong nsPtr)
            && IsValidAddress(nsPtr))
        {
            clsNs = ReadCString(reader, nsPtr, 96) ?? "";
        }
        return true;
    }

    static List<ManagedFieldDesc> CollectIl2CppInstanceFields(BoundedReader reader, UnityIl2CppRuntimeDiscovery.Il2CppLayout layout, ulong startKlass)
    {
        var result = new List<ManagedFieldDesc>();
        var visited = new HashSet<ulong>();
        ulong cur = startKlass;
        bool verifiedAnyParent = false;

        for (int depth = 0; depth < 5 && Pointer(cur) && visited.Add(cur); depth++)
        {
            uint fCount;
            if (layout.FieldCountIsU16)
            {
                if (!TryReadU16(reader, cur + (uint)layout.ClassFieldCountOffset, out ushort c16)) break;
                fCount = c16;
            }
            else
            {
                if (!TryReadU32(reader, cur + (uint)layout.ClassFieldCountOffset, out fCount)) break;
            }
            if (fCount > 256) break;
            if (fCount > 0 && TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fieldsPtr) && Pointer(fieldsPtr))
            {
                for (uint i = 0; i < fCount; i++)
                {
                    ulong fp = fieldsPtr + i * (uint)layout.FieldStructSize;
                    if (!TryReadU64(reader, fp + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != cur)
                    {
                        if (i == 0 && depth == 0) return [];
                        continue;
                    }
                    verifiedAnyParent = true;
                    if (!TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fNamePtr) || !IsValidAddress(fNamePtr)) continue;
                    string? rawName = ReadCString(reader, fNamePtr, 96);
                    if (string.IsNullOrWhiteSpace(rawName)) continue;
                    string cleanName = CleanBackingFieldName(rawName);
                    if (cleanName.Length == 0) continue;

                    if (!TryReadU64(reader, fp + (uint)layout.FieldTypeOffset, out ulong typePtr) || !Pointer(typePtr)) continue;
                    if (!TryReadU16(reader, typePtr + (uint)layout.TypeAttrsOffset, out ushort attrs)) continue;
                    if ((attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
                    if (!TryReadU8(reader, typePtr + (uint)layout.TypeKindOffset, out byte kind)) continue;
                    if (!TryReadI32(reader, fp + (uint)layout.FieldOffsetOffset, out int offset)) continue;
                    if (offset < 0x10 || offset > MaxBackwardScanBytes) continue;

                    string? scalarType = MapMonoTypeKind(kind);
                    if (scalarType != null)
                        result.Add(new ManagedFieldDesc(cleanName, offset, scalarType, IsObjectRef: false));
                }
            }
            if (layout.ClassParentOffset < 0
                || !TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong parent)
                || !Pointer(parent) || parent == cur)
                break;
            if (!TryReadIl2CppClassName(reader, layout, parent, out string pName, out string pNs)
                || pName is "Object" or "MonoBehaviour" or "Behaviour" or "Component" or "ScriptableObject"
                || IsFrameworkNamespace(pNs))
                break;
            cur = parent;
        }

        return verifiedAnyParent ? result : [];
    }

    static DissectedStructResult? TryReverseNativeStruct(
        IMemorySource source,
        ulong valueAddress,
        int valueSize,
        string? valueTypeHint,
        string? anchorConcept,
        RuntimePriorGuide? priorGuide)
    {
        ulong aligned = valueAddress & ~7UL;
        ulong objectBase = aligned >= 0x40UL ? aligned - 0x40UL : aligned;
        ulong expectedVftable = 0;
        string? rttiClassName = null;

        // Scan backward up to 0x200 bytes for an MSVC x64 RTTI vftable pointer
        byte[] ptrBuf = new byte[8];
        ulong minScan = aligned > 0x200UL ? aligned - 0x200UL : 0x10000UL;
        for (ulong cand = aligned; cand >= minScan && cand >= 0x10000UL; cand -= 8UL)
        {
            if (valueAddress - cand < 8UL) continue;
            if (!source.Read(cand, ptrBuf, 8)) continue;
            ulong vptr = BinaryPrimitives.ReadUInt64LittleEndian(ptrBuf);
            if (NativeStructNeighborDissector.TryResolveMsvcX64RttiClassName(source, vptr, out string? clsName))
            {
                objectBase = cand;
                expectedVftable = vptr;
                rttiClassName = clsName;
                break;
            }
        }

        int anchorOff = (int)(valueAddress - objectBase);
        if (anchorOff < 0 || anchorOff > 0x400) return null;

        string anchorType = !string.IsNullOrWhiteSpace(valueTypeHint)
            ? valueTypeHint
            : GuessScalarTypeAtAddress(source, valueAddress, valueSize);

        var guide = priorGuide ?? RuntimePriorGuide.Default;
        string classPrefix = !string.IsNullOrWhiteSpace(rttiClassName)
            ? NativeStructNeighborDissector.SanitizeIdentifier(rttiClassName)
            : FormattableString.Invariant($"Struct_{objectBase:X}");

        var fields = new List<DissectedStructField>(MaxFields);
        if (NativeStructNeighborDissector.ReadAndValidateLiveScalar(source, valueAddress, anchorType, isAnchor: true, out string effAnchorType))
        {
            var (min, max, intOnly) = NativeStructNeighborDissector.ScalarBounds(effAnchorType);
            fields.Add(new DissectedStructField(
                anchorOff, valueAddress, effAnchorType, min, max, intOnly,
                IsAnchor: true, IsCodeConfirmed: false, IsWriteSite: false, IsPairedMax: false,
                Label: FormattableString.Invariant($"定位锚点 (+0x{anchorOff:X})"),
                FieldName: $"reverse.{classPrefix}.off_{anchorOff:X}"));
        }

        int startOff = expectedVftable != 0 ? 8 : 0;
        int endOff = Math.Min(anchorOff + 0x100, 0x300);
        for (int off = startOff; off <= endOff && fields.Count < 20; off += 4)
        {
            if (off == anchorOff) continue;
            ulong addr = objectBase + (uint)off;
            string? pickedType = PickPlausibleNeighborType(source, addr);
            if (pickedType == null) continue;

            var (min, max, intOnly) = NativeStructNeighborDissector.ScalarBounds(pickedType);
            RuntimePriorGuide.StructNeighborHint? hint = !string.IsNullOrWhiteSpace(anchorConcept)
                ? guide.PredictNativeStructNeighbor(anchorConcept, off - anchorOff, pickedType)
                : null;
            string label = hint != null
                ? FormattableString.Invariant($"推测：{hint.ZhLabel} (+0x{off:X} · {(int)Math.Round(hint.ConditionalProb * 100)}% 共现)")
                : FormattableString.Invariant($"同结构相邻标量 (+0x{off:X})");

            fields.Add(new DissectedStructField(
                off, addr, pickedType, min, max, intOnly,
                IsAnchor: false, IsCodeConfirmed: false, IsWriteSite: false, IsPairedMax: false,
                Label: label,
                FieldName: $"reverse.{classPrefix}.off_{off:X}"));
        }

        if (fields.Count == 0) return null;

        var chain = NativeStructNeighborDissector.TryTraceStaticPointerChain(source, objectBase, maxScanBytes: 4 * 1024 * 1024, maxElapsedMs: 80);
        return new DissectedStructResult(
            ObjectBase: objectBase,
            AnchorOffset: anchorOff,
            BaseRegisterName: expectedVftable != 0 ? "RTTI" : "MEM",
            RttiClassName: rttiClassName,
            ExpectedVftable: expectedVftable,
            InstructionAddress: 0,
            InstructionGuardBytes: [],
            ModuleName: expectedVftable != 0 ? "Native RTTI反向剖析" : "内存邻域结构剖析",
            ModuleRva: 0,
            Fields: fields,
            StaticPointerChain: chain);
    }

    static string GuessScalarTypeAtAddress(IMemorySource source, ulong addr, int valueSize)
    {
        if (valueSize == 8)
        {
            byte[] b8 = new byte[8];
            if (source.Read(addr, b8, 8))
            {
                double d = BinaryPrimitives.ReadDoubleLittleEndian(b8);
                if (double.IsFinite(d) && Math.Abs(d) >= 1e-4 && Math.Abs(d) <= 1e9)
                    return "Float64";
            }
            return "Int64";
        }
        if (valueSize == 2) return "Int16";
        if (valueSize == 1) return "Byte";

        byte[] b4 = new byte[4];
        if (source.Read(addr, b4, 4))
        {
            float f = BinaryPrimitives.ReadSingleLittleEndian(b4);
            int i = BinaryPrimitives.ReadInt32LittleEndian(b4);
            if (float.IsFinite(f) && Math.Abs(f) >= 0.01f && Math.Abs(f) <= 1e7f && Math.Abs(i) > 100_000_000)
                return "Float32";
        }
        return "Int32";
    }

    static string? PickPlausibleNeighborType(IMemorySource source, ulong addr)
    {
        // Reject 8-byte aligned user-space pointers
        if ((addr & 7UL) == 0)
        {
            byte[] p8 = new byte[8];
            if (source.Read(addr, p8, 8))
            {
                ulong q = BinaryPrimitives.ReadUInt64LittleEndian(p8);
                if (q >= 0x0000010000000000UL && q < 0x0000800000000000UL)
                    return null;
            }
        }
        byte[] b4 = new byte[4];
        if (!source.Read(addr, b4, 4)) return null;
        int iv = BinaryPrimitives.ReadInt32LittleEndian(b4);
        if (iv == 0) return null; // Skip zero padding in heuristic neighbor scan
        if (iv is > 0 and <= 10_000_000)
            return "Int32";
        float fv = BinaryPrimitives.ReadSingleLittleEndian(b4);
        if (float.IsFinite(fv) && fv >= 0.01f && fv <= 10_000_000f)
            return "Float32";
        return null;
    }

    static string? MapMonoTypeKind(byte kind) => kind switch
    {
        MonoTypeBoolean => "Bool",
        MonoTypeI1 => "SByte",
        MonoTypeU1 => "Byte",
        MonoTypeI2 => "Int16",
        MonoTypeU2 => "UInt16",
        MonoTypeI4 => "Int32",
        MonoTypeU4 => "UInt32",
        MonoTypeI8 => "Int64",
        MonoTypeU8 => "UInt64",
        MonoTypeR4 => "Float32",
        MonoTypeR8 => "Float64",
        _ => null
    };

    static string CleanBackingFieldName(string raw)
    {
        string s = raw.Trim();
        if (s.StartsWith('<') && s.IndexOf(">k__BackingField", StringComparison.Ordinal) is int k && k > 1)
            return s[1..k];
        if (s.StartsWith('<') || s.Contains('$', StringComparison.Ordinal))
            return "";
        return s;
    }

    static bool IsValidManagedIdentifier(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length < 2 || name.Length > 96)
            return false;
        char c0 = name[0];
        if (!(char.IsAsciiLetter(c0) || c0 == '_'))
            return false;
        for (int i = 1; i < name.Length; i++)
        {
            char c = name[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '`' or '+'))
                return false;
        }
        return true;
    }

    static bool IsFrameworkNamespace(string ns)
    {
        if (string.IsNullOrEmpty(ns)) return false;
        foreach (string p in FrameworkNamespacePrefixes)
        {
            if (ns.Equals(p, StringComparison.OrdinalIgnoreCase)
                || ns.StartsWith(p + ".", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
