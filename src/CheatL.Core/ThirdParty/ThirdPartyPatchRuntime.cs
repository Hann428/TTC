using System.Runtime.InteropServices;

namespace CheatL.Core.ThirdParty;

/// <summary>
/// Live execution runtime for imported third-party entries (.CT AA scripts, static AOB patches, and pointer chains).
/// Performs fast SIMD AOB scans, enforces unique-hit fail-closed verification, allocates ±2 GiB code caves,
/// and guarantees 100% lossless byte restoration on Disable / RestoreAll / Dispose.
/// </summary>
public sealed class ThirdPartyPatchRuntime : IDisposable
{
    const uint PROCESS_VM_OPERATION = 0x0008;
    const uint PROCESS_VM_READ = 0x0010;
    const uint PROCESS_VM_WRITE = 0x0020;
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    const uint MEM_COMMIT = 0x1000;
    const uint MEM_RESERVE = 0x2000;
    const uint MEM_RELEASE = 0x8000;
    const uint PAGE_EXECUTE_READWRITE = 0x40;

    readonly object opGate = new();

    sealed record AppliedSite(
        ulong TargetAddress,
        byte[] OriginalBytes,
        ulong CaveAddress,
        string Disassembly,
        string ModuleName,
        ulong Rva,
        uint CaveSize = 4096u,
        int CaveCodeLength = 0,
        IReadOnlyList<(int Offset, int Length)>? HelperRanges = null);

    sealed record ActivePatch(
        string EntryId,
        string Name,
        IReadOnlyList<AppliedSite> Sites)
    {
        public ulong TargetAddress => Sites.Count > 0 ? Sites[0].TargetAddress : 0;
        public ulong CaveAddress => Sites.Count > 0 ? Sites[0].CaveAddress : 0;
        public string Disassembly => Sites.Count > 0 ? Sites[0].Disassembly : "";
    }

    sealed record DeployedNamedCave(
        string CaveName,
        AppliedSite Site);

    sealed record ActiveCaveSlot(
        string EntryId,
        string Name,
        string OwnerCaveName,
        int SlotOffset,
        NumberKind ValueKind,
        string LastWrittenValue);

    public sealed record ResolvedExportVariant(
        bool IsCodeCave,
        string AobPattern,
        int PatchOffset,
        string PatchHex,
        string CaveHex,
        int CaveReturnRelOffset);

    readonly object gate = new();
    readonly Dictionary<string, ActivePatch> activePatches = new(StringComparer.Ordinal);
    readonly Dictionary<string, DeployedNamedCave> deployedNamedCaves = new(StringComparer.OrdinalIgnoreCase);
    readonly List<string> deployedNamedCaveOrder = [];
    readonly Dictionary<string, ActiveCaveSlot> activeCaveSlots = new(StringComparer.Ordinal);
    int boundProcessId;
    long boundStartTicks;

    public int ActiveCount { get { lock (gate) return activePatches.Count + activeCaveSlots.Count; } }

    public int DeployedCaveCount { get { lock (gate) return deployedNamedCaves.Count; } }

    public IReadOnlyList<string> ActiveEntryIds
    {
        get { lock (gate) return activePatches.Keys.Concat(activeCaveSlots.Keys).ToArray(); }
    }

    public bool IsActive(string entryId)
    {
        lock (gate) return activePatches.ContainsKey(entryId) || activeCaveSlots.ContainsKey(entryId);
    }

    public bool TryReadCaveSlotValue(IMemorySource? memory, string entryId, out string valueText)
    {
        valueText = "";
        ActiveCaveSlot? slot;
        ulong caveBase = 0;
        lock (gate)
        {
            if (!activeCaveSlots.TryGetValue(entryId, out slot)) return false;
            if (deployedNamedCaves.TryGetValue(slot.OwnerCaveName, out var cave))
                caveBase = cave.Site.CaveAddress;
        }
        if (slot == null) return false;
        if (memory is { IsAlive: true } && caveBase != 0 && memory.ProcessId == boundProcessId && memory.StartTicks == boundStartTicks)
        {
            var buf = new byte[Numbers.Size(slot.ValueKind)];
            if (memory.Read(caveBase + (ulong)slot.SlotOffset, buf, buf.Length))
            {
                valueText = Numbers.Format(buf, slot.ValueKind);
                return true;
            }
        }
        valueText = slot.LastWrittenValue;
        return !string.IsNullOrEmpty(valueText);
    }

