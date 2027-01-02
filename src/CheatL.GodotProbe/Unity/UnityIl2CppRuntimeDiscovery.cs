// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using CheatL.Core;
using static CheatL.GodotProbe.Unity.UnityMonoRuntimeDiscovery;

namespace CheatL.GodotProbe.Unity;

/// <summary>
/// Read-only external IL2CPP runtime walker for Unity 64-bit processes.
/// Dynamically decodes offsets and runtime registration slots from loaded GameAssembly.dll
/// C API exports (zero injection, zero hardcoded RVA offsets, zero game-specific names) and
/// surfaces guarded static &amp; singleton scalars.
/// </summary>
internal static partial class UnityIl2CppRuntimeDiscovery
{
    const int Il2CppObjectHeaderBytes = 16;

    internal sealed record Il2CppLayout(
        ulong ModuleBase,
        uint ModuleSize,
        ulong AssembliesVectorVa,
        int AsmImageOffset,
        int ImageNameOffset,
        int ImageTypeCountOffset,
        int ImageMetaHandleOffset,
        bool ImageMetaHandleIsPointer,
        ulong TypeInfoTableSlotVa,
        int ClassNameOffset,
        int ClassNamespaceOffset,
        int ClassParentOffset,
        int ClassStaticFieldsOffset,
        int ClassFieldsOffset,
        int ClassFieldCountOffset,
        bool FieldCountIsU16,
        int ClassEnumBitfieldsOffset,
        uint EnumBitMask,
        int FieldStructSize,
        int FieldNameOffset,
        int FieldTypeOffset,
        int FieldParentOffset,
        int FieldOffsetOffset,
        int TypeAttrsOffset,
        int TypeKindOffset,
        int ObjectClassOffset,
        int ClassElementClassOffset = -1,
        int ClassInstanceSizeOffset = -1,
        int ClassElementSizeOffset = -1,
        ulong GcHandlesArrayVa = 0,
        int GcHandleStride = 0,
        int GcHandleTableCount = 0,
        int GcHandleBitmapOffset = 0,
        int GcHandleEntriesOffset = 8,
        int GcHandleSizeOffset = 16,
        int GcHandleTypeOffset = 20,
        int GcHandleChunkSize = 0);

    internal sealed record FieldSpec(
        ulong TypeInfoSlotAddress,
        ulong ClassAddress,
        ulong StaticDataAddress,
        ulong StaticSlotAddress,
        ulong ObjectAddress,
        ulong ObjectClassAddress,
        ulong FieldAddress,
        string ImageName,
        string ClassName,
        string Namespace,
        string FieldName,
        string? SingletonMemberName,
        byte ValueType,
        string TargetType,
        double Minimum,
        double Maximum,
        bool IntegerOnly,
        int EvidenceRank,
        string? ParentClassName = null,
        ulong ParentStaticSlotAddress = 0,
        ulong ParentObjectAddress = 0,
        bool IncludeMemberInNestedName = false,
        ulong ArraySlotAddress = 0,
        ulong ArrayAddress = 0,
        ulong ArrayClassAddress = 0,
        ulong ArrayLength = 0,
        string? ArrayElementKey = null,
        UnityContainerBinding? Container = null,
        ulong CachedPtrSlotAddress = 0,
        ulong ExpectedCachedPtr = 0,
        ulong ParentCachedPtrSlotAddress = 0,
        ulong ExpectedParentCachedPtr = 0,
        IReadOnlyList<Godot4MemoryGuard>? ExtraChainGuards = null,
        UnityObscuredCodec.ObscuredBinding? Obscured = null,
        ulong GcHandleSlotAddress = 0,
        ulong GcHandleExpectedRaw = 0);

    internal sealed record DiscoveryResult(
        Il2CppLayout? Layout,
        IReadOnlyList<FieldSpec> Specs,
        IReadOnlyList<Godot4TrialTarget> Targets,
        string Summary,
        IReadOnlyList<ulong>? WatchedNullSingletonSlots = null,
        IReadOnlyList<InventoryItemSpec>? InventorySpecs = null,
        IReadOnlyList<Godot4TrialTarget>? InventoryTargets = null,
        IReadOnlyList<(ulong CountAddress, int Count)>? WatchedInventoryCounts = null,
        IReadOnlyList<FieldSpec>? DormantZeroSpecs = null,
        IReadOnlyList<UnitySelectionTracker.WatchedSelectionSlot>? SelectionSlots = null);

    internal static ModuleInfo? FindGameAssembly(IMemorySource source)
    {
        var candidates = source.Modules
            .Where(m => m.Name.Equals("GameAssembly.dll", StringComparison.OrdinalIgnoreCase))
            .Take(2)
            .ToArray();
        return candidates is [var mod] && mod.Length > 0x400 && BoundedReader.Pointer(mod.Address)
            ? mod
            : null;
    }

    internal static Il2CppLayout? TryDecodeLayout(BoundedReader reader, ModuleInfo gameAssembly, out string failureReason)
    {
        failureReason = "";
        var exports = ReadPeExports(reader, gameAssembly);
        if (exports == null || exports.Count == 0)
        {
            failureReason = "GameAssembly.dll 未暴露可读 PE 导出表，暂不支持 IL2CPP 运行时托管直读（可继续使用倍速与扫描）。";
            return null;
        }

        ulong assembliesVecVa = exports.TryGetValue("il2cpp_domain_get_assemblies", out uint rvaDomAsms)
            ? DecodeAssembliesVectorVa(reader, gameAssembly, gameAssembly.Address + rvaDomAsms)
            : 0;
        int asmImageOff = exports.TryGetValue("il2cpp_assembly_get_image", out uint rvaAsmImg)
            ? DecodeSimpleRegLoad64(reader, gameAssembly.Address + rvaAsmImg, 24)
            : -1;
        int imgNameOff = exports.TryGetValue("il2cpp_image_get_name", out uint rvaImgName)
            ? DecodeSimpleRegLoad64(reader, gameAssembly.Address + rvaImgName, 24)
            : 0;
        if (imgNameOff < 0) imgNameOff = 0;

        int imgTypeCountOff = exports.TryGetValue("il2cpp_image_get_class_count", out uint rvaImgCount)
            ? DecodeImageTypeCountOffset(reader, gameAssembly, gameAssembly.Address + rvaImgCount)
            : -1;

        int imgMetaHandleOff = -1;
        bool imgMetaHandleIsPtr = true;
        ulong typeInfoTableSlotVa = 0;
        if (exports.TryGetValue("il2cpp_image_get_class", out uint rvaImgGetClass))
        {
            DecodeImageGetClassLayout(reader, gameAssembly, gameAssembly.Address + rvaImgGetClass,
                out imgMetaHandleOff, out imgMetaHandleIsPtr, out typeInfoTableSlotVa);
        }

        int clsNameOff = exports.TryGetValue("il2cpp_class_get_name", out uint rvaClsName)
            ? DecodeSimpleRegLoad64(reader, gameAssembly.Address + rvaClsName, 24)
            : -1;
        int clsNsOff = exports.TryGetValue("il2cpp_class_get_namespace", out uint rvaClsNs)
            ? DecodeSimpleRegLoad64(reader, gameAssembly.Address + rvaClsNs, 24)
            : -1;
        int clsParentOff = exports.TryGetValue("il2cpp_class_get_parent", out uint rvaClsParent)
            ? DecodeSimpleRegLoad64(reader, gameAssembly.Address + rvaClsParent, 24)
            : -1;
        int clsStaticOff = exports.TryGetValue("il2cpp_class_get_static_field_data", out uint rvaClsStatic)
            ? DecodeSimpleRegLoad64(reader, gameAssembly.Address + rvaClsStatic, 24)
            : -1;

        int clsFieldsOff = -1;
        int clsFieldCountOff = -1;
        bool fieldCountIsU16 = true;
        int fieldStride = 0;
        if (exports.TryGetValue("il2cpp_class_get_fields", out uint rvaClsFields))
        {
            DecodeClassFieldsOffsets(reader, gameAssembly.Address + rvaClsFields,
                out clsFieldsOff, out clsFieldCountOff, out fieldCountIsU16, out fieldStride);
        }

        (int clsEnumBitOff, int enumShift) = exports.TryGetValue("il2cpp_class_is_enum", out uint rvaIsEnum)
            ? DecodeFlagShift(reader, gameAssembly.Address + rvaIsEnum)
            : (-1, -1);

        int fldNameOff = exports.TryGetValue("il2cpp_field_get_name", out uint rvaFldName)
            ? DecodeSimpleRegLoad64(reader, gameAssembly.Address + rvaFldName, 24)
            : -1;
        int fldTypeOff = exports.TryGetValue("il2cpp_field_get_type", out uint rvaFldType)
            ? DecodeSimpleRegLoad64(reader, gameAssembly.Address + rvaFldType, 24)
            : -1;
        int fldParentOff = exports.TryGetValue("il2cpp_field_get_parent", out uint rvaFldParent)
            ? DecodeSimpleRegLoad64(reader, gameAssembly.Address + rvaFldParent, 24)
            : -1;
        int fldOffOff = exports.TryGetValue("il2cpp_field_get_offset", out uint rvaFldOff)
            ? DecodeFieldOffsetOffset(reader, gameAssembly.Address + rvaFldOff)
            : -1;
        int typeAttrsOff = exports.TryGetValue("il2cpp_type_get_attrs", out uint rvaTypeAttrs)
            ? DecodeSimpleRegLoadU16(reader, gameAssembly.Address + rvaTypeAttrs, 24)
            : -1;
        int typeKindOff = exports.TryGetValue("il2cpp_type_get_type", out uint rvaTypeKind)
            ? DecodeSimpleRegLoadI8(reader, gameAssembly.Address + rvaTypeKind, 24)
            : -1;
        int objClassOff = exports.TryGetValue("il2cpp_object_get_class", out uint rvaObjCls)
            ? DecodeSimpleRegLoad64(reader, gameAssembly.Address + rvaObjCls, 24)
            : 0;
        if (objClassOff < 0) objClassOff = 0;
        int clsElementClassOff = exports.TryGetValue("il2cpp_class_get_element_class", out uint rvaElemCls)
            ? DecodeSimpleRegLoad64(reader, gameAssembly.Address + rvaElemCls, 24)
            : -1;
        int clsInstanceSizeOff = exports.TryGetValue("il2cpp_class_instance_size", out uint rvaInstSize)
            ? DecodeClassSizeOffset(reader, gameAssembly.Address + rvaInstSize)
            : -1;
        int clsElementSizeOff = exports.TryGetValue("il2cpp_array_element_size", out uint rvaArrElemSize)
            ? DecodeClassSizeOffset(reader, gameAssembly.Address + rvaArrElemSize)
            : -1;

        if (assembliesVecVa == 0 || asmImageOff < 0 || imgTypeCountOff < 0 || imgMetaHandleOff < 0
            || typeInfoTableSlotVa == 0 || clsNameOff < 0 || clsNsOff < 0 || clsStaticOff < 0
            || clsFieldsOff < 0 || clsFieldCountOff < 0 || fieldStride <= 0
            || fldNameOff < 0 || fldTypeOff < 0 || fldParentOff < 0 || fldOffOff < 0
            || typeAttrsOff < 0 || typeKindOff < 0)
        {
            failureReason = "已检测到 IL2CPP (GameAssembly.dll)，但导出口被裁剪或结构布局未能全项解码，暂不启用托管直读（倍速与扫描可用）。";
            return null;
        }

        ulong gcHandlesVa = 0;
        int gcHandleStride = 0, gcHandleTableCount = 0, gcBitmapOff = 0, gcEntriesOff = 8, gcSizeOff = 16, gcTypeOff = 20, gcHandleChunkSize = 0;
        if (exports.TryGetValue("il2cpp_gchandle_get_target", out uint rvaGcTarget))
        {
            DecodeIl2CppGcHandlesTable(reader, gameAssembly.Address + rvaGcTarget, gameAssembly.Address, (uint)gameAssembly.Length,
                out gcHandlesVa, out gcHandleStride, out gcHandleTableCount,
                out gcBitmapOff, out gcEntriesOff, out gcSizeOff, out gcTypeOff, out gcHandleChunkSize);
        }

        return new Il2CppLayout(
            gameAssembly.Address,
            (uint)gameAssembly.Length,
            assembliesVecVa,
            asmImageOff,
            imgNameOff,
            imgTypeCountOff,
            imgMetaHandleOff,
            imgMetaHandleIsPtr,
            typeInfoTableSlotVa,
            clsNameOff,
            clsNsOff,
            clsParentOff,
            clsStaticOff,
            clsFieldsOff,
            clsFieldCountOff,
            fieldCountIsU16,
            clsEnumBitOff,
            enumShift >= 0 ? 1u << enumShift : 0u,
            fieldStride,
            fldNameOff,
            fldTypeOff,
            fldParentOff,
            fldOffOff,
            typeAttrsOff,
            typeKindOff,
            objClassOff,
            clsElementClassOff,
            clsInstanceSizeOff,
            clsElementSizeOff,
            gcHandlesVa,
            gcHandleStride,
            gcHandleTableCount,
            gcBitmapOff,
            gcEntriesOff,
            gcSizeOff,
            gcTypeOff,
            gcHandleChunkSize);
    }

