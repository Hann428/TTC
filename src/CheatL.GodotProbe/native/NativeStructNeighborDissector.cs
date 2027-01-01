// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using CheatL.Core;
using Iced.Intel;

namespace CheatL.GodotProbe;

internal sealed record DissectedStructField(
    int Offset,
    ulong Address,
    string TargetType,
    double Minimum,
    double Maximum,
    bool IntegerOnly,
    bool IsAnchor,
    bool IsCodeConfirmed,
    bool IsWriteSite,
    bool IsPairedMax,
    string Label,
    string FieldName,
    bool UseAbsoluteAddress = false,
    IReadOnlyList<Godot4MemoryGuard>? ExtraFieldGuards = null);

internal sealed record NativeStaticPointerChain(
    string ModuleName,
    ulong ModuleRva,
    int[] Offsets);

internal sealed record DissectedStructResult(
    ulong ObjectBase,
    int AnchorOffset,
    string BaseRegisterName,
    string? RttiClassName,
    ulong ExpectedVftable,
    ulong InstructionAddress,
    byte[] InstructionGuardBytes,
    string ModuleName,
    ulong ModuleRva,
    IReadOnlyList<DissectedStructField> Fields,
    NativeStaticPointerChain? StaticPointerChain = null,
    string? OpcodeRiskNote = null)
{
    public string DisplayClassName => !string.IsNullOrWhiteSpace(RttiClassName)
        ? RttiClassName
        : $"结构 0x{ObjectBase:X}";

    public string PlayerIdentity(long startTicks) =>
        FormattableString.Invariant($"{startTicks}:struct-dissect:0x{ObjectBase:X}");
}

/// <summary>
/// Cross-game generic x64 single-value -> write/access-instruction -> sibling struct auto-dissector.
/// Implements the #1 native trainer methodology (58.3% of real Cheat Tables): once a single scalar
/// address is observed being read or written by an instruction <c>[baseReg + disp]</c>, computes
/// <c>objectBase = targetAddr - disp</c>, disassembles the surrounding function via <c>Iced.Intel</c>
/// to discover every sibling <c>[baseReg + otherDisp]</c> offset with its exact machine type
/// (<c>Float32</c>/<c>Float64</c>/<c>Int32</c>/<c>Int64</c>/<c>Int16</c>/<c>Bool</c>), verifies
/// optional MSVC x64 RTTI vftable identity at <c>objectBase + 0</c>, and emits guarded live targets.
/// </summary>
internal static class NativeStructNeighborDissector
{
    const int MaxStructOffset = 0x1000;
    const int FunctionScanRadius = 192;
    const int MaxDissectedFields = 32;

    static bool IsValidUserAddress(ulong p) => p >= 0x10000UL && p < 0x0000800000000000UL;