    /// <summary>
    /// Fast hardware-vectorized AOB scan over target modules (or an explicit custom executable range for isolated tests).
    /// </summary>
    public static IReadOnlyList<AobMatchResult> FindAobMatches(
        IMemorySource memory,
        string aobPattern,
        string? moduleFilter = null,
        IReadOnlyList<MemoryRegion>? customCodeRegions = null,
        int maxHits = 8)
    {
        if (!AutoAssemblerCompiler.TryParseAobPattern(aobPattern, out var parsed) || parsed is null)
            return [];

        var hits = new List<AobMatchResult>();
        var searchRanges = new List<(ulong BaseAddr, int Length, string ModName, ulong ModBase)>();

        if (customCodeRegions is { Count: > 0 })
        {
            foreach (var r in customCodeRegions)
                searchRanges.Add((r.Address, r.Length, moduleFilter ?? "custom", r.Address));
        }
        else
        {
            string? gameDir = string.IsNullOrWhiteSpace(memory.ExecutablePath) ? null : Path.GetDirectoryName(memory.ExecutablePath);
            string prefix = string.IsNullOrWhiteSpace(gameDir) ? "" : Path.TrimEndingDirectorySeparator(gameDir) + Path.DirectorySeparatorChar;
            foreach (var mod in memory.Modules)
            {
                if (mod.Length <= 0) continue;
                bool matchMod = !string.IsNullOrWhiteSpace(moduleFilter)
                    ? mod.Name.Equals(moduleFilter, StringComparison.OrdinalIgnoreCase)
                    : (mod == memory.Modules[0]
                       || (prefix.Length > 0 && !string.IsNullOrWhiteSpace(mod.Path)
                           && mod.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
                if (!matchMod) continue;
                searchRanges.Add((mod.Address, mod.Length, mod.Name, mod.Address));
            }
        }

        const int ChunkBytes = 2 * 1024 * 1024;
        int patLen = parsed.Bytes.Length;
        byte[] buf = new byte[ChunkBytes + patLen];
        var readableSpans = new List<(int Start, int Length)>(16);

        foreach (var range in searchRanges)
        {
            int offset = 0;
            while (offset < range.Length && hits.Count < maxHits)
            {
                int readLen = Math.Min(ChunkBytes, range.Length - offset);
                int readWithOverlap = Math.Min(readLen + patLen - 1, range.Length - offset);
                ulong chunkAddr = range.BaseAddr + (ulong)offset;

                readableSpans.Clear();
                if (!ReadChunkWithFallback(memory, chunkAddr, buf, readWithOverlap, readableSpans))
                {
                    offset += readLen;
                    continue;
                }

                foreach (var (spanStart, spanLen) in readableSpans)
                {
                    if (spanLen < patLen || hits.Count >= maxHits) continue;
                    var span = buf.AsSpan(spanStart, spanLen);
                    int pos = parsed.AnchorIndex;
                    int limit = spanLen - patLen;
                    while (pos - parsed.AnchorIndex <= limit && hits.Count < maxHits)
                    {
                        int rel = span[pos..].IndexOf(parsed.AnchorByte);
                        if (rel < 0) break;
                        int matchStart = pos + rel - parsed.AnchorIndex;
                        if (matchStart > limit) break;

                        if (VerifyPattern(span.Slice(matchStart, patLen), parsed))
                        {
                            ulong hitAddr = chunkAddr + (ulong)(spanStart + matchStart);
                            int previewLen = Math.Min(24, spanLen - matchStart);
                            string disasm = AutoAssemblerCompiler.DisassemblePreview(span.Slice(matchStart, previewLen).ToArray(), hitAddr, 2);
                            hits.Add(new AobMatchResult(hitAddr, range.ModName, hitAddr - range.ModBase, disasm));
                        }
                        pos = matchStart + parsed.AnchorIndex + 1;
                    }
                }

                offset += readLen;
            }
        }

        return hits;
    }

    /// <summary>
    /// Resolves a module+offset + optional multi-level pointer chain in live memory.
    /// </summary>
    public static bool TryResolvePointerEntry(IMemorySource memory, ThirdPartyTrainerEntry entry, out ulong resolvedAddress)
    {
        resolvedAddress = 0;
        ulong baseAddr = entry.StaticOffset;
        if (!string.IsNullOrWhiteSpace(entry.ModuleName))
        {
            var mod = memory.Modules.FirstOrDefault(m => m.Name.Equals(entry.ModuleName, StringComparison.OrdinalIgnoreCase));
            if (mod == null) return false;
            if (entry.StaticOffset > ulong.MaxValue - mod.Address) return false;
            baseAddr = mod.Address + entry.StaticOffset;
        }
        if (baseAddr < 0x10000UL || baseAddr >= 0x0000800000000000UL) return false;

        if (entry.PointerOffsets is not { Length: > 0 })
        {
            resolvedAddress = baseAddr;
            return true;
        }

        ulong current = baseAddr;
        int ptrSize = NativeStructureClusterer.DetectPointerSize(memory, baseAddr);
        if (ptrSize is not (4 or 8)) ptrSize = 8;
        ulong maxAddr = ptrSize == 4 ? 0x100000000UL : 0x0000800000000000UL;
        var ptrBuf = new byte[ptrSize];
        foreach (long off in entry.PointerOffsets)
        {
            if (current < 0x10000UL || current >= maxAddr) return false;
            if (!memory.Read(current, ptrBuf, ptrSize)) return false;
            ulong deref = ptrSize == 4 ? BitConverter.ToUInt32(ptrBuf, 0) : BitConverter.ToUInt64(ptrBuf, 0);
            if (deref < 0x10000UL || deref >= maxAddr) return false;
            if (off >= 0)
            {
                ulong add = (ulong)off;
                if (add >= maxAddr || deref >= maxAddr - add) return false;
                current = deref + add;
            }
            else
            {
                if (off == long.MinValue) return false;
                ulong sub = (ulong)(-off);
                if (deref < sub) return false;
                current = deref - sub;
            }
            if (current < 0x10000UL || current >= maxAddr) return false;
        }
        resolvedAddress = current;
        return current >= 0x10000UL && current < maxAddr;
    }

    public ThirdPartyApplyResult Enable(
        IMemorySource memory,
        ThirdPartyTrainerEntry entry,
        IReadOnlyList<MemoryRegion>? customCodeRegions = null)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(entry);
        lock (opGate)
        {
            return EnableCore(memory, entry, customCodeRegions);
        }
    }

    ThirdPartyApplyResult EnableCore(
        IMemorySource memory,
        ThirdPartyTrainerEntry entry,
        IReadOnlyList<MemoryRegion>? customCodeRegions)
    {
        if (!memory.IsAlive)
            return new(false, false, "目标进程已退出。");

        if (!EnsureProcessBinding(memory))
            return new(false, false, "前一个目标进程仍有未还原的活动补丁，已拒绝切换进程以防遗漏清理。");
        lock (gate)
        {
            if (activePatches.TryGetValue(entry.Id, out var existing))
                return new(true, true, $"已处于生效状态 @ 0x{existing.TargetAddress:X}", existing.TargetAddress, existing.CaveAddress, existing.Disassembly);
        }

        if (!entry.CanExecute || entry.Kind == ThirdPartyEntryKind.ReadOnlyReference)
            return new(false, false, entry.StatusNote.Length > 0 ? entry.StatusNote : "此项仅支持只读参考，不支持直接写入。");

        if (entry.Kind == ThirdPartyEntryKind.PointerValue)
            return new(false, false, "指针型条目请直接在数值栏填写并应用/锁定。");

        if (entry.Kind == ThirdPartyEntryKind.CaveInputValue)
            return new(false, false, "联锁代码洞数值项请直接在数值框填写数值后点击「应用」。");

        if (entry.Variants is { Count: > 0 } variants)
            return EnableVariants(memory, entry, variants, customCodeRegions);

        if (string.IsNullOrWhiteSpace(entry.AobPattern))
            return new(false, false, "缺少有效特征码（AOB）。");

        var matches = FindAobMatches(memory, entry.AobPattern, entry.ModuleName, customCodeRegions, maxHits: 4);
        if (matches.Count == 0)
            return new(false, false, "当前目标进程未命中该特征码（游戏版本可能不匹配，已安全跳过）。");
        if (matches.Count > 1)
            return new(false, false, $"特征码在目标进程命中 {matches.Count} 处（非唯一），为防误改已拒绝写入。");

        var hit = matches[0];
        if (!TryAddPatchOffset(hit.Address, entry.PatchOffset, out ulong siteAddr))
            return new(false, false, $"命中地址与偏移相加越界 @ 0x{hit.Address:X}，已拒绝写入。");
        int expectedLen = entry.ExpectedOriginalBytes?.Length ?? 0;
        int explicitLen = entry.PatchBytes?.Length ?? 0;
        int windowLen = Math.Max(32, Math.Max(expectedLen, explicitLen));
        if (windowLen > 256)
            return new(false, false, $"目标补丁长度 {windowLen}B 超过安全上限（256B），已拒绝写入。");
        var siteWindow = new byte[windowLen];
        if (!memory.Read(siteAddr, siteWindow, siteWindow.Length))
            return new(false, false, $"无法读取命中指令内存 @ 0x{siteAddr:X}。");

        if (entry.ExpectedOriginalBytes is { Length: > 0 } expected
            && !siteWindow.AsSpan(0, expected.Length).SequenceEqual(expected))
        {
            return new(false, false, $"命中地址原字节与预期不符 @ 0x{siteAddr:X}，已拒绝写入。");
        }

        nint hProc = OpenVerifiedProcess(memory);
        if (hProc == 0)
            return new(false, false, "无法获取目标进程代码写入权限或进程身份已变化（可能需要管理员权限）。");

        ulong caveAddr = 0;
        try
        {
            byte[] sitePatch;
            byte[] cavePayload = [];
            int overwriteLen;
            int caveAllocSize = 0;

            if (entry.Kind == ThirdPartyEntryKind.AutoAssemblerScript)
            {
                var parsed = AutoAssemblerCompiler.ParseScript(entry.AssemblerScript);
                if (!parsed.IsSupported)
                    return new(false, false, parsed.Reason);

                if (parsed.AllocName != null)
                {
                    caveAllocSize = Math.Max(4096, parsed.AllocSize);
                    caveAddr = AllocateNearCodeCave(hProc, siteAddr, caveAllocSize);
                    if (caveAddr == 0)
                        return new(false, false, "无法在 ±2 GiB 内申请可执行代码洞，已安全中止。");
                }

                if (!AutoAssemblerCompiler.TryCompileForLiveTarget(
                    parsed, siteAddr, siteWindow, caveAddr,
                    out sitePatch, out cavePayload, out overwriteLen, out string compileErr))
                {
                    if (caveAddr != 0) VirtualFreeEx(hProc, (nuint)caveAddr, 0, MEM_RELEASE);
                    return new(false, false, $"AA 脚本编译失败：{compileErr}");
                }
            }
            else // AobBytePatch (either explicit patch bytes or Iced-aligned NOP of matched instruction)
            {
                if (entry.PatchBytes is { Length: > 0 } explicitPatch)
                {
                    sitePatch = explicitPatch;
                    overwriteLen = explicitPatch.Length;
                }
                else
                {
                    int instrLen = AutoAssemblerCompiler.MeasureStolenInstructionLength(siteWindow, siteAddr, 1);
                    if (instrLen <= 0 || instrLen > 15)
                        return new(false, false, $"无法安全反汇编该指令边界 @ 0x{siteAddr:X}。");
                    sitePatch = Enumerable.Repeat((byte)0x90, instrLen).ToArray();
                    overwriteLen = instrLen;
                }
            }

            if (overwriteLen <= 0 || overwriteLen > siteWindow.Length || sitePatch.Length != overwriteLen)
            {
                if (caveAddr != 0) VirtualFreeEx(hProc, (nuint)caveAddr, 0, MEM_RELEASE);
                return new(false, false, $"补丁覆盖长度异常（{overwriteLen}B），已拒绝写入。");
            }
            if (IntersectsAnyActiveSite(siteAddr, overwriteLen))
            {
                if (caveAddr != 0) VirtualFreeEx(hProc, (nuint)caveAddr, 0, MEM_RELEASE);
                return new(false, false, $"目标指令区 0x{siteAddr:X}..0x{siteAddr + (ulong)overwriteLen:X} 与已启用补丁或代码洞重叠，已拒绝写入以防崩溃。");
            }

            byte[] originalBytes = siteWindow[..overwriteLen];
            string disasm = AutoAssemblerCompiler.DisassemblePreview(originalBytes, siteAddr, 2);

            // 1. Write cave first (if any), enforcing payload <= allocated cave size
            if (caveAddr != 0 && cavePayload.Length > 0)
            {
                if (cavePayload.Length > caveAllocSize)
                {
                    VirtualFreeEx(hProc, (nuint)caveAddr, 0, MEM_RELEASE);
                    return new(false, false, $"代码洞载荷超限（{cavePayload.Length}B > {caveAllocSize}B），已拒绝写入。");
                }
                if (!WriteProcessMemory(hProc, (nuint)caveAddr, cavePayload, (nuint)cavePayload.Length, out nuint wCave)
                    || wCave != (nuint)cavePayload.Length)
                {
                    VirtualFreeEx(hProc, (nuint)caveAddr, 0, MEM_RELEASE);
                    return new(false, false, "写入代码洞失败，原指令未改动。");
                }
                FlushInstructionCache(hProc, (nuint)caveAddr, (nuint)cavePayload.Length);
            }

            // 2. Patch target site with VirtualProtectEx + readback verification
            if (!VirtualProtectEx(hProc, (nuint)siteAddr, (nuint)overwriteLen, PAGE_EXECUTE_READWRITE, out uint oldProtect))
            {
                if (caveAddr != 0) VirtualFreeEx(hProc, (nuint)caveAddr, 0, MEM_RELEASE);
                return new(false, false, "修改目标代码页保护属性失败。");
            }

            bool wrote = WriteProcessMemory(hProc, (nuint)siteAddr, sitePatch, (nuint)sitePatch.Length, out nuint written)
                && written == (nuint)sitePatch.Length;
            FlushInstructionCache(hProc, (nuint)siteAddr, (nuint)overwriteLen);
            VirtualProtectEx(hProc, (nuint)siteAddr, (nuint)overwriteLen, oldProtect, out _);

            uint recordedCaveSize = caveAllocSize > 0 ? (uint)caveAllocSize : 4096u;
            if (!wrote)
            {
                if (written > 0)
                    RestoreRaw(hProc, memory.ProcessId, siteAddr, originalBytes, caveAddr, recordedCaveSize);
                else if (caveAddr != 0)
                    VirtualFreeEx(hProc, (nuint)caveAddr, 0, MEM_RELEASE);
                return new(false, false, "写入目标补丁字节失败。");
            }

            var verifyBuf = new byte[overwriteLen];
            if (!memory.Read(siteAddr, verifyBuf, overwriteLen) || !verifyBuf.AsSpan().SequenceEqual(sitePatch))
            {
                // Attempt immediate rollback
                RestoreRaw(hProc, memory.ProcessId, siteAddr, originalBytes, caveAddr, recordedCaveSize);
                return new(false, false, "补丁回读不一致，已自动还原原字节。");
            }

            lock (gate)
            {
                activePatches[entry.Id] = new ActivePatch(entry.Id, entry.Name,
                    [new AppliedSite(siteAddr, originalBytes, caveAddr, disasm, hit.ModuleName, hit.Rva, recordedCaveSize)]);
            }

            string modeLabel = caveAddr != 0 ? $"跳板洞 0x{caveAddr:X}" : $"内联 {overwriteLen}B";
            return new(true, true, $"已启用 @ {hit.ModuleName}+0x{hit.Rva:X}（{disasm} · {modeLabel}），关闭自动无损还原", siteAddr, caveAddr, disasm);
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    ThirdPartyApplyResult EnableVariants(
        IMemorySource memory,
        ThirdPartyTrainerEntry entry,
        IReadOnlyList<ThirdPartyAobVariant> variants,
        IReadOnlyList<MemoryRegion>? customCodeRegions)
    {
        nint hProc = OpenVerifiedProcess(memory);
        if (hProc == 0)
            return new(false, false, "无法获取目标进程代码写入权限或进程身份已变化（可能需要管理员权限）。");

        var applied = new List<AppliedSite>();
        int ambiguousSkips = 0;
        try
        {
            var groups = variants.GroupBy(v => v.SubGroup).OrderBy(g => g.Key).ToArray();
            foreach (var grp in groups)
            {
                bool groupApplied = false;
                foreach (var variant in grp)
                {
                    int capWidth = Math.Clamp(variant.CaptureByteWidth, 1, 4);
                    var aobTokens = FlingPeTrainerAnalyzer.SplitTokens(variant.AobTemplate);
                    var expandedScan = new List<string>(aobTokens.Length + 4);
                    var captureBytePositions = new List<(string Name, int ByteOffset)>();
                    foreach (string tok in aobTokens)
                    {
                        if (FlingPeTrainerAnalyzer.IsCaptureToken(tok))
                        {
                            captureBytePositions.Add((tok, expandedScan.Count));
                            for (int k = 0; k < capWidth; k++) expandedScan.Add("??");
                        }
                        else if (FlingPeTrainerAnalyzer.IsWildcardToken(tok))
                        {
                            expandedScan.Add("??");
                        }
                        else
                        {
                            expandedScan.Add(tok);
                        }
                    }
                    string scanPattern = string.Join(' ', expandedScan);

                    var matches = FindAobMatches(memory, scanPattern, entry.ModuleName, customCodeRegions, maxHits: 4);
                    if (matches.Count == 0) continue;
                    if (matches.Count > 1) { ambiguousSkips++; continue; }

                    var hit = matches[0];
                    var aobWindow = new byte[expandedScan.Count];
                    if (!memory.Read(hit.Address, aobWindow, aobWindow.Length))
                        continue;

                    // Resolve any s1..s9 / x1..x9 1-byte or 2-byte captures from the live AOB match
                    var captures = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (capName, byteOff) in captureBytePositions)
                    {
                        if (!captures.ContainsKey(capName) && byteOff + capWidth <= aobWindow.Length)
                            captures[capName] = aobWindow.AsSpan(byteOff, capWidth).ToArray();
                    }

                    if (!TryResolveTemplateBytes(variant.OriginalTemplate, captures, out byte[] expectedOrig)
                        || !TryResolveTemplateBytes(variant.PatchTemplate, captures, out byte[] resolvedPatch))
                        continue;

                    if (!TryAddPatchOffset(hit.Address, variant.PatchOffsetInAob, out ulong siteAddr))
                        continue;
                    if (IntersectsAnyActiveSite(siteAddr, expectedOrig.Length, applied))
                        continue;
                    var siteWindow = new byte[Math.Max(32, expectedOrig.Length)];
                    if (!memory.Read(siteAddr, siteWindow, siteWindow.Length))
                        continue;
                    if (!siteWindow.AsSpan(0, expectedOrig.Length).SequenceEqual(expectedOrig))
                        continue;

                    byte[] sitePatch;
                    byte[] cavePayload = [];
                    ulong caveAddr = 0;
                    int overwriteLen = expectedOrig.Length;

                    if (variant.IsCodeCave)
                    {
                        if (overwriteLen < 5 || resolvedPatch.Length + 5 > 4096) continue;
                        caveAddr = AllocateNearCodeCave(hProc, siteAddr, 4096);
                        if (caveAddr == 0) continue;

                        long relToCave = (long)caveAddr - (long)(siteAddr + 5);
                        ulong returnAddr = siteAddr + (ulong)overwriteLen;
                        long relBack = (long)returnAddr - (long)(caveAddr + (ulong)resolvedPatch.Length + 5);
                        if (relToCave is < int.MinValue or > int.MaxValue || relBack is < int.MinValue or > int.MaxValue)
                        {
                            VirtualFreeEx(hProc, (nuint)caveAddr, 0, MEM_RELEASE);
                            continue;
                        }

                        cavePayload = new byte[resolvedPatch.Length + 5];
                        Buffer.BlockCopy(resolvedPatch, 0, cavePayload, 0, resolvedPatch.Length);
                        cavePayload[resolvedPatch.Length] = 0xE9;
                        BitConverter.TryWriteBytes(cavePayload.AsSpan(resolvedPatch.Length + 1, 4), (int)relBack);

                        sitePatch = new byte[overwriteLen];
                        sitePatch[0] = 0xE9;
                        BitConverter.TryWriteBytes(sitePatch.AsSpan(1, 4), (int)relToCave);
                        for (int k = 5; k < overwriteLen; k++) sitePatch[k] = 0x90;
                    }
                    else
                    {
                        if (resolvedPatch.Length != overwriteLen) continue;
                        sitePatch = resolvedPatch;
                    }

                    string disasm = AutoAssemblerCompiler.DisassemblePreview(expectedOrig, siteAddr, 2);

                    if (caveAddr != 0 && cavePayload.Length > 0)
                    {
                        if (!WriteProcessMemory(hProc, (nuint)caveAddr, cavePayload, (nuint)cavePayload.Length, out nuint wc)
                            || wc != (nuint)cavePayload.Length)
                        {
                            VirtualFreeEx(hProc, (nuint)caveAddr, 0, MEM_RELEASE);
                            continue;
                        }
                        FlushInstructionCache(hProc, (nuint)caveAddr, (nuint)cavePayload.Length);
                    }

                    if (!VirtualProtectEx(hProc, (nuint)siteAddr, (nuint)overwriteLen, PAGE_EXECUTE_READWRITE, out uint oldProt))
                    {
                        if (caveAddr != 0) VirtualFreeEx(hProc, (nuint)caveAddr, 0, MEM_RELEASE);
                        continue;
                    }

                    bool wrote = WriteProcessMemory(hProc, (nuint)siteAddr, sitePatch, (nuint)sitePatch.Length, out nuint written)
                        && written == (nuint)sitePatch.Length;
                    FlushInstructionCache(hProc, (nuint)siteAddr, (nuint)overwriteLen);
                    VirtualProtectEx(hProc, (nuint)siteAddr, (nuint)overwriteLen, oldProt, out _);

                    var verifyBuf = new byte[overwriteLen];
                    if (!wrote || !memory.Read(siteAddr, verifyBuf, overwriteLen) || !verifyBuf.AsSpan().SequenceEqual(sitePatch))
                    {
                        if (!wrote && written == 0)
                        {
                            if (caveAddr != 0) VirtualFreeEx(hProc, (nuint)caveAddr, 0, MEM_RELEASE);
                            continue;
                        }
                        RestoreRaw(hProc, memory.ProcessId, siteAddr, expectedOrig, caveAddr);
                        continue;
                    }

                    applied.Add(new AppliedSite(siteAddr, expectedOrig, caveAddr, disasm, hit.ModuleName, hit.Rva));
                    groupApplied = true;
                    break; // Matched this SubGroup; proceed to next SubGroup
                }
                if (!groupApplied) break;
            }

            if (applied.Count != groups.Length)
            {
                for (int i = applied.Count - 1; i >= 0; i--)
                {
                    var s = applied[i];
                    RestoreRaw(hProc, memory.ProcessId, s.TargetAddress, s.OriginalBytes, s.CaveAddress, s.CaveSize);
                }
                string extra = ambiguousSkips > 0 ? $"（其中 {ambiguousSkips} 组命中多处已安全跳过）" : "";
                string partial = applied.Count > 0 ? $"（仅匹配 {applied.Count}/{groups.Length} 组子点，已全部原子回滚）" : "";
                return new(false, false, $"当前游戏版本未完整唯一命中该项的 {variants.Count} 组特征码{partial}{extra}，未改写内存。");
            }

            lock (gate)
            {
                activePatches[entry.Id] = new ActivePatch(entry.Id, entry.Name, applied);
            }

            var first = applied[0];
            string summarySites = applied.Count == 1
                ? $"{first.ModuleName}+0x{first.Rva:X}（{first.Disassembly}）"
                : $"{applied.Count} 处同步生效（首处 {first.ModuleName}+0x{first.Rva:X}）";
            return new(true, true, $"已启用 @ {summarySites}，关闭自动 100% 无损还原", first.TargetAddress, first.CaveAddress, first.Disassembly);
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    static bool TryResolveTemplateBytes(string template, Dictionary<string, byte[]> captures, out byte[] bytes)
    {
        var toks = FlingPeTrainerAnalyzer.SplitTokens(template);
        var list = new List<byte>(toks.Length + 4);
        for (int i = 0; i < toks.Length; i++)
        {
            string tok = toks[i];
            if (FlingPeTrainerAnalyzer.IsCaptureToken(tok))
            {
                if (!captures.TryGetValue(tok, out byte[]? cap) || cap.Length == 0)
                {
                    bytes = [];
                    return false;
                }
                list.AddRange(cap);
            }
            else if (tok.Length == 2 && byte.TryParse(tok, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out byte b))
            {
                list.Add(b);
            }
            else
            {
                bytes = [];
                return false;
            }
        }
        bytes = list.ToArray();
        return bytes.Length > 0;
    }

    /// <summary>
    /// Relocates 64-bit FLiNG usermode placeholder addresses (0x00007Fxxxxxxxxxx) inside cave shellcode
    /// onto the actual allocated parent cave page (parentCaveBase + (placeholder &amp; 0xFFF)).
    /// </summary>
    public static int RelocatePlaceholderAddresses(
        byte[] shellcode,
        ulong parentCaveBase,
        IReadOnlyList<ulong>? explicitPlaceholderPages = null)
    {
        if (shellcode.Length < 8 || parentCaveBase == 0) return 0;
        HashSet<ulong>? allowedPages = explicitPlaceholderPages is { Count: > 0 }
            ? new HashSet<ulong>(explicitPlaceholderPages.Select(p => p & ~0xFFFUL))
            : null;

        int relocated = 0;
        for (int i = 0; i + 8 <= shellcode.Length; i++)
        {
            ulong val = BitConverter.ToUInt64(shellcode, i);
            if (val < 0x00007F0000000000UL || val >= 0x0000800000000000UL)
                continue;

            ulong page = val & ~0xFFFUL;
            ulong low12 = val & 0xFFFUL;
            bool match = allowedPages != null ? allowedPages.Contains(page) : low12 >= 0x100UL;
            if (!match) continue;

            ulong target = parentCaveBase + low12;
            BitConverter.TryWriteBytes(shellcode.AsSpan(i, 8), target);
            relocated++;
            i += 7;
        }
        return relocated;
    }

    /// <summary>
    /// Deploys (or reuses) a FLiNG chained-cave family with 64-bit placeholder relocation and helper payloads,
    /// then writes the user-specified numeric value directly into the owner cave's live slot with readback verification.
    /// </summary>
    public ThirdPartyApplyResult ApplyCaveInputValue(
        IMemorySource memory,
        ThirdPartyTrainerEntry entry,
        string rawTargetValue,
        IReadOnlyList<MemoryRegion>? customCodeRegions = null)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(entry);
        lock (opGate)
        {
            return ApplyCaveInputValueCore(memory, entry, rawTargetValue, customCodeRegions);
        }
    }

    ThirdPartyApplyResult ApplyCaveInputValueCore(
        IMemorySource memory,
        ThirdPartyTrainerEntry entry,
        string rawTargetValue,
        IReadOnlyList<MemoryRegion>? customCodeRegions)
    {
        if (!memory.IsAlive)
            return new(false, false, "目标进程已退出。");
        if (entry.CaveInput is not { FallbackChains.Count: > 0 } spec)
            return new(false, false, "此项缺少联锁代码洞定义，无法应用。");

        if (!EnsureProcessBinding(memory))
            return new(false, false, "前一个目标进程仍有未还原的活动补丁，已拒绝切换进程以防遗漏清理。");

        byte[] encodedValue;
        try
        {
            encodedValue = Numbers.Encode(rawTargetValue.Trim(), spec.ValueKind);
        }
        catch (Exception ex)
        {
            return new(false, false, $"数值格式无效：{ex.Message}");
        }

        // If user entered 0 on a cave chain that has never been deployed yet, do not inject unused hooks into the game.
        if (encodedValue.All(b => b == 0))
        {
            bool anyDeployed;
            lock (gate)
                anyDeployed = spec.FallbackChains.Any(c => deployedNamedCaves.ContainsKey(c.OwnerCaveName));
            if (!anyDeployed)
                return new(true, false, "目标联锁代码洞尚未部署，填 0 无需修改内存。");
        }

        nint hProc = OpenVerifiedProcess(memory);
        if (hProc == 0)
            return new(false, false, "无法获取目标进程代码写入权限或进程身份已变化（可能需要管理员权限）。");

        try
        {
            FlingCaveChainSpec? activeChain = null;
            DeployedNamedCave? ownerCave = null;
            int totalNodesAttempted = 0;
            int skippedOptional = 0;

            byte[] finalEncoded = encodedValue;
            List<DeployedNamedCave> pendingNewCaves = [];
            string? chainPrecheckError = null;
            foreach (var chain in spec.FallbackChains)
            {
                byte[] chainEncoded;
                try
                {
                    chainEncoded = chain.ValueKind == spec.ValueKind
                        ? encodedValue
                        : Numbers.Encode(rawTargetValue.Trim(), chain.ValueKind);
                }
                catch (Exception ex)
                {
                    chainPrecheckError = $"目标链数值格式无效：{ex.Message}";
                    continue;
                }
                if (chain.SlotOffset < 0 || (long)chain.SlotOffset + chainEncoded.Length > 4096)
                {
                    chainPrecheckError = $"联锁代码洞槽位偏移 0x{chain.SlotOffset:X} 超出洞页安全边界，已拒绝写入。";
                    continue;
                }

                lock (gate)
                {
                    if (deployedNamedCaves.TryGetValue(chain.OwnerCaveName, out var existingOwner))
                    {
                        activeChain = chain;
                        ownerCave = existingOwner;
                        finalEncoded = chainEncoded;
                        break;
                    }
                }

                // Attempt atomic deployment of all required nodes in this chain (rollback partial caves on mismatch)
                var newlyDeployed = new List<DeployedNamedCave>();
                var localLookup = new Dictionary<string, DeployedNamedCave>(StringComparer.OrdinalIgnoreCase);
                lock (gate)
                {
                    foreach (var kv in deployedNamedCaves)
                        localLookup[kv.Key] = kv.Value;
                }

                bool chainOk = true;
                int optSkips = 0;
                foreach (var node in chain.Nodes)
                {
                    totalNodesAttempted++;
                    if (localLookup.ContainsKey(node.CaveName))
                        continue;

                    ulong parentCaveBase = 0;
                    if (!string.IsNullOrEmpty(node.RelocationParentCaveName))
                    {
                        if (!localLookup.TryGetValue(node.RelocationParentCaveName, out var parentNode))
                        {
                            if (node.IsOptionalSibling) { optSkips++; continue; }
                            chainOk = false;
                            break;
                        }
                        parentCaveBase = parentNode.Site.CaveAddress;
                    }

                    var deployed = TryDeploySingleCaveNode(memory, hProc, entry.ModuleName, node, parentCaveBase, localLookup, customCodeRegions);
                    if (deployed == null)
                    {
                        if (node.IsOptionalSibling) { optSkips++; continue; }
                        chainOk = false;
                        break;
                    }

                    newlyDeployed.Add(deployed);
                    localLookup[deployed.CaveName] = deployed;
                }

                if (chainOk && localLookup.TryGetValue(chain.OwnerCaveName, out var resolvedOwner))
                {
                    activeChain = chain;
                    ownerCave = resolvedOwner;
                    skippedOptional = optSkips;
                    finalEncoded = chainEncoded;
                    pendingNewCaves = newlyDeployed;
                    break;
                }

                // Rollback any partially deployed caves from this failed fallback chain
                for (int i = newlyDeployed.Count - 1; i >= 0; i--)
                {
                    var s = newlyDeployed[i].Site;
                    RestoreRaw(hProc, memory.ProcessId, s.TargetAddress, s.OriginalBytes, s.CaveAddress, s.CaveSize);
                }
            }

            if (activeChain == null || ownerCave == null)
            {
                return new(false, false, chainPrecheckError
                    ?? $"当前目标进程未唯一命中该项的 {spec.FallbackChains.Count} 套联锁代码洞特征码（已核对 {totalNodesAttempted} 个洞节点），未改写内存。");
            }

            int slotEnd = activeChain.SlotOffset + finalEncoded.Length;
            bool overlapsCaveCode = ownerCave.Site.CaveCodeLength > 0 && activeChain.SlotOffset < ownerCave.Site.CaveCodeLength;
            bool overlapsHelper = ownerCave.Site.HelperRanges is { Count: > 0 } hRanges
                && hRanges.Any(r => activeChain.SlotOffset < r.Offset + r.Length && r.Offset < slotEnd);
            if (overlapsCaveCode || overlapsHelper)
            {
                for (int i = pendingNewCaves.Count - 1; i >= 0; i--)
                {
                    var s = pendingNewCaves[i].Site;
                    RestoreRaw(hProc, memory.ProcessId, s.TargetAddress, s.OriginalBytes, s.CaveAddress, s.CaveSize);
                }
                return new(false, false, $"联锁代码洞槽位 0x{activeChain.SlotOffset:X} 与代码洞指令区或辅助数据重叠，已拒绝写入并回滚。");
            }

            ulong slotAddr = ownerCave.Site.CaveAddress + (ulong)activeChain.SlotOffset;
            bool slotWritten = WriteProcessMemory(hProc, (nuint)slotAddr, finalEncoded, (nuint)finalEncoded.Length, out nuint wSlot)
                && wSlot == (nuint)finalEncoded.Length;
            var verifyBuf = new byte[finalEncoded.Length];
            bool readOk = slotWritten && memory.Read(slotAddr, verifyBuf, verifyBuf.Length) && verifyBuf.AsSpan().SequenceEqual(finalEncoded);

            if (!readOk)
            {
                for (int i = pendingNewCaves.Count - 1; i >= 0; i--)
                {
                    var s = pendingNewCaves[i].Site;
                    RestoreRaw(hProc, memory.ProcessId, s.TargetAddress, s.OriginalBytes, s.CaveAddress, s.CaveSize);
                }
                return new(false, false, slotWritten
                    ? $"联锁代码洞槽位 0x{slotAddr:X} 写入后回读不一致，已安全回滚本次新建代码洞。"
                    : $"联锁代码洞槽位 0x{slotAddr:X} 写入失败，已安全回滚本次新建代码洞。");
            }

            string formattedRb = Numbers.Format(verifyBuf, activeChain.ValueKind);
            bool isZeroClear = finalEncoded.All(b => b == 0);

            lock (gate)
            {
                foreach (var d in pendingNewCaves)
                {
                    if (!deployedNamedCaves.ContainsKey(d.CaveName))
                    {
                        deployedNamedCaves[d.CaveName] = d;
                        deployedNamedCaveOrder.Add(d.CaveName);
                    }
                }
                if (isZeroClear)
                    activeCaveSlots.Remove(entry.Id);
                else
                    activeCaveSlots[entry.Id] = new ActiveCaveSlot(entry.Id, entry.Name, ownerCave.CaveName, activeChain.SlotOffset, activeChain.ValueKind, formattedRb);
            }

            string optNote = skippedOptional > 0 ? $"（跳过 {skippedOptional} 个可选旁支洞）" : "";
            string msg = isZeroClear
                ? $"已清零槽位 {ownerCave.CaveName}+0x{activeChain.SlotOffset:X}（回读 0，已暂停改写）"
                : $"已写入 {formattedRb} → 洞槽 {ownerCave.CaveName}+0x{activeChain.SlotOffset:X}（已部署 {activeChain.Nodes.Count - skippedOptional} 级联锁洞{optNote}，点全部解除或填 0 可还原）";
            return new(true, !isZeroClear, msg, ownerCave.Site.TargetAddress, ownerCave.Site.CaveAddress, ownerCave.Site.Disassembly);
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    DeployedNamedCave? TryDeploySingleCaveNode(
        IMemorySource memory,
        nint hProc,
        string moduleName,
        FlingCaveNodeSpec node,
        ulong parentCaveBase,
        Dictionary<string, DeployedNamedCave> deployedLookup,
        IReadOnlyList<MemoryRegion>? customCodeRegions)
    {
        foreach (var variant in node.Variants)
        {
            IReadOnlyList<MemoryRegion>? scanRegions = customCodeRegions;
            if (!string.IsNullOrEmpty(variant.AnchorCaveName)
                && deployedLookup.TryGetValue(variant.AnchorCaveName, out var anchorCave))
            {
                int win = Math.Clamp(variant.AnchorWindowBytes > 0 ? variant.AnchorWindowBytes : 0x100, 0x40, 0x10000);
                scanRegions = [new MemoryRegion(anchorCave.Site.TargetAddress, win)];
            }

            if (!TryMatchAndResolveVariant(memory, moduleName, variant, scanRegions, out var hit, out byte[] expectedOrig, out byte[] resolvedPatch))
                continue;

            int overwriteLen = expectedOrig.Length;
            if (overwriteLen < 5 || resolvedPatch.Length + 5 > 4096) continue;

            if (!TryAddPatchOffset(hit.Address, variant.PatchOffsetInAob, out ulong siteAddr))
                continue;
            if (IntersectsAnyActiveSite(siteAddr, overwriteLen, deployedLookup.Values.Select(d => d.Site)))
                continue;

            // Validate placeholder pages BEFORE relocating onto parentCaveBase (fail closed if >1 distinct placeholder page or missing parent).
            var prePlaceholderPages = FlingPeTrainerAnalyzer.ExtractPlaceholderPageBases(resolvedPatch);
            if (prePlaceholderPages.Length > 1 || (prePlaceholderPages.Length > 0 && parentCaveBase == 0))
                continue;

            ulong caveAddr = AllocateNearCodeCave(hProc, siteAddr, 4096);
            if (caveAddr == 0) continue;

            // Relocate 0x7F... placeholder addresses onto the parent cave page if this node has a relocation parent
            if (parentCaveBase != 0 && prePlaceholderPages.Length > 0)
                RelocatePlaceholderAddresses(resolvedPatch, parentCaveBase, variant.PlaceholderPageBases);

            // On High-Entropy x64 ASLR, parentCaveBase itself lies in 0x00007F...; allow ONLY parentCaveBase's page after relocation!
            ulong expectedRelocatedPage = parentCaveBase & ~0xFFFUL;
            var remainingPages = FlingPeTrainerAnalyzer.ExtractPlaceholderPageBases(resolvedPatch);
            if (remainingPages.Any(p => parentCaveBase == 0 || p != expectedRelocatedPage))
            {
                VirtualFreeEx(hProc, (nuint)caveAddr, 0, MEM_RELEASE);
                continue;
            }

            long relToCave = (long)caveAddr - (long)(siteAddr + 5);
            ulong returnAddr = siteAddr + (ulong)overwriteLen;
            long relBack = (long)returnAddr - (long)(caveAddr + (ulong)resolvedPatch.Length + 5);
            if (relToCave is < int.MinValue or > int.MaxValue || relBack is < int.MinValue or > int.MaxValue)
            {
                VirtualFreeEx(hProc, (nuint)caveAddr, 0, MEM_RELEASE);
                continue;
            }

            // Write any cave helper payloads (e.g. +0x300 string classifier table) before jumping in, rejecting overlaps
            bool helpersOk = true;
            var helperRanges = new List<(int Offset, int Length)>();
            if (node.Helpers is { Count: > 0 })
            {
                foreach (var helper in node.Helpers)
                {
                    if (helper.CaveOffset < resolvedPatch.Length + 5 || (long)helper.CaveOffset + helper.Bytes.Length > 4096)
                    {
                        helpersOk = false;
                        break;
                    }
                    int hStart = helper.CaveOffset;
                    int hEnd = helper.CaveOffset + helper.Bytes.Length;
                    if (helperRanges.Any(r => hStart < r.Offset + r.Length && r.Offset < hEnd))
                    {
                        helpersOk = false;
                        break;
                    }
                    helperRanges.Add((hStart, helper.Bytes.Length));
                    if (!WriteProcessMemory(hProc, (nuint)(caveAddr + (ulong)helper.CaveOffset), helper.Bytes, (nuint)helper.Bytes.Length, out nuint wh)
                        || wh != (nuint)helper.Bytes.Length)
                    {
                        helpersOk = false;
                        break;
                    }
                }
            }
            if (!helpersOk)
            {
                VirtualFreeEx(hProc, (nuint)caveAddr, 0, MEM_RELEASE);
                continue;
            }

            var cavePayload = new byte[resolvedPatch.Length + 5];
            Buffer.BlockCopy(resolvedPatch, 0, cavePayload, 0, resolvedPatch.Length);
            cavePayload[resolvedPatch.Length] = 0xE9;
            BitConverter.TryWriteBytes(cavePayload.AsSpan(resolvedPatch.Length + 1, 4), (int)relBack);

            if (!WriteProcessMemory(hProc, (nuint)caveAddr, cavePayload, (nuint)cavePayload.Length, out nuint wc)
                || wc != (nuint)cavePayload.Length)
            {
                VirtualFreeEx(hProc, (nuint)caveAddr, 0, MEM_RELEASE);
                continue;
            }
            FlushInstructionCache(hProc, (nuint)caveAddr, 4096);

            var sitePatch = new byte[overwriteLen];
            sitePatch[0] = 0xE9;
            BitConverter.TryWriteBytes(sitePatch.AsSpan(1, 4), (int)relToCave);
            for (int k = 5; k < overwriteLen; k++) sitePatch[k] = 0x90;

            if (!VirtualProtectEx(hProc, (nuint)siteAddr, (nuint)overwriteLen, PAGE_EXECUTE_READWRITE, out uint oldProt))
            {
                VirtualFreeEx(hProc, (nuint)caveAddr, 0, MEM_RELEASE);
                continue;
            }

            bool wrote = WriteProcessMemory(hProc, (nuint)siteAddr, sitePatch, (nuint)sitePatch.Length, out nuint written)
                && written == (nuint)sitePatch.Length;
            FlushInstructionCache(hProc, (nuint)siteAddr, (nuint)overwriteLen);
            VirtualProtectEx(hProc, (nuint)siteAddr, (nuint)overwriteLen, oldProt, out _);

            var verifyBuf = new byte[overwriteLen];
            if (!wrote || !memory.Read(siteAddr, verifyBuf, overwriteLen) || !verifyBuf.AsSpan().SequenceEqual(sitePatch))
            {
                if (!wrote && written == 0)
                {
                    if (caveAddr != 0) VirtualFreeEx(hProc, (nuint)caveAddr, 0, MEM_RELEASE);
                    continue;
                }
                RestoreRaw(hProc, memory.ProcessId, siteAddr, expectedOrig, caveAddr);
                continue;
            }

            string disasm = AutoAssemblerCompiler.DisassemblePreview(expectedOrig, siteAddr, 2);
            return new DeployedNamedCave(node.CaveName, new AppliedSite(
                siteAddr, expectedOrig, caveAddr, disasm, hit.ModuleName, hit.Rva,
                CaveSize: 4096u,
                CaveCodeLength: cavePayload.Length,
                HelperRanges: helperRanges.Count > 0 ? helperRanges : null));
        }

        return null;
    }

    static bool TryMatchAndResolveVariant(
        IMemorySource memory,
        string moduleName,
        ThirdPartyAobVariant variant,
        IReadOnlyList<MemoryRegion>? customCodeRegions,
        out AobMatchResult hit,
        out byte[] expectedOrig,
        out byte[] resolvedPatch)
    {
        hit = default!;
        expectedOrig = [];
        resolvedPatch = [];

        int capWidth = Math.Clamp(variant.CaptureByteWidth, 1, 4);
        var aobTokens = FlingPeTrainerAnalyzer.SplitTokens(variant.AobTemplate);
        var expandedScan = new List<string>(aobTokens.Length + 4);
        var captureBytePositions = new List<(string Name, int ByteOffset)>();
        foreach (string tok in aobTokens)
        {
            if (FlingPeTrainerAnalyzer.IsCaptureToken(tok))
            {
                captureBytePositions.Add((tok, expandedScan.Count));
                for (int k = 0; k < capWidth; k++) expandedScan.Add("??");
            }
            else if (FlingPeTrainerAnalyzer.IsWildcardToken(tok))
            {
                expandedScan.Add("??");
            }
            else
            {
                expandedScan.Add(tok);
            }
        }
        string scanPattern = string.Join(' ', expandedScan);

        var matches = FindAobMatches(memory, scanPattern, moduleName, customCodeRegions, maxHits: 4);
        if (matches.Count != 1) return false;

        hit = matches[0];
        var aobWindow = new byte[expandedScan.Count];
        if (!memory.Read(hit.Address, aobWindow, aobWindow.Length))
            return false;

        var captures = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (capName, byteOff) in captureBytePositions)
        {
            if (!captures.ContainsKey(capName) && byteOff + capWidth <= aobWindow.Length)
                captures[capName] = aobWindow.AsSpan(byteOff, capWidth).ToArray();
        }

        if (!TryResolveTemplateBytes(variant.OriginalTemplate, captures, out expectedOrig)
            || !TryResolveTemplateBytes(variant.PatchTemplate, captures, out resolvedPatch))
            return false;

        ulong siteAddr = unchecked((ulong)((long)hit.Address + variant.PatchOffsetInAob));
        var siteWindow = new byte[Math.Max(32, expectedOrig.Length)];
        if (!memory.Read(siteAddr, siteWindow, siteWindow.Length))
            return false;

        return siteWindow.AsSpan(0, expectedOrig.Length).SequenceEqual(expectedOrig);
    }

    /// <summary>
    /// Resolves a FLiNG multi-variant AOB entry into concrete Scheme A export bytes (inline aob_patch or single-site aob_cave).
    /// Prefers live-matched variant when a game process is attached; falls back to capture-free static variant when offline.
    /// </summary>
    public static bool TryMeasureDynamicNopHex(IMemorySource? memory, ThirdPartyTrainerEntry entry, out string nopHex)
    {
        nopHex = "";
        if (memory is not { IsAlive: true } || entry == null || string.IsNullOrWhiteSpace(entry.AobPattern))
            return false;
        try
        {
            var matches = FindAobMatches(memory, entry.AobPattern, entry.ModuleName, customCodeRegions: null, maxHits: 2);
            if (matches.Count != 1) return false;
            ulong siteAddr = unchecked((ulong)((long)matches[0].Address + entry.PatchOffset));
            var siteWindow = new byte[32];
            if (!memory.Read(siteAddr, siteWindow, siteWindow.Length)) return false;
            int instrLen = AutoAssemblerCompiler.MeasureStolenInstructionLength(siteWindow, siteAddr, 1);
            if (instrLen <= 0 || instrLen > 15) return false;
            nopHex = string.Join(' ', Enumerable.Repeat("90", instrLen));
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryResolveVariantForStandaloneExport(
        IMemorySource? memory,
        ThirdPartyTrainerEntry entry,
        out ResolvedExportVariant? resolved)
    {
        resolved = null;
        if (entry.Variants is not { Count: > 0 } variants) return false;
        // Scheme A supports single-site inline patch or single-site self-contained code cave
        if (variants.Select(v => v.SubGroup).Distinct().Count() != 1) return false;

        if (memory is { IsAlive: true })
        {
            foreach (var v in variants)
            {
                if (!TryMatchAndResolveVariant(memory, entry.ModuleName, v, null, out _, out byte[] expectedOrig, out byte[] resolvedPatch))
                    continue;
                string scanPat = ExpandAobTemplateToWildcards(v.AobTemplate, v.CaptureByteWidth);
                if (!v.IsCodeCave && resolvedPatch.Length == expectedOrig.Length)
                {
                    resolved = new ResolvedExportVariant(false, scanPat, v.PatchOffsetInAob,
                        BitConverter.ToString(resolvedPatch).Replace("-", " "), "", -1);
                    return true;
                }
                if (v.IsCodeCave && expectedOrig.Length >= 5)
                {
                    var caveWithPlaceholder = new byte[resolvedPatch.Length + 5];
                    Buffer.BlockCopy(resolvedPatch, 0, caveWithPlaceholder, 0, resolvedPatch.Length);
                    caveWithPlaceholder[resolvedPatch.Length] = 0xE9;
                    var jmpPlaceholder = new byte[expectedOrig.Length];
                    jmpPlaceholder[0] = 0xE9;
                    for (int k = 5; k < jmpPlaceholder.Length; k++) jmpPlaceholder[k] = 0x90;
                    resolved = new ResolvedExportVariant(true, scanPat, v.PatchOffsetInAob,
                        BitConverter.ToString(jmpPlaceholder).Replace("-", " "),
                        BitConverter.ToString(caveWithPlaceholder).Replace("-", " "),
                        resolvedPatch.Length + 1);
                    return true;
                }
            }
        }

        // Offline fallback: accept first variant that needs no live s1/s2 capture
        foreach (var v in variants)
        {
            if (!TryResolveTemplateBytes(v.OriginalTemplate, new Dictionary<string, byte[]>(), out byte[] expectedOrig)
                || !TryResolveTemplateBytes(v.PatchTemplate, new Dictionary<string, byte[]>(), out byte[] resolvedPatch))
                continue;
            string scanPat = ExpandAobTemplateToWildcards(v.AobTemplate, v.CaptureByteWidth);
            if (!v.IsCodeCave && resolvedPatch.Length == expectedOrig.Length)
            {
                resolved = new ResolvedExportVariant(false, scanPat, v.PatchOffsetInAob,
                    BitConverter.ToString(resolvedPatch).Replace("-", " "), "", -1);
                return true;
            }
            if (v.IsCodeCave && expectedOrig.Length >= 5)
            {
                var caveWithPlaceholder = new byte[resolvedPatch.Length + 5];
                Buffer.BlockCopy(resolvedPatch, 0, caveWithPlaceholder, 0, resolvedPatch.Length);
                caveWithPlaceholder[resolvedPatch.Length] = 0xE9;
                var jmpPlaceholder = new byte[expectedOrig.Length];
                jmpPlaceholder[0] = 0xE9;
                for (int k = 5; k < jmpPlaceholder.Length; k++) jmpPlaceholder[k] = 0x90;
                resolved = new ResolvedExportVariant(true, scanPat, v.PatchOffsetInAob,
                    BitConverter.ToString(jmpPlaceholder).Replace("-", " "),
                    BitConverter.ToString(caveWithPlaceholder).Replace("-", " "),
                    resolvedPatch.Length + 1);
                return true;
            }
        }
        return false;
    }

    static string ExpandAobTemplateToWildcards(string template, int capWidth)
    {
        int w = Math.Clamp(capWidth, 1, 4);
        var parts = new List<string>();
        foreach (string tok in FlingPeTrainerAnalyzer.SplitTokens(template))
        {
            if (FlingPeTrainerAnalyzer.IsCaptureToken(tok))
                for (int k = 0; k < w; k++) parts.Add("??");
            else if (FlingPeTrainerAnalyzer.IsWildcardToken(tok))
                parts.Add("??");
            else
                parts.Add(tok.ToUpperInvariant());
        }
        return string.Join(' ', parts);
    }

    public ThirdPartyApplyResult Disable(IMemorySource? memory, string entryId)
    {
        lock (opGate)
        {
            return DisableCore(memory, entryId);
        }
    }

    ThirdPartyApplyResult DisableCore(IMemorySource? memory, string entryId)
    {
        ActivePatch? patch = null;
        ActiveCaveSlot? caveSlot = null;
        ulong slotCaveBase = 0;
        lock (gate)
        {
            if (!activePatches.TryGetValue(entryId, out patch))
            {
                if (activeCaveSlots.TryGetValue(entryId, out caveSlot))
                {
                    if (deployedNamedCaves.TryGetValue(caveSlot.OwnerCaveName, out var dc))
                        slotCaveBase = dc.Site.CaveAddress;
                }
                else
                {
                    return new(true, false, "该项当前未启用。");
                }
            }
        }

        bool memMatchesBound = memory is { IsAlive: true } && memory.ProcessId == boundProcessId && memory.StartTicks == boundStartTicks;
        nint hProc = memMatchesBound
            ? OpenVerifiedProcess(memory!)
            : (boundProcessId > 0 ? OpenVerifiedProcess(boundProcessId, boundStartTicks) : 0);
        if (hProc == 0)
        {
            if (!memMatchesBound)
            {
                // Bound process is genuinely gone (cannot be opened with verified StartTicks): clean up stale records.
                lock (gate)
                {
                    if (patch != null) activePatches.Remove(entryId);
                    if (caveSlot != null) activeCaveSlots.Remove(entryId);
                }
                return new(true, false, "原目标进程已退出，已清理补丁状态。");
            }
            return new(false, true, "无法打开目标进程以还原原字节（保留活动记录以供重试）。");
        }

        try
        {
            if (caveSlot != null)
            {
                if (slotCaveBase != 0)
                {
                    var zeroBytes = new byte[Numbers.Size(caveSlot.ValueKind)];
                    if (!WriteProcessMemory(hProc, (nuint)(slotCaveBase + (ulong)caveSlot.SlotOffset), zeroBytes, (nuint)zeroBytes.Length, out nuint wZero)
                        || wZero != (nuint)zeroBytes.Length)
                    {
                        return new(false, true, $"清零联锁洞槽位 {caveSlot.OwnerCaveName}+0x{caveSlot.SlotOffset:X} 失败（保留活动记录以供重试）。");
                    }
                }
                lock (gate) activeCaveSlots.Remove(entryId);
                return new(true, false, $"已清零联锁洞槽位 {caveSlot.OwnerCaveName}+0x{caveSlot.SlotOffset:X}（数值改写已暂停）");
            }

            var failedSites = new List<AppliedSite>();
            for (int i = patch!.Sites.Count - 1; i >= 0; i--)
            {
                var site = patch.Sites[i];
                bool restored = RestoreBytesOnly(hProc, site.TargetAddress, site.OriginalBytes);
                var verifyBuf = new byte[site.OriginalBytes.Length];
                bool readOk = memMatchesBound
                    ? memory!.Read(site.TargetAddress, verifyBuf, verifyBuf.Length)
                    : (ReadProcessMemory(hProc, (nuint)site.TargetAddress, verifyBuf, (nuint)verifyBuf.Length, out nuint vRead)
                        && vRead == (nuint)verifyBuf.Length);
                bool verified = restored && readOk && verifyBuf.AsSpan().SequenceEqual(site.OriginalBytes);
                if (verified)
                {
                    FreeCave(hProc, boundProcessId, site.CaveAddress, site.CaveSize);
                }
                else
                {
                    failedSites.Add(site);
                }
            }
            bool allVerified = failedSites.Count == 0;
            lock (gate)
            {
                if (allVerified)
                {
                    activePatches.Remove(entryId);
                }
                else
                {
                    failedSites.Reverse();
                    activePatches[entryId] = patch with { Sites = failedSites };
                }
            }
            string scope = patch.Sites.Count == 1
                ? $"@ 0x{patch.TargetAddress:X}（{patch.Disassembly}）"
                : $"共 {patch.Sites.Count} 处指令";
            return allVerified
                ? new(true, false, $"已 100% 无损还原原指令 {scope}", patch.TargetAddress, 0, patch.Disassembly)
                : new(false, true, $"原字节还原回读异常 @ 0x{patch.TargetAddress:X}（仅保留未还原的 {failedSites.Count} 处活动记录与跳板防崩溃）");
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    public int RestoreAll(IMemorySource? memory)
    {
        lock (opGate)
        {
            return RestoreAllCore(memory);
        }
    }

    int RestoreAllCore(IMemorySource? memory)
    {
        ActivePatch[] snapshot;
        DeployedNamedCave[] namedSnapshot;
        lock (gate)
        {
            snapshot = activePatches.Values.ToArray();
            namedSnapshot = deployedNamedCaveOrder
                .Select(name => deployedNamedCaves.TryGetValue(name, out var d) ? d : null)
                .Where(d => d != null)
                .Cast<DeployedNamedCave>()
                .ToArray();
        }
        if (snapshot.Length == 0 && namedSnapshot.Length == 0) return 0;
        if (memory is null || !memory.IsAlive || memory.ProcessId != boundProcessId || memory.StartTicks != boundStartTicks)
        {
            // Never blindly discard original bytes while (boundProcessId, boundStartTicks) may still be alive!
            return RestoreTrackedByBoundProcessCore();
        }

        nint hProc = OpenVerifiedProcess(memory);
        if (hProc == 0) return 0;

        int restored = 0;
        var failedPatches = new List<ActivePatch>();
        var failedNamed = new List<DeployedNamedCave>();
        try
        {
            // Restore named chained caves in reverse deployment order (children before root!)
            for (int i = namedSnapshot.Length - 1; i >= 0; i--)
            {
                var site = namedSnapshot[i].Site;
                bool wroteBack = RestoreBytesOnly(hProc, site.TargetAddress, site.OriginalBytes);
                var verifyBuf = new byte[site.OriginalBytes.Length];
                bool verified = wroteBack && memory.Read(site.TargetAddress, verifyBuf, verifyBuf.Length)
                    && verifyBuf.AsSpan().SequenceEqual(site.OriginalBytes);
                if (verified)
                {
                    FreeCave(hProc, memory.ProcessId, site.CaveAddress, site.CaveSize);
                    restored++;
                }
                else
                {
                    failedNamed.Add(namedSnapshot[i]);
                }
            }
            foreach (var p in snapshot)
            {
                var failedSites = new List<AppliedSite>();
                for (int i = p.Sites.Count - 1; i >= 0; i--)
                {
                    var site = p.Sites[i];
                    bool wroteBack = RestoreBytesOnly(hProc, site.TargetAddress, site.OriginalBytes);
                    var verifyBuf = new byte[site.OriginalBytes.Length];
                    bool verified = wroteBack && memory.Read(site.TargetAddress, verifyBuf, verifyBuf.Length)
                        && verifyBuf.AsSpan().SequenceEqual(site.OriginalBytes);
                    if (verified)
                        FreeCave(hProc, memory.ProcessId, site.CaveAddress, site.CaveSize);
                    else
                        failedSites.Add(site);
                }
                if (failedSites.Count == 0)
                {
                    restored++;
                }
                else
                {
                    failedSites.Reverse();
                    failedPatches.Add(p with { Sites = failedSites });
                }
            }
        }
        finally
        {
            CloseHandle(hProc);
        }
        lock (gate)
        {
            activePatches.Clear();
            foreach (var fp in failedPatches) activePatches[fp.EntryId] = fp;
            deployedNamedCaves.Clear();
            deployedNamedCaveOrder.Clear();
            failedNamed.Reverse();
            foreach (var fn in failedNamed)
            {
                deployedNamedCaves[fn.CaveName] = fn;
                deployedNamedCaveOrder.Add(fn.CaveName);
            }
            foreach (string staleKey in activeCaveSlots
                .Where(kv => !deployedNamedCaves.ContainsKey(kv.Value.OwnerCaveName))
                .Select(kv => kv.Key)
                .ToArray())
            {
                activeCaveSlots.Remove(staleKey);
            }
        }
        return restored;
    }

    static nint OpenVerifiedProcess(IMemorySource memory) =>
        OpenVerifiedProcess(memory.ProcessId, memory.StartTicks);

    static nint OpenVerifiedProcess(int processId, long startTicks)
    {
        if (processId <= 0) return 0;
        const uint SYNCHRONIZE = 0x00100000;
        const uint WAIT_TIMEOUT = 0x00000102;
        nint hProc = OpenProcess(PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE | PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, false, processId);
        if (hProc == 0) return 0;
        if (WaitForSingleObject(hProc, 0) != WAIT_TIMEOUT)
        {
            CloseHandle(hProc);
            return 0;
        }
        if (startTicks > 0 && (!GetProcessTimes(hProc, out long creationFileTime, out _, out _, out _)
            || creationFileTime < 0
            || DateTime.FromFileTimeUtc(creationFileTime).Ticks != startTicks))
        {
            CloseHandle(hProc);
            return 0;
        }
        return hProc;
    }

    static bool TryAddPatchOffset(ulong hitAddr, int patchOffset, out ulong siteAddr)
    {
        siteAddr = 0;
        const ulong MaxUserAddr = 0x0000800000000000UL;
        if (hitAddr < 0x10000UL || hitAddr >= MaxUserAddr) return false;
        if (patchOffset >= 0)
        {
            ulong add = (ulong)patchOffset;
            if (add >= MaxUserAddr || hitAddr >= MaxUserAddr - add) return false;
            siteAddr = hitAddr + add;
        }
        else
        {
            ulong sub = (ulong)(-(long)patchOffset);
            if (hitAddr < sub || hitAddr - sub < 0x10000UL) return false;
            siteAddr = hitAddr - sub;
        }
        return siteAddr >= 0x10000UL && siteAddr < MaxUserAddr;
    }

    bool IntersectsAnyActiveSite(ulong siteAddr, int len, IEnumerable<AppliedSite>? pending = null)
    {
        if (len <= 0 || siteAddr > ulong.MaxValue - (ulong)len) return true;
        ulong siteEnd = siteAddr + (ulong)len;
        static bool Overlaps(ulong aStart, ulong aEnd, AppliedSite existing)
        {
            ulong bStart = existing.TargetAddress;
            ulong bLen = (ulong)existing.OriginalBytes.Length;
            ulong bEnd = bStart <= ulong.MaxValue - bLen ? bStart + bLen : ulong.MaxValue;
            return aStart < bEnd && bStart < aEnd;
        }
        lock (gate)
        {
            foreach (var p in activePatches.Values)
                foreach (var s in p.Sites)
                    if (Overlaps(siteAddr, siteEnd, s)) return true;
            foreach (var d in deployedNamedCaves.Values)
                if (Overlaps(siteAddr, siteEnd, d.Site)) return true;
        }
        if (pending != null)
        {
            foreach (var s in pending)
                if (Overlaps(siteAddr, siteEnd, s)) return true;
        }
        return false;
    }

    bool EnsureProcessBinding(IMemorySource memory)
    {
        bool switched;
        lock (gate)
            switched = boundProcessId != memory.ProcessId || boundStartTicks != memory.StartTicks;
        if (!switched) return true;

        // Best-effort lossless restore of any live patches/caves in the previously bound process before rebinding
        RestoreTrackedByBoundProcessCore();

        lock (gate)
        {
            // If RestoreTrackedByBoundProcessCore preserved unrestored sites on a still-live previous process, fail closed.
            if (activePatches.Count > 0 || deployedNamedCaves.Count > 0)
                return false;
            activeCaveSlots.Clear();
            boundProcessId = memory.ProcessId;
            boundStartTicks = memory.StartTicks;
            return true;
        }
    }

    int RestoreTrackedByBoundProcessCore()
    {
        int prevPid;
        long prevTicks;
        ActivePatch[] snapshot;
        DeployedNamedCave[] namedSnapshot;
        lock (gate)
        {
            prevPid = boundProcessId;
            prevTicks = boundStartTicks;
            snapshot = activePatches.Values.ToArray();
            namedSnapshot = deployedNamedCaveOrder
                .Select(name => deployedNamedCaves.TryGetValue(name, out var d) ? d : null)
                .Where(d => d != null)
                .Cast<DeployedNamedCave>()
                .ToArray();
        }
        if (prevPid <= 0 || (snapshot.Length == 0 && namedSnapshot.Length == 0))
        {
            lock (gate)
            {
                activePatches.Clear();
                deployedNamedCaves.Clear();
                deployedNamedCaveOrder.Clear();
                activeCaveSlots.Clear();
            }
            return 0;
        }

        nint hProc = OpenVerifiedProcess(prevPid, prevTicks);
        if (hProc == 0)
        {
            // Bound process has exited or PID was reused — safe to clear stale tracking maps.
            lock (gate)
            {
                activePatches.Clear();
                deployedNamedCaves.Clear();
                deployedNamedCaveOrder.Clear();
                activeCaveSlots.Clear();
                boundProcessId = 0;
                boundStartTicks = 0;
            }
            return 0;
        }

        int restored = 0;
        var failedPatches = new List<ActivePatch>();
        var failedNamed = new List<DeployedNamedCave>();
        try
        {
            for (int i = namedSnapshot.Length - 1; i >= 0; i--)
            {
                var site = namedSnapshot[i].Site;
                bool wroteBack = RestoreBytesOnly(hProc, site.TargetAddress, site.OriginalBytes);
                var verifyBuf = new byte[site.OriginalBytes.Length];
                bool verified = wroteBack
                    && ReadProcessMemory(hProc, (nuint)site.TargetAddress, verifyBuf, (nuint)verifyBuf.Length, out nuint vRead)
                    && vRead == (nuint)verifyBuf.Length
                    && verifyBuf.AsSpan().SequenceEqual(site.OriginalBytes);
                if (verified)
                {
                    FreeCave(hProc, boundProcessId, site.CaveAddress, site.CaveSize);
                    restored++;
                }
                else
                {
                    failedNamed.Add(namedSnapshot[i]);
                }
            }
            foreach (var p in snapshot)
            {
                var remainingSites = new List<AppliedSite>();
                for (int i = p.Sites.Count - 1; i >= 0; i--)
                {
                    var site = p.Sites[i];
                    bool wroteBack = RestoreBytesOnly(hProc, site.TargetAddress, site.OriginalBytes);
                    var verifyBuf = new byte[site.OriginalBytes.Length];
                    bool verified = wroteBack
                        && ReadProcessMemory(hProc, (nuint)site.TargetAddress, verifyBuf, (nuint)verifyBuf.Length, out nuint vRead)
                        && vRead == (nuint)verifyBuf.Length
                        && verifyBuf.AsSpan().SequenceEqual(site.OriginalBytes);
                    if (verified)
                    {
                        FreeCave(hProc, boundProcessId, site.CaveAddress, site.CaveSize);
                    }
                    else
                    {
                        remainingSites.Add(site);
                    }
                }
                if (remainingSites.Count == 0) restored++;
                else
                {
                    remainingSites.Reverse();
                    failedPatches.Add(p with { Sites = remainingSites });
                }
            }
        }
        finally
        {
            CloseHandle(hProc);
            lock (gate)
            {
                activePatches.Clear();
                foreach (var fp in failedPatches) activePatches[fp.EntryId] = fp;
                deployedNamedCaves.Clear();
                deployedNamedCaveOrder.Clear();
                failedNamed.Reverse();
                foreach (var fn in failedNamed)
                {
                    deployedNamedCaves[fn.CaveName] = fn;
                    deployedNamedCaveOrder.Add(fn.CaveName);
                }
                foreach (string staleKey in activeCaveSlots
                    .Where(kv => !deployedNamedCaves.ContainsKey(kv.Value.OwnerCaveName))
                    .Select(kv => kv.Key)
                    .ToArray())
                {
                    activeCaveSlots.Remove(staleKey);
                }
                if (activePatches.Count == 0 && deployedNamedCaves.Count == 0)
                {
                    boundProcessId = 0;
                    boundStartTicks = 0;
                }
            }
        }
        return restored;
    }

    static bool RestoreBytesOnly(nint hProc, ulong targetAddr, byte[] originalBytes)
    {
        bool ok = false;
        if (VirtualProtectEx(hProc, (nuint)targetAddr, (nuint)originalBytes.Length, PAGE_EXECUTE_READWRITE, out uint oldProtect))
        {
            ok = WriteProcessMemory(hProc, (nuint)targetAddr, originalBytes, (nuint)originalBytes.Length, out nuint w)
                && w == (nuint)originalBytes.Length;
            FlushInstructionCache(hProc, (nuint)targetAddr, (nuint)originalBytes.Length);
            VirtualProtectEx(hProc, (nuint)targetAddr, (nuint)originalBytes.Length, oldProtect, out _);
        }
        return ok;
    }

    static void FreeCave(nint hProc, int targetPid, ulong caveAddr, uint caveSize = 4096u)
    {
        if (caveAddr != 0)
            CodeCaveDrainer.TryDrainAndFreeCave(hProc, targetPid, caveAddr, caveSize);
    }

    static bool RestoreRaw(nint hProc, int targetPid, ulong targetAddr, byte[] originalBytes, ulong caveAddr, uint caveSize = 4096u)
    {
        bool ok = RestoreBytesOnly(hProc, targetAddr, originalBytes);
        if (!ok) return false;
        var verifyBuf = new byte[originalBytes.Length];
        bool verified = ReadProcessMemory(hProc, (nuint)targetAddr, verifyBuf, (nuint)verifyBuf.Length, out nuint vRead)
            && vRead == (nuint)verifyBuf.Length
            && verifyBuf.AsSpan().SequenceEqual(originalBytes);
        // NEVER free cave memory if original bytes failed readback verification or a thread RIP still points inside the cave!
        if (verified) FreeCave(hProc, targetPid, caveAddr, caveSize);
        return verified;
    }

    static ulong AllocateNearCodeCave(nint hProc, ulong nearAddr, int size)
    {
        const ulong Granularity = 0x10000UL;
        const ulong MaxSpan = 0x70000000UL;
        ulong aligned = nearAddr & ~(Granularity - 1);

        for (ulong step = Granularity; step <= MaxSpan; step += Granularity)
        {
            if (aligned > step + 0x10000UL)
            {
                ulong low = aligned - step;
                nuint allocLow = VirtualAllocEx(hProc, (nuint)low, (nuint)size, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
                if (allocLow != 0) return (ulong)allocLow;
            }
            ulong high = aligned + step;
            if (high < 0x00007FFFFFFF0000UL)
            {
                nuint allocHigh = VirtualAllocEx(hProc, (nuint)high, (nuint)size, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
                if (allocHigh != 0) return (ulong)allocHigh;
            }
        }
        return 0;
    }

    static bool ReadChunkWithFallback(IMemorySource memory, ulong addr, byte[] buf, int count, List<(int Start, int Length)> readableSpans)
    {
        if (memory.Read(addr, buf, count))
        {
            readableSpans.Add((0, count));
            return true;
        }
        int page = Environment.SystemPageSize;
        var pageBuf = new byte[page];
        int runStart = -1;
        int runLen = 0;
        for (int off = 0; off < count;)
        {
            int intoPage = (int)((addr + (ulong)off) % (ulong)page);
            int take = Math.Min(page - intoPage, count - off);
            if (memory.Read(addr + (ulong)off, pageBuf, take))
            {
                Buffer.BlockCopy(pageBuf, 0, buf, off, take);
                if (runStart < 0) { runStart = off; runLen = take; }
                else runLen += take;
            }
            else if (runStart >= 0)
            {
                readableSpans.Add((runStart, runLen));
                runStart = -1;
                runLen = 0;
            }
            off += take;
        }
        if (runStart >= 0)
            readableSpans.Add((runStart, runLen));
        return readableSpans.Count > 0;
    }

    static bool VerifyPattern(ReadOnlySpan<byte> window, ParsedAobPattern pat)
    {
        for (int i = 0; i < pat.Bytes.Length; i++)
        {
            if (pat.Mask[i] != 0 && window[i] != pat.Bytes[i])
                return false;
        }
        return true;
    }

    public void Dispose()
    {
        lock (opGate)
        {
            RestoreTrackedByBoundProcessCore();
            lock (gate)
            {
                activePatches.Clear();
                deployedNamedCaves.Clear();
                deployedNamedCaveOrder.Clear();
                activeCaveSlots.Clear();
                boundProcessId = 0;
                boundStartTicks = 0;
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nuint VirtualAllocEx(nint process, nuint address, nuint size, uint allocType, uint protect);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool VirtualFreeEx(nint process, nuint address, nuint size, uint freeType);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool VirtualProtectEx(nint process, nuint address, nuint size, uint newProtect, out uint oldProtect);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadProcessMemory(nint process, nuint address, byte[] buffer, nuint size, out nuint bytesRead);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool WriteProcessMemory(nint process, nuint address, byte[] buffer, nuint size, out nuint written);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool FlushInstructionCache(nint process, nuint baseAddress, nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(nint handle, uint milliseconds);
}