    internal static DiscoveryResult Discover(BoundedReader reader, Il2CppLayout layout, string identity, bool canEdit,
        int maxTargets = 512, string? targetValueHint = null)
    {
        if (!TryReadU64(reader, layout.AssembliesVectorVa, out ulong asmsBegin)
            || !TryReadU64(reader, layout.AssembliesVectorVa + 8, out ulong asmsEnd)
            || !BoundedReader.Pointer(asmsBegin)
            || asmsEnd <= asmsBegin
            || (asmsEnd - asmsBegin) % 8 != 0)
        {
            return new DiscoveryResult(layout, [], [], "已解码 IL2CPP 布局，但当前尚未读取到活跃程序集向量。");
        }

        ulong asmCount = Math.Min((asmsEnd - asmsBegin) / 8, 512UL);
        byte[]? asmBytes = reader.Raw(asmsBegin, (int)(asmCount * 8));
        if (asmBytes == null)
            return new DiscoveryResult(layout, [], [], "IL2CPP 程序集列表暂不可读，等待重新识别。");

        if (!TryReadU64(reader, layout.TypeInfoTableSlotVa, out ulong typeInfoTablePtr)
            || !BoundedReader.Pointer(typeInfoTablePtr))
        {
            return new DiscoveryResult(layout, [], [], "已解码 IL2CPP 布局，但 s_TypeInfoDefinitionTable 尚未初始化。");
        }

        var orderedImages = new List<(ulong Image, string Name, uint TypeStart, uint TypeCount, int Priority)>();
        var seenImages = new HashSet<ulong>();
        for (int i = 0; i < (int)asmCount; i++)
        {
            ulong asmPtr = BinaryPrimitives.ReadUInt64LittleEndian(asmBytes.AsSpan(i * 8, 8));
            if (!BoundedReader.Pointer(asmPtr)) continue;
            if (!TryReadU64(reader, asmPtr + (uint)layout.AsmImageOffset, out ulong imagePtr)
                || !BoundedReader.Pointer(imagePtr)
                || !seenImages.Add(imagePtr))
                continue;

            string? name = ReadCString(reader,
                TryReadU64(reader, imagePtr + (uint)layout.ImageNameOffset, out ulong namePtr) ? namePtr : 0, 160);
            if (string.IsNullOrWhiteSpace(name) || IsFrameworkAssembly(name))
                continue;

            if (!TryReadU32(reader, imagePtr + (uint)layout.ImageTypeCountOffset, out uint typeCount)
                || typeCount == 0 || typeCount > 65536)
                continue;

            uint typeStart;
            if (layout.ImageMetaHandleIsPointer)
            {
                if (!TryReadU64(reader, imagePtr + (uint)layout.ImageMetaHandleOffset, out ulong metaHandle)
                    || !BoundedReader.Pointer(metaHandle)
                    || !TryReadU32(reader, metaHandle, out typeStart))
                    continue;
            }
            else
            {
                if (!TryReadU32(reader, imagePtr + (uint)layout.ImageMetaHandleOffset, out typeStart))
                    continue;
            }
            if (typeStart > 500_000) continue;

            int priority = name.StartsWith("Assembly-CSharp", StringComparison.OrdinalIgnoreCase)
                ? (name.Equals("Assembly-CSharp.dll", StringComparison.OrdinalIgnoreCase)
                   || name.Equals("Assembly-CSharp", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                : IsUnityGameAssembly(name) ? 1
                : IsLikelyStudioGameplayAssembly(name, typeCount) ? 1
                : 2;
            orderedImages.Add((imagePtr, name, typeStart, typeCount, priority));
        }

        if (orderedImages.Count == 0)
        {
            return new DiscoveryResult(layout, [], [], "已解码 IL2CPP 运行时，但当前尚未发现用户游戏程序集。");
        }

        orderedImages.Sort((a, b) => a.Priority != b.Priority
            ? a.Priority.CompareTo(b.Priority)
            : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        var specs = new List<FieldSpec>();
        var visitedClasses = new HashSet<ulong>();
        var seenGenericParents = new HashSet<ulong>();
        var visitedSingletons = new HashSet<(ulong Obj, ulong Klass)>();
        var xluaBridgeClasses = new List<(ulong Klass, string Name, ulong StaticData)>();
        var zenjectProjectContexts = new List<(ulong TypeSlotAddr, ulong Klass, ulong StaticData, string ImageName)>();
        var vcontainerRoots = new List<(ulong TypeSlotAddr, ulong Klass, ulong StaticData, string ImageName)>();
        var sceneClassCandidates = new Dictionary<ulong, Il2CppSceneClassCandidate>();
        var watchedNullSlots = new List<ulong>();
        var seenNullSlots = new HashSet<ulong>();
        var selectionSlots = new List<UnitySelectionTracker.WatchedSelectionSlot>();
        var enumCatalog = new UnityEnumCatalog();
        int harvestedEnumCount = 0;
        var invCollector = new Il2CppInventoryCollector(reader, layout);
        var typeHandleIndex = CalibrateIl2CppTypeHandleIndex(reader, layout, typeInfoTablePtr);
        activeIl2CppTypeHandleIndex = typeHandleIndex;
        try
        {
        int inspectedImages = 0;
        const int HighWaterSkipToolSpecs = 4096;
        int scanLimit = Math.Max(maxTargets * 16, 16384);

        foreach (var (_, imageName, typeStart, typeCount, _) in orderedImages)
        {
            if (++inspectedImages > 128 || specs.Count >= scanLimit)
                break;

            bool collectEnumsFromImage = harvestedEnumCount < 256;

            uint sliceCount = Math.Min(typeCount, 65536u);
            byte[]? slotBytes = reader.Raw(typeInfoTablePtr + (ulong)typeStart * 8, (int)(sliceCount * 8));
            if (slotBytes == null) continue;

            for (uint t = 0; t < sliceCount && specs.Count < scanLimit; t++)
            {
                ulong klassPtr = BinaryPrimitives.ReadUInt64LittleEndian(slotBytes.AsSpan((int)(t * 8), 8));
                if (!BoundedReader.Pointer(klassPtr) || !visitedClasses.Add(klassPtr))
                    continue;

                bool isEnumClass = layout.ClassEnumBitfieldsOffset >= 0 && layout.EnumBitMask != 0
                    && TryReadU32(reader, klassPtr + (uint)layout.ClassEnumBitfieldsOffset, out uint cFlags)
                    && (cFlags & layout.EnumBitMask) != 0;

                string? clsName = ReadCString(reader,
                    TryReadU64(reader, klassPtr + (uint)layout.ClassNameOffset, out ulong cnPtr) ? cnPtr : 0, 128);
                if (string.IsNullOrWhiteSpace(clsName) || IsCompilerGeneratedNoise(clsName))
                    continue;

                string clsNs = ReadCString(reader,
                    TryReadU64(reader, klassPtr + (uint)layout.ClassNamespaceOffset, out ulong cnsPtr) ? cnsPtr : 0, 128) ?? "";
                if (string.Equals(clsNs, "XLua", StringComparison.Ordinal)
                    && clsName is ("InternalGlobals" or "ObjectTranslatorPool" or "ObjectTranslator" or "LuaEnv")
                    && TryReadU64(reader, klassPtr + (uint)layout.ClassStaticFieldsOffset, out ulong xluaSd)
                    && BoundedReader.Pointer(xluaSd))
                {
                    xluaBridgeClasses.Add((klassPtr, clsName, xluaSd));
                    continue;
                }
                if (string.Equals(clsNs, "Zenject", StringComparison.Ordinal)
                    && string.Equals(clsName, "ProjectContext", StringComparison.Ordinal)
                    && TryReadU64(reader, klassPtr + (uint)layout.ClassStaticFieldsOffset, out ulong zenSd)
                    && BoundedReader.Pointer(zenSd))
                {
                    ulong zenTypeSlot = typeInfoTablePtr + (ulong)(typeStart + t) * 8;
                    zenjectProjectContexts.Add((zenTypeSlot, klassPtr, zenSd, imageName));
                    continue;
                }
                if ((string.Equals(clsNs, "VContainer.Unity", StringComparison.Ordinal)
                        || string.Equals(clsNs, "VContainer", StringComparison.Ordinal))
                    && clsName is ("LifetimeScope" or "VContainerSettings" or "Container" or "ScopedContainer")
                    && TryReadU64(reader, klassPtr + (uint)layout.ClassStaticFieldsOffset, out ulong vcSd)
                    && BoundedReader.Pointer(vcSd))
                {
                    ulong vcTypeSlot = typeInfoTablePtr + (ulong)(typeStart + t) * 8;
                    vcontainerRoots.Add((vcTypeSlot, klassPtr, vcSd, imageName));
                    continue;
                }
                if (IsNoiseNamespace(clsNs))
                    continue;

                if (isEnumClass || InheritsFromIl2CppSystemEnum(reader, layout, klassPtr))
                {
                    if (collectEnumsFromImage && harvestedEnumCount < 256)
                    {
                        TryCollectEnumDefinition(reader, layout, klassPtr, clsName, enumCatalog);
                        harvestedEnumCount++;
                    }
                    continue;
                }

                bool isToolClass = InferUnityClassTopology(clsName) == "tool";
                if (specs.Count >= HighWaterSkipToolSpecs && isToolClass)
                    continue;

                if (!TryReadFieldCount(reader, klassPtr, layout, out int fieldCount) || fieldCount <= 0 || fieldCount > 512)
                    continue;
                if (!TryReadU64(reader, klassPtr + (uint)layout.ClassFieldsOffset, out ulong fieldsPtr)
                    || !BoundedReader.Pointer(fieldsPtr))
                    continue;

                // Fallback enum detection when ClassEnumBitfieldsOffset wasn't decoded: field[0] == "value__".
                if (fieldCount is >= 3 and <= 64
                    && collectEnumsFromImage
                    && string.Equals(ReadCString(reader, TryReadU64(reader, fieldsPtr + (uint)layout.FieldNameOffset, out ulong f0Ptr) ? f0Ptr : 0, 32), "value__", StringComparison.Ordinal))
                {
                    TryCollectEnumDefinition(reader, layout, klassPtr, clsName, enumCatalog, fieldCount, fieldsPtr);
                    continue;
                }

                ulong typeSlotAddr = typeInfoTablePtr + (ulong)(typeStart + t) * 8;
                if (!isToolClass && !sceneClassCandidates.ContainsKey(klassPtr))
                {
                    ulong sdOpt = TryReadU64(reader, klassPtr + (uint)layout.ClassStaticFieldsOffset, out ulong sdVal) && BoundedReader.Pointer(sdVal) ? sdVal : 0;
                    sceneClassCandidates[klassPtr] = new Il2CppSceneClassCandidate(typeSlotAddr, klassPtr, sdOpt, imageName, clsName, clsNs);
                }
                TryCollectClosedGenericParentSingletons(
                    reader, layout, typeInfoTablePtr, imageName, clsName, clsNs,
                    typeSlotAddr, klassPtr, isToolClass, seenGenericParents, visitedSingletons,
                    specs, scanLimit, invCollector);

                if (!TryReadU64(reader, klassPtr + (uint)layout.ClassStaticFieldsOffset, out ulong staticDataPtr)
                    || !BoundedReader.Pointer(staticDataPtr))
                    continue;
                for (int i = 0; i < fieldCount && specs.Count < scanLimit; i++)
                {
                    ulong fPtr = fieldsPtr + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != klassPtr)
                        break;
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldTypeOffset, out ulong typePtr) || !BoundedReader.Pointer(typePtr))
                        continue;
                    if (!TryReadU16(reader, typePtr + (uint)layout.TypeAttrsOffset, out ushort attrs))
                        continue;
                    if ((attrs & FieldAttrStatic) == 0 || (attrs & FieldAttrLiteral) != 0)
                        continue;
                    if (!TryReadI8(reader, typePtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0)
                        continue;
                    bool isInitOnly = (attrs & FieldAttrInitOnly) != 0;
                    // Allow static readonly reference-type singleton/cache holders (e.g. static readonly DataManager Instance = new()),
                    // while still skipping readonly primitive constants.
                    if (isInitOnly && (byte)tk is not (MonoTypeClass or MonoTypeGenericInst or MonoTypeSzArray))
                        continue;
                    if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff) || fOff < 0 || fOff >= 0x10000)
                        continue;

                    string fieldName = NormalizeFieldName(
                        ReadCString(reader, TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 96));
                    if (string.IsNullOrEmpty(fieldName) || IsCompilerGeneratedNoise(fieldName))
                        continue;

                    byte valType = (byte)tk;
                    ulong slotAddr = staticDataPtr + (uint)fOff;

                    if (MapScalarType(valType) is { } scalarInfo)
                    {
                        bool builtinToggle = IsBuiltinGameplayToggle(clsName, fieldName, scalarInfo.TargetType);
                        if (!builtinToggle && specs.Count >= HighWaterSkipToolSpecs && (isToolClass || IsVisualOrAudioNoiseField(fieldName)))
                            continue;
                        specs.Add(BuildSpec(
                            typeSlotAddr, klassPtr, staticDataPtr, 0, 0, 0, slotAddr,
                            imageName, clsName, clsNs, fieldName, null,
                            valType, scalarInfo));
                    }
                    else if (valType is MonoTypeClass or MonoTypeGenericInst)
                    {
                        if (!IsVisualOrAudioNoiseField(fieldName)
                            && UnitySelectionTracker.IsSelectionPointerField(clsName, fieldName))
                        {
                            var staticSelGuards = new List<Godot4MemoryGuard>(2);
                            AddU64Guard(staticSelGuards, typeSlotAddr, klassPtr);
                            AddU64Guard(staticSelGuards, klassPtr + (uint)layout.ClassStaticFieldsOffset, staticDataPtr);
                            UnitySelectionTracker.TryRecordWatchedSlot(
                                selectionSlots, imageName, clsName, fieldName, slotAddr, staticSelGuards);
                        }
                        if (!TryReadU64(reader, slotAddr, out ulong objPtr) || !BoundedReader.Pointer(objPtr))
                        {
                            if (!isToolClass && watchedNullSlots.Count < 128
                                && (imageName.StartsWith("Assembly-CSharp", StringComparison.OrdinalIgnoreCase) || IsUnityGameAssembly(imageName))
                                && (fieldName.Length <= 2 || fieldName.Contains("instance", StringComparison.OrdinalIgnoreCase)
                                    || fieldName.Contains("current", StringComparison.OrdinalIgnoreCase)
                                    || fieldName.Equals("main", StringComparison.OrdinalIgnoreCase)
                                    || fieldName.Equals("active", StringComparison.OrdinalIgnoreCase))
                                && seenNullSlots.Add(slotAddr))
                            {
                                watchedNullSlots.Add(slotAddr);
                            }
                            continue;
                        }
                        if (!TryReadU64(reader, objPtr + (uint)layout.ObjectClassOffset, out ulong objKlass)
                            || !BoundedReader.Pointer(objKlass))
                            continue;

                        string? refClsName = ReadCString(reader,
                            TryReadU64(reader, objKlass + (uint)layout.ClassNameOffset, out ulong rcn) ? rcn : 0, 128);
                        string refClsNs = ReadCString(reader,
                            TryReadU64(reader, objKlass + (uint)layout.ClassNamespaceOffset, out ulong rcns) ? rcns : 0, 128) ?? "";
                        if (!isToolClass && !IsVisualOrAudioNoiseField(fieldName))
                        {
                            if (IsGenericListClass(refClsName, refClsNs))
                            {
                                TryCollectIl2CppGenericListElements(
                                    reader, layout, imageName, clsName, clsNs, null, fieldName,
                                    typeSlotAddr, klassPtr, staticDataPtr, 0, 0, 0,
                                    slotAddr, objPtr, objKlass, specs, scanLimit,
                                    parentClassName: null, parentStaticSlotAddr: 0, parentObjAddr: 0);
                                var staticOwnerGuards = new List<Godot4MemoryGuard>(2);
                                AddU64Guard(staticOwnerGuards, typeSlotAddr, klassPtr);
                                AddU64Guard(staticOwnerGuards, klassPtr + (uint)layout.ClassStaticFieldsOffset, staticDataPtr);
                                invCollector.ConsiderList(clsName, "", fieldName, slotAddr, objPtr, objKlass, staticOwnerGuards);
                                continue;
                            }
                            if (IsGenericDictionaryClass(refClsName, refClsNs))
                            {
                                TryCollectIl2CppGenericDictionaryElements(
                                    reader, layout, imageName, clsName, clsNs, null, fieldName,
                                    typeSlotAddr, klassPtr, staticDataPtr, 0, 0, 0,
                                    slotAddr, objPtr, objKlass, specs, scanLimit,
                                    parentClassName: null, parentStaticSlotAddr: 0, parentObjAddr: 0);
                                var staticOwnerGuards = new List<Godot4MemoryGuard>(2);
                                AddU64Guard(staticOwnerGuards, typeSlotAddr, klassPtr);
                                AddU64Guard(staticOwnerGuards, klassPtr + (uint)layout.ClassStaticFieldsOffset, staticDataPtr);
                                invCollector.ConsiderDictionary(clsName, "", fieldName, slotAddr, objPtr, objKlass, staticOwnerGuards);
                                continue;
                            }
                        }
                        else if (isToolClass && !IsVisualOrAudioNoiseField(fieldName))
                        {
                            // Static config/data-table classes (e.g. ConfigDataStore, DataTable, DataBlock) are excluded from writable scalars,
                            // but their static List/Dictionary fields are prime read-only item-name catalogs.
                            if (IsGenericListClass(refClsName, refClsNs))
                            {
                                invCollector.ConsiderList(clsName, "", fieldName, slotAddr, objPtr, objKlass, [], catalogOnly: true);
                                continue;
                            }
                            if (IsGenericDictionaryClass(refClsName, refClsNs))
                            {
                                invCollector.ConsiderDictionary(clsName, "", fieldName, slotAddr, objPtr, objKlass, [], catalogOnly: true);
                                continue;
                            }
                        }

                        if (!TryReadU64(reader, typePtr, out ulong expectedClass) || !BoundedReader.Pointer(expectedClass))
                            expectedClass = 0;

                        if (!IsAssignableOrSameClass(reader, layout, objKlass, klassPtr, expectedClass))
                            continue;
                        if (!TryCheckUnityObjectLiveness(reader, layout, objPtr, objKlass, out ulong cachedPtrSlot, out ulong liveNativePtr))
                            continue;
                        if (!visitedSingletons.Add((objPtr, objKlass)))
                            continue;

                        CollectSingletonInstanceFields(
                            reader, layout, typeInfoTablePtr, imageName, clsName, clsNs, fieldName,
                            typeSlotAddr, staticDataPtr, slotAddr, objPtr, objKlass, specs, scanLimit,
                            cachedPtrSlotAddr: cachedPtrSlot, expectedCachedPtr: liveNativePtr,
                            invCollector: invCollector, selectionSlots: selectionSlots);
                    }
                    else if (valType == MonoTypeValueType && !isToolClass && !IsVisualOrAudioNoiseField(fieldName))
                    {
                        TryCollectIl2CppValueTypeFields(
                            reader, layout, typeInfoTablePtr, imageName, clsName, clsNs, null, fieldName,
                            typePtr, slotAddr, typeSlotAddr, klassPtr, staticDataPtr, 0, 0, 0,
                            specs, scanLimit, parentClassName: null, parentStaticSlotAddr: 0, parentObjAddr: 0,
                            cachedPtrSlotAddr: 0, expectedCachedPtr: 0,
                            parentCachedPtrSlotAddr: 0, expectedParentCachedPtr: 0, extraChainGuards: null);
                    }
                    else if (valType == MonoTypeSzArray && !isToolClass && !IsVisualOrAudioNoiseField(fieldName))
                    {
                        TryCollectPrimitiveArrayElements(
                            reader, layout, imageName, clsName, clsNs, null, fieldName,
                            typeSlotAddr, klassPtr, staticDataPtr, 0, 0, 0, slotAddr,
                            specs, scanLimit, parentClassName: null, parentStaticSlotAddr: 0, parentObjAddr: 0);
                        var staticOwnerGuards = new List<Godot4MemoryGuard>(2);
                        AddU64Guard(staticOwnerGuards, typeSlotAddr, klassPtr);
                        AddU64Guard(staticOwnerGuards, klassPtr + (uint)layout.ClassStaticFieldsOffset, staticDataPtr);
                        invCollector.ConsiderArray(clsName, "", fieldName, slotAddr, staticOwnerGuards);
                    }
                }
            }
        }

        if (xluaBridgeClasses.Count > 0 && specs.Count < scanLimit)
        {
            TryCollectXLuaBridgeGameplayObjects(
                reader, layout, typeInfoTablePtr, xluaBridgeClasses, visitedSingletons, specs, scanLimit);
        }
        if (zenjectProjectContexts.Count > 0 && specs.Count < scanLimit)
        {
            TryCollectZenjectDiGameplayObjects(
                reader, layout, typeInfoTablePtr, zenjectProjectContexts, visitedSingletons, specs, scanLimit, invCollector);
        }
        if (vcontainerRoots.Count > 0 && specs.Count < scanLimit)
        {
            TryCollectVContainerDiGameplayObjects(
                reader, layout, typeInfoTablePtr, vcontainerRoots, visitedSingletons, specs, scanLimit, invCollector);
        }
        if (layout.GcHandlesArrayVa != 0 && sceneClassCandidates.Count > 0 && specs.Count < scanLimit)
        {
            CollectLiveIl2CppGcHandleInstances(
                reader, layout, typeInfoTablePtr, sceneClassCandidates, visitedSingletons, specs, scanLimit, invCollector);
        }

        var dedup = new Dictionary<ulong, FieldSpec>();
        foreach (var spec in specs)
        {
            if (!dedup.TryGetValue(spec.FieldAddress, out var prev) || spec.EvidenceRank > prev.EvidenceRank)
                dedup[spec.FieldAddress] = spec;
        }

        if (!string.IsNullOrWhiteSpace(targetValueHint))
        {
            var hintQueries = NamedValueLocate.Parse(targetValueHint);
            if (hintQueries.Count > 0)
            {
                var stemSets = hintQueries.Select(static q => NamedValueLocate.ExpandSemanticStems(q.Label)).ToArray();
                foreach (var kv in dedup.ToArray())
                {
                    var s = kv.Value;
                    if (s.TargetType == "Bool") continue;
                    double liveVal;
                    if (s.Obscured != null)
                    {
                        if (ReadCurrent(reader, layout, null, s, identity, canEdit) is not { } rt
                            || !double.TryParse(rt.Storage.Field.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out liveVal))
                            continue;
                    }
                    else if (!UnityMonoRuntimeDiscovery.TryPeekManagedScalarValue(reader, s.FieldAddress, s.ValueType, out liveVal))
                    {
                        continue;
                    }

                    int bestBoost = 0;
                    for (int qi = 0; qi < hintQueries.Count; qi++)
                    {
                        var (matched, valScore, _) = NamedValueLocate.MatchValue(hintQueries[qi], liveVal);
                        if (!matched) continue;
                        bool nameHit = UnityMonoRuntimeDiscovery.MatchesHintStems(s.ClassName, s.FieldName, s.ParentClassName, s.ArrayElementKey, stemSets[qi]);
                        if (valScore < 90 && !nameHit) continue;
                        bestBoost = Math.Max(bestBoost, nameHit ? 245 : 215);
                    }
                    if (bestBoost > s.EvidenceRank)
                        dedup[kv.Key] = s with { EvidenceRank = bestBoost };
                }
            }
        }

        var rankedSpecs = dedup.Values
            .OrderByDescending(static s => s.EvidenceRank)
            .ThenBy(static s => s.ImageName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static s => s.ClassName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static s => s.FieldName.TrimStart('_'), StringComparer.OrdinalIgnoreCase);
        var orderedSpecs = SelectWithPerClassQuota(rankedSpecs, static s => s.ClassName, maxTargets, perClassPass1: 32);

        var nestedGroups = orderedSpecs
            .Where(static s => s.ParentClassName is { Length: > 0 })
            .GroupBy(static s => (s.ParentClassName!, s.ClassName, s.FieldName), TupleComparerIgnoreCase)
            .Where(static g => g.Count() > 1)
            .Select(static g => g.Key)
            .ToHashSet();
        if (nestedGroups.Count > 0)
        {
            for (int i = 0; i < orderedSpecs.Count; i++)
            {
                var s = orderedSpecs[i];
                if (s.ParentClassName is { Length: > 0 } p && nestedGroups.Contains((p, s.ClassName, s.FieldName)))
                    orderedSpecs[i] = s with { IncludeMemberInNestedName = true };
            }
        }

        // Resolve exact enum member names for primitive SZARRAY, List<T>, and Dictionary<TEnum, V> elements.
        for (int i = 0; i < orderedSpecs.Count; i++)
        {
            var s = orderedSpecs[i];
            if (s.Container is { Kind: UnityContainerKind.Dictionary, KeyEnumName: { Length: > 0 } dictEnumName })
            {
                string? dictKey = enumCatalog.TryResolveByEnumName(dictEnumName, s.Container.ExpectedKey);
                if (!string.IsNullOrEmpty(dictKey))
                    orderedSpecs[i] = s with { ArrayElementKey = dictKey };
                continue;
            }
            if (s.ArrayLength is < 2 or > 16) continue;
            int lb = s.FieldName.LastIndexOf('[');
            int rb = s.FieldName.EndsWith("]", StringComparison.Ordinal) ? s.FieldName.Length - 1 : -1;
            if (lb <= 0 || rb <= lb + 1) continue;
            if (!int.TryParse(s.FieldName.AsSpan(lb + 1, rb - lb - 1), out int elemIdx)) continue;
            string? key = enumCatalog.TryResolveElementName(s.FieldName, s.ClassName, elemIdx, (int)s.ArrayLength);
            if (!string.IsNullOrEmpty(key))
                orderedSpecs[i] = s with { ArrayElementKey = key };
        }

        var targets = new List<Godot4TrialTarget>(orderedSpecs.Count);
        foreach (var spec in orderedSpecs)
        {
            if (ReadCurrent(reader, layout, null, spec, identity, canEdit) is { } target)
                targets.Add(target);
        }

        var (invSpecs, invTargets) = invCollector.BuildTargets($"{identity}:inventory", canEdit);
        string invNote = invTargets.Count > 0 ? $"与 {invTargets.Count} 项背包道具" : "";
        string summary = targets.Count > 0 || invTargets.Count > 0
            ? $"已通过 IL2CPP 外部探针发现 {targets.Count} 项托管字段{invNote}（零注入，覆盖静态字段、单例对象与背包集合；来源：{orderedImages[0].Name} 等 {inspectedImages} 个程序集）。"
            : $"已解码 IL2CPP 运行时布局（用户程序集 {orderedImages.Count} 个），当前尚未定位到活跃托管数值字段；可切回游戏进入关卡后点「识别 / 重新识别」。";

        var orderedAddrs = orderedSpecs.Select(static s => s.FieldAddress).ToHashSet();
        var dormantZeroSpecs = new List<FieldSpec>();
        foreach (var spec in rankedSpecs)
        {
            if (dormantZeroSpecs.Count >= 128) break;
            if (orderedAddrs.Contains(spec.FieldAddress)) continue;
            if (spec.TargetType == "Bool") continue;
            if (spec.ArrayElementKey != null || spec.Container != null || spec.EvidenceRank >= 60)
                dormantZeroSpecs.Add(spec);
        }

        return new DiscoveryResult(layout, orderedSpecs, targets, summary, watchedNullSlots,
            invSpecs, invTargets, invCollector.WatchedContainerCounts, dormantZeroSpecs, selectionSlots);
        }
        finally
        {
            activeIl2CppTypeHandleIndex = null;
        }
    }

    internal static Godot4TrialTarget? ReadCurrent(BoundedReader reader, Il2CppLayout layout, ModuleInfo? gameAssembly,
        FieldSpec spec, string identity, bool canEdit)
    {
        if (gameAssembly != null && (gameAssembly.Address != layout.ModuleBase || (uint)gameAssembly.Length != layout.ModuleSize))
            return null;

        var guards = new List<Godot4MemoryGuard>(3);
        if (spec.ExtraChainGuards is { Count: > 0 } extraGuards)
        {
            foreach (var extra in extraGuards)
            {
                byte[]? liveBytes = reader.Raw(extra.Address, extra.Bytes.Length);
                if (liveBytes == null || !liveBytes.AsSpan().SequenceEqual(extra.Bytes))
                    return null;
                guards.Add(extra);
            }
        }
        if (spec.GcHandleSlotAddress != 0 && spec.StaticSlotAddress == 0)
        {
            if (!TryReadRawU64(reader, spec.GcHandleSlotAddress, out ulong liveGcRaw) || liveGcRaw != spec.GcHandleExpectedRaw)
                return null;
            if (!TryReadRawU64(reader, spec.ObjectAddress + (uint)layout.ObjectClassOffset, out ulong liveKlass)
                || liveKlass != spec.ObjectClassAddress)
                return null;
            AddU64Guard(guards, spec.GcHandleSlotAddress, liveGcRaw);
            AddU64Guard(guards, spec.ObjectAddress + (uint)layout.ObjectClassOffset, liveKlass);
            if (spec.CachedPtrSlotAddress != 0)
            {
                if (!TryReadRawU64(reader, spec.CachedPtrSlotAddress, out ulong liveNative)
                    || liveNative != spec.ExpectedCachedPtr
                    || !BoundedReader.Pointer(liveNative))
                    return null;
                AddU64Guard(guards, spec.CachedPtrSlotAddress, liveNative);
            }
        }
        else if (spec.StaticSlotAddress == 0)
        {
            if (!TryReadRawU64(reader, spec.TypeInfoSlotAddress, out ulong liveKlass) || liveKlass != spec.ClassAddress)
                return null;
            if (!TryReadRawU64(reader, spec.ClassAddress + (uint)layout.ClassStaticFieldsOffset, out ulong liveStatic)
                || liveStatic != spec.StaticDataAddress)
                return null;
            byte[] kBytes = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(kBytes, liveKlass);
            byte[] sBytes = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(sBytes, liveStatic);
            guards.Add(new Godot4MemoryGuard(spec.TypeInfoSlotAddress, kBytes));
            guards.Add(new Godot4MemoryGuard(spec.ClassAddress + (uint)layout.ClassStaticFieldsOffset, sBytes));
        }
        else
        {
            if (spec.ParentStaticSlotAddress != 0)
            {
                if (!TryReadRawU64(reader, spec.ParentStaticSlotAddress, out ulong liveParent) || liveParent != spec.ParentObjectAddress)
                    return null;
                byte[] pBytes = new byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(pBytes, liveParent);
                guards.Add(new Godot4MemoryGuard(spec.ParentStaticSlotAddress, pBytes));
            }
            if (!TryReadRawU64(reader, spec.StaticSlotAddress, out ulong liveObj) || liveObj != spec.ObjectAddress)
                return null;
            if (!TryReadRawU64(reader, spec.ObjectAddress + (uint)layout.ObjectClassOffset, out ulong liveKlass)
                || liveKlass != spec.ObjectClassAddress)
                return null;
            byte[] oBytes = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(oBytes, liveObj);
            byte[] cBytes = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(cBytes, liveKlass);
            guards.Add(new Godot4MemoryGuard(spec.StaticSlotAddress, oBytes));
            guards.Add(new Godot4MemoryGuard(spec.ObjectAddress + (uint)layout.ObjectClassOffset, cBytes));
            if (spec.ParentCachedPtrSlotAddress != 0)
            {
                if (!TryReadRawU64(reader, spec.ParentCachedPtrSlotAddress, out ulong liveParentNative)
                    || liveParentNative != spec.ExpectedParentCachedPtr
                    || !BoundedReader.Pointer(liveParentNative))
                    return null;
                AddU64Guard(guards, spec.ParentCachedPtrSlotAddress, liveParentNative);
            }
            if (spec.CachedPtrSlotAddress != 0)
            {
                if (!TryReadRawU64(reader, spec.CachedPtrSlotAddress, out ulong liveNative)
                    || liveNative != spec.ExpectedCachedPtr
                    || !BoundedReader.Pointer(liveNative))
                    return null;
                AddU64Guard(guards, spec.CachedPtrSlotAddress, liveNative);
            }
        }

        ulong liveFieldAddr = spec.FieldAddress;
        if (spec.Container is { } container)
        {
            if (container.Kind == UnityContainerKind.List)
            {
                if (!TryReadRawU64(reader, container.ContainerSlotAddress, out ulong liveListPtr)
                    || !BoundedReader.Pointer(liveListPtr))
                    return null;
                if (!TryReadRawU64(reader, liveListPtr + (uint)layout.ObjectClassOffset, out ulong liveListKlass)
                    || liveListKlass != container.ExpectedContainerClassOrVTable)
                    return null;
                if (!TryReadRawI32(reader, liveListPtr + (uint)container.SizeOrCountFieldOffset, out int liveSize)
                    || liveSize <= container.ElementIndex || liveSize > 64)
                    return null;
                if (!TryReadRawU64(reader, liveListPtr + (uint)container.ItemsOrEntriesFieldOffset, out ulong liveItemsPtr)
                    || !BoundedReader.Pointer(liveItemsPtr))
                    return null;
                if (!TryReadRawU64(reader, liveItemsPtr + (uint)layout.ObjectClassOffset, out ulong liveItemsKlass)
                    || liveItemsKlass != container.ExpectedArrayClassOrVTable)
                    return null;
                if (!TryReadRawU64(reader, liveItemsPtr + ManagedArrayLengthOffset, out ulong liveArrLen)
                    || liveArrLen < (ulong)liveSize || liveArrLen > 4096)
                    return null;

                liveFieldAddr = liveItemsPtr + ManagedArrayDataOffset + (ulong)(container.ElementIndex * container.ElementStride);
                AddU64Guard(guards, container.ContainerSlotAddress, liveListPtr);
                AddU64Guard(guards, liveListPtr + (uint)layout.ObjectClassOffset, liveListKlass);
                AddU64Guard(guards, liveListPtr + (uint)container.ItemsOrEntriesFieldOffset, liveItemsPtr);
                AddI32Guard(guards, liveListPtr + (uint)container.SizeOrCountFieldOffset, liveSize);
                AddU64Guard(guards, liveItemsPtr + (uint)layout.ObjectClassOffset, liveItemsKlass);
                AddU64Guard(guards, liveItemsPtr + ManagedArrayLengthOffset, liveArrLen);
            }
            else if (container.Kind == UnityContainerKind.Dictionary)
            {
                if (!TryReadRawU64(reader, container.ContainerSlotAddress, out ulong liveDictPtr)
                    || !BoundedReader.Pointer(liveDictPtr))
                    return null;
                if (!TryReadRawU64(reader, liveDictPtr + (uint)layout.ObjectClassOffset, out ulong liveDictKlass)
                    || liveDictKlass != container.ExpectedContainerClassOrVTable)
                    return null;
                if (!TryReadRawI32(reader, liveDictPtr + (uint)container.SizeOrCountFieldOffset, out int liveCount)
                    || liveCount <= 0 || liveCount > 256 || container.ElementIndex >= liveCount)
                    return null;
                if (!TryReadRawU64(reader, liveDictPtr + (uint)container.ItemsOrEntriesFieldOffset, out ulong liveEntriesPtr)
                    || !BoundedReader.Pointer(liveEntriesPtr))
                    return null;
                if (!TryReadRawU64(reader, liveEntriesPtr + (uint)layout.ObjectClassOffset, out ulong liveEntriesKlass)
                    || liveEntriesKlass != container.ExpectedArrayClassOrVTable)
                    return null;
                if (!TryReadRawU64(reader, liveEntriesPtr + ManagedArrayLengthOffset, out ulong liveEntriesLen)
                    || liveEntriesLen < (ulong)liveCount || liveEntriesLen > 1024)
                    return null;

                ulong entryBase = liveEntriesPtr + ManagedArrayDataOffset + (ulong)(container.ElementIndex * container.ElementStride);
                int liveHash = 0;
                int liveNext = 0;
                bool checkSignedHash = container.HashCodeOffset >= 0 && !container.HashCodeIsUnsigned;
                if (checkSignedHash)
                {
                    if (!TryReadRawI32(reader, entryBase + (uint)container.HashCodeOffset, out liveHash) || liveHash < 0)
                        return null;
                }
                if (container.NextOffset >= 0)
                {
                    if (!TryReadRawI32(reader, entryBase + (uint)container.NextOffset, out liveNext) || liveNext < -1)
                        return null;
                }
                else if (!checkSignedHash)
                {
                    return null;
                }
                if (!TryReadRawI32(reader, entryBase + (uint)container.KeyOffset, out int liveKey)
                    || liveKey != container.ExpectedKey)
                    return null;

                liveFieldAddr = entryBase + (uint)container.ValueOffset;
                AddU64Guard(guards, container.ContainerSlotAddress, liveDictPtr);
                AddU64Guard(guards, liveDictPtr + (uint)layout.ObjectClassOffset, liveDictKlass);
                AddI32Guard(guards, liveDictPtr + (uint)container.SizeOrCountFieldOffset, liveCount);
                AddU64Guard(guards, liveDictPtr + (uint)container.ItemsOrEntriesFieldOffset, liveEntriesPtr);
                AddU64Guard(guards, liveEntriesPtr + (uint)layout.ObjectClassOffset, liveEntriesKlass);
                AddU64Guard(guards, liveEntriesPtr + ManagedArrayLengthOffset, liveEntriesLen);
                AddI32Guard(guards, entryBase + (uint)container.KeyOffset, liveKey);
                if (checkSignedHash)
                    AddI32Guard(guards, entryBase + (uint)container.HashCodeOffset, liveHash);
                else if (container.NextOffset >= 0)
                    AddI32Guard(guards, entryBase + (uint)container.NextOffset, liveNext);
            }
        }
        else if (spec.ArraySlotAddress != 0 && spec.ArrayAddress != 0 && spec.ArrayClassAddress != 0 && spec.ArrayLength > 0)
        {
            if (!TryReadRawU64(reader, spec.ArraySlotAddress, out ulong liveArr) || liveArr != spec.ArrayAddress)
                return null;
            if (!TryReadRawU64(reader, spec.ArrayAddress + (uint)layout.ObjectClassOffset, out ulong liveArrKlass)
                || liveArrKlass != spec.ArrayClassAddress)
                return null;
            if (!TryReadRawU64(reader, spec.ArrayAddress + ManagedArrayLengthOffset, out ulong liveArrLen)
                || liveArrLen != spec.ArrayLength)
                return null;
            AddU64Guard(guards, spec.ArraySlotAddress, liveArr);
            AddU64Guard(guards, spec.ArrayAddress + (uint)layout.ObjectClassOffset, liveArrKlass);
            AddU64Guard(guards, spec.ArrayAddress + ManagedArrayLengthOffset, liveArrLen);
        }

        string qualifiedClass = string.IsNullOrEmpty(spec.Namespace)
            ? spec.ClassName
            : $"{spec.Namespace}.{spec.ClassName}";
        string? leafMember = spec.SingletonMemberName is { Length: > 0 } sm
            ? (sm.LastIndexOf('.') is int dot and >= 0 ? sm[(dot + 1)..] : sm)
            : null;
        string fullName = LogicalFieldName(spec);
        string sourceLabel = spec.SingletonMemberName is { Length: > 0 } s
            ? $"{qualifiedClass}.{s} -> 0x{spec.ObjectAddress:X}"
            : $"{qualifiedClass} (static)";
        string cleanSource = spec.ParentClassName is { Length: > 0 } pCls
            ? (spec.IncludeMemberInNestedName && leafMember != null
                ? $"{pCls}.{leafMember}.{spec.ClassName}.{spec.FieldName}"
                : $"{pCls}.{spec.ClassName}.{spec.FieldName}")
            : $"{spec.ClassName}.{spec.FieldName}";
        ulong refObj = spec.ObjectAddress != 0 ? spec.ObjectAddress : spec.ClassAddress;
        string fp = FormattableString.Invariant(
            $"unity:il2cpp:{spec.ImageName}:{spec.ClassAddress:X}:{liveFieldAddr:X}:{spec.TargetType}");

        return BuildManagedScalarTarget(
            reader, identity, guards,
            liveFieldAddr, spec.ValueType, spec.TargetType,
            spec.Minimum, spec.Maximum, spec.IntegerOnly,
            spec.ImageName, fullName, spec.FieldName, sourceLabel,
            spec.SingletonMemberName != null ? "IL2CPP 单例成员" : "IL2CPP 静态成员",
            "IL2CPP", refObj, spec.EvidenceRank, fp, canEdit,
            spec.ClassName, cleanSource, spec.ParentClassName, spec.ArrayElementKey,
            spec.Obscured);
    }

    static bool InheritsFromIl2CppSystemEnum(BoundedReader reader, Il2CppLayout layout, ulong klassPtr)
    {
        if (layout.ClassParentOffset < 0) return false;
        if (!TryReadU64(reader, klassPtr + (uint)layout.ClassParentOffset, out ulong parent)
            || !BoundedReader.Pointer(parent) || parent == klassPtr)
            return false;
        string? pName = ReadCString(reader,
            TryReadU64(reader, parent + (uint)layout.ClassNameOffset, out ulong pnPtr) ? pnPtr : 0, 64);
        string pNs = ReadCString(reader,
            TryReadU64(reader, parent + (uint)layout.ClassNamespaceOffset, out ulong pnsPtr) ? pnsPtr : 0, 64) ?? "";
        return string.Equals(pName, "Enum", StringComparison.Ordinal)
            && string.Equals(pNs, "System", StringComparison.Ordinal);
    }

    static bool IsInt32BackedIl2CppEnumClass(BoundedReader reader, Il2CppLayout layout, ulong klassPtr, out string? enumName)
    {
        if (!IsIl2CppEnumClass(reader, layout, klassPtr, out enumName))
            return false;
        if (TryReadFieldCount(reader, klassPtr, layout, out int fc) && fc >= 1
            && TryReadU64(reader, klassPtr + (uint)layout.ClassFieldsOffset, out ulong fBase)
            && BoundedReader.Pointer(fBase))
        {
            for (int i = 0; i < Math.Min(fc, 4); i++)
            {
                ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                string? fn = ReadCString(reader,
                    TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 32);
                if (!string.Equals(fn, "value__", StringComparison.Ordinal)) continue;
                if (TryReadU64(reader, fPtr + (uint)layout.FieldTypeOffset, out ulong valTypePtr) && BoundedReader.Pointer(valTypePtr)
                    && TryReadI8(reader, valTypePtr + (uint)layout.TypeKindOffset, out sbyte valTk))
                    return (byte)valTk is MonoTypeI4 or MonoTypeU4;
                break;
            }
        }
        return false;
    }

    static bool IsIl2CppEnumClass(BoundedReader reader, Il2CppLayout layout, ulong klassPtr, out string? enumName)
    {
        enumName = ReadCString(reader,
            TryReadU64(reader, klassPtr + (uint)layout.ClassNameOffset, out ulong cnPtr) ? cnPtr : 0, 128);
        if (string.IsNullOrWhiteSpace(enumName) || IsCompilerGeneratedNoise(enumName))
            return false;

        bool isEnumBit = layout.ClassEnumBitfieldsOffset >= 0 && layout.EnumBitMask != 0
            && TryReadU32(reader, klassPtr + (uint)layout.ClassEnumBitfieldsOffset, out uint cFlags)
            && (cFlags & layout.EnumBitMask) != 0;
        if (isEnumBit || InheritsFromIl2CppSystemEnum(reader, layout, klassPtr))
            return true;

        if (TryReadFieldCount(reader, klassPtr, layout, out int fc) && fc is >= 2 and <= 64
            && TryReadU64(reader, klassPtr + (uint)layout.ClassFieldsOffset, out ulong fBase)
            && BoundedReader.Pointer(fBase)
            && string.Equals(ReadCString(reader, TryReadU64(reader, fBase + (uint)layout.FieldNameOffset, out ulong f0) ? f0 : 0, 32), "value__", StringComparison.Ordinal))
        {
            return true;
        }
        return false;
    }

    static void TryCollectEnumDefinition(
        BoundedReader reader,
        Il2CppLayout layout,
        ulong klassPtr,
        string clsName,
        UnityEnumCatalog catalog,
        int knownFieldCount = -1,
        ulong knownFieldsPtr = 0)
    {
        int fCount = knownFieldCount;
        if (fCount < 0 && (!TryReadFieldCount(reader, klassPtr, layout, out fCount) || fCount < 3 || fCount > 64))
            return;
        if (fCount is < 3 or > 64) return;
        ulong fBase = knownFieldsPtr;
        if (fBase == 0 && (!TryReadU64(reader, klassPtr + (uint)layout.ClassFieldsOffset, out fBase) || !BoundedReader.Pointer(fBase)))
            return;

        var members = new List<string>(fCount);
        for (int i = 0; i < fCount; i++)
        {
            ulong fp = fBase + (ulong)(i * layout.FieldStructSize);
            if (!TryReadU64(reader, fp + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != klassPtr)
                break;
            string? fn = ReadCString(reader, TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 64);
            if (string.IsNullOrWhiteSpace(fn)) continue;
            if (i == 0 && fn != "value__") return;
            members.Add(fn);
        }
        if (members.Count >= 3)
            catalog.Add(clsName, members);
    }

    internal static string LogicalFieldName(FieldSpec spec)
    {
        string? leafMember = spec.SingletonMemberName is { Length: > 0 } sm
            ? (sm.LastIndexOf('.') is int dot and >= 0 ? sm[(dot + 1)..] : sm)
            : null;
        return spec.ParentClassName is { Length: > 0 } parentCls
            ? (spec.IncludeMemberInNestedName && leafMember != null
                ? $"il2cpp.{parentCls}.{leafMember}.{spec.ClassName}.{spec.FieldName}"
                : $"il2cpp.{parentCls}.{spec.ClassName}.{spec.FieldName}")
            : spec.SingletonMemberName is { Length: > 0 } singleton
                ? $"il2cpp.{spec.ClassName}.{singleton}.{spec.FieldName}"
                : $"il2cpp.{spec.ClassName}.{spec.FieldName}";
    }

    static void CollectSingletonInstanceFields(
        BoundedReader reader, Il2CppLayout layout, ulong typeInfoTablePtr,
        string imageName, string staticClass, string staticNs, string singletonFieldName,
        ulong typeSlotAddr, ulong staticDataPtr, ulong staticSlotAddr, ulong objPtr, ulong objKlass,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName = null, ulong parentStaticSlotAddr = 0, ulong parentObjAddr = 0, int nestedDepth = 0,
        ulong cachedPtrSlotAddr = 0, ulong expectedCachedPtr = 0,
        ulong parentCachedPtrSlotAddr = 0, ulong expectedParentCachedPtr = 0,
        HashSet<ulong>? visitedObjects = null,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards = null,
        Il2CppInventoryCollector? invCollector = null,
        List<UnitySelectionTracker.WatchedSelectionSlot>? selectionSlots = null)
    {
        visitedObjects ??= new HashSet<ulong>();
        visitedObjects.Add(objPtr);
        List<Godot4MemoryGuard> BuildCurrentOwnerGuards()
        {
            var g = new List<Godot4MemoryGuard>((extraChainGuards?.Count ?? 0) + 5);
            if (extraChainGuards != null) g.AddRange(extraChainGuards);
            if (parentStaticSlotAddr != 0 && parentObjAddr != 0) AddU64Guard(g, parentStaticSlotAddr, parentObjAddr);
            if (parentCachedPtrSlotAddr != 0 && BoundedReader.Pointer(expectedParentCachedPtr)) AddU64Guard(g, parentCachedPtrSlotAddr, expectedParentCachedPtr);
            if (staticSlotAddr != 0 && objPtr != 0) AddU64Guard(g, staticSlotAddr, objPtr);
            if (objPtr != 0 && objKlass != 0) AddU64Guard(g, objPtr + (uint)layout.ObjectClassOffset, objKlass);
            if (cachedPtrSlotAddr != 0 && BoundedReader.Pointer(expectedCachedPtr)) AddU64Guard(g, cachedPtrSlotAddr, expectedCachedPtr);
            return g;
        }
        ulong currentKlass = objKlass;
        var seenFields = new HashSet<string>(StringComparer.Ordinal);
        var pendingChildren = new List<(string FieldName, ulong ChildRefAddr, ulong ChildPtr, ulong ChildKlass, string ObjClsName, string ObjClsNs, int Priority, ulong ChildCachedPtrSlot, ulong ChildExpectedCachedPtr)>();
        for (int depth = 0; depth < 5 && BoundedReader.Pointer(currentKlass) && specs.Count < maxCount; depth++)
        {
            string? objClsName = ReadCString(reader,
                TryReadU64(reader, currentKlass + (uint)layout.ClassNameOffset, out ulong ocn) ? ocn : 0, 128);
            string objClsNs = ReadCString(reader,
                TryReadU64(reader, currentKlass + (uint)layout.ClassNamespaceOffset, out ulong ocns) ? ocns : 0, 128) ?? "";
            if (string.IsNullOrWhiteSpace(objClsName) || IsNoiseNamespace(objClsNs))
                break;

            if (TryReadFieldCount(reader, currentKlass, layout, out int fCount)
                && fCount > 0 && fCount <= 1024
                && TryReadU64(reader, currentKlass + (uint)layout.ClassFieldsOffset, out ulong fBase)
                && BoundedReader.Pointer(fBase))
            {
                for (int i = 0; i < fCount && specs.Count < maxCount; i++)
                {
                    ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != currentKlass)
                        break;
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldTypeOffset, out ulong typePtr) || !BoundedReader.Pointer(typePtr))
                        continue;
                    if (!TryReadU16(reader, typePtr + (uint)layout.TypeAttrsOffset, out ushort attrs))
                        continue;
                    if ((attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0)
                        continue;
                    if (!TryReadI8(reader, typePtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0)
                        continue;
                    if ((attrs & FieldAttrInitOnly) != 0 && (byte)tk is not (MonoTypeClass or MonoTypeGenericInst or MonoTypeSzArray))
                        continue;
                    if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff)
                        || fOff < Il2CppObjectHeaderBytes || fOff >= 0x10000)
                        continue;

                    string fieldName = NormalizeFieldName(
                        ReadCString(reader, TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 96));
                    if (string.IsNullOrEmpty(fieldName) || IsCompilerGeneratedNoise(fieldName) || !seenFields.Add(fieldName))
                        continue;

                    string memberPath = parentClassName != null
                        ? $"{parentClassName}.{singletonFieldName}"
                        : string.IsNullOrEmpty(staticClass)
                            ? singletonFieldName
                            : $"{staticClass}.{singletonFieldName}";
                    string? nestedHint = parentClassName != null ? singletonFieldName : null;

                    if (MapScalarType((byte)tk) is { } scalarInfo)
                    {
                        bool builtinToggle = IsBuiltinGameplayToggle(objClsName, fieldName, scalarInfo.TargetType);
                        if (!builtinToggle && specs.Count >= 4096
                            && (IsVisualOrAudioNoiseField(fieldName) || InferUnityClassTopology(objClsName, parentClassName) == "tool"))
                            continue;
                        specs.Add(BuildSpec(
                            typeSlotAddr, objKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass, objPtr + (uint)fOff,
                            imageName, objClsName, objClsNs, fieldName, memberPath,
                            (byte)tk, scalarInfo, parentClassName, parentStaticSlotAddr, parentObjAddr,
                            cachedPtrSlotAddr, expectedCachedPtr, parentCachedPtrSlotAddr, expectedParentCachedPtr,
                            extraChainGuards));
                    }
                    else if ((byte)tk == MonoTypeValueType && !IsVisualOrAudioNoiseField(fieldName))
                    {
                        TryCollectIl2CppValueTypeFields(
                            reader, layout, typeInfoTablePtr, imageName, objClsName, objClsNs, memberPath, fieldName,
                            typePtr, objPtr + (uint)fOff, typeSlotAddr, objKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass,
                            specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                            cachedPtrSlotAddr, expectedCachedPtr, parentCachedPtrSlotAddr, expectedParentCachedPtr,
                            extraChainGuards);
                    }
                    else if ((byte)tk == MonoTypeSzArray && !IsVisualOrAudioNoiseField(fieldName))
                    {
                        TryCollectPrimitiveArrayElements(
                            reader, layout, imageName, objClsName, objClsNs, memberPath,
                            fieldName, typeSlotAddr, objKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass, objPtr + (uint)fOff,
                            specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                            nestedMemberHint: nestedHint,
                            cachedPtrSlotAddr: cachedPtrSlotAddr, expectedCachedPtr: expectedCachedPtr,
                            parentCachedPtrSlotAddr: parentCachedPtrSlotAddr, expectedParentCachedPtr: expectedParentCachedPtr);
                        invCollector?.ConsiderArray(objClsName, parentClassName ?? staticClass, fieldName, objPtr + (uint)fOff, BuildCurrentOwnerGuards());
                        if (nestedDepth <= 2 && IsEntityCollectionFieldName(fieldName, objClsName))
                        {
                            TryCollectEntityArrayFirstElements(
                                reader, layout, typeInfoTablePtr, imageName, objClsName, fieldName,
                                typeSlotAddr, staticDataPtr, objPtr + (uint)fOff,
                                BuildCurrentOwnerGuards(), visitedObjects, specs, maxCount, nestedDepth, invCollector);
                        }
                    }
                    else if ((byte)tk is MonoTypeClass or MonoTypeGenericInst && !IsVisualOrAudioNoiseField(fieldName))
                    {
                        ulong childRefAddr = objPtr + (uint)fOff;
                        if (selectionSlots != null && UnitySelectionTracker.IsSelectionPointerField(objClsName, fieldName))
                        {
                            UnitySelectionTracker.TryRecordWatchedSlot(
                                selectionSlots, imageName, objClsName, fieldName, childRefAddr, BuildCurrentOwnerGuards());
                        }
                        if (!TryReadU64(reader, childRefAddr, out ulong childPtr)
                            || !BoundedReader.Pointer(childPtr) || childPtr == objPtr)
                            continue;
                        if (!TryReadU64(reader, childPtr + (uint)layout.ObjectClassOffset, out ulong childKlass)
                            || !BoundedReader.Pointer(childKlass))
                            continue;
                        string? childClsName = ReadCString(reader,
                            TryReadU64(reader, childKlass + (uint)layout.ClassNameOffset, out ulong ccn) ? ccn : 0, 128);
                        string childClsNs = ReadCString(reader,
                            TryReadU64(reader, childKlass + (uint)layout.ClassNamespaceOffset, out ulong ccns) ? ccns : 0, 128) ?? "";
                        if (IsGenericListClass(childClsName, childClsNs))
                        {
                            TryCollectIl2CppGenericListElements(
                                reader, layout, imageName, objClsName, objClsNs, memberPath, fieldName,
                                typeSlotAddr, objKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass,
                                childRefAddr, childPtr, childKlass, specs, maxCount,
                                parentClassName, parentStaticSlotAddr, parentObjAddr,
                                nestedMemberHint: nestedHint,
                                cachedPtrSlotAddr: cachedPtrSlotAddr, expectedCachedPtr: expectedCachedPtr,
                                parentCachedPtrSlotAddr: parentCachedPtrSlotAddr, expectedParentCachedPtr: expectedParentCachedPtr);
                            var curOwnerGuards = BuildCurrentOwnerGuards();
                            invCollector?.ConsiderList(objClsName, parentClassName ?? staticClass, fieldName, childRefAddr, childPtr, childKlass, curOwnerGuards);
                            if (nestedDepth == 0 && IsServiceRegistryFieldName(fieldName))
                            {
                                TryCollectServiceRegistryList(
                                    reader, layout, typeInfoTablePtr, imageName, objClsName, fieldName,
                                    typeSlotAddr, staticDataPtr, childRefAddr, childPtr, childKlass,
                                    curOwnerGuards, visitedObjects, specs, maxCount, invCollector);
                            }
                            else if (nestedDepth <= 2 && (IsEntityCollectionFieldName(fieldName, objClsName)
                                || (nestedDepth == 0 && IsSmallIl2CppPrimaryActorListCandidate(fieldName, objClsName))))
                            {
                                TryCollectEntityListFirstElements(
                                    reader, layout, typeInfoTablePtr, imageName, objClsName, fieldName,
                                    typeSlotAddr, staticDataPtr, childRefAddr, childPtr, childKlass,
                                    curOwnerGuards, visitedObjects, specs, maxCount, nestedDepth, invCollector,
                                    maxListSize: IsEntityCollectionFieldName(fieldName, objClsName) ? 256 : 4);
                            }
                            continue;
                        }
                        // Unwrap 1-hop dictionary wrappers (e.g. UniRx.ReactiveDictionary<K,V>, ReadOnlyDictionary<K,V>, SerializedDictionary<K,V>)
                        ulong effectiveDictSlot = childRefAddr;
                        ulong effectiveDictPtr = childPtr;
                        ulong effectiveDictKlass = childKlass;
                        List<Godot4MemoryGuard>? wrapperDictGuards = null;
                        bool isDictLike = IsGenericDictionaryClass(childClsName, childClsNs);
                        if (!isDictLike && childClsName is not null && childClsName.Contains("Dictionary", StringComparison.Ordinal))
                        {
                            foreach (string innerName in new[] { "inner", "_dictionary", "m_Dictionary", "dictionary", "_inner" })
                            {
                                if (TryFindIl2CppFieldByName(reader, layout, childKlass, innerName, wantStatic: false, out int innerOff, out _)
                                    && TryReadU64(reader, childPtr + (uint)innerOff, out ulong innerPtr) && BoundedReader.Pointer(innerPtr)
                                    && TryReadU64(reader, innerPtr + (uint)layout.ObjectClassOffset, out ulong innerKlass) && BoundedReader.Pointer(innerKlass))
                                {
                                    string? innerCls = ReadCString(reader, TryReadU64(reader, innerKlass + (uint)layout.ClassNameOffset, out ulong icn) ? icn : 0, 128);
                                    string innerNs = ReadCString(reader, TryReadU64(reader, innerKlass + (uint)layout.ClassNamespaceOffset, out ulong icns) ? icns : 0, 128) ?? "";
                                    if (IsGenericDictionaryClass(innerCls, innerNs))
                                    {
                                        wrapperDictGuards = BuildCurrentOwnerGuards();
                                        AddU64Guard(wrapperDictGuards, childRefAddr, childPtr);
                                        AddU64Guard(wrapperDictGuards, childPtr + (uint)layout.ObjectClassOffset, childKlass);
                                        effectiveDictSlot = childPtr + (uint)innerOff;
                                        effectiveDictPtr = innerPtr;
                                        effectiveDictKlass = innerKlass;
                                        isDictLike = true;
                                        break;
                                    }
                                }
                            }
                        }
                        if (isDictLike)
                        {
                            TryCollectIl2CppGenericDictionaryElements(
                                reader, layout, imageName, objClsName, objClsNs, memberPath, fieldName,
                                typeSlotAddr, objKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass,
                                effectiveDictSlot, effectiveDictPtr, effectiveDictKlass, specs, maxCount,
                                parentClassName, parentStaticSlotAddr, parentObjAddr,
                                nestedMemberHint: nestedHint,
                                cachedPtrSlotAddr: cachedPtrSlotAddr, expectedCachedPtr: expectedCachedPtr,
                                parentCachedPtrSlotAddr: parentCachedPtrSlotAddr, expectedParentCachedPtr: expectedParentCachedPtr);
                            var curOwnerGuards = wrapperDictGuards ?? BuildCurrentOwnerGuards();
                            bool capturedAsPrimitiveInv = invCollector?.ConsiderDictionary(objClsName, parentClassName ?? staticClass, fieldName, effectiveDictSlot, effectiveDictPtr, effectiveDictKlass, curOwnerGuards) == true;
                            if (nestedDepth == 0 && IsServiceRegistryFieldName(fieldName))
                            {
                                TryCollectServiceRegistryDictionary(
                                    reader, layout, typeInfoTablePtr, imageName, objClsName, fieldName,
                                    typeSlotAddr, staticDataPtr, effectiveDictSlot, effectiveDictPtr, effectiveDictKlass,
                                    curOwnerGuards, visitedObjects, specs, maxCount, invCollector);
                            }
                            if (IsStatObjectDictionaryField(fieldName, objClsName) || IsObjectKeyPrimitiveDictField(fieldName, objClsName))
                            {
                                TryCollectObjectStatDictionary(
                                    reader, layout, imageName, objClsName, objClsNs, memberPath, fieldName,
                                    typeSlotAddr, staticDataPtr, effectiveDictSlot, effectiveDictPtr, effectiveDictKlass,
                                    curOwnerGuards, specs, maxCount);
                            }
                            if (!capturedAsPrimitiveInv && IsObjectKeyPrimitiveDictField(fieldName, objClsName))
                            {
                                TryCollectObjectKeyPrimitiveDictionary(
                                    reader, layout, imageName, objClsName, objClsNs, memberPath, fieldName,
                                    typeSlotAddr, staticDataPtr, effectiveDictSlot, effectiveDictPtr, effectiveDictKlass,
                                    curOwnerGuards, specs, maxCount);
                            }
                            TryCollectBoxedScalarDictionary(
                                reader, layout, imageName, objClsName, objClsNs, memberPath, fieldName,
                                typeSlotAddr, staticDataPtr, effectiveDictSlot, effectiveDictPtr, effectiveDictKlass,
                                curOwnerGuards, specs, maxCount);
                            if (nestedDepth <= 2)
                            {
                                TryCollectSmallContainerDictionaryValues(
                                    reader, layout, typeInfoTablePtr, imageName, objClsName, fieldName,
                                    typeSlotAddr, staticDataPtr, effectiveDictSlot, effectiveDictPtr, effectiveDictKlass,
                                    curOwnerGuards, visitedObjects, specs, maxCount, nestedDepth, invCollector);
                            }
                            continue;
                        }
                        bool knownWrapper = IsReactiveScalarWrapperClass(childClsName);
                        if (knownWrapper || IsPotentialCustomScalarWrapper(fieldName, childClsName))
                        {
                            bool unwrapped = TryCollectIl2CppReactiveScalarWrapper(
                                reader, layout, imageName, objClsName, objClsNs, memberPath, fieldName,
                                typeSlotAddr, objKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass,
                                childRefAddr, childPtr, childKlass, BuildCurrentOwnerGuards(),
                                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                                cachedPtrSlotAddr, expectedCachedPtr, parentCachedPtrSlotAddr, expectedParentCachedPtr,
                                requireStrictSingleValueWrapper: !knownWrapper);
                            if (knownWrapper || unwrapped)
                                continue;
                        }
                        if ((string.Equals(childClsNs, "VContainer", StringComparison.Ordinal)
                                || string.Equals(childClsNs, "VContainer.Unity", StringComparison.Ordinal))
                            && childClsName is ("Container" or "ScopedContainer" or "LifetimeScope"))
                        {
                            TryCollectVContainerContainerFromChild(
                                reader, layout, typeInfoTablePtr,
                                typeSlotAddr, staticDataPtr, imageName,
                                childRefAddr, childPtr, childKlass, BuildCurrentOwnerGuards(),
                                visitedObjects, specs, maxCount, invCollector);
                            continue;
                        }
                        if (visitedObjects.Contains(childPtr))
                            continue;
                        if (string.IsNullOrWhiteSpace(childClsName) || IsCompilerGeneratedNoise(childClsName)
                            || IsNoiseNamespace(childClsNs) || InferUnityClassTopology(childClsName) == "tool")
                            continue;
                        int childPriority = ScoreIl2CppChildPriority(fieldName, childClsName);
                        int maxDepth = childPriority >= 110 ? 6 : childPriority >= 100 ? 5 : 3;
                        if (nestedDepth >= maxDepth)
                            continue;
                        if (nestedDepth >= 1 && childPriority <= 0)
                            continue;
                        if (pendingChildren.Count >= 40)
                            continue;
                        if (!TryCheckUnityObjectLiveness(reader, layout, childPtr, childKlass, out ulong childCachedSlot, out ulong childNativePtr))
                            continue;
                        pendingChildren.Add((fieldName, childRefAddr, childPtr, childKlass, objClsName, objClsNs,
                            childPriority, childCachedSlot, childNativePtr));
                    }
                }
            }

            if (layout.ClassParentOffset < 0 || !TryReadU64(reader, currentKlass + (uint)layout.ClassParentOffset, out ulong parent))
                break;
            currentKlass = parent;
        }

        if (pendingChildren.Count > 0 && specs.Count < maxCount)
        {
            int expandCap = nestedDepth == 0 ? 14 : nestedDepth == 1 ? 12 : 14;
            IReadOnlyList<Godot4MemoryGuard>? nextExtraGuards = extraChainGuards;
            if (nestedDepth >= 1 && parentStaticSlotAddr != 0 && parentObjAddr != 0)
            {
                var chain = new List<Godot4MemoryGuard>((extraChainGuards?.Count ?? 0) + 2);
                if (extraChainGuards != null) chain.AddRange(extraChainGuards);
                AddU64Guard(chain, parentStaticSlotAddr, parentObjAddr);
                if (parentCachedPtrSlotAddr != 0 && BoundedReader.Pointer(expectedParentCachedPtr))
                    AddU64Guard(chain, parentCachedPtrSlotAddr, expectedParentCachedPtr);
                nextExtraGuards = chain;
            }
            int expanded = 0;
            foreach (var child in pendingChildren.OrderByDescending(static c => c.Priority))
            {
                if (expanded >= expandCap || specs.Count >= maxCount) break;
                if (!visitedObjects.Add(child.ChildPtr)) continue;
                expanded++;
                CollectSingletonInstanceFields(
                    reader, layout, typeInfoTablePtr, imageName, child.ObjClsName, child.ObjClsNs, child.FieldName,
                    typeSlotAddr, staticDataPtr, child.ChildRefAddr, child.ChildPtr, child.ChildKlass, specs, maxCount,
                    nestedDepth >= 1 ? child.ObjClsName : staticClass, staticSlotAddr, objPtr, nestedDepth + 1,
                    cachedPtrSlotAddr: child.ChildCachedPtrSlot, expectedCachedPtr: child.ChildExpectedCachedPtr,
                    parentCachedPtrSlotAddr: cachedPtrSlotAddr, expectedParentCachedPtr: expectedCachedPtr,
                    visitedObjects: visitedObjects, extraChainGuards: nextExtraGuards, invCollector: invCollector,
                    selectionSlots: selectionSlots);
            }
        }
    }

    internal readonly record struct Il2CppTypeHandleIndex(ulong BaseHandle, int Stride);

    [ThreadStatic]
    static Il2CppTypeHandleIndex? activeIl2CppTypeHandleIndex;

    static bool IsValidMetadataPointer(ulong addr) => addr >= 0x10000UL && addr <= 0x0000_7FFF_FFFF_FFFFUL;

    /// <summary>
    /// Auto-calibrates the <c>Il2CppMetadataTypeHandle -&gt; TypeDefinitionIndex</c> linear mapping
    /// (IL2CPP v27–v31 / Unity 2020.2–Unity 6) from consecutive <c>Il2CppClass*</c> entries in
    /// <c>s_TypeInfoDefinitionTable</c>. Enables O(1) resolution of ANY value-type struct
    /// (<c>System.Numerics.BigInteger</c>, <c>System.Decimal</c>, <c>ObscuredInt</c>, custom structs)
    /// across all assemblies including skipped framework DLLs.
    /// </summary>
    internal static Il2CppTypeHandleIndex? CalibrateIl2CppTypeHandleIndex(
        BoundedReader reader, Il2CppLayout layout, ulong typeInfoTablePtr)
    {
        if (!BoundedReader.Pointer(typeInfoTablePtr)) return null;

        var samples = new List<(int Idx, ulong Klass)>(6);
        const int chunkSlots = 256;
        for (int baseIdx = 0; baseIdx < 4096 && samples.Count < 6; baseIdx += chunkSlots)
        {
            byte[]? slots = reader.Raw(typeInfoTablePtr + (ulong)baseIdx * 8UL, chunkSlots * 8);
            if (slots == null) break;
            for (int i = 0; i < chunkSlots && samples.Count < 6; i++)
            {
                ulong k = BinaryPrimitives.ReadUInt64LittleEndian(slots.AsSpan(i * 8, 8));
                if (BoundedReader.Pointer(k))
                    samples.Add((baseIdx + i, k));
            }
        }
        if (samples.Count < 3) return null;

        // Probe pointer-aligned offsets in Il2CppClass (byval_arg.data at +0x20 or typeMetadataHandle at +0x60..0x78)
        for (int off = 0x20; off <= 0x80; off += 8)
        {
            if (!TryReadU64(reader, samples[0].Klass + (uint)off, out ulong h0) || !IsValidMetadataPointer(h0)) continue;
            if (!TryReadU64(reader, samples[1].Klass + (uint)off, out ulong h1) || !IsValidMetadataPointer(h1)) continue;
            if (h1 <= h0) continue;
            ulong idxDelta = (ulong)(samples[1].Idx - samples[0].Idx);
            ulong hDelta = h1 - h0;
            if (hDelta % idxDelta != 0) continue;
            ulong stride = hDelta / idxDelta;
            if (stride is < 64 or > 160 || (stride & 3UL) != 0) continue;

            // Cross-verify against 3rd sample
            if (!TryReadU64(reader, samples[2].Klass + (uint)off, out ulong h2) || !IsValidMetadataPointer(h2)) continue;
            ulong expectedH2 = h0 + (ulong)(samples[2].Idx - samples[0].Idx) * stride;
            if (h2 != expectedH2) continue;

            ulong offsetFromBase = (ulong)samples[0].Idx * stride;
            if (h0 < offsetFromBase) continue;
            return new Il2CppTypeHandleIndex(h0 - offsetFromBase, (int)stride);
        }
        return null;
    }

    static bool TryResolveIl2CppValueTypeClass(
        BoundedReader reader, Il2CppLayout layout, ulong typeInfoTablePtr, ulong typePtr, out ulong structKlass)
    {
        structKlass = 0;
        if (!TryReadU64(reader, typePtr, out ulong rawData) || rawData == 0)
            return false;

        // Pattern A: direct Il2CppClass* pointer (synthetic metadata or older Unity)
        // Note: ClassNameOffset holds a packed char* into global-metadata.dat (1-byte aligned, NOT 8-byte aligned!).
        if (BoundedReader.Pointer(rawData)
            && TryReadU64(reader, rawData + (uint)layout.ClassNameOffset, out ulong directNamePtr)
            && IsValidMetadataPointer(directNamePtr)
            && ReadCString(reader, directNamePtr, 64) is { Length: > 0 } directName
            && char.IsAsciiLetter(directName[0]))
        {
            structKlass = rawData;
            return true;
        }

        // Pattern B: TypeDefinitionIndex (uint32 index into TypeInfoDefinitionTable, Unity 2018-2020)
        uint typeDefIdx = (uint)(rawData & 0xFFFFFFFFUL);
        if (rawData < 0x200000UL && BoundedReader.Pointer(typeInfoTablePtr)
            && TryReadU64(reader, typeInfoTablePtr + (ulong)typeDefIdx * 8UL, out ulong indexedKlass)
            && BoundedReader.Pointer(indexedKlass)
            && TryReadU64(reader, indexedKlass + (uint)layout.ClassNameOffset, out ulong idxNamePtr)
            && IsValidMetadataPointer(idxNamePtr)
            && ReadCString(reader, idxNamePtr, 64) is { Length: > 0 } idxName
            && char.IsAsciiLetter(idxName[0]))
        {
            structKlass = indexedKlass;
            return true;
        }

        // Pattern C: Il2CppMetadataTypeHandle pointer into global-metadata.dat (IL2CPP v27–v31 / Unity 2021–Unity 6)
        if (activeIl2CppTypeHandleIndex is { Stride: > 0 } hIdx
            && IsValidMetadataPointer(rawData) && rawData >= hIdx.BaseHandle
            && BoundedReader.Pointer(typeInfoTablePtr))
        {
            ulong delta = rawData - hIdx.BaseHandle;
            if (delta % (ulong)hIdx.Stride == 0)
            {
                ulong defIdx = delta / (ulong)hIdx.Stride;
                if (defIdx < 500_000UL
                    && TryReadU64(reader, typeInfoTablePtr + defIdx * 8UL, out ulong handleKlass)
                    && BoundedReader.Pointer(handleKlass)
                    && TryReadU64(reader, handleKlass + (uint)layout.ClassNameOffset, out ulong hNamePtr)
                    && IsValidMetadataPointer(hNamePtr)
                    && ReadCString(reader, hNamePtr, 64) is { Length: > 0 } hName
                    && char.IsAsciiLetter(hName[0]))
                {
                    structKlass = handleKlass;
                    return true;
                }
            }
        }
        return false;
    }

    static void TryCollectIl2CppValueTypeFields(
        BoundedReader reader, Il2CppLayout layout, ulong typeInfoTablePtr,
        string imageName, string ownerClsName, string ownerClsNs, string? singletonMember, string structFieldName,
        ulong typePtr, ulong structBaseAddr,
        ulong typeSlotAddr, ulong ownerKlass, ulong staticDataPtr, ulong staticSlotAddr, ulong objPtr, ulong objKlass,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        ulong cachedPtrSlotAddr, ulong expectedCachedPtr,
        ulong parentCachedPtrSlotAddr, ulong expectedParentCachedPtr,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards,
        int structDepth = 0)
    {
        if (specs.Count >= maxCount || structDepth > 2) return;
        if (!TryResolveIl2CppValueTypeClass(reader, layout, typeInfoTablePtr, typePtr, out ulong structKlass))
            return;
        if (IsIl2CppEnumClass(reader, layout, structKlass, out _))
            return;
        string? structClsName = ReadCString(reader,
            TryReadU64(reader, structKlass + (uint)layout.ClassNameOffset, out ulong scn) ? scn : 0, 128);
        string structClsNs = ReadCString(reader,
            TryReadU64(reader, structKlass + (uint)layout.ClassNamespaceOffset, out ulong scns) ? scns : 0, 128) ?? "";
        if (UnityObscuredCodec.TryClassifyStructName(structClsName) is { } obscuredKind)
        {
            TryCollectIl2CppObscuredStructField(
                reader, layout, imageName, ownerClsName, ownerClsNs, singletonMember, structFieldName,
                structClsName, structKlass, structBaseAddr, obscuredKind,
                typeSlotAddr, ownerKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass,
                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                cachedPtrSlotAddr, expectedCachedPtr, parentCachedPtrSlotAddr, expectedParentCachedPtr,
                extraChainGuards);
            return;
        }
        if (!IsSkippedValueTypeStruct(structClsName, structClsNs)
            && TryCollectIl2CppObscuredStructField(
                reader, layout, imageName, ownerClsName, ownerClsNs, singletonMember, structFieldName,
                structClsName, structKlass, structBaseAddr, obscuredKind: null,
                typeSlotAddr, ownerKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass,
                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                cachedPtrSlotAddr, expectedCachedPtr, parentCachedPtrSlotAddr, expectedParentCachedPtr,
                extraChainGuards))
        {
            return;
        }
        if (string.Equals(structClsName, "BigInteger", StringComparison.Ordinal)
            && string.Equals(structClsNs, "System.Numerics", StringComparison.Ordinal))
        {
            TryCollectIl2CppBigIntegerField(
                reader, layout, imageName, ownerClsName, ownerClsNs, singletonMember, structFieldName,
                structKlass, structBaseAddr,
                typeSlotAddr, ownerKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass,
                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                cachedPtrSlotAddr, expectedCachedPtr, parentCachedPtrSlotAddr, expectedParentCachedPtr,
                extraChainGuards);
            return;
        }
        if (string.Equals(structClsName, "Decimal", StringComparison.Ordinal)
            && string.Equals(structClsNs, "System", StringComparison.Ordinal))
        {
            TryCollectIl2CppDecimalField(
                reader, layout, imageName, ownerClsName, ownerClsNs, singletonMember, structFieldName,
                structKlass, structBaseAddr,
                typeSlotAddr, ownerKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass,
                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                cachedPtrSlotAddr, expectedCachedPtr, parentCachedPtrSlotAddr, expectedParentCachedPtr,
                extraChainGuards);
            return;
        }
        if (TryCollectIl2CppBigDoubleField(
                reader, layout, imageName, ownerClsName, ownerClsNs, singletonMember, structFieldName,
                structKlass, structBaseAddr,
                typeSlotAddr, ownerKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass,
                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                cachedPtrSlotAddr, expectedCachedPtr, parentCachedPtrSlotAddr, expectedParentCachedPtr,
                extraChainGuards))
        {
            return;
        }
        if (IsSkippedValueTypeStruct(structClsName, structClsNs))
            return;
        if (!TryReadFieldCount(reader, structKlass, layout, out int subCount)
            || subCount <= 0 || subCount > 32)
            return;
        if (!TryReadU64(reader, structKlass + (uint)layout.ClassFieldsOffset, out ulong subBase)
            || !BoundedReader.Pointer(subBase))
            return;

        int added = 0;
        for (int j = 0; j < subCount && added < 24 && specs.Count < maxCount; j++)
        {
            ulong sfPtr = subBase + (ulong)(j * layout.FieldStructSize);
            if (!TryReadU64(reader, sfPtr + (uint)layout.FieldParentOffset, out ulong sfParent) || sfParent != structKlass)
                break;
            if (!TryReadU64(reader, sfPtr + (uint)layout.FieldTypeOffset, out ulong subTypePtr) || !BoundedReader.Pointer(subTypePtr))
                continue;
            if (!TryReadU16(reader, subTypePtr + (uint)layout.TypeAttrsOffset, out ushort subAttrs))
                continue;
            if ((subAttrs & (FieldAttrStatic | FieldAttrLiteral | FieldAttrInitOnly)) != 0)
                continue;
            if (!TryReadI8(reader, subTypePtr + (uint)layout.TypeKindOffset, out sbyte subTk) || subTk <= 0)
                continue;
            if (!TryReadI32(reader, sfPtr + (uint)layout.FieldOffsetOffset, out int subOff)
                || subOff < Il2CppObjectHeaderBytes || subOff >= 0x400)
                continue;

            string subName = NormalizeFieldName(
                ReadCString(reader, TryReadU64(reader, sfPtr + (uint)layout.FieldNameOffset, out ulong sfnPtr) ? sfnPtr : 0, 64));
            if (string.IsNullOrEmpty(subName) || IsCompilerGeneratedNoise(subName) || IsVisualOrAudioNoiseField(subName))
                continue;

            ulong liveAddr = structBaseAddr + (uint)(subOff - Il2CppObjectHeaderBytes);
            string compositeField = $"{structFieldName}.{subName}";
            if (MapScalarType((byte)subTk) is { } subScalar)
            {
                specs.Add(BuildSpec(
                    typeSlotAddr, ownerKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass, liveAddr,
                    imageName, ownerClsName, ownerClsNs, compositeField, singletonMember,
                    (byte)subTk, subScalar, parentClassName, parentStaticSlotAddr, parentObjAddr,
                    cachedPtrSlotAddr, expectedCachedPtr, parentCachedPtrSlotAddr, expectedParentCachedPtr,
                    extraChainGuards));
                added++;
            }
            else if ((byte)subTk == MonoTypeValueType && structDepth < 2)
            {
                int before = specs.Count;
                TryCollectIl2CppValueTypeFields(
                    reader, layout, typeInfoTablePtr, imageName, ownerClsName, ownerClsNs, singletonMember, compositeField,
                    subTypePtr, liveAddr, typeSlotAddr, ownerKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass,
                    specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                    cachedPtrSlotAddr, expectedCachedPtr, parentCachedPtrSlotAddr, expectedParentCachedPtr,
                    extraChainGuards, structDepth + 1);
                added += Math.Max(0, specs.Count - before);
            }
            else if ((byte)subTk is MonoTypeClass or MonoTypeGenericInst
                && TryReadU64(reader, liveAddr, out ulong subRefPtr) && BoundedReader.Pointer(subRefPtr)
                && TryReadU64(reader, subRefPtr + (uint)layout.ObjectClassOffset, out ulong subRefKlass) && BoundedReader.Pointer(subRefKlass))
            {
                string? subRefCls = ReadCString(reader, TryReadU64(reader, subRefKlass + (uint)layout.ClassNameOffset, out ulong rcn) ? rcn : 0, 128);
                bool knownWrap = IsReactiveScalarWrapperClass(subRefCls);
                var baseGuards = extraChainGuards ?? (IReadOnlyList<Godot4MemoryGuard>)Array.Empty<Godot4MemoryGuard>();
                if ((knownWrap || IsPotentialCustomScalarWrapper(subName, subRefCls))
                    && TryCollectIl2CppReactiveScalarWrapper(
                        reader, layout, imageName, ownerClsName, ownerClsNs, singletonMember, compositeField,
                        typeSlotAddr, ownerKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass,
                        liveAddr, subRefPtr, subRefKlass, baseGuards,
                        specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                        cachedPtrSlotAddr, expectedCachedPtr, parentCachedPtrSlotAddr, expectedParentCachedPtr,
                        requireStrictSingleValueWrapper: !knownWrap))
                {
                    added++;
                }
            }
        }
    }

    static void TryCollectIl2CppBigIntegerField(
        BoundedReader reader, Il2CppLayout layout,
        string imageName, string ownerClsName, string ownerClsNs, string? singletonMember, string structFieldName,
        ulong structKlass, ulong structBaseAddr,
        ulong typeSlotAddr, ulong ownerKlass, ulong staticDataPtr, ulong staticSlotAddr, ulong objPtr, ulong objKlass,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        ulong cachedPtrSlotAddr, ulong expectedCachedPtr,
        ulong parentCachedPtrSlotAddr, ulong expectedParentCachedPtr,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards)
    {
        if (specs.Count >= maxCount) return;
        if (!TryReadFieldCount(reader, structKlass, layout, out int subCount) || subCount <= 0 || subCount > 32)
            return;
        if (!TryReadU64(reader, structKlass + (uint)layout.ClassFieldsOffset, out ulong subBase) || !BoundedReader.Pointer(subBase))
            return;

        int signOff = -1, bitsOff = -1;
        for (int j = 0; j < subCount; j++)
        {
            ulong sfPtr = subBase + (ulong)(j * layout.FieldStructSize);
            if (!TryReadU64(reader, sfPtr + (uint)layout.FieldParentOffset, out ulong sfParent) || sfParent != structKlass) break;
            if (!TryReadU64(reader, sfPtr + (uint)layout.FieldTypeOffset, out ulong subTypePtr) || !BoundedReader.Pointer(subTypePtr)) continue;
            if (!TryReadU16(reader, subTypePtr + (uint)layout.TypeAttrsOffset, out ushort subAttrs)
                || (subAttrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue; // Keep FieldAttrInitOnly (readonly struct fields!)
            if (!TryReadI8(reader, subTypePtr + (uint)layout.TypeKindOffset, out sbyte subTk) || subTk <= 0) continue;
            if (!TryReadI32(reader, sfPtr + (uint)layout.FieldOffsetOffset, out int subOff)
                || subOff < Il2CppObjectHeaderBytes || subOff >= 0x80) continue;
            string? fn = ReadCString(reader, TryReadU64(reader, sfPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 32);
            if (fn == "_sign" && (byte)subTk == MonoTypeI4) signOff = subOff;
            else if (fn == "_bits" && (byte)subTk == MonoTypeSzArray) bitsOff = subOff;
        }
        if (signOff < Il2CppObjectHeaderBytes || bitsOff < Il2CppObjectHeaderBytes) return;

        ulong signAddr = structBaseAddr + (uint)(signOff - Il2CppObjectHeaderBytes);
        ulong bitsAddr = structBaseAddr + (uint)(bitsOff - Il2CppObjectHeaderBytes);
        if (!TryReadU64(reader, bitsAddr, out ulong bitsPtr)) return;
        if (bitsPtr != 0) return; // Only directly bind inline-Int32 range (_bits == null, -2^31+1..+2^31-1) for 100% corruption-free edits!

        var guards = new List<Godot4MemoryGuard>((extraChainGuards?.Count ?? 0) + 1);
        if (extraChainGuards != null) guards.AddRange(extraChainGuards);
        guards.Add(new Godot4MemoryGuard(bitsAddr, new byte[8]));

        specs.Add(BuildSpec(
            typeSlotAddr, ownerKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass, signAddr,
            imageName, ownerClsName, ownerClsNs, structFieldName, singletonMember,
            MonoTypeI4, ("Int32", -2_147_483_647, 2_147_483_647, true),
            parentClassName, parentStaticSlotAddr, parentObjAddr,
            cachedPtrSlotAddr, expectedCachedPtr, parentCachedPtrSlotAddr, expectedParentCachedPtr,
            guards));
    }

    static void TryCollectIl2CppDecimalField(
        BoundedReader reader, Il2CppLayout layout,
        string imageName, string ownerClsName, string ownerClsNs, string? singletonMember, string structFieldName,
        ulong structKlass, ulong structBaseAddr,
        ulong typeSlotAddr, ulong ownerKlass, ulong staticDataPtr, ulong staticSlotAddr, ulong objPtr, ulong objKlass,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        ulong cachedPtrSlotAddr, ulong expectedCachedPtr,
        ulong parentCachedPtrSlotAddr, ulong expectedParentCachedPtr,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards)
    {
        if (specs.Count >= maxCount) return;
        if (!TryReadFieldCount(reader, structKlass, layout, out int subCount) || subCount <= 0 || subCount > 32)
            return;
        if (!TryReadU64(reader, structKlass + (uint)layout.ClassFieldsOffset, out ulong subBase) || !BoundedReader.Pointer(subBase))
            return;

        int flagsOff = -1, hiOff = -1, loOff = -1, midOff = -1;
        for (int j = 0; j < subCount; j++)
        {
            ulong sfPtr = subBase + (ulong)(j * layout.FieldStructSize);
            if (!TryReadU64(reader, sfPtr + (uint)layout.FieldParentOffset, out ulong sfParent) || sfParent != structKlass) break;
            if (!TryReadU64(reader, sfPtr + (uint)layout.FieldTypeOffset, out ulong subTypePtr) || !BoundedReader.Pointer(subTypePtr)) continue;
            if (!TryReadU16(reader, subTypePtr + (uint)layout.TypeAttrsOffset, out ushort subAttrs)
                || (subAttrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
            if (!TryReadI32(reader, sfPtr + (uint)layout.FieldOffsetOffset, out int subOff)
                || subOff < Il2CppObjectHeaderBytes || subOff >= 0x80) continue;
            string? fn = ReadCString(reader, TryReadU64(reader, sfPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 32);
            if (fn is "flags" or "_flags") flagsOff = subOff;
            else if (fn is "hi" or "_hi32") hiOff = subOff;
            else if (fn is "lo" or "_lo32") loOff = subOff;
            else if (fn is "mid" or "_mid32") midOff = subOff;
        }
        if (flagsOff < Il2CppObjectHeaderBytes || hiOff < Il2CppObjectHeaderBytes || loOff < Il2CppObjectHeaderBytes || midOff < Il2CppObjectHeaderBytes)
            return;

        ulong flagsAddr = structBaseAddr + (uint)(flagsOff - Il2CppObjectHeaderBytes);
        ulong hiAddr = structBaseAddr + (uint)(hiOff - Il2CppObjectHeaderBytes);
        ulong loAddr = structBaseAddr + (uint)(loOff - Il2CppObjectHeaderBytes);
        ulong midAddr = structBaseAddr + (uint)(midOff - Il2CppObjectHeaderBytes);
        if (!TryReadI32(reader, flagsAddr, out int fVal) || fVal != 0
            || !TryReadI32(reader, hiAddr, out int hVal) || hVal != 0
            || !TryReadI32(reader, midAddr, out int mVal) || mVal != 0)
            return;

        var guards = new List<Godot4MemoryGuard>((extraChainGuards?.Count ?? 0) + 3);
        if (extraChainGuards != null) guards.AddRange(extraChainGuards);
        guards.Add(new Godot4MemoryGuard(flagsAddr, new byte[4]));
        guards.Add(new Godot4MemoryGuard(hiAddr, new byte[4]));
        guards.Add(new Godot4MemoryGuard(midAddr, new byte[4]));

        specs.Add(BuildSpec(
            typeSlotAddr, ownerKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass, loAddr,
            imageName, ownerClsName, ownerClsNs, structFieldName, singletonMember,
            MonoTypeI4, ("Int32", 0, int.MaxValue, true),
            parentClassName, parentStaticSlotAddr, parentObjAddr,
            cachedPtrSlotAddr, expectedCachedPtr, parentCachedPtrSlotAddr, expectedParentCachedPtr,
            guards));
    }

    internal static bool TryCollectIl2CppBigDoubleField(
        BoundedReader reader, Il2CppLayout layout,
        string imageName, string ownerClsName, string ownerClsNs, string? singletonMember, string structFieldName,
        ulong structKlass, ulong structBaseAddr,
        ulong typeSlotAddr, ulong ownerKlass, ulong staticDataPtr, ulong staticSlotAddr, ulong objPtr, ulong objKlass,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        ulong cachedPtrSlotAddr, ulong expectedCachedPtr,
        ulong parentCachedPtrSlotAddr, ulong expectedParentCachedPtr,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards)
    {
        if (!TryReadFieldCount(reader, structKlass, layout, out int subCount) || subCount < 2 || subCount > 16)
            return false;
        if (!TryReadU64(reader, structKlass + (uint)layout.ClassFieldsOffset, out ulong subBase) || !BoundedReader.Pointer(subBase))
            return false;

        int mantissaOff = -1, expOff = -1;
        byte mantissaTk = 0, expTk = 0;
        for (int j = 0; j < subCount; j++)
        {
            ulong sfPtr = subBase + (ulong)(j * layout.FieldStructSize);
            if (!TryReadU64(reader, sfPtr + (uint)layout.FieldParentOffset, out ulong sfParent) || sfParent != structKlass) break;
            if (!TryReadU64(reader, sfPtr + (uint)layout.FieldTypeOffset, out ulong subTypePtr) || !BoundedReader.Pointer(subTypePtr)) continue;
            if (!TryReadU16(reader, subTypePtr + (uint)layout.TypeAttrsOffset, out ushort subAttrs)
                || (subAttrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
            if (!TryReadI8(reader, subTypePtr + (uint)layout.TypeKindOffset, out sbyte subTk) || subTk <= 0) continue;
            if (!TryReadI32(reader, sfPtr + (uint)layout.FieldOffsetOffset, out int subOff)
                || subOff < Il2CppObjectHeaderBytes || subOff >= 0x80) continue;
            string? fn = ReadCString(reader, TryReadU64(reader, sfPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 32);
            if (string.IsNullOrEmpty(fn)) continue;
            string low = fn.TrimStart('_').ToLowerInvariant();
            if (low is "mantissa" or "significand" && (byte)subTk is MonoTypeR8 or MonoTypeR4)
            {
                mantissaOff = subOff;
                mantissaTk = (byte)subTk;
            }
            else if (low == "exponent" && (byte)subTk is MonoTypeI4 or MonoTypeU4 or MonoTypeI8 or MonoTypeU8)
            {
                expOff = subOff;
                expTk = (byte)subTk;
            }
        }
        if (mantissaOff < Il2CppObjectHeaderBytes || expOff < Il2CppObjectHeaderBytes)
            return false;

        if (specs.Count >= maxCount) return true;
        ulong mantissaAddr = structBaseAddr + (uint)(mantissaOff - Il2CppObjectHeaderBytes);
        ulong expAddr = structBaseAddr + (uint)(expOff - Il2CppObjectHeaderBytes);
        int expSize = expTk is MonoTypeI8 or MonoTypeU8 ? 8 : 4;
        if (expSize == 8)
        {
            if (!TryReadU64(reader, expAddr, out ulong exp64) || exp64 != 0) return true;
        }
        else
        {
            if (!TryReadI32(reader, expAddr, out int exp32) || exp32 != 0) return true;
        }
        if (MapScalarType(mantissaTk) is not { } scalarInfo) return true;

        var guards = new List<Godot4MemoryGuard>((extraChainGuards?.Count ?? 0) + 1);
        if (extraChainGuards != null) guards.AddRange(extraChainGuards);
        guards.Add(new Godot4MemoryGuard(expAddr, new byte[expSize]));
        specs.Add(BuildSpec(
            typeSlotAddr, ownerKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass, mantissaAddr,
            imageName, ownerClsName, ownerClsNs, structFieldName, singletonMember,
            mantissaTk, scalarInfo,
            parentClassName, parentStaticSlotAddr, parentObjAddr,
            cachedPtrSlotAddr, expectedCachedPtr, parentCachedPtrSlotAddr, expectedParentCachedPtr,
            guards));
        return true;
    }

    static bool TryCollectIl2CppObscuredStructField(
        BoundedReader reader, Il2CppLayout layout,
        string imageName, string ownerClsName, string ownerClsNs, string? singletonMember, string structFieldName,
        string? structClsName, ulong structKlass, ulong structBaseAddr, UnityObscuredCodec.ObscuredKind? obscuredKind,
        ulong typeSlotAddr, ulong ownerKlass, ulong staticDataPtr, ulong staticSlotAddr, ulong objPtr, ulong objKlass,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        ulong cachedPtrSlotAddr, ulong expectedCachedPtr,
        ulong parentCachedPtrSlotAddr, ulong expectedParentCachedPtr,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards,
        int structDepth = 0)
    {
        if (specs.Count >= maxCount || structDepth > 2) return false;
        int maxSub = obscuredKind.HasValue ? 32 : 12;
        if (!TryReadFieldCount(reader, structKlass, layout, out int subCount)
            || subCount <= 0 || subCount > maxSub)
            return false;
        if (!TryReadU64(reader, structKlass + (uint)layout.ClassFieldsOffset, out ulong subBase)
            || !BoundedReader.Pointer(subBase))
            return false;

        int keyOff = -1, hiddenOff = -1, fakeOff = -1, fakeActiveOff = -1, initedOff = -1;
        bool hasIntegrityHash = false;
        string? keyName = null, hiddenName = null;
        byte keyTk = 0, hiddenTk = 0, fakeTk = 0;
        for (int j = 0; j < subCount; j++)
        {
            ulong sfPtr = subBase + (ulong)(j * layout.FieldStructSize);
            if (!TryReadU64(reader, sfPtr + (uint)layout.FieldParentOffset, out ulong sfParent) || sfParent != structKlass)
                break;
            if (!TryReadU64(reader, sfPtr + (uint)layout.FieldTypeOffset, out ulong subTypePtr) || !BoundedReader.Pointer(subTypePtr))
                continue;
            if (!TryReadU16(reader, subTypePtr + (uint)layout.TypeAttrsOffset, out ushort subAttrs)
                || (subAttrs & (FieldAttrStatic | FieldAttrLiteral)) != 0)
                continue;
            if (!TryReadI8(reader, subTypePtr + (uint)layout.TypeKindOffset, out sbyte subTk) || subTk <= 0)
                continue;
            if (!TryReadI32(reader, sfPtr + (uint)layout.FieldOffsetOffset, out int subOff)
                || subOff < Il2CppObjectHeaderBytes || subOff >= 0x100)
                continue;

            string? subName = ReadCString(reader, TryReadU64(reader, sfPtr + (uint)layout.FieldNameOffset, out ulong sfnPtr) ? sfnPtr : 0, 64);
            if (string.IsNullOrEmpty(subName)) continue;

            byte tkByte = (byte)subTk;
            switch (UnityObscuredCodec.ClassifyObscuredField(subName))
            {
                case UnityObscuredCodec.ObscuredFieldRole.CryptoKey when keyOff < 0 && MapScalarType(tkByte) != null:
                    keyOff = subOff; keyName = subName; keyTk = tkByte;
                    break;
                case UnityObscuredCodec.ObscuredFieldRole.HiddenValue when hiddenOff < 0 && (MapScalarType(tkByte) != null || tkByte == MonoTypeValueType):
                    hiddenOff = subOff; hiddenName = subName; hiddenTk = tkByte;
                    break;
                case UnityObscuredCodec.ObscuredFieldRole.FakeValue when fakeOff < 0 && MapScalarType(tkByte) != null:
                    fakeOff = subOff; fakeTk = tkByte;
                    break;
                case UnityObscuredCodec.ObscuredFieldRole.FakeValueActive when fakeActiveOff < 0 && tkByte == MonoTypeBoolean:
                    fakeActiveOff = subOff;
                    break;
                case UnityObscuredCodec.ObscuredFieldRole.Inited when initedOff < 0 && tkByte == MonoTypeBoolean:
                    initedOff = subOff;
                    break;
                case UnityObscuredCodec.ObscuredFieldRole.IntegrityHash:
                    hasIntegrityHash = true;
                    break;
            }
        }

        if (keyOff < Il2CppObjectHeaderBytes || hiddenOff < Il2CppObjectHeaderBytes)
            return false;

        bool isActkBool = false;
        UnityObscuredCodec.ObscuredKind resolvedKind;
        if (obscuredKind is { } explicitKind)
        {
            resolvedKind = explicitKind;
            if (resolvedKind == UnityObscuredCodec.ObscuredKind.Bool && hiddenTk == MonoTypeI4)
                isActkBool = true;
        }
        else if (UnityObscuredCodec.TryInferStructuralObscuredKind(structClsName, keyName, keyTk, hiddenName, hiddenTk, fakeTk, out isActkBool) is { } inferredKind)
        {
            resolvedKind = inferredKind;
        }
        else
        {
            return false;
        }

        var binding = new UnityObscuredCodec.ObscuredBinding(
            resolvedKind,
            CryptoKeyAddress: structBaseAddr + (uint)(keyOff - Il2CppObjectHeaderBytes),
            HiddenValueAddress: structBaseAddr + (uint)(hiddenOff - Il2CppObjectHeaderBytes),
            FakeValueAddress: fakeOff >= Il2CppObjectHeaderBytes ? structBaseAddr + (uint)(fakeOff - Il2CppObjectHeaderBytes) : 0,
            FakeValueActiveAddress: fakeActiveOff >= Il2CppObjectHeaderBytes ? structBaseAddr + (uint)(fakeActiveOff - Il2CppObjectHeaderBytes) : 0,
            InitedAddress: initedOff >= Il2CppObjectHeaderBytes ? structBaseAddr + (uint)(initedOff - Il2CppObjectHeaderBytes) : 0,
            IsActkBoolLayout: isActkBool,
            HasIntegrityHash: hasIntegrityHash);
        if (!UnityObscuredCodec.TryDecode(reader, binding, out _, out _, out _))
            return false;

        var desc = UnityObscuredCodec.ScalarDescriptor(resolvedKind);
        byte valueType = resolvedKind switch
        {
            UnityObscuredCodec.ObscuredKind.Int32 => MonoTypeI4,
            UnityObscuredCodec.ObscuredKind.UInt32 => MonoTypeU4,
            UnityObscuredCodec.ObscuredKind.Int64 => MonoTypeI8,
            UnityObscuredCodec.ObscuredKind.UInt64 => MonoTypeU8,
            UnityObscuredCodec.ObscuredKind.Float32 => MonoTypeR4,
            UnityObscuredCodec.ObscuredKind.Float64 => MonoTypeR8,
            UnityObscuredCodec.ObscuredKind.Bool => MonoTypeBoolean,
            UnityObscuredCodec.ObscuredKind.Int16 => MonoTypeI2,
            UnityObscuredCodec.ObscuredKind.Byte => MonoTypeU1,
            _ => MonoTypeI4
        };
        specs.Add(BuildSpec(
            typeSlotAddr, ownerKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass, binding.HiddenValueAddress,
            imageName, ownerClsName, ownerClsNs, structFieldName, singletonMember,
            valueType, desc, parentClassName, parentStaticSlotAddr, parentObjAddr,
            cachedPtrSlotAddr, expectedCachedPtr, parentCachedPtrSlotAddr, expectedParentCachedPtr,
            extraChainGuards, obscured: binding));
        return true;
    }

    static bool TryCollectIl2CppReactiveScalarWrapper(
        BoundedReader reader, Il2CppLayout layout,
        string imageName, string ownerClsName, string ownerClsNs, string? singletonMember, string ownerFieldName,
        ulong typeSlotAddr, ulong ownerKlass, ulong staticDataPtr, ulong staticSlotAddr, ulong objPtr, ulong objKlass,
        ulong wrapperSlotAddr, ulong wrapperPtr, ulong wrapperKlass,
        IReadOnlyList<Godot4MemoryGuard> ownerGuards,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        ulong cachedPtrSlotAddr, ulong expectedCachedPtr,
        ulong parentCachedPtrSlotAddr, ulong expectedParentCachedPtr,
        bool requireStrictSingleValueWrapper = false)
    {
        if (specs.Count >= maxCount) return false;
        int bestScore = 0;
        int bestOff = -1;
        byte bestTk = 0;
        (string TargetType, double Min, double Max, bool IntOnly) bestScalar = default;
        int distinctGameplayScalars = 0;

        ulong cur = wrapperKlass;
        for (int depth = 0; depth < 4 && BoundedReader.Pointer(cur); depth++)
        {
            if (TryReadFieldCount(reader, cur, layout, out int fCount)
                && fCount > 0 && fCount <= 64
                && TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fBase)
                && BoundedReader.Pointer(fBase))
            {
                for (int i = 0; i < fCount; i++)
                {
                    ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != cur)
                        break;
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldTypeOffset, out ulong tPtr) || !BoundedReader.Pointer(tPtr))
                        continue;
                    if (!TryReadU16(reader, tPtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                        || (attrs & (FieldAttrStatic | FieldAttrLiteral | FieldAttrInitOnly)) != 0)
                        continue;
                    if (!TryReadI8(reader, tPtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0)
                        continue;
                    if (MapScalarType((byte)tk) is not { } sc)
                        continue;
                    if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff)
                        || fOff < Il2CppObjectHeaderBytes || fOff >= 0x400)
                        continue;
                    string fn = NormalizeFieldName(
                        ReadCString(reader, TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 64));
                    if (IsDistinctGameplayScalarName(fn))
                        distinctGameplayScalars++;
                    int score = ScoreWrapperScalarValueFieldName(fn);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestOff = fOff;
                        bestTk = (byte)tk;
                        bestScalar = sc;
                    }
                }
            }
            if (layout.ClassParentOffset < 0 || !TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong parent) || parent == cur)
                break;
            cur = parent;
        }

        if (bestScore <= 0 || bestOff < Il2CppObjectHeaderBytes)
            return false;
        if (requireStrictSingleValueWrapper && (bestScore < 80 || distinctGameplayScalars >= 2))
            return false;

        var guards = new List<Godot4MemoryGuard>(ownerGuards.Count + 2);
        guards.AddRange(ownerGuards);
        AddU64Guard(guards, wrapperSlotAddr, wrapperPtr);
        AddU64Guard(guards, wrapperPtr + (uint)layout.ObjectClassOffset, wrapperKlass);

        specs.Add(BuildSpec(
            typeSlotAddr, ownerKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass, wrapperPtr + (uint)bestOff,
            imageName, ownerClsName, ownerClsNs, ownerFieldName, singletonMember,
            bestTk, bestScalar, parentClassName, parentStaticSlotAddr, parentObjAddr,
            cachedPtrSlotAddr, expectedCachedPtr, parentCachedPtrSlotAddr, expectedParentCachedPtr,
            guards));
        return true;
    }

    static void TryCollectPrimitiveArrayElements(
        BoundedReader reader, Il2CppLayout layout,
        string imageName, string clsName, string clsNs, string? singletonMember, string fieldName,
        ulong typeSlotAddr, ulong ownerKlass, ulong staticDataPtr, ulong staticSlotAddr, ulong objPtr, ulong objKlass, ulong arraySlotAddr,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        string? nestedMemberHint = null,
        ulong cachedPtrSlotAddr = 0, ulong expectedCachedPtr = 0,
        ulong parentCachedPtrSlotAddr = 0, ulong expectedParentCachedPtr = 0)
    {
        if (specs.Count >= maxCount) return;
        if (!TryReadU64(reader, arraySlotAddr, out ulong arrayPtr) || !BoundedReader.Pointer(arrayPtr))
            return;
        if (!TryReadU64(reader, arrayPtr + (uint)layout.ObjectClassOffset, out ulong arrayKlass)
            || !BoundedReader.Pointer(arrayKlass))
            return;
        string? arrClsName = ReadCString(reader,
            TryReadU64(reader, arrayKlass + (uint)layout.ClassNameOffset, out ulong acn) ? acn : 0, 64);
        if (!TryMapPrimitiveArrayElement(arrClsName, out byte elemType, out int elemStride, out var scalarInfo))
            return;
        if (!TryReadU64(reader, arrayPtr + ManagedArrayLengthOffset, out ulong arrLen))
            return;

        string effectiveBase = !string.IsNullOrEmpty(nestedMemberHint) && IsGenericContainerLeafName(fieldName)
            ? nestedMemberHint
            : fieldName;
        if (!ShouldExpandPrimitiveArray(effectiveBase, clsName, parentClassName, arrLen)
            && !ShouldExpandPrimitiveArray(fieldName, clsName, parentClassName, arrLen))
            return;

        int limit = (int)Math.Min(arrLen, 16UL);
        if (reader.Raw(arrayPtr + ManagedArrayDataOffset, limit * elemStride) == null)
            return;

        string scoreName = !string.IsNullOrEmpty(nestedMemberHint) ? $"{nestedMemberHint}.{fieldName}" : fieldName;
        int baseRank = ScoreField(imageName, clsName, scoreName, singletonMember != null, parentClassName, isBool: false);
        for (int k = 0; k < limit && specs.Count < maxCount; k++)
        {
            ulong elemAddr = arrayPtr + ManagedArrayDataOffset + (ulong)(k * elemStride);
            string elemFieldName = $"{effectiveBase}[{k}]";
            specs.Add(new FieldSpec(
                typeSlotAddr, ownerKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass, elemAddr,
                imageName, clsName, clsNs, elemFieldName, singletonMember,
                elemType, scalarInfo.TargetType, scalarInfo.Min, scalarInfo.Max, scalarInfo.IntOnly, baseRank,
                parentClassName, parentStaticSlotAddr, parentObjAddr,
                IncludeMemberInNestedName: !string.IsNullOrEmpty(nestedMemberHint),
                ArraySlotAddress: arraySlotAddr,
                ArrayAddress: arrayPtr,
                ArrayClassAddress: arrayKlass,
                ArrayLength: arrLen,
                CachedPtrSlotAddress: cachedPtrSlotAddr,
                ExpectedCachedPtr: expectedCachedPtr,
                ParentCachedPtrSlotAddress: parentCachedPtrSlotAddr,
                ExpectedParentCachedPtr: expectedParentCachedPtr));
        }
    }

    static bool TryFindIl2CppInstanceFieldOffsets(
        BoundedReader reader, Il2CppLayout layout, ulong klassPtr,
        out int itemsOff, out int sizeOff,
        string itemsName, string altItemsName, byte expectedItemsTk,
        string sizeName, string altSizeName)
    {
        itemsOff = -1;
        sizeOff = -1;
        ulong cur = klassPtr;
        for (int depth = 0; depth < 3 && BoundedReader.Pointer(cur); depth++)
        {
            if (TryReadFieldCount(reader, cur, layout, out int fCount)
                && fCount > 0 && fCount <= 64
                && TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fBase)
                && BoundedReader.Pointer(fBase))
            {
                for (int i = 0; i < fCount; i++)
                {
                    ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != cur)
                        break;
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldTypeOffset, out ulong typePtr) || !BoundedReader.Pointer(typePtr))
                        continue;
                    if (!TryReadU16(reader, typePtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                        || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0)
                        continue;
                    if (!TryReadI8(reader, typePtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0)
                        continue;
                    if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff)
                        || fOff < Il2CppObjectHeaderBytes || fOff >= 0x100)
                        continue;
                    string? fn = ReadCString(reader,
                        TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 64);
                    if (string.IsNullOrEmpty(fn)) continue;

                    if (itemsOff < 0 && (byte)tk == expectedItemsTk
                        && (string.Equals(fn, itemsName, StringComparison.Ordinal) || string.Equals(fn, altItemsName, StringComparison.Ordinal)))
                    {
                        itemsOff = fOff;
                    }
                    else if (sizeOff < 0 && (byte)tk == MonoTypeI4
                        && (string.Equals(fn, sizeName, StringComparison.Ordinal) || string.Equals(fn, altSizeName, StringComparison.Ordinal)))
                    {
                        sizeOff = fOff;
                    }
                }
            }
            if (itemsOff >= 0 && sizeOff >= 0) return true;
            if (layout.ClassParentOffset < 0 || !TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong parent) || parent == cur)
                break;
            cur = parent;
        }
        return itemsOff >= 0 && sizeOff >= 0;
    }

    static void TryCollectIl2CppGenericListElements(
        BoundedReader reader, Il2CppLayout layout,
        string imageName, string clsName, string clsNs, string? singletonMember, string fieldName,
        ulong typeSlotAddr, ulong ownerKlass, ulong staticDataPtr, ulong staticSlotAddr, ulong objPtr, ulong objKlass,
        ulong listSlotAddr, ulong listPtr, ulong listKlass,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        string? nestedMemberHint = null,
        ulong cachedPtrSlotAddr = 0, ulong expectedCachedPtr = 0,
        ulong parentCachedPtrSlotAddr = 0, ulong expectedParentCachedPtr = 0)
    {
        if (specs.Count >= maxCount) return;
        if (!TryFindIl2CppInstanceFieldOffsets(reader, layout, listKlass, out int itemsOff, out int sizeOff,
                "_items", "items", MonoTypeSzArray, "_size", "size"))
            return;
        if (!TryReadI32(reader, listPtr + (uint)sizeOff, out int listSize) || listSize <= 0 || listSize > 16)
            return;
        if (!TryReadU64(reader, listPtr + (uint)itemsOff, out ulong itemsPtr) || !BoundedReader.Pointer(itemsPtr))
            return;
        if (!TryReadU64(reader, itemsPtr + (uint)layout.ObjectClassOffset, out ulong itemsKlass)
            || !BoundedReader.Pointer(itemsKlass))
            return;

        string? arrClsName = ReadCString(reader,
            TryReadU64(reader, itemsKlass + (uint)layout.ClassNameOffset, out ulong acn) ? acn : 0, 64);
        if (!TryMapPrimitiveArrayElement(arrClsName, out byte elemType, out int elemStride, out var scalarInfo))
            return;
        if (!TryReadU64(reader, itemsPtr + ManagedArrayLengthOffset, out ulong arrLen)
            || arrLen < (ulong)listSize || arrLen > 4096)
            return;

        string effectiveBase = !string.IsNullOrEmpty(nestedMemberHint) && IsGenericContainerLeafName(fieldName)
            ? nestedMemberHint
            : fieldName;
        if (!ShouldExpandPrimitiveArray(effectiveBase, clsName, parentClassName, (ulong)listSize)
            && !ShouldExpandPrimitiveArray(fieldName, clsName, parentClassName, (ulong)listSize))
            return;

        if (reader.Raw(itemsPtr + ManagedArrayDataOffset, listSize * elemStride) == null)
            return;

        string scoreName = !string.IsNullOrEmpty(nestedMemberHint) ? $"{nestedMemberHint}.{fieldName}" : fieldName;
        int baseRank = ScoreField(imageName, clsName, scoreName, singletonMember != null, parentClassName, isBool: false);
        for (int k = 0; k < listSize && specs.Count < maxCount; k++)
        {
            ulong elemAddr = itemsPtr + ManagedArrayDataOffset + (ulong)(k * elemStride);
            var binding = new UnityContainerBinding(
                UnityContainerKind.List,
                listSlotAddr,
                listKlass,
                itemsOff,
                sizeOff,
                itemsKlass,
                k,
                elemStride);
            specs.Add(new FieldSpec(
                typeSlotAddr, ownerKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass, elemAddr,
                imageName, clsName, clsNs, $"{effectiveBase}[{k}]", singletonMember,
                elemType, scalarInfo.TargetType, scalarInfo.Min, scalarInfo.Max, scalarInfo.IntOnly, baseRank,
                parentClassName, parentStaticSlotAddr, parentObjAddr,
                IncludeMemberInNestedName: !string.IsNullOrEmpty(nestedMemberHint),
                ArrayLength: (ulong)listSize,
                Container: binding,
                CachedPtrSlotAddress: cachedPtrSlotAddr,
                ExpectedCachedPtr: expectedCachedPtr,
                ParentCachedPtrSlotAddress: parentCachedPtrSlotAddr,
                ExpectedParentCachedPtr: expectedParentCachedPtr));
        }
    }

    static void TryCollectIl2CppGenericDictionaryElements(
        BoundedReader reader, Il2CppLayout layout,
        string imageName, string clsName, string clsNs, string? singletonMember, string fieldName,
        ulong typeSlotAddr, ulong ownerKlass, ulong staticDataPtr, ulong staticSlotAddr, ulong objPtr, ulong objKlass,
        ulong dictSlotAddr, ulong dictPtr, ulong dictKlass,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        string? nestedMemberHint = null,
        ulong cachedPtrSlotAddr = 0, ulong expectedCachedPtr = 0,
        ulong parentCachedPtrSlotAddr = 0, ulong expectedParentCachedPtr = 0)
    {
        if (specs.Count >= maxCount || layout.ClassElementClassOffset < 0) return;
        if (!TryFindIl2CppInstanceFieldOffsets(reader, layout, dictKlass, out int entriesOff, out int countOff,
                "_entries", "entries", MonoTypeSzArray, "_count", "count"))
            return;
        if (!TryReadI32(reader, dictPtr + (uint)countOff, out int dictCount) || dictCount <= 0 || dictCount > 48)
            return;
        if (!TryReadU64(reader, dictPtr + (uint)entriesOff, out ulong entriesPtr) || !BoundedReader.Pointer(entriesPtr))
            return;
        if (!TryReadU64(reader, entriesPtr + (uint)layout.ObjectClassOffset, out ulong entriesKlass)
            || !BoundedReader.Pointer(entriesKlass))
            return;
        if (!TryReadU64(reader, entriesPtr + ManagedArrayLengthOffset, out ulong entriesLen)
            || entriesLen < (ulong)dictCount || entriesLen > 1024)
            return;

        if (!TryReadU64(reader, entriesKlass + (uint)layout.ClassElementClassOffset, out ulong entryKlass)
            || !BoundedReader.Pointer(entryKlass))
            return;
        if (!TryReadFieldCount(reader, entryKlass, layout, out int entryFieldCount)
            || entryFieldCount < 3 || entryFieldCount > 16)
            return;
        if (!TryReadU64(reader, entryKlass + (uint)layout.ClassFieldsOffset, out ulong entryFieldsPtr)
            || !BoundedReader.Pointer(entryFieldsPtr))
            return;

        var rawFields = new List<(string Name, byte Tk, int Offset, ulong TypePtr)>(entryFieldCount);
        int minOffset = int.MaxValue;
        for (int i = 0; i < entryFieldCount; i++)
        {
            ulong fPtr = entryFieldsPtr + (ulong)(i * layout.FieldStructSize);
            if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != entryKlass)
                break;
            if (!TryReadU64(reader, fPtr + (uint)layout.FieldTypeOffset, out ulong typePtr) || !BoundedReader.Pointer(typePtr))
                continue;
            if (!TryReadU16(reader, typePtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0)
                continue;
            if (!TryReadI8(reader, typePtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0)
                continue;
            if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff) || fOff < 0 || fOff >= 0x100)
                continue;
            string? fn = ReadCString(reader,
                TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 64);
            if (string.IsNullOrEmpty(fn)) continue;
            rawFields.Add((fn, (byte)tk, fOff, typePtr));
            if (fOff < minOffset) minOffset = fOff;
        }
        if (rawFields.Count < 3) return;

        int headerSub = minOffset >= Il2CppObjectHeaderBytes ? Il2CppObjectHeaderBytes : 0;
        int hashOff = -1;
        bool hashUnsigned = false;
        int nextOff = -1;
        int keyOff = -1;
        string? keyEnumName = null;
        int valOff = -1;
        byte valMonoType = 0;
        (string TargetType, double Min, double Max, bool IntOnly, int ByteSize)? valScalarOpt = null;
        int maxEnd = 0;
        int maxAlign = 4;
        bool allFieldSizesKnown = true;

        foreach (var (fn, tk, fOff, typePtr) in rawFields)
        {
            int uOff = fOff - headerSub;
            if (uOff < 0 || uOff > 64) return;
            int fSize = EstimateFieldByteSize(tk);
            if (string.Equals(fn, "hashCode", StringComparison.Ordinal) || string.Equals(fn, "_hashCode", StringComparison.Ordinal))
            {
                if (tk is not (MonoTypeI4 or MonoTypeU4)) return;
                hashOff = uOff;
                hashUnsigned = tk == MonoTypeU4;
                fSize = 4;
            }
            else if (string.Equals(fn, "next", StringComparison.Ordinal) || string.Equals(fn, "_next", StringComparison.Ordinal))
            {
                if (tk != MonoTypeI4) return;
                nextOff = uOff;
                fSize = 4;
            }
            else if (string.Equals(fn, "key", StringComparison.Ordinal) || string.Equals(fn, "_key", StringComparison.Ordinal))
            {
                if (tk == MonoTypeI4)
                {
                    keyOff = uOff;
                    keyEnumName = null;
                    fSize = 4;
                }
                else if (tk == MonoTypeValueType)
                {
                    if (!TryReadU64(reader, typePtr, out ulong keyKlass)
                        || !BoundedReader.Pointer(keyKlass)
                        || !IsInt32BackedIl2CppEnumClass(reader, layout, keyKlass, out string? enumName))
                        return;
                    keyOff = uOff;
                    keyEnumName = enumName;
                    fSize = 4;
                }
                else
                {
                    return;
                }
            }
            else if (string.Equals(fn, "value", StringComparison.Ordinal) || string.Equals(fn, "_value", StringComparison.Ordinal))
            {
                if (MapNumericContainerValueType(tk) is not { } vs) return;
                valOff = uOff;
                valMonoType = tk;
                valScalarOpt = vs;
                fSize = vs.ByteSize;
            }
            if (fSize <= 0) allFieldSizesKnown = false;
            else
            {
                if (uOff + fSize > maxEnd) maxEnd = uOff + fSize;
                if (fSize >= 8) maxAlign = 8;
            }
        }

        if (keyOff < 0 || valOff < 0 || valScalarOpt is not { } valScalar || (hashOff < 0 && nextOff < 0))
            return;
        if (hashOff >= 0 && hashUnsigned && nextOff < 0)
            return;

        int entryStride = 0;
        if (layout.ClassElementSizeOffset >= 0
            && TryReadI32(reader, entriesKlass + (uint)layout.ClassElementSizeOffset, out int elemSize)
            && elemSize is >= 8 and <= 64)
        {
            entryStride = elemSize;
        }
        else if (layout.ClassInstanceSizeOffset >= 0
            && TryReadI32(reader, entryKlass + (uint)layout.ClassInstanceSizeOffset, out int instSize)
            && instSize >= Il2CppObjectHeaderBytes + 8 && instSize <= Il2CppObjectHeaderBytes + 64)
        {
            entryStride = instSize - Il2CppObjectHeaderBytes;
        }
        else if (allFieldSizesKnown && maxEnd >= 8)
        {
            entryStride = (maxEnd + maxAlign - 1) & ~(maxAlign - 1);
        }

        if (entryStride < 8 || entryStride > 64 || entryStride < maxEnd
            || keyOff + 4 > entryStride || valOff + valScalar.ByteSize > entryStride
            || (hashOff >= 0 && hashOff + 4 > entryStride)
            || (nextOff >= 0 && nextOff + 4 > entryStride))
            return;

        string effectiveBase = !string.IsNullOrEmpty(nestedMemberHint) && IsGenericContainerLeafName(fieldName)
            ? nestedMemberHint
            : fieldName;
        if (!ShouldExpandDictionary(effectiveBase, keyEnumName, clsName, parentClassName, (ulong)dictCount)
            && !ShouldExpandDictionary(fieldName, keyEnumName, clsName, parentClassName, (ulong)dictCount))
            return;

        byte[]? entriesRaw = reader.Raw(entriesPtr + ManagedArrayDataOffset, dictCount * entryStride);
        if (entriesRaw == null || entriesRaw.Length != dictCount * entryStride)
            return;

        string scoreName = !string.IsNullOrEmpty(nestedMemberHint) ? $"{nestedMemberHint}.{fieldName}" : fieldName;
        int baseRank = ScoreField(imageName, clsName, scoreName, singletonMember != null, parentClassName, isBool: false);
        var seenKeys = new HashSet<int>();
        for (int slot = 0; slot < dictCount && specs.Count < maxCount; slot++)
        {
            int slotByteOff = slot * entryStride;
            bool checkSignedHash = hashOff >= 0 && !hashUnsigned;
            if (checkSignedHash)
            {
                int hc = BinaryPrimitives.ReadInt32LittleEndian(entriesRaw.AsSpan(slotByteOff + hashOff, 4));
                if (hc < 0) continue;
            }
            if (nextOff >= 0)
            {
                int nxt = BinaryPrimitives.ReadInt32LittleEndian(entriesRaw.AsSpan(slotByteOff + nextOff, 4));
                if (nxt < -1) continue;
            }

            int keyVal = BinaryPrimitives.ReadInt32LittleEndian(entriesRaw.AsSpan(slotByteOff + keyOff, 4));
            if (!seenKeys.Add(keyVal)) continue;

            ulong entryBase = entriesPtr + ManagedArrayDataOffset + (ulong)slotByteOff;
            ulong elemAddr = entryBase + (uint)valOff;
            var binding = new UnityContainerBinding(
                UnityContainerKind.Dictionary,
                dictSlotAddr,
                dictKlass,
                entriesOff,
                countOff,
                entriesKlass,
                slot,
                entryStride,
                HashCodeOffset: hashOff,
                HashCodeIsUnsigned: hashUnsigned,
                NextOffset: nextOff,
                KeyOffset: keyOff,
                ValueOffset: valOff,
                ExpectedKey: keyVal,
                KeyEnumName: keyEnumName);
            specs.Add(new FieldSpec(
                typeSlotAddr, ownerKlass, staticDataPtr, staticSlotAddr, objPtr, objKlass, elemAddr,
                imageName, clsName, clsNs, $"{effectiveBase}[{keyVal}]", singletonMember,
                valMonoType, valScalar.TargetType, valScalar.Min, valScalar.Max, valScalar.IntOnly, baseRank,
                parentClassName, parentStaticSlotAddr, parentObjAddr,
                IncludeMemberInNestedName: !string.IsNullOrEmpty(nestedMemberHint),
                Container: binding,
                CachedPtrSlotAddress: cachedPtrSlotAddr,
                ExpectedCachedPtr: expectedCachedPtr,
                ParentCachedPtrSlotAddress: parentCachedPtrSlotAddr,
                ExpectedParentCachedPtr: expectedParentCachedPtr));
        }
    }

    static readonly string[] XLuaBridgeGameplayClassKeywords =
    [
        "player", "hero", "character", "avatar", "actor", "pawn",
        "mount", "horse", "vehicle", "pet", "companion",
        "movement", "motor", "locomotion", "control", "controller",
        "combat", "stats", "attribute", "health", "inventory", "wallet", "currency"
    ];

    static readonly string[] XLuaBridgeExcludedClassKeywords =
    [
        "ui", "view", "panel", "window", "button", "text", "label", "image", "sprite", "canvas",
        "scroll", "grid", "list", "camera", "sound", "audio", "music", "sfx", "voice",
        "input", "keyboard", "mouse", "touch", "gesture", "steam", "network", "socket", "http",
        "fog", "fsm", "tween", "quality", "setting", "config", "handle", "pool", "spawn",
        "action", "condition", "script", "event", "manager", "mgr", "util", "helper", "debug",
        "effect", "particle", "light", "shader", "material", "render", "animator", "animation",
        "scene", "tile", "map", "env", "environment", "redpoint", "splash", "mod", "bindpoint"
    ];

    static bool IsXLuaBridgeGameplayClass(string clsName, string clsNs)
    {
        if (string.IsNullOrWhiteSpace(clsName) || clsName.Length < 3 || clsName.Length > 64)
            return false;
        if (clsName.EndsWith("[]", StringComparison.Ordinal) || clsName.Contains('`'))
            return false;
        if (IsCompilerGeneratedNoise(clsName) || IsNoiseNamespace(clsNs))
            return false;
        if (clsNs.StartsWith("Unity", StringComparison.Ordinal) || clsNs.StartsWith("System", StringComparison.Ordinal)
            || clsNs.StartsWith("TMPro", StringComparison.Ordinal) || clsNs.StartsWith("DG.", StringComparison.Ordinal)
            || clsNs.StartsWith("BehaviorDesigner", StringComparison.Ordinal) || clsNs.StartsWith("Mirror", StringComparison.Ordinal)
            || clsNs.StartsWith("FOW", StringComparison.Ordinal) || clsNs.StartsWith("HutongGames", StringComparison.Ordinal)
            || clsNs.StartsWith("PathologicalGames", StringComparison.Ordinal) || clsNs.StartsWith("SuperScrollView", StringComparison.Ordinal)
            || clsNs.StartsWith("YooAsset", StringComparison.Ordinal))
            return false;

        string lower = clsName.ToLowerInvariant();
        if (InferUnityClassTopology(clsName) == "tool")
            return false;
        foreach (string bad in XLuaBridgeExcludedClassKeywords)
        {
            if (lower.Contains(bad, StringComparison.Ordinal))
                return false;
        }
        foreach (string good in XLuaBridgeGameplayClassKeywords)
        {
            if (lower.Contains(good, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    static bool TryFindIl2CppFieldByName(BoundedReader reader, Il2CppLayout layout, ulong klassPtr,
        string expectedName, bool wantStatic, out int fieldOffset, out byte typeKind)
    {
        fieldOffset = -1;
        typeKind = 0;
        ulong cur = klassPtr;
        for (int depth = 0; depth < 4 && BoundedReader.Pointer(cur); depth++)
        {
            if (TryReadFieldCount(reader, cur, layout, out int fc) && fc > 0 && fc <= 256
                && TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fBase)
                && BoundedReader.Pointer(fBase))
            {
                for (int i = 0; i < fc; i++)
                {
                    ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != cur)
                        break;
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldTypeOffset, out ulong tPtr) || !BoundedReader.Pointer(tPtr))
                        continue;
                    if (!TryReadU16(reader, tPtr + (uint)layout.TypeAttrsOffset, out ushort attrs))
                        continue;
                    bool isStatic = (attrs & FieldAttrStatic) != 0;
                    if (isStatic != wantStatic || (attrs & FieldAttrLiteral) != 0)
                        continue;
                    string? fn = ReadCString(reader,
                        TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 64);
                    if (!string.Equals(fn, expectedName, StringComparison.Ordinal))
                        continue;
                    if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int off) || off < 0 || off >= 0x4000)
                        continue;
                    if (!TryReadI8(reader, tPtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0)
                        continue;
                    fieldOffset = off;
                    typeKind = (byte)tk;
                    return true;
                }
            }
            if (layout.ClassParentOffset < 0 || !TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong parent) || parent == cur)
                break;
            cur = parent;
        }
        return false;
    }

    static void TryCollectXLuaBridgeGameplayObjects(
        BoundedReader reader,
        Il2CppLayout layout,
        ulong typeInfoTablePtr,
        List<(ulong Klass, string Name, ulong StaticData)> bridgeClasses,
        HashSet<(ulong Obj, ulong Klass)> visitedSingletons,
        List<FieldSpec> specs,
        int maxCount)
    {
        // Dynamically resolve XLua.ObjectTranslator from standard XLua static roots (zero hardcoded offsets).
        ulong translatorPtr = 0;
        foreach (var (klass, name, sd) in bridgeClasses)
        {
            if (name == "InternalGlobals"
                && TryFindIl2CppFieldByName(reader, layout, klass, "objectTranslatorPool", wantStatic: true, out int poolOff, out _)
                && TryReadU64(reader, sd + (uint)poolOff, out ulong poolInst) && BoundedReader.Pointer(poolInst)
                && TryReadU64(reader, poolInst + (uint)layout.ObjectClassOffset, out ulong poolCls) && BoundedReader.Pointer(poolCls)
                && TryFindIl2CppFieldByName(reader, layout, poolCls, "lastTranslator", wantStatic: false, out int trOff, out _)
                && TryReadU64(reader, poolInst + (uint)trOff, out ulong tr) && BoundedReader.Pointer(tr))
            {
                translatorPtr = tr;
                break;
            }
            if (name == "ObjectTranslatorPool"
                && (TryFindIl2CppFieldByName(reader, layout, klass, "instance", wantStatic: true, out int instOff, out _)
                    || TryFindIl2CppFieldByName(reader, layout, klass, "Instance", wantStatic: true, out instOff, out _))
                && TryReadU64(reader, sd + (uint)instOff, out ulong poolInst2) && BoundedReader.Pointer(poolInst2)
                && TryReadU64(reader, poolInst2 + (uint)layout.ObjectClassOffset, out ulong poolCls2) && BoundedReader.Pointer(poolCls2)
                && TryFindIl2CppFieldByName(reader, layout, poolCls2, "lastTranslator", wantStatic: false, out int trOff2, out _)
                && TryReadU64(reader, poolInst2 + (uint)trOff2, out ulong tr2) && BoundedReader.Pointer(tr2))
            {
                translatorPtr = tr2;
                break;
            }
        }
        if (!BoundedReader.Pointer(translatorPtr))
            return;

        if (!TryReadU64(reader, translatorPtr + (uint)layout.ObjectClassOffset, out ulong trKlass) || !BoundedReader.Pointer(trKlass))
            return;
        if (!TryFindIl2CppFieldByName(reader, layout, trKlass, "objects", wantStatic: false, out int objectsOff, out _))
            return;
        if (!TryReadU64(reader, translatorPtr + (uint)objectsOff, out ulong objPoolPtr) || !BoundedReader.Pointer(objPoolPtr))
            return;
        if (!TryReadU64(reader, objPoolPtr + (uint)layout.ObjectClassOffset, out ulong objPoolKlass) || !BoundedReader.Pointer(objPoolKlass))
            return;
        if (!TryFindIl2CppFieldByName(reader, layout, objPoolKlass, "list", wantStatic: false, out int listOff, out _)
            || !TryFindIl2CppFieldByName(reader, layout, objPoolKlass, "count", wantStatic: false, out int countOff, out _))
            return;

        if (!TryReadU64(reader, objPoolPtr + (uint)listOff, out ulong listArrPtr) || !BoundedReader.Pointer(listArrPtr))
            return;
        if (!TryReadI32(reader, objPoolPtr + (uint)countOff, out int poolCount) || poolCount <= 0)
            return;
        if (!TryReadU64(reader, listArrPtr + (uint)layout.ObjectClassOffset, out ulong listArrKlass) || !BoundedReader.Pointer(listArrKlass))
            return;
        if (!TryReadU64(reader, listArrPtr + ManagedArrayLengthOffset, out ulong arrLen) || arrLen == 0 || arrLen > 1_048_576)
            return;

        // Dynamically resolve XLua.ObjectPool.Slot stride and `obj` offset (default 16 / +8 on 64-bit).
        int slotStride = 16;
        if (layout.ClassElementSizeOffset >= 0
            && TryReadI32(reader, listArrKlass + (uint)layout.ClassElementSizeOffset, out int elemSz)
            && elemSz is >= 8 and <= 64)
        {
            slotStride = elemSz;
        }
        int slotObjOff = slotStride >= 16 ? slotStride - 8 : 0;
        if (layout.ClassElementClassOffset >= 0
            && TryReadU64(reader, listArrKlass + (uint)layout.ClassElementClassOffset, out ulong slotStructKlass)
            && BoundedReader.Pointer(slotStructKlass)
            && TryFindIl2CppFieldByName(reader, layout, slotStructKlass, "obj", wantStatic: false, out int rawObjOff, out _)
            && rawObjOff >= Il2CppObjectHeaderBytes && rawObjOff - Il2CppObjectHeaderBytes <= slotStride - 8)
        {
            slotObjOff = rawObjOff - Il2CppObjectHeaderBytes;
        }

        int scanN = (int)Math.Min((long)poolCount, Math.Min((long)arrLen, 131_072L));
        var klassInfoCache = new Dictionary<ulong, (string Ns, string Name, bool Eligible)>();
        var candidatesByKlass = new Dictionary<ulong, List<(int Slot, ulong ObjPtr, string Ns, string Name)>>();
        const int ChunkSlots = 4096;

        for (int start = 0; start < scanN; start += ChunkSlots)
        {
            int take = Math.Min(ChunkSlots, scanN - start);
            byte[]? buf = reader.Raw(listArrPtr + ManagedArrayDataOffset + (ulong)start * (ulong)slotStride, take * slotStride);
            if (buf == null) continue;

            for (int j = 0; j < take; j++)
            {
                ulong objPtr = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(j * slotStride + slotObjOff, 8));
                if (!BoundedReader.Pointer(objPtr)) continue;
                if (!TryReadU64(reader, objPtr + (uint)layout.ObjectClassOffset, out ulong objKlass)
                    || !BoundedReader.Pointer(objKlass))
                    continue;

                if (!klassInfoCache.TryGetValue(objKlass, out var info))
                {
                    string cName = ReadCString(reader,
                        TryReadU64(reader, objKlass + (uint)layout.ClassNameOffset, out ulong cn) ? cn : 0, 128) ?? "";
                    string cNs = ReadCString(reader,
                        TryReadU64(reader, objKlass + (uint)layout.ClassNamespaceOffset, out ulong cns) ? cns : 0, 128) ?? "";
                    info = (cNs, cName, IsXLuaBridgeGameplayClass(cName, cNs));
                    klassInfoCache[objKlass] = info;
                }
                if (!info.Eligible) continue;

                if (!candidatesByKlass.TryGetValue(objKlass, out var bucket))
                    candidatesByKlass[objKlass] = bucket = [];
                if (bucket.Count <= 4)
                    bucket.Add((start + j, objPtr, info.Ns, info.Name));
            }
        }

        byte[] listArrBytes = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(listArrBytes, listArrPtr);
        var poolListGuard = new Godot4MemoryGuard(objPoolPtr + (uint)listOff, listArrBytes);

        // Only surface low-multiplicity live gameplay controllers (1..4 instances) so bulk NPC/mob pools stay noise-free.
        foreach (var (objKlass, bucket) in candidatesByKlass.OrderBy(static kv => kv.Value[0].Name, StringComparer.OrdinalIgnoreCase))
        {
            if (bucket.Count is 0 or > 4 || specs.Count >= maxCount)
                continue;

            int liveIndex = 0;
            foreach (var (slot, objPtr, cNs, cName) in bucket)
            {
                if (specs.Count >= maxCount) break;
                if (!TryCheckUnityObjectLiveness(reader, layout, objPtr, objKlass, out ulong cachedPtrSlot, out ulong liveNativePtr))
                    continue;
                if (!visitedSingletons.Add((objPtr, objKlass)))
                    continue;

                ulong slotObjAddr = listArrPtr + ManagedArrayDataOffset + (ulong)slot * (ulong)slotStride + (ulong)slotObjOff;
                string memberLabel = bucket.Count == 1 ? "live" : $"live{liveIndex}";
                liveIndex++;

                CollectSingletonInstanceFields(
                    reader, layout, typeInfoTablePtr, "Assembly-CSharp.dll", "", cNs, memberLabel,
                    typeSlotAddr: 0, staticDataPtr: 0, staticSlotAddr: slotObjAddr,
                    objPtr: objPtr, objKlass: objKlass, specs: specs, maxCount: maxCount,
                    cachedPtrSlotAddr: cachedPtrSlot, expectedCachedPtr: liveNativePtr,
                    extraChainGuards: [poolListGuard]);
            }
        }
    }

    static bool IsAssignableOrSameClass(BoundedReader reader, Il2CppLayout layout, ulong actualKlass, ulong holderKlass, ulong fieldKlass)
    {
        if (actualKlass == holderKlass || (fieldKlass != 0 && actualKlass == fieldKlass))
            return true;

        ulong cur = actualKlass;
        for (int i = 0; i < 4 && layout.ClassParentOffset >= 0 && BoundedReader.Pointer(cur); i++)
        {
            if (!TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong parent) || parent == cur)
                break;
            if (parent == holderKlass || (fieldKlass != 0 && parent == fieldKlass))
                return true;
            cur = parent;
        }

        string? name = ReadCString(reader, TryReadU64(reader, actualKlass + (uint)layout.ClassNameOffset, out ulong np) ? np : 0, 96);
        string ns = ReadCString(reader, TryReadU64(reader, actualKlass + (uint)layout.ClassNamespaceOffset, out ulong nsp) ? nsp : 0, 96) ?? "";
        return !string.IsNullOrWhiteSpace(name) && !IsNoiseNamespace(ns);
    }

    static bool TryReadFieldCount(BoundedReader reader, ulong klassPtr, Il2CppLayout layout, out int fieldCount)
    {
        if (layout.FieldCountIsU16)
        {
            if (TryReadU16(reader, klassPtr + (uint)layout.ClassFieldCountOffset, out ushort u16))
            {
                fieldCount = u16;
                return true;
            }
            fieldCount = 0;
            return false;
        }
        return TryReadI32(reader, klassPtr + (uint)layout.ClassFieldCountOffset, out fieldCount);
    }

    static bool InheritsFromIl2CppUnityObject(BoundedReader reader, Il2CppLayout layout, ulong klassPtr)
    {
        if (layout.ClassParentOffset < 0) return false;
        ulong cur = klassPtr;
        for (int depth = 0; depth < 8 && BoundedReader.Pointer(cur); depth++)
        {
            string? cName = ReadCString(reader,
                TryReadU64(reader, cur + (uint)layout.ClassNameOffset, out ulong cnPtr) ? cnPtr : 0, 64);
            string cNs = ReadCString(reader,
                TryReadU64(reader, cur + (uint)layout.ClassNamespaceOffset, out ulong cnsPtr) ? cnsPtr : 0, 64) ?? "";
            if (string.Equals(cName, "Object", StringComparison.Ordinal)
                && string.Equals(cNs, "UnityEngine", StringComparison.Ordinal))
                return true;
            if (!TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong parent) || parent == cur)
                break;
            cur = parent;
        }
        return false;
    }

    static int FindIl2CppInstanceFieldOffsetByName(BoundedReader reader, Il2CppLayout layout, ulong klassPtr, string targetName)
    {
        ulong cur = klassPtr;
        for (int depth = 0; depth < 8 && BoundedReader.Pointer(cur); depth++)
        {
            if (TryReadFieldCount(reader, cur, layout, out int fCount)
                && fCount > 0 && fCount <= 1024
                && TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fBase)
                && BoundedReader.Pointer(fBase))
            {
                for (int i = 0; i < fCount; i++)
                {
                    ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != cur)
                        break;
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldTypeOffset, out ulong typePtr) || !BoundedReader.Pointer(typePtr))
                        continue;
                    if (!TryReadU16(reader, typePtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                        || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0)
                        continue;
                    string? fn = ReadCString(reader,
                        TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 64);
                    if (!string.Equals(fn, targetName, StringComparison.Ordinal))
                        continue;
                    if (TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff)
                        && fOff >= Il2CppObjectHeaderBytes && fOff < 0x100)
                        return fOff;
                }
            }
            if (layout.ClassParentOffset < 0 || !TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong parent) || parent == cur)
                break;
            cur = parent;
        }
        return -1;
    }

    static bool TryCheckUnityObjectLiveness(
        BoundedReader reader, Il2CppLayout layout, ulong objPtr, ulong objKlass,
        out ulong cachedPtrSlotAddr, out ulong liveNativePtr)
    {
        cachedPtrSlotAddr = 0;
        liveNativePtr = 0;
        if (!InheritsFromIl2CppUnityObject(reader, layout, objKlass))
            return true;
        int off = FindIl2CppInstanceFieldOffsetByName(reader, layout, objKlass, "m_CachedPtr");
        if (off < Il2CppObjectHeaderBytes)
            off = Il2CppObjectHeaderBytes; // UnityEngine.Object.m_CachedPtr immediately follows 16-byte Il2CppObject header on x64.
        ulong slotAddr = objPtr + (uint)off;
        if (!TryReadU64(reader, slotAddr, out ulong nativePtr) || !BoundedReader.Pointer(nativePtr))
            return false;
        cachedPtrSlotAddr = slotAddr;
        liveNativePtr = nativePtr;
        return true;
    }

    static FieldSpec BuildSpec(
        ulong typeSlotAddr, ulong klassPtr, ulong staticDataPtr, ulong staticSlotAddr, ulong objPtr, ulong objKlass, ulong fieldAddr,
        string imageName, string clsName, string clsNs, string fieldName, string? singletonMember,
        byte valueType, (string TargetType, double Min, double Max, bool IntOnly) scalar,
        string? parentClassName = null, ulong parentStaticSlotAddr = 0, ulong parentObjAddr = 0,
        ulong cachedPtrSlotAddr = 0, ulong expectedCachedPtr = 0,
        ulong parentCachedPtrSlotAddr = 0, ulong expectedParentCachedPtr = 0,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards = null,
        UnityObscuredCodec.ObscuredBinding? obscured = null)
    {
        int rank = ScoreField(imageName, clsName, fieldName, singletonMember != null, parentClassName,
            isBool: scalar.TargetType == "Bool");
        return new FieldSpec(
            typeSlotAddr, klassPtr, staticDataPtr, staticSlotAddr, objPtr, objKlass, fieldAddr,
            imageName, clsName, clsNs, fieldName, singletonMember,
            valueType, scalar.TargetType, scalar.Min, scalar.Max, scalar.IntOnly, rank,
            parentClassName, parentStaticSlotAddr, parentObjAddr,
            CachedPtrSlotAddress: cachedPtrSlotAddr,
            ExpectedCachedPtr: expectedCachedPtr,
            ParentCachedPtrSlotAddress: parentCachedPtrSlotAddr,
            ExpectedParentCachedPtr: expectedParentCachedPtr,
            ExtraChainGuards: extraChainGuards,
            Obscured: obscured);
    }

    #region IL2CPP PE Thunk Decoders

    static ulong DecodeAssembliesVectorVa(BoundedReader reader, ModuleInfo mod, ulong va)
    {
        va = FollowJumpIfPresent(reader, va, out byte[]? code, 96);
        if (code == null) return 0;

        ulong direct = DecodeRipLeaOrMovInModule(va, code, mod);
        if (direct != 0) return direct;

        for (int i = 0; i <= code.Length - 5; i++)
        {
            if (code[i] != 0xE8) continue;
            int rel = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 1, 4));
            ulong callee = (ulong)((long)va + i + 5 + rel);
            if (!InModule(mod, callee)) continue;
            callee = FollowJumpIfPresent(reader, callee, out byte[]? calleeCode, 48);
            if (calleeCode == null) continue;
            ulong found = DecodeRipLeaOrMovInModule(callee, calleeCode, mod);
            if (found != 0) return found;
        }
        return 0;
    }

    static int DecodeImageTypeCountOffset(BoundedReader reader, ModuleInfo mod, ulong va)
    {
        int direct = DecodeSimpleRegLoad32(reader, va, 32);
        if (direct >= 0) return direct;

        va = FollowJumpIfPresent(reader, va, out byte[]? code, 48);
        if (code == null) return -1;
        for (int i = 0; i <= code.Length - 5; i++)
        {
            if (code[i] != 0xE8) continue;
            int rel = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 1, 4));
            ulong callee = (ulong)((long)va + i + 5 + rel);
            if (!InModule(mod, callee)) continue;
            int nested = DecodeSimpleRegLoad32(reader, callee, 24);
            if (nested >= 0) return nested;
        }
        return -1;
    }

    static void DecodeImageGetClassLayout(
        BoundedReader reader, ModuleInfo mod, ulong va,
        out int imageMetaHandleOffset, out bool imageMetaHandleIsPointer, out ulong typeInfoTableSlotVa)
    {
        imageMetaHandleOffset = -1;
        imageMetaHandleIsPointer = true;
        typeInfoTableSlotVa = 0;

        var queue = new Queue<(ulong Addr, int Depth)>();
        var visited = new HashSet<ulong>();
        queue.Enqueue((va, 0));

        while (queue.Count > 0 && visited.Count < 128)
        {
            var (curRaw, depth) = queue.Dequeue();
            if (visited.Contains(curRaw)) continue;
            ulong cur = FollowJumpIfPresent(reader, curRaw, out byte[]? code, 128);
            if (code == null || !visited.Add(cur)) continue;
            visited.Add(curRaw);

            int scanLen = FindFunctionScanLimit(code);

            if (imageMetaHandleOffset < 0)
            {
                if (TryDecodeImageMetaHandle(code, scanLen, out int off, out bool isPtr))
                {
                    imageMetaHandleOffset = off;
                    imageMetaHandleIsPointer = isPtr;
                }
            }

            if (typeInfoTableSlotVa == 0)
                typeInfoTableSlotVa = TryDecodeIndexedPtrTableSlot(cur, code, scanLen, mod);

            if (imageMetaHandleOffset >= 0 && typeInfoTableSlotVa != 0)
                return;

            if (depth >= 4) continue;
            for (int i = 0; i <= scanLen - 5; i++)
            {
                if (code[i] is not (0xE8 or 0xE9)) continue;
                int rel = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 1, 4));
                ulong target = (ulong)((long)cur + i + 5 + rel);
                if (InModule(mod, target) && !visited.Contains(target))
                    queue.Enqueue((target, depth + 1));
            }
        }
    }

    static int FindFunctionScanLimit(byte[] code)
    {
        for (int i = 2; i < code.Length; i++)
        {
            if (code[i] == 0xCC && code[i - 1] == 0xCC && code[i - 2] == 0xCC)
                return i - 2;
        }
        return code.Length;
    }

    static bool TryDecodeImageMetaHandle(byte[] code, int scanLen, out int offset, out bool isPointer)
    {
        offset = -1;
        isPointer = true;
        int limit = Math.Min(scanLen, 24);
        if (limit < 4) return false;

        for (int i = 0; i <= limit - 4; i++)
        {
            if (i > 0 && code[i] == 0xC3) break;

            // Pattern 1 (IL2CPP v27/v29/v31): mov r64, [rcx + off] followed by metadata handle dereference
            if ((code[i] & 0xFB) == 0x48 && code[i + 1] == 0x8B && (code[i + 2] & 0xC7) is 0x41 or 0x81)
            {
                bool disp32 = (code[i + 2] & 0xC0) == 0x80;
                if (disp32 && i + 7 > scanLen) continue;
                int disp = disp32
                    ? BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 3, 4))
                    : (sbyte)code[i + 3];
                if (disp is >= 0x10 and <= 0x120)
                {
                    offset = disp;
                    isPointer = true;
                    return true;
                }
            }

            // Pattern 2 (older IL2CPP v24 inline int32 typeStart): mov r32, [rcx + off]
            if ((code[i] == 0x8B && (code[i + 1] & 0xC7) is 0x41 or 0x81)
                || ((code[i] & 0xF0) == 0x40 && (code[i] & 0x08) == 0 && code[i + 1] == 0x8B && (code[i + 2] & 0xC7) is 0x41 or 0x81))
            {
                bool rex = (code[i] & 0xF0) == 0x40;
                byte modrm = code[i + (rex ? 2 : 1)];
                int idx = i + (rex ? 3 : 2);
                bool disp32 = (modrm & 0xC0) == 0x80;
                if (disp32 && idx + 4 > scanLen) continue;
                int disp = disp32
                    ? BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(idx, 4))
                    : (sbyte)code[idx];
                if (disp is >= 0x10 and <= 0x120)
                {
                    offset = disp;
                    isPointer = false;
                    return true;
                }
            }
        }
        return false;
    }

    internal static ulong TryDecodeIndexedPtrTableSlot(ulong codeVa, byte[] code, int scanLen, ModuleInfo mod)
    {
        // Match mov r64, [rip + disp32] followed closely by scaled *8 indexing:
        // - Direct SIB scale==3: [base + idx*8] (cmp/mov/lea)
        // - Pre-scaled index (MSVC Unity 2022.3/6): lea rScaled, [idx*8 + 0] / shl rScaled, 3 followed by
        //   mov rTable, [rip + disp32] and [rScaled + rTable] / [rTable + rScaled] (SIB scale==0).
        for (int i = 0; i <= scanLen - 11; i++)
        {
            if ((code[i] & 0xFB) != 0x48 || code[i + 1] != 0x8B || (code[i + 2] & 0xC7) != 0x05)
                continue;
            int reg = ((code[i] & 0x04) != 0 ? 8 : 0) | ((code[i + 2] >> 3) & 7);
            int disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 3, 4));
            ulong slotVa = (ulong)((long)codeVa + i + 7 + disp);
            if (!InModule(mod, slotVa)) continue;

            int preScaledReg = -1;
            int preStart = Math.Max(0, i - 16);
            for (int k = preStart; k <= i - 4; k++)
            {
                if ((code[k] & 0xF8) == 0x48 && code[k + 1] == 0x8D && (code[k + 2] & 0xC7) == 0x04
                    && (code[k + 3] & 0xC7) == 0xC5 && k + 8 <= i)
                {
                    preScaledReg = ((code[k] & 0x04) != 0 ? 8 : 0) | ((code[k + 2] >> 3) & 7);
                }
                else if ((code[k] & 0xF8) == 0x48 && code[k + 1] == 0xC1 && (code[k + 2] & 0xF8) == 0xE0
                    && code[k + 3] == 0x03)
                {
                    preScaledReg = ((code[k] & 0x01) != 0 ? 8 : 0) | (code[k + 2] & 7);
                }
            }

            for (int j = i + 7; j <= Math.Min(scanLen - 4, i + 48); j++)
            {
                // Look for REX.W (48/49/4A/4B/4C/4D/4E/4F) opcode ModRM(SIB base==4) SIB
                if ((code[j] & 0xF0) != 0x40) continue;
                int op = code[j + 1];
                if (op is not (0x83 or 0x8B or 0x8D or 0x39 or 0x3B)) continue;
                byte modrm = code[j + 2];
                if ((modrm & 0xC7) != 0x04) continue; // [base + index*scale]
                byte sib = code[j + 3];
                int sibScale = sib >> 6;
                int sibBase = ((code[j] & 0x01) != 0 ? 8 : 0) | (sib & 7);
                int sibIndex = ((code[j] & 0x02) != 0 ? 8 : 0) | ((sib >> 3) & 7);
                if (sibScale == 3 && sibBase == reg)
                    return slotVa;
                if (sibScale == 0 && preScaledReg >= 0
                    && ((sibBase == reg && sibIndex == preScaledReg) || (sibBase == preScaledReg && sibIndex == reg)))
                    return slotVa;
            }
        }
        return 0;
    }

    static void DecodeClassFieldsOffsets(
        BoundedReader reader, ulong va,
        out int fieldsOff, out int fieldCountOff, out bool fieldCountIsU16, out int fieldStride)
    {
        fieldsOff = -1;
        fieldCountOff = -1;
        fieldCountIsU16 = true;
        fieldStride = 0;
        va = FollowJumpIfPresent(reader, va, out byte[]? code, 192);
        if (code == null) return;

        int scanLen = FindFunctionScanLimit(code);
        for (int i = 0; i <= scanLen - 4; i++)
        {
            if (fieldsOff < 0 && (code[i] & 0xF8) == 0x48 && code[i + 1] == 0x8B)
            {
                byte modrm = code[i + 2];
                if ((modrm & 0xC0) == 0x80 && (modrm & 0x07) != 4 && i + 7 <= scanLen)
                {
                    int disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 3, 4));
                    if (disp is >= 0x30 and <= 0x280)
                        fieldsOff = disp;
                }
                else if ((modrm & 0xC0) == 0x40 && (modrm & 0x07) != 4 && i + 4 <= scanLen)
                {
                    int disp = (sbyte)code[i + 3];
                    if (disp is >= 0x30 and <= 0x7F)
                        fieldsOff = disp;
                }
            }
            if (fieldCountOff < 0 && i + 7 <= scanLen && code[i] == 0x0F && code[i + 1] == 0xB7
                && (code[i + 2] & 0xC0) == 0x80 && (code[i + 2] & 0x07) != 4)
            {
                int disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 3, 4));
                if (disp is >= 0x40 and <= 0x280)
                {
                    fieldCountOff = disp;
                    fieldCountIsU16 = true;
                }
            }
            if (fieldCountOff < 0 && i + 7 <= scanLen && code[i] == 0x66 && code[i + 1] == 0x83
                && (code[i + 2] & 0xF8) == 0xB8 && (code[i + 2] & 0x07) != 4)
            {
                int disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 3, 4));
                if (disp is >= 0x40 and <= 0x280)
                {
                    fieldCountOff = disp;
                    fieldCountIsU16 = true;
                }
            }
            if (fieldCountOff < 0 && i + 8 <= scanLen && code[i] == 0x66 && (code[i + 1] & 0xF0) == 0x40
                && code[i + 2] == 0x83 && (code[i + 3] & 0xF8) == 0xB8 && (code[i + 3] & 0x07) != 4)
            {
                int disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 4, 4));
                if (disp is >= 0x40 and <= 0x280)
                {
                    fieldCountOff = disp;
                    fieldCountIsU16 = true;
                }
            }
            if (fieldCountOff < 0 && i + 6 <= scanLen && code[i] == 0x8B && (code[i + 1] & 0xC0) == 0x80 && (code[i + 1] & 0x07) != 4)
            {
                int disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 2, 4));
                if (disp is >= 0x40 and <= 0x280)
                {
                    fieldCountOff = disp;
                    fieldCountIsU16 = false;
                }
            }
            if (fieldStride == 0 && i + 4 <= scanLen && (code[i] & 0xFA) == 0x48 && code[i + 1] == 0xC1
                && (code[i + 2] & 0xF8) == 0xE0 && (code[i + 2] & 0x07) != 4)
            {
                int shift = code[i + 3] & 0x1F;
                if (shift is >= 4 and <= 6)
                    fieldStride = 1 << shift;
            }
            if (fieldStride == 0 && i + 4 <= scanLen && (code[i] & 0xFA) == 0x48 && code[i + 1] == 0x83
                && (code[i + 2] & 0xF8) == 0xC0 && (code[i + 2] & 0x07) != 4)
            {
                int step = code[i + 3];
                if (step is 16 or 24 or 32 or 40 or 48 or 64)
                    fieldStride = step;
            }
        }
    }

    static ulong DecodeRipLeaOrMovInModule(ulong codeVa, byte[] code, ModuleInfo mod)
    {
        int scanLen = FindFunctionScanLimit(code);
        ulong first = 0;
        ulong minPaired = 0;
        var seen = new List<ulong>(4);
        for (int i = 0; i <= scanLen - 7; i++)
        {
            // Match `lea r64, [rip+disp32]` (8D), `mov r64, [rip+disp32]` (8B), or `sub r64, [rip+disp32]` (2B).
            // Unity 6.3+ MSVC emits `mov rax,[s_Assemblies.end]; sub rax,[s_Assemblies.begin]; ...; mov rax,[s_Assemblies.begin]; ret`,
            // so when an adjacent (begin, begin+8) pair appears before `ret`, `begin` (the lower VA) is the true vector base!
            if ((code[i] & 0xFB) == 0x48 && code[i + 1] is 0x8D or 0x8B or 0x2B && (code[i + 2] & 0xC7) == 0x05)
            {
                int disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 3, 4));
                ulong va = (ulong)((long)codeVa + i + 7 + disp);
                if (!InModule(mod, va)) continue;
                if (first == 0 && code[i + 1] != 0x2B) first = va;
                foreach (ulong prev in seen)
                {
                    if (prev + 8 == va) { minPaired = prev; break; }
                    if (va + 8 == prev) { minPaired = va; break; }
                }
                if (minPaired != 0)
                    return minPaired;
                seen.Add(va);
            }
        }
        return first;
    }

    static bool InModule(ModuleInfo mod, ulong va) =>
        va >= mod.Address && va < mod.Address + (ulong)mod.Length;

    #endregion
}
