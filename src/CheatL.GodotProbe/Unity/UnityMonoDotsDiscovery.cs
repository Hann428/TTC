// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using CheatL.Core;

namespace CheatL.GodotProbe.Unity;

internal static partial class UnityMonoRuntimeDiscovery
{
    /// <summary>
    /// Universal zero-injection reader for Unity DOTS (<c>Unity.Entities</c> ECS 1.x) runtime chunks.
    /// Resolves all offsets dynamically from <c>Unity.Entities.dll</c> Mono reflection metadata so it works
    /// across Entities 1.0–1.4+ games without game-specific addresses or hardcoded struct layouts.
    /// </summary>
    internal sealed class MonoDotsContext
    {
        public int EmDataAccessOff { get; init; }
        public int EdaStoreOff { get; init; }
        public int EcsArchetypesOff { get; init; }
        public ulong EntityStorePtr { get; init; }
        public ulong ChunkStorePtr { get; init; }
        public int EsDataBlocksOff { get; init; }
        public int DbEntityInChunkOff { get; init; }
        public int DbVersionsOff { get; init; }
        public int CsMegachunkOff { get; init; }
        public int Log2ChunksPerMegachunk { get; init; }
        public int ChunksPerMegachunk { get; init; }
        public int Log2ChunkSize { get; init; }
        public int ArchChunksOff { get; init; }
        public int ArchTypesOff { get; init; }
        public int ArchEntityCountOff { get; init; }
        public int ArchTypesCountOff { get; init; }
        public int ArchOffsetsOff { get; init; }
        public int ArchSizeOfsOff { get; init; }
        public int ArchFirstBufferCompOff { get; init; }
        public int AcdDataOff { get; init; }
        public int AcdCountOff { get; init; }
        public Dictionary<int, (ulong TypePtr, ulong KlassPtr, string Name, string Ns)> TypeMap { get; init; } = new();
        public HashSet<ulong> VisitedEntityComponentSlots { get; } = new();
        public ulong LastMatchedArchetype { get; set; }
    }

    internal sealed record MonoDotsBinding(
        MonoDotsContext Dots,
        ulong EntityMgrOffsetInOwner,
        ulong EntityOffsetInOwner,
        int ComponentTypeIndex,
        ulong FieldOffsetInComponent,
        ulong? ZeroGuardOffsetInComponent = null,
        int ZeroGuardSize = 0);

