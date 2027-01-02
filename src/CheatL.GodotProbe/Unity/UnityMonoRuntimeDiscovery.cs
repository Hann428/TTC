using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using CheatL.Core;
using CheatL.Core.SaveFiles;

namespace CheatL.GodotProbe.Unity;

/// <summary>
/// Read-only external Mono runtime walker for Unity 64-bit processes.
/// Dynamically decodes struct offsets from loaded mono*.dll PE export thunks (zero injection,
/// zero hardcoded offsets, zero game-specific names) and surfaces guarded static &amp; singleton scalars.
/// </summary>
internal static partial class UnityMonoRuntimeDiscovery
{
    internal const ushort FieldAttrStatic = 0x0010;
    internal const ushort FieldAttrInitOnly = 0x0020;
    internal const ushort FieldAttrLiteral = 0x0040;

    internal const byte MonoTypeBoolean = 0x02;
    internal const byte MonoTypeI4 = 0x08;
    internal const byte MonoTypeU4 = 0x09;
    internal const byte MonoTypeI8 = 0x0A;
    internal const byte MonoTypeU8 = 0x0B;
    internal const byte MonoTypeR4 = 0x0C;
    internal const byte MonoTypeR8 = 0x0D;
    internal const byte MonoTypeClass = 0x12;
    internal const byte MonoTypeGenericInst = 0x15;
    internal const byte MonoTypeSzArray = 0x1D;
    internal const int ManagedArrayLengthOffset = 0x18;
    internal const int ManagedArrayDataOffset = 0x20;

    const int MonoObjectHeaderBytes = 16;

    internal static readonly string[] MonoRuntimeModules =
    [
        "mono-2.0-bdwgc.dll", "mono-2.0.dll", "mono.dll", "mono-2.0-boehm.dll", "mono-2.0-sgen.dll"
    ];

    static readonly string[] FrameworkAssemblyPrefixes =
    [
        "mscorlib", "System", "Mono.", "netstandard", "Microsoft.", "Windows.",
        "UnityEngine", "Unity.", "TMPro", "Newtonsoft", "Rewired", "FMOD",
        "Spine", "DOTween", "Cinemachine", "Steamworks", "AstarPathfindingProject",
        "com.", "Sirenix", "I18N", "Accessibility",
        "Ionic.Zip", "FullSerializer", "LeanTween", "TwitchLib", "Photon",
        "MeshBaker", "DinoFracture", "Obi.", "TND.Upscaling", "Fluid.BehaviorTree"
    ];

    static readonly string[] PriorityStatKeywords =
    [
        "hp", "health", "life", "maxhp", "max_hp", "maxhealth", "hpleft", "hearts", "heart",
        "gold", "coin", "money", "cash", "bank", "deposit", "savings", "balance", "silver", "kudosh", "shares", "gem", "gems", "currency", "crystal", "resource",
        "evopoints", "evolutionpoints", "dnapoints", "dna", "points", "mutation", "cure", "infect", "severity", "lethal",
        "research", "budget", "fund", "funds", "credit", "credits", "token", "tokens", "reiki", "spirit",
        "soulstone", "mithril", "essence", "shard", "reroll", "banish", "seal", "skillpoint", "luck", "dice", "card", "cards",
        "wood", "stone", "mineral", "oxygen", "food", "iron", "coal", "population", "soldier", "soldiers", "military", "inhabitant", "prosperity", "water", "oil", "fuel", "manpower",
        "happy", "happiness", "morale", "prestige", "reputation", "satisfaction", "loyalty", "culture", "stability", "complain", "tax",
        "mana", "mp", "stamina", "energy", "shield", "armor", "armored", "protection", "defence", "defense",
        "damage", "attack", "atk", "power", "crit", "speed", "movespeed", "jump", "dash",
        "ammo", "bullet", "clip", "reload", "cooldown", "weapon", "heal", "sprint", "pickup", "collection",
        "stat", "endurance", "strength", "dexterity", "intelligence", "leadership", "godmode", "onehit",
        "score", "highscore", "timelimit", "exp", "xp", "level", "lv", "wave",
        "will", "willpower", "moves", "move", "movesleft", "steps", "step", "stepsleft",
        "turns", "turn", "turnsleft", "actionpoints", "ap", "key", "keys", "keymaster"
    ];