    internal static DissectedStructResult? TryDissect(
        IMemorySource source,
        ulong observedDataAddress,
        CapturedWriteInstruction capturedAccess,
        string? anchorConcept = null,
        RuntimePriorGuide? priorGuide = null)
    {
        if (!IsValidUserAddress(observedDataAddress)
            || capturedAccess.OriginalBytes is not { Length: > 0 }
            || !IsValidUserAddress(capturedAccess.Address))
            return null;

        // 1. Decode the captured instruction to extract (BaseRegister, Displacement)
        var insnReader = new ByteArrayCodeReader(capturedAccess.OriginalBytes);
        var insnDecoder = Iced.Intel.Decoder.Create(64, insnReader, capturedAccess.Address);
        insnDecoder.Decode(out var anchorInsn);
        if (anchorInsn.IsInvalid)
            return null;
        if (!TryExtractStructMemOperand(anchorInsn, out var baseReg, out int anchorDisp))
            return null;

        if (anchorDisp < 0 || anchorDisp > MaxStructOffset)
            return null;
        if (observedDataAddress < (ulong)anchorDisp)
            return null;

        ulong objectBase = observedDataAddress - (ulong)anchorDisp;
        if (!IsValidUserAddress(objectBase) || (objectBase & 3UL) != 0)
            return null;

        // 2. Verify optional MSVC x64 RTTI vftable at objectBase + 0
        ulong expectedVftable = 0;
        string? rttiClassName = null;
        byte[] vptrBuf = new byte[8];
        if (source.Read(objectBase, vptrBuf, 8))
        {
            ulong candidateVptr = BinaryPrimitives.ReadUInt64LittleEndian(vptrBuf);
            if (TryResolveMsvcX64RttiClassName(source, candidateVptr, out string? resolvedName))
            {
                expectedVftable = candidateVptr;
                rttiClassName = resolvedName;
            }
        }

        // 3. Scan surrounding function code window with Iced.Intel to find all sibling [baseReg + disp] accesses
        var discoveredByOffset = new Dictionary<int, (string TargetType, bool IsCodeConfirmed, bool IsWrite)>();
        if (ClassifyInstructionScalarType(anchorInsn, out string anchorType, out bool anchorWrite))
        {
            discoveredByOffset[anchorDisp] = (anchorType, true, anchorWrite);
        }

        ScanFunctionSiblingOffsets(source, capturedAccess, baseReg, anchorDisp, discoveredByOffset);

        // 4. Enrich with immediate adjacent (Current, Max) vital pair if only one half was touched in this function
        TryAddAdjacentVitalPair(source, objectBase, anchorDisp, discoveredByOffset);

        // 5. Read live values, filter out pointers/NaNs/garbage, and build ordered field descriptors
        var guide = priorGuide ?? RuntimePriorGuide.Default;
        string? opcodeRiskNote = null;
        if (guide.DecisionIndexLoaded || guide.Ct31kLoaded)
        {
            string mnem = anchorInsn.Mnemonic.ToString().ToLowerInvariant();
            string opShape = anchorInsn.Op0Kind == OpKind.Memory ? "mem_reg" : "reg_mem";
            if (guide.QueryOpcodeRisk(mnem, opShape) is { } risk)
            {
                string zdTag = risk.ZeroDrainRate >= 0.25
                    ? FormattableString.Invariant($"，零消耗模式 {(int)Math.Round(risk.ZeroDrainRate * 100)}%")
                    : "";
                opcodeRiskNote = FormattableString.Invariant(
                    $"历史修改器参考({risk.DistinctGameCount}款)：共享函数风险 {(int)Math.Round(risk.SharedFuncRiskRate * 100)}%，阵营守卫率 {(int)Math.Round(risk.FactionGuardRate * 100)}%{zdTag}");
            }
        }
        string? effectiveAnchorConcept = !string.IsNullOrWhiteSpace(anchorConcept)
            ? anchorConcept
            : null;
        var fields = new List<DissectedStructField>(Math.Min(discoveredByOffset.Count, MaxDissectedFields));
        string classPrefix = !string.IsNullOrWhiteSpace(rttiClassName)
            ? SanitizeIdentifier(rttiClassName)
            : FormattableString.Invariant($"Struct_{objectBase:X}");

        foreach (var kv in discoveredByOffset
            .OrderByDescending(x => x.Key == anchorDisp)
            .ThenByDescending(x => x.Value.IsCodeConfirmed)
            .ThenBy(x => x.Key))
        {
            if (fields.Count >= MaxDissectedFields) break;
            int off = kv.Key;
            var (tType, codeConfirmed, isWrite) = kv.Value;
            if (expectedVftable != 0 && off < 8)
                continue; // Do not expose vftable pointer slot as editable scalar

            ulong addr = objectBase + (uint)off;
            if (!ReadAndValidateLiveScalar(source, addr, tType, isAnchor: off == anchorDisp, out string effectiveType))
                continue;

            var (min, max, intOnly) = ScalarBounds(effectiveType);
            bool isPairedMax = !codeConfirmed && off != anchorDisp;
            string offsetTag = FormattableString.Invariant($"0x{off:X}");
            string fieldName = $"dissect.{classPrefix}.off_{off:X}";
            RuntimePriorGuide.StructNeighborHint? neighborHint = off != anchorDisp && effectiveAnchorConcept != null
                ? guide.PredictNativeStructNeighbor(effectiveAnchorConcept, off - anchorDisp, effectiveType)
                : null;
            string label = off == anchorDisp
                ? $"已捕获目标 (+{offsetTag})"
                : neighborHint != null
                    ? FormattableString.Invariant($"推测：{neighborHint.ZhLabel} (+{offsetTag} · {(int)Math.Round(neighborHint.ConditionalProb * 100)}% 共现)")
                    : isPairedMax
                        ? $"推测：相邻上限候选 (+{offsetTag})"
                        : isWrite
                            ? $"同结构读写字段 (+{offsetTag})"
                            : $"同结构读取字段 (+{offsetTag})";

            fields.Add(new DissectedStructField(
                off, addr, effectiveType, min, max, intOnly,
                IsAnchor: off == anchorDisp,
                IsCodeConfirmed: codeConfirmed,
                IsWriteSite: isWrite,
                IsPairedMax: isPairedMax,
                Label: label,
                FieldName: fieldName));
        }

        if (fields.Count == 0)
            return null;

        var staticChain = TryTraceStaticPointerChain(source, objectBase);

        return new DissectedStructResult(
            objectBase,
            anchorDisp,
            baseReg.ToString(),
            rttiClassName,
            expectedVftable,
            capturedAccess.Address,
            capturedAccess.OriginalBytes.ToArray(),
            capturedAccess.ModuleName,
            capturedAccess.Rva,
            fields,
            staticChain,
            opcodeRiskNote);
    }