    static bool TryGetMonoStructFieldOffset(
        BoundedReader reader, MonoLayout layout, ulong klassPtr, string fieldName, out int relOffset, out ulong fieldTypePtr, bool isStatic = false)
    {
        relOffset = -1;
        fieldTypePtr = 0;
        if (!TryReadMonoClassFieldCount(reader, layout, klassPtr, out int fCount) || fCount <= 0 || fCount > 512)
            return false;
        if (!TryReadU64(reader, klassPtr + (uint)layout.ClassFieldsOffset, out ulong fBase) || !BoundedReader.Pointer(fBase))
            return false;
        for (int i = 0; i < fCount; i++)
        {
            ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
            if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fp) || fp != klassPtr) break;
            if (!TryReadU64(reader, fPtr, out ulong tPtr) || !BoundedReader.Pointer(tPtr)) continue;
            if (!TryReadU16(reader, tPtr + (uint)layout.TypeAttrsOffset, out ushort attrs)) continue;
            if ((attrs & FieldAttrLiteral) != 0) continue;
            bool fieldIsStatic = (attrs & FieldAttrStatic) != 0;
            if (fieldIsStatic != isStatic) continue;
            string? fn = ReadCString(reader, TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 96);
            if (!string.Equals(fn, fieldName, StringComparison.Ordinal)) continue;
            if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int rawOff)) continue;
            if (!isStatic && rawOff < MonoObjectHeaderBytes) continue;
            relOffset = isStatic ? rawOff : rawOff - MonoObjectHeaderBytes;
            fieldTypePtr = tPtr;
            return true;
        }
        return false;
    }

    static MonoDotsContext? TryBuildMonoDotsContext(
        BoundedReader reader, MonoLayout layout, int domainId, ulong unityEntitiesImagePtr)
    {
        if (!BoundedReader.Pointer(unityEntitiesImagePtr)) return null;
        var seen = new HashSet<ulong>();
        var classes = CollectClassesFromCache(reader, layout, unityEntitiesImagePtr, seen, maxPerImage: 16384);
        ulong kEm = 0, kEda = 0, kEcs = 0, kEs = 0, kDb = 0, kCs = 0, kArch = 0, kAcd = 0, kTm = 0;
        foreach (ulong k in classes)
        {
            string? name = ReadCString(reader, TryReadU64(reader, k + (uint)layout.ClassNameOffset, out ulong np) ? np : 0, 96);
            string ns = ReadCString(reader, TryReadU64(reader, k + (uint)layout.ClassNamespaceOffset, out ulong nsp) ? nsp : 0, 96) ?? "";
            if (string.IsNullOrEmpty(name)) continue;
            if (name == "DataBlock" && TryGetMonoStructFieldOffset(reader, layout, k, "entityInChunk", out _, out _)) { kDb = k; continue; }
            if (name == "EntityStore" && TryGetMonoStructFieldOffset(reader, layout, k, "m_DataBlocks", out _, out _)) { kEs = k; continue; }
            if (name == "ChunkStore" && TryGetMonoStructFieldOffset(reader, layout, k, "m_megachunk", out _, out _)) { kCs = k; continue; }
            if (ns != "Unity.Entities") continue;
            switch (name)
            {
                case "EntityManager": kEm = k; break;
                case "EntityDataAccess": kEda = k; break;
                case "EntityComponentStore": kEcs = k; break;
                case "EntityStore": kEs = k; break;
                case "ChunkStore": kCs = k; break;
                case "Archetype": kArch = k; break;
                case "ArchetypeChunkData": kAcd = k; break;
                case "TypeManager": kTm = k; break;
            }
        }
        if (kEm == 0 || kEda == 0 || kEcs == 0 || kEs == 0 || kDb == 0 || kCs == 0 || kArch == 0 || kAcd == 0 || kTm == 0)
            return null;

        if (!TryGetMonoStructFieldOffset(reader, layout, kEm, "m_EntityDataAccess", out int emDataAccessOff, out _)
            || !TryGetMonoStructFieldOffset(reader, layout, kEda, "m_EntityComponentStore", out int edaStoreOff, out _)
            || !TryGetMonoStructFieldOffset(reader, layout, kEcs, "m_Archetypes", out int ecsArchOff, out _)
            || !TryGetMonoStructFieldOffset(reader, layout, kEcs, "s_entityStore", out int ecsEntityStoreStaticOff, out _, isStatic: true)
            || !TryGetMonoStructFieldOffset(reader, layout, kEcs, "s_chunkStore", out int ecsChunkStoreStaticOff, out _, isStatic: true)
            || !TryGetMonoStructFieldOffset(reader, layout, kEs, "m_DataBlocks", out int esDataBlocksOff, out _)
            || !TryGetMonoStructFieldOffset(reader, layout, kDb, "entityInChunk", out int dbEicOff, out _)
            || !TryGetMonoStructFieldOffset(reader, layout, kDb, "versions", out int dbVerOff, out _)
            || !TryGetMonoStructFieldOffset(reader, layout, kCs, "m_megachunk", out int csMegaOff, out _)
            || !TryGetMonoStructFieldOffset(reader, layout, kCs, "log2ChunksPerMegachunk", out int csLog2ChunksOff, out _, isStatic: true)
            || !TryGetMonoStructFieldOffset(reader, layout, kCs, "chunksPerMegachunk", out int csChunksPerMegaOff, out _, isStatic: true)
            || !TryGetMonoStructFieldOffset(reader, layout, kCs, "Log2ChunkSizeInBytesRoundedUpToPow2", out int csLog2SizeOff, out _, isStatic: true)
            || !TryGetMonoStructFieldOffset(reader, layout, kArch, "Chunks", out int archChunksOff, out _)
            || !TryGetMonoStructFieldOffset(reader, layout, kArch, "Types", out int archTypesOff, out _)
            || !TryGetMonoStructFieldOffset(reader, layout, kArch, "EntityCount", out int archEntCountOff, out _)
            || !TryGetMonoStructFieldOffset(reader, layout, kArch, "TypesCount", out int archTypesCountOff, out _)
            || !TryGetMonoStructFieldOffset(reader, layout, kArch, "Offsets", out int archOffsetsOff, out _)
            || !TryGetMonoStructFieldOffset(reader, layout, kArch, "SizeOfs", out int archSizeOfsOff, out _)
            || !TryGetMonoStructFieldOffset(reader, layout, kAcd, "m_Data", out int acdDataOff, out _)
            || !TryGetMonoStructFieldOffset(reader, layout, kAcd, "<Count>k__BackingField", out int acdCountOff, out _)
            || !TryGetMonoStructFieldOffset(reader, layout, kTm, "s_Types", out int tmTypesStaticOff, out _, isStatic: true))
        {
            return null;
        }
        TryGetMonoStructFieldOffset(reader, layout, kArch, "FirstBufferComponent", out int archFirstBufOff, out _);

        // Read static SharedStatic<EntityStore>._buffer and SharedStatic<ChunkStore>._buffer
        if (!TryGetClassVTable(reader, layout, kEcs, domainId, out ulong ecsVt)
            || !TryGetStaticFieldData(reader, layout, kEcs, ecsVt, out ulong ecsStaticData))
            return null;
        if (!TryReadU64(reader, ecsStaticData + (uint)ecsEntityStoreStaticOff, out ulong entityStorePtr)
            || !BoundedReader.Pointer(entityStorePtr))
            return null;
        if (!TryReadU64(reader, ecsStaticData + (uint)ecsChunkStoreStaticOff, out ulong chunkStorePtr)
            || !BoundedReader.Pointer(chunkStorePtr))
            return null;

        // Read ChunkStore static shift/mask constants
        if (!TryGetClassVTable(reader, layout, kCs, domainId, out ulong csVt)
            || !TryGetStaticFieldData(reader, layout, kCs, csVt, out ulong csStaticData))
            return null;
        if (!TryReadI32(reader, csStaticData + (uint)csLog2ChunksOff, out int log2ChunksPerMega)
            || !TryReadI32(reader, csStaticData + (uint)csChunksPerMegaOff, out int chunksPerMega)
            || !TryReadI32(reader, csStaticData + (uint)csLog2SizeOff, out int log2ChunkSize)
            || chunksPerMega <= 0 || (chunksPerMega & (chunksPerMega - 1)) != 0
            || log2ChunkSize is < 10 or > 20)
            return null;

        // Build TypeIndex -> (MonoType*, MonoClass*, Name, Ns) from TypeManager.s_Types (List<System.Type>)
        var typeMap = new Dictionary<int, (ulong TypePtr, ulong KlassPtr, string Name, string Ns)>();
        if (TryGetClassVTable(reader, layout, kTm, domainId, out ulong tmVt)
            && TryGetStaticFieldData(reader, layout, kTm, tmVt, out ulong tmStaticData)
            && TryReadU64(reader, tmStaticData + (uint)tmTypesStaticOff, out ulong typesListPtr)
            && BoundedReader.Pointer(typesListPtr)
            && TryReadU64(reader, typesListPtr, out ulong typesListVt) && BoundedReader.Pointer(typesListVt)
            && TryReadU64(reader, typesListVt, out ulong typesListKlass) && BoundedReader.Pointer(typesListKlass)
            && TryFindMonoInstanceFieldOffsets(reader, layout, typesListKlass, out int itemsOff, out int sizeOff,
                "_items", "items", MonoTypeSzArray, "_size", "size")
            && TryReadI32(reader, typesListPtr + (uint)sizeOff, out int typeCount) && typeCount is > 0 and <= 16384
            && TryReadU64(reader, typesListPtr + (uint)itemsOff, out ulong itemsArrPtr) && BoundedReader.Pointer(itemsArrPtr))
        {
            int cap = Math.Min(typeCount, 8192);
            byte[]? rawTypeObjs = reader.Raw(itemsArrPtr + ManagedArrayDataOffset, cap * 8);
            if (rawTypeObjs != null)
            {
                for (int i = 0; i < cap; i++)
                {
                    ulong rtObj = BinaryPrimitives.ReadUInt64LittleEndian(rawTypeObjs.AsSpan(i * 8, 8));
                    if (!BoundedReader.Pointer(rtObj)) continue;
                    // MonoReflectionType: MonoObject header (0x10) followed by MonoType* at +0x10
                    if (!TryReadU64(reader, rtObj + 0x10, out ulong monoTypePtr) || !BoundedReader.Pointer(monoTypePtr))
                        continue;
                    if (!TryReadI8(reader, monoTypePtr + (uint)layout.TypeKindOffset, out sbyte tk) || (byte)tk != MonoTypeValueType)
                        continue;
                    if (layout.TypeDataOffset < 0 || !TryReadU64(reader, monoTypePtr + (uint)layout.TypeDataOffset, out ulong compKlass)
                        || !BoundedReader.Pointer(compKlass))
                        continue;
                    string? compName = ReadCString(reader, TryReadU64(reader, compKlass + (uint)layout.ClassNameOffset, out ulong cnp) ? cnp : 0, 128);
                    string compNs = ReadCString(reader, TryReadU64(reader, compKlass + (uint)layout.ClassNamespaceOffset, out ulong cnsp) ? cnsp : 0, 128) ?? "";
                    if (string.IsNullOrWhiteSpace(compName) || IsCompilerGeneratedNoise(compName)
                        || IsNoiseNamespace(compNs) || IsSkippedValueTypeStruct(compName, compNs))
                        continue;
                    typeMap[i] = (monoTypePtr, compKlass, compName, compNs);
                }
            }
        }
        if (typeMap.Count == 0)
            return null;

        return new MonoDotsContext
        {
            EmDataAccessOff = emDataAccessOff,
            EdaStoreOff = edaStoreOff,
            EcsArchetypesOff = ecsArchOff,
            EntityStorePtr = entityStorePtr,
            ChunkStorePtr = chunkStorePtr,
            EsDataBlocksOff = esDataBlocksOff,
            DbEntityInChunkOff = dbEicOff,
            DbVersionsOff = dbVerOff,
            CsMegachunkOff = csMegaOff,
            Log2ChunksPerMegachunk = log2ChunksPerMega,
            ChunksPerMegachunk = chunksPerMega,
            Log2ChunkSize = log2ChunkSize,
            ArchChunksOff = archChunksOff,
            ArchTypesOff = archTypesOff,
            ArchEntityCountOff = archEntCountOff,
            ArchTypesCountOff = archTypesCountOff,
            ArchOffsetsOff = archOffsetsOff,
            ArchSizeOfsOff = archSizeOfsOff,
            ArchFirstBufferCompOff = archFirstBufOff,
            AcdDataOff = acdDataOff,
            AcdCountOff = acdCountOff,
            TypeMap = typeMap
        };
    }

    internal static bool IsRelevantDotsEntityField(string fieldName)
    {
        string low = fieldName.TrimStart('_').ToLowerInvariant();
        if (low.Contains("boss", StringComparison.Ordinal) || low.Contains("enemy", StringComparison.Ordinal)
            || low.Contains("monster", StringComparison.Ordinal) || low.Contains("around", StringComparison.Ordinal)
            || low.Contains("center", StringComparison.Ordinal) || low.Contains("camera", StringComparison.Ordinal)
            || low.Contains("prefab", StringComparison.Ordinal) || low.Contains("effect", StringComparison.Ordinal)
            || low.Contains("ghost", StringComparison.Ordinal))
            return false;
        return low.Contains("player", StringComparison.Ordinal)
            || low.Contains("hero", StringComparison.Ordinal)
            || low.Contains("self", StringComparison.Ordinal)
            || low.Contains("myentity", StringComparison.Ordinal)
            || low.Contains("local", StringComparison.Ordinal)
            || low.Contains("character", StringComparison.Ordinal)
            || low.Contains("main", StringComparison.Ordinal);
    }

    static void TryCollectMonoDotsEntityFields(
        BoundedReader reader, MonoLayout layout, MonoDotsContext dots,
        string imageName, string ownerClsName, string ownerClsNs, string? singletonMember,
        string entityFieldName, ulong entityMgrAddr, ulong entityAddr,
        ulong ownerKlass, ulong ownerVtable, ulong staticSlotAddr, ulong objPtr, ulong objVtable,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards)
    {
        if (specs.Count >= maxCount) return;
        if (!TryReadI32(reader, entityAddr, out int entityIndex)
            || !TryReadI32(reader, entityAddr + 4, out int entityVersion)
            || entityIndex < 0 || entityIndex >= 16_000_000 || entityVersion <= 0)
            return;

        // 1. EntityStore lookup: entityIndex -> (chunkIndex, indexInChunk) + version check
        int blockIdx = entityIndex / 8192;
        int inBlock = entityIndex % 8192;
        if (!TryReadU64(reader, dots.EntityStorePtr + (uint)dots.EsDataBlocksOff + (ulong)(blockIdx * 8), out ulong blockPtr)
            || !BoundedReader.Pointer(blockPtr))
            return;
        if (!TryReadI32(reader, blockPtr + (uint)dots.DbVersionsOff + (ulong)(inBlock * 4), out int liveVersion)
            || liveVersion != entityVersion)
            return;
        ulong eicAddr = blockPtr + (uint)dots.DbEntityInChunkOff + (ulong)(inBlock * 8);
        if (!TryReadI32(reader, eicAddr, out int chunkIndex)
            || !TryReadI32(reader, eicAddr + 4, out int indexInChunk)
            || chunkIndex < 0 || indexInChunk < 0 || indexInChunk >= 128)
            return;

        // 2. ChunkStore lookup: chunkIndex -> Chunk*
        int megaIdx = chunkIndex >> (dots.Log2ChunksPerMegachunk & 31);
        int subIdx = chunkIndex & (dots.ChunksPerMegachunk - 1);
        if (megaIdx < 0 || megaIdx >= 4096) return;
        if (!TryReadU64(reader, dots.ChunkStorePtr + (uint)dots.CsMegachunkOff + (ulong)(megaIdx * 8), out ulong megaPtr)
            || !BoundedReader.Pointer(megaPtr))
            return;
        ulong chunkPtr = megaPtr + ((ulong)subIdx << (dots.Log2ChunkSize & 31));
        if (!BoundedReader.Pointer(chunkPtr)) return;

        // 3. EntityManager -> EntityDataAccess -> EntityComponentStore.m_Archetypes -> find owning Archetype*
        if (!TryReadU64(reader, entityMgrAddr + (uint)dots.EmDataAccessOff, out ulong edaPtr)
            || !BoundedReader.Pointer(edaPtr))
            return;
        ulong ecsBase = edaPtr + (uint)dots.EdaStoreOff;
        if (!TryReadU64(reader, ecsBase + (uint)dots.EcsArchetypesOff, out ulong archListPtr)
            || !BoundedReader.Pointer(archListPtr)
            || !TryReadI32(reader, ecsBase + (uint)dots.EcsArchetypesOff + 8, out int archCount)
            || archCount <= 0 || archCount > 16384)
            return;

        ulong matchedArch = 0;
        byte[]? rawArchPtrs = reader.Raw(archListPtr, Math.Min(archCount, 4096) * 8);
        if (rawArchPtrs == null) return;
        int archScanCap = rawArchPtrs.Length / 8;
        for (int a = 0; a < archScanCap; a++)
        {
            ulong archPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawArchPtrs.AsSpan(a * 8, 8));
            if (!BoundedReader.Pointer(archPtr)) continue;
            if (!TryReadI32(reader, archPtr + (uint)dots.ArchEntityCountOff, out int archEntCount) || archEntCount <= 0)
                continue;
            if (!TryReadI32(reader, archPtr + (uint)dots.ArchChunksOff + (uint)dots.AcdCountOff, out int cCount)
                || cCount <= 0 || cCount > 16384)
                continue;
            if (!TryReadU64(reader, archPtr + (uint)dots.ArchChunksOff + (uint)dots.AcdDataOff, out ulong cDataPtr)
                || !BoundedReader.Pointer(cDataPtr))
                continue;
            byte[]? rawChunkIndices = reader.Raw(cDataPtr, Math.Min(cCount, 2048) * 4);
            if (rawChunkIndices == null) continue;
            int ciCap = rawChunkIndices.Length / 4;
            for (int k = 0; k < ciCap; k++)
            {
                if (BinaryPrimitives.ReadInt32LittleEndian(rawChunkIndices.AsSpan(k * 4, 4)) == chunkIndex)
                {
                    matchedArch = archPtr;
                    break;
                }
            }
            if (matchedArch != 0) break;
        }
        if (matchedArch == 0) return;

        // 4. Read Archetype component layout & self-calibrate Chunk.Buffer base offset (64 vs 0)
        static bool IsNativePtr(ulong p) => p >= 0x10000UL && p < 0x0000_7FFF_FFFF_FFFFUL;
        if (!TryReadI32(reader, matchedArch + (uint)dots.ArchTypesCountOff, out int typesCount)
            || typesCount < 2 || typesCount > 128)
            return;
        if (!TryReadU64(reader, matchedArch + (uint)dots.ArchTypesOff, out ulong typesPtr) || !IsNativePtr(typesPtr)
            || !TryReadU64(reader, matchedArch + (uint)dots.ArchOffsetsOff, out ulong offsetsPtr) || !IsNativePtr(offsetsPtr)
            || !TryReadU64(reader, matchedArch + (uint)dots.ArchSizeOfsOff, out ulong sizeOfsPtr) || !IsNativePtr(sizeOfsPtr))
            return;

        int firstBufferComp = typesCount;
        if (dots.ArchFirstBufferCompOff >= 0 && TryReadU8(reader, matchedArch + (uint)dots.ArchFirstBufferCompOff, out byte fbc) && fbc > 0 && fbc <= typesCount)
            firstBufferComp = fbc;

        byte[]? rawTypes = reader.Raw(typesPtr, typesCount * 4);
        byte[]? rawOffsets = reader.Raw(offsetsPtr, typesCount * 4);
        byte[]? rawSizeOfs = reader.Raw(sizeOfsPtr, typesCount * 2);
        if (rawTypes == null || rawOffsets == null || rawSizeOfs == null) return;

        int off0 = BinaryPrimitives.ReadInt32LittleEndian(rawOffsets.AsSpan(0, 4));
        if (off0 < 0 || off0 >= 16384) return;
        ulong expectedEntSlot64 = chunkPtr + 64UL + (ulong)off0 + (ulong)(indexInChunk * 8);
        ulong expectedEntSlot0 = chunkPtr + (ulong)off0 + (ulong)(indexInChunk * 8);
        ulong chunkBufBase;
        ulong entitySlotAddr;
        if (TryReadI32(reader, expectedEntSlot64, out int eIdx64) && eIdx64 == entityIndex
            && TryReadI32(reader, expectedEntSlot64 + 4, out int eVer64) && eVer64 == entityVersion)
        {
            chunkBufBase = 64UL;
            entitySlotAddr = expectedEntSlot64;
        }
        else if (TryReadI32(reader, expectedEntSlot0, out int eIdx0) && eIdx0 == entityIndex
            && TryReadI32(reader, expectedEntSlot0 + 4, out int eVer0) && eVer0 == entityVersion)
        {
            chunkBufBase = 0UL;
            entitySlotAddr = expectedEntSlot0;
        }
        else
        {
            return;
        }

        // Guard both the singleton's Entity field AND the exact Entity slot inside the Chunk!
        byte[] entBytes = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(entBytes.AsSpan(0, 4), entityIndex);
        BinaryPrimitives.WriteInt32LittleEndian(entBytes.AsSpan(4, 4), entityVersion);
        var guards = new List<Godot4MemoryGuard>((extraChainGuards?.Count ?? 0) + 2);
        if (extraChainGuards != null) guards.AddRange(extraChainGuards);
        guards.Add(new Godot4MemoryGuard(entityAddr, entBytes));
        guards.Add(new Godot4MemoryGuard(entitySlotAddr, entBytes));

        // 5. Walk every unmanaged gameplay IComponentData struct on this live entity and attach dynamic MonoDotsBinding
        // so ReadCurrent & FollowManagedLock seamlessly follow DOTS Chunk/Archetype structural moves and room transitions!
        ulong emRelOff = entityMgrAddr >= objPtr ? entityMgrAddr - objPtr : 0;
        ulong entRelOff = entityAddr >= objPtr ? entityAddr - objPtr : 0;
        bool canBindDynamic = objPtr != 0 && entityMgrAddr >= objPtr && entityAddr >= objPtr
            && emRelOff < 0x10000UL && entRelOff < 0x10000UL;
        int baseGuardCount = extraChainGuards?.Count ?? 0;

        int compCap = Math.Min(typesCount, firstBufferComp);
        for (int ci = 1; ci < compCap && specs.Count < maxCount; ci++)
        {
            int rawTi = BinaryPrimitives.ReadInt32LittleEndian(rawTypes.AsSpan(ci * 4, 4));
            int typeIdx = rawTi & 0x00FFFFFF;
            int compOff = BinaryPrimitives.ReadInt32LittleEndian(rawOffsets.AsSpan(ci * 4, 4));
            ushort compSize = BinaryPrimitives.ReadUInt16LittleEndian(rawSizeOfs.AsSpan(ci * 2, 2));
            if (compSize == 0 || compOff < 0 || compOff >= 16384) continue;
            if (!dots.TypeMap.TryGetValue(typeIdx, out var compInfo)) continue;

            ulong compAddr = chunkPtr + chunkBufBase + (ulong)compOff + (ulong)(indexInChunk * compSize);
            if (!dots.VisitedEntityComponentSlots.Add(compAddr)) continue;

            int beforeIdx = specs.Count;
            TryCollectMonoValueTypeFields(
                reader, layout, imageName, ownerClsName, ownerClsNs, singletonMember,
                $"{entityFieldName}.{compInfo.Name}", compInfo.TypePtr, compAddr,
                ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable,
                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr,
                canBindDynamic ? extraChainGuards : guards, structDepth: 0);

            if (canBindDynamic)
            {
                dots.LastMatchedArchetype = matchedArch;
                for (int k = beforeIdx; k < specs.Count; k++)
                {
                    var sp = specs[k];
                    if (sp.FieldAddress < compAddr || sp.FieldAddress - compAddr >= compSize) continue;
                    ulong fieldOffInComp = sp.FieldAddress - compAddr;
                    ulong? zeroGuardOff = null;
                    int zeroGuardSize = 0;
                    IReadOnlyList<Godot4MemoryGuard>? cleanedGuards = sp.ExtraChainGuards;
                    if (sp.ExtraChainGuards is { Count: > 0 } eg && eg.Count > baseGuardCount)
                    {
                        var kept = new List<Godot4MemoryGuard>(eg.Count);
                        foreach (var g in eg)
                        {
                            if (g.Address >= compAddr && g.Address - compAddr < compSize
                                && g.Bytes.Length is 4 or 8 && g.Bytes.All(static b => b == 0)
                                && zeroGuardOff == null)
                            {
                                zeroGuardOff = g.Address - compAddr;
                                zeroGuardSize = g.Bytes.Length;
                                continue;
                            }
                            kept.Add(g);
                        }
                        cleanedGuards = kept.Count > 0 ? kept : null;
                    }
                    specs[k] = sp with
                    {
                        ExtraChainGuards = cleanedGuards,
                        DotsBinding = new MonoDotsBinding(dots, emRelOff, entRelOff, typeIdx, fieldOffInComp, zeroGuardOff, zeroGuardSize)
                    };
                }
            }
        }
    }

    static bool TryMatchChunkInArchetype(
        BoundedReader reader, MonoDotsContext dots, ulong archPtr, int chunkIndex)
    {
        if (!BoundedReader.Pointer(archPtr)) return false;
        if (!TryReadI32(reader, archPtr + (uint)dots.ArchEntityCountOff, out int archEntCount) || archEntCount <= 0)
            return false;
        if (!TryReadI32(reader, archPtr + (uint)dots.ArchChunksOff + (uint)dots.AcdCountOff, out int cCount)
            || cCount <= 0 || cCount > 16384)
            return false;
        if (!TryReadU64(reader, archPtr + (uint)dots.ArchChunksOff + (uint)dots.AcdDataOff, out ulong cDataPtr)
            || !BoundedReader.Pointer(cDataPtr))
            return false;
        byte[]? rawChunkIndices = reader.Raw(cDataPtr, Math.Min(cCount, 2048) * 4);
        if (rawChunkIndices == null) return false;
        int ciCap = rawChunkIndices.Length / 4;
        for (int k = 0; k < ciCap; k++)
        {
            if (BinaryPrimitives.ReadInt32LittleEndian(rawChunkIndices.AsSpan(k * 4, 4)) == chunkIndex)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Live O(1)-fast-path DOTS component slot resolver invoked by <c>ReadCurrent</c> on every refresh and lock pulse.
    /// Automatically tracks entity structural moves across Archetypes/Chunks and room-transition entity rebuilds.
    /// </summary>
    internal static bool TryResolveMonoDotsComponentSlot(
        BoundedReader reader, MonoDotsContext dots, ulong entityMgrAddr, ulong entityAddr, int targetTypeIdx,
        out ulong liveCompAddr, out ulong liveEntitySlotAddr, out byte[] liveEntityBytes)
    {
        liveCompAddr = 0;
        liveEntitySlotAddr = 0;
        liveEntityBytes = Array.Empty<byte>();
        static bool IsNativePtr(ulong p) => p >= 0x10000UL && p < 0x0000_7FFF_FFFF_FFFFUL;

        if (!TryReadI32(reader, entityAddr, out int entityIndex)
            || !TryReadI32(reader, entityAddr + 4, out int entityVersion)
            || entityIndex < 0 || entityIndex >= 16_000_000 || entityVersion <= 0)
            return false;

        int blockIdx = entityIndex / 8192;
        int inBlock = entityIndex % 8192;
        if (!TryReadU64(reader, dots.EntityStorePtr + (uint)dots.EsDataBlocksOff + (ulong)(blockIdx * 8), out ulong blockPtr)
            || !BoundedReader.Pointer(blockPtr))
            return false;
        if (!TryReadI32(reader, blockPtr + (uint)dots.DbVersionsOff + (ulong)(inBlock * 4), out int liveVersion)
            || liveVersion != entityVersion)
            return false;
        ulong eicAddr = blockPtr + (uint)dots.DbEntityInChunkOff + (ulong)(inBlock * 8);
        if (!TryReadI32(reader, eicAddr, out int chunkIndex)
            || !TryReadI32(reader, eicAddr + 4, out int indexInChunk)
            || chunkIndex < 0 || indexInChunk < 0 || indexInChunk >= 128)
            return false;

        int megaIdx = chunkIndex >> (dots.Log2ChunksPerMegachunk & 31);
        int subIdx = chunkIndex & (dots.ChunksPerMegachunk - 1);
        if (megaIdx < 0 || megaIdx >= 4096) return false;
        if (!TryReadU64(reader, dots.ChunkStorePtr + (uint)dots.CsMegachunkOff + (ulong)(megaIdx * 8), out ulong megaPtr)
            || !BoundedReader.Pointer(megaPtr))
            return false;
        ulong chunkPtr = megaPtr + ((ulong)subIdx << (dots.Log2ChunkSize & 31));
        if (!BoundedReader.Pointer(chunkPtr)) return false;

        // Fast-path: check LastMatchedArchetype in O(1) before scanning m_Archetypes
        ulong matchedArch = 0;
        if (dots.LastMatchedArchetype != 0 && TryMatchChunkInArchetype(reader, dots, dots.LastMatchedArchetype, chunkIndex))
        {
            matchedArch = dots.LastMatchedArchetype;
        }
        else
        {
            if (!TryReadU64(reader, entityMgrAddr + (uint)dots.EmDataAccessOff, out ulong edaPtr)
                || !BoundedReader.Pointer(edaPtr))
                return false;
            ulong ecsBase = edaPtr + (uint)dots.EdaStoreOff;
            if (!TryReadU64(reader, ecsBase + (uint)dots.EcsArchetypesOff, out ulong archListPtr)
                || !BoundedReader.Pointer(archListPtr)
                || !TryReadI32(reader, ecsBase + (uint)dots.EcsArchetypesOff + 8, out int archCount)
                || archCount <= 0 || archCount > 16384)
                return false;
            byte[]? rawArchPtrs = reader.Raw(archListPtr, Math.Min(archCount, 4096) * 8);
            if (rawArchPtrs == null) return false;
            int archScanCap = rawArchPtrs.Length / 8;
            for (int a = 0; a < archScanCap; a++)
            {
                ulong archPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawArchPtrs.AsSpan(a * 8, 8));
                if (TryMatchChunkInArchetype(reader, dots, archPtr, chunkIndex))
                {
                    matchedArch = archPtr;
                    dots.LastMatchedArchetype = archPtr;
                    break;
                }
            }
        }
        if (matchedArch == 0) return false;

        if (!TryReadI32(reader, matchedArch + (uint)dots.ArchTypesCountOff, out int typesCount)
            || typesCount < 2 || typesCount > 128)
            return false;
        if (!TryReadU64(reader, matchedArch + (uint)dots.ArchTypesOff, out ulong typesPtr) || !IsNativePtr(typesPtr)
            || !TryReadU64(reader, matchedArch + (uint)dots.ArchOffsetsOff, out ulong offsetsPtr) || !IsNativePtr(offsetsPtr)
            || !TryReadU64(reader, matchedArch + (uint)dots.ArchSizeOfsOff, out ulong sizeOfsPtr) || !IsNativePtr(sizeOfsPtr))
            return false;

        int firstBufferComp = typesCount;
        if (dots.ArchFirstBufferCompOff >= 0 && TryReadU8(reader, matchedArch + (uint)dots.ArchFirstBufferCompOff, out byte fbc) && fbc > 0 && fbc <= typesCount)
            firstBufferComp = fbc;

        byte[]? rawTypes = reader.Raw(typesPtr, typesCount * 4);
        byte[]? rawOffsets = reader.Raw(offsetsPtr, typesCount * 4);
        byte[]? rawSizeOfs = reader.Raw(sizeOfsPtr, typesCount * 2);
        if (rawTypes == null || rawOffsets == null || rawSizeOfs == null) return false;

        int off0 = BinaryPrimitives.ReadInt32LittleEndian(rawOffsets.AsSpan(0, 4));
        if (off0 < 0 || off0 >= 16384) return false;
        ulong expectedEntSlot64 = chunkPtr + 64UL + (ulong)off0 + (ulong)(indexInChunk * 8);
        ulong expectedEntSlot0 = chunkPtr + (ulong)off0 + (ulong)(indexInChunk * 8);
        ulong chunkBufBase;
        if (TryReadI32(reader, expectedEntSlot64, out int eIdx64) && eIdx64 == entityIndex
            && TryReadI32(reader, expectedEntSlot64 + 4, out int eVer64) && eVer64 == entityVersion)
        {
            chunkBufBase = 64UL;
            liveEntitySlotAddr = expectedEntSlot64;
        }
        else if (TryReadI32(reader, expectedEntSlot0, out int eIdx0) && eIdx0 == entityIndex
            && TryReadI32(reader, expectedEntSlot0 + 4, out int eVer0) && eVer0 == entityVersion)
        {
            chunkBufBase = 0UL;
            liveEntitySlotAddr = expectedEntSlot0;
        }
        else
        {
            return false;
        }

        int compCap = Math.Min(typesCount, firstBufferComp);
        for (int ci = 1; ci < compCap; ci++)
        {
            int rawTi = BinaryPrimitives.ReadInt32LittleEndian(rawTypes.AsSpan(ci * 4, 4));
            if ((rawTi & 0x00FFFFFF) != targetTypeIdx) continue;
            int compOff = BinaryPrimitives.ReadInt32LittleEndian(rawOffsets.AsSpan(ci * 4, 4));
            ushort compSize = BinaryPrimitives.ReadUInt16LittleEndian(rawSizeOfs.AsSpan(ci * 2, 2));
            if (compSize == 0 || compOff < 0 || compOff >= 16384) return false;
            liveCompAddr = chunkPtr + chunkBufBase + (ulong)compOff + (ulong)(indexInChunk * compSize);
            liveEntityBytes = new byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(liveEntityBytes.AsSpan(0, 4), entityIndex);
            BinaryPrimitives.WriteInt32LittleEndian(liveEntityBytes.AsSpan(4, 4), entityVersion);
            return true;
        }
        return false;
    }
}