    static readonly HashSet<string> VisualAudioNoiseTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "light", "lights", "intensity", "sfx", "bgm", "sound", "sounds", "audio", "music",
        "pitch", "mute", "muted", "deadsound", "vfx", "efx",
        "vignette", "chromatic", "abberaion", "aberration", "blur", "color", "filter",
        "cursor", "tooltip", "particle", "particles", "shader", "sprite", "sprites",
        "prefab", "animator", "animation", "animations", "texture", "material", "shadow",
        "hud", "gizmo", "renderer", "font", "icon", "volume", "shake", "graphics", "pp"
    };

    static readonly string[] NoiseNamespacePrefixes =
    [
        "System", "Microsoft", "Mono", "UnityEngine", "Unity", "TMPro",
        "DG.Tweening", "Cinemachine", "Spine", "FMOD", "Steamworks", "Newtonsoft",
        "HutongGames", "Mirror", "Telepathy", "kcp2k", "Cysharp", "UniTask",
        "XLua", "ToLua", "SLua", "FogOfWar"
    ];

    internal sealed record MonoLayout(
        ulong ModuleBase,
        uint ModuleSize,
        ulong RootDomainSlotVa,
        ulong LoadedAssembliesSlotVa,
        int DomainAssembliesOffset,
        int DomainIdOffset,
        int AssemblyImageOffset,
        int ImageNameOffset,
        int ImageClassCacheOffset,
        int ClassNextCacheOffset,
        int ClassNameOffset,
        int ClassNamespaceOffset,
        int ClassParentOffset,
        int ClassBitfieldsOffset,
        uint EnumBitMask,
        int ClassKindOffset,
        int ClassFieldsOffset,
        int ClassFieldCountOffset,
        int ClassGenericClassOffset,
        int ClassRuntimeInfoOffset,
        int ClassVTableSizeOffset,
        int FieldStructSize,
        int FieldNameOffset,
        int FieldParentOffset,
        int FieldOffsetOffset,
        int TypeAttrsOffset,
        int TypeKindOffset,
        int TypeDataOffset,
        int VTableFlagsOffset,
        byte VTableInitializedMask,
        int VTableArrayOffset,
        ulong GcHandlesArrayVa = 0,
        int GcHandleStride = 0,
        int GcHandleTableCount = 0,
        int GcHandleBitmapOffset = 0,
        int GcHandleEntriesOffset = 8,
        int GcHandleSizeOffset = 16,
        int GcHandleTypeOffset = 20,
        int ClassElementClassOffset = -1,
        int ClassInstanceSizeOffset = -1);

    internal sealed record FieldSpec(
        ulong ClassAddress,
        ulong VTableAddress,
        ulong StaticSlotAddress,
        ulong ObjectAddress,
        ulong ObjectVTableAddress,
        ulong FieldAddress,
        string ImageName,
        string ClassName,
        string Namespace,
        string FieldName,
        string? SingletonMemberName,
        byte MonoType,
        string TargetType,
        double Minimum,
        double Maximum,
        bool IntegerOnly,
        int EvidenceRank,
        string? ParentClassName = null,
        ulong ParentStaticSlotAddress = 0,
        ulong ParentObjectAddress = 0,
        bool IncludeMemberInNestedName = false,
        bool IsHeapInstance = false,
        int NativeCachedPtrOffset = 0,
        ulong NativeCachedPtr = 0,
        ulong ArraySlotAddress = 0,
        ulong ArrayAddress = 0,
        ulong ArrayVTableAddress = 0,
        ulong ArrayLength = 0,
        string? ArrayElementKey = null,
        UnityContainerBinding? Container = null,
        ulong GcHandleSlotAddress = 0,
        ulong GcHandleExpectedRaw = 0,
        IReadOnlyList<Godot4MemoryGuard>? ExtraChainGuards = null,
        ulong CompanionFieldAddress = 0,
        byte CompanionMonoType = 0,
        UnityObscuredCodec.ObscuredBinding? Obscured = null,
        MonoDotsBinding? DotsBinding = null,
        bool IsLocalPlayerEntity = false);

    internal sealed record DiscoveryResult(
        MonoLayout? Layout,
        IReadOnlyList<FieldSpec> Specs,
        IReadOnlyList<Godot4TrialTarget> Targets,
        string Summary,
        IReadOnlyList<ulong>? WatchedNullSingletonSlots = null,
        IReadOnlyList<(ulong CountAddress, int Count)>? WatchedContainerCounts = null,
        IReadOnlyList<FieldSpec>? DormantZeroSpecs = null,
        IReadOnlyList<MonoInventoryItemSpec>? InventorySpecs = null,
        IReadOnlyList<Godot4TrialTarget>? InventoryTargets = null,
        IReadOnlyList<UnitySelectionTracker.WatchedSelectionSlot>? SelectionSlots = null);

    internal static ModuleInfo? FindMonoModule(IMemorySource source)
    {
        foreach (string name in MonoRuntimeModules)
        {
            var mod = source.Modules.FirstOrDefault(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (mod != null && mod.Length > 0x400 && BoundedReader.Pointer(mod.Address))
                return mod;
        }
        return null;
    }

    internal static MonoLayout? TryDecodeLayout(BoundedReader reader, ModuleInfo mono)
    {
        var exports = ReadPeExports(reader, mono);
        if (exports == null || exports.Count == 0)
            return null;

        ulong rootDomainSlot = exports.TryGetValue("mono_get_root_domain", out uint rvaRoot)
            ? DecodeRipLoadSlotVa(reader, mono.Address + rvaRoot, 24)
            : 0;
        ulong loadedAssembliesSlot = exports.TryGetValue("mono_assembly_foreach", out uint rvaAsmEach)
            ? DecodeAssemblyForeachSlotVa(reader, mono.Address + rvaAsmEach)
            : 0;
        int domainAssembliesOff = exports.TryGetValue("mono_domain_assembly_foreach", out uint rvaDomAsm)
            ? DecodeDomainAssembliesOffset(reader, mono.Address + rvaDomAsm)
            : -1;
        if (rootDomainSlot == 0 && loadedAssembliesSlot == 0)
            return null;
        if (domainAssembliesOff < 0 && loadedAssembliesSlot == 0)
            return null;

        int domainIdOff = exports.TryGetValue("mono_domain_get_id", out uint rvaDomId)
            ? DecodeSimpleRegLoad32(reader, mono.Address + rvaDomId, 16)
            : -1;
        int asmImageOff = exports.TryGetValue("mono_assembly_get_image", out uint rvaAsmImg)
            ? DecodeSimpleRegLoad64(reader, mono.Address + rvaAsmImg, 16)
            : -1;
        int imgNameOff = exports.TryGetValue("mono_image_get_name", out uint rvaImgName)
            ? DecodeSimpleRegLoad64(reader, mono.Address + rvaImgName, 16)
            : -1;
        int clsNameOff = exports.TryGetValue("mono_class_get_name", out uint rvaClsName)
            ? DecodeSimpleRegLoad64(reader, mono.Address + rvaClsName, 16)
            : -1;
        int clsNsOff = exports.TryGetValue("mono_class_get_namespace", out uint rvaClsNs)
            ? DecodeSimpleRegLoad64(reader, mono.Address + rvaClsNs, 16)
            : -1;
        int clsParentOff = exports.TryGetValue("mono_class_get_parent", out uint rvaClsParent)
            ? DecodeSimpleRegLoad64(reader, mono.Address + rvaClsParent, 16)
            : -1;

        int clsFieldCountOff = -1;
        int clsKindOff = -1;
        int clsGClassOff = -1;
        if (exports.TryGetValue("mono_class_num_fields", out uint rvaNumFields))
            DecodeNumFieldsOffsets(reader, mono.Address + rvaNumFields, out clsKindOff, out clsGClassOff, out clsFieldCountOff);

        int clsFieldsOff = -1;
        int fieldStride = 0;
        if (exports.TryGetValue("mono_class_get_fields", out uint rvaGetFields))
            DecodeGetFieldsOffsets(reader, mono.Address + rvaGetFields, out clsFieldsOff, out fieldStride);

        (int clsBitfieldsOff, int enumShift) = exports.TryGetValue("mono_class_is_enum", out uint rvaIsEnum)
            ? DecodeFlagShift(reader, mono.Address + rvaIsEnum)
            : (-1, -1);

        int clsRuntimeInfoOff = exports.TryGetValue("mono_class_vtable", out uint rvaClsVtable)
            ? DecodeClassRuntimeInfoOffset(reader, mono.Address + rvaClsVtable)
            : -1;

        int vtableFlagsOff = -1;
        byte vtableInitMask = 0;
        int clsVTableSizeOff = -1;
        int vtableArrayOff = -1;
        if (exports.TryGetValue("mono_vtable_get_static_field_data", out uint rvaStaticData))
            DecodeVTableStaticData(reader, mono.Address + rvaStaticData,
                out vtableFlagsOff, out vtableInitMask, out clsVTableSizeOff, out vtableArrayOff);

        int fieldNameOff = exports.TryGetValue("mono_field_get_name", out uint rvaFldName)
            ? DecodeSimpleRegLoad64(reader, mono.Address + rvaFldName, 16)
            : -1;
        int fieldParentOff = exports.TryGetValue("mono_field_get_parent", out uint rvaFldParent)
            ? DecodeSimpleRegLoad64(reader, mono.Address + rvaFldParent, 16)
            : -1;
        int fieldOffOff = exports.TryGetValue("mono_field_get_offset", out uint rvaFldOff)
            ? DecodeFieldOffsetOffset(reader, mono.Address + rvaFldOff)
            : -1;
        int typeAttrsOff = exports.TryGetValue("mono_type_get_attrs", out uint rvaTypeAttrs)
            ? DecodeSimpleRegLoadU16(reader, mono.Address + rvaTypeAttrs, 16)
            : -1;
        int typeKindOff = exports.TryGetValue("mono_type_get_type", out uint rvaTypeKind)
            ? DecodeSimpleRegLoadI8(reader, mono.Address + rvaTypeKind, 16)
            : -1;
        int typeDataOff = exports.TryGetValue("mono_type_get_class", out uint rvaTypeClass)
            ? DecodeSimpleRegLoad64(reader, mono.Address + rvaTypeClass, 16)
            : -1;

        int imgClassCacheOff = -1;
        int clsNextCacheOff = -1;
        if (exports.TryGetValue("mono_image_init", out uint rvaImgInit))
            DecodeImageClassCache(reader, mono.Address + rvaImgInit, out imgClassCacheOff, out clsNextCacheOff);

        if (exports.TryGetValue("mono_object_get_class", out uint rvaObjCls)
            && !VerifyObjectGetClass(reader, mono.Address + rvaObjCls))
            return null;

        ulong gcHandlesVa = 0;
        int gcHandleStride = 0, gcHandleTableCount = 0;
        int gcBitmapOff = 0, gcEntriesOff = 8, gcSizeOff = 16, gcTypeOff = 20;
        if (exports.TryGetValue("mono_gchandle_get_target", out uint rvaGcTarget))
        {
            DecodeGcHandlesTable(reader, mono.Address + rvaGcTarget, mono.Address, (uint)mono.Length,
                out gcHandlesVa, out gcHandleStride, out gcHandleTableCount,
                out gcBitmapOff, out gcEntriesOff, out gcSizeOff, out gcTypeOff);
        }

        int clsElementClassOff = exports.TryGetValue("mono_class_get_element_class", out uint rvaElemCls)
            ? DecodeSimpleRegLoad64(reader, mono.Address + rvaElemCls, 24)
            : -1;
        int clsInstanceSizeOff = exports.TryGetValue("mono_class_instance_size", out uint rvaInstSize)
            ? DecodeClassSizeOffset(reader, mono.Address + rvaInstSize)
            : -1;

        if (asmImageOff < 0 || imgNameOff < 0 || imgClassCacheOff < 0 || clsNextCacheOff < 0
            || clsNameOff < 0 || clsNsOff < 0 || clsFieldsOff < 0 || clsFieldCountOff < 0
            || clsRuntimeInfoOff < 0 || vtableFlagsOff < 0 || vtableInitMask == 0
            || clsVTableSizeOff < 0 || vtableArrayOff < 0 || fieldStride <= 0
            || fieldNameOff < 0 || fieldParentOff < 0 || fieldOffOff < 0
            || typeAttrsOff < 0 || typeKindOff < 0)
            return null;

        return new MonoLayout(
            mono.Address,
            (uint)mono.Length,
            rootDomainSlot,
            loadedAssembliesSlot,
            domainAssembliesOff,
            domainIdOff >= 0 ? domainIdOff : 0x94,
            asmImageOff,
            imgNameOff,
            imgClassCacheOff,
            clsNextCacheOff,
            clsNameOff,
            clsNsOff,
            clsParentOff,
            clsBitfieldsOff,
            enumShift >= 0 ? 1u << enumShift : 0u,
            clsKindOff,
            clsFieldsOff,
            clsFieldCountOff,
            clsGClassOff,
            clsRuntimeInfoOff,
            clsVTableSizeOff,
            fieldStride,
            fieldNameOff,
            fieldParentOff,
            fieldOffOff,
            typeAttrsOff,
            typeKindOff,
            typeDataOff >= 0 ? typeDataOff : 0,
            vtableFlagsOff,
            vtableInitMask,
            vtableArrayOff,
            gcHandlesVa,
            gcHandleStride,
            gcHandleTableCount,
            gcBitmapOff,
            gcEntriesOff,
            gcSizeOff,
            gcTypeOff,
            clsElementClassOff,
            clsInstanceSizeOff);
    }

    internal static DiscoveryResult Discover(BoundedReader reader, MonoLayout layout, string identity, bool canEdit,
        int maxTargets = 384, string? targetValueHint = null)
    {
        ulong domainPtr = layout.RootDomainSlotVa != 0 && TryReadU64(reader, layout.RootDomainSlotVa, out ulong d)
            ? d : 0;
        if (domainPtr != 0 && !BoundedReader.Pointer(domainPtr))
            domainPtr = 0;

        int domainId = domainPtr != 0 && TryReadI32(reader, domainPtr + (uint)layout.DomainIdOffset, out int did)
            ? did : 0;

        var assemblies = CollectAssemblies(reader, layout, domainPtr);
        if (assemblies.Count == 0)
        {
            return new DiscoveryResult(layout, [], [], "已识别 Mono 运行时，但当前尚未枚举到有效程序集。");
        }

        var orderedImages = new List<(ulong Image, string Name, int Priority)>();
        var seenImages = new HashSet<ulong>();
        ulong unityEntitiesImagePtr = 0;
        foreach (ulong asmPtr in assemblies)
        {
            if (!TryReadU64(reader, asmPtr + (uint)layout.AssemblyImageOffset, out ulong imagePtr)
                || !BoundedReader.Pointer(imagePtr)
                || !seenImages.Add(imagePtr))
                continue;

            string? name = ReadCString(reader,
                TryReadU64(reader, imagePtr + (uint)layout.ImageNameOffset, out ulong namePtr) ? namePtr : 0, 160);
            if (string.IsNullOrWhiteSpace(name))
                continue;
            if (name.Equals("Unity.Entities", StringComparison.OrdinalIgnoreCase))
                unityEntitiesImagePtr = imagePtr;
            if (IsFrameworkAssembly(name))
                continue;

            int priority = name.Equals("Assembly-CSharp", StringComparison.OrdinalIgnoreCase) ? 0
                : name.StartsWith("Assembly-CSharp", StringComparison.OrdinalIgnoreCase) || IsUnityGameAssembly(name) || IsLikelyStudioGameplayAssembly(name) ? 1
                : 2;
            orderedImages.Add((imagePtr, name, priority));
        }

        if (orderedImages.Count == 0)
        {
            return new DiscoveryResult(layout, [], [], "已识别 Mono 运行时，但当前尚未加载游戏脚本程序集。");
        }

        orderedImages.Sort((a, b) => a.Priority != b.Priority
            ? a.Priority.CompareTo(b.Priority)
            : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        var specs = new List<FieldSpec>();
        var visitedClasses = new HashSet<ulong>();
        var seenGenericParents = new HashSet<ulong>();
        var visitedSingletons = new HashSet<(ulong Obj, ulong Klass)>();
        var vtableLookup = new Dictionary<ulong, HeapCandidateClass>();
        var enumCatalog = new UnityEnumCatalog();
        int harvestedEnumCount = 0;
        var nameCatalog = new MonoParallelNameCatalog();
        var invCollector = new MonoInventoryCollector();
        var dotsCtx = unityEntitiesImagePtr != 0 ? TryBuildMonoDotsContext(reader, layout, domainId, unityEntitiesImagePtr) : null;
        var watchedNullSlots = new List<ulong>();
        var seenNullSlots = new HashSet<ulong>();
        var selectionSlots = new List<UnitySelectionTracker.WatchedSelectionSlot>();
        int unityCachedPtrOffset = -1;
        int inspectedImages = 0;
        const int HighWaterSkipToolSpecs = 4096;
        int scanLimit = Math.Max(maxTargets * 16, 16384);

        foreach (var (imagePtr, imageName, _) in orderedImages)
        {
            if (++inspectedImages > 128)
                break;

            bool collectEnumsFromImage = harvestedEnumCount < 256;

            var classes = CollectClassesFromCache(reader, layout, imagePtr, visitedClasses, maxPerImage: 32768);
            foreach (ulong klassPtr in classes)
            {
                bool isEnumBit = layout.ClassBitfieldsOffset >= 0 && layout.EnumBitMask != 0
                    && TryReadU32(reader, klassPtr + (uint)layout.ClassBitfieldsOffset, out uint flags)
                    && (flags & layout.EnumBitMask) != 0;

                if (!isEnumBit && layout.ClassKindOffset >= 0
                    && TryReadU8(reader, klassPtr + (uint)layout.ClassKindOffset, out byte kind)
                    && (kind & 0x07) is not (1 or 3))
                    continue;

                string? clsName = ReadCString(reader,
                    TryReadU64(reader, klassPtr + (uint)layout.ClassNameOffset, out ulong cnPtr) ? cnPtr : 0, 128);
                if (string.IsNullOrWhiteSpace(clsName) || IsCompilerGeneratedNoise(clsName))
                    continue;

                string clsNs = ReadCString(reader,
                    TryReadU64(reader, klassPtr + (uint)layout.ClassNamespaceOffset, out ulong cnsPtr) ? cnsPtr : 0, 128) ?? "";
                if (IsNoiseNamespace(clsNs))
                    continue;

                if (isEnumBit || InheritsFromSystemEnum(reader, layout, klassPtr))
                {
                    if (collectEnumsFromImage && harvestedEnumCount < 256)
                    {
                        TryCollectMonoEnumDefinition(reader, layout, klassPtr, clsName, enumCatalog);
                        harvestedEnumCount++;
                    }
                    continue;
                }

                // Fallback enum detection when EnumBitMask wasn't decoded and parent isn't resolved: field[0] == "value__".
                if (collectEnumsFromImage && harvestedEnumCount < 256
                    && TryReadMonoClassFieldCount(reader, layout, klassPtr, out int probeFieldCount)
                    && probeFieldCount is >= 3 and <= 64
                    && TryReadU64(reader, klassPtr + (uint)layout.ClassFieldsOffset, out ulong probeFieldsPtr)
                    && BoundedReader.Pointer(probeFieldsPtr)
                    && string.Equals(ReadCString(reader, TryReadU64(reader, probeFieldsPtr + (uint)layout.FieldNameOffset, out ulong pf0Ptr) ? pf0Ptr : 0, 32), "value__", StringComparison.Ordinal))
                {
                    TryCollectMonoEnumDefinition(reader, layout, klassPtr, clsName, enumCatalog, probeFieldCount, probeFieldsPtr);
                    harvestedEnumCount++;
                    continue;
                }

                if (!TryGetClassVTable(reader, layout, klassPtr, domainId, out ulong vtablePtr))
                    continue;

                bool isToolClass = InferUnityClassTopology(clsName) == "tool"
                    || IsMonoUiViewClass(reader, layout, klassPtr, clsName);
                if (!vtableLookup.ContainsKey(vtablePtr) && !isToolClass)
                {
                    bool isUnityObj = InheritsFromUnityObject(reader, layout, klassPtr, ref unityCachedPtrOffset);
                    vtableLookup[vtablePtr] = new HeapCandidateClass(
                        klassPtr, vtablePtr, imageName, clsName, clsNs, isUnityObj,
                        isUnityObj && unityCachedPtrOffset >= MonoObjectHeaderBytes ? unityCachedPtrOffset : (isUnityObj ? MonoObjectHeaderBytes : 0));
                }

                if (specs.Count >= scanLimit)
                    continue;
                if (specs.Count >= HighWaterSkipToolSpecs && isToolClass)
                    continue;

                TryCollectMonoClosedGenericParentSingletons(
                    reader, layout, domainId, imageName, clsName, clsNs,
                    klassPtr, isToolClass, seenGenericParents, visitedSingletons,
                    watchedNullSlots, seenNullSlots, specs, scanLimit, nameCatalog);

                if (!TryGetStaticFieldData(reader, layout, klassPtr, vtablePtr, out ulong staticDataPtr))
                    continue;

                if (!TryReadMonoClassFieldCount(reader, layout, klassPtr, out int fieldCount)
                    || fieldCount <= 0 || fieldCount > 1024)
                    continue;
                if (!TryReadU64(reader, klassPtr + (uint)layout.ClassFieldsOffset, out ulong fieldsPtr)
                    || !BoundedReader.Pointer(fieldsPtr))
                    continue;

                for (int i = 0; i < fieldCount && specs.Count < scanLimit; i++)
                {
                    ulong fPtr = fieldsPtr + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != klassPtr)
                        break;
                    if (!TryReadU64(reader, fPtr, out ulong typePtr) || !BoundedReader.Pointer(typePtr))
                        continue;
                    if (!TryReadU16(reader, typePtr + (uint)layout.TypeAttrsOffset, out ushort attrs))
                        continue;
                    if ((attrs & FieldAttrStatic) == 0 || (attrs & FieldAttrLiteral) != 0)
                        continue;
                    if (!TryReadI8(reader, typePtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0)
                        continue;
                    bool isInitOnly = (attrs & FieldAttrInitOnly) != 0;
                    // Allow static readonly reference-type singleton/container holders (e.g. static readonly GameManager Instance = new()),
                    // while still skipping readonly primitive constants.
                    if (isInitOnly && (byte)tk is not (MonoTypeClass or MonoTypeGenericInst or MonoTypeSzArray))
                        continue;
                    if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff) || fOff < 0 || fOff >= 0x10000)
                        continue;

                    string? rawFieldName = ReadCString(reader,
                        TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 96);
                    string fieldName = NormalizeFieldName(rawFieldName);
                    if (string.IsNullOrEmpty(fieldName) || IsCompilerGeneratedNoise(fieldName))
                        continue;

                    byte monoType = (byte)tk;
                    ulong slotAddr = staticDataPtr + (uint)fOff;

                    if (MapScalarType(monoType) is { } scalarInfo)
                    {
                        bool builtinToggle = IsBuiltinGameplayToggle(clsName, fieldName, scalarInfo.TargetType);
                        if (!builtinToggle && specs.Count >= HighWaterSkipToolSpecs && (isToolClass || IsVisualOrAudioNoiseField(fieldName)))
                            continue;
                        specs.Add(BuildSpec(
                            klassPtr, vtablePtr, 0, 0, 0, slotAddr,
                            imageName, clsName, clsNs, fieldName, null,
                            monoType, scalarInfo));
                    }
                    else if (monoType == MonoTypeSzArray && !isToolClass && !IsVisualOrAudioNoiseField(fieldName))
                    {
                        TryCollectMonoArrayInventory(
                            reader, layout, clsName, fieldName, slotAddr, null, invCollector, nameCatalog);
                        TryCollectMonoPrimitiveArrayElements(
                            reader, layout, imageName, clsName, clsNs, null, fieldName,
                            klassPtr, vtablePtr, 0, 0, 0, slotAddr, specs, scanLimit,
                            parentClassName: null, parentStaticSlotAddr: 0, parentObjAddr: 0);
                    }
                    else if (monoType is MonoTypeClass or MonoTypeGenericInst)
                    {
                        if (!IsVisualOrAudioNoiseField(fieldName)
                            && UnitySelectionTracker.IsSelectionPointerField(clsName, fieldName))
                        {
                            var staticSelGuards = new List<Godot4MemoryGuard>(1);
                            byte[] vtGuardBytes = new byte[8];
                            BinaryPrimitives.WriteUInt64LittleEndian(vtGuardBytes, klassPtr);
                            staticSelGuards.Add(new Godot4MemoryGuard(vtablePtr, vtGuardBytes));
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
                                    || fieldName.Equals("active", StringComparison.OrdinalIgnoreCase)
                                    || fieldName.Equals("scene", StringComparison.OrdinalIgnoreCase))
                                && seenNullSlots.Add(slotAddr))
                            {
                                watchedNullSlots.Add(slotAddr);
                            }
                            continue;
                        }
                        if (!TryReadU64(reader, objPtr, out ulong objVtable) || !BoundedReader.Pointer(objVtable))
                            continue;
                        if (!TryReadU64(reader, objVtable, out ulong objKlass) || !BoundedReader.Pointer(objKlass))
                            continue;

                        string? refClsName = ReadCString(reader,
                            TryReadU64(reader, objKlass + (uint)layout.ClassNameOffset, out ulong rcn) ? rcn : 0, 128);
                        string refClsNs = ReadCString(reader,
                            TryReadU64(reader, objKlass + (uint)layout.ClassNamespaceOffset, out ulong rcns) ? rcns : 0, 128) ?? "";
                        if (!isToolClass && !IsVisualOrAudioNoiseField(fieldName))
                        {
                            if (IsGenericListClass(refClsName, refClsNs))
                            {
                                TryCollectMonoListInventory(
                                    reader, layout, clsName, fieldName,
                                    slotAddr, objPtr, objVtable, objKlass, null, invCollector, nameCatalog);
                                TryCollectMonoGenericListElements(
                                    reader, layout, imageName, clsName, clsNs, null, fieldName,
                                    klassPtr, vtablePtr, 0, 0, 0, slotAddr, objPtr, objVtable, objKlass,
                                    specs, scanLimit, parentClassName: null, parentStaticSlotAddr: 0, parentObjAddr: 0);
                                continue;
                            }
                            if (IsGenericDictionaryClass(refClsName, refClsNs))
                            {
                                TryCollectMonoDictionaryInventory(
                                    reader, layout, clsName, fieldName,
                                    slotAddr, objPtr, objVtable, objKlass, null, invCollector, nameCatalog);
                                TryCollectMonoGenericDictionaryElements(
                                    reader, layout, imageName, clsName, clsNs, null, fieldName,
                                    klassPtr, vtablePtr, 0, 0, 0, slotAddr, objPtr, objVtable, objKlass,
                                    specs, scanLimit, parentClassName: null, parentStaticSlotAddr: 0, parentObjAddr: 0);
                                TryCollectMonoObjectKeyPrimitiveDictionary(
                                    reader, layout, imageName, clsName, clsNs, null, fieldName,
                                    klassPtr, vtablePtr, 0, 0, 0, slotAddr, objPtr, objVtable, objKlass,
                                    refClsName ?? "", refClsNs, specs, scanLimit, parentClassName: null, 0, 0, null);
                                TryCollectMonoBoxedScalarDictionary(
                                    reader, layout, imageName, clsName, clsNs, null, fieldName,
                                    klassPtr, vtablePtr, 0, 0, 0, slotAddr, objPtr, objVtable, objKlass,
                                    specs, scanLimit, parentClassName: null, 0, 0, null);
                                TryCollectMonoSmallContainerDictionaryValues(
                                    reader, layout, imageName, clsName, clsNs, null, fieldName,
                                    0, 0, slotAddr, objPtr, objVtable, objKlass,
                                    specs, scanLimit, parentClassName: null, 0, new HashSet<ulong>(), null, nameCatalog);
                                continue;
                            }
                        }

                        ulong expectedTypeClass = layout.TypeDataOffset >= 0
                            && TryReadU64(reader, typePtr + (uint)layout.TypeDataOffset, out ulong tc) && BoundedReader.Pointer(tc)
                            ? tc : 0;
                        if (!IsAssignableOrSameClass(reader, layout, objKlass, klassPtr, expectedTypeClass))
                            continue;
                        if (IsMonoUiViewClass(reader, layout, klassPtr, clsName)
                            || IsMonoUiViewClass(reader, layout, objKlass, refClsName))
                            continue;
                        if (!visitedSingletons.Add((objPtr, objKlass)))
                            continue;

                        CollectSingletonInstanceFields(
                            reader, layout, imageName, clsName, clsNs, fieldName,
                            slotAddr, objPtr, objVtable, objKlass, specs, scanLimit,
                            nameCatalog: nameCatalog, invCollector: invCollector, dotsCtx: dotsCtx,
                            selectionSlots: selectionSlots);
                    }
                    else if (monoType == MonoTypeValueType && !isToolClass && !IsVisualOrAudioNoiseField(fieldName)
                        && !IsStaticScratchStructField(fieldName))
                    {
                        TryCollectMonoValueTypeFields(
                            reader, layout, imageName, clsName, clsNs, null, fieldName,
                            typePtr, slotAddr, klassPtr, vtablePtr, 0, 0, 0,
                            specs, scanLimit, parentClassName: null, parentStaticSlotAddr: 0, parentObjAddr: 0,
                            extraChainGuards: null);
                    }
                }
            }
        }

        int liveHeapObjects = 0;
        if (layout.GcHandlesArrayVa != 0 && layout.GcHandleStride >= 24 && layout.GcHandleTableCount >= 3
            && vtableLookup.Count > 0)
        {
            liveHeapObjects = CollectLiveGcHandleInstances(
                reader, layout, vtableLookup, visitedSingletons, specs, Math.Max(scanLimit, specs.Count + 4096));
        }

        // Resolve localized display names (e.g. LanguageConfig._datas) for harvested ID->Name config tables,
        // then assign official names BEFORE per-class quota so all named warehouse/resource entries get independent slots!
        nameCatalog.ResolveLocalizedEntries(reader);
        for (int i = 0; i < specs.Count; i++)
        {
            var s = specs[i];
            if (s.Container is { Kind: UnityContainerKind.Dictionary } dictBind
                && string.IsNullOrEmpty(dictBind.KeyEnumName)
                && string.IsNullOrEmpty(s.ArrayElementKey)
                && nameCatalog.TryResolveById(s.FieldName, s.ClassName, dictBind.ExpectedKey) is { Length: > 0 } cfgKey)
            {
                specs[i] = s with { ArrayElementKey = cfgKey };
            }
        }
        // Backfill inventory item names harvested after the inventory container was visited (assembly order independent).
        for (int i = 0; i < invCollector.Items.Count; i++)
        {
            var item = invCollector.Items[i];
            if (item.ItemId > 0 && item.ItemId <= int.MaxValue
                && (item.DisplayName.StartsWith("道具 #", StringComparison.Ordinal) || item.DisplayName.StartsWith('#'))
                && nameCatalog.TryResolveById(item.SourceDetail, item.SourceDetail, (int)item.ItemId) is { Length: > 0 } resolvedName)
            {
                string cleanKey = SanitizeMonoInventoryKey(resolvedName);
                int lastDot = item.LogicalName.LastIndexOf('.');
                string prefix = lastDot > 0 ? item.LogicalName[..(lastDot + 1)] : "mono.inv.";
                invCollector.Items[i] = item with
                {
                    DisplayName = resolvedName,
                    LogicalName = FormattableString.Invariant($"{prefix}{item.SlotIndex}_{cleanKey}")
                };
            }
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
                    if (s.Obscured != null || s.DotsBinding != null)
                    {
                        if (ReadCurrent(reader, layout, null, s, identity, canEdit) is not { } rt
                            || !double.TryParse(rt.Storage.Field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out liveVal))
                            continue;
                    }
                    else if (!TryPeekManagedScalarValue(reader, s.FieldAddress, s.MonoType, out liveVal))
                    {
                        continue;
                    }

                    int bestBoost = 0;
                    for (int qi = 0; qi < hintQueries.Count; qi++)
                    {
                        var (matched, valScore, _) = NamedValueLocate.MatchValue(hintQueries[qi], liveVal);
                        if (!matched) continue;
                        bool nameHit = MatchesHintStems(s.ClassName, s.FieldName, s.ParentClassName, s.ArrayElementKey, stemSets[qi]);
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
        var orderedSpecs = SelectWithPerClassQuota(
            rankedSpecs,
            static s => s.ArrayElementKey != null ? $"{s.ClassName}#arr#{s.ArrayElementKey}" : s.ClassName,
            maxTargets,
            perClassPass1: 32);

        var nestedGroups = orderedSpecs
            .Where(static s => s.ParentClassName is { Length: > 0 })
            .GroupBy(static s => (s.ParentClassName!, s.ClassName, s.FieldName),
                TupleComparerIgnoreCase)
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

        // Preserve up to 128 trimmed named/resource/gameplay zero-value specs on lightweight standby
        // so mid/late-game 0 -> >0 unlocks promote immediately without a full re-scan.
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

        // Collect unique container _count/_size addresses for O(1) growth detection (up to 64 containers).
        var watchedContainers = new List<(ulong CountAddress, int Count)>();
        var seenContainerSlots = new HashSet<ulong>();
        foreach (var spec in orderedSpecs.Concat(dormantZeroSpecs))
        {
            if (watchedContainers.Count >= 64) break;
            if (spec.Container is not { } c || !seenContainerSlots.Add(c.ContainerSlotAddress)) continue;
            if (TryReadRawU64(reader, c.ContainerSlotAddress, out ulong cPtr) && BoundedReader.Pointer(cPtr)
                && TryReadRawI32(reader, cPtr + (uint)c.SizeOrCountFieldOffset, out int cnt) && cnt >= 0)
            {
                watchedContainers.Add((cPtr + (uint)c.SizeOrCountFieldOffset, cnt));
            }
        }

        foreach (var wc in invCollector.WatchedCounts)
        {
            if (watchedContainers.Count >= 64) break;
            if (!watchedContainers.Any(x => x.CountAddress == wc.CountAddress))
                watchedContainers.Add(wc);
        }

        string invIdentity = $"{identity}:inventory";
        var invSpecs = invCollector.Items;
        var invTargets = new List<Godot4TrialTarget>(invSpecs.Count);
        foreach (var invSpec in invSpecs)
        {
            if (ReadCurrentInventory(reader, invSpec, invIdentity, canEdit) is { } invTarget)
                invTargets.Add(invTarget);
        }

        string summary = targets.Count > 0 || invTargets.Count > 0
            ? liveHeapObjects > 0
                ? $"已通过 Mono 运行时外部探针发现 {targets.Count} 项托管字段{(invTargets.Count > 0 ? $"与 {invTargets.Count} 项背包道具" : "")}（零注入，覆盖静态、单例与 {liveHeapObjects} 个活跃实例；来源：{orderedImages[0].Name} 等 {inspectedImages} 个程序集）。"
                : $"已通过 Mono 运行时外部探针发现 {targets.Count} 项托管字段{(invTargets.Count > 0 ? $"与 {invTargets.Count} 项背包道具" : "")}（零注入，覆盖静态字段与单例对象；来源：{orderedImages[0].Name} 等 {inspectedImages} 个程序集）。"
            : $"已解码 Mono 运行时布局（程序集 {orderedImages.Count} 个），当前尚未定位到活跃托管数值字段；可切回游戏生成玩家对象后点「识别 / 重新识别」。";

        return new DiscoveryResult(layout, orderedSpecs, targets, summary,
            watchedNullSlots, watchedContainers, dormantZeroSpecs, invSpecs, invTargets, selectionSlots);
    }

    internal static Godot4TrialTarget? ReadCurrent(BoundedReader reader, MonoLayout layout, ModuleInfo? monoModule,
        FieldSpec spec, string identity, bool canEdit)
    {
        if (monoModule != null && (monoModule.Address != layout.ModuleBase || (uint)monoModule.Length != layout.ModuleSize))
            return null;

        var guards = new List<Godot4MemoryGuard>(4);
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
        if (spec.IsHeapInstance)
        {
            if (!TryReadRawU64(reader, spec.ObjectAddress, out ulong liveVtable) || liveVtable != spec.ObjectVTableAddress)
                return null;
            byte[] vtBytes = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(vtBytes, liveVtable);
            guards.Add(new Godot4MemoryGuard(spec.ObjectAddress, vtBytes));
            if (spec.GcHandleSlotAddress != 0)
            {
                // Pin heap instances discovered via Mono GC handles to their originating GC handle slot
                // so a same-type recycled object at the same address cannot pass ReadCurrent or lock pulses.
                if (!TryReadRawU64(reader, spec.GcHandleSlotAddress, out ulong liveHandleRaw)
                    || liveHandleRaw != spec.GcHandleExpectedRaw)
                    return null;
                byte[] ghBytes = new byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(ghBytes, liveHandleRaw);
                guards.Add(new Godot4MemoryGuard(spec.GcHandleSlotAddress, ghBytes));
            }
            if (spec.NativeCachedPtrOffset >= MonoObjectHeaderBytes && spec.NativeCachedPtr != 0)
            {
                // For nested child objects under a heap MonoBehaviour, verify the parent's m_CachedPtr != 0
                // so zombie child objects are immediately dropped after scene/level reload.
                ulong cachedOwner = spec.ParentObjectAddress != 0 ? spec.ParentObjectAddress : spec.ObjectAddress;
                ulong cachedSlot = cachedOwner + (uint)spec.NativeCachedPtrOffset;
                if (!TryReadRawU64(reader, cachedSlot, out ulong liveNative) || liveNative != spec.NativeCachedPtr)
                    return null;
                byte[] nBytes = new byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(nBytes, liveNative);
                guards.Add(new Godot4MemoryGuard(cachedSlot, nBytes));
            }
            if (spec.StaticSlotAddress != 0 && spec.ParentObjectAddress != 0)
            {
                if (!TryReadRawU64(reader, spec.StaticSlotAddress, out ulong liveChild) || liveChild != spec.ObjectAddress)
                    return null;
                byte[] cBytes = new byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(cBytes, liveChild);
                guards.Add(new Godot4MemoryGuard(spec.StaticSlotAddress, cBytes));
            }
        }
        else if (spec.StaticSlotAddress == 0)
        {
            if (!TryReadRawU64(reader, spec.VTableAddress, out ulong liveKlass) || liveKlass != spec.ClassAddress)
                return null;
            byte[] kBytes = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(kBytes, liveKlass);
            guards.Add(new Godot4MemoryGuard(spec.VTableAddress, kBytes));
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
            if (!TryReadRawU64(reader, spec.ObjectAddress, out ulong liveVtable) || liveVtable != spec.ObjectVTableAddress)
                return null;
            byte[] oBytes = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(oBytes, liveObj);
            byte[] vtBytes = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(vtBytes, liveVtable);
            guards.Add(new Godot4MemoryGuard(spec.StaticSlotAddress, oBytes));
            guards.Add(new Godot4MemoryGuard(spec.ObjectAddress, vtBytes));
        }

        ulong liveFieldAddr = spec.FieldAddress;
        if (spec.DotsBinding is { } dotsBind)
        {
            ulong liveEmAddr = spec.ObjectAddress + dotsBind.EntityMgrOffsetInOwner;
            ulong liveEntAddr = spec.ObjectAddress + dotsBind.EntityOffsetInOwner;
            if (!TryResolveMonoDotsComponentSlot(reader, dotsBind.Dots, liveEmAddr, liveEntAddr, dotsBind.ComponentTypeIndex,
                    out ulong liveCompAddr, out ulong liveEntitySlotAddr, out byte[] liveEntBytes))
                return null;
            liveFieldAddr = liveCompAddr + dotsBind.FieldOffsetInComponent;
            guards.Add(new Godot4MemoryGuard(liveEntAddr, liveEntBytes));
            guards.Add(new Godot4MemoryGuard(liveEntitySlotAddr, liveEntBytes));
            if (dotsBind.ZeroGuardOffsetInComponent is { } zgOff && dotsBind.ZeroGuardSize is 4 or 8)
            {
                ulong zgAddr = liveCompAddr + zgOff;
                byte[]? zgRaw = reader.Raw(zgAddr, dotsBind.ZeroGuardSize);
                if (zgRaw == null || zgRaw.Any(static b => b != 0))
                    return null;
                guards.Add(new Godot4MemoryGuard(zgAddr, new byte[dotsBind.ZeroGuardSize]));
            }
        }
        else if (spec.Container is { } container)
        {
            if (container.Kind == UnityContainerKind.List)
            {
                if (!TryReadRawU64(reader, container.ContainerSlotAddress, out ulong liveListPtr)
                    || !BoundedReader.Pointer(liveListPtr))
                    return null;
                if (!TryReadRawU64(reader, liveListPtr, out ulong liveListVt)
                    || liveListVt != container.ExpectedContainerClassOrVTable)
                    return null;
                if (!TryReadRawI32(reader, liveListPtr + (uint)container.SizeOrCountFieldOffset, out int liveSize)
                    || liveSize <= container.ElementIndex || liveSize > 64)
                    return null;
                if (!TryReadRawU64(reader, liveListPtr + (uint)container.ItemsOrEntriesFieldOffset, out ulong liveItemsPtr)
                    || !BoundedReader.Pointer(liveItemsPtr))
                    return null;
                if (!TryReadRawU64(reader, liveItemsPtr, out ulong liveItemsVt)
                    || liveItemsVt != container.ExpectedArrayClassOrVTable)
                    return null;
                if (!TryReadRawU64(reader, liveItemsPtr + ManagedArrayLengthOffset, out ulong liveArrLen)
                    || liveArrLen < (ulong)liveSize || liveArrLen > 4096)
                    return null;

                liveFieldAddr = liveItemsPtr + ManagedArrayDataOffset + (ulong)(container.ElementIndex * container.ElementStride);
                AddU64Guard(guards, container.ContainerSlotAddress, liveListPtr);
                AddU64Guard(guards, liveListPtr, liveListVt);
                AddU64Guard(guards, liveListPtr + (uint)container.ItemsOrEntriesFieldOffset, liveItemsPtr);
                AddI32Guard(guards, liveListPtr + (uint)container.SizeOrCountFieldOffset, liveSize);
                AddU64Guard(guards, liveItemsPtr, liveItemsVt);
                AddU64Guard(guards, liveItemsPtr + ManagedArrayLengthOffset, liveArrLen);
            }
            else if (container.Kind == UnityContainerKind.Dictionary)
            {
                if (!TryReadRawU64(reader, container.ContainerSlotAddress, out ulong liveDictPtr)
                    || !BoundedReader.Pointer(liveDictPtr))
                    return null;
                if (!TryReadRawU64(reader, liveDictPtr, out ulong liveDictVt)
                    || liveDictVt != container.ExpectedContainerClassOrVTable)
                    return null;
                if (!TryReadRawI32(reader, liveDictPtr + (uint)container.SizeOrCountFieldOffset, out int liveCount)
                    || liveCount <= 0 || liveCount > 256 || container.ElementIndex >= liveCount)
                    return null;
                if (!TryReadRawU64(reader, liveDictPtr + (uint)container.ItemsOrEntriesFieldOffset, out ulong liveEntriesPtr)
                    || !BoundedReader.Pointer(liveEntriesPtr))
                    return null;
                if (!TryReadRawU64(reader, liveEntriesPtr, out ulong liveEntriesVt)
                    || liveEntriesVt != container.ExpectedArrayClassOrVTable)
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
                AddU64Guard(guards, liveDictPtr, liveDictVt);
                AddI32Guard(guards, liveDictPtr + (uint)container.SizeOrCountFieldOffset, liveCount);
                AddU64Guard(guards, liveDictPtr + (uint)container.ItemsOrEntriesFieldOffset, liveEntriesPtr);
                AddU64Guard(guards, liveEntriesPtr, liveEntriesVt);
                AddU64Guard(guards, liveEntriesPtr + ManagedArrayLengthOffset, liveEntriesLen);
                AddI32Guard(guards, entryBase + (uint)container.KeyOffset, liveKey);
                if (checkSignedHash)
                    AddI32Guard(guards, entryBase + (uint)container.HashCodeOffset, liveHash);
                if (container.NextOffset >= 0)
                    AddI32Guard(guards, entryBase + (uint)container.NextOffset, liveNext);
            }
        }
        else if (spec.ArraySlotAddress != 0 && spec.ArrayAddress != 0 && spec.ArrayVTableAddress != 0 && spec.ArrayLength > 0)
        {
            if (!TryReadRawU64(reader, spec.ArraySlotAddress, out ulong liveArr) || liveArr != spec.ArrayAddress)
                return null;
            if (!TryReadRawU64(reader, spec.ArrayAddress, out ulong liveArrVt) || liveArrVt != spec.ArrayVTableAddress)
                return null;
            if (!TryReadRawU64(reader, spec.ArrayAddress + ManagedArrayLengthOffset, out ulong liveArrLen) || liveArrLen != spec.ArrayLength)
                return null;
            AddU64Guard(guards, spec.ArraySlotAddress, liveArr);
            AddU64Guard(guards, spec.ArrayAddress, liveArrVt);
            AddU64Guard(guards, spec.ArrayAddress + ManagedArrayLengthOffset, liveArrLen);
        }

        string qualifiedClass = string.IsNullOrEmpty(spec.Namespace)
            ? spec.ClassName
            : $"{spec.Namespace}.{spec.ClassName}";
        string fullName = LogicalFieldName(spec);
        string sourceLabel = spec.IsHeapInstance
            ? $"{qualifiedClass} (instance 0x{spec.ObjectAddress:X})"
            : spec.SingletonMemberName is { Length: > 0 } s
                ? $"{qualifiedClass}.{s} -> 0x{spec.ObjectAddress:X}"
                : $"{qualifiedClass} (static)";
        string? leafMember = spec.SingletonMemberName is { Length: > 0 } sm
            ? (sm.LastIndexOf('.') is int dot and >= 0 ? sm[(dot + 1)..] : sm)
            : null;
        string cleanSource = spec.ParentClassName is { Length: > 0 } pCls
            ? (spec.IncludeMemberInNestedName && leafMember != null
                ? $"{pCls}.{leafMember}.{spec.ClassName}.{spec.FieldName}"
                : $"{pCls}.{spec.ClassName}.{spec.FieldName}")
            : $"{spec.ClassName}.{spec.FieldName}";
        ulong refObj = spec.ObjectAddress != 0 ? spec.ObjectAddress : spec.VTableAddress;
        string fp = FormattableString.Invariant(
            $"unity:mono:{spec.ImageName}:{spec.ClassAddress:X}:{liveFieldAddr:X}:{spec.TargetType}");
        return BuildManagedScalarTarget(
            reader, identity, guards,
            liveFieldAddr, spec.MonoType, spec.TargetType,
            spec.Minimum, spec.Maximum, spec.IntegerOnly,
            spec.ImageName, fullName, spec.FieldName, sourceLabel,
            spec.IsHeapInstance ? "Mono 活跃实例" : spec.SingletonMemberName != null ? "Mono 单例成员" : "Mono 静态成员",
            "Mono", refObj, spec.EvidenceRank, fp, canEdit,
            spec.ClassName, cleanSource, spec.ParentClassName, spec.ArrayElementKey,
            spec.Obscured, spec.IsLocalPlayerEntity);
    }

    internal static bool TryPeekManagedScalarValue(BoundedReader reader, ulong address, byte monoType, out double value)
    {
        value = 0;
        if (!BoundedReader.Pointer(address)) return false;
        switch (monoType)
        {
            case MonoTypeI4:
                if (reader.Raw(address, 4) is { } bI4)
                {
                    value = BinaryPrimitives.ReadInt32LittleEndian(bI4);
                    return true;
                }
                return false;
            case MonoTypeU4:
                if (reader.Raw(address, 4) is { } bU4)
                {
                    value = BinaryPrimitives.ReadUInt32LittleEndian(bU4);
                    return true;
                }
                return false;
            case MonoTypeI8:
                if (reader.Raw(address, 8) is { } bI8)
                {
                    value = BinaryPrimitives.ReadInt64LittleEndian(bI8);
                    return true;
                }
                return false;
            case MonoTypeU8:
                if (reader.Raw(address, 8) is { } bU8)
                {
                    value = BinaryPrimitives.ReadUInt64LittleEndian(bU8);
                    return true;
                }
                return false;
            case MonoTypeR4:
                if (reader.Raw(address, 4) is { } bR4)
                {
                    float f = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bR4));
                    if (float.IsFinite(f)) { value = f; return true; }
                }
                return false;
            case MonoTypeR8:
                if (reader.Raw(address, 8) is { } bR8)
                {
                    double d = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(bR8));
                    if (double.IsFinite(d)) { value = d; return true; }
                }
                return false;
            default:
                return false;
        }
    }

    internal static bool MatchesHintStems(string? className, string? fieldName, string? parentClassName, string? arrayKey, IReadOnlySet<string> stems)
    {
        if (stems.Count == 0) return false;
        string combined = $"{parentClassName ?? ""} {className ?? ""} {fieldName ?? ""} {arrayKey ?? ""}".ToLowerInvariant();
        foreach (string stem in stems)
        {
            if (stem.Length >= 2 && combined.Contains(stem, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static readonly IEqualityComparer<(string, string, string)> TupleComparerIgnoreCase =
        EqualityComparer<(string, string, string)>.Create(
            (a, b) => string.Equals(a.Item1, b.Item1, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.Item2, b.Item2, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.Item3, b.Item3, StringComparison.OrdinalIgnoreCase),
            x => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(x.Item1),
                StringComparer.OrdinalIgnoreCase.GetHashCode(x.Item2),
                StringComparer.OrdinalIgnoreCase.GetHashCode(x.Item3)));

    static IEnumerable<string> SplitIdentifierTokens(string name)
    {
        int start = -1;
        for (int i = 0; i <= name.Length; i++)
        {
            char c = i < name.Length ? name[i] : '\0';
            bool boundary = c == '\0' || !char.IsAsciiLetterOrDigit(c)
                || (start >= 0 && char.IsAsciiLetterUpper(c) && (char.IsAsciiLetterLower(name[i - 1])
                    || (i + 1 < name.Length && char.IsAsciiLetterUpper(name[i - 1]) && char.IsAsciiLetterLower(name[i + 1]))));
            if (boundary && start >= 0)
            {
                yield return name[start..i];
                start = char.IsAsciiLetterOrDigit(c) ? i : -1;
            }
            else if (start < 0 && char.IsAsciiLetterOrDigit(c))
            {
                start = i;
            }
        }
    }

    internal static bool IsStaticScratchStructField(string? fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName)) return false;
        string f = fieldName.TrimStart('_').ToLowerInvariant();
        if (f.StartsWith("s_", StringComparison.Ordinal) || f.StartsWith("k_", StringComparison.Ordinal)
            || f.StartsWith("m_", StringComparison.Ordinal))
            f = f[2..];
        return f is "empty" or "temp" or "tmp" or "zero" or "none" or "null" or "dummy"
            or "default" or "invalid" or "sentinel" or "fallback" or "template" or "identity";
    }

    internal static bool IsVisualOrAudioNoiseField(string? fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName)) return false;
        bool hasNoise = false;
        bool hasCombat = false;
        bool hasGameplayMaterialContext = false;
        bool onlyMaterialNoise = false;
        foreach (string token in SplitIdentifierTokens(fieldName))
        {
            if (VisualAudioNoiseTokens.Contains(token))
            {
                if (token.Equals("material", StringComparison.OrdinalIgnoreCase) && !hasNoise)
                    onlyMaterialNoise = true;
                else
                    onlyMaterialNoise = false;
                hasNoise = true;
            }
            if (token.Equals("materials", StringComparison.OrdinalIgnoreCase)
                || token.Equals("manager", StringComparison.OrdinalIgnoreCase)
                || token.Equals("mgr", StringComparison.OrdinalIgnoreCase)
                || token.Equals("storage", StringComparison.OrdinalIgnoreCase)
                || token.Equals("store", StringComparison.OrdinalIgnoreCase)
                || token.Equals("warehouse", StringComparison.OrdinalIgnoreCase)
                || token.Equals("inventory", StringComparison.OrdinalIgnoreCase)
                || token.Equals("bag", StringComparison.OrdinalIgnoreCase)
                || token.Equals("pack", StringComparison.OrdinalIgnoreCase)
                || token.Equals("stock", StringComparison.OrdinalIgnoreCase)
                || token.Equals("craft", StringComparison.OrdinalIgnoreCase)
                || token.Equals("crafting", StringComparison.OrdinalIgnoreCase)
                || token.Equals("origin", StringComparison.OrdinalIgnoreCase)
                || token.Equals("prepare", StringComparison.OrdinalIgnoreCase)
                || token.Equals("prop", StringComparison.OrdinalIgnoreCase)
                || token.Equals("treasure", StringComparison.OrdinalIgnoreCase)
                || token.Equals("futures", StringComparison.OrdinalIgnoreCase)
                || token.Equals("item", StringComparison.OrdinalIgnoreCase)
                || token.Equals("items", StringComparison.OrdinalIgnoreCase)
                || token.Equals("resource", StringComparison.OrdinalIgnoreCase)
                || token.Equals("resources", StringComparison.OrdinalIgnoreCase)
                || token.Equals("data", StringComparison.OrdinalIgnoreCase)
                || token.Equals("info", StringComparison.OrdinalIgnoreCase)
                || token.Equals("entry", StringComparison.OrdinalIgnoreCase)
                || token.Equals("config", StringComparison.OrdinalIgnoreCase)
                || token.Equals("cfg", StringComparison.OrdinalIgnoreCase)
                || token.Equals("vo", StringComparison.OrdinalIgnoreCase)
                || token.Equals("def", StringComparison.OrdinalIgnoreCase)
                || token.Equals("slot", StringComparison.OrdinalIgnoreCase)
                || token.Equals("stack", StringComparison.OrdinalIgnoreCase)
                || token.Equals("evo", StringComparison.OrdinalIgnoreCase)
                || token.Equals("evolve", StringComparison.OrdinalIgnoreCase)
                || token.Equals("upgrade", StringComparison.OrdinalIgnoreCase)
                || token.Equals("recipe", StringComparison.OrdinalIgnoreCase)
                || token.Equals("count", StringComparison.OrdinalIgnoreCase)
                || token.Equals("num", StringComparison.OrdinalIgnoreCase)
                || token.Equals("list", StringComparison.OrdinalIgnoreCase)
                || token.Equals("dict", StringComparison.OrdinalIgnoreCase))
                hasGameplayMaterialContext = true;
            if (token.Equals("damage", StringComparison.OrdinalIgnoreCase)
                || token.Equals("atk", StringComparison.OrdinalIgnoreCase)
                || token.Equals("attack", StringComparison.OrdinalIgnoreCase)
                || token.Equals("health", StringComparison.OrdinalIgnoreCase)
                || token.Equals("hp", StringComparison.OrdinalIgnoreCase)
                || token.Equals("armor", StringComparison.OrdinalIgnoreCase)
                || token.Equals("shield", StringComparison.OrdinalIgnoreCase)
                || token.Equals("resist", StringComparison.OrdinalIgnoreCase)
                || token.Equals("resistance", StringComparison.OrdinalIgnoreCase))
                hasCombat = true;
        }
        if (onlyMaterialNoise && hasGameplayMaterialContext)
            return false;
        return hasNoise && !hasCombat;
    }

    internal static string InferUnityClassTopology(string? className, string? parentClassName = null)
    {
        if (string.IsNullOrWhiteSpace(className)) return "";
        if (!string.IsNullOrWhiteSpace(parentClassName) && InferUnityClassTopology(parentClassName) == "tool")
            return "tool";
        string lower = className.ToLowerInvariant();
        var tokens = SplitIdentifierTokens(className).Select(t => t.ToLowerInvariant()).ToArray();
        bool hasUiToken = tokens.Any(t => t is "ui" or "pui" or "hud" or "fx" or "sfx" or "vfx" or "line" or "trail");
        bool isDebugTool = lower.Contains("debug", StringComparison.Ordinal)
            && !lower.Contains("cheat", StringComparison.Ordinal)
            && (lower.Contains("log", StringComparison.Ordinal)
                || lower.Contains("draw", StringComparison.Ordinal)
                || lower.Contains("overlay", StringComparison.Ordinal)
                || lower.Contains("panel", StringComparison.Ordinal)
                || lower.Contains("ui", StringComparison.Ordinal)
                || lower.Contains("profiler", StringComparison.Ordinal)
                || lower.Contains("gizmo", StringComparison.Ordinal)
                || lower.Contains("text", StringComparison.Ordinal)
                || lower.Contains("console", StringComparison.Ordinal)
                || lower.Contains("hud", StringComparison.Ordinal)
                || lower.Contains("info", StringComparison.Ordinal)
                || lower.Contains("view", StringComparison.Ordinal)
                || lower.Contains("window", StringComparison.Ordinal)
                || lower.Equals("debug", StringComparison.Ordinal));
        bool isStaticDataTemplate = (lower.Contains("datablock", StringComparison.Ordinal)
            || lower.Contains("datatable", StringComparison.Ordinal)
            || lower.Contains("archetype", StringComparison.Ordinal)
            || lower.Contains("blueprint", StringComparison.Ordinal)
            || lower.Contains("configdata", StringComparison.Ordinal)
            || lower.Contains("presetdata", StringComparison.Ordinal)
            || lower.Contains("statdefinition", StringComparison.Ordinal))
            && !lower.Contains("savedata", StringComparison.Ordinal)
            && !lower.Contains("profiledata", StringComparison.Ordinal)
            && !lower.Contains("rundata", StringComparison.Ordinal)
            && !lower.Contains("currency", StringComparison.Ordinal);
        if (isStaticDataTemplate
            || (lower.EndsWith("params", StringComparison.Ordinal) && !lower.Contains("player", StringComparison.Ordinal))
            || lower.EndsWith("eventargs", StringComparison.Ordinal)
            || lower.EndsWith("setting", StringComparison.Ordinal)
            || lower.EndsWith("settings", StringComparison.Ordinal)
            || lower.Contains("numberroller", StringComparison.Ordinal)
            || lower.Equals("roller", StringComparison.Ordinal)
            || lower.Contains("tiknumber", StringComparison.Ordinal)
            || lower.Contains("ticknumber", StringComparison.Ordinal)
            || lower.Contains("rollingnumber", StringComparison.Ordinal)
            || lower.EndsWith("tooltip", StringComparison.Ordinal)
            || lower.Equals("recttip", StringComparison.Ordinal)
            || lower.Equals("uipointer", StringComparison.Ordinal)
            || lower.Contains("analytics", StringComparison.Ordinal)
            || (className.Length >= 4 && className.EndsWith("SO", StringComparison.Ordinal)
                && !lower.Contains("save", StringComparison.Ordinal)
                && !lower.Contains("runtime", StringComparison.Ordinal)
                && !lower.Contains("state", StringComparison.Ordinal)
                && !lower.Contains("player", StringComparison.Ordinal))
            || lower.Contains("fpscounter", StringComparison.Ordinal)
            || lower.Contains("framecounter", StringComparison.Ordinal)
            || lower.Contains("framerate", StringComparison.Ordinal)
            || lower.Contains("profiler", StringComparison.Ordinal)
            || lower.Contains("benchmark", StringComparison.Ordinal)
            || lower.Contains("moneybar", StringComparison.Ordinal)
            || lower.Contains("ticktext", StringComparison.Ordinal)
            || lower.EndsWith("moneyprogress", StringComparison.Ordinal)
            || lower.Contains("playerprefs", StringComparison.Ordinal)
            || lower.Contains("postprocess", StringComparison.Ordinal)
            || lower.Contains("vignette", StringComparison.Ordinal)
            || lower.Contains("bloom", StringComparison.Ordinal)
            || lower.Contains("camera", StringComparison.Ordinal)
            || lower.Contains("cammgr", StringComparison.Ordinal)
            || lower.Contains("audio", StringComparison.Ordinal)
            || lower.Contains("sound", StringComparison.Ordinal)
            || lower.Contains("music", StringComparison.Ordinal)
            || lower.Contains("partsys", StringComparison.Ordinal)
            || lower.Contains("particle", StringComparison.Ordinal)
            || lower.Contains("localization", StringComparison.Ordinal)
            || lower.Contains("i2loc", StringComparison.Ordinal)
            || lower.Contains("poolmgr", StringComparison.Ordinal)
            || lower.Contains("fxmgr", StringComparison.Ordinal)
            || lower.Contains("inputmgr", StringComparison.Ordinal)
            || lower.Contains("inputcontrol", StringComparison.Ordinal)
            || lower.Contains("inputmanager", StringComparison.Ordinal)
            || lower.Contains("inputcontroller", StringComparison.Ordinal)
            || lower.Contains("inputmodule", StringComparison.Ordinal)
            || lower.Contains("inputsystem", StringComparison.Ordinal)
            || lower.Contains("playeractions", StringComparison.Ordinal)
            || lower.Contains("actionset", StringComparison.Ordinal)
            || lower.Equals("playeraction", StringComparison.Ordinal)
            || lower.Contains("tutmgr", StringComparison.Ordinal)
            || lower.Contains("achmgr", StringComparison.Ordinal)
            || lower.Contains("achievement", StringComparison.Ordinal)
            || lower.Contains("leaderboard", StringComparison.Ordinal)
            || lower.Contains("analytics", StringComparison.Ordinal)
            || lower.Contains("telemetry", StringComparison.Ordinal)
            || lower.Contains("playfab", StringComparison.Ordinal)
            || lower.Contains("richpresence", StringComparison.Ordinal)
            || lower.Contains("eosmanager", StringComparison.Ordinal)
            || lower.Contains("steameos", StringComparison.Ordinal)
            || lower.Contains("clouddata", StringComparison.Ordinal)
            || lower.Contains("onlinemetadata", StringComparison.Ordinal)
            || lower.Contains("dynamicplaylist", StringComparison.Ordinal)
            || lower.Contains("audiolistener", StringComparison.Ordinal)
            || lower.Contains("audiomixer", StringComparison.Ordinal)
            || lower.Contains("gamecomplete", StringComparison.Ordinal)
            || lower.Equals("timing", StringComparison.Ordinal)
            || lower.Contains("panel", StringComparison.Ordinal)
            || lower.Contains("canvas", StringComparison.Ordinal)
            || lower.Contains("tooltip", StringComparison.Ordinal)
            || lower.Contains("cursor", StringComparison.Ordinal)
            || lower.Contains("background", StringComparison.Ordinal)
            || lower.Contains("tutorial", StringComparison.Ordinal)
            || lower.Contains("floatingtext", StringComparison.Ordinal)
            || lower.Contains("parallax", StringComparison.Ordinal)
            || lower.Contains("volumeslider", StringComparison.Ordinal)
            || lower.Contains("healthbar", StringComparison.Ordinal)
            || lower.Contains("bulletbar", StringComparison.Ordinal)
            || lower.Contains("environment", StringComparison.Ordinal)
            || lower.Contains("shader", StringComparison.Ordinal)
            || lower.Contains("visual", StringComparison.Ordinal)
            || lower.StartsWith("fsm", StringComparison.Ordinal)
            || lower.Contains("playmaker", StringComparison.Ordinal)
            || lower.Contains("networkmanager", StringComparison.Ordinal)
            || lower.Contains("networkserver", StringComparison.Ordinal)
            || lower.Contains("networkclient", StringComparison.Ordinal)
            || lower.Contains("multiplayerconfig", StringComparison.Ordinal)
            || lower.Contains("multiplayermanager", StringComparison.Ordinal)
            || lower.Contains("multiplayergame", StringComparison.Ordinal)
            || lower.Contains("barkmanager", StringComparison.Ordinal)
            || lower.Contains("fizzysteamworks", StringComparison.Ordinal)
            || lower.Contains("playerloophelper", StringComparison.Ordinal)
            || lower.Contains("fogofwar", StringComparison.Ordinal)
            || lower.Equals("resourcemanager", StringComparison.Ordinal)
            || lower.Contains("render", StringComparison.Ordinal)
            || lower.Contains("effect", StringComparison.Ordinal)
            || lower.Contains("gizmo", StringComparison.Ordinal)
            || isDebugTool
            || lower.Contains("prefab", StringComparison.Ordinal)
            || lower.Contains("steammanager", StringComparison.Ordinal)
            || lower.Contains("settings", StringComparison.Ordinal)
            || lower.Contains("preferences", StringComparison.Ordinal)
            || lower.Contains("selectable", StringComparison.Ordinal)
            || lower.Contains("wrapper", StringComparison.Ordinal)
            || lower.Contains("collision", StringComparison.Ordinal)
            || lower.Contains("collider", StringComparison.Ordinal)
            || lower.Contains("physics", StringComparison.Ordinal)
            || lower.Contains("rigidbody", StringComparison.Ordinal)
            || lower.Contains("raycast", StringComparison.Ordinal)
            || lower.Contains("scroll", StringComparison.Ordinal)
            || lower.Contains("layout", StringComparison.Ordinal)
            || lower.Contains("button", StringComparison.Ordinal)
            || lower.Contains("slider", StringComparison.Ordinal)
            || lower.Contains("toggle", StringComparison.Ordinal)
            || lower.Contains("font", StringComparison.Ordinal)
            || lower.EndsWith("view", StringComparison.Ordinal)
            || lower.EndsWith("window", StringComparison.Ordinal)
            || lower.EndsWith("popup", StringComparison.Ordinal)
            || lower.EndsWith("widget", StringComparison.Ordinal)
            || lower.Contains("swiper", StringComparison.Ordinal)
            || hasUiToken)
            return "tool";
        if (lower.Contains("player", StringComparison.Ordinal)
            || lower.Contains("hero", StringComparison.Ordinal)
            || lower.Contains("character", StringComparison.Ordinal)
            || lower.Contains("charbattle", StringComparison.Ordinal)
            || lower.Contains("charinst", StringComparison.Ordinal)
            || lower.Contains("charstats", StringComparison.Ordinal)
            || lower.Contains("battlesave", StringComparison.Ordinal)
            || lower.Contains("metasave", StringComparison.Ordinal)
            || lower.Contains("savedata", StringComparison.Ordinal)
            || lower.Contains("rundata", StringComparison.Ordinal)
            || lower.Contains("runstate", StringComparison.Ordinal)
            || lower.Contains("gamestate", StringComparison.Ordinal)
            || lower.Contains("protagonist", StringComparison.Ordinal)
            || lower.Contains("avatar", StringComparison.Ordinal)
            || lower.Equals("mecha", StringComparison.Ordinal)
            || lower.Equals("mech", StringComparison.Ordinal))
            return "player_core";
        if (!string.IsNullOrWhiteSpace(parentClassName) && InferUnityClassTopology(parentClassName) == "player_core")
            return "player_nested";
        bool isPeriodicReportStats = lower.Contains("monthstats", StringComparison.Ordinal)
            || lower.Contains("monthlystats", StringComparison.Ordinal)
            || lower.Contains("yearstats", StringComparison.Ordinal)
            || lower.Contains("yearlystats", StringComparison.Ordinal)
            || lower.Contains("dailystats", StringComparison.Ordinal)
            || lower.Contains("weeklystats", StringComparison.Ordinal)
            || lower.Contains("annualstats", StringComparison.Ordinal)
            || lower.Contains("historystats", StringComparison.Ordinal)
            || lower.Contains("historicalstats", StringComparison.Ordinal)
            || lower.Contains("reportstats", StringComparison.Ordinal)
            || lower.Contains("summarystats", StringComparison.Ordinal)
            || lower.Contains("cumulativel", StringComparison.Ordinal)
            || lower.Contains("yearlytargets", StringComparison.Ordinal);
        if (isPeriodicReportStats)
            return "resource";
        if (lower.Contains("health", StringComparison.Ordinal)
            || lower.Contains("coin", StringComparison.Ordinal)
            || lower.Contains("gem", StringComparison.Ordinal)
            || lower.Contains("gold", StringComparison.Ordinal)
            || lower.Contains("money", StringComparison.Ordinal)
            || lower.Contains("currency", StringComparison.Ordinal)
            || lower.Contains("wallet", StringComparison.Ordinal)
            || lower.Contains("finance", StringComparison.Ordinal)
            || lower.Contains("treasury", StringComparison.Ordinal)
            || lower.Contains("metagame", StringComparison.Ordinal)
            || lower.Contains("reputationtracker", StringComparison.Ordinal)
            || lower.Contains("resource", StringComparison.Ordinal)
            || lower.Contains("stat", StringComparison.Ordinal)
            || lower.Equals("cost", StringComparison.Ordinal)
            || lower.Contains("weapon", StringComparison.Ordinal)
            || lower.Contains("gun", StringComparison.Ordinal)
            || lower.Contains("ammo", StringComparison.Ordinal)
            || lower.Contains("combat", StringComparison.Ordinal))
            return "player_child";
        if (lower.Contains("manager", StringComparison.Ordinal)
            || lower.EndsWith("mgr", StringComparison.Ordinal)
            || lower.Contains("inventory", StringComparison.Ordinal)
            || lower.Contains("shop", StringComparison.Ordinal)
            || lower.Contains("economy", StringComparison.Ordinal)
            || lower.Contains("mission", StringComparison.Ordinal)
            || lower.Contains("enhancer", StringComparison.Ordinal)
            || lower.Contains("collectible", StringComparison.Ordinal)
            || lower.Contains("upgrade", StringComparison.Ordinal)
            || lower.Contains("cheat", StringComparison.Ordinal)
            || lower.Contains("battle", StringComparison.Ordinal)
            || lower.Contains("skill", StringComparison.Ordinal)
            || lower.Contains("wave", StringComparison.Ordinal)
            || lower.Contains("timer", StringComparison.Ordinal)
            || lower.Contains("game", StringComparison.Ordinal)
            || lower.Contains("defense", StringComparison.Ordinal))
            return "scene_manager";
        return "resource";
    }

    internal static bool TryMapPrimitiveArrayElement(
        string? arrayClassName,
        out byte elementMonoType,
        out int elementStride,
        out (string TargetType, double Min, double Max, bool IntOnly) scalarInfo)
    {
        elementMonoType = 0;
        elementStride = 0;
        scalarInfo = default;
        if (string.IsNullOrWhiteSpace(arrayClassName) || !arrayClassName.EndsWith("[]", StringComparison.Ordinal)
            || arrayClassName.EndsWith("[][]", StringComparison.Ordinal))
            return false;
        switch (arrayClassName)
        {
            case "Int32[]":
                elementMonoType = MonoTypeI4; elementStride = 4;
                scalarInfo = ("Int32", -1_000_000_000, 1_000_000_000, true); return true;
            case "UInt32[]":
                elementMonoType = MonoTypeU4; elementStride = 4;
                scalarInfo = ("UInt32", 0, 2_000_000_000, true); return true;
            case "Int64[]":
                elementMonoType = MonoTypeI8; elementStride = 8;
                scalarInfo = ("Int64", -1_000_000_000_000, 1_000_000_000_000, true); return true;
            case "UInt64[]":
                elementMonoType = MonoTypeU8; elementStride = 8;
                scalarInfo = ("UInt64", 0, 1_000_000_000_000, true); return true;
            case "Single[]":
                elementMonoType = MonoTypeR4; elementStride = 4;
                scalarInfo = ("Float32", -1_000_000_000, 1_000_000_000, false); return true;
            case "Double[]":
                elementMonoType = MonoTypeR8; elementStride = 8;
                scalarInfo = ("Float64", -1_000_000_000_000, 1_000_000_000_000, false); return true;
            default:
                return false;
        }
    }

    internal static bool ShouldExpandPrimitiveArray(string fieldName, string clsName, string? parentClassName, ulong arrayLength)
    {
        if (arrayLength is 0 or > 16) return false;
        if (IsVisualOrAudioNoiseField(fieldName)) return false;
        string topology = InferUnityClassTopology(clsName, parentClassName);
        if (topology == "tool") return false;
        string low = fieldName.ToLowerInvariant();
        if (low.Contains("color", StringComparison.Ordinal) || low.Contains("pos", StringComparison.Ordinal)
            || low.Contains("coord", StringComparison.Ordinal) || low.Contains("hash", StringComparison.Ordinal)
            || low.Contains("layer", StringComparison.Ordinal) || low.Contains("mask", StringComparison.Ordinal)
            || low.Contains("tut", StringComparison.Ordinal) || low.Contains("curve", StringComparison.Ordinal)
            || low.Contains("order", StringComparison.Ordinal) || low.Contains("lastseen", StringComparison.Ordinal)
            || low.StartsWith("prev", StringComparison.Ordinal) || low.Contains("pickup", StringComparison.Ordinal)
            || low.StartsWith("tmp_", StringComparison.Ordinal) || low.StartsWith("temp_", StringComparison.Ordinal)
            || low.Contains("slug", StringComparison.Ordinal) || low.Contains("label", StringComparison.Ordinal))
            return false;
        if (low.Contains("stat", StringComparison.Ordinal) || low.Contains("resource", StringComparison.Ordinal)
            || low.Contains("gold", StringComparison.Ordinal) || low.Contains("coin", StringComparison.Ordinal)
            || low.Contains("money", StringComparison.Ordinal) || low.Contains("currency", StringComparison.Ordinal)
            || low.Contains("cost", StringComparison.Ordinal) || low.Equals("num", StringComparison.Ordinal)
            || low.Contains("health", StringComparison.Ordinal) || low.Contains("mana", StringComparison.Ordinal)
            || low.Contains("ammo", StringComparison.Ordinal) || low.Contains("xp", StringComparison.Ordinal)
            || low.Contains("level", StringComparison.Ordinal) || low.Contains("lvl", StringComparison.Ordinal)
            || low.Contains("score", StringComparison.Ordinal) || low.Contains("damage", StringComparison.Ordinal)
            || low.Contains("attr", StringComparison.Ordinal) || low.Contains("bonus", StringComparison.Ordinal)
            || low.Contains("wallet", StringComparison.Ordinal) || low.Contains("bag", StringComparison.Ordinal)
            || low.Contains("inventory", StringComparison.Ordinal) || low.Contains("gem", StringComparison.Ordinal)
            || low.Contains("crystal", StringComparison.Ordinal) || low.Contains("skill", StringComparison.Ordinal)
            || low.Contains("talent", StringComparison.Ordinal) || low.Contains("point", StringComparison.Ordinal))
            return true;
        return arrayLength <= 8 && topology is "player_core" or "player_child";
    }

    static readonly HashSet<string> SkippedValueTypeStructNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Vector2", "Vector3", "Vector4", "Vector2Int", "Vector3Int", "Quaternion",
        "Color", "Color32", "Rect", "RectInt", "Bounds", "BoundsInt", "Matrix4x4",
        "Ray", "Ray2D", "Plane", "LayerMask", "Pose", "RangeInt", "Hash128",
        "Guid", "DateTime", "DateTimeOffset", "TimeSpan", "Decimal", "IntPtr", "UIntPtr",
        "Keyframe", "AnimationCurve", "Gradient", "RaycastHit", "RaycastHit2D",
        "ContactPoint", "ContactPoint2D", "CancellationToken", "Scene", "AssetBundle",
        "TMP_CharacterInfo", "CharacterInfo", "UIVertex", "Resolution", "RefreshRate"
    };

    internal static bool IsSkippedValueTypeStruct(string? clsName, string clsNs) =>
        string.IsNullOrWhiteSpace(clsName)
        || IsCompilerGeneratedNoise(clsName)
        || IsNoiseNamespace(clsNs)
        || InferUnityClassTopology(clsName) == "tool"
        || clsName.StartsWith("Obscured", StringComparison.OrdinalIgnoreCase)
        || SkippedValueTypeStructNames.Contains(clsName);

    internal static bool IsPriorityChildFieldName(string fieldName)
    {
        string low = fieldName.ToLowerInvariant();
        return low.Contains("resource", StringComparison.Ordinal) || low.Contains("stat", StringComparison.Ordinal)
            || low.Contains("save", StringComparison.Ordinal) || low.Contains("battle", StringComparison.Ordinal)
            || low.Contains("player", StringComparison.Ordinal) || low.Contains("char", StringComparison.Ordinal)
            || low.Contains("hero", StringComparison.Ordinal) || low.Contains("health", StringComparison.Ordinal)
            || low.Contains("gold", StringComparison.Ordinal) || low.Contains("currency", StringComparison.Ordinal)
            || low.Contains("wallet", StringComparison.Ordinal) || low.Contains("inventory", StringComparison.Ordinal)
            || low.Contains("cost", StringComparison.Ordinal) || low.Contains("bag", StringComparison.Ordinal)
            || low.Contains("data", StringComparison.Ordinal) || low.Contains("inst", StringComparison.Ordinal)
            || low.Contains("attr", StringComparison.Ordinal) || low.Contains("combat", StringComparison.Ordinal)
            || low.Contains("vital", StringComparison.Ordinal) || low.Contains("stamina", StringComparison.Ordinal)
            || low.Contains("mana", StringComparison.Ordinal) || low.Contains("energy", StringComparison.Ordinal)
            || low.Contains("skill", StringComparison.Ordinal) || low.Contains("talent", StringComparison.Ordinal)
            || low.Contains("party", StringComparison.Ordinal) || low.Contains("unit", StringComparison.Ordinal)
            || low.Contains("actor", StringComparison.Ordinal) || low.Contains("entity", StringComparison.Ordinal)
            || low.Contains("money", StringComparison.Ordinal) || low.Contains("coin", StringComparison.Ordinal)
            || low.Contains("ammo", StringComparison.Ordinal) || low.Contains("weapon", StringComparison.Ordinal)
            || low.Contains("equip", StringComparison.Ordinal) || low.Contains("profile", StringComparison.Ordinal)
            || low.Contains("flow", StringComparison.Ordinal) || low.Contains("poise", StringComparison.Ordinal)
            || low.Contains("focus", StringComparison.Ordinal) || low.Contains("move", StringComparison.Ordinal)
            || low.Contains("speed", StringComparison.Ordinal) || low.Contains("exp", StringComparison.Ordinal)
            || low.Contains("level", StringComparison.Ordinal) || low.Contains("cheat", StringComparison.Ordinal)
            || low.Contains("world", StringComparison.Ordinal) || low.Contains("animal", StringComparison.Ordinal)
            || low.Contains("research", StringComparison.Ordinal) || low.Contains("economy", StringComparison.Ordinal)
            || low.Contains("upkeep", StringComparison.Ordinal) || low.Contains("happiness", StringComparison.Ordinal)
            || low.Contains("happy", StringComparison.Ordinal) || low.Contains("morale", StringComparison.Ordinal)
            || low.Contains("prestige", StringComparison.Ordinal) || low.Contains("reputation", StringComparison.Ordinal)
            || low.Contains("store", StringComparison.Ordinal) || low.Contains("warehouse", StringComparison.Ordinal)
            || low.Contains("storage", StringComparison.Ordinal) || low.Contains("treasury", StringComparison.Ordinal)
            || low.Contains("root", StringComparison.Ordinal) || low.Contains("policy", StringComparison.Ordinal)
            || low.Contains("loan", StringComparison.Ordinal) || low.Contains("tech", StringComparison.Ordinal)
            || low.Contains("village", StringComparison.Ordinal) || low.Contains("city", StringComparison.Ordinal)
            || low.Contains("colony", StringComparison.Ordinal) || low.Contains("worker", StringComparison.Ordinal)
            || low.Contains("debug", StringComparison.Ordinal) || low.Contains("session", StringComparison.Ordinal)
            || low.Contains("gameplay", StringComparison.Ordinal) || low.Contains("humanity", StringComparison.Ordinal)
            || low.Contains("stage", StringComparison.Ordinal) || low.Contains("giant", StringComparison.Ordinal)
            || low.Contains("prosperity", StringComparison.Ordinal) || low.Contains("era", StringComparison.Ordinal)
            || low.Contains("eon", StringComparison.Ordinal) || low.Contains("shop", StringComparison.Ordinal)
            || low.Contains("service", StringComparison.Ordinal) || low.Contains("planet", StringComparison.Ordinal);
    }

    static int ScoreMonoChildField(string fieldName, string? childClsName)
    {
        string f = fieldName.ToLowerInvariant();
        string c = (childClsName ?? "").ToLowerInvariant();
        // Pure static visual/audio/prefab/asset-ref ScriptableObjects never hold live gameplay scalars.
        bool isShaderMaterial = c is "material" or "materialpropertyblock" or "physicmaterial" or "physicsmaterial"
            || f is "material" or "sharedmaterial" or "rendermaterial" or "meshmaterial" or "outlinematerial" or "flashmaterial" or "hitmaterial";
        if (f.Contains("assetref", StringComparison.Ordinal) || c.Contains("assetref", StringComparison.Ordinal)
            || f.Contains("prefab", StringComparison.Ordinal) || f.Contains("sfx", StringComparison.Ordinal)
            || f.Contains("bgm", StringComparison.Ordinal) || f.Contains("vfx", StringComparison.Ordinal)
            || f.Contains("audio", StringComparison.Ordinal) || f.Contains("sound", StringComparison.Ordinal)
            || f.Contains("sprite", StringComparison.Ordinal) || f.Contains("icon", StringComparison.Ordinal)
            || f.Contains("color", StringComparison.Ordinal) || isShaderMaterial
            || f.Contains("shader", StringComparison.Ordinal) || f.Contains("animation", StringComparison.Ordinal)
            || f.Contains("tooltip", StringComparison.Ordinal) || f.Contains("dialogue", StringComparison.Ordinal)
            || f.Contains("font", StringComparison.Ordinal) || f.Contains("particle", StringComparison.Ordinal)
            || f.Contains("camera", StringComparison.Ordinal) || f.Contains("input", StringComparison.Ordinal)
            || f.Contains("pool", StringComparison.Ordinal) || f.Contains("cursor", StringComparison.Ordinal)
            || f.Contains("radio", StringComparison.Ordinal) || f.Contains("tannoy", StringComparison.Ordinal)
            || f.Contains("playlist", StringComparison.Ordinal) || f.Contains("cutscene", StringComparison.Ordinal)
            || f.Contains("analytics", StringComparison.Ordinal) || f.Contains("telemetry", StringComparison.Ordinal)
            || f.Contains("playfab", StringComparison.Ordinal) || f.Contains("cloud", StringComparison.Ordinal)
            || f.Contains("thumbnail", StringComparison.Ordinal) || f.Contains("ambience", StringComparison.Ordinal)
            || f.Contains("mixer", StringComparison.Ordinal) || f.Contains("raycaster", StringComparison.Ordinal))
            return 0;

        int guidedBoost = GuidedDiscoveryHints.ScoreClassBoost(childClsName)
            + GuidedDiscoveryHints.ScoreFieldBoost(fieldName);
        if (guidedBoost > 0)
            return Math.Max(115, 80 + guidedBoost);

        // Low-priority event/task/guide/chart/story/tip sub-objects must NEVER starve core storage/economy/happy/prestige objects!
        if (f.Contains("event", StringComparison.Ordinal) || f.Contains("task", StringComparison.Ordinal)
            || f.Contains("guide", StringComparison.Ordinal) || f.Contains("story", StringComparison.Ordinal)
            || f.Contains("chart", StringComparison.Ordinal) || f.Contains("review", StringComparison.Ordinal)
            || f.Contains("tip", StringComparison.Ordinal) || f.Contains("tutorial", StringComparison.Ordinal)
            || f.Contains("achieve", StringComparison.Ordinal) || f.Contains("phone", StringComparison.Ordinal)
            || f.Contains("talk", StringComparison.Ordinal) || f.Contains("record", StringComparison.Ordinal)
            || f.Contains("notice", StringComparison.Ordinal) || f.Contains("message", StringComparison.Ordinal)
            || f.Contains("ending", StringComparison.Ordinal) || f.Contains("exam", StringComparison.Ordinal))
            return 5;

        if (f.Contains("store", StringComparison.Ordinal) || c.Contains("store", StringComparison.Ordinal)
            || f.Contains("warehouse", StringComparison.Ordinal) || f.Contains("storage", StringComparison.Ordinal)
            || f.Contains("material", StringComparison.Ordinal) || c.Contains("materialmanager", StringComparison.Ordinal)
            || f.Contains("pack", StringComparison.Ordinal) || c.Contains("packstore", StringComparison.Ordinal)
            || f.Contains("delivery", StringComparison.Ordinal) || c.Contains("storage", StringComparison.Ordinal)
            || f.Contains("treasury", StringComparison.Ordinal) || f.Contains("inventory", StringComparison.Ordinal)
            || f.Contains("finance", StringComparison.Ordinal) || c.Contains("finance", StringComparison.Ordinal)
            || f.Contains("metagame", StringComparison.Ordinal) || c.Contains("metagame", StringComparison.Ordinal)
            || f.Contains("reputation", StringComparison.Ordinal) || c.Contains("reputation", StringComparison.Ordinal)
            || f.Contains("career", StringComparison.Ordinal) || f.Contains("campaign", StringComparison.Ordinal)
            || f.Contains("loan", StringComparison.Ordinal) || f.Contains("bank", StringComparison.Ordinal)
            || f.Contains("bag", StringComparison.Ordinal) || f.Contains("wallet", StringComparison.Ordinal)
            || f.Contains("currency", StringComparison.Ordinal) || f.Contains("money", StringComparison.Ordinal)
            || f.Contains("gold", StringComparison.Ordinal) || f.Contains("resource", StringComparison.Ordinal)
            || f.Contains("happy", StringComparison.Ordinal) || f.Contains("morale", StringComparison.Ordinal)
            || f.Contains("prestige", StringComparison.Ordinal) || f.Contains("health", StringComparison.Ordinal)
            || f.Contains("player", StringComparison.Ordinal) || f.Contains("hero", StringComparison.Ordinal)
            || f.Contains("character", StringComparison.Ordinal) || f.Contains("mana", StringComparison.Ordinal)
            || f.Contains("stamina", StringComparison.Ordinal) || f.Contains("shield", StringComparison.Ordinal)
            || f.Contains("energy", StringComparison.Ordinal) || f.Contains("ammo", StringComparison.Ordinal)
            || f.Contains("mecha", StringComparison.Ordinal) || c.Contains("mecha", StringComparison.Ordinal)
            || f.Contains("mech", StringComparison.Ordinal) || c.Equals("mech", StringComparison.Ordinal)
            || f.Contains("avatar", StringComparison.Ordinal) || c.Contains("avatar", StringComparison.Ordinal)
            || f.Contains("vessel", StringComparison.Ordinal) || f.Contains("pilot", StringComparison.Ordinal)
            || f.Contains("vehicle", StringComparison.Ordinal) || f.Contains("suit", StringComparison.Ordinal)
            || f.Contains("robot", StringComparison.Ordinal) || f.Contains("chassis", StringComparison.Ordinal)
            || f.Contains("vitals", StringComparison.Ordinal) || f.Contains("commander", StringComparison.Ordinal)
            || f.Contains("rootdata", StringComparison.Ordinal) || f.Contains("basedata", StringComparison.Ordinal)
            || f == "root" || f == "base")
            return 120;

        if ((f.Contains("config", StringComparison.Ordinal) || c.Contains("config", StringComparison.Ordinal))
            && (f.Contains("resource", StringComparison.Ordinal) || f.Contains("item", StringComparison.Ordinal)
                || f.Contains("good", StringComparison.Ordinal) || f.Contains("res", StringComparison.Ordinal)
                || f.Contains("language", StringComparison.Ordinal) || f.Contains("localization", StringComparison.Ordinal)
                || f.Contains("lang", StringComparison.Ordinal)))
            return 110;

        if (f.Contains("stat", StringComparison.Ordinal) || f.Contains("economy", StringComparison.Ordinal)
            || f.Contains("policy", StringComparison.Ordinal) || f.Contains("tech", StringComparison.Ordinal)
            || f.Contains("loan", StringComparison.Ordinal) || f.Contains("city", StringComparison.Ordinal)
            || f.Contains("village", StringComparison.Ordinal) || f.Contains("colony", StringComparison.Ordinal)
            || f.Contains("battle", StringComparison.Ordinal) || f.Contains("combat", StringComparison.Ordinal)
            || f.Contains("party", StringComparison.Ordinal) || f.Contains("skill", StringComparison.Ordinal)
            || f.Contains("talent", StringComparison.Ordinal) || f.Contains("research", StringComparison.Ordinal)
            || f.Contains("rich", StringComparison.Ordinal) || f.Contains("trade", StringComparison.Ordinal)
            || f.Contains("attribute", StringComparison.Ordinal) || f.Contains("ability", StringComparison.Ordinal)
            || f.Contains("campaign", StringComparison.Ordinal) || f.Contains("career", StringComparison.Ordinal)
            || f.Contains("runtime", StringComparison.Ordinal) || f.Contains("profile", StringComparison.Ordinal)
            || f.Contains("progress", StringComparison.Ordinal) || f.Contains("save", StringComparison.Ordinal)
            || f.Contains("weapon", StringComparison.Ordinal) || f.Contains("relic", StringComparison.Ordinal)
            || f.Contains("deck", StringComparison.Ordinal) || f.Contains("dice", StringComparison.Ordinal)
            || (f.EndsWith("data", StringComparison.Ordinal) && !f.Contains("crash", StringComparison.Ordinal)
                && !f.Contains("replay", StringComparison.Ordinal) && !f.Contains("endturn", StringComparison.Ordinal)))
            return 80;

        int baseScore = IsPriorityChildFieldName(fieldName) || (!string.IsNullOrEmpty(childClsName) && IsPriorityChildFieldName(childClsName))
            ? 30 : 0;
        int priorBoost = Math.Max(
            RuntimePriorGuide.Default.ScoreOwnerTopologyBoost("unity_mono", fieldName),
            RuntimePriorGuide.Default.ScoreOwnerTopologyBoost("unity_mono", childClsName));
        return Math.Max(0, baseScore + priorBoost);
    }

    internal static List<T> SelectWithPerClassQuota<T>(
        IEnumerable<T> orderedItems,
        Func<T, string> classKey,
        int maxTargets,
        int perClassPass1 = 20)
    {
        var selected = new List<T>(Math.Min(maxTargets, 512));
        var overflow = new List<T>();
        var perClass = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in orderedItems)
        {
            if (selected.Count >= maxTargets) break;
            string key = classKey(item) ?? "";
            int count = perClass.GetValueOrDefault(key);
            if (count < perClassPass1)
            {
                selected.Add(item);
                perClass[key] = count + 1;
            }
            else if (overflow.Count < maxTargets)
            {
                overflow.Add(item);
            }
        }
        foreach (var item in overflow)
        {
            if (selected.Count >= maxTargets) break;
            selected.Add(item);
        }
        return selected;
    }

    internal static bool IsGenericContainerLeafName(string fieldName)
    {
        string low = fieldName.TrimStart('_').ToLowerInvariant();
        return low is "num" or "value" or "values" or "item" or "items" or "data"
            or "amount" or "amounts" or "count" or "counts" or "list" or "array" or "entries";
    }

    internal static bool IsPrimaryArrayForCoreState(string fieldName)
    {
        int br = fieldName.IndexOf('[');
        string baseName = (br > 0 ? fieldName[..br] : fieldName).ToLowerInvariant();
        if (baseName.Contains("market", StringComparison.Ordinal)
            || baseName.Contains("idle", StringComparison.Ordinal)
            || baseName.Contains("gathered", StringComparison.Ordinal)
            || baseName.Contains("prev", StringComparison.Ordinal)
            || baseName.Contains("lastseen", StringComparison.Ordinal)
            || baseName.Contains("bonus", StringComparison.Ordinal)
            || baseName.Contains("total", StringComparison.Ordinal))
            return false;
        return baseName.Contains("stat", StringComparison.Ordinal)
            || baseName.Contains("resource", StringComparison.Ordinal)
            || baseName.Contains("gold", StringComparison.Ordinal)
            || baseName.Contains("coin", StringComparison.Ordinal)
            || baseName.Contains("currency", StringComparison.Ordinal)
            || baseName.Contains("money", StringComparison.Ordinal)
            || baseName.Contains("health", StringComparison.Ordinal)
            || baseName.Contains("ammo", StringComparison.Ordinal)
            || baseName.Contains("attr", StringComparison.Ordinal);
    }

    internal static string? BuildUnityArrayElementLabel(
        string fieldName,
        string? ownerClassName,
        string? parentClassName,
        string? enumMemberName = null)
    {
        int br = fieldName.IndexOf('[');
        if (br <= 0 || !fieldName.EndsWith("]", StringComparison.Ordinal)) return null;
        string baseName = fieldName[..br];
        string indexPart = fieldName[br..];
        string low = baseName.TrimStart('_').ToLowerInvariant();

        string ctx = $"{parentClassName} {ownerClassName}".ToLowerInvariant();
        string scopePrefix = ctx.Contains("battle", StringComparison.Ordinal) || ctx.Contains("run", StringComparison.Ordinal)
            ? (low.Contains("stat", StringComparison.Ordinal) ? "" : "局内")
            : ctx.Contains("meta", StringComparison.Ordinal)
                ? "全局"
                : "";

        if (!string.IsNullOrWhiteSpace(enumMemberName))
        {
            string? elemZh = TranslateEnumElementName(enumMemberName);
            string displayElem = !string.IsNullOrWhiteSpace(elemZh) ? elemZh : enumMemberName;
            return string.IsNullOrEmpty(scopePrefix)
                ? $"推测：{displayElem}"
                : $"推测：{scopePrefix} · {displayElem}";
        }

        string? zh = low switch
        {
            "stats" or "stat" => "角色属性",
            "bonusstats" => "加成属性",
            "numresources" or "resources" => "资源数量",
            "totalresources" => "累计资源",
            "marketresources" => "市场资源",
            "numidleresources" => "挂机资源",
            "resourcesgathered" => "采集资源",
            "prevresources" => "前次资源",
            _ => SaveFieldTranslator.TranslateCompoundToken(baseName)
        };
        if (string.IsNullOrWhiteSpace(zh)) return null;

        return string.IsNullOrEmpty(scopePrefix)
            ? $"推测：{zh} {indexPart}"
            : $"推测：{scopePrefix} · {zh} {indexPart}";
    }

    internal static string? TranslateEnumElementName(string enumMemberName)
    {
        string low = enumMemberName.Trim().ToLowerInvariant();
        return low switch
        {
            "gold" or "coin" or "coins" => "金币",
            "wheat" or "grain" => "小麦",
            "wood" or "lumber" or "timber" => "木材",
            "stone" or "rock" => "石头",
            "gem" or "gems" or "jewel" => "宝石",
            "crystal" or "crystals" => "水晶",
            "iron" or "ore" => "铁矿",
            "coal" => "煤炭",
            "food" => "食物",
            "water" => "水分",
            "fuel" => "燃料",
            "mana" or "mp" => "法力",
            "health" or "hp" => "生命",
            "endurance" => "耐力",
            "strength" or "str" => "力量",
            "leadership" => "领导力",
            "speed" or "spd" => "速度",
            "dexterity" or "dex" or "agility" or "agi" => "敏捷",
            "intelligence" or "intellect" or "int" => "智力",
            "vitality" or "vit" => "体力",
            "constitution" or "con" => "体质",
            "wisdom" or "wis" => "智慧",
            "charisma" or "cha" => "魅力",
            "luck" or "lck" => "幸运",
            "perception" or "per" => "感知",
            "armor" or "defense" or "defence" => "防御",
            "attack" or "damage" or "power" => "攻击",
            _ => SaveFieldTranslator.TranslateCompoundToken(enumMemberName)
        };
    }

    internal static Godot4TrialTarget? BuildManagedScalarTarget(
        BoundedReader reader,
        string identity,
        IReadOnlyList<Godot4MemoryGuard> guards,
        ulong fieldAddress,
        byte monoType,
        string targetType,
        double minimum,
        double maximum,
        bool integerOnly,
        string imageName,
        string fullName,
        string fieldName,
        string sourceLabel,
        string groupLabel,
        string runtimeTitle,
        ulong referenceObj,
        int evidenceRank,
        string fingerprint,
        bool canEdit,
        string? ownerClassName = null,
        string? cleanSourcePath = null,
        string? parentClassName = null,
        string? arrayElementKey = null,
        UnityObscuredCodec.ObscuredBinding? obscured = null,
        bool isLocalPlayerEntity = false)
    {
        byte[]? raw;
        string formatted;
        IReadOnlyList<Godot4MemoryGuard> effectiveGuards = guards;
        ulong effectiveFieldAddress = fieldAddress;
        if (obscured is { } ob)
        {
            if (!UnityObscuredCodec.TryDecode(reader, ob, out formatted, out raw, out _))
                return null;
            effectiveFieldAddress = ob.HiddenValueAddress;
            // Keep object/owner/vtable guards intact without pinning volatile currentCryptoKey so key-rotation-safe live locking works.
            effectiveGuards = guards;
        }
        else
        {
            int size = ScalarByteSize(targetType);
            raw = reader.Raw(fieldAddress, size);
            if (raw == null || raw.Length != size)
                return null;

            if (!TryFormatScalar(monoType, targetType, raw, out formatted))
                return null;
        }

        bool isBuiltinToggle = IsBuiltinGameplayToggle(ownerClassName, fieldName, targetType);
        bool isPeriodicStatsOwner = !string.IsNullOrWhiteSpace(ownerClassName)
            && (ownerClassName.Contains("MonthStats", StringComparison.OrdinalIgnoreCase)
                || ownerClassName.Contains("MonthlyStats", StringComparison.OrdinalIgnoreCase)
                || ownerClassName.Contains("YearStats", StringComparison.OrdinalIgnoreCase)
                || ownerClassName.Contains("YearlyStats", StringComparison.OrdinalIgnoreCase)
                || ownerClassName.Contains("DailyStats", StringComparison.OrdinalIgnoreCase)
                || ownerClassName.Contains("CumulativeLevelStats", StringComparison.OrdinalIgnoreCase)
                || ownerClassName.Contains("HistoryStats", StringComparison.OrdinalIgnoreCase));
        string scope = isBuiltinToggle ? "游戏开关"
            : (isPeriodicStatsOwner || IsLikelyDerivedFieldName(fieldName)) ? "派生缓存" : "源头属性";
        bool isNumeric = targetType != "Bool";
        string topology = IsVisualOrAudioNoiseField(fieldName) ? "tool"
            : isLocalPlayerEntity ? "player_core"
            : InferUnityClassTopology(ownerClassName, parentClassName);
        string ownerToken = string.IsNullOrWhiteSpace(ownerClassName)
            ? ""
            : new string(ownerClassName.ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).Take(64).ToArray());
        var structure = ownerToken.Length == 0
            ? null
            : new AttributeStructure(ownerToken, topology, scope == "派生缓存" ? "cache" : "runtime", false, false);
        string cleanSource = !string.IsNullOrWhiteSpace(cleanSourcePath) ? cleanSourcePath : sourceLabel;
        // Scale 0..115 internal priority onto 0..12 so AttributeRankingEngine preserves tool vs gameplay separation.
        int scaledRank = topology == "tool" ? Math.Clamp(evidenceRank / 20, 0, 2)
            : Math.Clamp((int)Math.Round(evidenceRank / 9.0), 1, 12);

        string displayLabel = fieldName;
        string resolvedGroup = groupLabel;
        if (isBuiltinToggle)
        {
            scaledRank = Math.Max(scaledRank, 18);
            resolvedGroup = "核心状态";
        }
        bool isArrayElement = fieldName.EndsWith("]", StringComparison.Ordinal) && fieldName.Contains('[', StringComparison.Ordinal);
        if (!isBuiltinToggle && isArrayElement && topology != "tool")
        {
            string? arrayLabel = BuildUnityArrayElementLabel(fieldName, ownerClassName, parentClassName, arrayElementKey);
            if (!string.IsNullOrEmpty(arrayLabel))
            {
                displayLabel = arrayLabel;
                if (groupLabel != "Mono 活跃实例" && isNumeric && scope != "派生缓存"
                    && scaledRank >= 10 && topology is "player_core" or "player_child" or "player_nested"
                    && IsPrimaryArrayForCoreState(fieldName))
                {
                    resolvedGroup = "核心状态";
                }
                else if (groupLabel != "Mono 活跃实例" && isNumeric && scaledRank >= 8)
                {
                    resolvedGroup = "主要";
                }
            }
        }

        if (!isBuiltinToggle && !isArrayElement && !string.IsNullOrWhiteSpace(arrayElementKey)
            && isNumeric && scope != "派生缓存" && scaledRank >= 11 && topology != "tool")
        {
            resolvedGroup = "主要";
        }
        string note = obscured != null
            ? $"加密结构体自动解码读写 · Unity {runtimeTitle} ({imageName} · {sourceLabel} · 零注入)"
            : isBuiltinToggle
                ? $"推测：游戏内置开关（待实机确认）· Unity {runtimeTitle} ({imageName} · {sourceLabel} · 零注入)"
                : scope == "派生缓存"
                    ? $"派生缓存（易被游戏重算 · 建议配合改源头或开启锁定）· Unity {runtimeTitle} ({imageName} · {sourceLabel} · 零注入)"
                    : $"Unity {runtimeTitle} 托管字段（{imageName} · {sourceLabel} · 零注入安全读写）";

        bool allowLock = canEdit;
        var field = new EngineAttribute(
            fullName,
            formatted,
            targetType,
            Label: displayLabel,
            Note: note,
            CanTrialWrite: canEdit,
            SourceName: cleanSource,
            Group: resolvedGroup,
            ReferenceObjectId: referenceObj != 0 ? $"0x{referenceObj:X}" : "",
            EditScope: isBuiltinToggle ? "游戏开关" : (canEdit ? scope : ""),
            EvidenceRank: scaledRank,
            WriteUnavailableReason: "",
            CanLock: allowLock)
        {
            Structure = structure,
            ShowInQuickPanel = isBuiltinToggle || (canEdit && scaledRank >= 8 && topology != "tool"),
            LiveLockTarget = allowLock && isNumeric && obscured == null,
            RevertProne = canEdit && scope == "派生缓存",
            ActionPolicyReason = canEdit && scope == "派生缓存" ? $"{runtimeTitle} 派生统计字段易被重算覆盖，仅保留锁定开关" : null
        };

        var storage = new Godot4Storage(effectiveFieldAddress, raw, field, ContextGuards: effectiveGuards);
        var trial = new Godot4TrialTarget(identity, fingerprint, storage, minimum, maximum, integerOnly);
        return trial with
        {
            Storage = storage with
            {
                Field = field with { StorageBinding = canEdit ? Godot4Trial.StorageBinding(trial) : null }
            }
        };
    }

    static void CollectSingletonInstanceFields(
        BoundedReader reader, MonoLayout layout,
        string imageName, string staticClass, string staticNs, string singletonFieldName,
        ulong staticSlotAddr, ulong objPtr, ulong objVtable, ulong objKlass,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName = null, ulong parentStaticSlotAddr = 0, ulong parentObjAddr = 0, int nestedDepth = 0,
        HashSet<ulong>? visitedObjects = null,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards = null,
        MonoParallelNameCatalog? nameCatalog = null,
        MonoInventoryCollector? invCollector = null,
        MonoDotsContext? dotsCtx = null,
        List<UnitySelectionTracker.WatchedSelectionSlot>? selectionSlots = null,
        bool isLocalPlayerEntity = false)
    {
        visitedObjects ??= new HashSet<ulong>();
        visitedObjects.Add(objPtr);
        if (!isLocalPlayerEntity && IsMonoUiViewClass(reader, layout, objKlass, staticClass))
            return;
        ulong currentKlass = objKlass;
        var seenFields = new HashSet<string>(StringComparer.Ordinal);
        var pendingChildren = new List<(string FieldName, ulong ChildRefAddr, ulong ChildPtr, ulong ChildVtable, ulong ChildKlass, string ObjClsName, string ObjClsNs, int Priority)>();
        ulong dotsEntityMgrAddr = 0;
        List<(string FieldName, ulong Addr, string ObjClsName, string ObjClsNs, string MemberPath)>? pendingDotsEntities = null;
        for (int depth = 0; depth < 3 && BoundedReader.Pointer(currentKlass) && specs.Count < maxCount; depth++)
        {
            string? objClsName = ReadCString(reader,
                TryReadU64(reader, currentKlass + (uint)layout.ClassNameOffset, out ulong ocn) ? ocn : 0, 128);
            string objClsNs = ReadCString(reader,
                TryReadU64(reader, currentKlass + (uint)layout.ClassNamespaceOffset, out ulong ocns) ? ocns : 0, 128) ?? "";
            if (string.IsNullOrWhiteSpace(objClsName) || IsNoiseNamespace(objClsNs))
                break;

            if (TryReadMonoClassFieldCount(reader, layout, currentKlass, out int fCount)
                && fCount > 0 && fCount <= 1024
                && TryReadU64(reader, currentKlass + (uint)layout.ClassFieldsOffset, out ulong fBase)
                && BoundedReader.Pointer(fBase))
            {
                string memberPath = parentClassName != null
                    ? $"{parentClassName}.{singletonFieldName}"
                    : $"{staticClass}.{singletonFieldName}";
                string? nestedHint = parentClassName != null ? singletonFieldName : null;

                for (int i = 0; i < fCount && specs.Count < maxCount; i++)
                {
                    ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != currentKlass)
                        break;
                    if (!TryReadU64(reader, fPtr, out ulong typePtr) || !BoundedReader.Pointer(typePtr))
                        continue;
                    if (!TryReadU16(reader, typePtr + (uint)layout.TypeAttrsOffset, out ushort attrs))
                        continue;
                    if ((attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0)
                        continue;
                    bool isInitOnly = (attrs & FieldAttrInitOnly) != 0;
                    if (!TryReadI8(reader, typePtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0)
                        continue;
                    if (isInitOnly && (byte)tk is not (MonoTypeClass or MonoTypeGenericInst or MonoTypeSzArray))
                        continue;
                    if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff)
                        || fOff < MonoObjectHeaderBytes || fOff >= 0x10000)
                        continue;

                    string fieldName = NormalizeFieldName(
                        ReadCString(reader, TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 96));
                    if (string.IsNullOrEmpty(fieldName) || IsCompilerGeneratedNoise(fieldName) || !seenFields.Add(fieldName))
                        continue;

                    if (MapScalarType((byte)tk) is { } scalarInfo)
                    {
                        bool builtinToggle = IsBuiltinGameplayToggle(objClsName, fieldName, scalarInfo.TargetType);
                        if (!builtinToggle && specs.Count >= 4096
                            && (IsVisualOrAudioNoiseField(fieldName) || InferUnityClassTopology(objClsName, parentClassName) == "tool"))
                            continue;
                        var builtSpec = BuildSpec(
                            objKlass, objVtable, staticSlotAddr, objPtr, objVtable, objPtr + (uint)fOff,
                            imageName, objClsName, objClsNs, fieldName, memberPath,
                            (byte)tk, scalarInfo, parentClassName, parentStaticSlotAddr, parentObjAddr,
                            extraChainGuards);
                        if (isLocalPlayerEntity && !IsVisualOrAudioNoiseField(fieldName))
                        {
                            builtSpec = builtSpec with
                            {
                                IsLocalPlayerEntity = true,
                                EvidenceRank = Math.Min(120, builtSpec.EvidenceRank + 18)
                            };
                        }
                        specs.Add(builtSpec);
                    }
                    else if ((byte)tk == MonoTypeValueType && !IsVisualOrAudioNoiseField(fieldName))
                    {
                        if (dotsCtx != null && nestedDepth <= 2 && layout.TypeDataOffset >= 0
                            && TryReadU64(reader, typePtr + (uint)layout.TypeDataOffset, out ulong vtKlass) && BoundedReader.Pointer(vtKlass))
                        {
                            string? vtName = ReadCString(reader, TryReadU64(reader, vtKlass + (uint)layout.ClassNameOffset, out ulong vtn) ? vtn : 0, 64);
                            string vtNs = ReadCString(reader, TryReadU64(reader, vtKlass + (uint)layout.ClassNamespaceOffset, out ulong vtns) ? vtns : 0, 64) ?? "";
                            if (vtNs == "Unity.Entities")
                            {
                                if (vtName == "EntityManager")
                                {
                                    dotsEntityMgrAddr = objPtr + (uint)fOff;
                                    continue;
                                }
                                if (vtName == "Entity" && IsRelevantDotsEntityField(fieldName))
                                {
                                    pendingDotsEntities ??= new();
                                    if (pendingDotsEntities.Count < 4)
                                        pendingDotsEntities.Add((fieldName, objPtr + (uint)fOff, objClsName, objClsNs, memberPath));
                                    continue;
                                }
                            }
                        }
                        TryCollectMonoValueTypeFields(
                            reader, layout, imageName, objClsName, objClsNs, memberPath, fieldName,
                            typePtr, objPtr + (uint)fOff, objKlass, objVtable, staticSlotAddr, objPtr, objVtable,
                            specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                            extraChainGuards);
                    }
                    else if ((byte)tk == MonoTypeSzArray && !IsVisualOrAudioNoiseField(fieldName))
                    {
                        if (invCollector != null)
                        {
                            var instGuards = BuildMonoInstanceBaseGuards(staticSlotAddr, objPtr, objVtable, extraChainGuards);
                            TryCollectMonoArrayInventory(
                                reader, layout, objClsName, fieldName, objPtr + (uint)fOff, instGuards, invCollector, nameCatalog);
                        }
                        if (nameCatalog != null)
                            TryHarvestMonoSettingsNameArray(reader, layout, objClsName, fieldName, objPtr + (uint)fOff, nameCatalog);
                        TryCollectMonoPrimitiveArrayElements(
                            reader, layout, imageName, objClsName, objClsNs, memberPath, fieldName,
                            objKlass, objVtable, staticSlotAddr, objPtr, objVtable, objPtr + (uint)fOff,
                            specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                            nestedMemberHint: nestedHint);
                        if (nameCatalog != null)
                        {
                            TryCollectMonoCompositeArrayElements(
                                reader, layout, imageName, objClsName, objClsNs, memberPath, fieldName,
                                objKlass, objVtable, staticSlotAddr, objPtr, objVtable, objPtr + (uint)fOff,
                                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                                extraChainGuards, nameCatalog);
                        }
                        TryCollectMonoEntityArray(
                            reader, layout, imageName, objClsName, objClsNs, memberPath, fieldName,
                            objKlass, objVtable, staticSlotAddr, objPtr, objVtable, objPtr + (uint)fOff,
                            specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                            nestedDepth, visitedObjects, extraChainGuards, nameCatalog);
                    }
                    else if ((byte)tk is MonoTypeClass or MonoTypeGenericInst && !IsVisualOrAudioNoiseField(fieldName))
                    {
                        ulong childRefAddr = objPtr + (uint)fOff;
                        if (selectionSlots != null && UnitySelectionTracker.IsSelectionPointerField(objClsName, fieldName))
                        {
                            var selGuards = BuildMonoInstanceBaseGuards(staticSlotAddr, objPtr, objVtable, extraChainGuards);
                            UnitySelectionTracker.TryRecordWatchedSlot(
                                selectionSlots, imageName, objClsName, fieldName, childRefAddr, selGuards);
                        }
                        if (!TryReadU64(reader, childRefAddr, out ulong childPtr)
                            || !BoundedReader.Pointer(childPtr) || childPtr == objPtr)
                            continue;
                        if (!TryReadU64(reader, childPtr, out ulong childVtable) || !BoundedReader.Pointer(childVtable))
                            continue;
                        if (!TryReadU64(reader, childVtable, out ulong childKlass) || !BoundedReader.Pointer(childKlass))
                            continue;
                        string? childClsName = ReadCString(reader,
                            TryReadU64(reader, childKlass + (uint)layout.ClassNameOffset, out ulong ccn) ? ccn : 0, 128);
                        string childClsNs = ReadCString(reader,
                            TryReadU64(reader, childKlass + (uint)layout.ClassNamespaceOffset, out ulong ccns) ? ccns : 0, 128) ?? "";
                        if (IsGenericListClass(childClsName, childClsNs))
                        {
                            if (invCollector != null)
                            {
                                var instGuards = BuildMonoInstanceBaseGuards(staticSlotAddr, objPtr, objVtable, extraChainGuards);
                                TryCollectMonoListInventory(
                                    reader, layout, objClsName, fieldName,
                                    childRefAddr, childPtr, childVtable, childKlass, instGuards, invCollector, nameCatalog);
                            }
                            TryCollectMonoGenericListElements(
                                reader, layout, imageName, objClsName, objClsNs, memberPath, fieldName,
                                objKlass, objVtable, staticSlotAddr, objPtr, objVtable,
                                childRefAddr, childPtr, childVtable, childKlass,
                                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                                nestedMemberHint: nestedHint);
                            TryCollectMonoServiceOrEntityCollection(
                                reader, layout, imageName, objClsName, objClsNs, memberPath, fieldName,
                                objKlass, objVtable, staticSlotAddr, objPtr, objVtable,
                                childRefAddr, childPtr, childVtable, childKlass, childClsName ?? "", childClsNs,
                                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                                nestedDepth, visitedObjects, extraChainGuards, nameCatalog);
                            continue;
                        }
                        if (IsGenericDictionaryClass(childClsName, childClsNs))
                        {
                            if (invCollector != null)
                            {
                                var instGuards = BuildMonoInstanceBaseGuards(staticSlotAddr, objPtr, objVtable, extraChainGuards);
                                TryCollectMonoDictionaryInventory(
                                    reader, layout, objClsName, fieldName,
                                    childRefAddr, childPtr, childVtable, childKlass, instGuards, invCollector, nameCatalog);
                            }
                            if (nameCatalog != null)
                            {
                                TryHarvestMonoConfigIdNameDictionary(reader, layout, objClsName, fieldName, childPtr, childKlass, nameCatalog);
                                TryHarvestMonoConfigLocalizationDictionary(reader, layout, objClsName, childPtr, childKlass, nameCatalog);
                            }
                            TryCollectMonoGenericDictionaryElements(
                                reader, layout, imageName, objClsName, objClsNs, memberPath, fieldName,
                                objKlass, objVtable, staticSlotAddr, objPtr, objVtable,
                                childRefAddr, childPtr, childVtable, childKlass,
                                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                                nestedMemberHint: nestedHint, extraChainGuards: extraChainGuards);
                            TryCollectMonoObjectKeyPrimitiveDictionary(
                                reader, layout, imageName, objClsName, objClsNs, memberPath, fieldName,
                                objKlass, objVtable, staticSlotAddr, objPtr, objVtable,
                                childRefAddr, childPtr, childVtable, childKlass, childClsName ?? "", childClsNs,
                                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                                extraChainGuards);
                            TryCollectMonoBoxedScalarDictionary(
                                reader, layout, imageName, objClsName, objClsNs, memberPath, fieldName,
                                objKlass, objVtable, staticSlotAddr, objPtr, objVtable,
                                childRefAddr, childPtr, childVtable, childKlass,
                                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                                extraChainGuards);
                            TryCollectMonoSmallContainerDictionaryValues(
                                reader, layout, imageName, objClsName, objClsNs, memberPath, fieldName,
                                staticSlotAddr, objPtr,
                                childRefAddr, childPtr, childVtable, childKlass,
                                specs, maxCount, parentClassName, nestedDepth, visitedObjects, extraChainGuards, nameCatalog);
                            TryCollectMonoServiceOrEntityCollection(
                                reader, layout, imageName, objClsName, objClsNs, memberPath, fieldName,
                                objKlass, objVtable, staticSlotAddr, objPtr, objVtable,
                                childRefAddr, childPtr, childVtable, childKlass, childClsName ?? "", childClsNs,
                                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                                nestedDepth, visitedObjects, extraChainGuards, nameCatalog);
                            continue;
                        }
                        if (!string.IsNullOrWhiteSpace(childClsName)
                            && TryCollectMonoObjectKeyPrimitiveDictionary(
                                reader, layout, imageName, objClsName, objClsNs, memberPath, fieldName,
                                objKlass, objVtable, staticSlotAddr, objPtr, objVtable,
                                childRefAddr, childPtr, childVtable, childKlass, childClsName, childClsNs,
                                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                                extraChainGuards))
                        {
                            continue;
                        }
                        if (!string.IsNullOrWhiteSpace(childClsName) && IsMonoEntityListField(fieldName))
                        {
                            TryCollectMonoServiceOrEntityCollection(
                                reader, layout, imageName, objClsName, objClsNs, memberPath, fieldName,
                                objKlass, objVtable, staticSlotAddr, objPtr, objVtable,
                                childRefAddr, childPtr, childVtable, childKlass, childClsName, childClsNs,
                                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                                nestedDepth, visitedObjects, extraChainGuards, nameCatalog);
                            continue;
                        }
                        bool knownWrapper = IsReactiveScalarWrapperClass(childClsName);
                        if (knownWrapper || IsPotentialCustomScalarWrapper(fieldName, childClsName))
                        {
                            bool unwrapped = TryCollectMonoReactiveScalarWrapper(
                                reader, layout, imageName, objClsName, objClsNs, memberPath, fieldName,
                                objKlass, objVtable, staticSlotAddr, objPtr, objVtable,
                                childRefAddr, childPtr, childVtable, childKlass,
                                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                                extraChainGuards, requireStrictSingleValueWrapper: !knownWrapper);
                            if (knownWrapper || unwrapped)
                                continue;
                        }
                        if (!string.IsNullOrWhiteSpace(childClsName)
                            && (childClsName.Contains("Dictionary", StringComparison.OrdinalIgnoreCase)
                                || childClsName.Contains("Random", StringComparison.OrdinalIgnoreCase)
                                || childClsName.Contains("HashSet", StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }
                        if (nestedDepth >= 4 || pendingChildren.Count >= 192 || visitedObjects.Contains(childPtr))
                            continue;
                        if (string.IsNullOrWhiteSpace(childClsName) || IsCompilerGeneratedNoise(childClsName)
                            || IsNoiseNamespace(childClsNs) || InferUnityClassTopology(childClsName) == "tool"
                            || IsMonoUiViewClass(reader, layout, childKlass, childClsName))
                            continue;
                        int childPriority = ScoreMonoChildField(fieldName, childClsName);
                        if (nestedDepth >= 1 && childPriority <= 0)
                            continue;
                        pendingChildren.Add((fieldName, childRefAddr, childPtr, childVtable, childKlass, objClsName, objClsNs, childPriority));
                    }
                }
            }

            if (layout.ClassParentOffset < 0 || !TryReadU64(reader, currentKlass + (uint)layout.ClassParentOffset, out ulong parent))
                break;
            currentKlass = parent;
        }

        if (dotsCtx != null && dotsEntityMgrAddr != 0 && pendingDotsEntities != null && specs.Count < maxCount)
        {
            foreach (var de in pendingDotsEntities)
            {
                if (specs.Count >= maxCount) break;
                TryCollectMonoDotsEntityFields(
                    reader, layout, dotsCtx, imageName, de.ObjClsName, de.ObjClsNs, de.MemberPath,
                    de.FieldName, dotsEntityMgrAddr, de.Addr,
                    objKlass, objVtable, staticSlotAddr, objPtr, objVtable,
                    specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr, extraChainGuards);
            }
        }

        if (pendingChildren.Count > 0 && specs.Count < maxCount)
        {
            int expandCap = nestedDepth == 0 ? 24 : 20;
            IReadOnlyList<Godot4MemoryGuard>? nextExtraGuards = extraChainGuards;
            if (nestedDepth >= 1 && parentStaticSlotAddr != 0 && parentObjAddr != 0)
            {
                var chain = new List<Godot4MemoryGuard>((extraChainGuards?.Count ?? 0) + 1);
                if (extraChainGuards != null) chain.AddRange(extraChainGuards);
                byte[] gpBytes = new byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(gpBytes, parentObjAddr);
                chain.Add(new Godot4MemoryGuard(parentStaticSlotAddr, gpBytes));
                nextExtraGuards = chain;
            }
            int expanded = 0;
            foreach (var child in pendingChildren.OrderByDescending(static c => c.Priority))
            {
                if (expanded >= expandCap || specs.Count >= maxCount) break;
                if (!visitedObjects.Add(child.ChildPtr)) continue;
                expanded++;
                CollectSingletonInstanceFields(
                    reader, layout, imageName, child.ObjClsName, child.ObjClsNs, child.FieldName,
                    child.ChildRefAddr, child.ChildPtr, child.ChildVtable, child.ChildKlass, specs, maxCount,
                    staticClass, staticSlotAddr, objPtr, nestedDepth + 1, visitedObjects, nextExtraGuards, nameCatalog, invCollector, dotsCtx, selectionSlots);
            }
        }
    }

    static List<Godot4MemoryGuard> BuildMonoInstanceBaseGuards(
        ulong staticSlotAddr, ulong objPtr, ulong objVtable, IReadOnlyList<Godot4MemoryGuard>? extraChainGuards)
    {
        var list = new List<Godot4MemoryGuard>((extraChainGuards?.Count ?? 0) + 2);
        if (extraChainGuards != null) list.AddRange(extraChainGuards);
        if (staticSlotAddr != 0) AddU64Guard(list, staticSlotAddr, objPtr);
        if (objPtr != 0 && objVtable != 0) AddU64Guard(list, objPtr, objVtable);
        return list;
    }

    static void TryCollectMonoValueTypeFields(
        BoundedReader reader, MonoLayout layout,
        string imageName, string ownerClsName, string ownerClsNs, string? singletonMember, string structFieldName,
        ulong typePtr, ulong structBaseAddr,
        ulong ownerKlass, ulong ownerVtable, ulong staticSlotAddr, ulong objPtr, ulong objVtable,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards,
        int structDepth = 0)
    {
        if (specs.Count >= maxCount || structDepth > 2 || layout.TypeDataOffset < 0) return;
        if (!TryReadU64(reader, typePtr + (uint)layout.TypeDataOffset, out ulong structKlass)
            || !BoundedReader.Pointer(structKlass))
            return;
        if (IsMonoEnumClass(reader, layout, structKlass, out _))
            return;
        string? structClsName = ReadCString(reader,
            TryReadU64(reader, structKlass + (uint)layout.ClassNameOffset, out ulong scn) ? scn : 0, 128);
        string structClsNs = ReadCString(reader,
            TryReadU64(reader, structKlass + (uint)layout.ClassNamespaceOffset, out ulong scns) ? scns : 0, 128) ?? "";
        if (UnityObscuredCodec.TryClassifyStructName(structClsName) is { } obscuredKind)
        {
            TryCollectMonoObscuredStructField(
                reader, layout, imageName, ownerClsName, ownerClsNs, singletonMember, structFieldName,
                structClsName, structKlass, structBaseAddr, obscuredKind,
                ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable,
                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr, extraChainGuards);
            return;
        }
        if (!IsSkippedValueTypeStruct(structClsName, structClsNs)
            && TryCollectMonoObscuredStructField(
                reader, layout, imageName, ownerClsName, ownerClsNs, singletonMember, structFieldName,
                structClsName, structKlass, structBaseAddr, obscuredKind: null,
                ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable,
                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr, extraChainGuards))
        {
            return;
        }
        if (string.Equals(structClsName, "BigInteger", StringComparison.Ordinal)
            && string.Equals(structClsNs, "System.Numerics", StringComparison.Ordinal))
        {
            TryCollectMonoBigIntegerField(
                reader, layout, imageName, ownerClsName, ownerClsNs, singletonMember, structFieldName,
                structKlass, structBaseAddr,
                ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable,
                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr, extraChainGuards);
            return;
        }
        if (string.Equals(structClsName, "Decimal", StringComparison.Ordinal)
            && string.Equals(structClsNs, "System", StringComparison.Ordinal))
        {
            TryCollectMonoDecimalField(
                reader, layout, imageName, ownerClsName, ownerClsNs, singletonMember, structFieldName,
                structKlass, structBaseAddr,
                ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable,
                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr, extraChainGuards);
            return;
        }
        if (TryCollectMonoBigDoubleField(
                reader, layout, imageName, ownerClsName, ownerClsNs, singletonMember, structFieldName,
                structKlass, structBaseAddr,
                ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable,
                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr, extraChainGuards))
        {
            return;
        }
        if (IsSkippedValueTypeStruct(structClsName, structClsNs))
            return;
        if (!TryReadMonoClassFieldCount(reader, layout, structKlass, out int subCount)
            || subCount <= 0 || subCount > 192)
            return;
        if (!TryReadU64(reader, structKlass + (uint)layout.ClassFieldsOffset, out ulong subBase)
            || !BoundedReader.Pointer(subBase))
            return;

        int added = 0;
        for (int j = 0; j < subCount && added < 48 && specs.Count < maxCount; j++)
        {
            ulong sfPtr = subBase + (ulong)(j * layout.FieldStructSize);
            if (!TryReadU64(reader, sfPtr + (uint)layout.FieldParentOffset, out ulong sfParent) || sfParent != structKlass)
                break;
            if (!TryReadU64(reader, sfPtr, out ulong subTypePtr) || !BoundedReader.Pointer(subTypePtr))
                continue;
            if (!TryReadU16(reader, subTypePtr + (uint)layout.TypeAttrsOffset, out ushort subAttrs))
                continue;
            if ((subAttrs & (FieldAttrStatic | FieldAttrLiteral | FieldAttrInitOnly)) != 0)
                continue;
            if (!TryReadI8(reader, subTypePtr + (uint)layout.TypeKindOffset, out sbyte subTk) || subTk <= 0)
                continue;
            if (!TryReadI32(reader, sfPtr + (uint)layout.FieldOffsetOffset, out int subOff)
                || subOff < MonoObjectHeaderBytes || subOff >= 0x400)
                continue;

            string subName = NormalizeFieldName(
                ReadCString(reader, TryReadU64(reader, sfPtr + (uint)layout.FieldNameOffset, out ulong sfnPtr) ? sfnPtr : 0, 64));
            if (string.IsNullOrEmpty(subName) || IsCompilerGeneratedNoise(subName) || IsVisualOrAudioNoiseField(subName))
                continue;

            ulong liveAddr = structBaseAddr + (uint)(subOff - MonoObjectHeaderBytes);
            string compositeField = $"{structFieldName}.{subName}";
            if (MapScalarType((byte)subTk) is { } subScalar)
            {
                specs.Add(BuildSpec(
                    ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable, liveAddr,
                    imageName, ownerClsName, ownerClsNs, compositeField, singletonMember,
                    (byte)subTk, subScalar, parentClassName, parentStaticSlotAddr, parentObjAddr,
                    extraChainGuards));
                added++;
            }
            else if ((byte)subTk == MonoTypeValueType && structDepth < 2)
            {
                int before = specs.Count;
                TryCollectMonoValueTypeFields(
                    reader, layout, imageName, ownerClsName, ownerClsNs, singletonMember, compositeField,
                    subTypePtr, liveAddr, ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable,
                    specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                    extraChainGuards, structDepth + 1);
                added += Math.Max(0, specs.Count - before);
            }
            else if ((byte)subTk is MonoTypeClass or MonoTypeGenericInst
                && TryReadU64(reader, liveAddr, out ulong subRefPtr) && BoundedReader.Pointer(subRefPtr)
                && TryReadU64(reader, subRefPtr, out ulong subRefVt) && BoundedReader.Pointer(subRefVt)
                && TryReadU64(reader, subRefVt, out ulong subRefKlass) && BoundedReader.Pointer(subRefKlass))
            {
                string? subRefCls = ReadCString(reader, TryReadU64(reader, subRefKlass + (uint)layout.ClassNameOffset, out ulong rcn) ? rcn : 0, 128);
                bool knownWrap = IsReactiveScalarWrapperClass(subRefCls);
                if ((knownWrap || IsPotentialCustomScalarWrapper(subName, subRefCls))
                    && TryCollectMonoReactiveScalarWrapper(
                        reader, layout, imageName, ownerClsName, ownerClsNs, singletonMember, compositeField,
                        ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable,
                        liveAddr, subRefPtr, subRefVt, subRefKlass,
                        specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                        extraChainGuards, requireStrictSingleValueWrapper: !knownWrap))
                {
                    added++;
                }
            }
        }
    }

    static bool TryCollectMonoObscuredStructField(
        BoundedReader reader, MonoLayout layout,
        string imageName, string ownerClsName, string ownerClsNs, string? singletonMember, string structFieldName,
        string? structClsName, ulong structKlass, ulong structBaseAddr, UnityObscuredCodec.ObscuredKind? obscuredKind,
        ulong ownerKlass, ulong ownerVtable, ulong staticSlotAddr, ulong objPtr, ulong objVtable,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards)
    {
        if (specs.Count >= maxCount) return false;
        int maxSub = obscuredKind.HasValue ? 32 : 12;
        if (!TryReadMonoClassFieldCount(reader, layout, structKlass, out int subCount)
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
            if (!TryReadU64(reader, sfPtr, out ulong subTypePtr) || !BoundedReader.Pointer(subTypePtr))
                continue;
            if (!TryReadU16(reader, subTypePtr + (uint)layout.TypeAttrsOffset, out ushort subAttrs)
                || (subAttrs & (FieldAttrStatic | FieldAttrLiteral)) != 0)
                continue;
            if (!TryReadI8(reader, subTypePtr + (uint)layout.TypeKindOffset, out sbyte subTk) || subTk <= 0)
                continue;
            if (!TryReadI32(reader, sfPtr + (uint)layout.FieldOffsetOffset, out int subOff)
                || subOff < MonoObjectHeaderBytes || subOff >= 0x100)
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

        if (keyOff < MonoObjectHeaderBytes || hiddenOff < MonoObjectHeaderBytes)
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
            CryptoKeyAddress: structBaseAddr + (uint)(keyOff - MonoObjectHeaderBytes),
            HiddenValueAddress: structBaseAddr + (uint)(hiddenOff - MonoObjectHeaderBytes),
            FakeValueAddress: fakeOff >= MonoObjectHeaderBytes ? structBaseAddr + (uint)(fakeOff - MonoObjectHeaderBytes) : 0,
            FakeValueActiveAddress: fakeActiveOff >= MonoObjectHeaderBytes ? structBaseAddr + (uint)(fakeActiveOff - MonoObjectHeaderBytes) : 0,
            InitedAddress: initedOff >= MonoObjectHeaderBytes ? structBaseAddr + (uint)(initedOff - MonoObjectHeaderBytes) : 0,
            IsActkBoolLayout: isActkBool,
            HasIntegrityHash: hasIntegrityHash);
        if (!UnityObscuredCodec.TryDecode(reader, binding, out _, out _, out _))
            return false;

        var desc = UnityObscuredCodec.ScalarDescriptor(resolvedKind);
        byte monoType = resolvedKind switch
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
            ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable, binding.HiddenValueAddress,
            imageName, ownerClsName, ownerClsNs, structFieldName, singletonMember,
            monoType, desc, parentClassName, parentStaticSlotAddr, parentObjAddr,
            extraChainGuards, obscured: binding));
        return true;
    }

    static bool TryCollectMonoReactiveScalarWrapper(
        BoundedReader reader, MonoLayout layout,
        string imageName, string ownerClsName, string ownerClsNs, string? singletonMember, string ownerFieldName,
        ulong ownerKlass, ulong ownerVtable, ulong staticSlotAddr, ulong objPtr, ulong objVtable,
        ulong wrapperSlotAddr, ulong wrapperPtr, ulong wrapperVtable, ulong wrapperKlass,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards,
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
            if (TryReadMonoClassFieldCount(reader, layout, cur, out int fCount)
                && fCount > 0 && fCount <= 64
                && TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fBase)
                && BoundedReader.Pointer(fBase))
            {
                for (int i = 0; i < fCount; i++)
                {
                    ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != cur)
                        break;
                    if (!TryReadU64(reader, fPtr, out ulong tPtr) || !BoundedReader.Pointer(tPtr))
                        continue;
                    if (!TryReadU16(reader, tPtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                        || (attrs & (FieldAttrStatic | FieldAttrLiteral | FieldAttrInitOnly)) != 0)
                        continue;
                    if (!TryReadI8(reader, tPtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0)
                        continue;
                    if (MapScalarType((byte)tk) is not { } sc)
                        continue;
                    if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff)
                        || fOff < MonoObjectHeaderBytes || fOff >= 0x400)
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

        if (bestScore <= 0 || bestOff < MonoObjectHeaderBytes)
            return false;
        if (requireStrictSingleValueWrapper && (bestScore < 80 || distinctGameplayScalars >= 2))
            return false;

        var guards = new List<Godot4MemoryGuard>((extraChainGuards?.Count ?? 0) + 3);
        if (extraChainGuards != null) guards.AddRange(extraChainGuards);
        AddU64Guard(guards, wrapperSlotAddr, wrapperPtr);
        AddU64Guard(guards, wrapperPtr, wrapperVtable);

        // If the wrapper itself is a UnityEngine.Object/MonoBehaviour (m_CachedPtr), guard it against scene unload.
        int wrapCachedOff = -1;
        if (InheritsFromUnityObject(reader, layout, wrapperKlass, ref wrapCachedOff)
            && wrapCachedOff >= MonoObjectHeaderBytes
            && TryReadRawU64(reader, wrapperPtr + (uint)wrapCachedOff, out ulong wrapNative))
        {
            if (wrapNative == 0) return false;
            AddU64Guard(guards, wrapperPtr + (uint)wrapCachedOff, wrapNative);
        }

        specs.Add(BuildSpec(
            ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable, wrapperPtr + (uint)bestOff,
            imageName, ownerClsName, ownerClsNs, ownerFieldName, singletonMember,
            bestTk, bestScalar, parentClassName, parentStaticSlotAddr, parentObjAddr,
            guards));
        return true;
    }

    static bool TryReadMonoClassFieldCount(BoundedReader reader, MonoLayout layout, ulong klassPtr, out int fieldCount)
    {
        fieldCount = 0;
        ulong targetKlass = klassPtr;
        if (layout.ClassKindOffset >= 0 && layout.ClassGenericClassOffset >= 0
            && TryReadU8(reader, klassPtr + (uint)layout.ClassKindOffset, out byte kind)
            && (kind & 0x07) == 3)
        {
            if (TryReadU64(reader, klassPtr + (uint)layout.ClassGenericClassOffset, out ulong gclass)
                && BoundedReader.Pointer(gclass)
                && TryReadU64(reader, gclass, out ulong containerKlass)
                && BoundedReader.Pointer(containerKlass))
            {
                targetKlass = containerKlass;
            }
        }
        return TryReadI32(reader, targetKlass + (uint)layout.ClassFieldCountOffset, out fieldCount)
            && fieldCount >= 0 && fieldCount <= 512;
    }

    static bool InheritsFromSystemEnum(BoundedReader reader, MonoLayout layout, ulong klassPtr)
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

    static bool IsInt32BackedMonoEnumClass(BoundedReader reader, MonoLayout layout, ulong klassPtr, out string? enumName)
    {
        if (!IsMonoEnumClass(reader, layout, klassPtr, out enumName))
            return false;
        if (TryReadMonoClassFieldCount(reader, layout, klassPtr, out int fc) && fc >= 1
            && TryReadU64(reader, klassPtr + (uint)layout.ClassFieldsOffset, out ulong fBase)
            && BoundedReader.Pointer(fBase))
        {
            for (int i = 0; i < Math.Min(fc, 4); i++)
            {
                ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                string? fn = ReadCString(reader,
                    TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 32);
                if (!string.Equals(fn, "value__", StringComparison.Ordinal)) continue;
                if (TryReadU64(reader, fPtr, out ulong valTypePtr) && BoundedReader.Pointer(valTypePtr)
                    && TryReadI8(reader, valTypePtr + (uint)layout.TypeKindOffset, out sbyte valTk))
                    return (byte)valTk is MonoTypeI4 or MonoTypeU4;
                break;
            }
        }
        return true;
    }

    static bool IsMonoEnumClass(BoundedReader reader, MonoLayout layout, ulong klassPtr, out string? enumName)
    {
        enumName = ReadCString(reader,
            TryReadU64(reader, klassPtr + (uint)layout.ClassNameOffset, out ulong cnPtr) ? cnPtr : 0, 128);
        if (string.IsNullOrWhiteSpace(enumName) || IsCompilerGeneratedNoise(enumName))
            return false;

        bool isEnumBit = layout.ClassBitfieldsOffset >= 0 && layout.EnumBitMask != 0
            && TryReadU32(reader, klassPtr + (uint)layout.ClassBitfieldsOffset, out uint flags)
            && (flags & layout.EnumBitMask) != 0;
        if (isEnumBit || InheritsFromSystemEnum(reader, layout, klassPtr))
            return true;

        if (TryReadMonoClassFieldCount(reader, layout, klassPtr, out int fc) && fc is >= 2 and <= 64
            && TryReadU64(reader, klassPtr + (uint)layout.ClassFieldsOffset, out ulong fBase)
            && BoundedReader.Pointer(fBase)
            && string.Equals(ReadCString(reader, TryReadU64(reader, fBase + (uint)layout.FieldNameOffset, out ulong f0) ? f0 : 0, 32), "value__", StringComparison.Ordinal))
        {
            return true;
        }
        return false;
    }

    static void TryCollectMonoEnumDefinition(
        BoundedReader reader,
        MonoLayout layout,
        ulong klassPtr,
        string clsName,
        UnityEnumCatalog catalog,
        int knownFieldCount = -1,
        ulong knownFieldsPtr = 0)
    {
        int fCount = knownFieldCount;
        if (fCount < 0 && (!TryReadMonoClassFieldCount(reader, layout, klassPtr, out fCount) || fCount < 3 || fCount > 64))
            return;
        if (fCount is < 3 or > 64) return;
        ulong fBase = knownFieldsPtr;
        if (fBase == 0 && (!TryReadU64(reader, klassPtr + (uint)layout.ClassFieldsOffset, out fBase) || !BoundedReader.Pointer(fBase)))
            return;

        var members = new List<string>(fCount);
        for (int i = 0; i < fCount; i++)
        {
            ulong fp = fBase + (ulong)(i * layout.FieldStructSize);
            if (TryReadU64(reader, fp + (uint)layout.FieldParentOffset, out ulong fParent)
                && fParent != 0 && fParent != klassPtr)
                break;
            string? fn = ReadCString(reader, TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 64);
            if (string.IsNullOrWhiteSpace(fn)) continue;
            if (i == 0 && fn != "value__") return;
            members.Add(fn);
        }
        if (members.Count >= 3)
            catalog.Add(clsName, members);
    }

    static void TryCollectMonoPrimitiveArrayElements(
        BoundedReader reader, MonoLayout layout,
        string imageName, string clsName, string clsNs, string? singletonMember, string fieldName,
        ulong ownerKlass, ulong ownerVtable, ulong staticSlotAddr, ulong objPtr, ulong objVtable, ulong arraySlotAddr,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        string? nestedMemberHint = null,
        bool isHeapInstance = false, int nativeCachedPtrOffset = 0, ulong nativeCachedPtr = 0)
    {
        if (specs.Count >= maxCount) return;
        if (!TryReadU64(reader, arraySlotAddr, out ulong arrayPtr) || !BoundedReader.Pointer(arrayPtr))
            return;
        if (!TryReadU64(reader, arrayPtr, out ulong arrayVtable) || !BoundedReader.Pointer(arrayVtable))
            return;
        if (!TryReadU64(reader, arrayVtable, out ulong arrayKlass) || !BoundedReader.Pointer(arrayKlass))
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
        int baseRank = ScoreField(imageName, clsName, scoreName, isSingleton: singletonMember != null || isHeapInstance, parentClassName, isBool: false);
        for (int k = 0; k < limit && specs.Count < maxCount; k++)
        {
            ulong elemAddr = arrayPtr + ManagedArrayDataOffset + (ulong)(k * elemStride);
            specs.Add(new FieldSpec(
                ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable, elemAddr,
                imageName, clsName, clsNs, $"{effectiveBase}[{k}]", singletonMember,
                elemType, scalarInfo.TargetType, scalarInfo.Min, scalarInfo.Max, scalarInfo.IntOnly, baseRank,
                parentClassName, parentStaticSlotAddr, parentObjAddr,
                IncludeMemberInNestedName: !string.IsNullOrEmpty(nestedMemberHint),
                IsHeapInstance: isHeapInstance,
                NativeCachedPtrOffset: nativeCachedPtrOffset,
                NativeCachedPtr: nativeCachedPtr,
                ArraySlotAddress: arraySlotAddr,
                ArrayAddress: arrayPtr,
                ArrayVTableAddress: arrayVtable,
                ArrayLength: arrLen));
        }
    }

    static bool TryFindMonoInstanceFieldOffsets(
        BoundedReader reader, MonoLayout layout, ulong klassPtr,
        out int itemsOff, out int sizeOff,
        string itemsName, string altItemsName, byte expectedItemsTk,
        string sizeName, string altSizeName)
    {
        itemsOff = -1;
        sizeOff = -1;
        ulong cur = klassPtr;
        for (int depth = 0; depth < 3 && BoundedReader.Pointer(cur); depth++)
        {
            if (TryReadMonoClassFieldCount(reader, layout, cur, out int fCount)
                && fCount > 0 && fCount <= 64
                && TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fBase)
                && BoundedReader.Pointer(fBase))
            {
                for (int i = 0; i < fCount; i++)
                {
                    ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != cur)
                        break;
                    if (!TryReadU64(reader, fPtr, out ulong typePtr) || !BoundedReader.Pointer(typePtr))
                        continue;
                    if (!TryReadU16(reader, typePtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                        || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0)
                        continue;
                    if (!TryReadI8(reader, typePtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0)
                        continue;
                    if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff)
                        || fOff < MonoObjectHeaderBytes || fOff >= 0x100)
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

    static void TryCollectMonoGenericListElements(
        BoundedReader reader, MonoLayout layout,
        string imageName, string clsName, string clsNs, string? singletonMember, string fieldName,
        ulong ownerKlass, ulong ownerVtable, ulong staticSlotAddr, ulong objPtr, ulong objVtable,
        ulong listSlotAddr, ulong listPtr, ulong listVtable, ulong listKlass,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        string? nestedMemberHint = null,
        bool isHeapInstance = false, int nativeCachedPtrOffset = 0, ulong nativeCachedPtr = 0)
    {
        if (specs.Count >= maxCount) return;
        if (!TryFindMonoInstanceFieldOffsets(reader, layout, listKlass, out int itemsOff, out int sizeOff,
                "_items", "items", MonoTypeSzArray, "_size", "size"))
            return;
        if (!TryReadI32(reader, listPtr + (uint)sizeOff, out int listSize) || listSize <= 0 || listSize > 16)
            return;
        if (!TryReadU64(reader, listPtr + (uint)itemsOff, out ulong itemsPtr) || !BoundedReader.Pointer(itemsPtr))
            return;
        if (!TryReadU64(reader, itemsPtr, out ulong itemsVtable) || !BoundedReader.Pointer(itemsVtable))
            return;
        if (!TryReadU64(reader, itemsVtable, out ulong itemsKlass) || !BoundedReader.Pointer(itemsKlass))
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
        int baseRank = ScoreField(imageName, clsName, scoreName, isSingleton: singletonMember != null || isHeapInstance, parentClassName, isBool: false);
        for (int k = 0; k < listSize && specs.Count < maxCount; k++)
        {
            ulong elemAddr = itemsPtr + ManagedArrayDataOffset + (ulong)(k * elemStride);
            var binding = new UnityContainerBinding(
                UnityContainerKind.List,
                listSlotAddr,
                listVtable,
                itemsOff,
                sizeOff,
                itemsVtable,
                k,
                elemStride);
            specs.Add(new FieldSpec(
                ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable, elemAddr,
                imageName, clsName, clsNs, $"{effectiveBase}[{k}]", singletonMember,
                elemType, scalarInfo.TargetType, scalarInfo.Min, scalarInfo.Max, scalarInfo.IntOnly, baseRank,
                parentClassName, parentStaticSlotAddr, parentObjAddr,
                IncludeMemberInNestedName: !string.IsNullOrEmpty(nestedMemberHint),
                IsHeapInstance: isHeapInstance,
                NativeCachedPtrOffset: nativeCachedPtrOffset,
                NativeCachedPtr: nativeCachedPtr,
                ArrayLength: (ulong)listSize,
                Container: binding));
        }
    }

    static void TryCollectMonoGenericDictionaryElements(
        BoundedReader reader, MonoLayout layout,
        string imageName, string clsName, string clsNs, string? singletonMember, string fieldName,
        ulong ownerKlass, ulong ownerVtable, ulong staticSlotAddr, ulong objPtr, ulong objVtable,
        ulong dictSlotAddr, ulong dictPtr, ulong dictVtable, ulong dictKlass,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        string? nestedMemberHint = null,
        bool isHeapInstance = false, int nativeCachedPtrOffset = 0, ulong nativeCachedPtr = 0,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards = null)
    {
        if (specs.Count >= maxCount || layout.ClassElementClassOffset < 0) return;
        if (!TryFindMonoInstanceFieldOffsets(reader, layout, dictKlass, out int entriesOff, out int countOff,
                "_entries", "entries", MonoTypeSzArray, "_count", "count"))
            return;
        if (!TryReadI32(reader, dictPtr + (uint)countOff, out int dictCount) || dictCount <= 0 || dictCount > 96)
            return;
        if (!TryReadU64(reader, dictPtr + (uint)entriesOff, out ulong entriesPtr) || !BoundedReader.Pointer(entriesPtr))
            return;
        if (!TryReadU64(reader, entriesPtr, out ulong entriesVtable) || !BoundedReader.Pointer(entriesVtable))
            return;
        if (!TryReadU64(reader, entriesVtable, out ulong entriesKlass) || !BoundedReader.Pointer(entriesKlass))
            return;
        if (!TryReadU64(reader, entriesPtr + ManagedArrayLengthOffset, out ulong entriesLen)
            || entriesLen < (ulong)dictCount || entriesLen > 1024)
            return;

        if (!TryReadU64(reader, entriesKlass + (uint)layout.ClassElementClassOffset, out ulong entryKlass)
            || !BoundedReader.Pointer(entryKlass))
            return;
        if (!TryReadMonoClassFieldCount(reader, layout, entryKlass, out int entryFieldCount)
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
            if (!TryReadU64(reader, fPtr, out ulong typePtr) || !BoundedReader.Pointer(typePtr))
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

        int headerSub = minOffset >= MonoObjectHeaderBytes ? MonoObjectHeaderBytes : 0;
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
                    if (layout.TypeDataOffset < 0
                        || !TryReadU64(reader, typePtr + (uint)layout.TypeDataOffset, out ulong keyKlass)
                        || !BoundedReader.Pointer(keyKlass)
                        || !IsInt32BackedMonoEnumClass(reader, layout, keyKlass, out string? enumName))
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
        if (layout.ClassInstanceSizeOffset >= 0
            && TryReadI32(reader, entryKlass + (uint)layout.ClassInstanceSizeOffset, out int instSize)
            && instSize >= MonoObjectHeaderBytes + 8 && instSize <= MonoObjectHeaderBytes + 64)
        {
            entryStride = instSize - MonoObjectHeaderBytes;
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
        int baseRank = ScoreField(imageName, clsName, scoreName, isSingleton: singletonMember != null || isHeapInstance, parentClassName, isBool: false);
        bool isResStock = IsResourceStockDictionary(effectiveBase, clsName);
        if (isResStock && baseRank < 95) baseRank = 95;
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

            int entryRank = baseRank;
            if (isResStock && valScalar.TargetType == "Int32" && valOff + 4 <= entryStride)
            {
                int liveVal = BinaryPrimitives.ReadInt32LittleEndian(entriesRaw.AsSpan(slotByteOff + valOff, 4));
                entryRank = liveVal > 0 ? 115 : 65;
            }

            ulong entryBase = entriesPtr + ManagedArrayDataOffset + (ulong)slotByteOff;
            ulong elemAddr = entryBase + (uint)valOff;
            var binding = new UnityContainerBinding(
                UnityContainerKind.Dictionary,
                dictSlotAddr,
                dictVtable,
                entriesOff,
                countOff,
                entriesVtable,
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
                ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable, elemAddr,
                imageName, clsName, clsNs, $"{effectiveBase}[{keyVal}]", singletonMember,
                valMonoType, valScalar.TargetType, valScalar.Min, valScalar.Max, valScalar.IntOnly, entryRank,
                parentClassName, parentStaticSlotAddr, parentObjAddr,
                IncludeMemberInNestedName: !string.IsNullOrEmpty(nestedMemberHint),
                IsHeapInstance: isHeapInstance,
                NativeCachedPtrOffset: nativeCachedPtrOffset,
                NativeCachedPtr: nativeCachedPtr,
                Container: binding,
                ExtraChainGuards: extraChainGuards));
        }
    }

    static bool IsAssignableOrSameClass(BoundedReader reader, MonoLayout layout, ulong actualKlass, ulong holderKlass, ulong fieldKlass)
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

    static FieldSpec BuildSpec(
        ulong klassPtr, ulong vtablePtr, ulong staticSlotAddr, ulong objPtr, ulong objVtable, ulong fieldAddr,
        string imageName, string clsName, string clsNs, string fieldName, string? singletonMember,
        byte monoType, (string TargetType, double Min, double Max, bool IntOnly) scalar,
        string? parentClassName = null, ulong parentStaticSlotAddr = 0, ulong parentObjAddr = 0,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards = null,
        UnityObscuredCodec.ObscuredBinding? obscured = null)
    {
        int rank = ScoreField(imageName, clsName, fieldName, singletonMember != null, parentClassName,
            isBool: scalar.TargetType == "Bool");
        return new FieldSpec(
            klassPtr, vtablePtr, staticSlotAddr, objPtr, objVtable, fieldAddr,
            imageName, clsName, clsNs, fieldName, singletonMember,
            monoType, scalar.TargetType, scalar.Min, scalar.Max, scalar.IntOnly, rank,
            parentClassName, parentStaticSlotAddr, parentObjAddr,
            ExtraChainGuards: extraChainGuards,
            Obscured: obscured);
    }

    internal static int ScoreField(string imageName, string clsName, string fieldName, bool isSingleton,
        string? parentClassName = null, bool isBool = false, RuntimePriorGuide? priorGuide = null)
    {
        int rank = isSingleton ? 40 : 30;
        if (imageName.StartsWith("Assembly-CSharp", StringComparison.OrdinalIgnoreCase))
            rank += 15;
        bool isBuiltinToggle = isBool && IsBuiltinGameplayToggle(clsName, fieldName, "Bool");
        if (isBuiltinToggle)
            return Math.Max(rank + 80, 125);
        bool noiseField = IsVisualOrAudioNoiseField(fieldName);
        bool isGuiOrNetShell = clsName.StartsWith("Gui", StringComparison.OrdinalIgnoreCase)
            || clsName.StartsWith("NetPlayer", StringComparison.OrdinalIgnoreCase);
        string topology = noiseField || isGuiOrNetShell ? "tool" : InferUnityClassTopology(clsName, parentClassName);
        if (!noiseField)
        {
            string lower = fieldName.ToLowerInvariant();
            var tokens = SplitIdentifierTokens(fieldName).Select(t => t.ToLowerInvariant()).ToArray();
            bool isLifetime = lower.Contains("lifetime", StringComparison.Ordinal);
            bool isInternalTimer = lower.EndsWith("timer", StringComparison.Ordinal)
                && !lower.Contains("cooldown", StringComparison.Ordinal)
                && !lower.Contains("reload", StringComparison.Ordinal)
                && !lower.Contains("round", StringComparison.Ordinal)
                && !lower.Contains("wave", StringComparison.Ordinal)
                && !lower.Contains("game", StringComparison.Ordinal)
                && !lower.Contains("match", StringComparison.Ordinal);
            bool kwMatched = false;
            if (!isInternalTimer)
            {
                string normCore = EngineFieldNames.GameplayToken(fieldName);
                bool isTier1Core = EngineFieldNames.IsCurrentHealth(normCore)
                    || EngineFieldNames.IsCurrentMana(normCore)
                    || EngineFieldNames.IsMoney(normCore)
                    || normCore is ("evopoints" or "evolutionpoints" or "dnapoints" or "dna"
                        or "mutationpoints" or "genepoints" or "skillpoints" or "talentpoints"
                        or "upgradepoints" or "statpoints" or "actionpoints" or "stamina"
                        or "curstamina" or "currstamina" or "currentstamina"
                        or "endurance" or "curendurance" or "currendurance" or "currentendurance"
                        or "ammo" or "clip" or "reiki" or "currentreiki"
                        or "coreenergy" or "energyshieldenergy" or "shieldenergy" or "reactorenergy"
                        or "sandcount" or "soilcount"
                        or "curecompletepercent" or "globalcureresearch"
                        or "globalinfectiousness" or "globalseverity" or "globallethality");
                if (isTier1Core)
                {
                    rank += 70;
                    kwMatched = true;
                }
                else
                {
                    foreach (string kw in PriorityStatKeywords)
                    {
                        if (kw == "life" && isLifetime) continue;
                        bool matched = kw == "stat"
                            ? tokens.Any(t => t is "stat" or "stats")
                            : kw.Length <= 3
                                ? tokens.Any(t => t == kw)
                                : lower.Contains(kw, StringComparison.Ordinal);
                        if (matched)
                        {
                            rank += 40;
                            bool isCleanCoreName = tokens.Length <= 2
                                && !lower.Contains("prev", StringComparison.Ordinal)
                                && !lower.Contains("spent", StringComparison.Ordinal)
                                && !lower.Contains("flag", StringComparison.Ordinal)
                                && !lower.Contains("bonus", StringComparison.Ordinal)
                                && !lower.Contains("mult", StringComparison.Ordinal)
                                && !lower.Contains("mod", StringComparison.Ordinal)
                                && !lower.Contains("gain", StringComparison.Ordinal)
                                && !lower.Contains("cost", StringComparison.Ordinal)
                                && !lower.Contains("turn", StringComparison.Ordinal)
                                && !lower.Contains("counter", StringComparison.Ordinal)
                                && !lower.Contains("researched", StringComparison.Ordinal)
                                && !lower.Contains("boost", StringComparison.Ordinal)
                                && !lower.Contains("alert", StringComparison.Ordinal)
                                && !lower.Contains("impact", StringComparison.Ordinal);
                            if (isCleanCoreName)
                                rank += 12;
                            kwMatched = true;
                            break;
                        }
                    }
                }
                if (!kwMatched && !isGuiOrNetShell)
                {
                    int priorBoost = (priorGuide ?? RuntimePriorGuide.Default).ScoreFieldBoost("unity", clsName, fieldName);
                    if (priorBoost > 0) rank += Math.Min(priorBoost, 32);
                    else if (priorBoost < 0) rank += Math.Max(priorBoost, -20);
                }
            }
            if (!isGuiOrNetShell)
            {
                rank += GuidedDiscoveryHints.ScoreClassBoost(clsName);
                rank += GuidedDiscoveryHints.ScoreFieldBoost(fieldName);
            }
            if ((isInternalTimer || lower.EndsWith("time", StringComparison.Ordinal) || lower.Contains("timestamp", StringComparison.Ordinal))
                && !lower.Contains("cooldown", StringComparison.Ordinal) && !lower.Contains("reload", StringComparison.Ordinal))
                rank -= 15;
            bool isRecordOrTweenField = lower.Contains("gamerecord.", StringComparison.Ordinal)
                || lower.Contains("lastgamerecord.", StringComparison.Ordinal)
                || lower.Contains("record.", StringComparison.Ordinal)
                || lower.Contains("history.", StringComparison.Ordinal)
                || lower.StartsWith("levelof", StringComparison.Ordinal)
                || lower.Contains("_levelof", StringComparison.Ordinal)
                || lower.EndsWith("delay", StringComparison.Ordinal)
                || lower.EndsWith("duration", StringComparison.Ordinal)
                || lower.EndsWith("interval", StringComparison.Ordinal)
                || lower.EndsWith("stagger", StringComparison.Ordinal)
                || lower.EndsWith("variation", StringComparison.Ordinal)
                || lower.EndsWith("shown", StringComparison.Ordinal)
                || lower.EndsWith("progress", StringComparison.Ordinal)
                || lower.EndsWith("pitch", StringComparison.Ordinal);
            if (isRecordOrTweenField)
                rank -= 28;
            else if (tokens.Any(t => t is "hp" or "health" or "mp" or "mana" or "gold" or "money" or "coin" or "coins"
                or "ammo" or "clip" or "stamina" or "shield" or "debt" or "gem" or "gems" or "crystal" or "crystals"
                or "blood" or "core" or "key" or "keys"))
            {
                rank += 14;
                if (tokens.Length <= 3
                    && tokens.Any(t => t is "hp" or "health" or "mp" or "mana")
                    && !tokens.Any(t => t is "cost" or "ratio" or "multiplier" or "mult" or "dirty" or "ui"
                        or "passive" or "regen" or "recovery" or "bonus" or "scale" or "percent" or "bar"
                        or "text" or "slot" or "slots" or "hover" or "overload" or "price" or "divide"))
                    rank += 12;
            }
        }
        rank += topology switch
        {
            "player_core" => 25,
            "player_nested" => 24,
            "player_child" => 22,
            "scene_manager" => 12,
            "tool" => -35,
            _ => 0
        };
        string ownerLow = ((parentClassName ?? "") + " " + clsName).ToLowerInvariant();
        if (ownerLow.Contains("localplayer", StringComparison.Ordinal)
            || ownerLow.Contains("damagelocal", StringComparison.Ordinal)
            || ownerLow.Contains("inventorylocal", StringComparison.Ordinal)
            || ownerLow.EndsWith("local", StringComparison.Ordinal))
            rank += 24;
        else if (ownerLow.Contains("playerbot", StringComparison.Ordinal) || ownerLow.Contains("remoteplayer", StringComparison.Ordinal))
            rank -= 28;
        if (isBool)
            rank -= 10;
        return Math.Max(0, rank);
    }

    static List<ulong> CollectAssemblies(BoundedReader reader, MonoLayout layout, ulong domainPtr)
    {
        var result = new List<ulong>();
        var seen = new HashSet<ulong>();

        if (domainPtr != 0 && layout.DomainAssembliesOffset >= 0
            && TryReadU64(reader, domainPtr + (uint)layout.DomainAssembliesOffset, out ulong domList))
        {
            WalkGsList(reader, domList, result, seen, 1024);
        }

        if (result.Count == 0 && layout.LoadedAssembliesSlotVa != 0
            && TryReadU64(reader, layout.LoadedAssembliesSlotVa, out ulong globalList))
        {
            WalkGsList(reader, globalList, result, seen, 1024);
        }

        return result;
    }

    static void WalkGsList(BoundedReader reader, ulong head, List<ulong> outItems, HashSet<ulong> seenNodes, int limit)
    {
        ulong node = head;
        for (int i = 0; i < limit && BoundedReader.Pointer(node) && seenNodes.Add(node); i++)
        {
            if (TryReadU64(reader, node, out ulong data) && BoundedReader.Pointer(data))
                outItems.Add(data);
            if (!TryReadU64(reader, node + 8, out ulong next))
                break;
            node = next;
        }
    }

    static List<ulong> CollectClassesFromCache(BoundedReader reader, MonoLayout layout, ulong imagePtr,
        HashSet<ulong> globalVisited, int maxPerImage)
    {
        var result = new List<ulong>();
        ulong cacheBase = imagePtr + (uint)layout.ImageClassCacheOffset;
        if (!TryReadI32(reader, cacheBase + 0x18, out int tableSize) || tableSize <= 0 || tableSize > 65536)
            return result;
        if (!TryReadU64(reader, cacheBase + 0x20, out ulong bucketsPtr) || !BoundedReader.Pointer(bucketsPtr))
            return result;

        int nextOff = layout.ClassNextCacheOffset;
        if (TryReadU64(reader, cacheBase + 0x10, out ulong nextFnPtr) && BoundedReader.Pointer(nextFnPtr))
        {
            int liveNext = DecodeSimpleRegLea64(reader, nextFnPtr, 16);
            if (liveNext > 0)
                nextOff = liveNext;
        }

        int strideBytes = tableSize * 8;
        byte[]? bucketBytes = reader.Raw(bucketsPtr, strideBytes);
        if (bucketBytes == null)
            return result;

        for (int b = 0; b < tableSize && result.Count < maxPerImage; b++)
        {
            ulong cur = BinaryPrimitives.ReadUInt64LittleEndian(bucketBytes.AsSpan(b * 8, 8));
            for (int chain = 0; chain < 32 && BoundedReader.Pointer(cur) && globalVisited.Add(cur); chain++)
            {
                result.Add(cur);
                if (!TryReadU64(reader, cur + (uint)nextOff, out ulong next))
                    break;
                cur = next;
            }
        }
        return result;
    }

    static bool TryGetClassVTable(BoundedReader reader, MonoLayout layout, ulong klassPtr, int domainId,
        out ulong vtablePtr)
    {
        vtablePtr = 0;

        if (!TryReadU64(reader, klassPtr + (uint)layout.ClassRuntimeInfoOffset, out ulong runtimeInfo)
            || !BoundedReader.Pointer(runtimeInfo))
            return false;
        if (!TryReadU16(reader, runtimeInfo, out ushort maxDomain) || domainId < 0 || domainId > maxDomain)
            return false;
        if (!TryReadU64(reader, runtimeInfo + 8 + (ulong)domainId * 8, out vtablePtr)
            || !BoundedReader.Pointer(vtablePtr))
            return false;
        if (!TryReadU64(reader, vtablePtr, out ulong vtableKlass) || vtableKlass != klassPtr)
            return false;

        return true;
    }

    static bool TryGetStaticFieldData(BoundedReader reader, MonoLayout layout, ulong klassPtr, ulong vtablePtr,
        out ulong staticDataPtr)
    {
        staticDataPtr = 0;

        if (!TryReadU8(reader, vtablePtr + (uint)layout.VTableFlagsOffset, out byte vtFlags)
            || (vtFlags & layout.VTableInitializedMask) == 0)
            return false;
        if (!TryReadI32(reader, klassPtr + (uint)layout.ClassVTableSizeOffset, out int vtableSize)
            || vtableSize < 0 || vtableSize > 4096)
            return false;
        if (!TryReadU64(reader, vtablePtr + (uint)layout.VTableArrayOffset + (ulong)vtableSize * 8, out staticDataPtr)
            || !BoundedReader.Pointer(staticDataPtr))
            return false;

        return true;
    }

    internal static (string TargetType, double Min, double Max, bool IntOnly)? MapScalarType(byte monoType) => monoType switch
    {
        MonoTypeBoolean => ("Bool", 0, 1, true),
        MonoTypeI1 => ("SByte", sbyte.MinValue, sbyte.MaxValue, true),
        MonoTypeU1 => ("Byte", 0, byte.MaxValue, true),
        MonoTypeI2 => ("Int16", short.MinValue, short.MaxValue, true),
        MonoTypeU2 => ("UInt16", 0, ushort.MaxValue, true),
        MonoTypeI4 => ("Int32", -1_000_000_000, 1_000_000_000, true),
        MonoTypeU4 => ("UInt32", 0, 2_000_000_000, true),
        MonoTypeI8 => ("Int64", -1_000_000_000_000, 1_000_000_000_000, true),
        MonoTypeU8 => ("UInt64", 0, 1_000_000_000_000, true),
        MonoTypeR4 => ("Float32", -1_000_000_000_000, 1_000_000_000_000, false),
        MonoTypeR8 => ("Float64", -100_000_000_000_000, 100_000_000_000_000, false),
        _ => null
    };

    internal static int ScalarByteSize(string targetType) => targetType switch
    {
        "Bool" or "Byte" or "SByte" => 1,
        "Int16" or "UInt16" => 2,
        "Int32" or "UInt32" or "Float32" => 4,
        "Int64" or "UInt64" or "Float64" => 8,
        _ => 4
    };

    internal static bool TryFormatScalar(byte monoType, string targetType, byte[] raw, out string text)
    {
        text = "";
        switch (targetType)
        {
            case "Bool":
                if (raw[0] > 1) return false;
                text = raw[0] == 1 ? "true" : "false";
                return true;
            case "Byte":
                text = raw[0].ToString(CultureInfo.InvariantCulture);
                return true;
            case "SByte":
                text = unchecked((sbyte)raw[0]).ToString(CultureInfo.InvariantCulture);
                return true;
            case "Int16":
                text = BinaryPrimitives.ReadInt16LittleEndian(raw).ToString(CultureInfo.InvariantCulture);
                return true;
            case "UInt16":
                text = BinaryPrimitives.ReadUInt16LittleEndian(raw).ToString(CultureInfo.InvariantCulture);
                return true;
            case "Int32":
                if (monoType == MonoTypeU4)
                {
                    uint u = BinaryPrimitives.ReadUInt32LittleEndian(raw);
                    if (u > int.MaxValue) return false;
                    text = u.ToString(CultureInfo.InvariantCulture);
                    return true;
                }
                text = BinaryPrimitives.ReadInt32LittleEndian(raw).ToString(CultureInfo.InvariantCulture);
                return true;
            case "UInt32":
                {
                    uint u = BinaryPrimitives.ReadUInt32LittleEndian(raw);
                    if (u > 2_000_000_000u) return false;
                    text = u.ToString(CultureInfo.InvariantCulture);
                    return true;
                }
            case "Int64":
                if (monoType == MonoTypeU8)
                {
                    ulong u64 = BinaryPrimitives.ReadUInt64LittleEndian(raw);
                    if (u64 > 1_000_000_000_000UL) return false;
                    text = u64.ToString(CultureInfo.InvariantCulture);
                    return true;
                }
                text = BinaryPrimitives.ReadInt64LittleEndian(raw).ToString(CultureInfo.InvariantCulture);
                return true;
            case "UInt64":
                {
                    ulong u64 = BinaryPrimitives.ReadUInt64LittleEndian(raw);
                    if (u64 > 1_000_000_000_000UL) return false;
                    text = u64.ToString(CultureInfo.InvariantCulture);
                    return true;
                }
            case "Float32":
                float f = BinaryPrimitives.ReadSingleLittleEndian(raw);
                if (!float.IsFinite(f) || MathF.Abs(f) > 1e12f) return false;
                text = f.ToString("G9", CultureInfo.InvariantCulture);
                return true;
            case "Float64":
                double d = BinaryPrimitives.ReadDoubleLittleEndian(raw);
                if (!double.IsFinite(d) || Math.Abs(d) > 1e14) return false;
                text = d.ToString("G15", CultureInfo.InvariantCulture);
                return true;
            default:
                return false;
        }
    }

    internal static bool TryReadU8(BoundedReader reader, ulong va, out byte value)
    {
        byte[]? b = reader.Read(va, 1);
        if (b == null) { value = 0; return false; }
        value = b[0];
        return true;
    }

    internal static bool TryReadI8(BoundedReader reader, ulong va, out sbyte value)
    {
        byte[]? b = reader.Read(va, 1);
        if (b == null) { value = 0; return false; }
        value = (sbyte)b[0];
        return true;
    }

    internal static bool TryReadU16(BoundedReader reader, ulong va, out ushort value)
    {
        byte[]? b = reader.Read(va, 2);
        if (b == null) { value = 0; return false; }
        value = BinaryPrimitives.ReadUInt16LittleEndian(b);
        return true;
    }

    internal static bool TryReadU32(BoundedReader reader, ulong va, out uint value)
    {
        byte[]? b = reader.Read(va, 4);
        if (b == null) { value = 0; return false; }
        value = BinaryPrimitives.ReadUInt32LittleEndian(b);
        return true;
    }

    internal static bool TryReadI32(BoundedReader reader, ulong va, out int value)
    {
        byte[]? b = reader.Read(va, 4);
        if (b == null) { value = 0; return false; }
        value = BinaryPrimitives.ReadInt32LittleEndian(b);
        return true;
    }

    internal static bool TryReadU64(BoundedReader reader, ulong va, out ulong value)
    {
        byte[]? b = reader.Read(va, 8);
        if (b == null) { value = 0; return false; }
        value = BinaryPrimitives.ReadUInt64LittleEndian(b);
        return true;
    }

    internal static bool TryReadRawU64(BoundedReader reader, ulong va, out ulong value)
    {
        byte[]? b = reader.Raw(va, 8);
        if (b == null) { value = 0; return false; }
        value = BinaryPrimitives.ReadUInt64LittleEndian(b);
        return true;
    }

    internal static bool TryReadRawI32(BoundedReader reader, ulong va, out int value)
    {
        byte[]? b = reader.Raw(va, 4);
        if (b == null) { value = 0; return false; }
        value = BinaryPrimitives.ReadInt32LittleEndian(b);
        return true;
    }

    internal static void AddU64Guard(List<Godot4MemoryGuard> guards, ulong va, ulong value)
    {
        byte[] bytes = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        guards.Add(new Godot4MemoryGuard(va, bytes));
    }

    internal static void AddI32Guard(List<Godot4MemoryGuard> guards, ulong va, int value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        guards.Add(new Godot4MemoryGuard(va, bytes));
    }

    static readonly string[] UnityGameAssemblyExactNames =
    [
        "Unity.Model", "Unity.ModelView", "Unity.Hotfix", "Unity.HotfixView",
        "Unity.Codes", "Unity.Game", "Unity.Gameplay", "Unity.Logic"
    ];

    internal static bool IsUnityGameAssembly(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string trimmed = name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? name[..^4]
            : name;
        foreach (string allowed in UnityGameAssemblyExactNames)
        {
            if (trimmed.Equals(allowed, StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith(allowed + ".", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static bool IsLikelyStudioGameplayAssembly(string name, uint typeCount = 0)
    {
        if (string.IsNullOrWhiteSpace(name) || IsFrameworkAssembly(name))
            return false;
        if (typeCount >= 200)
            return true;
        string low = name.ToLowerInvariant();
        return low.Contains("gameplay", StringComparison.Ordinal)
            || low.Contains(".game", StringComparison.Ordinal)
            || low.StartsWith("game", StringComparison.Ordinal)
            || low.Contains(".core", StringComparison.Ordinal)
            || low.Contains(".logic", StringComparison.Ordinal)
            || low.Contains(".model", StringComparison.Ordinal)
            || low.Contains(".hotfix", StringComparison.Ordinal)
            || low.Contains(".main", StringComparison.Ordinal)
            || low.Contains(".runtime", StringComparison.Ordinal);
    }

    internal static bool IsFrameworkAssembly(string name)
    {
        if (IsUnityGameAssembly(name))
            return false;
        foreach (string prefix in FrameworkAssemblyPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    static void TryCollectMonoBigIntegerField(
        BoundedReader reader, MonoLayout layout,
        string imageName, string ownerClsName, string ownerClsNs, string? singletonMember, string structFieldName,
        ulong structKlass, ulong structBaseAddr,
        ulong ownerKlass, ulong ownerVtable, ulong staticSlotAddr, ulong objPtr, ulong objVtable,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards)
    {
        if (specs.Count >= maxCount) return;
        if (!TryReadMonoClassFieldCount(reader, layout, structKlass, out int subCount) || subCount <= 0 || subCount > 32)
            return;
        if (!TryReadU64(reader, structKlass + (uint)layout.ClassFieldsOffset, out ulong subBase) || !BoundedReader.Pointer(subBase))
            return;
        int signOff = -1, bitsOff = -1;
        for (int j = 0; j < subCount; j++)
        {
            ulong sfPtr = subBase + (ulong)(j * layout.FieldStructSize);
            if (!TryReadU64(reader, sfPtr + (uint)layout.FieldParentOffset, out ulong sfParent) || sfParent != structKlass) break;
            if (!TryReadU64(reader, sfPtr, out ulong subTypePtr) || !BoundedReader.Pointer(subTypePtr)) continue;
            if (!TryReadU16(reader, subTypePtr + (uint)layout.TypeAttrsOffset, out ushort subAttrs)
                || (subAttrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
            if (!TryReadI8(reader, subTypePtr + (uint)layout.TypeKindOffset, out sbyte subTk) || subTk <= 0) continue;
            if (!TryReadI32(reader, sfPtr + (uint)layout.FieldOffsetOffset, out int subOff) || subOff < MonoObjectHeaderBytes || subOff >= 0x80) continue;
            string? fn = ReadCString(reader, TryReadU64(reader, sfPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 32);
            if (fn == "_sign" && (byte)subTk == MonoTypeI4) signOff = subOff;
            else if (fn == "_bits" && (byte)subTk == MonoTypeSzArray) bitsOff = subOff;
        }
        if (signOff < MonoObjectHeaderBytes || bitsOff < MonoObjectHeaderBytes) return;
        ulong signAddr = structBaseAddr + (uint)(signOff - MonoObjectHeaderBytes);
        ulong bitsAddr = structBaseAddr + (uint)(bitsOff - MonoObjectHeaderBytes);
        if (!TryReadU64(reader, bitsAddr, out ulong bitsPtr) || bitsPtr != 0) return;

        var guards = new List<Godot4MemoryGuard>((extraChainGuards?.Count ?? 0) + 1);
        if (extraChainGuards != null) guards.AddRange(extraChainGuards);
        guards.Add(new Godot4MemoryGuard(bitsAddr, new byte[8])); // Guard _bits == null so _sign is exact Int32!
        specs.Add(BuildSpec(
            ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable, signAddr,
            imageName, ownerClsName, ownerClsNs, structFieldName, singletonMember,
            MonoTypeI4, ("Int32", -2_147_483_647, 2_147_483_647, true),
            parentClassName, parentStaticSlotAddr, parentObjAddr, guards));
    }

    static void TryCollectMonoDecimalField(
        BoundedReader reader, MonoLayout layout,
        string imageName, string ownerClsName, string ownerClsNs, string? singletonMember, string structFieldName,
        ulong structKlass, ulong structBaseAddr,
        ulong ownerKlass, ulong ownerVtable, ulong staticSlotAddr, ulong objPtr, ulong objVtable,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards)
    {
        if (specs.Count >= maxCount) return;
        if (!TryReadMonoClassFieldCount(reader, layout, structKlass, out int subCount) || subCount <= 0 || subCount > 32)
            return;
        if (!TryReadU64(reader, structKlass + (uint)layout.ClassFieldsOffset, out ulong subBase) || !BoundedReader.Pointer(subBase))
            return;
        int flagsOff = -1, hiOff = -1, loOff = -1, midOff = -1;
        for (int j = 0; j < subCount; j++)
        {
            ulong sfPtr = subBase + (ulong)(j * layout.FieldStructSize);
            if (!TryReadU64(reader, sfPtr + (uint)layout.FieldParentOffset, out ulong sfParent) || sfParent != structKlass) break;
            if (!TryReadU64(reader, sfPtr, out ulong subTypePtr) || !BoundedReader.Pointer(subTypePtr)) continue;
            if (!TryReadU16(reader, subTypePtr + (uint)layout.TypeAttrsOffset, out ushort subAttrs)
                || (subAttrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
            if (!TryReadI32(reader, sfPtr + (uint)layout.FieldOffsetOffset, out int subOff) || subOff < MonoObjectHeaderBytes || subOff >= 0x80) continue;
            string? fn = ReadCString(reader, TryReadU64(reader, sfPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 32);
            if (fn is "flags" or "_flags") flagsOff = subOff;
            else if (fn is "hi" or "_hi32") hiOff = subOff;
            else if (fn is "lo" or "_lo32") loOff = subOff;
            else if (fn is "mid" or "_mid32") midOff = subOff;
        }
        if (flagsOff < MonoObjectHeaderBytes || hiOff < MonoObjectHeaderBytes || loOff < MonoObjectHeaderBytes || midOff < MonoObjectHeaderBytes)
            return;
        ulong flagsAddr = structBaseAddr + (uint)(flagsOff - MonoObjectHeaderBytes);
        ulong hiAddr = structBaseAddr + (uint)(hiOff - MonoObjectHeaderBytes);
        ulong loAddr = structBaseAddr + (uint)(loOff - MonoObjectHeaderBytes);
        ulong midAddr = structBaseAddr + (uint)(midOff - MonoObjectHeaderBytes);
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
            ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable, loAddr,
            imageName, ownerClsName, ownerClsNs, structFieldName, singletonMember,
            MonoTypeI4, ("Int32", 0, int.MaxValue, true),
            parentClassName, parentStaticSlotAddr, parentObjAddr, guards));
    }

    /// <summary>
    /// Universal scientific-notation big-number struct adapter (e.g. BreakInfinity <c>BigDouble</c>, custom
    /// <c>BigDouble</c>/<c>BigFloat</c> with <c>(_mantissa, _exponent)</c>). When <c>_exponent == 0</c>, binds
    /// <c>_mantissa</c> directly as a writable/lockable <c>Float64</c>/<c>Float32</c> under the parent field name
    /// with a zero-exponent memory guard so edits remain exact 1:1 WYSIWYG.
    /// </summary>
    internal static bool TryCollectMonoBigDoubleField(
        BoundedReader reader, MonoLayout layout,
        string imageName, string ownerClsName, string ownerClsNs, string? singletonMember, string structFieldName,
        ulong structKlass, ulong structBaseAddr,
        ulong ownerKlass, ulong ownerVtable, ulong staticSlotAddr, ulong objPtr, ulong objVtable,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards)
    {
        if (!TryReadMonoClassFieldCount(reader, layout, structKlass, out int subCount) || subCount < 2 || subCount > 16)
            return false;
        if (!TryReadU64(reader, structKlass + (uint)layout.ClassFieldsOffset, out ulong subBase) || !BoundedReader.Pointer(subBase))
            return false;

        int mantissaOff = -1, expOff = -1;
        byte mantissaTk = 0, expTk = 0;
        for (int j = 0; j < subCount; j++)
        {
            ulong sfPtr = subBase + (ulong)(j * layout.FieldStructSize);
            if (!TryReadU64(reader, sfPtr + (uint)layout.FieldParentOffset, out ulong sfParent) || sfParent != structKlass) break;
            if (!TryReadU64(reader, sfPtr, out ulong subTypePtr) || !BoundedReader.Pointer(subTypePtr)) continue;
            if (!TryReadU16(reader, subTypePtr + (uint)layout.TypeAttrsOffset, out ushort subAttrs)
                || (subAttrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue; // Keep FieldAttrInitOnly for readonly structs
            if (!TryReadI8(reader, subTypePtr + (uint)layout.TypeKindOffset, out sbyte subTk) || subTk <= 0) continue;
            if (!TryReadI32(reader, sfPtr + (uint)layout.FieldOffsetOffset, out int subOff) || subOff < MonoObjectHeaderBytes || subOff >= 0x80) continue;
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
        if (mantissaOff < MonoObjectHeaderBytes || expOff < MonoObjectHeaderBytes)
            return false;

        // Confirmed BigDouble/BigFloat struct: never fall through to emit broken ._mantissa/._exponent fragments.
        if (specs.Count >= maxCount) return true;
        ulong mantissaAddr = structBaseAddr + (uint)(mantissaOff - MonoObjectHeaderBytes);
        ulong expAddr = structBaseAddr + (uint)(expOff - MonoObjectHeaderBytes);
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
            ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable, mantissaAddr,
            imageName, ownerClsName, ownerClsNs, structFieldName, singletonMember,
            mantissaTk, scalarInfo,
            parentClassName, parentStaticSlotAddr, parentObjAddr, guards));
        return true;
    }

    internal static bool IsNoiseNamespace(string ns)
    {
        if (string.IsNullOrEmpty(ns)) return false;
        if (ns.EndsWith(".Demo", StringComparison.OrdinalIgnoreCase)
            || ns.Contains(".Demo.", StringComparison.OrdinalIgnoreCase)
            || ns.EndsWith(".Demos", StringComparison.OrdinalIgnoreCase)
            || ns.Contains(".Demos.", StringComparison.OrdinalIgnoreCase)
            || ns.EndsWith(".Samples", StringComparison.OrdinalIgnoreCase)
            || ns.Contains(".Samples.", StringComparison.OrdinalIgnoreCase)
            || ns.EndsWith(".Examples", StringComparison.OrdinalIgnoreCase)
            || ns.Contains(".Examples.", StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (string prefix in NoiseNamespacePrefixes)
        {
            if (ns.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                || ns.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static bool IsCompilerGeneratedNoise(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        return name.Contains("<>c", StringComparison.Ordinal)
            || name.Contains(">d__", StringComparison.Ordinal)
            || name.StartsWith("$ArrayType", StringComparison.Ordinal);
    }

    internal static string NormalizeFieldName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        if (raw.StartsWith('<'))
        {
            int end = raw.IndexOf(">k__BackingField", StringComparison.Ordinal);
            if (end > 1)
                return raw[1..end];
            return "";
        }
        return raw.Trim();
    }

    static bool IsLikelyDerivedFieldName(string name)
    {
        string lower = name.ToLowerInvariant();
        return lower.Contains("cached", StringComparison.Ordinal)
            || lower.Contains("_cache", StringComparison.Ordinal)
            || lower.StartsWith("display", StringComparison.Ordinal)
            || lower.StartsWith("lastseen", StringComparison.Ordinal)
            || lower.StartsWith("lastfeedback", StringComparison.Ordinal);
    }

    static bool IsUserAddress(ulong va) => va >= 0x10000 && va < 0x800000000000;

    internal static string? ReadCString(BoundedReader reader, ulong va, int maxBytes)
    {
        if (!IsUserAddress(va) || maxBytes <= 0) return null;
        int firstChunk = Math.Min(maxBytes, 4096 - (int)(va & 4095UL));
        byte[]? first = reader.Raw(va, firstChunk);
        if (first == null || first.Length == 0) return null;
        int nul = Array.IndexOf(first, (byte)0);
        if (nul >= 0 || firstChunk >= maxBytes)
            return nul == 0 ? "" : Encoding.UTF8.GetString(first, 0, nul < 0 ? first.Length : nul);

        byte[]? rest = reader.Raw(va + (ulong)firstChunk, maxBytes - firstChunk);
        if (rest == null || rest.Length == 0)
            return Encoding.UTF8.GetString(first);
        int restNul = Array.IndexOf(rest, (byte)0);
        int restLen = restNul < 0 ? rest.Length : restNul;
        byte[] combined = new byte[first.Length + restLen];
        Buffer.BlockCopy(first, 0, combined, 0, first.Length);
        if (restLen > 0) Buffer.BlockCopy(rest, 0, combined, first.Length, restLen);
        return Encoding.UTF8.GetString(combined);
    }

    #region PE Export & x64 Thunk Decoders

    internal static Dictionary<string, uint>? ReadPeExports(BoundedReader reader, ModuleInfo mod)
    {
        ulong baseVa = mod.Address;
        if (!TryReadU16(reader, baseVa, out ushort mz) || mz != 0x5A4D)
            return null;
        if (!TryReadI32(reader, baseVa + 0x3C, out int lfanew) || lfanew <= 0 || lfanew > 0x1000)
            return null;
        ulong pe = baseVa + (uint)lfanew;
        if (!TryReadU32(reader, pe, out uint peSig) || peSig != 0x00004550)
            return null;
        if (!TryReadU16(reader, pe + 24, out ushort optMagic) || optMagic != 0x20B)
            return null;
        if (!TryReadU32(reader, pe + 24 + 112, out uint expRva) || expRva == 0 || expRva >= (uint)mod.Length)
            return null;
        if (!TryReadU32(reader, pe + 24 + 116, out uint expSize) || expSize < 40)
            return null;

        ulong expVa = baseVa + expRva;
        if (!TryReadU32(reader, expVa + 20, out uint numFuncs)
            || !TryReadU32(reader, expVa + 24, out uint numNames)
            || !TryReadU32(reader, expVa + 28, out uint addrFuncsRva)
            || !TryReadU32(reader, expVa + 32, out uint addrNamesRva)
            || !TryReadU32(reader, expVa + 36, out uint addrOrdsRva))
            return null;

        uint count = Math.Min(numNames, 4096u);
        uint funcCount = Math.Min(numFuncs, 4096u);
        if (count == 0 || funcCount == 0
            || addrNamesRva == 0 || addrNamesRva >= (uint)mod.Length
            || addrOrdsRva == 0 || addrOrdsRva >= (uint)mod.Length
            || addrFuncsRva == 0 || addrFuncsRva >= (uint)mod.Length)
            return null;
        byte[]? nameRvas = reader.Raw(baseVa + addrNamesRva, (int)(count * 4));
        byte[]? ordBytes = reader.Raw(baseVa + addrOrdsRva, (int)(count * 2));
        byte[]? funcRvas = reader.Raw(baseVa + addrFuncsRva, (int)(funcCount * 4));
        if (nameRvas == null || ordBytes == null || funcRvas == null)
            return null;

        var map = new Dictionary<string, uint>(StringComparer.Ordinal);
        for (uint i = 0; i < count; i++)
        {
            uint nRva = BinaryPrimitives.ReadUInt32LittleEndian(nameRvas.AsSpan((int)(i * 4), 4));
            ushort ord = BinaryPrimitives.ReadUInt16LittleEndian(ordBytes.AsSpan((int)(i * 2), 2));
            if (ord * 4 + 4 > funcRvas.Length || nRva == 0 || nRva >= (uint)mod.Length)
                continue;
            uint fRva = BinaryPrimitives.ReadUInt32LittleEndian(funcRvas.AsSpan(ord * 4, 4));
            if (fRva == 0 || fRva >= (uint)mod.Length)
                continue;
            // Skip forwarded exports whose RVA points inside the export directory (ASCII forwarder string, not x64 code).
            if (fRva >= expRva && fRva < expRva + expSize)
                continue;
            string? sym = ReadCString(reader, baseVa + nRva, 96);
            if (!string.IsNullOrEmpty(sym))
                map[sym] = fRva;
        }
        return map;
    }

    internal static ulong FollowJumpIfPresent(BoundedReader reader, ulong va, out byte[]? code, int len)
    {
        ulong cur = va;
        code = reader.Raw(cur, len);
        for (int hop = 0; hop < 3 && code != null && code.Length >= 5 && code[0] == 0xE9; hop++)
        {
            int rel = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(1, 4));
            ulong target = (ulong)((long)cur + 5 + rel);
            byte[]? redirected = reader.Raw(target, len);
            if (redirected == null) break;
            cur = target;
            code = redirected;
        }
        return cur;
    }

    internal static ulong DecodeRipLoadSlotVa(BoundedReader reader, ulong va, int len)
    {
        va = FollowJumpIfPresent(reader, va, out byte[]? code, len);
        if (code == null) return 0;
        for (int i = 0; i <= code.Length - 7; i++)
        {
            if (code[i] == 0x48 && code[i + 1] == 0x8B && (code[i + 2] & 0xC7) == 0x05)
            {
                int disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 3, 4));
                return (ulong)((long)va + i + 7 + disp);
            }
        }
        return 0;
    }

    static ulong DecodeAssemblyForeachSlotVa(BoundedReader reader, ulong va)
    {
        va = FollowJumpIfPresent(reader, va, out byte[]? code, 160);
        if (code == null) return 0;
        var candidates = new List<ulong>();
        for (int i = 0; i <= code.Length - 7; i++)
        {
            if (code[i] == 0x48 && code[i + 1] == 0x8B && (code[i + 2] & 0xC7) == 0x05)
            {
                int disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 3, 4));
                ulong slot = (ulong)((long)va + i + 7 + disp);
                if (candidates.Contains(slot))
                    return slot;
                candidates.Add(slot);
            }
        }
        return candidates.Count > 0 ? candidates[^1] : 0;
    }

    static int DecodeDomainAssembliesOffset(BoundedReader reader, ulong va)
    {
        va = FollowJumpIfPresent(reader, va, out byte[]? code, 128);
        if (code == null) return -1;
        for (int i = 0; i <= code.Length - 10; i++)
        {
            if ((code[i] & 0xF2) == 0x40 && code[i + 1] == 0x8B && (code[i + 2] & 0xC0) == 0x80)
            {
                int disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 3, 4));
                if (disp is >= 0x40 and <= 0x400)
                {
                    for (int j = i + 7; j < Math.Min(code.Length - 3, i + 24); j++)
                    {
                        if (code[j] == 0x48 && code[j + 1] == 0x85)
                            return disp;
                    }
                }
            }
        }
        return -1;
    }

    internal static int DecodeSimpleRegLoad64(BoundedReader reader, ulong va, int len)
    {
        va = FollowJumpIfPresent(reader, va, out byte[]? code, len);
        if (code == null) return -1;
        if (code.Length >= 4 && code[0] == 0x48 && code[1] == 0x8B && code[2] == 0x01 && code[3] == 0xC3)
            return 0;
        for (int i = 0; i <= code.Length - 5; i++)
        {
            if (code[i] == 0x48 && code[i + 1] == 0x8B)
            {
                if ((code[i + 2] & 0xC7) == 0x41) return (sbyte)code[i + 3];
                if ((code[i + 2] & 0xC7) == 0x81 && i + 7 <= code.Length)
                    return BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 3, 4));
            }
        }
        // Unity 2021.3 / 2022.3 / 6 Mono Coop-GC wrapper: saves arg1 (rcx) into rdi (`48 8B F9`),
        // runs TLS/GC-state transition, then loads [rdi + disp] right before exit transition (`41 0F BE C8`).
        byte[]? wrapped = reader.Read(va, 220);
        if (wrapped != null && wrapped.Length >= 180 && HasCoopGcWrapperPrologue(wrapped))
        {
            for (int i = 120; i <= wrapped.Length - 7; i++)
            {
                if (wrapped[i] == 0x48 && wrapped[i + 1] == 0x8B)
                {
                    if (wrapped[i + 2] == 0x3F && wrapped[i + 3] == 0x41 && wrapped[i + 4] == 0x0F && wrapped[i + 5] == 0xBE)
                        return 0;
                    if (wrapped[i + 2] == 0x7F && wrapped[i + 4] == 0x41 && wrapped[i + 5] == 0x0F && wrapped[i + 6] == 0xBE)
                        return (sbyte)wrapped[i + 3];
                    if (wrapped[i + 2] == 0xBF && i + 10 <= wrapped.Length && wrapped[i + 7] == 0x41 && wrapped[i + 8] == 0x0F && wrapped[i + 9] == 0xBE)
                        return BinaryPrimitives.ReadInt32LittleEndian(wrapped.AsSpan(i + 3, 4));
                }
            }
        }
        return -1;
    }

    static bool HasCoopGcWrapperPrologue(byte[] code)
    {
        // Looks for `mov rdi, rcx` (48 8B F9) + Windows GS TLS read (65 48 8B) in the first 80 bytes.
        bool hasMovRdiRcx = false;
        bool hasGsTls = false;
        int lim = Math.Min(code.Length - 3, 84);
        for (int i = 0; i < lim; i++)
        {
            if (code[i] == 0x48 && code[i + 1] == 0x8B && code[i + 2] == 0xF9) hasMovRdiRcx = true;
            if (code[i] == 0x65 && code[i + 1] == 0x48 && code[i + 2] == 0x8B) hasGsTls = true;
        }
        return hasMovRdiRcx && hasGsTls;
    }

    internal static int DecodeSimpleRegLea64(BoundedReader reader, ulong va, int len)
    {
        va = FollowJumpIfPresent(reader, va, out byte[]? code, len);
        if (code == null) return -1;
        for (int i = 0; i <= code.Length - 5; i++)
        {
            if (code[i] == 0x48 && code[i + 1] == 0x8D)
            {
                if ((code[i + 2] & 0xC7) == 0x41) return (sbyte)code[i + 3];
                if ((code[i + 2] & 0xC7) == 0x81 && i + 7 <= code.Length)
                    return BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 3, 4));
            }
        }
        return -1;
    }

    internal static int DecodeSimpleRegLoad32(BoundedReader reader, ulong va, int len)
    {
        va = FollowJumpIfPresent(reader, va, out byte[]? code, len);
        if (code == null) return -1;
        if (code.Length >= 3 && code[0] == 0x8B && code[1] == 0x01 && code[2] == 0xC3)
            return 0;
        for (int i = 0; i <= code.Length - 4; i++)
        {
            if (code[i] == 0x8B)
            {
                if ((code[i + 1] & 0xC7) == 0x41) return (sbyte)code[i + 2];
                if ((code[i + 1] & 0xC7) == 0x81 && i + 6 <= code.Length)
                    return BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 2, 4));
            }
            if (code[i] == 0x48 && code[i + 1] == 0x63)
            {
                if ((code[i + 2] & 0xC7) == 0x41) return (sbyte)code[i + 3];
                if ((code[i + 2] & 0xC7) == 0x81 && i + 7 <= code.Length)
                    return BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 3, 4));
            }
        }
        return -1;
    }

    internal static int DecodeSimpleRegLoadU16(BoundedReader reader, ulong va, int len)
    {
        va = FollowJumpIfPresent(reader, va, out byte[]? code, len);
        if (code == null) return -1;
        if (code.Length >= 4 && code[0] == 0x0F && code[1] == 0xB7 && code[2] == 0x01 && code[3] == 0xC3)
            return 0;
        for (int i = 0; i <= code.Length - 4; i++)
        {
            if (code[i] == 0x0F && code[i + 1] == 0xB7)
            {
                if ((code[i + 2] & 0xC7) == 0x41) return (sbyte)code[i + 3];
                if ((code[i + 2] & 0xC7) == 0x81 && i + 7 <= code.Length)
                    return BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 3, 4));
            }
        }
        return -1;
    }

    internal static int DecodeSimpleRegLoadI8(BoundedReader reader, ulong va, int len)
    {
        va = FollowJumpIfPresent(reader, va, out byte[]? code, len);
        if (code == null) return -1;
        if (code.Length >= 4 && code[0] == 0x0F && code[1] is 0xBE or 0xB6 && code[2] == 0x01 && code[3] == 0xC3)
            return 0;
        for (int i = 0; i <= code.Length - 4; i++)
        {
            if (code[i] == 0x0F && code[i + 1] is 0xBE or 0xB6)
            {
                if ((code[i + 2] & 0xC7) == 0x41) return (sbyte)code[i + 3];
                if ((code[i + 2] & 0xC7) == 0x81 && i + 7 <= code.Length)
                    return BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 3, 4));
            }
        }
        return -1;
    }

    internal static (int Offset, int Shift) DecodeFlagShift(BoundedReader reader, ulong va)
    {
        va = FollowJumpIfPresent(reader, va, out byte[]? code, 24);
        if (code == null) return (-1, -1);
        // mov eax, [rcx + disp8]; shr eax, imm8
        if (code.Length >= 9 && code[0] == 0x8B && code[1] == 0x41
            && code[3] == 0xC1 && code[4] == 0xE8)
            return ((sbyte)code[2], code[5] & 0x1F);
        // mov eax, [rcx + disp32]; shr eax, imm8
        if (code.Length >= 12 && code[0] == 0x8B && code[1] == 0x81
            && code[6] == 0xC1 && code[7] == 0xE8)
            return (BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(2, 4)), code[8] & 0x1F);
        // movzx eax, byte ptr [rcx + disp32]; shr al/eax, imm8
        if (code.Length >= 12 && code[0] == 0x0F && code[1] == 0xB6 && code[2] == 0x81
            && code[7] is 0xC0 or 0xC1 && code[8] == 0xE8)
            return (BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(3, 4)), code[9] & 0x1F);
        // movzx eax, byte ptr [rcx + disp8]; shr al/eax, imm8
        if (code.Length >= 9 && code[0] == 0x0F && code[1] == 0xB6 && code[2] == 0x41
            && code[4] is 0xC0 or 0xC1 && code[5] == 0xE8)
            return ((sbyte)code[3], code[6] & 0x1F);
        // test byte ptr [rcx + disp8], imm8 (single-bit mask)
        if (code.Length >= 4 && code[0] == 0xF6 && code[1] == 0x41)
        {
            byte mask = code[3];
            if (mask != 0 && (mask & (mask - 1)) == 0)
                return ((sbyte)code[2], System.Numerics.BitOperations.TrailingZeroCount(mask));
        }
        // test byte ptr [rcx + disp32], imm8 (single-bit mask)
        if (code.Length >= 7 && code[0] == 0xF6 && code[1] == 0x81)
        {
            byte mask = code[6];
            if (mask != 0 && (mask & (mask - 1)) == 0)
                return (BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(2, 4)), System.Numerics.BitOperations.TrailingZeroCount(mask));
        }
        // Unity 2021.3 / 2022.3 / 6 Mono Coop-GC wrapper: mov edi, [rdi + disp]; shr edi, shift
        byte[]? wrapped = reader.Read(va, 220);
        if (wrapped != null && wrapped.Length >= 180 && HasCoopGcWrapperPrologue(wrapped))
        {
            for (int i = 120; i <= wrapped.Length - 9; i++)
            {
                if (wrapped[i] == 0x8B && wrapped[i + 1] == 0x7F && wrapped[i + 3] == 0xC1 && wrapped[i + 4] == 0xEF)
                    return ((sbyte)wrapped[i + 2], wrapped[i + 5] & 0x1F);
                if (wrapped[i] == 0x8B && wrapped[i + 1] == 0xBF && i + 12 <= wrapped.Length && wrapped[i + 6] == 0xC1 && wrapped[i + 7] == 0xEF)
                    return (BinaryPrimitives.ReadInt32LittleEndian(wrapped.AsSpan(i + 2, 4)), wrapped[i + 8] & 0x1F);
            }
        }
        return (-1, -1);
    }

    static void DecodeNumFieldsOffsets(BoundedReader reader, ulong va,
        out int kindOff, out int genericClassOff, out int fieldCountOff)
    {
        kindOff = -1;
        genericClassOff = -1;
        fieldCountOff = -1;
        va = FollowJumpIfPresent(reader, va, out byte[]? code, 144);
        if (code == null) return;

        int scanLen = code.Length;
        for (int p = 2; p < code.Length; p++)
        {
            if (code[p] == 0xCC && code[p - 1] == 0xCC && code[p - 2] == 0xCC)
            {
                scanLen = p - 2;
                break;
            }
        }

        for (int i = 0; i <= scanLen - 4; i++)
        {
            if (kindOff < 0 && code[i] == 0x0F && (code[i + 1] == 0xB6 || code[i + 1] == 0xB7)
                && (code[i + 2] & 0xC0) == 0x40)
                kindOff = (sbyte)code[i + 3];
            if (genericClassOff < 0 && code[i] == 0x48 && code[i + 1] == 0x8B && (code[i + 2] & 0xC0) == 0x80 && i + 7 <= scanLen)
            {
                int disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 3, 4));
                if (disp is >= 0x40 and <= 0x200)
                    genericClassOff = disp;
            }
            if (code[i] == 0x8B && (i == 0 || (code[i - 1] & 0xF0) != 0x40)
                && (code[i + 1] & 0xC0) == 0x80 && (code[i + 1] & 0x07) != 4 && i + 7 <= scanLen)
            {
                int disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 2, 4));
                for (int k = i + 6; k < Math.Min(scanLen, i + 14); k++)
                {
                    if (code[k] == 0xC3)
                    {
                        fieldCountOff = disp;
                        break;
                    }
                }
            }
            if (fieldCountOff < 0 && code[i] == 0x8B && (i == 0 || (code[i - 1] & 0xF0) != 0x40)
                && (code[i + 1] & 0xC7) == 0x41 && i + 4 <= scanLen)
            {
                int disp = (sbyte)code[i + 2];
                for (int k = i + 3; k < Math.Min(scanLen, i + 10); k++)
                {
                    if (code[k] == 0xC3 && disp is >= 0x20 and <= 0x7F)
                    {
                        fieldCountOff = disp;
                        break;
                    }
                }
            }
        }
    }

    static void DecodeGetFieldsOffsets(BoundedReader reader, ulong va, out int fieldsOff, out int fieldStride)
    {
        fieldsOff = -1;
        fieldStride = 0;
        va = FollowJumpIfPresent(reader, va, out byte[]? code, 320);
        if (code == null) return;

        for (int i = 0; i <= code.Length - 4; i++)
        {
            if (fieldsOff < 0 && code[i] == 0x48 && code[i + 1] == 0x8B)
            {
                if ((code[i + 2] & 0xC0) == 0x80 && (code[i + 2] & 0x07) != 4 && i + 7 <= code.Length)
                {
                    int disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 3, 4));
                    if (disp is >= 0x40 and <= 0x200)
                        fieldsOff = disp;
                }
                else if ((code[i + 2] & 0xC0) == 0x40 && (code[i + 2] & 0x07) != 4 && i + 4 <= code.Length)
                {
                    int disp = (sbyte)code[i + 3];
                    if (disp is >= 0x40 and <= 0x7F)
                        fieldsOff = disp;
                }
            }
            if (fieldStride == 0 && code[i] == 0x48 && code[i + 1] == 0xC1 && (code[i + 2] & 0xF8) == 0xE0)
            {
                int shift = code[i + 3] & 0x1F;
                if (shift is >= 4 and <= 6)
                    fieldStride = 1 << shift;
            }
            if (fieldStride == 0 && code[i] == 0x48 && code[i + 1] == 0x83 && (code[i + 2] & 0xF8) == 0xC0 && (code[i + 2] & 0x07) != 4)
            {
                int step = code[i + 3];
                if (step is 16 or 24 or 32 or 40 or 48 or 64)
                    fieldStride = step;
            }
        }
    }

    static int DecodeClassRuntimeInfoOffset(BoundedReader reader, ulong va, int depth = 0)
    {
        va = FollowJumpIfPresent(reader, va, out byte[]? code, 400);
        if (code == null) return -1;
        for (int i = 0; i <= code.Length - 11; i++)
        {
            if ((code[i] & 0xF2) == 0x40 && code[i + 1] == 0x8B)
            {
                byte mod = (byte)(code[i + 2] & 0xC0);
                int disp = -1;
                int after = 0;
                if (mod == 0x80 && i + 14 <= code.Length)
                {
                    disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 3, 4));
                    after = i + 7;
                }
                else if (mod == 0x40 && (code[i + 2] & 0x07) != 4 && i + 11 <= code.Length)
                {
                    disp = (sbyte)code[i + 3];
                    after = i + 4;
                }
                if (disp is >= 0x40 and <= 0x200 && code[after] == 0x48 && code[after + 1] == 0x85)
                {
                    for (int j = after + 2; j < Math.Min(code.Length - 3, after + 17); j++)
                    {
                        if (code[j] == 0x0F && code[j + 1] == 0xB7)
                            return disp;
                    }
                }
            }
        }
        if (depth == 0)
        {
            for (int i = 0; i <= Math.Min(64, code.Length - 5); i++)
            {
                if (code[i] == 0xE8)
                {
                    int rel = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 1, 4));
                    ulong callee = (ulong)((long)va + i + 5 + rel);
                    if (BoundedReader.Pointer(callee))
                    {
                        int nested = DecodeClassRuntimeInfoOffset(reader, callee, 1);
                        if (nested > 0) return nested;
                    }
                }
            }
        }
        return -1;
    }

    static void DecodeVTableStaticData(BoundedReader reader, ulong va,
        out int flagsOff, out byte initMask, out int vtableSizeOff, out int vtableArrayOff)
    {
        flagsOff = -1;
        initMask = 0;
        vtableSizeOff = -1;
        vtableArrayOff = -1;
        va = FollowJumpIfPresent(reader, va, out byte[]? code, 64);
        if (code == null) return;

        for (int i = 0; i <= code.Length - 4; i++)
        {
            if (flagsOff < 0 && code[i] == 0xF6 && code[i + 1] == 0x41)
            {
                flagsOff = (sbyte)code[i + 2];
                initMask = code[i + 3];
            }
            if (flagsOff < 0 && i + 7 <= code.Length && code[i] == 0xF6 && code[i + 1] == 0x81)
            {
                int disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 2, 4));
                if (disp is >= 0x10 and <= 0x200)
                {
                    flagsOff = disp;
                    initMask = code[i + 6];
                }
            }
            if (vtableSizeOff < 0 && code[i] == 0x48 && code[i + 1] == 0x63)
            {
                if ((code[i + 2] & 0xC0) == 0x40)
                    vtableSizeOff = (sbyte)code[i + 3];
                else if ((code[i + 2] & 0xC0) == 0x80 && i + 7 <= code.Length)
                {
                    int disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 3, 4));
                    if (disp is >= 0x40 and <= 0x240)
                        vtableSizeOff = disp;
                }
            }
            if (vtableArrayOff < 0 && code[i] == 0x48 && code[i + 1] == 0x8B)
            {
                if (code[i + 2] == 0x44 && i + 5 <= code.Length)
                    vtableArrayOff = (sbyte)code[i + 4];
                else if (code[i + 2] == 0x84 && i + 8 <= code.Length)
                {
                    int disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 4, 4));
                    if (disp is >= 0x20 and <= 0x240)
                        vtableArrayOff = disp;
                }
            }
        }
    }

    internal static int DecodeFieldOffsetOffset(BoundedReader reader, ulong va, int depth = 0)
    {
        va = FollowJumpIfPresent(reader, va, out byte[]? code, 64);
        if (code == null) return -1;
        for (int i = 0; i <= code.Length - 4; i++)
        {
            bool plainDisp8 = code[i] == 0x8B && (code[i + 1] & 0xC0) == 0x40 && (code[i + 1] & 0x07) != 4;
            bool rexDisp8 = code[i] == 0x48 && code[i + 1] == 0x63 && (code[i + 2] & 0xC0) == 0x40 && (code[i + 2] & 0x07) != 4;
            if (plainDisp8 || rexDisp8)
            {
                int off = (sbyte)code[i + (rexDisp8 ? 3 : 2)];
                for (int j = i + (rexDisp8 ? 4 : 3); j < Math.Min(code.Length, i + 12); j++)
                {
                    if (code[j] == 0xC3)
                        return off;
                }
            }
        }
        if (depth == 0)
        {
            for (int i = 0; i <= Math.Min(24, code.Length - 5); i++)
            {
                if (code[i] == 0xE8)
                {
                    int rel = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 1, 4));
                    ulong callee = (ulong)((long)va + i + 5 + rel);
                    if (BoundedReader.Pointer(callee))
                    {
                        int nested = DecodeFieldOffsetOffset(reader, callee, 1);
                        if (nested > 0) return nested;
                    }
                }
            }
        }
        return -1;
    }

    static void DecodeImageClassCache(BoundedReader reader, ulong va, out int imageClassCacheOff, out int classNextCacheOff)
    {
        imageClassCacheOff = -1;
        classNextCacheOff = -1;
        va = FollowJumpIfPresent(reader, va, out byte[]? code, 512);
        if (code == null) return;

        for (int i = 0; i <= code.Length - 14; i++)
        {
            if ((code[i] & 0xFB) == 0x48 && code[i + 1] == 0x8D && (code[i + 2] & 0xC7) == 0x05)
            {
                int leaReg = ((code[i] & 0x04) != 0 ? 8 : 0) | ((code[i + 2] >> 3) & 7);
                int rel = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 3, 4));
                ulong thunkVa = (ulong)((long)va + i + 7 + rel);
                int candidateNext = DecodeSimpleRegLea64(reader, thunkVa, 16);
                if (candidateNext > 0 && candidateNext <= 0x400)
                {
                    for (int j = i + 7; j <= Math.Min(code.Length - 7, i + 32); j++)
                    {
                        if ((code[j] & 0xFA) == 0x48 && code[j + 1] == 0x89 && (code[j + 2] & 0xC0) == 0x80)
                        {
                            int dstReg = ((code[j] & 0x04) != 0 ? 8 : 0) | ((code[j + 2] >> 3) & 7);
                            if (dstReg != leaReg)
                                continue;
                            int storedOff = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(j + 3, 4));
                            if (storedOff is >= 0x200 and <= 0x800)
                            {
                                imageClassCacheOff = storedOff - 0x10;
                                classNextCacheOff = candidateNext;
                                return;
                            }
                        }
                    }
                }
            }
        }

        // Unity 2019.x passes &image->class_cache directly via `lea rcx, [reg + off32]` followed by
        // loading the next_cache thunk and calling mono_internal_hash_table_init.
        for (int i = 0; i <= code.Length - 14; i++)
        {
            if ((code[i] & 0xFA) == 0x48 && code[i + 1] == 0x8D && (code[i + 2] & 0xC0) == 0x80
                && ((code[i + 2] >> 3) & 7) == 1)
            {
                int cacheOff = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 3, 4));
                if (cacheOff is < 0x200 or > 0x800) continue;
                int limit = Math.Min(code.Length - 7, i + 48);
                for (int j = i + 7; j <= limit; j++)
                {
                    if ((code[j] & 0xFB) == 0x48 && code[j + 1] == 0x8D && (code[j + 2] & 0xC7) == 0x05)
                    {
                        int rel = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(j + 3, 4));
                        ulong thunkVa = (ulong)((long)va + j + 7 + rel);
                        int candidateNext = DecodeSimpleRegLea64(reader, thunkVa, 16);
                        if (candidateNext is > 0 and <= 0x400)
                        {
                            for (int k = j + 7; k <= Math.Min(code.Length - 5, j + 28); k++)
                            {
                                if (code[k] == 0xE8)
                                {
                                    imageClassCacheOff = cacheOff;
                                    classNextCacheOff = candidateNext;
                                    return;
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    sealed record HeapCandidateClass(
        ulong KlassAddress,
        ulong VTableAddress,
        string ImageName,
        string ClassName,
        string Namespace,
        bool IsUnityObject,
        int CachedPtrOffset);

    static bool InheritsFromUnityObject(BoundedReader reader, MonoLayout layout, ulong klassPtr, ref int cachedPtrOffset)
    {
        if (layout.ClassParentOffset < 0) return false;
        ulong cur = klassPtr;
        for (int hop = 0; hop < 8 && BoundedReader.Pointer(cur); hop++)
        {
            if (!TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong parent)
                || !BoundedReader.Pointer(parent) || parent == cur)
                break;
            string? pName = ReadCString(reader,
                TryReadU64(reader, parent + (uint)layout.ClassNameOffset, out ulong pnPtr) ? pnPtr : 0, 64);
            string pNs = ReadCString(reader,
                TryReadU64(reader, parent + (uint)layout.ClassNamespaceOffset, out ulong pnsPtr) ? pnsPtr : 0, 64) ?? "";
            if (pName == "Object" && pNs == "UnityEngine")
            {
                if (cachedPtrOffset < 0)
                    cachedPtrOffset = FindFieldOffsetByName(reader, layout, parent, "m_CachedPtr");
                return true;
            }
            cur = parent;
        }
        return false;
    }

    static int FindFieldOffsetByName(BoundedReader reader, MonoLayout layout, ulong klassPtr, string targetName)
    {
        if (!TryReadI32(reader, klassPtr + (uint)layout.ClassFieldCountOffset, out int fCount)
            || fCount <= 0 || fCount > 64)
            return -1;
        if (!TryReadU64(reader, klassPtr + (uint)layout.ClassFieldsOffset, out ulong fBase)
            || !BoundedReader.Pointer(fBase))
            return -1;
        for (int i = 0; i < fCount; i++)
        {
            ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
            if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != klassPtr)
                break;
            string? fn = ReadCString(reader,
                TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 64);
            if (string.Equals(fn, targetName, StringComparison.Ordinal)
                && TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff)
                && fOff >= MonoObjectHeaderBytes && fOff < 0x100)
                return fOff;
        }
        return -1;
    }

    static byte[]? ReadBoundedBuffer(BoundedReader reader, ulong va, int totalBytes)
    {
        if (totalBytes <= 0 || totalBytes > 4 * 1024 * 1024) return null;
        if (totalBytes <= 524288) return reader.Raw(va, totalBytes);
        byte[] result = new byte[totalBytes];
        int offset = 0;
        while (offset < totalBytes)
        {
            int chunk = Math.Min(524288, totalBytes - offset);
            byte[]? part = reader.Raw(va + (ulong)offset, chunk);
            if (part == null || part.Length != chunk) return null;
            Buffer.BlockCopy(part, 0, result, offset, chunk);
            offset += chunk;
        }
        return result;
    }

    internal static bool AreGcHandleOffsetsValid(int stride, int bitmapOff, int entriesOff, int sizeOff, int typeOff) =>
        stride is >= 24 and <= 128
        && bitmapOff >= 0 && bitmapOff + 8 <= stride
        && entriesOff >= 0 && entriesOff + 8 <= stride
        && sizeOff >= 0 && sizeOff + 4 <= stride
        && typeOff >= 0 && typeOff + 1 <= stride;

    static int CollectLiveGcHandleInstances(
        BoundedReader reader,
        MonoLayout layout,
        Dictionary<ulong, HeapCandidateClass> vtableLookup,
        HashSet<(ulong Obj, ulong Klass)> alreadyVisited,
        List<FieldSpec> specs,
        int maxCount)
    {
        if (!AreGcHandleOffsetsValid(layout.GcHandleStride, layout.GcHandleBitmapOffset,
            layout.GcHandleEntriesOffset, layout.GcHandleSizeOffset, layout.GcHandleTypeOffset))
            return 0;

        int tableCount = Math.Clamp(layout.GcHandleTableCount, 3, 6);
        int headerBytes = tableCount * layout.GcHandleStride;
        byte[]? tablesRaw = reader.Raw(layout.GcHandlesArrayVa, headerBytes);
        if (tablesRaw == null || tablesRaw.Length != headerBytes)
            return 0;

        // Validate that gc_handles[idx].type == idx on at least 3 slots before walking any pointers.
        int validTypes = 0;
        for (int idx = 0; idx < tableCount; idx++)
        {
            int baseOff = idx * layout.GcHandleStride;
            if (baseOff + layout.GcHandleTypeOffset < tablesRaw.Length
                && tablesRaw[baseOff + layout.GcHandleTypeOffset] == idx)
                validTypes++;
        }
        if (validTypes < 3)
            return 0;

        var discovered = new List<(int Priority, ulong ObjPtr, HeapCandidateClass Cls, ulong NativeCachedPtr, ulong GcHandleSlotAddress, ulong GcHandleExpectedRaw)>();
        var seenObjs = new HashSet<ulong>();

        for (int idx = 0; idx < tableCount; idx++)
        {
            int baseOff = idx * layout.GcHandleStride;
            if (baseOff + layout.GcHandleStride > tablesRaw.Length)
                continue;

            ulong bitmapPtr = BinaryPrimitives.ReadUInt64LittleEndian(tablesRaw.AsSpan(baseOff + layout.GcHandleBitmapOffset, 8));
            ulong entriesPtr = BinaryPrimitives.ReadUInt64LittleEndian(tablesRaw.AsSpan(baseOff + layout.GcHandleEntriesOffset, 8));
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(tablesRaw.AsSpan(baseOff + layout.GcHandleSizeOffset, 4));
            byte hType = tablesRaw[baseOff + layout.GcHandleTypeOffset];

            if (hType != idx || size == 0 || size > 262144 || !BoundedReader.Pointer(bitmapPtr) || !BoundedReader.Pointer(entriesPtr))
                continue;

            int bitmapLen = (int)(((size + 31u) / 32u) * 4u);
            int entriesLen = (int)(size * 8u);
            byte[]? bmp = ReadBoundedBuffer(reader, bitmapPtr, bitmapLen);
            byte[]? ent = ReadBoundedBuffer(reader, entriesPtr, entriesLen);
            if (bmp == null || ent == null)
                continue;

            for (uint s = 0; s < size; s++)
            {
                uint word = BinaryPrimitives.ReadUInt32LittleEndian(bmp.AsSpan((int)((s >> 5) * 4u), 4));
                if ((word & (1u << (int)(s & 31u))) == 0)
                    continue;

                ulong rawVal = BinaryPrimitives.ReadUInt64LittleEndian(ent.AsSpan((int)(s * 8u), 8));
                if (rawVal == 0)
                    continue;

                // Mono Boehm GC hides weak-handle pointers with bitwise NOT (~ptr).
                ulong objPtr = hType <= 1 && rawVal > 0xFFFF000000000000UL ? ~rawVal : rawVal;
                if (!BoundedReader.Pointer(objPtr) || !seenObjs.Add(objPtr))
                    continue;

                if (!TryReadU64(reader, objPtr, out ulong objVtable)
                    || !vtableLookup.TryGetValue(objVtable, out var cls))
                    continue;

                if (alreadyVisited.Contains((objPtr, cls.KlassAddress)))
                    continue;

                // Sanity-check MonoThreadsSync* slot (+0x08): null or valid user pointer.
                if (!TryReadU64(reader, objPtr + 8, out ulong syncPtr)
                    || (syncPtr != 0 && !BoundedReader.Pointer(syncPtr)))
                    continue;

                ulong nativeCachedPtr = 0;
                if (cls.IsUnityObject)
                {
                    if (cls.CachedPtrOffset < MonoObjectHeaderBytes
                        || !TryReadU64(reader, objPtr + (uint)cls.CachedPtrOffset, out nativeCachedPtr)
                        || !BoundedReader.Pointer(nativeCachedPtr))
                        continue; // Destroyed / dead UnityEngine.Object -> skip!
                }

                int prio = GuidedDiscoveryHints.ScoreClassBoost(cls.ClassName) > 0
                    ? 0
                    : InferUnityClassTopology(cls.ClassName) switch
                    {
                        "player_core" => 0,
                        "player_child" => 1,
                        "scene_manager" => 2,
                        _ => 3
                    };
                ulong gcSlotAddr = entriesPtr + (ulong)(s * 8u);
                discovered.Add((prio, objPtr, cls, nativeCachedPtr, gcSlotAddr, rawVal));
            }
        }

        if (discovered.Count == 0)
            return 0;

        discovered.Sort((a, b) => a.Priority != b.Priority
            ? a.Priority.CompareTo(b.Priority)
            : string.Compare(a.Cls.ClassName, b.Cls.ClassName, StringComparison.OrdinalIgnoreCase));

        var perClassCount = new Dictionary<ulong, int>();
        int collectedObjects = 0;
        foreach (var (_, objPtr, cls, nativeCachedPtr, gcSlotAddr, gcRawVal) in discovered)
        {
            if (specs.Count >= maxCount || collectedObjects >= 64)
                break;
            int count = perClassCount.GetValueOrDefault(cls.KlassAddress);
            int cap = InferUnityClassTopology(cls.ClassName) == "player_core" ? 4 : 2;
            if (count >= cap)
                continue;
            perClassCount[cls.KlassAddress] = count + 1;
            alreadyVisited.Add((objPtr, cls.KlassAddress));

            string? instanceTag = count == 0 ? null : $"instance{count + 1}";
            int before = specs.Count;
            CollectHeapInstanceFields(
                reader, layout, cls, objPtr, nativeCachedPtr, instanceTag, specs, maxCount);
            for (int k = before; k < specs.Count; k++)
            {
                specs[k] = specs[k] with
                {
                    GcHandleSlotAddress = gcSlotAddr,
                    GcHandleExpectedRaw = gcRawVal
                };
            }
            if (specs.Count > before)
                collectedObjects++;
        }
        return collectedObjects;
    }

    static void CollectHeapInstanceFields(
        BoundedReader reader,
        MonoLayout layout,
        HeapCandidateClass cls,
        ulong objPtr,
        ulong nativeCachedPtr,
        string? instanceTag,
        List<FieldSpec> specs,
        int maxCount)
    {
        ulong currentKlass = cls.KlassAddress;
        var seenFields = new HashSet<string>(StringComparer.Ordinal);
        int nestedChildren = 0;
        int cachedOff = cls.IsUnityObject ? cls.CachedPtrOffset : 0;

        for (int depth = 0; depth < 3 && BoundedReader.Pointer(currentKlass) && specs.Count < maxCount; depth++)
        {
            string? curName = ReadCString(reader,
                TryReadU64(reader, currentKlass + (uint)layout.ClassNameOffset, out ulong ocn) ? ocn : 0, 128);
            string curNs = ReadCString(reader,
                TryReadU64(reader, currentKlass + (uint)layout.ClassNamespaceOffset, out ulong ocns) ? ocns : 0, 128) ?? "";
            if (string.IsNullOrWhiteSpace(curName) || IsNoiseNamespace(curNs))
                break;

            if (TryReadMonoClassFieldCount(reader, layout, currentKlass, out int fCount)
                && fCount > 0 && fCount <= 1024
                && TryReadU64(reader, currentKlass + (uint)layout.ClassFieldsOffset, out ulong fBase)
                && BoundedReader.Pointer(fBase))
            {
                for (int i = 0; i < fCount && specs.Count < maxCount; i++)
                {
                    ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != currentKlass)
                        break;
                    if (!TryReadU64(reader, fPtr, out ulong typePtr) || !BoundedReader.Pointer(typePtr))
                        continue;
                    if (!TryReadU16(reader, typePtr + (uint)layout.TypeAttrsOffset, out ushort attrs))
                        continue;
                    if ((attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0)
                        continue;
                    bool isInitOnly = (attrs & FieldAttrInitOnly) != 0;
                    if (!TryReadI8(reader, typePtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0)
                        continue;
                    if (isInitOnly && (byte)tk is not (MonoTypeClass or MonoTypeGenericInst or MonoTypeSzArray))
                        continue;
                    if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff)
                        || fOff < MonoObjectHeaderBytes || fOff >= 0x10000)
                        continue;

                    string fieldName = NormalizeFieldName(
                        ReadCString(reader, TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 96));
                    if (string.IsNullOrEmpty(fieldName) || IsCompilerGeneratedNoise(fieldName) || !seenFields.Add(fieldName))
                        continue;

                    if (MapScalarType((byte)tk) is { } scalarInfo)
                    {
                        var built = BuildSpec(
                            cls.KlassAddress, cls.VTableAddress, 0, objPtr, cls.VTableAddress, objPtr + (uint)fOff,
                            cls.ImageName, cls.ClassName, cls.Namespace, fieldName, instanceTag,
                            (byte)tk, scalarInfo);
                        specs.Add(built with
                        {
                            EvidenceRank = ScoreField(cls.ImageName, cls.ClassName, fieldName, isSingleton: true,
                                isBool: scalarInfo.TargetType == "Bool"),
                            IsHeapInstance = true,
                            NativeCachedPtrOffset = cachedOff,
                            NativeCachedPtr = nativeCachedPtr
                        });
                    }
                    else if ((byte)tk == MonoTypeValueType && !IsVisualOrAudioNoiseField(fieldName))
                    {
                        int startIdx = specs.Count;
                        TryCollectMonoValueTypeFields(
                            reader, layout, cls.ImageName, cls.ClassName, cls.Namespace, instanceTag, fieldName,
                            typePtr, objPtr + (uint)fOff, cls.KlassAddress, cls.VTableAddress, 0, objPtr, cls.VTableAddress,
                            specs, maxCount, parentClassName: null, parentStaticSlotAddr: 0, parentObjAddr: 0,
                            extraChainGuards: null);
                        for (int k = startIdx; k < specs.Count; k++)
                        {
                            specs[k] = specs[k] with
                            {
                                EvidenceRank = ScoreField(cls.ImageName, cls.ClassName, specs[k].FieldName, isSingleton: true,
                                    isBool: specs[k].TargetType == "Bool"),
                                IsHeapInstance = true,
                                NativeCachedPtrOffset = cachedOff,
                                NativeCachedPtr = nativeCachedPtr
                            };
                        }
                    }
                    else if ((byte)tk == MonoTypeSzArray && !IsVisualOrAudioNoiseField(fieldName))
                    {
                        TryCollectMonoPrimitiveArrayElements(
                            reader, layout, cls.ImageName, cls.ClassName, cls.Namespace, instanceTag, fieldName,
                            cls.KlassAddress, cls.VTableAddress, 0, objPtr, cls.VTableAddress, objPtr + (uint)fOff,
                            specs, maxCount, parentClassName: null, parentStaticSlotAddr: 0, parentObjAddr: 0,
                            nestedMemberHint: null,
                            isHeapInstance: true, nativeCachedPtrOffset: cachedOff, nativeCachedPtr: nativeCachedPtr);
                    }
                    else if ((byte)tk is MonoTypeClass or MonoTypeGenericInst && !IsVisualOrAudioNoiseField(fieldName))
                    {
                        ulong childRefAddr = objPtr + (uint)fOff;
                        if (!TryReadU64(reader, childRefAddr, out ulong childPtr)
                            || !BoundedReader.Pointer(childPtr) || childPtr == objPtr)
                            continue;
                        if (!TryReadU64(reader, childPtr, out ulong childVtable) || !BoundedReader.Pointer(childVtable))
                            continue;
                        if (!TryReadU64(reader, childVtable, out ulong childKlass) || !BoundedReader.Pointer(childKlass))
                            continue;
                        string? childClsName = ReadCString(reader,
                            TryReadU64(reader, childKlass + (uint)layout.ClassNameOffset, out ulong ccn) ? ccn : 0, 128);
                        string childClsNs = ReadCString(reader,
                            TryReadU64(reader, childKlass + (uint)layout.ClassNamespaceOffset, out ulong ccns) ? ccns : 0, 128) ?? "";
                        if (IsGenericListClass(childClsName, childClsNs))
                        {
                            TryCollectMonoGenericListElements(
                                reader, layout, cls.ImageName, cls.ClassName, cls.Namespace, instanceTag, fieldName,
                                cls.KlassAddress, cls.VTableAddress, 0, objPtr, cls.VTableAddress,
                                childRefAddr, childPtr, childVtable, childKlass,
                                specs, maxCount, parentClassName: null, parentStaticSlotAddr: 0, parentObjAddr: 0,
                                nestedMemberHint: null,
                                isHeapInstance: true, nativeCachedPtrOffset: cachedOff, nativeCachedPtr: nativeCachedPtr);
                            continue;
                        }
                        if (IsGenericDictionaryClass(childClsName, childClsNs))
                        {
                            TryCollectMonoGenericDictionaryElements(
                                reader, layout, cls.ImageName, cls.ClassName, cls.Namespace, instanceTag, fieldName,
                                cls.KlassAddress, cls.VTableAddress, 0, objPtr, cls.VTableAddress,
                                childRefAddr, childPtr, childVtable, childKlass,
                                specs, maxCount, parentClassName: null, parentStaticSlotAddr: 0, parentObjAddr: 0,
                                nestedMemberHint: null,
                                isHeapInstance: true, nativeCachedPtrOffset: cachedOff, nativeCachedPtr: nativeCachedPtr);
                            continue;
                        }
                        if (nestedChildren >= 4)
                            continue;
                        if (string.IsNullOrWhiteSpace(childClsName) || IsCompilerGeneratedNoise(childClsName)
                            || IsNoiseNamespace(childClsNs) || InferUnityClassTopology(childClsName) == "tool"
                            || IsMonoUiViewClass(reader, layout, childKlass, childClsName))
                            continue;
                        nestedChildren++;
                        int startIdx = specs.Count;
                        CollectSingletonInstanceFields(
                            reader, layout, cls.ImageName, cls.ClassName, cls.Namespace, fieldName,
                            childRefAddr, childPtr, childVtable, childKlass, specs, maxCount,
                            cls.ClassName, 0, objPtr, nestedDepth: 1);
                        for (int k = startIdx; k < specs.Count; k++)
                        {
                            specs[k] = specs[k] with
                            {
                                IsHeapInstance = true,
                                ParentObjectAddress = objPtr,
                                NativeCachedPtrOffset = cachedOff,
                                NativeCachedPtr = nativeCachedPtr
                            };
                        }
                    }
                }
            }

            if (layout.ClassParentOffset < 0 || !TryReadU64(reader, currentKlass + (uint)layout.ClassParentOffset, out ulong parent))
                break;
            currentKlass = parent;
        }
    }

    static void DecodeGcHandlesTable(
        BoundedReader reader, ulong va, ulong modBase, uint modSize,
        out ulong arrayVa, out int stride, out int tableCount,
        out int bitmapOff, out int entriesOff, out int sizeOff, out int typeOff)
    {
        arrayVa = 0;
        stride = 0;
        tableCount = 0;
        bitmapOff = 0;
        entriesOff = 8;
        sizeOff = 16;
        typeOff = 20;

        va = FollowJumpIfPresent(reader, va, out byte[]? code, 192);
        if (code == null || code.Length < 64) return;

        int leaEnd = -1;
        for (int i = 0; i <= Math.Min(48, code.Length - 7); i++)
        {
            if ((code[i] == 0x48 || code[i] == 0x4C) && code[i + 1] == 0x8D && (code[i + 2] & 0xC7) == 0x05)
            {
                int disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 3, 4));
                ulong target = (ulong)((long)va + i + 7 + disp);
                if (target >= modBase && target < modBase + modSize)
                {
                    arrayVa = target;
                    leaEnd = i + 7;
                    break;
                }
            }
        }
        if (arrayVa == 0) return;

        // Decode stride (e.g. `lea rdx, [rcx+rcx*4]; lea rbx, [rax+rdx*8]` => 5*8=40, or `imul reg, reg, imm8`)
        int searchEnd = Math.Min(code.Length - 4, leaEnd + 44);
        for (int i = leaEnd; i < searchEnd; i++)
        {
            // Pattern A: `48 8D <modrm:sib> <sib:scale4+base>` (`[r + r*4]`, *5) followed shortly by `48 8D <modrm:sib> <sib:scale8>` (*8 => 40)
            if (code[i] == 0x48 && code[i + 1] == 0x8D && (code[i + 2] & 0xC7) == 0x04 && (code[i + 3] & 0xC0) == 0x80)
            {
                for (int j = i + 4; j < Math.Min(code.Length - 4, i + 12); j++)
                {
                    if ((code[j] == 0x48 || code[j] == 0x4A) && code[j + 1] == 0x8D && (code[j + 2] & 0xC7) == 0x04)
                    {
                        int mul = 1 << ((code[j + 3] >> 6) & 3);
                        stride = 5 * mul;
                        break;
                    }
                }
                if (stride > 0) break;
            }
            // Pattern B: `6B <modrm> <imm8>` (`imul reg, reg, imm8`)
            if (code[i] == 0x6B && (code[i + 1] & 0xC0) == 0xC0 && code[i + 2] is >= 24 and <= 96)
            {
                stride = code[i + 2];
                break;
            }
        }

        // Decode tableCount (`cmp ecx, imm8` / `cmp r8d, imm8`)
        for (int i = leaEnd; i < Math.Min(code.Length - 3, leaEnd + 52); i++)
        {
            if (code[i] == 0x83 && (code[i + 1] & 0xF8) == 0xF8 && code[i + 2] is >= 3 and <= 6)
            {
                tableCount = code[i + 2];
                break;
            }
        }

        // Decode HandleData member offsets: `cmp r32, [rbx+sizeOff]` (`3B 73 10`), `cmp byte [rbx+typeOff], 1` (`80 7B 14 01`), `mov rax, [rbx+entriesOff]` (`48 8B 43 08`)
        int decodedSize = -1, decodedType = -1, decodedEntries = -1;
        for (int i = leaEnd + 16; i < code.Length - 4; i++)
        {
            if (decodedSize < 0 && code[i] == 0x3B && (code[i + 1] & 0xC0) == 0x40 && code[i + 2] is >= 0x08 and <= 0x30)
                decodedSize = code[i + 2];
            if (decodedType < 0 && code[i] == 0x80 && (code[i + 1] & 0xF8) == 0x78 && code[i + 2] is >= 0x10 and <= 0x38 && code[i + 3] == 0x01)
            {
                decodedType = code[i + 2];
                for (int j = i + 4; j < Math.Min(code.Length - 4, i + 16); j++)
                {
                    if (code[j] == 0x48 && code[j + 1] == 0x8B && (code[j + 2] & 0xC0) == 0x40 && code[j + 3] is >= 0x08 and <= 0x28)
                    {
                        decodedEntries = code[j + 3];
                        break;
                    }
                }
            }
        }

        if (decodedSize >= 0) sizeOff = decodedSize;
        if (decodedType >= 0) typeOff = decodedType;
        if (decodedEntries >= 0) entriesOff = decodedEntries;
        if (stride == 0 && decodedSize == 0x10 && decodedType == 0x14) stride = 0x28;
        if (tableCount == 0 && stride > 0) tableCount = 5;
        if (tableCount < 3 || !AreGcHandleOffsetsValid(stride, bitmapOff, entriesOff, sizeOff, typeOff))
        {
            arrayVa = 0;
            stride = 0;
            tableCount = 0;
        }
    }

    static bool VerifyObjectGetClass(BoundedReader reader, ulong va)
    {
        va = FollowJumpIfPresent(reader, va, out byte[]? code, 16);
        if (code != null && code.Length >= 7
            && code[0] == 0x48 && code[1] == 0x8B && code[2] == 0x01
            && code[3] == 0x48 && code[4] == 0x8B && code[5] == 0x00
            && code[6] == 0xC3)
            return true;
        // Unity 2021.3 / 2022.3 / 6 Mono Coop-GC wrapper: `mov rax, [rdi]` (48 8B 07) ... `mov rdi, [rax]` (48 8B 38)
        byte[]? wrapped = reader.Read(va, 220);
        if (wrapped != null && wrapped.Length >= 180 && HasCoopGcWrapperPrologue(wrapped))
        {
            for (int i = 120; i <= wrapped.Length - 14; i++)
            {
                if (wrapped[i] == 0x48 && wrapped[i + 1] == 0x8B && wrapped[i + 2] == 0x07)
                {
                    for (int j = i + 3; j <= Math.Min(wrapped.Length - 3, i + 12); j++)
                    {
                        if (wrapped[j] == 0x48 && wrapped[j + 1] == 0x8B && wrapped[j + 2] == 0x38)
                            return true;
                    }
                }
            }
        }
        return false;
    }

    #endregion
}
