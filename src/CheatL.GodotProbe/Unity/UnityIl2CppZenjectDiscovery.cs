// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Text;
using CheatL.Core;
using static CheatL.GodotProbe.Unity.UnityMonoRuntimeDiscovery;

namespace CheatL.GodotProbe.Unity;

internal static partial class UnityIl2CppRuntimeDiscovery
{
    /// <summary>
    /// 100% cross-game generic Zenject / Extenject DI container walker.
    /// Starting from <c>Zenject.ProjectContext._instance</c>, traverses <c>DiContainer._providers</c>
    /// (<c>CachedProvider._instances</c> / <c>InstanceProvider._instance</c>), hops through
    /// <c>SceneContextRegistry._map</c> into active <c>SceneContext._container</c> instances,
    /// and surfaces gameplay manager services (Economy, Resources, Player, Units, Inventory, Cheats, etc.)
    /// with full pointer/klass/liveness memory guards.
    /// </summary>
    static void TryCollectZenjectDiGameplayObjects(
        BoundedReader reader,
        Il2CppLayout layout,
        ulong typeInfoTablePtr,
        List<(ulong TypeSlotAddr, ulong Klass, ulong StaticData, string ImageName)> projectContextRoots,
        HashSet<(ulong Obj, ulong Klass)> visitedSingletons,
        List<FieldSpec> specs,
        int maxCount,
        Il2CppInventoryCollector invCollector)
    {
        if (projectContextRoots.Count == 0 || specs.Count >= maxCount)
            return;

        var containerQueue = new Queue<(ulong ContainerSlot, ulong ContainerPtr, ulong ContainerKlass, List<Godot4MemoryGuard> Guards, ulong TypeSlot, ulong StaticData, string ImageName)>();
        var visitedContainers = new HashSet<ulong>();

        // 1. Seed BFS from Zenject.ProjectContext._instance._container
        foreach (var (typeSlotAddr, pcKlass, staticData, imgName) in projectContextRoots)
        {
            if (!TryFindIl2CppFieldByName(reader, layout, pcKlass, "_instance", wantStatic: true, out int instOff, out _)
                && !TryFindIl2CppFieldByName(reader, layout, pcKlass, "instance", wantStatic: true, out instOff, out _))
                continue;
            ulong instSlot = staticData + (uint)instOff;
            if (!TryReadU64(reader, instSlot, out ulong pcObj) || !BoundedReader.Pointer(pcObj))
                continue;
            if (!TryReadU64(reader, pcObj + (uint)layout.ObjectClassOffset, out ulong pcObjKlass) || !BoundedReader.Pointer(pcObjKlass))
                continue;
            if (!TryCheckUnityObjectLiveness(reader, layout, pcObj, pcObjKlass, out ulong pcCachedSlot, out ulong pcNative))
                continue;
            if (!TryFindIl2CppFieldByName(reader, layout, pcObjKlass, "_container", wantStatic: false, out int contOff, out _))
                continue;
            ulong contSlot = pcObj + (uint)contOff;
            if (!TryReadU64(reader, contSlot, out ulong contPtr) || !BoundedReader.Pointer(contPtr))
                continue;
            if (!TryReadU64(reader, contPtr + (uint)layout.ObjectClassOffset, out ulong contKlass) || !BoundedReader.Pointer(contKlass))
                continue;
            if (!visitedContainers.Add(contPtr))
                continue;

            var baseGuards = new List<Godot4MemoryGuard>(6);
            AddU64Guard(baseGuards, typeSlotAddr, pcKlass);
            AddU64Guard(baseGuards, pcKlass + (uint)layout.ClassStaticFieldsOffset, staticData);
            AddU64Guard(baseGuards, instSlot, pcObj);
            AddU64Guard(baseGuards, pcObj + (uint)layout.ObjectClassOffset, pcObjKlass);
            if (pcCachedSlot != 0) AddU64Guard(baseGuards, pcCachedSlot, pcNative);
            AddU64Guard(baseGuards, contSlot, contPtr);
            AddU64Guard(baseGuards, contPtr + (uint)layout.ObjectClassOffset, contKlass);

            containerQueue.Enqueue((contSlot, contPtr, contKlass, baseGuards, typeSlotAddr, staticData, imgName));
        }

        if (containerQueue.Count == 0)
            return;

        // 2. BFS all reachable DiContainers (ProjectContext -> SceneContextRegistry -> SceneContexts / GameObjectContexts)
        var managerCandidates = new List<(int Score, ulong SlotAddr, ulong ObjPtr, ulong ObjKlass, string ClsName, string ClsNs, ulong CachedSlot, ulong CachedPtr, List<Godot4MemoryGuard> Guards, ulong TypeSlot, ulong StaticData, string ImageName)>();
        var seenInstancePtrs = new HashSet<ulong>();
        int containersVisited = 0;

        while (containerQueue.Count > 0 && containersVisited < 16)
        {
            var (contSlot, contPtr, contKlass, contGuards, typeSlot, staticData, imgName) = containerQueue.Dequeue();
            containersVisited++;

            if (!TryFindIl2CppFieldByName(reader, layout, contKlass, "_providers", wantStatic: false, out int provDictOff, out _))
                continue;
            ulong provDictSlot = contPtr + (uint)provDictOff;
            if (!TryReadU64(reader, provDictSlot, out ulong provDictPtr) || !BoundedReader.Pointer(provDictPtr))
                continue;
            if (!TryReadU64(reader, provDictPtr + (uint)layout.ObjectClassOffset, out ulong provDictKlass) || !BoundedReader.Pointer(provDictKlass))
                continue;
            if (!TryFindIl2CppInstanceFieldOffsets(reader, layout, provDictKlass, out int entriesOff, out int countOff,
                    "_entries", "entries", MonoTypeSzArray, "_count", "count"))
                continue;
            if (!TryReadI32(reader, provDictPtr + (uint)countOff, out int dictCount) || dictCount <= 0 || dictCount > 16384)
                continue;
            if (!TryReadU64(reader, provDictPtr + (uint)entriesOff, out ulong entriesPtr) || !BoundedReader.Pointer(entriesPtr))
                continue;
            if (!TryReadU64(reader, entriesPtr + (uint)layout.ObjectClassOffset, out ulong entriesKlass) || !BoundedReader.Pointer(entriesKlass))
                continue;
            if (!TryReadU64(reader, entriesPtr + ManagedArrayLengthOffset, out ulong entriesLen) || entriesLen == 0 || entriesLen > 32768)
                continue;
            if (!TryReadAnyKeyRefValDictLayout(reader, layout, entriesKlass, out int hashOff, out bool hashUnsigned, out int valOff, out int stride))
                continue;

            int readCount = (int)Math.Min((ulong)Math.Min(dictCount, 4096), entriesLen);
            byte[]? rawEntries = reader.Raw(entriesPtr + ManagedArrayDataOffset, readCount * stride);
            if (rawEntries == null) continue;

            for (int i = 0; i < readCount; i++)
            {
                int rowOff = i * stride;
                int hc = BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(rowOff + hashOff, 4));
                if (hashUnsigned ? hc == 0 : hc < 0) continue;
                ulong listPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(rowOff + valOff, 8));
                if (!BoundedReader.Pointer(listPtr)) continue;
                if (!TryReadU64(reader, listPtr + (uint)layout.ObjectClassOffset, out ulong listKlass) || !BoundedReader.Pointer(listKlass))
                    continue;
                if (!TryFindIl2CppInstanceFieldOffsets(reader, layout, listKlass, out int itemsOff, out int sizeOff,
                        "_items", "items", MonoTypeSzArray, "_size", "size"))
                    continue;
                if (!TryReadI32(reader, listPtr + (uint)sizeOff, out int pListSize) || pListSize <= 0 || pListSize > 32)
                    continue;
                if (!TryReadU64(reader, listPtr + (uint)itemsOff, out ulong pItemsPtr) || !BoundedReader.Pointer(pItemsPtr))
                    continue;

                byte[]? pItemsRaw = reader.Raw(pItemsPtr + ManagedArrayDataOffset, pListSize * 8);
                if (pItemsRaw == null) continue;

                for (int pi = 0; pi < pListSize; pi++)
                {
                    ulong provInfoPtr = BinaryPrimitives.ReadUInt64LittleEndian(pItemsRaw.AsSpan(pi * 8, 8));
                    if (!BoundedReader.Pointer(provInfoPtr)) continue;
                    if (!TryReadU64(reader, provInfoPtr + (uint)layout.ObjectClassOffset, out ulong provInfoKlass) || !BoundedReader.Pointer(provInfoKlass))
                        continue;

                    // ProviderInfo.Provider (or direct IProvider)
                    ulong providerPtr = provInfoPtr;
                    ulong providerKlass = provInfoKlass;
                    if (TryFindIl2CppFieldByName(reader, layout, provInfoKlass, "Provider", wantStatic: false, out int pFieldOff, out _))
                    {
                        if (!TryReadU64(reader, provInfoPtr + (uint)pFieldOff, out ulong innerProv) || !BoundedReader.Pointer(innerProv))
                            continue;
                        if (!TryReadU64(reader, innerProv + (uint)layout.ObjectClassOffset, out ulong innerKlass) || !BoundedReader.Pointer(innerKlass))
                            continue;
                        providerPtr = innerProv;
                        providerKlass = innerKlass;
                    }

                    // Extract live cached instance(s) from CachedProvider._instances or InstanceProvider._instance
                    foreach (var (instSlot, instPtr, instKlass, instArrGuard) in EnumerateZenjectProviderInstances(reader, layout, providerPtr, providerKlass))
                    {
                        if (!seenInstancePtrs.Add(instPtr))
                            continue;

                        string? instCls = ReadCString(reader, TryReadU64(reader, instKlass + (uint)layout.ClassNameOffset, out ulong icn) ? icn : 0, 128);
                        string instNs = ReadCString(reader, TryReadU64(reader, instKlass + (uint)layout.ClassNamespaceOffset, out ulong icns) ? icns : 0, 128) ?? "";
                        if (string.IsNullOrWhiteSpace(instCls) || IsCompilerGeneratedNoise(instCls))
                            continue;

                        // Carry evidence of ownership across containers. A detached scene or
                        // provider can outlive its registration and still look like a valid object.
                        List<Godot4MemoryGuard> OwnerGuards()
                        {
                            var g = new List<Godot4MemoryGuard>(contGuards);
                            AddU64Guard(g, provDictSlot, provDictPtr);
                            AddU64Guard(g, provDictPtr + (uint)layout.ObjectClassOffset, provDictKlass);
                            AddU64Guard(g, provDictPtr + (uint)entriesOff, entriesPtr);
                            AddI32Guard(g, provDictPtr + (uint)countOff, dictCount);
                            AddU64Guard(g, entriesPtr + (uint)layout.ObjectClassOffset, entriesKlass);
                            AddU64Guard(g, entriesPtr + ManagedArrayLengthOffset, entriesLen);
                            ulong row = entriesPtr + ManagedArrayDataOffset + (uint)rowOff;
                            AddI32Guard(g, row + (uint)hashOff, hc);
                            AddU64Guard(g, row + (uint)valOff, listPtr);
                            AddU64Guard(g, listPtr + (uint)layout.ObjectClassOffset, listKlass);
                            AddU64Guard(g, listPtr + (uint)itemsOff, pItemsPtr);
                            AddI32Guard(g, listPtr + (uint)sizeOff, pListSize);
                            AddU64Guard(g, pItemsPtr + ManagedArrayDataOffset + (uint)(pi * 8), provInfoPtr);
                            AddU64Guard(g, provInfoPtr + (uint)layout.ObjectClassOffset, provInfoKlass);
                            if (providerPtr != provInfoPtr)
                            {
                                AddU64Guard(g, provInfoPtr + (uint)pFieldOff, providerPtr);
                                AddU64Guard(g, providerPtr + (uint)layout.ObjectClassOffset, providerKlass);
                            }
                            if (instArrGuard != null) g.AddRange(instArrGuard);
                            AddU64Guard(g, instSlot, instPtr);
                            AddU64Guard(g, instPtr + (uint)layout.ObjectClassOffset, instKlass);
                            return g;
                        }

                        // Follow SceneContextRegistry -> _map -> SceneContext._container
                        if (instCls.Equals("SceneContextRegistry", StringComparison.Ordinal))
                        {
                            EnqueueSceneContextRegistryContainers(reader, layout, instPtr, instKlass, OwnerGuards(), typeSlot, staticData, imgName, visitedContainers, containerQueue);
                            continue;
                        }
                        if (instCls is "SceneContext" or "GameObjectContext"
                            && TryFindIl2CppFieldByName(reader, layout, instKlass, "_container", wantStatic: false, out int scContOff, out _)
                            && TryReadU64(reader, instPtr + (uint)scContOff, out ulong scContPtr) && BoundedReader.Pointer(scContPtr)
                            && TryReadU64(reader, scContPtr + (uint)layout.ObjectClassOffset, out ulong scContKlass) && BoundedReader.Pointer(scContKlass)
                            && visitedContainers.Add(scContPtr))
                        {
                            if (!TryCheckUnityObjectLiveness(reader, layout, instPtr, instKlass, out ulong scSlot, out ulong scNative))
                                continue;
                            var scGuards = OwnerGuards();
                            if (scSlot != 0) AddU64Guard(scGuards, scSlot, scNative);
                            AddU64Guard(scGuards, scContPtr + (uint)layout.ObjectClassOffset, scContKlass);
                            AddU64Guard(scGuards, instPtr + (uint)scContOff, scContPtr);
                            containerQueue.Enqueue((instPtr + (uint)scContOff, scContPtr, scContKlass, scGuards, typeSlot, staticData, imgName));
                            continue;
                        }

                        if (IsNoiseNamespace(instNs) || instNs.Equals("Zenject", StringComparison.Ordinal) || instNs.StartsWith("Zenject.", StringComparison.Ordinal))
                            continue;
                        if (InferUnityClassTopology(instCls) == "tool")
                            continue;

                        int score = ScoreDiGameplayManagerClass(instCls, instNs);
                        if (score <= 0)
                            continue;
                        if (!TryCheckUnityObjectLiveness(reader, layout, instPtr, instKlass, out ulong cachedSlot, out ulong cachedPtr))
                            continue;

                        var mGuards = OwnerGuards();
                        managerCandidates.Add((score, instSlot, instPtr, instKlass, instCls, instNs, cachedSlot, cachedPtr, mGuards, typeSlot, staticData, imgName));
                    }
                }
            }
        }

        // 3. Collect fields on the highest-scoring gameplay managers discovered via Zenject DI
        foreach (var cand in managerCandidates.OrderByDescending(static c => c.Score).Take(40))
        {
            if (specs.Count >= maxCount) break;
            if (!visitedSingletons.Add((cand.ObjPtr, cand.ObjKlass))) continue;

            CollectSingletonInstanceFields(
                reader, layout, typeInfoTablePtr, "Assembly-CSharp.dll", cand.ClsName, cand.ClsNs, "di",
                cand.TypeSlot, cand.StaticData, cand.SlotAddr, cand.ObjPtr, cand.ObjKlass, specs, maxCount,
                cachedPtrSlotAddr: cand.CachedSlot, expectedCachedPtr: cand.CachedPtr,
                extraChainGuards: cand.Guards, invCollector: invCollector);
        }
    }

    static IEnumerable<(ulong SlotAddr, ulong ObjPtr, ulong ObjKlass, IReadOnlyList<Godot4MemoryGuard>? ListGuards)> EnumerateZenjectProviderInstances(
        BoundedReader reader, Il2CppLayout layout, ulong providerPtr, ulong providerKlass)
    {
        // CachedProvider._instances (List<object>)
        if (TryFindIl2CppFieldByName(reader, layout, providerKlass, "_instances", wantStatic: false, out int listOff, out _))
        {
            if (TryReadU64(reader, providerPtr + (uint)listOff, out ulong listPtr) && BoundedReader.Pointer(listPtr)
                && TryReadU64(reader, listPtr + (uint)layout.ObjectClassOffset, out ulong listKlass) && BoundedReader.Pointer(listKlass)
                && TryFindIl2CppInstanceFieldOffsets(reader, layout, listKlass, out int itemsOff, out int sizeOff,
                    "_items", "items", MonoTypeSzArray, "_size", "size")
                && TryReadI32(reader, listPtr + (uint)sizeOff, out int sz) && sz is >= 1 and <= 16
                && TryReadU64(reader, listPtr + (uint)itemsOff, out ulong arrPtr) && BoundedReader.Pointer(arrPtr))
            {
                byte[]? arrRaw = reader.Raw(arrPtr + ManagedArrayDataOffset, sz * 8);
                if (arrRaw != null)
                {
                    var arrGuard = new List<Godot4MemoryGuard>(4);
                    AddU64Guard(arrGuard, providerPtr + (uint)listOff, listPtr);
                    AddU64Guard(arrGuard, listPtr + (uint)layout.ObjectClassOffset, listKlass);
                    AddU64Guard(arrGuard, listPtr + (uint)itemsOff, arrPtr);
                    AddI32Guard(arrGuard, listPtr + (uint)sizeOff, sz);
                    for (int i = 0; i < sz; i++)
                    {
                        ulong objPtr = BinaryPrimitives.ReadUInt64LittleEndian(arrRaw.AsSpan(i * 8, 8));
                        if (!BoundedReader.Pointer(objPtr)) continue;
                        if (!TryReadU64(reader, objPtr + (uint)layout.ObjectClassOffset, out ulong objKlass) || !BoundedReader.Pointer(objKlass))
                            continue;
                        yield return (arrPtr + ManagedArrayDataOffset + (ulong)(i * 8), objPtr, objKlass, arrGuard);
                    }
                }
            }
            yield break;
        }

        // InstanceProvider._instance (object)
        if (TryFindIl2CppFieldByName(reader, layout, providerKlass, "_instance", wantStatic: false, out int instOff, out _))
        {
            ulong slot = providerPtr + (uint)instOff;
            if (TryReadU64(reader, slot, out ulong objPtr) && BoundedReader.Pointer(objPtr)
                && TryReadU64(reader, objPtr + (uint)layout.ObjectClassOffset, out ulong objKlass) && BoundedReader.Pointer(objKlass))
            {
                yield return (slot, objPtr, objKlass, null);
            }
        }
    }

    static void EnqueueSceneContextRegistryContainers(
        BoundedReader reader, Il2CppLayout layout,
        ulong regPtr, ulong regKlass,
        List<Godot4MemoryGuard> baseGuards, ulong typeSlot, ulong staticData, string imgName,
        HashSet<ulong> visitedContainers,
        Queue<(ulong ContainerSlot, ulong ContainerPtr, ulong ContainerKlass, List<Godot4MemoryGuard> Guards, ulong TypeSlot, ulong StaticData, string ImageName)> queue)
    {
        if (!TryFindIl2CppFieldByName(reader, layout, regKlass, "_map", wantStatic: false, out int mapOff, out _))
            return;
        if (!TryReadU64(reader, regPtr + (uint)mapOff, out ulong mapPtr) || !BoundedReader.Pointer(mapPtr))
            return;
        if (!TryReadU64(reader, mapPtr + (uint)layout.ObjectClassOffset, out ulong mapKlass) || !BoundedReader.Pointer(mapKlass))
            return;
        if (!TryFindIl2CppInstanceFieldOffsets(reader, layout, mapKlass, out int entriesOff, out int countOff,
                "_entries", "entries", MonoTypeSzArray, "_count", "count"))
            return;
        if (!TryReadI32(reader, mapPtr + (uint)countOff, out int cnt) || cnt <= 0 || cnt > 64)
            return;
        if (!TryReadU64(reader, mapPtr + (uint)entriesOff, out ulong entriesPtr) || !BoundedReader.Pointer(entriesPtr))
            return;
        if (!TryReadU64(reader, entriesPtr + (uint)layout.ObjectClassOffset, out ulong entriesKlass) || !BoundedReader.Pointer(entriesKlass))
            return;
        if (!TryReadU64(reader, entriesPtr + ManagedArrayLengthOffset, out ulong entriesLen) || entriesLen == 0 || entriesLen > 256)
            return;
        if (!TryReadAnyKeyRefValDictLayout(reader, layout, entriesKlass, out int hashOff, out bool hashUnsigned, out int valOff, out int stride))
            return;

        int readCount = (int)Math.Min((ulong)cnt, entriesLen);
        byte[]? raw = reader.Raw(entriesPtr + ManagedArrayDataOffset, readCount * stride);
        if (raw == null) return;

        for (int i = 0; i < readCount; i++)
        {
            int rowOff = i * stride;
            int hc = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(rowOff + hashOff, 4));
            if (hashUnsigned ? hc == 0 : hc < 0) continue;
            ulong scPtr = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(rowOff + valOff, 8));
            if (!BoundedReader.Pointer(scPtr)) continue;
            if (!TryReadU64(reader, scPtr + (uint)layout.ObjectClassOffset, out ulong scKlass) || !BoundedReader.Pointer(scKlass))
                continue;
            if (!TryCheckUnityObjectLiveness(reader, layout, scPtr, scKlass, out ulong scCachedSlot, out ulong scNative))
                continue;
            if (!TryFindIl2CppFieldByName(reader, layout, scKlass, "_container", wantStatic: false, out int contOff, out _))
                continue;
            ulong contSlot = scPtr + (uint)contOff;
            if (!TryReadU64(reader, contSlot, out ulong contPtr) || !BoundedReader.Pointer(contPtr))
                continue;
            if (!TryReadU64(reader, contPtr + (uint)layout.ObjectClassOffset, out ulong contKlass) || !BoundedReader.Pointer(contKlass))
                continue;
            if (!visitedContainers.Add(contPtr))
                continue;

            var scGuards = new List<Godot4MemoryGuard>(baseGuards.Count + 3);
            scGuards.AddRange(baseGuards);
            AddU64Guard(scGuards, regPtr + (uint)mapOff, mapPtr);
            AddU64Guard(scGuards, mapPtr + (uint)layout.ObjectClassOffset, mapKlass);
            AddU64Guard(scGuards, mapPtr + (uint)entriesOff, entriesPtr);
            AddI32Guard(scGuards, mapPtr + (uint)countOff, cnt);
            AddU64Guard(scGuards, entriesPtr + (uint)layout.ObjectClassOffset, entriesKlass);
            AddU64Guard(scGuards, entriesPtr + ManagedArrayLengthOffset, entriesLen);
            ulong row = entriesPtr + ManagedArrayDataOffset + (uint)rowOff;
            AddI32Guard(scGuards, row + (uint)hashOff, hc);
            AddU64Guard(scGuards, row + (uint)valOff, scPtr);
            AddU64Guard(scGuards, scPtr + (uint)layout.ObjectClassOffset, scKlass);
            if (scCachedSlot != 0) AddU64Guard(scGuards, scCachedSlot, scNative);
            AddU64Guard(scGuards, contSlot, contPtr);
            AddU64Guard(scGuards, contPtr + (uint)layout.ObjectClassOffset, contKlass);
            queue.Enqueue((contSlot, contPtr, contKlass, scGuards, typeSlot, staticData, imgName));
        }
    }

    static bool TryReadAnyKeyRefValDictLayout(
        BoundedReader reader, Il2CppLayout layout, ulong entriesKlass,
        out int hashOff, out bool hashUnsigned, out int valOff, out int stride)
    {
        hashOff = -1; hashUnsigned = false; valOff = -1; stride = 0;
        if (layout.ClassElementClassOffset < 0
            || !TryReadU64(reader, entriesKlass + (uint)layout.ClassElementClassOffset, out ulong entryKlass)
            || !BoundedReader.Pointer(entryKlass))
            return false;
        if (!TryReadFieldCount(reader, entryKlass, layout, out int fCount) || fCount < 3 || fCount > 12)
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
            string? fn = ReadCString(reader, TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 64);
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
            if (uOff < 0 || uOff > 96) return false;
            int sz = EstimateFieldByteSize(tk);
            if (fn is "hashCode" or "_hashCode") { hashOff = uOff; hashUnsigned = tk == MonoTypeU4; sz = 4; }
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
            && exactStride >= maxEnd && exactStride <= 160)
            stride = exactStride;
        return stride is >= 16 and <= 160;
    }

    static int ScoreDiGameplayManagerClass(string clsName, string clsNs)
    {
        string low = clsName.ToLowerInvariant();
        string nsLow = clsNs.ToLowerInvariant();
        if (nsLow.Contains(".ui", StringComparison.Ordinal) || nsLow.EndsWith("ui", StringComparison.Ordinal)
            || low.EndsWith("view", StringComparison.Ordinal) || low.EndsWith("window", StringComparison.Ordinal)
            || low.EndsWith("panel", StringComparison.Ordinal) || low.EndsWith("popup", StringComparison.Ordinal)
            || low.EndsWith("button", StringComparison.Ordinal) || low.EndsWith("hud", StringComparison.Ordinal)
            || low.EndsWith("installer", StringComparison.Ordinal) || low.EndsWith("factory", StringComparison.Ordinal)
            || low.EndsWith("builder", StringComparison.Ordinal) || low.EndsWith("binder", StringComparison.Ordinal)
            || low.EndsWith("pool", StringComparison.Ordinal) || low.EndsWith("gizmo", StringComparison.Ordinal)
            || low.Contains("audio", StringComparison.Ordinal) || low.Contains("sound", StringComparison.Ordinal)
            || low.Contains("music", StringComparison.Ordinal) || low.Contains("camera", StringComparison.Ordinal)
            || low.Contains("input", StringComparison.Ordinal) || low.Contains("analytics", StringComparison.Ordinal)
            || low.Contains("logger", StringComparison.Ordinal) || low.Contains("localization", StringComparison.Ordinal)
            || low.Contains("particle", StringComparison.Ordinal) || low.Contains("shader", StringComparison.Ordinal)
            || low.Contains("render", StringComparison.Ordinal) || low.Contains("navmesh", StringComparison.Ordinal)
            || low.Contains("voxel", StringComparison.Ordinal) || low.Contains("mesh", StringComparison.Ordinal)
            || low.Contains("decal", StringComparison.Ordinal) || low.Contains("cursor", StringComparison.Ordinal)
            || low.Contains("tooltip", StringComparison.Ordinal) || low.Contains("notification", StringComparison.Ordinal)
            || low.Contains("tutorial", StringComparison.Ordinal) || low.Contains("achievement", StringComparison.Ordinal)
            || low.Contains("telemetry", StringComparison.Ordinal) || low.Contains("bugreport", StringComparison.Ordinal)
            || low.Contains("animat", StringComparison.Ordinal) || low.Contains("cinematic", StringComparison.Ordinal)
            || low.Contains("cutscene", StringComparison.Ordinal) || low.Contains("video", StringComparison.Ordinal))
            return 0;

        int score = 0;
        if (low.Contains("economy", StringComparison.Ordinal) || low.Contains("resource", StringComparison.Ordinal)
            || low.Contains("currency", StringComparison.Ordinal) || low.Contains("wallet", StringComparison.Ordinal)
            || low.Contains("stockpile", StringComparison.Ordinal) || low.Contains("treasury", StringComparison.Ordinal))
            score += 140;
        if (low.Contains("player", StringComparison.Ordinal) || low.Contains("hero", StringComparison.Ordinal)
            || low.Contains("character", StringComparison.Ordinal) || low.Contains("protagonist", StringComparison.Ordinal))
            score += 120;
        if (low.Contains("cheat", StringComparison.Ordinal) || low.Contains("cost", StringComparison.Ordinal)
            || low.Contains("inventory", StringComparison.Ordinal) || low.Contains("bag", StringComparison.Ordinal)
            || low.Contains("prosperity", StringComparison.Ordinal) || low.Contains("population", StringComparison.Ordinal))
            score += 110;
        if (low.Contains("unit", StringComparison.Ordinal) || low.Contains("squad", StringComparison.Ordinal)
            || low.Contains("army", StringComparison.Ordinal) || low.Contains("party", StringComparison.Ordinal)
            || low.Contains("combat", StringComparison.Ordinal) || low.Contains("health", StringComparison.Ordinal)
            || low.Contains("stat", StringComparison.Ordinal) || low.Contains("tech", StringComparison.Ordinal)
            || low.Contains("research", StringComparison.Ordinal) || low.Contains("upgrade", StringComparison.Ordinal)
            || low.Contains("skill", StringComparison.Ordinal) || low.Contains("weapon", StringComparison.Ordinal)
            || low.Contains("citadel", StringComparison.Ordinal) || low.Contains("castle", StringComparison.Ordinal))
            score += 90;
        if (low.Contains("gamestate", StringComparison.Ordinal) || low.Contains("levelmanager", StringComparison.Ordinal)
            || low.Contains("gamemanager", StringComparison.Ordinal) || low.Contains("time", StringComparison.Ordinal)
            || low.Contains("difficulty", StringComparison.Ordinal) || low.Contains("wave", StringComparison.Ordinal)
            || low.Contains("daynight", StringComparison.Ordinal) || low.Contains("construct", StringComparison.Ordinal))
            score += 70;
        if (low.EndsWith("manager", StringComparison.Ordinal) || low.EndsWith("service", StringComparison.Ordinal)
            || low.EndsWith("system", StringComparison.Ordinal) || low.EndsWith("controller", StringComparison.Ordinal))
            score += 20;
        return score;
    }

    static bool IsObjectKeyPrimitiveDictField(string fieldName, string ownerCls)
    {
        string fLow = fieldName.TrimStart('_').ToLowerInvariant();
        string oLow = ownerCls.ToLowerInvariant();
        if (oLow.Contains("config", StringComparison.Ordinal) || oLow.StartsWith("serializable", StringComparison.Ordinal)
            || oLow.Contains("savedata", StringComparison.Ordinal) || oLow.Contains("saveslot", StringComparison.Ordinal)
            || oLow.Contains("excedent", StringComparison.Ordinal) || oLow.Contains("preset", StringComparison.Ordinal)
            || oLow.Contains("template", StringComparison.Ordinal) || oLow.Contains("masterdata", StringComparison.Ordinal))
            return false;
        if (fLow.Contains("obtained", StringComparison.Ordinal) || fLow.Contains("notifi", StringComparison.Ordinal)
            || fLow.Contains("popup", StringComparison.Ordinal) || fLow.Contains("threshold", StringComparison.Ordinal)
            || fLow.Contains("history", StringComparison.Ordinal) || fLow.Contains("total", StringComparison.Ordinal)
            || fLow.Contains("cache", StringComparison.Ordinal) || fLow.Contains("visual", StringComparison.Ordinal)
            || fLow.Contains("audio", StringComparison.Ordinal) || fLow.Contains("timer", StringComparison.Ordinal)
            || fLow.Contains("pertick", StringComparison.Ordinal) || fLow.Contains("permin", StringComparison.Ordinal)
            || fLow.Contains("maintenance", StringComparison.Ordinal) || fLow.Contains("generation", StringComparison.Ordinal)
            || fLow.Contains("increase", StringComparison.Ordinal) || fLow.Contains("decrease", StringComparison.Ordinal))
            return false;
        if (fLow.Contains("resource", StringComparison.Ordinal) || fLow.Contains("currency", StringComparison.Ordinal)
            || fLow.Contains("amount", StringComparison.Ordinal) || fLow.Contains("capacity", StringComparison.Ordinal)
            || fLow.Contains("stock", StringComparison.Ordinal) || fLow.Contains("inventory", StringComparison.Ordinal)
            || fLow.Contains("stat", StringComparison.Ordinal) || fLow.Contains("ammo", StringComparison.Ordinal)
            || fLow.Contains("count", StringComparison.Ordinal) || fLow.Contains("reserved", StringComparison.Ordinal)
            || fLow.Contains("cost", StringComparison.Ordinal) || fLow.Contains("limit", StringComparison.Ordinal)
            || fLow.Contains("cooldown", StringComparison.Ordinal))
            return true;
        return oLow.Contains("economy", StringComparison.Ordinal) || oLow.Contains("resource", StringComparison.Ordinal)
            || oLow.Contains("inventory", StringComparison.Ordinal) || oLow.Contains("wallet", StringComparison.Ordinal)
            || oLow.Contains("magic", StringComparison.Ordinal) || oLow.Contains("spell", StringComparison.Ordinal);
    }

    /// <summary>
    /// Generic <c>Dictionary&lt;ObjectKey/StringKey, Primitive&gt;</c> extractor (e.g. <c>Dictionary&lt;ResourceType, int&gt;</c>).
    /// Resolves key names from string keys, C# string fields on the key object, or native Unity <c>ScriptableObject</c>
    /// <c>m_CachedPtr -&gt; m_Name</c>, and emits full-guarded writable <c>FieldSpec</c> entries.
    /// </summary>
    static void TryCollectObjectKeyPrimitiveDictionary(
        BoundedReader reader, Il2CppLayout layout,
        string imageName, string ownerCls, string ownerNs, string? memberPath, string fieldName,
        ulong typeSlotAddr, ulong staticDataPtr, ulong dictSlotAddr, ulong dictPtr, ulong dictKlass,
        IReadOnlyList<Godot4MemoryGuard> ownerGuards, List<FieldSpec> specs, int scanLimit)
    {
        if (specs.Count >= scanLimit || layout.ClassElementClassOffset < 0) return;
        if (!TryFindIl2CppInstanceFieldOffsets(reader, layout, dictKlass, out int entriesOff, out int countOff,
                "_entries", "entries", MonoTypeSzArray, "_count", "count"))
            return;
        if (!TryReadI32(reader, dictPtr + (uint)countOff, out int count) || count <= 0 || count > 64)
            return;
        if (!TryReadU64(reader, dictPtr + (uint)entriesOff, out ulong entriesPtr) || !BoundedReader.Pointer(entriesPtr))
            return;
        if (!TryReadU64(reader, entriesPtr + (uint)layout.ObjectClassOffset, out ulong entriesKlass) || !BoundedReader.Pointer(entriesKlass))
            return;
        if (!TryReadU64(reader, entriesPtr + ManagedArrayLengthOffset, out ulong entriesLen) || entriesLen == 0 || entriesLen > 512)
            return;
        if (!TryReadRefKeyPrimitiveValDictLayout(reader, layout, entriesKlass,
                out int hashOff, out bool hashUnsigned, out int keyOff, out bool keyIsString,
                out int valOff, out byte valMonoType, out var valScalar, out int stride))
            return;

        int readLimit = (int)Math.Min((ulong)count, entriesLen);
        byte[]? rawEntries = reader.Raw(entriesPtr + ManagedArrayDataOffset, readLimit * stride);
        if (rawEntries == null) return;

        var dictGuards = new List<Godot4MemoryGuard>(ownerGuards.Count + 4);
        dictGuards.AddRange(ownerGuards);
        AddU64Guard(dictGuards, dictSlotAddr, dictPtr);
        AddU64Guard(dictGuards, dictPtr + (uint)layout.ObjectClassOffset, dictKlass);
        AddU64Guard(dictGuards, dictPtr + (uint)entriesOff, entriesPtr);
        AddU64Guard(dictGuards, entriesPtr + (uint)layout.ObjectClassOffset, entriesKlass);

        string fLow = fieldName.TrimStart('_').ToLowerInvariant();
        bool isMaxCap = fLow.Contains("capacity", StringComparison.Ordinal) || fLow.Contains("max", StringComparison.Ordinal) || fLow.Contains("limit", StringComparison.Ordinal);
        bool isUsed = !isMaxCap && (fLow.Contains("reserved", StringComparison.Ordinal) || fLow.Contains("used", StringComparison.Ordinal));

        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int emitted = 0;
        for (int i = 0; i < readLimit && emitted < 32 && specs.Count < scanLimit; i++)
        {
            int rowOff = i * stride;
            int hc = BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(rowOff + hashOff, 4));
            if (hashUnsigned ? hc == 0 : hc < 0) continue;
            ulong keyPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(rowOff + keyOff, 8));
            if (!BoundedReader.Pointer(keyPtr)) continue;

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
            string finalName = isMaxCap ? "max_" + cleanKey : isUsed ? "used_" + cleanKey : cleanKey;
            if (!usedNames.Add(finalName)) continue;

            ulong entryBase = entriesPtr + ManagedArrayDataOffset + (ulong)rowOff;
            ulong valAddr = entryBase + (uint)valOff;

            var entryGuards = new List<Godot4MemoryGuard>(dictGuards.Count + 1);
            entryGuards.AddRange(dictGuards);
            AddU64Guard(entryGuards, entryBase + (uint)keyOff, keyPtr);
            AddI32Guard(entryGuards, entryBase + (uint)hashOff, hc);
            AddI32Guard(entryGuards, dictPtr + (uint)countOff, count);
            AddU64Guard(entryGuards, entriesPtr + ManagedArrayLengthOffset, entriesLen);
            if (!keyIsString) AddU64Guard(entryGuards, keyPtr + (uint)layout.ObjectClassOffset, keyClass);
            if (cachedSlot != 0) AddU64Guard(entryGuards, cachedSlot, nativeKey);

            // Use dictSlotAddr/dictPtr/dictKlass as the immediate owner so ReadCurrent verifies dictPtr + extraChainGuards (including exact keyPtr)
            var scalarInfo = (valScalar.TargetType, valScalar.Min, valScalar.Max, valScalar.IntOnly);
            specs.Add(BuildSpec(
                typeSlotAddr, dictKlass, staticDataPtr, dictSlotAddr, dictPtr, dictKlass, valAddr,
                imageName, ownerCls, ownerNs, finalName, singletonMember: memberPath ?? "res",
                valMonoType, scalarInfo, parentClassName: null, extraChainGuards: entryGuards));
            emitted++;
        }
    }

    static bool TryReadRefKeyPrimitiveValDictLayout(
        BoundedReader reader, Il2CppLayout layout, ulong entriesKlass,
        out int hashOff, out bool hashUnsigned, out int keyOff, out bool keyIsString,
        out int valOff, out byte valMonoType,
        out (string TargetType, double Min, double Max, bool IntOnly, int ByteSize) valScalar,
        out int stride)
    {
        hashOff = -1; hashUnsigned = false; keyOff = -1; keyIsString = false;
        valOff = -1; valMonoType = 0; valScalar = default; stride = 0;

        if (!TryReadU64(reader, entriesKlass + (uint)layout.ClassElementClassOffset, out ulong entryKlass)
            || !BoundedReader.Pointer(entryKlass))
            return false;
        if (!TryReadFieldCount(reader, entryKlass, layout, out int fCount) || fCount < 3 || fCount > 12)
            return false;
        if (!TryReadU64(reader, entryKlass + (uint)layout.ClassFieldsOffset, out ulong fPtr)
            || !BoundedReader.Pointer(fPtr))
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
            string? fn = ReadCString(reader, TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 64);
            if (string.IsNullOrEmpty(fn)) continue;
            fields.Add((fn, (byte)tk, fOff));
            if (fOff < minOff) minOff = fOff;
        }
        if (fields.Count < 3) return false;
        int headerSub = minOff >= Il2CppObjectHeaderBytes ? Il2CppObjectHeaderBytes : 0;
        int maxEnd = 0;
        bool hasVal = false;
        foreach (var (fn, tk, fOff) in fields)
        {
            int uOff = fOff - headerSub;
            if (uOff < 0 || uOff > 64) return false;
            int sz = EstimateFieldByteSize(tk);
            if (fn is "hashCode" or "_hashCode") { hashOff = uOff; hashUnsigned = tk == MonoTypeU4; sz = 4; }
            else if (fn is "key" or "_key")
            {
                if (tk is not (MonoTypeClass or MonoTypeGenericInst or MonoTypeString)) return false;
                keyOff = uOff;
                keyIsString = tk == MonoTypeString;
                sz = 8;
            }
            else if (fn is "value" or "_value")
            {
                if (MapNumericContainerValueType(tk) is not { } vs) return false;
                valOff = uOff;
                valMonoType = tk;
                valScalar = vs;
                hasVal = true;
                sz = vs.ByteSize;
            }
            if (sz <= 0) sz = 8;
            if (uOff + sz > maxEnd) maxEnd = uOff + sz;
        }
        if (hashOff < 0 || keyOff < 0 || !hasVal) return false;
        stride = ((maxEnd + 7) / 8) * 8;
        if (layout.ClassElementSizeOffset >= 0
            && TryReadI32(reader, entriesKlass + (uint)layout.ClassElementSizeOffset, out int exactStride)
            && exactStride >= maxEnd && exactStride <= 128)
            stride = exactStride;
        return stride is >= 16 and <= 128;
    }

    const byte MonoTypeObject = 0x1C;

    static bool IsSmallContainerDictionaryField(string fieldName)
    {
        string low = fieldName.TrimStart('_').ToLowerInvariant();
        if (low.Contains("audio", StringComparison.Ordinal) || low.Contains("sound", StringComparison.Ordinal)
            || low.Contains("fx", StringComparison.Ordinal) || low.Contains("render", StringComparison.Ordinal)
            || low.Contains("material", StringComparison.Ordinal) || low.Contains("shader", StringComparison.Ordinal)
            || low.Contains("anim", StringComparison.Ordinal) || low.Contains("prefab", StringComparison.Ordinal)
            || low.Contains("pool", StringComparison.Ordinal) || low.Contains("skill", StringComparison.Ordinal)
            || low.Contains("effect", StringComparison.Ordinal) || low.Contains("status", StringComparison.Ordinal)
            || low.Contains("voice", StringComparison.Ordinal) || low.Contains("error", StringComparison.Ordinal)
            || low.Contains("tutorial", StringComparison.Ordinal) || low.Contains("marker", StringComparison.Ordinal)
            || low.Contains("callback", StringComparison.Ordinal) || low.Contains("listener", StringComparison.Ordinal)
            || low.Contains("action", StringComparison.Ordinal) || low.Contains("cache", StringComparison.Ordinal))
            return false;
        return low.Contains("stat", StringComparison.Ordinal) || low.Contains("player", StringComparison.Ordinal)
            || low.Contains("entity", StringComparison.Ordinal) || low.Contains("profile", StringComparison.Ordinal)
            || low.Contains("save", StringComparison.Ordinal) || low.Contains("container", StringComparison.Ordinal)
            || low.Contains("currency", StringComparison.Ordinal) || low.Contains("resource", StringComparison.Ordinal)
            || low.Contains("wallet", StringComparison.Ordinal) || low.Contains("inventory", StringComparison.Ordinal);
    }

    static bool IsBoxedScalarDictionaryCandidate(string fieldName, string ownerCls)
    {
        string fLow = fieldName.TrimStart('_').ToLowerInvariant();
        string oLow = ownerCls.ToLowerInvariant();
        if (InferUnityClassTopology(ownerCls) == "tool") return false;
        if (oLow.Contains("settings", StringComparison.Ordinal) || oLow.Contains("config", StringComparison.Ordinal)
            || oLow.Contains("audio", StringComparison.Ordinal) || oLow.Contains("shader", StringComparison.Ordinal)
            || oLow.Contains("render", StringComparison.Ordinal) || oLow.Contains("localiz", StringComparison.Ordinal)
            || oLow.Contains("tutorial", StringComparison.Ordinal) || oLow.Contains("analytics", StringComparison.Ordinal))
            return false;
        if (fLow.Contains("settings", StringComparison.Ordinal) || fLow.Contains("tutorial", StringComparison.Ordinal)
            || fLow.Contains("audio", StringComparison.Ordinal) || fLow.Contains("visual", StringComparison.Ordinal)
            || fLow.Contains("serialized", StringComparison.Ordinal) || fLow.Contains("cache", StringComparison.Ordinal))
            return false;
        return fLow.Contains("dict", StringComparison.Ordinal) || fLow.Contains("stat", StringComparison.Ordinal)
            || fLow.Contains("data", StringComparison.Ordinal) || fLow.Contains("var", StringComparison.Ordinal)
            || fLow.Contains("prop", StringComparison.Ordinal) || fLow.Contains("currency", StringComparison.Ordinal)
            || fLow.Contains("resource", StringComparison.Ordinal) || fLow.Contains("value", StringComparison.Ordinal)
            || oLow.Contains("stat", StringComparison.Ordinal) || oLow.Contains("profile", StringComparison.Ordinal)
            || oLow.Contains("blackboard", StringComparison.Ordinal) || oLow.Contains("currency", StringComparison.Ordinal)
            || oLow.Contains("wallet", StringComparison.Ordinal);
    }

    static bool IsBoxedScalarNoiseKey(string key)
    {
        string low = key.ToLowerInvariant();
        return low.Contains("shown", StringComparison.Ordinal) || low.Contains("tutorial", StringComparison.Ordinal)
            || low.Contains("video", StringComparison.Ordinal) || low.Contains("popup", StringComparison.Ordinal)
            || low.Contains("intro", StringComparison.Ordinal) || low.Contains("outro", StringComparison.Ordinal)
            || low.Contains("review", StringComparison.Ordinal) || low.Contains("subtitle", StringComparison.Ordinal)
            || low.Contains("font", StringComparison.Ordinal) || low.Contains("audio", StringComparison.Ordinal)
            || low.Contains("sound", StringComparison.Ordinal) || low.Contains("music", StringComparison.Ordinal)
            || low.Contains("resolution", StringComparison.Ordinal) || low.Contains("quality", StringComparison.Ordinal)
            || low.Contains("bloom", StringComparison.Ordinal) || low.Contains("shadow", StringComparison.Ordinal)
            || low.Contains("vsync", StringComparison.Ordinal) || low.Contains("gamma", StringComparison.Ordinal)
            || low.Contains("fullscreen", StringComparison.Ordinal) || low.Contains("antialiasing", StringComparison.Ordinal)
            || low.Contains("upscaling", StringComparison.Ordinal) || low.Contains("playtime", StringComparison.Ordinal);
    }

    static bool TryReadGenericDictRefValueLayout(
        BoundedReader reader, Il2CppLayout layout, ulong entriesKlass, bool allowValueTypeKey, bool requireObjectOrClassVal,
        out int hashOff, out bool hashUnsigned, out int keyOff, out byte keyTk, out int valOff, out byte valTk, out int stride)
    {
        hashOff = -1; hashUnsigned = false; keyOff = -1; keyTk = 0; valOff = -1; valTk = 0; stride = 0;
        if (!TryReadU64(reader, entriesKlass + (uint)layout.ClassElementClassOffset, out ulong entryKlass)
            || !BoundedReader.Pointer(entryKlass))
            return false;
        if (!TryReadFieldCount(reader, entryKlass, layout, out int fCount) || fCount < 3 || fCount > 12)
            return false;
        if (!TryReadU64(reader, entryKlass + (uint)layout.ClassFieldsOffset, out ulong fPtr)
            || !BoundedReader.Pointer(fPtr))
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
            string? fn = ReadCString(reader, TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 64);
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
            if (uOff < 0 || uOff > 96) return false;
            int sz = EstimateFieldByteSize(tk);
            if (fn is "hashCode" or "_hashCode") { hashOff = uOff; hashUnsigned = tk == MonoTypeU4; sz = 4; }
            else if (fn is "key" or "_key")
            {
                keyOff = uOff;
                keyTk = tk;
                if (tk == MonoTypeValueType && !allowValueTypeKey) return false;
                sz = tk is MonoTypeClass or MonoTypeGenericInst or MonoTypeString or MonoTypeObject ? 8 : Math.Max(4, sz);
            }
            else if (fn is "value" or "_value")
            {
                if (requireObjectOrClassVal && tk is not (MonoTypeObject or MonoTypeClass or MonoTypeGenericInst))
                    return false;
                valOff = uOff;
                valTk = tk;
                sz = 8;
            }
            if (sz <= 0) sz = 8;
            if (uOff + sz > maxEnd) maxEnd = uOff + sz;
        }
        if (hashOff < 0 || keyOff < 0 || valOff < 0) return false;
        stride = ((maxEnd + 7) / 8) * 8;
        if (layout.ClassElementSizeOffset >= 0
            && TryReadI32(reader, entriesKlass + (uint)layout.ClassElementSizeOffset, out int exactStride)
            && exactStride >= maxEnd && exactStride <= 128)
            stride = exactStride;
        return stride is >= 16 and <= 128;
    }

    /// <summary>
    /// Expands 1..2 live container objects from small gameplay-container dictionaries (e.g.
    /// <c>_statsDictionary&lt;int, PlayerStatsContainer&gt;</c>, <c>_entityData&lt;PlayerEntity, EntityData&gt;</c>),
    /// attaching full dictionary/entry guards to every descended field.
    /// </summary>
    static void TryCollectSmallContainerDictionaryValues(
        BoundedReader reader, Il2CppLayout layout, ulong typeInfoTablePtr,
        string imageName, string ownerCls, string fieldName,
        ulong typeSlotAddr, ulong staticDataPtr, ulong dictSlotAddr, ulong dictPtr, ulong dictKlass,
        IReadOnlyList<Godot4MemoryGuard> ownerGuards, HashSet<ulong> visitedObjects,
        List<FieldSpec> specs, int scanLimit, int nestedDepth, Il2CppInventoryCollector? invCollector)
    {
        if (specs.Count >= scanLimit || nestedDepth > 2 || layout.ClassElementClassOffset < 0) return;
        if (!IsSmallContainerDictionaryField(fieldName)) return;
        if (!TryFindIl2CppInstanceFieldOffsets(reader, layout, dictKlass, out int entriesOff, out int countOff,
                "_entries", "entries", MonoTypeSzArray, "_count", "count"))
            return;
        if (!TryReadI32(reader, dictPtr + (uint)countOff, out int count) || count <= 0 || count > 32)
            return;
        if (!TryReadU64(reader, dictPtr + (uint)entriesOff, out ulong entriesPtr) || !BoundedReader.Pointer(entriesPtr))
            return;
        if (!TryReadU64(reader, entriesPtr + (uint)layout.ObjectClassOffset, out ulong entriesKlass) || !BoundedReader.Pointer(entriesKlass))
            return;
        if (!TryReadU64(reader, entriesPtr + ManagedArrayLengthOffset, out ulong entriesLen) || entriesLen == 0 || entriesLen > 256)
            return;
        if (!TryReadGenericDictRefValueLayout(reader, layout, entriesKlass, allowValueTypeKey: true, requireObjectOrClassVal: true,
                out int hashOff, out bool hashUnsigned, out int keyOff, out byte keyTk, out int valOff, out byte valTk, out int stride))
            return;
        if (valTk == MonoTypeObject) return; // Boxed-object dictionaries are handled directly by TryCollectBoxedScalarDictionary.

        int readLimit = (int)Math.Min((ulong)count, entriesLen);
        byte[]? rawEntries = reader.Raw(entriesPtr + ManagedArrayDataOffset, readLimit * stride);
        if (rawEntries == null) return;

        int emittedObjects = 0;
        int emittedWrappers = 0;
        for (int i = 0; i < readLimit && specs.Count < scanLimit; i++)
        {
            int rowOff = i * stride;
            int hc = BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(rowOff + hashOff, 4));
            if (hashUnsigned ? hc == 0 : hc < 0) continue;
            ulong valPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(rowOff + valOff, 8));
            if (!BoundedReader.Pointer(valPtr) || !visitedObjects.Add(valPtr)) continue;
            if (!TryReadU64(reader, valPtr + (uint)layout.ObjectClassOffset, out ulong valKlass) || !BoundedReader.Pointer(valKlass))
                continue;
            string? valCls = ReadCString(reader, TryReadU64(reader, valKlass + (uint)layout.ClassNameOffset, out ulong vcn) ? vcn : 0, 128);
            string valNs = ReadCString(reader, TryReadU64(reader, valKlass + (uint)layout.ClassNamespaceOffset, out ulong vcns) ? vcns : 0, 128) ?? "";
            if (string.IsNullOrWhiteSpace(valCls) || valCls == "String" || IsCompilerGeneratedNoise(valCls)
                || IsNoiseNamespace(valNs) || InferUnityClassTopology(valCls) == "tool")
                continue;
            if (!TryCheckUnityObjectLiveness(reader, layout, valPtr, valKlass, out ulong cachedSlot, out ulong cachedPtr))
                continue;

            ulong entryBase = entriesPtr + ManagedArrayDataOffset + (ulong)rowOff;
            var chainGuards = new List<Godot4MemoryGuard>(ownerGuards.Count + 6);
            chainGuards.AddRange(ownerGuards);
            AddU64Guard(chainGuards, dictSlotAddr, dictPtr);
            AddU64Guard(chainGuards, dictPtr + (uint)layout.ObjectClassOffset, dictKlass);
            AddU64Guard(chainGuards, dictPtr + (uint)entriesOff, entriesPtr);
            AddU64Guard(chainGuards, entriesPtr + (uint)layout.ObjectClassOffset, entriesKlass);
            AddU64Guard(chainGuards, entriesPtr + ManagedArrayLengthOffset, entriesLen);
            AddI32Guard(chainGuards, entryBase + (uint)hashOff, hc);

            // Fast-path: Dictionary<Key, CustomScalarWrapper> (e.g. Dictionary<ResourceType, RNumber/StatValue>)
            bool knownWrap = IsReactiveScalarWrapperClass(valCls);
            if ((knownWrap || IsPotentialCustomScalarWrapper(fieldName, valCls)) && emittedWrappers < 24)
            {
                string entryKeyLabel = $"[{i}]";
                if (keyTk == MonoTypeString && keyOff >= 0 && rowOff + keyOff + 8 <= rawEntries.Length)
                {
                    ulong keyStrPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(rowOff + keyOff, 8));
                    string? ks = ReadIl2CppString(reader, keyStrPtr);
                    if (!string.IsNullOrWhiteSpace(ks))
                        entryKeyLabel = $"[\"{ks.Trim()}\"]";
                }
                else if (keyTk == MonoTypeI4 && keyOff >= 0 && rowOff + keyOff + 4 <= rawEntries.Length)
                {
                    int ki = BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(rowOff + keyOff, 4));
                    entryKeyLabel = $"[{ki}]";
                }
                if (TryCollectIl2CppReactiveScalarWrapper(
                        reader, layout, imageName, ownerCls, "", fieldName, $"{fieldName}{entryKeyLabel}",
                        typeSlotAddr, dictKlass, staticDataPtr, dictSlotAddr, dictPtr, dictKlass,
                        entryBase + (uint)valOff, valPtr, valKlass, chainGuards,
                        specs, scanLimit, parentClassName: ownerCls, parentStaticSlotAddr: 0, parentObjAddr: 0,
                        cachedPtrSlotAddr: cachedSlot, expectedCachedPtr: cachedPtr,
                        parentCachedPtrSlotAddr: 0, expectedParentCachedPtr: 0,
                        requireStrictSingleValueWrapper: !knownWrap))
                {
                    emittedWrappers++;
                    continue;
                }
            }

            if (count > 4 || emittedObjects >= 2) continue;
            emittedObjects++;
            CollectSingletonInstanceFields(
                reader, layout, typeInfoTablePtr, imageName, valCls, valNs, i == 0 ? fieldName : $"{fieldName}_{i}",
                typeSlotAddr, staticDataPtr, entryBase + (uint)valOff, valPtr, valKlass, specs, scanLimit,
                parentClassName: ownerCls, parentStaticSlotAddr: 0, parentObjAddr: 0, nestedDepth: nestedDepth + 1,
                cachedPtrSlotAddr: cachedSlot, expectedCachedPtr: cachedPtr,
                visitedObjects: visitedObjects, extraChainGuards: chainGuards, invCollector: invCollector);
        }
    }

    /// <summary>
    /// Generic <c>Dictionary&lt;String / HashedStringStruct, object&gt;</c> boxed-scalar extractor
    /// (e.g. dynamic player-stats, profile-currency, or blackboard dictionaries storing boxed <c>Int32</c>/<c>UInt64</c>/<c>Single</c>).
    /// Guards dictionary, entries array, key string pointer, boxed object reference, and boxed <c>Il2CppClass*</c> so writes
    /// to <c>boxedPtr + 0x10</c> remain GC-safe and fail-closed.
    /// </summary>
    static void TryCollectBoxedScalarDictionary(
        BoundedReader reader, Il2CppLayout layout,
        string imageName, string ownerCls, string ownerNs, string? memberPath, string fieldName,
        ulong typeSlotAddr, ulong staticDataPtr, ulong dictSlotAddr, ulong dictPtr, ulong dictKlass,
        IReadOnlyList<Godot4MemoryGuard> ownerGuards, List<FieldSpec> specs, int scanLimit)
    {
        if (specs.Count >= scanLimit || layout.ClassElementClassOffset < 0) return;
        if (!IsBoxedScalarDictionaryCandidate(fieldName, ownerCls)) return;
        if (!TryFindIl2CppInstanceFieldOffsets(reader, layout, dictKlass, out int entriesOff, out int countOff,
                "_entries", "entries", MonoTypeSzArray, "_count", "count"))
            return;
        if (!TryReadI32(reader, dictPtr + (uint)countOff, out int count) || count <= 0 || count > 64)
            return;
        if (!TryReadU64(reader, dictPtr + (uint)entriesOff, out ulong entriesPtr) || !BoundedReader.Pointer(entriesPtr))
            return;
        if (!TryReadU64(reader, entriesPtr + (uint)layout.ObjectClassOffset, out ulong entriesKlass) || !BoundedReader.Pointer(entriesKlass))
            return;
        if (!TryReadU64(reader, entriesPtr + ManagedArrayLengthOffset, out ulong entriesLen) || entriesLen == 0 || entriesLen > 512)
            return;
        if (!TryReadGenericDictRefValueLayout(reader, layout, entriesKlass, allowValueTypeKey: true, requireObjectOrClassVal: true,
                out int hashOff, out bool hashUnsigned, out int keyOff, out byte keyTk, out int valOff, out byte valTk, out int stride))
            return;
        if (valTk != MonoTypeObject && valTk != MonoTypeClass) return;
        if (keyTk is not (MonoTypeString or MonoTypeValueType or MonoTypeClass)) return;
        if (keyTk == MonoTypeValueType && (valOff - keyOff) is < 8 or > 32) return;

        int readLimit = (int)Math.Min((ulong)count, entriesLen);
        byte[]? rawEntries = reader.Raw(entriesPtr + ManagedArrayDataOffset, readLimit * stride);
        if (rawEntries == null) return;

        var dictGuards = new List<Godot4MemoryGuard>(ownerGuards.Count + 6);
        dictGuards.AddRange(ownerGuards);
        AddU64Guard(dictGuards, dictSlotAddr, dictPtr);
        AddU64Guard(dictGuards, dictPtr + (uint)layout.ObjectClassOffset, dictKlass);
        AddU64Guard(dictGuards, dictPtr + (uint)entriesOff, entriesPtr);
        AddU64Guard(dictGuards, entriesPtr + (uint)layout.ObjectClassOffset, entriesKlass);
        AddU64Guard(dictGuards, entriesPtr + ManagedArrayLengthOffset, entriesLen);
        AddI32Guard(dictGuards, dictPtr + (uint)countOff, count);

        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int emitted = 0;
        for (int i = 0; i < readLimit && emitted < 32 && specs.Count < scanLimit; i++)
        {
            int rowOff = i * stride;
            int hc = BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(rowOff + hashOff, 4));
            if (hashUnsigned ? hc == 0 : hc < 0) continue;

            ulong keyStrPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(rowOff + keyOff, 8));
            if (!BoundedReader.Pointer(keyStrPtr)) continue;
            if (!TryReadU64(reader, keyStrPtr + (uint)layout.ObjectClassOffset, out ulong keyStrKlass)
                || !BoundedReader.Pointer(keyStrKlass))
                continue;
            string? keyStrCls = ReadCString(reader, TryReadU64(reader, keyStrKlass + (uint)layout.ClassNameOffset, out ulong kcn) ? kcn : 0, 32);
            if (!string.Equals(keyStrCls, "String", StringComparison.Ordinal))
                continue;
            string? rawKey = ReadIl2CppString(reader, keyStrPtr);
            if (string.IsNullOrWhiteSpace(rawKey) || rawKey.Length > 64) continue;
            string cleanKey = NormalizeResourceKeyName(rawKey);
            if (string.IsNullOrEmpty(cleanKey) || IsBoxedScalarNoiseKey(cleanKey) || !usedNames.Add(cleanKey))
                continue;

            ulong boxedPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(rowOff + valOff, 8));
            if (!BoundedReader.Pointer(boxedPtr)) continue;
            if (!TryReadU64(reader, boxedPtr + (uint)layout.ObjectClassOffset, out ulong boxedKlass)
                || !BoundedReader.Pointer(boxedKlass))
                continue;
            string? boxedNs = ReadCString(reader, TryReadU64(reader, boxedKlass + (uint)layout.ClassNamespaceOffset, out ulong bns) ? bns : 0, 32);
            if (!string.Equals(boxedNs, "System", StringComparison.Ordinal))
                continue;
            string? boxedName = ReadCString(reader, TryReadU64(reader, boxedKlass + (uint)layout.ClassNameOffset, out ulong bcn) ? bcn : 0, 32);
            byte scalarMonoType = boxedName switch
            {
                "Int32" => MonoTypeI4,
                "UInt32" => MonoTypeU4,
                "Int64" => MonoTypeI8,
                "UInt64" => MonoTypeU8,
                "Single" => MonoTypeR4,
                "Double" => MonoTypeR8,
                "Boolean" when IsBuiltinGameplayToggle(ownerCls, cleanKey, "Bool") => MonoTypeBoolean,
                _ => 0
            };
            if (scalarMonoType == 0 || MapScalarType(scalarMonoType) is not { } scalarInfo)
                continue;

            ulong entryBase = entriesPtr + ManagedArrayDataOffset + (ulong)rowOff;
            ulong payloadAddr = boxedPtr + Il2CppObjectHeaderBytes;
            var entryGuards = new List<Godot4MemoryGuard>(dictGuards.Count + 4);
            entryGuards.AddRange(dictGuards);
            AddI32Guard(entryGuards, entryBase + (uint)hashOff, hc);
            AddU64Guard(entryGuards, entryBase + (uint)keyOff, keyStrPtr);
            AddU64Guard(entryGuards, entryBase + (uint)valOff, boxedPtr);
            AddU64Guard(entryGuards, boxedPtr + (uint)layout.ObjectClassOffset, boxedKlass);

            specs.Add(BuildSpec(
                typeSlotAddr, dictKlass, staticDataPtr, dictSlotAddr, dictPtr, dictKlass, payloadAddr,
                imageName, ownerCls, ownerNs, cleanKey, singletonMember: memberPath ?? "stats",
                scalarMonoType, scalarInfo, parentClassName: null, extraChainGuards: entryGuards));
            emitted++;
        }
    }

    /// <summary>
    /// Reads the native Unity <c>NamedObject::m_Name</c> from a <c>UnityEngine.Object</c> / <c>ScriptableObject</c>
    /// via <c>m_CachedPtr</c>. Supports both inline SSO and heap-allocated <c>core::string</c> across Unity 2019–6.
    /// </summary>
    static string? TryReadUnityObjectNativeName(BoundedReader reader, Il2CppLayout layout, ulong managedObjPtr)
    {
        if (!BoundedReader.Pointer(managedObjPtr)) return null;
        if (!TryReadU64(reader, managedObjPtr + (uint)layout.ObjectClassOffset, out ulong klass) || !BoundedReader.Pointer(klass))
            return null;
        if (!TryCheckUnityObjectLiveness(reader, layout, managedObjPtr, klass, out ulong cachedSlot, out ulong nativeObj)
            || cachedSlot == 0 || !BoundedReader.Pointer(nativeObj))
            return null;

        byte[]? buf = reader.Raw(nativeObj, 0x90);
        if (buf == null) return null;

        // Unity x64 NamedObject::m_Name (core::string / basic_string) typically sits at +0x30..+0x70:
        // Layout A (heap char*): [ptr (8B), capacity (8B), size (8B)] or [ptr (8B), size (8B), cap (8B)]
        // Layout B (SSO inline): [ascii bytes..., length byte at +23/+31]
        for (int off = 0x28; off <= 0x70; off += 8)
        {
            ulong p = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off, 8));
            if (BoundedReader.Pointer(p))
            {
                string? s = ReadCleanNativeAssetName(reader, p);
                if (s != null) return s;
            }
            // Check inline ASCII string (e.g. Unity core::string SSO or embedded char array)
            if (off + 24 <= buf.Length)
            {
                int len = 0;
                while (len < 31 && off + len < buf.Length && buf[off + len] is >= 33 and <= 126)
                    len++;
                if (len is >= 3 and <= 30 && off + len < buf.Length && buf[off + len] == 0)
                {
                    string cand = Encoding.ASCII.GetString(buf, off, len);
                    if (LooksLikeAssetName(cand)) return cand;
                }
            }
        }
        return null;
    }

    static string? ReadCleanNativeAssetName(BoundedReader reader, ulong charPtr)
    {
        byte[]? raw = reader.Raw(charPtr, 64);
        if (raw == null) return null;
        int len = 0;
        while (len < raw.Length && raw[len] != 0)
        {
            byte b = raw[len];
            if (b is < 32 or > 126) return null;
            len++;
        }
        if (len is < 2 or > 48) return null;
        string s = Encoding.ASCII.GetString(raw, 0, len).Trim();
        return LooksLikeAssetName(s) ? s : null;
    }

    static bool LooksLikeAssetName(string s)
    {
        if (s.Length is < 2 or > 48) return false;
        if (!char.IsLetter(s[0])) return false;
        int letters = 0;
        foreach (char c in s)
        {
            if (char.IsLetter(c)) letters++;
            else if (!(char.IsDigit(c) || c is '_' or '-' or ' ')) return false;
        }
        return letters >= 2;
    }

    static string NormalizeResourceKeyName(string raw)
    {
        string s = raw.Trim();
        foreach (string prefix in new[] { "ResourceType_", "Resource_", "Res_", "RT_", "Name_", "Stat_", "Attr_", "GUI_", "Stats_", "Label_" })
        {
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && s.Length > prefix.Length + 1)
                s = s[prefix.Length..];
        }
        foreach (string suffix in new[] { "_ResourceType", "ResourceType", "_Resource", "_SO", "_Data" })
        {
            if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && s.Length > suffix.Length + 1)
                s = s[..^suffix.Length];
        }
        var chars = s.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray();
        return chars.Length is >= 2 and <= 40 ? new string(chars) : "";
    }

    /// <summary>
    /// 100% cross-game generic VContainer DI container walker.
    /// Discovers live gameplay services from <c>VContainer.Unity.LifetimeScope</c> /
    /// <c>VContainer.Container</c> / <c>VContainer.ScopedContainer</c> via <c>sharedInstances</c>
    /// (including <c>Lazy&lt;object&gt;</c> unwrapping) and <c>disposables</c> with full memory guards.
    /// </summary>
    static void TryCollectVContainerDiGameplayObjects(
        BoundedReader reader,
        Il2CppLayout layout,
        ulong typeInfoTablePtr,
        List<(ulong TypeSlotAddr, ulong Klass, ulong StaticData, string ImageName)> vcontainerRoots,
        HashSet<(ulong Obj, ulong Klass)> visitedSingletons,
        List<FieldSpec> specs,
        int maxCount,
        Il2CppInventoryCollector invCollector)
    {
        if (vcontainerRoots.Count == 0 || specs.Count >= maxCount)
            return;

        var containerQueue = new Queue<(ulong ContainerSlot, ulong ContainerPtr, ulong ContainerKlass, List<Godot4MemoryGuard> Guards, ulong TypeSlot, ulong StaticData, string ImageName)>();
        var visitedContainers = new HashSet<ulong>();

        foreach (var (typeSlotAddr, rootKlass, staticData, imgName) in vcontainerRoots)
        {
            if (!TryReadFieldCount(reader, rootKlass, layout, out int fCount) || fCount <= 0 || fCount > 128)
                continue;
            if (!TryReadU64(reader, rootKlass + (uint)layout.ClassFieldsOffset, out ulong fBase) || !BoundedReader.Pointer(fBase))
                continue;

            for (int i = 0; i < fCount; i++)
            {
                ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fp) || fp != rootKlass) break;
                if (!TryReadU64(reader, fPtr + (uint)layout.FieldTypeOffset, out ulong tPtr) || !BoundedReader.Pointer(tPtr)) continue;
                if (!TryReadU16(reader, tPtr + (uint)layout.TypeAttrsOffset, out ushort attrs) || (attrs & FieldAttrStatic) == 0 || (attrs & FieldAttrLiteral) != 0)
                    continue;
                if (!TryReadI8(reader, tPtr + (uint)layout.TypeKindOffset, out sbyte tk) || (byte)tk is not (MonoTypeClass or MonoTypeGenericInst))
                    continue;
                if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff) || fOff < 0 || fOff >= 0x4000)
                    continue;

                ulong slot = staticData + (uint)fOff;
                if (!TryReadU64(reader, slot, out ulong objPtr) || !BoundedReader.Pointer(objPtr)) continue;
                if (!TryReadU64(reader, objPtr + (uint)layout.ObjectClassOffset, out ulong objKlass) || !BoundedReader.Pointer(objKlass)) continue;

                var rootGuards = new List<Godot4MemoryGuard>(4);
                AddU64Guard(rootGuards, typeSlotAddr, rootKlass);
                AddU64Guard(rootGuards, rootKlass + (uint)layout.ClassStaticFieldsOffset, staticData);
                AddU64Guard(rootGuards, slot, objPtr);
                AddU64Guard(rootGuards, objPtr + (uint)layout.ObjectClassOffset, objKlass);

                TryEnqueueVContainerObject(reader, layout, slot, objPtr, objKlass, rootGuards,
                    typeSlotAddr, staticData, imgName, visitedContainers, containerQueue);
            }
        }

        if (containerQueue.Count > 0)
        {
            DrainVContainerQueue(reader, layout, typeInfoTablePtr, containerQueue, visitedContainers,
                visitedSingletons, specs, maxCount, invCollector);
        }
    }

    static void TryCollectVContainerContainerFromChild(
        BoundedReader reader, Il2CppLayout layout, ulong typeInfoTablePtr,
        ulong typeSlotAddr, ulong staticDataPtr, string imageName,
        ulong contSlotAddr, ulong contPtr, ulong contKlass,
        IReadOnlyList<Godot4MemoryGuard> ownerGuards,
        HashSet<ulong> visitedObjects, List<FieldSpec> specs, int maxCount,
        Il2CppInventoryCollector? invCollector)
    {
        if (specs.Count >= maxCount) return;
        var visitedContainers = new HashSet<ulong>();
        var queue = new Queue<(ulong ContainerSlot, ulong ContainerPtr, ulong ContainerKlass, List<Godot4MemoryGuard> Guards, ulong TypeSlot, ulong StaticData, string ImageName)>();
        var baseGuards = new List<Godot4MemoryGuard>(ownerGuards.Count + 2);
        baseGuards.AddRange(ownerGuards);
        AddU64Guard(baseGuards, contSlotAddr, contPtr);
        AddU64Guard(baseGuards, contPtr + (uint)layout.ObjectClassOffset, contKlass);
        TryEnqueueVContainerObject(reader, layout, contSlotAddr, contPtr, contKlass, baseGuards,
            typeSlotAddr, staticDataPtr, imageName, visitedContainers, queue);
        if (queue.Count == 0) return;

        var visitedSingletons = new HashSet<(ulong Obj, ulong Klass)>();
        foreach (ulong v in visitedObjects) visitedSingletons.Add((v, 0));
        DrainVContainerQueue(reader, layout, typeInfoTablePtr, queue, visitedContainers,
            visitedSingletons, specs, maxCount, invCollector);
    }

    static void TryEnqueueVContainerObject(
        BoundedReader reader, Il2CppLayout layout,
        ulong objSlot, ulong objPtr, ulong objKlass, List<Godot4MemoryGuard> guards,
        ulong typeSlot, ulong staticData, string imgName,
        HashSet<ulong> visitedContainers,
        Queue<(ulong ContainerSlot, ulong ContainerPtr, ulong ContainerKlass, List<Godot4MemoryGuard> Guards, ulong TypeSlot, ulong StaticData, string ImageName)> queue)
    {
        string? clsName = ReadCString(reader, TryReadU64(reader, objKlass + (uint)layout.ClassNameOffset, out ulong cn) ? cn : 0, 128);
        if (string.IsNullOrWhiteSpace(clsName)) return;

        if (clsName is "Container" or "ScopedContainer")
        {
            if (visitedContainers.Add(objPtr))
                queue.Enqueue((objSlot, objPtr, objKlass, guards, typeSlot, staticData, imgName));
            return;
        }

        // LifetimeScope (or subclass): read <Container>k__BackingField / _container / container / Container
        foreach (string cField in new[] { "<Container>k__BackingField", "_container", "container", "Container" })
        {
            if (TryFindIl2CppFieldByName(reader, layout, objKlass, cField, wantStatic: false, out int contOff, out _)
                && TryReadU64(reader, objPtr + (uint)contOff, out ulong contPtr) && BoundedReader.Pointer(contPtr)
                && TryReadU64(reader, contPtr + (uint)layout.ObjectClassOffset, out ulong contKlass) && BoundedReader.Pointer(contKlass))
            {
                if (!TryCheckUnityObjectLiveness(reader, layout, objPtr, objKlass, out ulong cachedSlot, out ulong nativePtr))
                    return;
                if (!visitedContainers.Add(contPtr)) return;
                var cg = new List<Godot4MemoryGuard>(guards.Count + 3);
                cg.AddRange(guards);
                if (cachedSlot != 0) AddU64Guard(cg, cachedSlot, nativePtr);
                AddU64Guard(cg, objPtr + (uint)contOff, contPtr);
                AddU64Guard(cg, contPtr + (uint)layout.ObjectClassOffset, contKlass);
                queue.Enqueue((objPtr + (uint)contOff, contPtr, contKlass, cg, typeSlot, staticData, imgName));
                return;
            }
        }

        // VContainerSettings -> RootLifetimeScope
        foreach (string rField in new[] { "RootLifetimeScope", "rootLifetimeScope", "_rootLifetimeScope" })
        {
            if (TryFindIl2CppFieldByName(reader, layout, objKlass, rField, wantStatic: false, out int rOff, out _)
                && TryReadU64(reader, objPtr + (uint)rOff, out ulong lsPtr) && BoundedReader.Pointer(lsPtr)
                && TryReadU64(reader, lsPtr + (uint)layout.ObjectClassOffset, out ulong lsKlass) && BoundedReader.Pointer(lsKlass))
            {
                var rg = new List<Godot4MemoryGuard>(guards.Count + 2);
                rg.AddRange(guards);
                AddU64Guard(rg, objPtr + (uint)rOff, lsPtr);
                AddU64Guard(rg, lsPtr + (uint)layout.ObjectClassOffset, lsKlass);
                TryEnqueueVContainerObject(reader, layout, objPtr + (uint)rOff, lsPtr, lsKlass, rg,
                    typeSlot, staticData, imgName, visitedContainers, queue);
                return;
            }
        }
    }

    static void DrainVContainerQueue(
        BoundedReader reader, Il2CppLayout layout, ulong typeInfoTablePtr,
        Queue<(ulong ContainerSlot, ulong ContainerPtr, ulong ContainerKlass, List<Godot4MemoryGuard> Guards, ulong TypeSlot, ulong StaticData, string ImageName)> queue,
        HashSet<ulong> visitedContainers,
        HashSet<(ulong Obj, ulong Klass)> visitedSingletons,
        List<FieldSpec> specs, int maxCount, Il2CppInventoryCollector? invCollector)
    {
        var managerCandidates = new List<(int Score, ulong SlotAddr, ulong ObjPtr, ulong ObjKlass, string ClsName, string ClsNs, ulong CachedSlot, ulong CachedPtr, List<Godot4MemoryGuard> Guards, ulong TypeSlot, ulong StaticData, string ImageName)>();
        var seenInstancePtrs = new HashSet<ulong>();
        int visited = 0;

        while (queue.Count > 0 && visited < 16)
        {
            var (contSlot, contPtr, contKlass, contGuards, typeSlot, staticData, imgName) = queue.Dequeue();
            visited++;

            // Follow parent container (ScopedContainer -> Root Container)
            foreach (string pField in new[] { "parent", "_parent", "<Parent>k__BackingField", "Parent" })
            {
                if (TryFindIl2CppFieldByName(reader, layout, contKlass, pField, wantStatic: false, out int pOff, out _)
                    && TryReadU64(reader, contPtr + (uint)pOff, out ulong pPtr) && BoundedReader.Pointer(pPtr)
                    && TryReadU64(reader, pPtr + (uint)layout.ObjectClassOffset, out ulong pKlass) && BoundedReader.Pointer(pKlass)
                    && visitedContainers.Add(pPtr))
                {
                    var pg = new List<Godot4MemoryGuard>(contGuards.Count + 2);
                    pg.AddRange(contGuards);
                    AddU64Guard(pg, contPtr + (uint)pOff, pPtr);
                    AddU64Guard(pg, pPtr + (uint)layout.ObjectClassOffset, pKlass);
                    queue.Enqueue((contPtr + (uint)pOff, pPtr, pKlass, pg, typeSlot, staticData, imgName));
                    break;
                }
            }

            // 1. Walk sharedInstances dictionary (Dictionary<Registration, object> or Dictionary<Registration, Lazy<object>>)
            foreach (string dictName in new[] { "sharedInstances", "_sharedInstances", "scopedInstances", "instances" })
            {
                if (!TryFindIl2CppFieldByName(reader, layout, contKlass, dictName, wantStatic: false, out int dOff, out _))
                    continue;
                ulong dSlot = contPtr + (uint)dOff;
                if (!TryReadU64(reader, dSlot, out ulong dPtr) || !BoundedReader.Pointer(dPtr)) continue;
                if (!TryReadU64(reader, dPtr + (uint)layout.ObjectClassOffset, out ulong dKlass) || !BoundedReader.Pointer(dKlass)) continue;
                if (!TryFindIl2CppInstanceFieldOffsets(reader, layout, dKlass, out int entriesOff, out int countOff,
                        "_entries", "entries", MonoTypeSzArray, "_count", "count"))
                    continue;
                if (!TryReadI32(reader, dPtr + (uint)countOff, out int dCount) || dCount <= 0 || dCount > 8192) continue;
                if (!TryReadU64(reader, dPtr + (uint)entriesOff, out ulong entriesPtr) || !BoundedReader.Pointer(entriesPtr)) continue;
                if (!TryReadU64(reader, entriesPtr + (uint)layout.ObjectClassOffset, out ulong entriesKlass) || !BoundedReader.Pointer(entriesKlass)) continue;
                if (!TryReadU64(reader, entriesPtr + ManagedArrayLengthOffset, out ulong entriesLen) || entriesLen == 0 || entriesLen > 16384) continue;
                if (!TryReadAnyKeyRefValDictLayout(reader, layout, entriesKlass, out int hashOff, out bool hashUnsigned, out int valOff, out int stride))
                    continue;

                int readCount = (int)Math.Min((ulong)Math.Min(dCount, 2048), entriesLen);
                byte[]? rawEntries = reader.Raw(entriesPtr + ManagedArrayDataOffset, readCount * stride);
                if (rawEntries == null) continue;

                for (int i = 0; i < readCount; i++)
                {
                    int rowOff = i * stride;
                    int hc = BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(rowOff + hashOff, 4));
                    if (hashUnsigned ? hc == 0 : hc < 0) continue;
                    ulong valSlot = entriesPtr + ManagedArrayDataOffset + (uint)rowOff + (uint)valOff;
                    ulong valPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(rowOff + valOff, 8));
                    if (!BoundedReader.Pointer(valPtr)) continue;
                    if (!TryReadU64(reader, valPtr + (uint)layout.ObjectClassOffset, out ulong valKlass) || !BoundedReader.Pointer(valKlass)) continue;

                    var rowGuards = new List<Godot4MemoryGuard>(contGuards.Count + 9);
                    rowGuards.AddRange(contGuards);
                    AddU64Guard(rowGuards, dSlot, dPtr);
                    AddU64Guard(rowGuards, dPtr + (uint)layout.ObjectClassOffset, dKlass);
                    AddU64Guard(rowGuards, dPtr + (uint)entriesOff, entriesPtr);
                    AddI32Guard(rowGuards, dPtr + (uint)countOff, dCount);
                    AddU64Guard(rowGuards, entriesPtr + (uint)layout.ObjectClassOffset, entriesKlass);
                    AddU64Guard(rowGuards, entriesPtr + ManagedArrayLengthOffset, entriesLen);
                    AddI32Guard(rowGuards, entriesPtr + ManagedArrayDataOffset + (uint)rowOff + (uint)hashOff, hc);
                    AddU64Guard(rowGuards, valSlot, valPtr);
                    AddU64Guard(rowGuards, valPtr + (uint)layout.ObjectClassOffset, valKlass);

                    // Unwrap System.Lazy<object> if VContainer stores Lazy wrappers
                    ulong finalSlot = valSlot, finalPtr = valPtr, finalKlass = valKlass;
                    string? vName = ReadCString(reader, TryReadU64(reader, valKlass + (uint)layout.ClassNameOffset, out ulong vn) ? vn : 0, 64);
                    if (vName is not null && vName.StartsWith("Lazy`", StringComparison.Ordinal))
                    {
                        if (!TryUnwrapLazyObject(reader, layout, valPtr, valKlass, rowGuards, out finalSlot, out finalPtr, out finalKlass))
                            continue;
                    }

                    ConsiderVContainerService(reader, layout, finalSlot, finalPtr, finalKlass, rowGuards,
                        typeSlot, staticData, imgName, seenInstancePtrs, managerCandidates);
                }
            }
        }

        foreach (var cand in managerCandidates.OrderByDescending(static c => c.Score).Take(40))
        {
            if (specs.Count >= maxCount) break;
            if (!visitedSingletons.Add((cand.ObjPtr, cand.ObjKlass))) continue;
            CollectSingletonInstanceFields(
                reader, layout, typeInfoTablePtr, "Assembly-CSharp.dll", cand.ClsName, cand.ClsNs, "vcontainer",
                cand.TypeSlot, cand.StaticData, cand.SlotAddr, cand.ObjPtr, cand.ObjKlass, specs, maxCount,
                cachedPtrSlotAddr: cand.CachedSlot, expectedCachedPtr: cand.CachedPtr,
                extraChainGuards: cand.Guards, invCollector: invCollector);
        }
    }

    static bool TryUnwrapLazyObject(
        BoundedReader reader, Il2CppLayout layout,
        ulong lazyPtr, ulong lazyKlass, List<Godot4MemoryGuard> guards,
        out ulong outSlot, out ulong outPtr, out ulong outKlass)
    {
        outSlot = 0; outPtr = 0; outKlass = 0;
        // .NET / Mono Lazy<T>: either `_value` directly or `m_boxed._value`
        if (TryFindIl2CppFieldByName(reader, layout, lazyKlass, "_value", wantStatic: false, out int vOff, out _)
            && TryReadU64(reader, lazyPtr + (uint)vOff, out ulong directPtr) && BoundedReader.Pointer(directPtr)
            && TryReadU64(reader, directPtr + (uint)layout.ObjectClassOffset, out ulong directKlass) && BoundedReader.Pointer(directKlass))
        {
            outSlot = lazyPtr + (uint)vOff;
            outPtr = directPtr;
            outKlass = directKlass;
            AddU64Guard(guards, outSlot, outPtr);
            AddU64Guard(guards, outPtr + (uint)layout.ObjectClassOffset, outKlass);
            return true;
        }
        if (TryFindIl2CppFieldByName(reader, layout, lazyKlass, "m_boxed", wantStatic: false, out int bOff, out _)
            && TryReadU64(reader, lazyPtr + (uint)bOff, out ulong boxPtr) && BoundedReader.Pointer(boxPtr)
            && TryReadU64(reader, boxPtr + (uint)layout.ObjectClassOffset, out ulong boxKlass) && BoundedReader.Pointer(boxKlass)
            && TryFindIl2CppFieldByName(reader, layout, boxKlass, "m_value", wantStatic: false, out int bvOff, out _)
            && TryReadU64(reader, boxPtr + (uint)bvOff, out ulong innerPtr) && BoundedReader.Pointer(innerPtr)
            && TryReadU64(reader, innerPtr + (uint)layout.ObjectClassOffset, out ulong innerKlass) && BoundedReader.Pointer(innerKlass))
        {
            AddU64Guard(guards, lazyPtr + (uint)bOff, boxPtr);
            AddU64Guard(guards, boxPtr + (uint)layout.ObjectClassOffset, boxKlass);
            outSlot = boxPtr + (uint)bvOff;
            outPtr = innerPtr;
            outKlass = innerKlass;
            AddU64Guard(guards, outSlot, outPtr);
            AddU64Guard(guards, outPtr + (uint)layout.ObjectClassOffset, outKlass);
            return true;
        }
        return false;
    }

    static void ConsiderVContainerService(
        BoundedReader reader, Il2CppLayout layout,
        ulong instSlot, ulong instPtr, ulong instKlass, List<Godot4MemoryGuard> guards,
        ulong typeSlot, ulong staticData, string imgName,
        HashSet<ulong> seenInstancePtrs,
        List<(int Score, ulong SlotAddr, ulong ObjPtr, ulong ObjKlass, string ClsName, string ClsNs, ulong CachedSlot, ulong CachedPtr, List<Godot4MemoryGuard> Guards, ulong TypeSlot, ulong StaticData, string ImageName)> candidates)
    {
        if (!seenInstancePtrs.Add(instPtr)) return;
        string? instCls = ReadCString(reader, TryReadU64(reader, instKlass + (uint)layout.ClassNameOffset, out ulong icn) ? icn : 0, 128);
        string instNs = ReadCString(reader, TryReadU64(reader, instKlass + (uint)layout.ClassNamespaceOffset, out ulong icns) ? icns : 0, 128) ?? "";
        if (string.IsNullOrWhiteSpace(instCls) || IsCompilerGeneratedNoise(instCls)) return;
        if (IsNoiseNamespace(instNs) || instNs.Equals("VContainer", StringComparison.Ordinal) || instNs.StartsWith("VContainer.", StringComparison.Ordinal))
            return;
        if (InferUnityClassTopology(instCls) == "tool") return;
        int score = ScoreDiGameplayManagerClass(instCls, instNs);
        if (score <= 0) return;
        if (!TryCheckUnityObjectLiveness(reader, layout, instPtr, instKlass, out ulong cachedSlot, out ulong cachedPtr))
            return;
        candidates.Add((score, instSlot, instPtr, instKlass, instCls, instNs, cachedSlot, cachedPtr, guards, typeSlot, staticData, imgName));
    }
}
