// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using CheatL.Core;
using Iced.Intel;
using static CheatL.GodotProbe.Unity.UnityMonoRuntimeDiscovery;

namespace CheatL.GodotProbe.Unity;

internal static partial class UnityIl2CppRuntimeDiscovery
{
    internal sealed record Il2CppSceneClassCandidate(
        ulong TypeSlotAddress,
        ulong ClassAddress,
        ulong StaticDataAddress,
        string ImageName,
        string ClassName,
        string Namespace);

    static bool AreIl2CppGcHandleOffsetsValid(int stride, int bitmapOff, int entriesOff, int sizeOff, int typeOff) =>
        stride is >= 24 and <= 128
        && bitmapOff >= 0 && bitmapOff + 8 <= stride
        && entriesOff >= 0 && entriesOff + 8 <= stride
        && sizeOff >= 0 && sizeOff + 4 <= stride
        && typeOff >= 0 && typeOff + 1 <= stride;

    /// <summary>
    /// Zero-injection x64 Iced.Intel decoder for <c>GameAssembly.dll!il2cpp_gchandle_get_target</c>.
    /// Follows up to 2 direct JMP/CALL hops, extracts candidate RIP-relative <c>gc_handles[]</c> table
    /// addresses inside the module, and self-verifies the live <c>HandleData[0..3]</c> layout
    /// (<c>gc_handles[i].type == i</c> on at least 3 slots + valid bitmap/entries pointers).
    /// </summary>
    static void DecodeIl2CppGcHandlesTable(
        BoundedReader reader,
        ulong exportVa,
        ulong modBase,
        uint modSize,
        out ulong arrayVa,
        out int stride,
        out int tableCount,
        out int bitmapOff,
        out int entriesOff,
        out int sizeOff,
        out int typeOff,
        out int chunkSize)
    {
        arrayVa = 0;
        stride = 0;
        tableCount = 0;
        bitmapOff = 0;
        entriesOff = 8;
        sizeOff = 16;
        typeOff = 20;
        chunkSize = 0;

        var candidateBases = new List<ulong>(8);
        var seenBases = new HashSet<ulong>();
        var candidateStrides = new List<int>(6);
        int hintSizeOff = -1, hintTypeOff = -1, hintEntriesOff = -1;
        int detectedChunkShift = -1;
        uint detectedChunkMask = 0;

        var fnQueue = new Queue<(ulong Va, int Depth)>();
        var seenFns = new HashSet<ulong>();
        fnQueue.Enqueue((exportVa, 0));
        seenFns.Add(exportVa);

        while (fnQueue.Count > 0 && seenFns.Count <= 6)
        {
            var (fnVa, depth) = fnQueue.Dequeue();
            byte[]? code = reader.Read(fnVa, 256);
            if (code == null || code.Length < 8) continue;

            var codeReader = new ByteArrayCodeReader(code);
            var decoder = Decoder.Create(64, codeReader, fnVa);
            int decodedInsns = 0;
            bool sawMul5 = false;

            while (codeReader.CanReadByte && decodedInsns < 96)
            {
                decoder.Decode(out var insn);
                if (insn.IsInvalid) break;
                decodedInsns++;

                // Follow direct JMP / CALL hops within module (depth <= 2)
                if (depth < 2 && insn.FlowControl is FlowControl.UnconditionalBranch or FlowControl.Call
                    && insn.Op0Kind is OpKind.NearBranch64 or OpKind.NearBranch32)
                {
                    ulong target = insn.NearBranchTarget;
                    if (target >= modBase && target < modBase + modSize && seenFns.Add(target))
                        fnQueue.Enqueue((target, depth + 1));
                    if (insn.FlowControl == FlowControl.UnconditionalBranch && decodedInsns <= 3)
                        break; // Tail-jump thunk
                }

                // Collect RIP-relative LEA / MOV targets in module .data/.bss
                if (insn.IsIPRelativeMemoryOperand)
                {
                    ulong target = insn.IPRelativeMemoryAddress;
                    if (target >= modBase && target < modBase + modSize && seenBases.Add(target))
                        candidateBases.Add(target);
                }

                // Unity 6 / 6.3 chunked GCHandle table hints: `shr r, 13` (0x2000 slots/chunk) + `and r, 0x1FFF`
                if (insn.Mnemonic == Mnemonic.Shr && insn.OpCount >= 2
                    && insn.Op1Kind is OpKind.Immediate8)
                {
                    int sh = insn.Immediate8;
                    if (sh is >= 10 and <= 14)
                        detectedChunkShift = sh;
                }
                else if (insn.Mnemonic == Mnemonic.And && insn.OpCount >= 2
                    && insn.Op1Kind is OpKind.Immediate32 or OpKind.Immediate32to64 or OpKind.Immediate16)
                {
                    uint m = (uint)insn.GetImmediate(1);
                    if (m is 0x3FFu or 0x7FFu or 0xFFFu or 0x1FFFu or 0x3FFFu)
                        detectedChunkMask = m;
                }

                // Stride hints: `imul r, r, imm8` or `lea r, [r + r*4]` followed by `*8`
                if (insn.Mnemonic == Mnemonic.Imul && insn.OpCount >= 3 && insn.Op2Kind is OpKind.Immediate8 or OpKind.Immediate8to32 or OpKind.Immediate8to64)
                {
                    int imm = (int)insn.GetImmediate(2);
                    if (imm is >= 24 and <= 96 && !candidateStrides.Contains(imm))
                        candidateStrides.Add(imm);
                }
                else if (insn.Mnemonic == Mnemonic.Lea && insn.Op1Kind == OpKind.Memory)
                {
                    if (insn.MemoryBase != Register.None && insn.MemoryIndex == insn.MemoryBase && insn.MemoryIndexScale == 4)
                        sawMul5 = true;
                    else if (sawMul5 && insn.MemoryIndex != Register.None && insn.MemoryIndexScale is 4 or 8)
                    {
                        int st = 5 * insn.MemoryIndexScale;
                        if (!candidateStrides.Contains(st)) candidateStrides.Add(st);
                        sawMul5 = false;
                    }
                }

                // Member offset hints inside HandleData
                if (insn.OpCount >= 2)
                {
                    // `cmp r32, [reg + sizeOff]`
                    if (hintSizeOff < 0 && insn.Mnemonic == Mnemonic.Cmp && insn.Op1Kind == OpKind.Memory
                        && insn.MemoryBase != Register.None && insn.MemoryBase != Register.RIP
                        && insn.MemoryDisplacement64 is >= 0x08 and <= 0x30)
                    {
                        hintSizeOff = (int)insn.MemoryDisplacement64;
                    }
                    // `cmp byte [reg + typeOff], 1`
                    if (hintTypeOff < 0 && insn.Mnemonic == Mnemonic.Cmp && insn.Op0Kind == OpKind.Memory
                        && insn.MemorySize is MemorySize.UInt8 or MemorySize.Int8
                        && insn.Op1Kind is OpKind.Immediate8 && insn.Immediate8 == 1
                        && insn.MemoryDisplacement64 is >= 0x10 and <= 0x38)
                    {
                        hintTypeOff = (int)insn.MemoryDisplacement64;
                    }
                    // `mov r64, [reg + entriesOff]`
                    if (hintTypeOff >= 0 && hintEntriesOff < 0 && insn.Mnemonic == Mnemonic.Mov && insn.Op1Kind == OpKind.Memory
                        && insn.MemorySize == MemorySize.UInt64
                        && insn.MemoryBase != Register.None && insn.MemoryBase != Register.RIP
                        && insn.MemoryDisplacement64 is >= 0x08 and <= 0x28)
                    {
                        hintEntriesOff = (int)insn.MemoryDisplacement64;
                    }
                }

                if (insn.Mnemonic == Mnemonic.Ret || insn.Mnemonic == Mnemonic.Int3)
                    break;
            }
        }

        if (candidateBases.Count == 0)
            return;

        foreach (int fallbackStride in new[] { 0x28, 0x20, 0x30, 0x38, 0x40 })
        {
            if (!candidateStrides.Contains(fallbackStride))
                candidateStrides.Add(fallbackStride);
        }

        var layoutCandidates = new List<(int Bmp, int Ent, int Sz, int Typ)>(2);
        if (hintSizeOff >= 0 || hintTypeOff >= 0 || hintEntriesOff >= 0)
        {
            layoutCandidates.Add((
                0,
                hintEntriesOff >= 0 ? hintEntriesOff : 8,
                hintSizeOff >= 0 ? hintSizeOff : 16,
                hintTypeOff >= 0 ? hintTypeOff : 20));
        }
        layoutCandidates.Add((0, 8, 16, 20));

        // Self-verify against live module memory: gc_handles[i].type == i on >= 3 of 4 slots + valid pointers on >= 1 table
        foreach (ulong baseVa in candidateBases)
        {
            foreach (int st in candidateStrides)
            {
                foreach (var (bOff, eOff, sOff, tOff) in layoutCandidates)
                {
                    if (!AreIl2CppGcHandleOffsetsValid(st, bOff, eOff, sOff, tOff))
                        continue;
                    int probeTables = 4;
                    byte[]? raw = reader.Raw(baseVa, probeTables * st);
                    if (raw == null || raw.Length != probeTables * st)
                        continue;

                    int validTypes = 0;
                    int populatedTables = 0;
                    bool corrupt = false;
                    for (int idx = 0; idx < probeTables; idx++)
                    {
                        int off = idx * st;
                        byte tVal = raw[off + tOff];
                        if (tVal == idx) validTypes++;
                        uint sz = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(off + sOff, 4));
                        ulong bmp = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(off + bOff, 8));
                        ulong ent = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(off + eOff, 8));
                        if (sz > 262144u) { corrupt = true; break; }
                        if (sz > 0)
                        {
                            if (!BoundedReader.Pointer(bmp) || !BoundedReader.Pointer(ent)) { corrupt = true; break; }
                            if (tVal == idx) populatedTables++;
                        }
                    }

                    if (!corrupt && validTypes >= 3 && populatedTables >= 1)
                    {
                        arrayVa = baseVa;
                        stride = st;
                        tableCount = probeTables;
                        bitmapOff = bOff;
                        entriesOff = eOff;
                        sizeOff = sOff;
                        typeOff = tOff;
                        return;
                    }
                }
            }
        }

        // Fallback: Unity 6 / 6.3 chunked GCHandle table (`shr reg, 13` / `and reg, 0x1FFF` -> 0x2000 slots per chunk).
        // Self-verify against live memory: chunk pointer array (direct or 1-hop) must contain >= 1 valid heap chunk
        // holding live managed object pointers (or weak ~ptr) whose Il2CppClass* header is a valid pointer.
        int inferredChunkSize = detectedChunkShift is >= 10 and <= 14
            ? (1 << detectedChunkShift)
            : (detectedChunkMask is 0x3FFu or 0x7FFu or 0xFFFu or 0x1FFFu or 0x3FFFu ? (int)(detectedChunkMask + 1u) : 0);
        if (inferredChunkSize is >= 1024 and <= 16384)
        {
            foreach (ulong baseVa in candidateBases)
            {
                if (TryVerifyChunkedGcHandleTable(reader, baseVa, inferredChunkSize, directArray: true, out int verifiedChunks))
                {
                    arrayVa = baseVa;
                    stride = 8; // positive = direct chunk pointer array at arrayVa
                    tableCount = verifiedChunks;
                    chunkSize = inferredChunkSize;
                    return;
                }
                if (TryVerifyChunkedGcHandleTable(reader, baseVa, inferredChunkSize, directArray: false, out verifiedChunks))
                {
                    arrayVa = baseVa;
                    stride = -8; // negative = 1-hop indirection *(arrayVa) -> chunk pointer array
                    tableCount = verifiedChunks;
                    chunkSize = inferredChunkSize;
                    return;
                }
            }
        }
    }

    static bool TryVerifyChunkedGcHandleTable(
        BoundedReader reader,
        ulong baseVa,
        int chunkSize,
        bool directArray,
        out int verifiedChunks)
    {
        verifiedChunks = 0;
        ulong tableAddr = baseVa;
        if (!directArray)
        {
            if (!TryReadU64(reader, baseVa, out tableAddr) || !BoundedReader.Pointer(tableAddr))
                return false;
        }

        const int maxProbeChunks = 32;
        byte[]? ptrsRaw = reader.Raw(tableAddr, maxProbeChunks * 8);
        if (ptrsRaw == null || ptrsRaw.Length < 16)
            return false;

        int liveChunks = 0;
        int validHandleHits = 0;
        for (int c = 0; c < maxProbeChunks; c++)
        {
            ulong chunkPtr = BinaryPrimitives.ReadUInt64LittleEndian(ptrsRaw.AsSpan(c * 8, 8));
            if (chunkPtr == 0)
            {
                if (liveChunks > 0) break;
                continue;
            }
            if (!BoundedReader.Pointer(chunkPtr))
                return false;
            liveChunks++;

            // Probe head of chunk (up to 64 slots) to confirm it actually stores live Il2CppObject* (or weak ~ptr)
            int probeSlots = Math.Min(chunkSize, 64);
            byte[]? head = reader.Raw(chunkPtr, probeSlots * 8);
            if (head == null || head.Length != probeSlots * 8)
                return false;

            for (int s = 0; s < probeSlots && validHandleHits < 3; s++)
            {
                ulong rawVal = BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(s * 8, 8));
                if (rawVal == 0) continue;
                ulong objPtr = rawVal > 0xFFFF000000000000UL ? ~rawVal : rawVal;
                if (!BoundedReader.Pointer(objPtr)) continue;
                if (TryReadU64(reader, objPtr, out ulong maybeKlass) && BoundedReader.Pointer(maybeKlass)
                    && TryReadU64(reader, objPtr + 8, out ulong maybeMon) && (maybeMon == 0 || BoundedReader.Pointer(maybeMon)))
                {
                    validHandleHits++;
                }
            }
        }

        if (liveChunks >= 1 && validHandleHits >= 1)
        {
            verifiedChunks = liveChunks;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Walks live IL2CPP <c>gc_handles[]</c> tables externally (zero injection) to surface active
    /// scene-root <c>MonoBehaviour</c> / <c>ScriptableObject</c> / gameplay controllers that have
    /// no <c>static Instance</c> singleton, enforcing <c>m_CachedPtr</c> liveness, anti-mob-pool
    /// multiplicity filtering (<= 8 live instances per class), and full GCHandle slot memory guards.
    /// </summary>
    static int CollectLiveIl2CppGcHandleInstances(
        BoundedReader reader,
        Il2CppLayout layout,
        ulong typeInfoTablePtr,
        Dictionary<ulong, Il2CppSceneClassCandidate> knownClasses,
        HashSet<(ulong Obj, ulong Klass)> visitedSingletons,
        List<FieldSpec> specs,
        int maxCount,
        Il2CppInventoryCollector invCollector)
    {
        if (layout.GcHandlesArrayVa == 0 || knownClasses.Count == 0 || specs.Count >= maxCount)
            return 0;

        var perClassLiveCount = new Dictionary<ulong, int>();
        var discovered = new List<(int Priority, ulong ObjPtr, Il2CppSceneClassCandidate Cls, ulong CachedSlot, ulong NativePtr, ulong GcSlotAddr, ulong GcRawVal)>();
        var seenObjs = new HashSet<ulong>();

        if (layout.GcHandleChunkSize is >= 1024 and <= 16384)
        {
            // Unity 6 / 6.3 chunked GCHandle table (e.g. 0x2000 slots per chunk)
            ulong chunkArrayAddr = layout.GcHandlesArrayVa;
            if (layout.GcHandleStride < 0)
            {
                if (!TryReadU64(reader, chunkArrayAddr, out chunkArrayAddr) || !BoundedReader.Pointer(chunkArrayAddr))
                    return 0;
            }
            int chunkLimit = Math.Clamp(layout.GcHandleTableCount, 1, 32);
            byte[]? chunkPtrs = reader.Raw(chunkArrayAddr, chunkLimit * 8);
            if (chunkPtrs == null || chunkPtrs.Length < 8)
                return 0;

            int totalChunkBytes = 0;
            const int maxChunkScanBytes = 8 * 1048576;
            for (int c = 0; c < chunkLimit && totalChunkBytes < maxChunkScanBytes; c++)
            {
                ulong chunkPtr = BinaryPrimitives.ReadUInt64LittleEndian(chunkPtrs.AsSpan(c * 8, 8));
                if (!BoundedReader.Pointer(chunkPtr))
                    continue;
                int chunkBytes = layout.GcHandleChunkSize * 8;
                byte[]? entries = reader.Raw(chunkPtr, chunkBytes);
                if (entries == null || entries.Length != chunkBytes)
                    continue;
                totalChunkBytes += chunkBytes;

                for (int s = 0; s < layout.GcHandleChunkSize; s++)
                {
                    ulong rawVal = BinaryPrimitives.ReadUInt64LittleEndian(entries.AsSpan(s * 8, 8));
                    if (rawVal == 0) continue;
                    ulong objPtr = rawVal > 0xFFFF000000000000UL ? ~rawVal : rawVal;
                    TryRecordGcHandleCandidate(
                        reader, layout, knownClasses, visitedSingletons,
                        seenObjs, perClassLiveCount, discovered,
                        objPtr, chunkPtr + (ulong)(s * 8), rawVal);
                }
            }
        }
        else
        {
            if (!AreIl2CppGcHandleOffsetsValid(layout.GcHandleStride, layout.GcHandleBitmapOffset,
                    layout.GcHandleEntriesOffset, layout.GcHandleSizeOffset, layout.GcHandleTypeOffset))
                return 0;

            int tableCount = Math.Clamp(layout.GcHandleTableCount, 3, 6);
            int headerBytes = tableCount * layout.GcHandleStride;
            byte[]? tablesRaw = reader.Raw(layout.GcHandlesArrayVa, headerBytes);
            if (tablesRaw == null || tablesRaw.Length != headerBytes)
                return 0;

            int validTypes = 0;
            for (int idx = 0; idx < tableCount; idx++)
            {
                int off = idx * layout.GcHandleStride;
                if (tablesRaw[off + layout.GcHandleTypeOffset] == idx)
                    validTypes++;
            }
            if (validTypes < 3)
                return 0;

            for (int idx = 0; idx < tableCount; idx++)
            {
                int off = idx * layout.GcHandleStride;
                byte hType = tablesRaw[off + layout.GcHandleTypeOffset];
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(tablesRaw.AsSpan(off + layout.GcHandleSizeOffset, 4));
                ulong bmpPtr = BinaryPrimitives.ReadUInt64LittleEndian(tablesRaw.AsSpan(off + layout.GcHandleBitmapOffset, 8));
                ulong entPtr = BinaryPrimitives.ReadUInt64LittleEndian(tablesRaw.AsSpan(off + layout.GcHandleEntriesOffset, 8));
                if (hType != idx || size == 0 || size > 262144u || !BoundedReader.Pointer(bmpPtr) || !BoundedReader.Pointer(entPtr))
                    continue;

                int bmpLen = (int)(((size + 31u) / 32u) * 4u);
                int entLen = (int)(size * 8u);
                if (bmpLen > 1 * 1048576 || entLen > 4 * 1048576)
                    continue;
                byte[]? bmp = reader.Raw(bmpPtr, bmpLen);
                byte[]? ent = reader.Raw(entPtr, entLen);
                if (bmp == null || ent == null)
                    continue;

                for (uint s = 0; s < size; s++)
                {
                    uint word = BinaryPrimitives.ReadUInt32LittleEndian(bmp.AsSpan((int)((s >> 5) * 4u), 4));
                    if ((word & (1u << (int)(s & 31u))) == 0)
                        continue;

                    ulong rawVal = BinaryPrimitives.ReadUInt64LittleEndian(ent.AsSpan((int)(s * 8u), 8));
                    if (rawVal == 0) continue;

                    // Boehm GC hides weak-handle pointers via bitwise NOT (~ptr)
                    ulong objPtr = hType <= 1 && rawVal > 0xFFFF000000000000UL ? ~rawVal : rawVal;
                    TryRecordGcHandleCandidate(
                        reader, layout, knownClasses, visitedSingletons,
                        seenObjs, perClassLiveCount, discovered,
                        objPtr, entPtr + (ulong)(s * 8u), rawVal);
                }
            }
        }

        if (discovered.Count == 0)
            return 0;

        discovered.Sort((a, b) => a.Priority != b.Priority
            ? a.Priority.CompareTo(b.Priority)
            : string.Compare(a.Cls.ClassName, b.Cls.ClassName, StringComparison.OrdinalIgnoreCase));

        var emittedPerClass = new Dictionary<ulong, int>();
        var localFlagOffsetCache = new Dictionary<ulong, int>();
        int collectedObjects = 0;
        foreach (var (_, objPtr, clsInfo, cachedSlot, nativePtr, gcSlotAddr, gcRawVal) in discovered)
        {
            if (specs.Count >= maxCount || collectedObjects >= 96)
                break;
            // Bulk pool classes (>8 live instances): reject generic enemies/projectiles, but rescue
            // any single instance explicitly flagged `isLocal` / `isPlayer` / `isLocalPlayer` == true!
            bool bulkClass = perClassLiveCount.GetValueOrDefault(clsInfo.ClassAddress) > 8;
            if (bulkClass && !HasTrueLocalPlayerFlag(reader, layout, objPtr, clsInfo.ClassAddress, localFlagOffsetCache))
                continue;

            int already = emittedPerClass.GetValueOrDefault(clsInfo.ClassAddress);
            int cap = bulkClass ? 2 : (InferUnityClassTopology(clsInfo.ClassName) == "player_core" ? 4 : 2);
            if (already >= cap)
                continue;
            emittedPerClass[clsInfo.ClassAddress] = already + 1;
            if (!visitedSingletons.Add((objPtr, clsInfo.ClassAddress)))
                continue;

            var gcGuards = new List<Godot4MemoryGuard>(3);
            AddU64Guard(gcGuards, gcSlotAddr, gcRawVal);
            AddU64Guard(gcGuards, objPtr + (uint)layout.ObjectClassOffset, clsInfo.ClassAddress);
            if (cachedSlot != 0) AddU64Guard(gcGuards, cachedSlot, nativePtr);

            string memberTag = already == 0 ? "scene" : $"scene{already + 1}";
            int before = specs.Count;
            CollectSingletonInstanceFields(
                reader, layout, typeInfoTablePtr, clsInfo.ImageName, clsInfo.ClassName, clsInfo.Namespace, memberTag,
                clsInfo.TypeSlotAddress, clsInfo.StaticDataAddress, staticSlotAddr: 0, objPtr, clsInfo.ClassAddress,
                specs, maxCount,
                cachedPtrSlotAddr: cachedSlot, expectedCachedPtr: nativePtr,
                extraChainGuards: gcGuards, invCollector: invCollector);

            for (int k = before; k < specs.Count; k++)
            {
                if (specs[k].StaticSlotAddress == 0 && specs[k].GcHandleSlotAddress == 0)
                {
                    specs[k] = specs[k] with
                    {
                        GcHandleSlotAddress = gcSlotAddr,
                        GcHandleExpectedRaw = gcRawVal
                    };
                }
            }
            if (specs.Count > before)
                collectedObjects++;
        }

        return collectedObjects;
    }

    static void TryRecordGcHandleCandidate(
        BoundedReader reader,
        Il2CppLayout layout,
        Dictionary<ulong, Il2CppSceneClassCandidate> knownClasses,
        HashSet<(ulong Obj, ulong Klass)> visitedSingletons,
        HashSet<ulong> seenObjs,
        Dictionary<ulong, int> perClassLiveCount,
        List<(int Priority, ulong ObjPtr, Il2CppSceneClassCandidate Cls, ulong CachedSlot, ulong NativePtr, ulong GcSlotAddr, ulong GcRawVal)> discovered,
        ulong objPtr,
        ulong gcSlotAddr,
        ulong rawVal)
    {
        if (!BoundedReader.Pointer(objPtr) || !seenObjs.Add(objPtr))
            return;

        if (!TryReadU64(reader, objPtr + (uint)layout.ObjectClassOffset, out ulong objKlass)
            || !knownClasses.TryGetValue(objKlass, out var clsInfo))
            return;

        // Sanity-check Il2CppObject.monitor (+0x08): null or valid user pointer
        if (!TryReadU64(reader, objPtr + 8, out ulong monitorPtr)
            || (monitorPtr != 0 && !BoundedReader.Pointer(monitorPtr)))
            return;

        if (!TryCheckUnityObjectLiveness(reader, layout, objPtr, objKlass, out ulong cachedSlot, out ulong nativePtr))
            return;

        int liveCnt = perClassLiveCount.GetValueOrDefault(objKlass) + 1;
        perClassLiveCount[objKlass] = liveCnt;

        if (visitedSingletons.Contains((objPtr, objKlass)))
            return;

        int prio = ClassifyGcHandleScenePriority(clsInfo.ClassName, clsInfo.Namespace);
        if (prio < 0)
            return;

        if (liveCnt > 8)
        {
            // Bulk pool class (>8 live instances): only keep an instance if it carries an explicit true local-player bool flag!
            if (prio > 2 || liveCnt > 96 || !HasTrueLocalPlayerFlag(reader, layout, objPtr, objKlass, null))
                return;
            prio = 0;
        }

        discovered.Add((prio, objPtr, clsInfo, cachedSlot, nativePtr, gcSlotAddr, rawVal));
    }

    internal static bool IsLocalPlayerFlagFieldName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string low = EngineFieldNames.StripMemberPrefixes(name.Trim()).ToLowerInvariant();
        if (low.StartsWith('<') && low.IndexOf('>') is int end && end > 1)
            low = EngineFieldNames.StripMemberPrefixes(low[1..end]).ToLowerInvariant();
        return low is "islocal" or "isplayer" or "islocalplayer" or "ismainplayer"
            or "iscontrolledbyplayer" or "isplayercontrolled" or "isownedbyplayer" or "playercontrolled";
    }

    static bool HasTrueLocalPlayerFlag(
        BoundedReader reader,
        Il2CppLayout layout,
        ulong objPtr,
        ulong klassPtr,
        Dictionary<ulong, int>? offsetCache)
    {
        if (offsetCache != null && offsetCache.TryGetValue(klassPtr, out int cachedOff))
            return cachedOff > 0 && reader.Raw(objPtr + (uint)cachedOff, 1) is [1];

        int foundOff = -1;
        ulong cur = klassPtr;
        for (int depth = 0; depth < 3 && BoundedReader.Pointer(cur) && foundOff < 0; depth++)
        {
            if (TryReadFieldCount(reader, cur, layout, out int fc) && fc is > 0 and <= 256
                && TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fieldsPtr)
                && BoundedReader.Pointer(fieldsPtr))
            {
                for (int i = 0; i < fc; i++)
                {
                    ulong fPtr = fieldsPtr + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldTypeOffset, out ulong typePtr) || !BoundedReader.Pointer(typePtr))
                        continue;
                    if (!TryReadU16(reader, typePtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                        || (attrs & FieldAttrStatic) != 0)
                        continue;
                    if (!TryReadI8(reader, typePtr + (uint)layout.TypeKindOffset, out sbyte tk) || (byte)tk != MonoTypeBoolean)
                        continue;
                    string? fName = ReadCString(reader, TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fn) ? fn : 0, 64);
                    if (!IsLocalPlayerFlagFieldName(fName)) continue;
                    if (TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff) && fOff is >= 16 and < 4096)
                    {
                        foundOff = fOff;
                        break;
                    }
                }
            }
            if (layout.ClassParentOffset < 0 || !TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong parent)
                || parent == cur)
                break;
            cur = parent;
        }
        offsetCache?.TryAdd(klassPtr, foundOff);
        return foundOff > 0 && reader.Raw(objPtr + (uint)foundOff, 1) is [1];
    }

    internal static int ClassifyGcHandleScenePriority(string className, string ns)
    {
        string topo = InferUnityClassTopology(className);
        if (topo == "tool")
            return -1;
        string cLow = className.ToLowerInvariant();
        if (cLow.Contains("playerbot", StringComparison.Ordinal) || cLow.Contains("botagent", StringComparison.Ordinal)
            || cLow.Contains("remoteplayer", StringComparison.Ordinal) || cLow.Contains("enemy", StringComparison.Ordinal))
            return -1;
        bool isExplicitLocalPlayer = cLow.Contains("localplayer", StringComparison.Ordinal)
            || (cLow.EndsWith("local", StringComparison.Ordinal)
                && (cLow.Contains("player", StringComparison.Ordinal) || cLow.Contains("damage", StringComparison.Ordinal)
                    || cLow.Contains("inventory", StringComparison.Ordinal) || cLow.Contains("agent", StringComparison.Ordinal)));
        if (isExplicitLocalPlayer)
            return 0;
        if (GuidedDiscoveryHints.ScoreClassBoost(className) > 0)
            return 1;
        return topo switch
        {
            "player_core" => 1,
            "player_child" => 2,
            "scene_manager" => 3,
            _ => ScoreDiGameplayManagerClass(className, ns) > 0
                 || RuntimePriorGuide.Default.ScoreOwnerTopologyBoost("unity_il2cpp", className) >= 8 ? 3 : -1
        };
    }
}