    internal static NativeStaticPointerChain? TryTraceStaticPointerChain(
        IMemorySource source,
        ulong objectBase,
        int maxScanBytes = 8 * 1024 * 1024,
        int maxElapsedMs = 150)
    {
        if (!IsValidUserAddress(objectBase) || source.Modules.Count == 0)
            return null;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        int scannedBytes = 0;
        var hop2Candidates = new List<(string ModName, ulong Rva, ulong HeapPtr)>(128);
        var seenHeapPtrs = new HashSet<ulong>();

        foreach (var mod in source.Modules)
        {
            if (scannedBytes >= maxScanBytes || sw.ElapsedMilliseconds >= maxElapsedMs)
                break;
            if (!IsValidUserAddress(mod.Address) || mod.Length < 0x1000)
                continue;
            if (IsSystemModuleForPointerTrace(mod.Name, mod.Path))
                continue;

            var dataSections = EnumerateWritablePeDataSections(source, mod);
            foreach (var (secVa, secLen) in dataSections)
            {
                if (scannedBytes >= maxScanBytes || sw.ElapsedMilliseconds >= maxElapsedMs)
                    break;
                int toRead = Math.Min(secLen, maxScanBytes - scannedBytes);
                if (toRead < 8) continue;

                byte[] buf = new byte[toRead];
                if (!source.Read(secVa, buf, toRead))
                    continue;
                scannedBytes += toRead;

                int aligned = toRead & ~7;
                for (int off = 0; off < aligned; off += 8)
                {
                    ulong val = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off, 8));
                    if (val == objectBase)
                    {
                        ulong rva = (secVa + (ulong)off) - mod.Address;
                        return new NativeStaticPointerChain(mod.Name, rva, []);
                    }
                    if (IsValidUserAddress(val) && (val & 7UL) == 0 && hop2Candidates.Count < 256 && seenHeapPtrs.Add(val))
                    {
                        bool insideModule = false;
                        foreach (var m in source.Modules)
                        {
                            if (val >= m.Address && val < m.Address + (ulong)m.Length) { insideModule = true; break; }
                        }
                        if (!insideModule)
                            hop2Candidates.Add((mod.Name, (secVa + (ulong)off) - mod.Address, val));
                    }
                }
            }
        }

        // Bounded 2-hop check: [modBase + rva] -> [heapObj + off1] == objectBase
        byte[] hopBuf = new byte[0x180];
        foreach (var (modName, rva, heapPtr) in hop2Candidates)
        {
            if (sw.ElapsedMilliseconds >= maxElapsedMs)
                break;
            if (!source.Read(heapPtr, hopBuf, hopBuf.Length))
                continue;
            for (int off1 = 0; off1 < hopBuf.Length; off1 += 8)
            {
                if (BinaryPrimitives.ReadUInt64LittleEndian(hopBuf.AsSpan(off1, 8)) == objectBase)
                    return new NativeStaticPointerChain(modName, rva, [off1]);
            }
        }
        return null;
    }

    internal static bool TryResolvePointerChain(
        IMemorySource source,
        BoundedReader reader,
        NativeStaticPointerChain chain,
        out ulong resolvedBase,
        out List<Godot4MemoryGuard> chainGuards)
    {
        resolvedBase = 0;
        chainGuards = new List<Godot4MemoryGuard>(chain.Offsets.Length + 1);
        var mod = source.Modules.FirstOrDefault(m => string.Equals(m.Name, chain.ModuleName, StringComparison.OrdinalIgnoreCase));
        if (mod == null || !IsValidUserAddress(mod.Address) || chain.ModuleRva + 8 > (ulong)mod.Length)
            return false;

        ulong slot = mod.Address + chain.ModuleRva;
        byte[]? curRaw = reader.Raw(slot, 8);
        if (curRaw == null) return false;
        ulong cur = BinaryPrimitives.ReadUInt64LittleEndian(curRaw);
        if (!IsValidUserAddress(cur)) return false;
        chainGuards.Add(new Godot4MemoryGuard(slot, curRaw));

        foreach (int off in chain.Offsets)
        {
            if (off < 0 || off > 0x4000) return false;
            ulong nextSlot = cur + (uint)off;
            byte[]? nextRaw = reader.Raw(nextSlot, 8);
            if (nextRaw == null) return false;
            cur = BinaryPrimitives.ReadUInt64LittleEndian(nextRaw);
            if (!IsValidUserAddress(cur)) return false;
            chainGuards.Add(new Godot4MemoryGuard(nextSlot, nextRaw));
        }

        resolvedBase = cur;
        return true;
    }

    static bool IsSystemModuleForPointerTrace(string name, string? path)
    {
        if (!string.IsNullOrWhiteSpace(path)
            && (path.Contains(@"\Windows\System32\", StringComparison.OrdinalIgnoreCase)
                || path.Contains(@"\Windows\SysWOW64\", StringComparison.OrdinalIgnoreCase)
                || path.Contains(@"\Windows\WinSxS\", StringComparison.OrdinalIgnoreCase)))
            return true;
        string low = name.ToLowerInvariant();
        return low is "ntdll.dll" or "kernel32.dll" or "kernelbase.dll" or "user32.dll"
            or "gdi32.dll" or "advapi32.dll" or "ucrtbase.dll" or "msvcrt.dll"
            or "vcruntime140.dll" or "msvcp140.dll" or "ole32.dll" or "shell32.dll"
            or "d3d11.dll" or "d3d12.dll" or "dxgi.dll" or "opengl32.dll" or "vulkan-1.dll";
    }

    static List<(ulong Va, int Length)> EnumerateWritablePeDataSections(IMemorySource source, ModuleInfo mod)
    {
        var result = new List<(ulong, int)>(4);
        byte[] hdr = new byte[0x1000];
        if (!source.Read(mod.Address, hdr, hdr.Length))
            return result;
        if (hdr[0] != (byte)'M' || hdr[1] != (byte)'Z')
            return result;
        int peOff = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(0x3C, 4));
        if (peOff <= 0 || peOff + 24 >= hdr.Length)
            return result;
        if (BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(peOff, 4)) != 0x00004550u)
            return result;
        ushort numSections = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(peOff + 6, 2));
        ushort optSize = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(peOff + 20, 2));
        int secOff = peOff + 24 + optSize;
        if (numSections == 0 || numSections > 64 || secOff + numSections * 40 > hdr.Length)
            return result;

        for (int i = 0; i < numSections; i++)
        {
            int s = secOff + i * 40;
            uint vSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(s + 8, 4));
            uint vAddr = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(s + 12, 4));
            uint rSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(s + 16, 4));
            uint chars = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(s + 36, 4));
            bool isWritable = (chars & 0x80000000u) != 0;
            bool isCode = (chars & 0x00000020u) != 0;
            if (!isWritable || isCode) continue;
            uint len = Math.Min(Math.Max(vSize, rSize), 4 * 1024 * 1024u);
            if (len < 8 || (ulong)vAddr + len > (ulong)mod.Length) continue;
            result.Add((mod.Address + vAddr, (int)len));
        }
        return result;
    }

    internal static IReadOnlyList<Godot4TrialTarget> ReadCurrentTargets(
        IMemorySource source,
        BoundedReader reader,
        DissectedStructResult dissected,
        long startTicks,
        bool canEdit)
    {
        var baseGuards = new List<Godot4MemoryGuard>(2);
        // Verify code guard when dissected from a captured instruction address
        if (dissected.InstructionAddress != 0 && dissected.InstructionGuardBytes.Length > 0)
        {
            byte[]? liveCode = reader.Raw(dissected.InstructionAddress, dissected.InstructionGuardBytes.Length);
            if (liveCode == null || !liveCode.AsSpan().SequenceEqual(dissected.InstructionGuardBytes))
                return [];
            baseGuards.Add(new(dissected.InstructionAddress, dissected.InstructionGuardBytes));
        }

        ulong effectiveBase = dissected.ObjectBase;

        // Verify vftable guard when RTTI class identity was proven; if old heap instance was freed/reloaded,
        // attempt seamless re-resolution through any verified static .data pointer chain.
        if (dissected.ExpectedVftable != 0)
        {
            byte[]? liveVptr = reader.Raw(effectiveBase, 8);
            if (liveVptr == null || BinaryPrimitives.ReadUInt64LittleEndian(liveVptr) != dissected.ExpectedVftable)
            {
                if (dissected.StaticPointerChain is { } chain
                    && TryResolvePointerChain(source, reader, chain, out ulong rebased, out var chainGuards)
                    && rebased != effectiveBase)
                {
                    byte[]? rebasedVptr = reader.Raw(rebased, 8);
                    if (rebasedVptr != null && BinaryPrimitives.ReadUInt64LittleEndian(rebasedVptr) == dissected.ExpectedVftable)
                    {
                        effectiveBase = rebased;
                        baseGuards.AddRange(chainGuards);
                        liveVptr = rebasedVptr;
                    }
                    else
                    {
                        return [];
                    }
                }
                else
                {
                    return [];
                }
            }
            baseGuards.Add(new Godot4MemoryGuard(effectiveBase, liveVptr));
        }
        else if (dissected.StaticPointerChain is { } podChain
            && TryResolvePointerChain(source, reader, podChain, out ulong podRebased, out var podChainGuards))
        {
            effectiveBase = podRebased;
            baseGuards.AddRange(podChainGuards);
        }

        string identity = dissected.PlayerIdentity(startTicks);
        var targets = new List<Godot4TrialTarget>(dissected.Fields.Count);
        foreach (var f in dissected.Fields)
        {
            ulong fieldAddr = f.UseAbsoluteAddress ? f.Address : effectiveBase + (uint)f.Offset;
            IReadOnlyList<Godot4MemoryGuard> fieldGuards = baseGuards;
            if (f.ExtraFieldGuards is { Count: > 0 } extra)
            {
                bool guardOk = true;
                foreach (var g in extra)
                {
                    byte[]? liveGuard = reader.Raw(g.Address, g.Bytes.Length);
                    if (liveGuard == null || !liveGuard.AsSpan().SequenceEqual(g.Bytes))
                    {
                        guardOk = false;
                        break;
                    }
                }
                if (!guardOk) continue;
                var combined = new List<Godot4MemoryGuard>(baseGuards.Count + extra.Count);
                combined.AddRange(baseGuards);
                combined.AddRange(extra);
                fieldGuards = combined;
            }
            int size = ScalarByteSize(f.TargetType);
            byte[]? raw = reader.Raw(fieldAddr, size);
            if (raw == null || raw.Length != size) continue;
            if (!TryFormatLiveScalar(f.TargetType, raw, out string formatted)) continue;

            string chainTag = dissected.StaticPointerChain is { } sc
                ? $" · 静态链 {sc.ModuleName}+0x{sc.ModuleRva:X}{(sc.Offsets.Length > 0 ? $"->+0x{sc.Offsets[0]:X}" : "")}"
                : "";
            string riskTag = !string.IsNullOrWhiteSpace(dissected.OpcodeRiskNote)
                ? $" · {dissected.OpcodeRiskNote}"
                : "";
            bool fromCodeInsn = dissected.InstructionAddress != 0;
            string note = !fromCodeInsn
                ? $"{dissected.ModuleName} (+0x{f.Offset:X}) · 基址 0x{effectiveBase:X}{chainTag}{riskTag}"
                : f.IsAnchor
                    ? $"由 {dissected.ModuleName}+0x{dissected.ModuleRva:X} ([{dissected.BaseRegisterName}+0x{f.Offset:X}]) 捕获定位 · 基址 0x{effectiveBase:X}{chainTag}{riskTag}"
                    : f.IsCodeConfirmed
                        ? $"同函数代码剖析 [{dissected.BaseRegisterName}+0x{f.Offset:X}]（{dissected.DisplayClassName}{chainTag}{riskTag}）"
                        : $"相邻同类型成对候选 (+0x{f.Offset:X}，{dissected.DisplayClassName}{chainTag})";

            int rank = f.IsAnchor ? 12 : f.IsCodeConfirmed ? 10 : 8;
            var attr = new EngineAttribute(
                f.FieldName,
                formatted,
                f.TargetType,
                Label: f.Label,
                Note: note,
                CanTrialWrite: canEdit,
                SourceName: $"{dissected.DisplayClassName}+0x{f.Offset:X}",
                Group: f.IsAnchor ? "核心状态" : "主要",
                ReferenceObjectId: FormattableString.Invariant($"0x{effectiveBase:X}"),
                EditScope: canEdit ? "结构剖析成员" : "",
                EvidenceRank: rank,
                WriteUnavailableReason: "",
                CanLock: canEdit)
            {
                ShowInQuickPanel = true,
                LiveLockTarget = canEdit && f.TargetType != "Bool",
                Structure = new(SanitizeIdentifier(dissected.DisplayClassName).ToLowerInvariant(), "player_core", "runtime", false, false)
            };

            string fp = FormattableString.Invariant($"native:dissect:{effectiveBase:X}:{f.Offset:X}:{f.TargetType}");
            var storage = new Godot4Storage(fieldAddr, raw, attr, ContextGuards: fieldGuards);
            var trial = new Godot4TrialTarget(identity, fp, storage, f.Minimum, f.Maximum, f.IntegerOnly);
            targets.Add(trial with
            {
                Storage = storage with
                {
                    Field = attr with { StorageBinding = canEdit ? Godot4Trial.StorageBinding(trial) : null }
                }
            });
        }
        return targets;
    }

    static bool TryExtractStructMemOperand(Instruction insn, out Register baseReg, out int disp)
    {
        baseReg = Register.None;
        disp = 0;
        bool hasMem = false;
        for (int i = 0; i < insn.OpCount; i++)
        {
            if (insn.GetOpKind(i) == OpKind.Memory)
            {
                hasMem = true;
                break;
            }
        }
        if (!hasMem) return false;
        Register b = insn.MemoryBase;
        if (b == Register.None || b is Register.RIP or Register.EIP or Register.RSP or Register.ESP or Register.RBP or Register.EBP)
            return false;
        if (insn.MemoryIndex != Register.None)
            return false;
        long d = unchecked((long)insn.MemoryDisplacement64);
        if (d < 0 || d > MaxStructOffset)
            return false;
        baseReg = Canonical64Reg(b);
        disp = (int)d;
        return baseReg != Register.None;
    }

    static void ScanFunctionSiblingOffsets(
        IMemorySource source,
        CapturedWriteInstruction captured,
        Register anchorBaseReg,
        int anchorDisp,
        Dictionary<int, (string TargetType, bool IsCodeConfirmed, bool IsWrite)> outFields)
    {
        ulong anchorAddr = captured.Address;
        ulong startVa = anchorAddr > (ulong)FunctionScanRadius ? anchorAddr - (ulong)FunctionScanRadius : anchorAddr;
        int totalLen = FunctionScanRadius + captured.OriginalBytes.Length + FunctionScanRadius;
        byte[] code = new byte[totalLen];
        if (!source.Read(startVa, code, totalLen))
        {
            // Fallback to post-anchor forward slice only
            startVa = anchorAddr;
            totalLen = Math.Min(FunctionScanRadius, 256);
            code = new byte[totalLen];
            if (!source.Read(startVa, code, totalLen))
                return;
        }

        // Decode forward from a synchronized instruction boundary:
        // First scan backward for `CC CC` (int3 padding) so we start inside the same function.
        int anchorRel = (int)(anchorAddr - startVa);
        int funcStartRel = 0;
        for (int i = anchorRel - 2; i >= 0; i--)
        {
            if (code[i] == 0xCC && code[i + 1] == 0xCC)
            {
                funcStartRel = i + 2;
                break;
            }
        }

        // Collect decoded instruction streams from funcStartRel (and also direct anchorRel if misaligned)
        var insns = DecodeCleanWindow(code, startVa, funcStartRel, anchorAddr);
        if (insns.Count == 0 || !insns.Any(x => x.IP == anchorAddr))
            insns = DecodeCleanWindow(code, startVa, anchorRel, anchorAddr);

        // Track 1-hop register aliases (e.g. `mov rbx, rcx` where anchorBaseReg is rbx or rcx)
        var aliases = new HashSet<Register> { anchorBaseReg };
        int anchorIdx = insns.FindIndex(x => x.IP == anchorAddr);
        if (anchorIdx < 0) anchorIdx = 0;

        // Backward alias discovery (before anchor): if `mov anchorBaseReg, srcReg`, then srcReg held the same object base
        for (int i = anchorIdx - 1; i >= 0; i--)
        {
            var ins = insns[i];
            if (ins.Mnemonic == Mnemonic.Mov && ins.Op0Kind == OpKind.Register && ins.Op1Kind == OpKind.Register)
            {
                var dst = Canonical64Reg(ins.Op0Register);
                var src = Canonical64Reg(ins.Op1Register);
                if (dst != Register.None && src != Register.None && aliases.Contains(dst))
                    aliases.Add(src);
            }
            else if (ins.FlowControl == FlowControl.Return || ins.Mnemonic == Mnemonic.Int3)
            {
                break;
            }
        }

        // Forward alias discovery & sibling extraction across the function body
        var activeAliases = new HashSet<Register>(aliases);
        int scanStart = Math.Max(0, anchorIdx - 48);
        int scanEnd = Math.Min(insns.Count, anchorIdx + 64);
        for (int i = scanStart; i < scanEnd; i++)
        {
            var ins = insns[i];
            if (i > anchorIdx && (ins.FlowControl == FlowControl.Return || ins.Mnemonic == Mnemonic.Int3))
                break;

            if (ins.Mnemonic == Mnemonic.Mov && ins.Op0Kind == OpKind.Register && ins.Op1Kind == OpKind.Register)
            {
                var dst = Canonical64Reg(ins.Op0Register);
                var src = Canonical64Reg(ins.Op1Register);
                if (dst != Register.None && src != Register.None)
                {
                    if (activeAliases.Contains(src))
                        activeAliases.Add(dst);
                    else if (i > anchorIdx)
                        activeAliases.Remove(dst);
                }
                continue;
            }

            if (TryExtractStructMemOperand(ins, out var mBase, out int mDisp)
                && activeAliases.Contains(mBase)
                && ClassifyInstructionScalarType(ins, out string sType, out bool isWrite))
            {
                if (!outFields.TryGetValue(mDisp, out var prev)
                    || (isWrite && !prev.IsWrite)
                    || (prev.TargetType == "Int32" && sType is "Float32" or "Float64"))
                {
                    outFields[mDisp] = (sType, true, isWrite);
                }
            }
            else if (i > anchorIdx && ins.OpCount > 0 && ins.Op0Kind == OpKind.Register
                && ins.Mnemonic is Mnemonic.Mov or Mnemonic.Lea or Mnemonic.Pop or Mnemonic.Xor)
            {
                // Base register clobbered after anchor
                var clobbered = Canonical64Reg(ins.Op0Register);
                if (clobbered != Register.None)
                    activeAliases.Remove(clobbered);
            }
        }
    }

    static List<Instruction> DecodeCleanWindow(byte[] code, ulong baseVa, int startRel, ulong anchorAddr)
    {
        var list = new List<Instruction>(96);
        if (startRel < 0 || startRel >= code.Length) return list;
        var slice = code[startRel..];
        var reader = new ByteArrayCodeReader(slice);
        var decoder = Iced.Intel.Decoder.Create(64, reader, baseVa + (ulong)startRel);
        int count = 0;
        while (reader.CanReadByte && count < 160)
        {
            decoder.Decode(out var insn);
            if (insn.IsInvalid) break;
            list.Add(insn);
            count++;
            if (insn.IP > anchorAddr && insn.Mnemonic == Mnemonic.Int3)
                break;
        }
        return list;
    }

    static bool ClassifyInstructionScalarType(Instruction insn, out string targetType, out bool isWrite)
    {
        targetType = "";
        isWrite = insn.OpCount > 0 && insn.Op0Kind == OpKind.Memory
            && insn.Mnemonic is not (Mnemonic.Cmp or Mnemonic.Test or Mnemonic.Comiss or Mnemonic.Ucomiss or Mnemonic.Comisd or Mnemonic.Ucomisd);

        // Skip LEA (address calculation, not scalar dereference) and CALL/JMP indirect
        if (insn.Mnemonic is Mnemonic.Lea or Mnemonic.Call or Mnemonic.Jmp or Mnemonic.Prefetcht0 or Mnemonic.Prefetcht1)
            return false;

        switch (insn.Mnemonic)
        {
            case Mnemonic.Movss or Mnemonic.Addss or Mnemonic.Subss or Mnemonic.Mulss or Mnemonic.Divss
                or Mnemonic.Minss or Mnemonic.Maxss or Mnemonic.Comiss or Mnemonic.Ucomiss
                or Mnemonic.Cvtss2sd or Mnemonic.Cvttss2si or Mnemonic.Cvtss2si or Mnemonic.Sqrtss
                or Mnemonic.Vmovss or Mnemonic.Vaddss or Mnemonic.Vsubss or Mnemonic.Vmulss or Mnemonic.Vdivss
                or Mnemonic.Vminss or Mnemonic.Vmaxss or Mnemonic.Vcomiss or Mnemonic.Vucomiss:
                targetType = "Float32";
                return true;

            case Mnemonic.Movsd or Mnemonic.Addsd or Mnemonic.Subsd or Mnemonic.Mulsd or Mnemonic.Divsd
                or Mnemonic.Minsd or Mnemonic.Maxsd or Mnemonic.Comisd or Mnemonic.Ucomisd
                or Mnemonic.Cvtsd2ss or Mnemonic.Cvttsd2si or Mnemonic.Cvtsd2si or Mnemonic.Sqrtsd
                or Mnemonic.Vmovsd or Mnemonic.Vaddsd or Mnemonic.Vsubsd or Mnemonic.Vmulsd or Mnemonic.Vdivsd
                or Mnemonic.Vminsd or Mnemonic.Vmaxsd or Mnemonic.Vcomisd or Mnemonic.Vucomisd:
                targetType = "Float64";
                return true;
        }

        switch (insn.MemorySize)
        {
            case MemorySize.UInt8 or MemorySize.Int8:
                targetType = "Bool";
                return true;
            case MemorySize.UInt16 or MemorySize.Int16:
                targetType = "Int16";
                return true;
            case MemorySize.UInt32 or MemorySize.Int32:
                targetType = "Int32";
                return true;
            case MemorySize.UInt64 or MemorySize.Int64:
                targetType = "Int64";
                return true;
            case MemorySize.Float32:
                targetType = "Float32";
                return true;
            case MemorySize.Float64:
                targetType = "Float64";
                return true;
            default:
                return false;
        }
    }

    static void TryAddAdjacentVitalPair(
        IMemorySource source,
        ulong objectBase,
        int anchorDisp,
        Dictionary<int, (string TargetType, bool IsCodeConfirmed, bool IsWrite)> fields)
    {
        if (!fields.TryGetValue(anchorDisp, out var anchorInfo)) return;
        int stride = anchorInfo.TargetType switch
        {
            "Float32" or "Int32" => 4,
            "Float64" or "Int64" => 8,
            _ => 0
        };
        if (stride == 0) return;
        if (!TryReadNumericDouble(source, objectBase + (uint)anchorDisp, anchorInfo.TargetType, out double anchorVal))
            return;
        if (anchorVal <= 0 || anchorVal > 1e7) return;

        // Check +stride (classic Current, Max pair)
        int nextOff = anchorDisp + stride;
        if (nextOff <= MaxStructOffset && !fields.ContainsKey(nextOff)
            && TryReadNumericDouble(source, objectBase + (uint)nextOff, anchorInfo.TargetType, out double nextVal)
            && nextVal >= anchorVal && nextVal <= Math.Max(anchorVal * 20.0, 1000.0) && nextVal <= 1e7)
        {
            fields[nextOff] = (anchorInfo.TargetType, false, false);
        }
    }

    internal static bool ReadAndValidateLiveScalar(IMemorySource source, ulong addr, string rawType, bool isAnchor, out string effectiveType)
    {
        effectiveType = rawType;
        int size = ScalarByteSize(rawType);
        byte[] buf = new byte[size];
        if (!source.Read(addr, buf, size)) return false;

        switch (rawType)
        {
            case "Bool":
                if (buf[0] <= 1) return true;
                if (isAnchor) { effectiveType = "Byte"; return true; }
                return false; // Non-boolean byte noise unless it's the user's anchor
            case "Int16":
                return true;
            case "Int32":
                int i32 = BinaryPrimitives.ReadInt32LittleEndian(buf);
                return isAnchor || Math.Abs((long)i32) <= 1_000_000_000L;
            case "Int64":
                long i64 = BinaryPrimitives.ReadInt64LittleEndian(buf);
                // Reject live pointers (64-bit heap/code addresses) unless anchor
                if (!isAnchor && (ulong)i64 >= 0x0000010000000000UL && (ulong)i64 <= 0x00007FFFFFFFFFFFUL)
                    return false;
                return isAnchor || Math.Abs(i64) <= 1_000_000_000_000L;
            case "Float32":
                float f = BinaryPrimitives.ReadSingleLittleEndian(buf);
                return float.IsFinite(f) && (isAnchor || MathF.Abs(f) <= 1e9f);
            case "Float64":
                double d = BinaryPrimitives.ReadDoubleLittleEndian(buf);
                return double.IsFinite(d) && (isAnchor || Math.Abs(d) <= 1e12d);
            default:
                return false;
        }
    }

    static bool TryReadNumericDouble(IMemorySource source, ulong addr, string targetType, out double value)
    {
        value = 0;
        int size = ScalarByteSize(targetType);
        byte[] buf = new byte[size];
        if (!source.Read(addr, buf, size)) return false;
        switch (targetType)
        {
            case "Int32": value = BinaryPrimitives.ReadInt32LittleEndian(buf); return true;
            case "Int64": value = BinaryPrimitives.ReadInt64LittleEndian(buf); return true;
            case "Float32":
                float f = BinaryPrimitives.ReadSingleLittleEndian(buf);
                if (!float.IsFinite(f)) return false;
                value = f; return true;
            case "Float64":
                double d = BinaryPrimitives.ReadDoubleLittleEndian(buf);
                if (!double.IsFinite(d)) return false;
                value = d; return true;
            default: return false;
        }
    }

    static bool TryFormatLiveScalar(string targetType, byte[] raw, out string formatted)
    {
        formatted = "";
        switch (targetType)
        {
            case "Bool":
                if (raw[0] > 1) return false;
                formatted = raw[0] == 1 ? "true" : "false";
                return true;
            case "Byte":
                formatted = raw[0].ToString(CultureInfo.InvariantCulture);
                return true;
            case "SByte":
                formatted = unchecked((sbyte)raw[0]).ToString(CultureInfo.InvariantCulture);
                return true;
            case "Int16":
                formatted = BinaryPrimitives.ReadInt16LittleEndian(raw).ToString(CultureInfo.InvariantCulture);
                return true;
            case "UInt16":
                formatted = BinaryPrimitives.ReadUInt16LittleEndian(raw).ToString(CultureInfo.InvariantCulture);
                return true;
            case "Int32":
                formatted = BinaryPrimitives.ReadInt32LittleEndian(raw).ToString(CultureInfo.InvariantCulture);
                return true;
            case "UInt32":
                formatted = BinaryPrimitives.ReadUInt32LittleEndian(raw).ToString(CultureInfo.InvariantCulture);
                return true;
            case "Int64":
                formatted = BinaryPrimitives.ReadInt64LittleEndian(raw).ToString(CultureInfo.InvariantCulture);
                return true;
            case "UInt64":
                formatted = BinaryPrimitives.ReadUInt64LittleEndian(raw).ToString(CultureInfo.InvariantCulture);
                return true;
            case "Float32":
                float f = BinaryPrimitives.ReadSingleLittleEndian(raw);
                if (!float.IsFinite(f)) return false;
                formatted = f.ToString("G7", CultureInfo.InvariantCulture);
                return true;
            case "Float64":
                double d = BinaryPrimitives.ReadDoubleLittleEndian(raw);
                if (!double.IsFinite(d)) return false;
                formatted = d.ToString("G12", CultureInfo.InvariantCulture);
                return true;
            default:
                return false;
        }
    }

    internal static int ScalarByteSize(string targetType) => targetType switch
    {
        "Bool" or "Byte" or "SByte" => 1,
        "Int16" or "UInt16" => 2,
        "Int32" or "UInt32" or "Float32" => 4,
        "Int64" or "UInt64" or "Float64" => 8,
        _ => 4
    };

    internal static (double Min, double Max, bool IntOnly) ScalarBounds(string targetType) => targetType switch
    {
        "Bool" => (0, 1, true),
        "Byte" => (0, byte.MaxValue, true),
        "SByte" => (sbyte.MinValue, sbyte.MaxValue, true),
        "Int16" => (short.MinValue, short.MaxValue, true),
        "UInt16" => (0, ushort.MaxValue, true),
        "Int32" => (-1_000_000_000d, 1_000_000_000d, true),
        "UInt32" => (0, 2_000_000_000d, true),
        "Int64" => (-1_000_000_000_000d, 1_000_000_000_000d, true),
        "UInt64" => (0, 1_000_000_000_000d, true),
        "Float32" => (-1e9d, 1e9d, false),
        "Float64" => (-1e12d, 1e12d, false),
        _ => (-1_000_000_000d, 1_000_000_000d, true)
    };

    static Register Canonical64Reg(Register r) => r switch
    {
        Register.RAX or Register.EAX or Register.AX or Register.AL => Register.RAX,
        Register.RBX or Register.EBX or Register.BX or Register.BL => Register.RBX,
        Register.RCX or Register.ECX or Register.CX or Register.CL => Register.RCX,
        Register.RDX or Register.EDX or Register.DX or Register.DL => Register.RDX,
        Register.RSI or Register.ESI or Register.SI or Register.SIL => Register.RSI,
        Register.RDI or Register.EDI or Register.DI or Register.DIL => Register.RDI,
        Register.R8 or Register.R8D or Register.R8W or Register.R8L => Register.R8,
        Register.R9 or Register.R9D or Register.R9W or Register.R9L => Register.R9,
        Register.R10 or Register.R10D or Register.R10W or Register.R10L => Register.R10,
        Register.R11 or Register.R11D or Register.R11W or Register.R11L => Register.R11,
        Register.R12 or Register.R12D or Register.R12W or Register.R12L => Register.R12,
        Register.R13 or Register.R13D or Register.R13W or Register.R13L => Register.R13,
        Register.R14 or Register.R14D or Register.R14W or Register.R14L => Register.R14,
        Register.R15 or Register.R15D or Register.R15W or Register.R15L => Register.R15,
        _ => Register.None
    };

    /// <summary>
    /// Standard MSVC x64 RTTI CompleteObjectLocator resolution from a candidate vftable VA:
    /// <c>col = *(vftable - 8)</c>; verifies <c>col.signature == 1</c> and <c>col.pSelf == col - modBase</c>,
    /// then reads <c>TypeDescriptor.name</c> (<c>.?AVClassName@@</c>) and returns the clean class name.
    /// </summary>
    internal static bool TryResolveMsvcX64RttiClassName(IMemorySource source, ulong vftableVa, out string? className)
    {
        className = null;
        if (!BoundedReader.Pointer(vftableVa) || vftableVa < 0x10008UL) return false;

        ModuleInfo? owner = null;
        foreach (var m in source.Modules)
        {
            if (m.Length > 0 && vftableVa >= m.Address + 8 && vftableVa < m.Address + (ulong)m.Length)
            {
                owner = m;
                break;
            }
        }
        if (owner == null) return false;

        byte[] colPtrBuf = new byte[8];
        if (!source.Read(vftableVa - 8, colPtrBuf, 8)) return false;
        ulong colVa = BinaryPrimitives.ReadUInt64LittleEndian(colPtrBuf);
        if (colVa < owner.Address || colVa + 24 > owner.Address + (ulong)owner.Length)
            return false;

        byte[] colBuf = new byte[24];
        if (!source.Read(colVa, colBuf, 24)) return false;
        uint signature = BinaryPrimitives.ReadUInt32LittleEndian(colBuf.AsSpan(0, 4));
        uint typeDescRva = BinaryPrimitives.ReadUInt32LittleEndian(colBuf.AsSpan(12, 4));
        uint selfRva = BinaryPrimitives.ReadUInt32LittleEndian(colBuf.AsSpan(20, 4));
        if (signature != 1u || owner.Address + selfRva != colVa)
            return false;

        ulong tdVa = owner.Address + typeDescRva;
        if (tdVa + 24 > owner.Address + (ulong)owner.Length) return false;

        byte[] nameBuf = new byte[128];
        if (!source.Read(tdVa + 16, nameBuf, nameBuf.Length)) return false;
        int nul = Array.IndexOf(nameBuf, (byte)0);
        if (nul < 6) return false;
        string mangled = Encoding.ASCII.GetString(nameBuf, 0, nul);
        if (!mangled.StartsWith(".?AV", StringComparison.Ordinal) && !mangled.StartsWith(".?AU", StringComparison.Ordinal))
            return false;

        string body = mangled[4..];
        int end = body.IndexOf("@@", StringComparison.Ordinal);
        if (end > 0) body = body[..end];
        var parts = body.Split('@', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        Array.Reverse(parts);
        className = string.Join("::", parts);
        return !string.IsNullOrWhiteSpace(className);
    }

    internal static string SanitizeIdentifier(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            if (char.IsAsciiLetterOrDigit(c) || c == '_') sb.Append(c);
            else if (c == ':') sb.Append('_');
        }
        return sb.Length > 0 ? sb.ToString() : "Struct";
    }
}
