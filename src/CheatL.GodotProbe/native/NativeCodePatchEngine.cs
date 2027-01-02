// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using CheatL.Core;

namespace CheatL.GodotProbe;

internal enum NativeWriteInstructionKind
{
    Unknown = 0,
    FloatStore,
    IntStore,
    IntSubOrDec,
    IntAddOrInc,
    AtomicModify
}

internal enum WriteOperandKind
{
    None = 0,
    IntRegStore,     // [REX?] 89 [ModRM...]
    IntImm32Store,   // [REX?] C7 /0 [ModRM...] imm32
    IntModifyMem,    // [REX?] 01/29/81/83/FF [ModRM...] (add/sub/inc/dec [mem])
    FloatSseStore,   // F3/F2 [REX?] 0F 11 [ModRM...]
    FloatVex2Store,  // C5 vex1 11 [ModRM...]
    FloatVex3Store,  // C4 vex1 vex2 11 [ModRM...]
    XmmIntStore      // 66 [REX?] 0F 7E [ModRM...] (movd/movq [mem], xmm)
}

internal sealed record WriteOperandInfo(
    WriteOperandKind Kind,
    byte Rex,
    byte Prefix,
    byte Vex1,
    byte Vex2,
    byte[] MemModRmTail,
    byte[] ImmBytes,
    bool UsesRspBase,
    bool IsRipRelative);

internal sealed record CapturedWriteInstruction(
    string ModuleName,
    ulong Rva,
    ulong Address,
    byte[] OriginalBytes,
    NativeWriteInstructionKind Kind,
    string Summary,
    bool CanSafeNop,
    bool CanNearDetour,
    bool CanNonDecreasingDetour = false,
    byte[]? TrailingStolenBytes = null,
    WriteOperandInfo? Operand = null,
    bool CanFixedValueDetour = false,
    bool TrailingEndsWithRet = false,
    int TrailingPaddingBytes = 0,
    bool ArithmeticFlagsLiveAfter = false);

internal sealed record CodePatchResult(
    bool Applied,
    bool Verified,
    string Message,
    ulong Address = 0,
    ulong CodeCaveAddress = 0);

/// <summary>
/// A verified conditional jump immediately preceding a resource-spending write instruction that gates
/// affordability (e.g. <c>cmp [rcx+0x20], eax; jb .not_enough; sub [rcx+0x20], eax</c>).
/// Patching it to NOP (or unconditional JMP when jumping into the afford path) implements reversible
/// zero-cost build/craft/upgrade/research bypasses.
/// </summary>
internal sealed record CapturedCostBranch(
    string ModuleName,
    ulong Rva,
    ulong BranchAddress,
    byte[] OriginalBytes,
    byte[] ReplacementBytes,
    string ComparisonSummary,
    string BranchSummary,
    bool IsFallthroughAfford);

/// <summary>
/// Generic x64 hardware-breakpoint post-write RIP analyzer.
/// On Intel/AMD x64, a DR0-DR3 data write breakpoint is a trap whose captured RIP points to the instruction
/// immediately AFTER the writing instruction. This analyzer decodes the exact writing instruction ending at
/// postWriteRip inside a verified executable module section, classifying standard scalar/float/atomic stores.
/// </summary>
internal static class NativeX64WriteInstructionAnalyzer
{
    const int LookbackBytes = 64;
    const int LookaheadBytes = 32;

    internal static CapturedWriteInstruction? AnalyzeAtPostWriteRip(IMemorySource source, ulong postWriteRip)
    {
        if (postWriteRip < 0x10000UL || postWriteRip >= 0x00007FFFFFFFFFFFUL)
            return null;

        // Verify postWriteRip lies inside a loaded module (and executable section when PE layout is readable)
        ModuleInfo? ownerMod = null;
        foreach (var mod in source.Modules)
        {
            if (postWriteRip >= mod.Address && postWriteRip < mod.Address + (ulong)mod.Length)
            {
                ownerMod = mod;
                break;
            }
        }
        if (ownerMod is not null)
        {
            var layout = NativePeRttiDiscovery.TryReadPeLayout(source, ownerMod);
            if (layout is not null)
            {
                var execSecs = layout.Sections.Where(s => (s.Characteristics & 0x20000000U) != 0).ToArray();
                if (execSecs.Length > 0 && !execSecs.Any(s =>
                    postWriteRip > ownerMod.Address + s.VirtualAddress
                    && postWriteRip <= ownerMod.Address + s.VirtualAddress + s.VirtualSize))
                    return null;
            }
        }
        else if (source is NativeMemorySource && !IsExecutableLivePage(source.ProcessId, postWriteRip - 1))
        {
            return null;
        }

        ulong modBase = ownerMod?.Address ?? (postWriteRip & ~0xFFFUL);
        string modName = ownerMod?.Name ?? "jit";
        ulong safeFloor = ownerMod?.Address ?? (postWriteRip & ~0xFFFUL);
        int back = (int)Math.Min((ulong)LookbackBytes, postWriteRip - safeFloor);
        if (back < 2) back = LookbackBytes; // instruction crossed from previous mapped page
        ulong windowStart = postWriteRip - (ulong)back;
        var buf = new byte[back];
        if (!source.Read(windowStart, buf, buf.Length))
        {
            // Fallback: shrink to bytes within the current 4 KiB page
            int pageBack = (int)Math.Min((ulong)LookbackBytes, postWriteRip - (postWriteRip & ~0xFFFUL));
            if (pageBack < 2) return null;
            windowStart = postWriteRip - (ulong)pageBack;
            buf = new byte[pageBack];
            if (!source.Read(windowStart, buf, buf.Length)) return null;
        }

        byte[] afterBuf = [];
        var probeAfter = new byte[LookaheadBytes];
        if (source.Read(postWriteRip, probeAfter, probeAfter.Length))
            afterBuf = probeAfter;
        else
        {
            var probeShort = new byte[12];
            if (source.Read(postWriteRip, probeShort, probeShort.Length))
                afterBuf = probeShort;
        }

        return AnalyzeWindowEndingAtPostWrite(buf, windowStart, modName, modBase, afterBuf, requireKnownAfterForFlagCheck: true);
    }

    /// <summary>
    /// Decodes ANY x64 read or write instruction ending at <paramref name="postAccessRip"/> using Iced.Intel,
    /// supporting CE-style "Find out what accesses this address" (DR7 R/W=11) even for pure load/compare instructions.
    /// </summary>
    internal static CapturedWriteInstruction? AnalyzeAccessAtPostRip(IMemorySource source, ulong postAccessRip)
    {
        // Prefer full write-patch classification when the accessing instruction is also a known write instruction
        var writeMatch = AnalyzeAtPostWriteRip(source, postAccessRip);
        if (writeMatch != null) return writeMatch;

        if (postAccessRip < 0x10000UL || postAccessRip >= 0x00007FFFFFFFFFFFUL)
            return null;

        ModuleInfo? ownerMod = null;
        foreach (var mod in source.Modules)
        {
            if (postAccessRip >= mod.Address && postAccessRip < mod.Address + (ulong)mod.Length)
            {
                ownerMod = mod;
                break;
            }
        }
        ulong modBase = ownerMod?.Address ?? (postAccessRip & ~0xFFFUL);
        string modName = ownerMod?.Name ?? "jit";
        ulong safeFloor = ownerMod?.Address ?? (postAccessRip & ~0xFFFUL);
        int back = (int)Math.Min((ulong)LookbackBytes, postAccessRip - safeFloor);
        if (back < 2) back = Math.Min(15, (int)Math.Min(15UL, postAccessRip));
        ulong winStart = postAccessRip - (ulong)back;
        var buf = new byte[back];
        if (!source.Read(winStart, buf, buf.Length))
        {
            int pageBack = (int)Math.Min((ulong)LookbackBytes, postAccessRip - (postAccessRip & ~0xFFFUL));
            if (pageBack < 2) return null;
            winStart = postAccessRip - (ulong)pageBack;
            buf = new byte[pageBack];
            if (!source.Read(winStart, buf, buf.Length)) return null;
        }

        return AnalyzeAccessWindowEndingAtPostRip(buf, winStart, modName, modBase);
    }

    internal static CapturedWriteInstruction? AnalyzeAccessWindowEndingAtPostRip(
        ReadOnlySpan<byte> window,
        ulong winStart,
        string modName,
        ulong modBase)
    {
        if (window.Length < 2) return null;
        int end = window.Length;
        ulong postAccessRip = winStart + (ulong)end;

        var formatter = new Iced.Intel.IntelFormatter();
        formatter.Options.HexPrefix = "0x";
        formatter.Options.HexSuffix = null;
        var output = new Iced.Intel.StringOutput();

        CapturedWriteInstruction? best = null;
        int bestScore = int.MinValue;
        int earliest = Math.Max(0, end - 15);
        for (int start = earliest; start <= end - 2; start++)
        {
            var slice = window[start..end].ToArray();
            ulong ip = winStart + (ulong)start;
            var dec = Iced.Intel.Decoder.Create(64, new Iced.Intel.ByteArrayCodeReader(slice), ip);
            dec.Decode(out var insn);
            if (insn.IsInvalid || insn.Length <= 0) continue;
            if (ip + (ulong)insn.Length != postAccessRip) continue;

            bool touchesMem = false;
            for (int op = 0; op < insn.OpCount; op++)
            {
                if (insn.GetOpKind(op) == Iced.Intel.OpKind.Memory)
                {
                    touchesMem = true;
                    break;
                }
            }
            if (!touchesMem) continue;

            var (converged, fromStart) = ScoreForwardSynchronization(window, start, winStart);
            int score = (fromStart ? 2000 : 0) + Math.Min(converged, 24) * 50 + insn.Length * 10;
            if (score > bestScore)
            {
                bestScore = score;
                output.Reset();
                formatter.Format(insn, output);
                string disasm = output.ToStringAndReset();
                best = new CapturedWriteInstruction(
                    ModuleName: modName,
                    Rva: ip >= modBase ? ip - modBase : 0,
                    Address: ip,
                    OriginalBytes: slice,
                    Kind: NativeWriteInstructionKind.Unknown,
                    Summary: $"只读访问：{disasm}",
                    CanSafeNop: false,
                    CanNearDetour: false,
                    CanNonDecreasingDetour: false,
                    CanFixedValueDetour: false);
            }
        }
        return best;
    }

    /// <summary>
    /// Scores how many distinct preceding byte anchors in <paramref name="window"/>[0..targetStart] synchronize
    /// forward and terminate at the exact byte boundary <paramref name="targetStart"/> (Kruskal-count x64 sync),
    /// plus whether the earliest code byte after any inter-function padding (0xCC/0x00) converges on targetStart.
    /// Prevents backward-greedy suffix decoding from absorbing a preceding instruction's trailing 0x48/0x66/0xF3 byte
    /// as a spurious prefix while also preventing spurious inner-displacement tail matches.
    /// </summary>
    internal static (int ConvergedAnchors, bool FromCodeStart) ScoreForwardSynchronization(
        ReadOnlySpan<byte> window,
        int targetStart,
        ulong windowStart)
    {
        if (targetStart <= 0) return (0, false);

        byte[] prefixArr = window[..targetStart].ToArray();
        // Find the start of the active code block (skip any leading 0xCC int3 or 0x00 padding runs)
        int codeStart = 0;
        for (int i = targetStart - 1; i >= 0; i--)
        {
            if (prefixArr[i] == 0xCC || (i > 0 && prefixArr[i] == 0x00 && prefixArr[i - 1] == 0x00))
            {
                codeStart = i + 1;
                break;
            }
        }
        if (codeStart >= targetStart) return (0, false);

        int converged = 0;
        bool fromCodeStart = false;

        for (int anchor = codeStart; anchor < targetStart; anchor++)
        {
            var reader = new Iced.Intel.ByteArrayCodeReader(prefixArr, anchor, targetStart - anchor);
            var dec = Iced.Intel.Decoder.Create(64, reader, windowStart + (ulong)anchor);
            int cur = anchor;
            int insnCount = 0;
            bool valid = true;

            while (cur < targetStart)
            {
                dec.Decode(out var insn);
                if (insn.IsInvalid || insn.Length <= 0 || cur + insn.Length > targetStart)
                {
                    valid = false;
                    break;
                }
                if (insn.Mnemonic is Iced.Intel.Mnemonic.Add && insn.Length == 2
                    && prefixArr[cur] == 0x00 && prefixArr[cur + 1] == 0x00)
                {
                    valid = false;
                    break;
                }
                if (insn.Mnemonic is Iced.Intel.Mnemonic.Int3 or Iced.Intel.Mnemonic.Ud2 or Iced.Intel.Mnemonic.Hlt
                    or Iced.Intel.Mnemonic.In or Iced.Intel.Mnemonic.Out or Iced.Intel.Mnemonic.Insb
                    or Iced.Intel.Mnemonic.Outsb or Iced.Intel.Mnemonic.Cli or Iced.Intel.Mnemonic.Sti)
                {
                    valid = false;
                    break;
                }
                cur += insn.Length;
                insnCount++;
            }

            if (valid && cur == targetStart && insnCount > 0)
            {
                converged++;
                if (anchor == codeStart)
                    fromCodeStart = true;
            }
        }
        return (converged, fromCodeStart);
    }

    static bool IsExecutableLivePage(int processId, ulong address)
    {
        IntPtr hProc = OpenProcess(0x0400, false, processId); // PROCESS_QUERY_INFORMATION
        if (hProc == IntPtr.Zero) return false;
        try
        {
            if (VirtualQueryEx(hProc, (IntPtr)address, out var mbi, (UIntPtr)Marshal.SizeOf<MemoryBasicInformation>()) == UIntPtr.Zero)
                return false;
            uint prot = mbi.Protect & 0xFFu;
            return mbi.State == 0x1000u && prot is 0x10u or 0x20u or 0x40u or 0x80u;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MemoryBasicInformation
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public ushort Reserved;
        public UIntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern UIntPtr VirtualQueryEx(IntPtr hProcess, IntPtr lpAddress, out MemoryBasicInformation lpBuffer, UIntPtr dwLength);

    internal static bool AreArithmeticFlagsLiveAfter(ReadOnlySpan<byte> afterWrite, bool conservativeWhenEmpty = false)
    {
        if (afterWrite.IsEmpty)
            return conservativeWhenEmpty;

        const Iced.Intel.RflagsBits ArithMask =
            Iced.Intel.RflagsBits.CF | Iced.Intel.RflagsBits.PF | Iced.Intel.RflagsBits.AF |
            Iced.Intel.RflagsBits.ZF | Iced.Intel.RflagsBits.SF | Iced.Intel.RflagsBits.OF;
        Iced.Intel.RflagsBits live = ArithMask;
        byte[] bytes = afterWrite.ToArray();
        var dec = Iced.Intel.Decoder.Create(64, new Iced.Intel.ByteArrayCodeReader(bytes), 0x10000UL);
        int ip = 0;
        for (int step = 0; step < 8 && ip < bytes.Length; step++)
        {
            dec.Decode(out var insn);
            if (insn.IsInvalid || insn.Length <= 0 || ip + insn.Length > bytes.Length)
                return true; // Fail closed: unreadable/truncated instruction might read flags.
            ip += insn.Length;

            if ((insn.RflagsRead & live) != Iced.Intel.RflagsBits.None)
                return true; // Subsequent instruction consumes arithmetic flags produced by IntModifyMem!

            live &= ~(insn.RflagsWritten | insn.RflagsCleared | insn.RflagsSet | insn.RflagsUndefined);
            if (live == Iced.Intel.RflagsBits.None)
                return false; // All arithmetic flags overwritten before any read.

            if (insn.FlowControl == Iced.Intel.FlowControl.Return)
                return false; // Windows x64 ABI: arithmetic EFLAGS are volatile across return.
            if (insn.FlowControl != Iced.Intel.FlowControl.Next)
                return true; // Branch/call target unknown: fail closed.
        }
        return conservativeWhenEmpty && live != Iced.Intel.RflagsBits.None;
    }

    /// <summary>
    /// Pure-buffer entry point (used both live and in synthetic unit tests): finds the exact x64 memory-write
    /// instruction ending at windowStart + window.Length.
    /// </summary>
    internal static CapturedWriteInstruction? AnalyzeWindowEndingAtPostWrite(
        ReadOnlySpan<byte> window,
        ulong windowStart,
        string moduleName,
        ulong moduleBase,
        ReadOnlySpan<byte> afterWrite = default,
        bool requireKnownAfterForFlagCheck = false)
    {
        if (window.Length < 2) return null;
        int end = window.Length;

        CapturedWriteInstruction? best = null;
        int bestScore = -1;

        // Try every candidate instruction start offset [end - 15 .. end - 2] and decode forward strictly to `end`.
        int earliest = Math.Max(0, end - 15);
        for (int start = earliest; start <= end - 2; start++)
        {
            if (!TryDecodeMemoryWriteInstruction(window[start..end], out var decoded))
                continue;
            if (decoded.Length != end - start)
                continue;

            // Prefer candidates whose start offset is synchronized by a valid forward x64 instruction stream
            // (prevents absorbing a preceding instruction's trailing 0x48/0x66/0xF3 byte as a fake prefix).
            var (converged, fromStart) = ScoreForwardSynchronization(window, start, windowStart);
            int syncBonus = (fromStart ? 2000 : 0) + Math.Min(converged, 24) * 50;
            int score = syncBonus + decoded.Length * 10 + (decoded.HasPrefix ? 25 : 0) + (decoded.IsRipRelative ? 0 : 5);
            if (score > bestScore)
            {
                bestScore = score;
                ulong addr = windowStart + (ulong)start;
                ulong rva = addr >= moduleBase ? addr - moduleBase : 0;
                byte[] orig = window[start..end].ToArray();
                bool canNop = orig.Length is >= 2 and <= 15;

                byte[] trailingStolen = [];
                bool trailingEndsWithRet = false;
                int trailingPaddingBytes = 0;
                bool canRelocateRip = decoded.IsRipRelative
                    && orig.Length >= 5
                    && decoded.Operand is { Kind: not WriteOperandKind.None, MemModRmTail.Length: 5 };
                bool canDetour = (!decoded.IsRipRelative && orig.Length >= 5) || canRelocateRip;
                if (!canDetour && !decoded.IsRipRelative && orig.Length < 5 && afterWrite.Length > 0)
                {
                    if (TryStealSafeTrailingInstructions(afterWrite, 5 - orig.Length, out var stolen))
                    {
                        trailingStolen = stolen;
                        canDetour = true;
                    }
                    else if (TryStealTrailingThroughRet(afterWrite, 5 - orig.Length, out var stolenRet, out int padBytes))
                    {
                        trailingStolen = stolenRet;
                        trailingEndsWithRet = true;
                        trailingPaddingBytes = padBytes;
                        canDetour = true;
                    }
                }

                bool operandDetourable = decoded.Operand is { Kind: not WriteOperandKind.None, UsesRspBase: false }
                    && (!decoded.IsRipRelative || canRelocateRip);
                bool flagsLiveAfter = decoded.Operand?.Kind == WriteOperandKind.IntModifyMem
                    && AreArithmeticFlagsLiveAfter(afterWrite, conservativeWhenEmpty: requireKnownAfterForFlagCheck);

                bool canNonDec = decoded.Kind == NativeWriteInstructionKind.IntSubOrDec
                    ? canNop && !flagsLiveAfter
                    : canDetour && operandDetourable && decoded.Operand?.Kind != WriteOperandKind.IntModifyMem;
                bool canFixed = canDetour && operandDetourable && !flagsLiveAfter;

                best = new CapturedWriteInstruction(
                    moduleName, rva, addr, orig, decoded.Kind, decoded.Summary,
                    canNop, canDetour, canNonDec, trailingStolen, decoded.Operand, canFixed,
                    trailingEndsWithRet, trailingPaddingBytes, flagsLiveAfter);
            }
        }

        return best;
    }

    readonly record struct DecodedWrite(
        int Length,
        NativeWriteInstructionKind Kind,
        string Summary,
        bool HasPrefix,
        bool IsRipRelative,
        WriteOperandInfo? Operand = null);

    static bool TryDecodeMemoryWriteInstruction(ReadOnlySpan<byte> code, out DecodedWrite result)
    {
        if (TryDecodeKnownMemoryWriteInstruction(code, out result))
            return true;
        return TryDecodeWriteWithIcedFallback(code, out result);
    }

    static bool TryDecodeKnownMemoryWriteInstruction(ReadOnlySpan<byte> code, out DecodedWrite result)
    {
        result = default;
        if (code.Length < 2) return false;

        int ip = 0;
        bool hasLock = false;
        bool has66 = false;
        byte repPrefix = 0; // F2 or F3
        bool hasSegOrOther = false;
        bool hasPrefix = false;

        // 1. Legacy prefixes
        while (ip < code.Length && ip < 4)
        {
            byte b = code[ip];
            if (b == 0xF0) { hasLock = true; hasPrefix = true; ip++; }
            else if (b is 0xF2 or 0xF3) { repPrefix = b; hasPrefix = true; ip++; }
            else if (b == 0x66) { has66 = true; hasPrefix = true; ip++; }
            else if (b is 0x26 or 0x2E or 0x36 or 0x3E or 0x64 or 0x65 or 0x67) { hasSegOrOther = true; hasPrefix = true; ip++; }
            else break;
        }
        if (ip >= code.Length) return false;

        // 2. VEX 2-byte (C5) or 3-byte (C4) for vmovss/vmovsd [mem], xmm
        if (code[ip] == 0xC5 && !hasLock && !has66 && repPrefix == 0)
        {
            if (ip + 3 >= code.Length) return false;
            byte vex1 = code[ip + 1];
            byte pp = (byte)(vex1 & 3); // 2=F3 (vmovss), 3=F2 (vmovsd)
            ip += 2;
            byte opc = code[ip++];
            if (opc != 0x11 || pp is not (2 or 3)) return false;
            int tailStart = ip;
            if (!DecodeMemModRm(code, ref ip, rexB: false, out _, out bool ripRel, out bool usesRsp)) return false;
            var opInfo = !hasSegOrOther
                ? new WriteOperandInfo(WriteOperandKind.FloatVex2Store, 0, pp, vex1, 0, code[tailStart..ip].ToArray(), [], usesRsp, ripRel)
                : null;
            result = new(ip, NativeWriteInstructionKind.FloatStore, pp == 2 ? "vmovss [mem], xmm" : "vmovsd [mem], xmm", true, ripRel, opInfo);
            return true;
        }
        if (code[ip] == 0xC4 && !hasLock && !has66 && repPrefix == 0)
        {
            if (ip + 4 >= code.Length) return false;
            byte vex1 = code[ip + 1];
            byte vex2 = code[ip + 2];
            byte map = (byte)(vex1 & 0x1F);
            byte pp = (byte)(vex2 & 3);
            bool vexRexB = (vex1 & 0x20) == 0;
            ip += 3;
            byte opc = code[ip++];
            if (map != 1 || opc != 0x11 || pp is not (2 or 3)) return false;
            int tailStart = ip;
            if (!DecodeMemModRm(code, ref ip, rexB: vexRexB, out _, out bool ripRel, out bool usesRsp)) return false;
            var opInfo = !hasSegOrOther
                ? new WriteOperandInfo(WriteOperandKind.FloatVex3Store, 0, pp, vex1, vex2, code[tailStart..ip].ToArray(), [], usesRsp, ripRel)
                : null;
            result = new(ip, NativeWriteInstructionKind.FloatStore, pp == 2 ? "vmovss [mem], xmm" : "vmovsd [mem], xmm", true, ripRel, opInfo);
            return true;
        }

        // 3. Optional REX prefix (40..4F)
        byte rex = 0;
        bool rexW = false;
        bool rexB = false;
        if (code[ip] is >= 0x40 and <= 0x4F)
        {
            rex = code[ip];
            rexW = (rex & 8) != 0;
            rexB = (rex & 1) != 0;
            hasPrefix = true;
            ip++;
            if (ip >= code.Length) return false;
        }

        byte op = code[ip++];
        if (op == 0x0F)
        {
            if (ip >= code.Length) return false;
            byte op2 = code[ip++];
            // movss/movsd [mem], xmm (F3/F2 0F 11)
            if (op2 == 0x11 && repPrefix is 0xF3 or 0xF2 && !hasLock)
            {
                int tailStart = ip;
                if (!DecodeMemModRm(code, ref ip, rexB, out _, out bool ripRel, out bool usesRsp)) return false;
                var opInfo = !hasSegOrOther && !has66
                    ? new WriteOperandInfo(WriteOperandKind.FloatSseStore, rex, repPrefix, 0, 0, code[tailStart..ip].ToArray(), [], usesRsp, ripRel)
                    : null;
                result = new(ip, NativeWriteInstructionKind.FloatStore, repPrefix == 0xF3 ? "movss [mem], xmm" : "movsd [mem], xmm", hasPrefix, ripRel, opInfo);
                return true;
            }
            // movd/movq [mem], xmm (66 0F 7E)
            if (op2 == 0x7E && has66 && !hasLock)
            {
                int tailStart = ip;
                if (!DecodeMemModRm(code, ref ip, rexB, out _, out bool ripRel, out bool usesRsp)) return false;
                var opInfo = !hasSegOrOther
                    ? new WriteOperandInfo(WriteOperandKind.XmmIntStore, rex, 0x66, 0, 0, code[tailStart..ip].ToArray(), [], usesRsp, ripRel)
                    : null;
                result = new(ip, NativeWriteInstructionKind.IntStore, rexW ? "movq [mem], xmm" : "movd [mem], xmm", hasPrefix, ripRel, opInfo);
                return true;
            }
            // lock xadd [mem], reg (0F C0 / 0F C1) or cmpxchg (0F B0 / 0F B1)
            if (op2 is 0xC0 or 0xC1 or 0xB0 or 0xB1)
            {
                if (!DecodeMemModRm(code, ref ip, rexB, out _, out bool ripRel, out _)) return false;
                string mn = op2 is 0xC0 or 0xC1 ? "xadd [mem], reg" : "cmpxchg [mem], reg";
                result = new(ip, NativeWriteInstructionKind.AtomicModify, hasLock ? "lock " + mn : mn, hasPrefix, ripRel);
                return true;
            }
            return false;
        }

        if (repPrefix != 0) return false;

        // mov [mem], r8/r16/r32/r64 (88 / 89)
        if (op is 0x88 or 0x89 && !hasLock)
        {
            int tailStart = ip;
            if (!DecodeMemModRm(code, ref ip, rexB, out _, out bool ripRel, out bool usesRsp)) return false;
            var opInfo = op == 0x89 && !has66 && !hasSegOrOther
                ? new WriteOperandInfo(WriteOperandKind.IntRegStore, rex, 0, 0, 0, code[tailStart..ip].ToArray(), [], usesRsp, ripRel)
                : null;
            result = new(ip, NativeWriteInstructionKind.IntStore, op == 0x88 ? "mov byte [mem], r8" : (rexW ? "mov qword [mem], r64" : "mov [mem], reg"), hasPrefix, ripRel, opInfo);
            return true;
        }
        // mov [mem], imm8 (C6 /0) or imm16/imm32 (C7 /0)
        if (op is 0xC6 or 0xC7 && !hasLock)
        {
            int tailStart = ip;
            if (!DecodeMemModRm(code, ref ip, rexB, out int regOp, out bool ripRel, out bool usesRsp) || regOp != 0) return false;
            int tailEnd = ip;
            int immBytes = op == 0xC6 ? 1 : (has66 && !rexW ? 2 : 4);
            if (ip + immBytes > code.Length) return false;
            byte[] imm = code[ip..(ip + immBytes)].ToArray();
            ip += immBytes;
            var opInfo = op == 0xC7 && !has66 && !hasSegOrOther
                ? new WriteOperandInfo(WriteOperandKind.IntImm32Store, rex, 0, 0, 0, code[tailStart..tailEnd].ToArray(), imm, usesRsp, ripRel)
                : null;
            result = new(ip, NativeWriteInstructionKind.IntStore, "mov [mem], imm", hasPrefix, ripRel, opInfo);
            return true;
        }
        // add/sub [mem], reg (00/01 add, 28/29 sub) — reject bare 00 00 (zero-pad / upper bytes of disp32)
        if (op is 0x00 or 0x01 or 0x28 or 0x29)
        {
            if (op == 0x00 && !hasPrefix && ip < code.Length && code[ip] == 0x00)
                return false;
            int tailStart = ip;
            if (!DecodeMemModRm(code, ref ip, rexB, out _, out bool ripRel, out bool usesRsp)) return false;
            bool isSub = op is 0x28 or 0x29;
            var kind = hasLock ? NativeWriteInstructionKind.AtomicModify : (isSub ? NativeWriteInstructionKind.IntSubOrDec : NativeWriteInstructionKind.IntAddOrInc);
            string mn = (hasLock ? "lock " : "") + (isSub ? "sub [mem], reg" : "add [mem], reg");
            var opInfo = op is (0x01 or 0x29) && !hasLock && !has66 && !hasSegOrOther && !ripRel
                ? new WriteOperandInfo(WriteOperandKind.IntModifyMem, rex, op, 0, 0, code[tailStart..ip].ToArray(), [], usesRsp, false)
                : null;
            result = new(ip, kind, mn, hasPrefix, ripRel, opInfo);
            return true;
        }
        // add/sub [mem], imm8 (80/83 /0 add, /5 sub) or imm32 (81 /0 add, /5 sub)
        if (op is 0x80 or 0x81 or 0x83)
        {
            int tailStart = ip;
            if (!DecodeMemModRm(code, ref ip, rexB, out int regOp, out bool ripRel, out bool usesRsp)) return false;
            if (regOp is not (0 or 5)) return false;
            int tailEnd = ip;
            int immBytes = op == 0x81 ? (has66 && !rexW ? 2 : 4) : 1;
            if (ip + immBytes > code.Length) return false;
            byte[] imm = code[ip..(ip + immBytes)].ToArray();
            ip += immBytes;
            bool isSub = regOp == 5;
            var kind = hasLock ? NativeWriteInstructionKind.AtomicModify : (isSub ? NativeWriteInstructionKind.IntSubOrDec : NativeWriteInstructionKind.IntAddOrInc);
            string mn = (hasLock ? "lock " : "") + (isSub ? "sub [mem], imm" : "add [mem], imm");
            var opInfo = op is (0x81 or 0x83) && !hasLock && !has66 && !hasSegOrOther && !ripRel
                ? new WriteOperandInfo(WriteOperandKind.IntModifyMem, rex, op, 0, 0, code[tailStart..tailEnd].ToArray(), imm, usesRsp, false)
                : null;
            result = new(ip, kind, mn, hasPrefix, ripRel, opInfo);
            return true;
        }
        // inc/dec [mem] (FE /0 /1, FF /0 /1)
        if (op is 0xFE or 0xFF)
        {
            int tailStart = ip;
            if (!DecodeMemModRm(code, ref ip, rexB, out int regOp, out bool ripRel, out bool usesRsp)) return false;
            if (regOp is not (0 or 1)) return false; // strictly reject /2 call, /4 jmp, /6 push!
            bool isDec = regOp == 1;
            var kind = hasLock ? NativeWriteInstructionKind.AtomicModify : (isDec ? NativeWriteInstructionKind.IntSubOrDec : NativeWriteInstructionKind.IntAddOrInc);
            string mn = (hasLock ? "lock " : "") + (isDec ? "dec [mem]" : "inc [mem]");
            var opInfo = op == 0xFF && !hasLock && !has66 && !hasSegOrOther && !ripRel
                ? new WriteOperandInfo(WriteOperandKind.IntModifyMem, rex, op, 0, 0, code[tailStart..ip].ToArray(), [], usesRsp, false)
                : null;
            result = new(ip, kind, mn, hasPrefix, ripRel, opInfo);
            return true;
        }
        // x87 fst/fstp [mem] (D9 /2 /3, DD /2 /3)
        if (op is 0xD9 or 0xDD && !hasLock && !hasSegOrOther)
        {
            if (!DecodeMemModRm(code, ref ip, rexB, out int regOp, out bool ripRel, out _) || regOp is not (2 or 3)) return false;
            result = new(ip, NativeWriteInstructionKind.FloatStore, "fstp [mem]", hasPrefix, ripRel);
            return true;
        }

        return false;
    }

    static bool TryDecodeWriteWithIcedFallback(ReadOnlySpan<byte> code, out DecodedWrite result)
    {
        result = default;
        if (code.Length is < 2 or > 15) return false;
        var dec = Iced.Intel.Decoder.Create(64, new Iced.Intel.ByteArrayCodeReader(code.ToArray()), 0x10000UL);
        dec.Decode(out var insn);
        if (insn.IsInvalid || insn.Length != code.Length || insn.FlowControl != Iced.Intel.FlowControl.Next)
            return false;
        if (insn.OpCount < 1 || insn.Op0Kind != Iced.Intel.OpKind.Memory)
            return false;

        NativeWriteInstructionKind kind;
        string summary;
        switch (insn.Mnemonic)
        {
            case Iced.Intel.Mnemonic.Movups:
            case Iced.Intel.Mnemonic.Movaps:
            case Iced.Intel.Mnemonic.Movlps:
            case Iced.Intel.Mnemonic.Movlpd:
            case Iced.Intel.Mnemonic.Movhps:
            case Iced.Intel.Mnemonic.Movhpd:
            case Iced.Intel.Mnemonic.Vmovups:
            case Iced.Intel.Mnemonic.Vmovaps:
            case Iced.Intel.Mnemonic.Vmovlps:
            case Iced.Intel.Mnemonic.Vmovlpd:
            case Iced.Intel.Mnemonic.Movntps:
            case Iced.Intel.Mnemonic.Movntpd:
                kind = NativeWriteInstructionKind.FloatStore;
                summary = $"{insn.Mnemonic.ToString().ToLowerInvariant()} [mem], xmm";
                break;
            case Iced.Intel.Mnemonic.Movdqu:
            case Iced.Intel.Mnemonic.Movdqa:
            case Iced.Intel.Mnemonic.Vmovdqu:
            case Iced.Intel.Mnemonic.Vmovdqa:
            case Iced.Intel.Mnemonic.Vmovd:
            case Iced.Intel.Mnemonic.Vmovq:
            case Iced.Intel.Mnemonic.Movnti:
            case Iced.Intel.Mnemonic.Movntdq:
                kind = NativeWriteInstructionKind.IntStore;
                summary = $"{insn.Mnemonic.ToString().ToLowerInvariant()} [mem], reg";
                break;
            case Iced.Intel.Mnemonic.Xchg:
            case Iced.Intel.Mnemonic.Cmpxchg8b:
            case Iced.Intel.Mnemonic.Cmpxchg16b:
                kind = NativeWriteInstructionKind.AtomicModify;
                summary = (insn.HasLockPrefix ? "lock " : "") + $"{insn.Mnemonic.ToString().ToLowerInvariant()} [mem], reg";
                break;
            default:
                return false;
        }
        bool hasPrefix = insn.HasLockPrefix || insn.HasRepPrefix || insn.HasRepnePrefix || code[0] is 0x66 or 0xC4 or 0xC5 or >= 0x40 and <= 0x4F;
        result = new(insn.Length, kind, summary, hasPrefix, insn.IsIPRelativeMemoryOperand, null);
        return true;
    }

    /// <summary>
    /// Relocates a short function epilogue ending in bare `ret` (0xC3) — e.g. `mov [rcx+off], edx; ret`
    /// followed by `int3`/`nop` inter-function alignment padding — so the code cave executes the
    /// relocated epilogue + `ret` directly without needing a return jump back to the original site.
    /// </summary>
    static bool TryStealTrailingThroughRet(ReadOnlySpan<byte> code, int neededBytes, out byte[] stolenCode, out int paddingBytes)
    {
        stolenCode = [];
        paddingBytes = 0;
        if (neededBytes <= 0 || code.Length == 0) return false;
        int ip = 0;
        int count = 0;
        bool sawRet = false;
        while (count < 4 && ip < code.Length && ip < 15)
        {
            int sliceLen = Math.Min(code.Length - ip, 15);
            var dec = Iced.Intel.Decoder.Create(64, new Iced.Intel.ByteArrayCodeReader(code.Slice(ip, sliceLen).ToArray()), 0x10000UL);
            dec.Decode(out var insn);
            if (insn.IsInvalid || insn.Length <= 0 || ip + insn.Length > 15)
                return false;
            if (insn.Mnemonic == Iced.Intel.Mnemonic.Ret && insn.Length == 1 && code[ip] == 0xC3)
            {
                ip += 1;
                sawRet = true;
                break;
            }
            if (insn.FlowControl != Iced.Intel.FlowControl.Next || insn.IsIPRelativeMemoryOperand)
                return false;
            ip += insn.Length;
            count++;
        }
        if (!sawRet) return false;
        int codeEnd = ip;
        int pad = 0;
        while (codeEnd + pad < neededBytes && codeEnd + pad < code.Length && codeEnd + pad < 15)
        {
            byte b = code[codeEnd + pad];
            if (b is 0xCC or 0x90)
                pad++;
            else
                break;
        }
        if (codeEnd + pad < neededBytes) return false;
        stolenCode = code[..codeEnd].ToArray();
        paddingBytes = pad;
        return true;
    }

    static bool TryStealSafeTrailingInstructions(ReadOnlySpan<byte> code, int neededBytes, out byte[] stolen)
    {
        stolen = [];
        if (neededBytes <= 0) return true;
        int ip = 0;
        int count = 0;
        while (ip < neededBytes && count < 3 && ip < code.Length)
        {
            if (!TryDecodeSafeNonBranchInstruction(code[ip..], out int len) || len <= 0 || ip + len > 15)
                return false;
            ip += len;
            count++;
        }
        if (ip < neededBytes) return false;
        stolen = code[..ip].ToArray();
        return true;
    }

    /// <summary>
    /// Conservative x64 length decoder for common non-branch, non-RIP-relative trailing instructions so
    /// 2..4 byte write instructions (e.g. `mov [rcx], eax`) can still safely host a 5-byte near detour (`E9 rel32`).
    /// Rejects all jumps, calls, rets, RIP-relative operands, and unknown opcodes.
    /// </summary>
    static bool TryDecodeSafeNonBranchInstruction(ReadOnlySpan<byte> code, out int length)
    {
        length = 0;
        if (code.Length == 0) return false;
        int sliceLen = Math.Min(code.Length, 15);
        var dec = Iced.Intel.Decoder.Create(64, new Iced.Intel.ByteArrayCodeReader(code[..sliceLen].ToArray()), 0x10000UL);
        dec.Decode(out var insn);
        if (insn.IsInvalid || insn.Length <= 0 || insn.Length > sliceLen)
            return false;
        if (insn.FlowControl != Iced.Intel.FlowControl.Next)
            return false;
        if (insn.IsIPRelativeMemoryOperand)
            return false;
        length = insn.Length;
        return true;
    }

    /// <summary>
    /// Scans 2..48 bytes preceding a captured resource-deduction writer instruction for a guarding
    /// affordability comparison + conditional jump (<c>cmp/ucomiss/ucomisd/test + jb/jl/jbe/jle/jae/jge</c>)
    /// without crossing any <c>ret</c>/<c>call</c>/<c>int3</c>/unconditional jump boundary.
    /// </summary>
    internal static CapturedCostBranch? AnalyzePrecedingCostCheckBranch(IMemorySource source, ulong writerAddress)
    {
        if (writerAddress < 0x10040UL || writerAddress >= 0x00007FFFFFFFFFFFUL)
            return null;
        ModuleInfo? ownerMod = null;
        foreach (var mod in source.Modules)
        {
            if (writerAddress >= mod.Address && writerAddress < mod.Address + (ulong)mod.Length)
            {
                ownerMod = mod;
                break;
            }
        }
        ulong modBase = ownerMod?.Address ?? (writerAddress & ~0xFFFUL);
        string modName = ownerMod?.Name ?? "jit";
        int back = (int)Math.Min(48UL, writerAddress - modBase);
        if (back < 4) return null;
        ulong winStart = writerAddress - (ulong)back;
        var buf = new byte[back];
        if (!source.Read(winStart, buf, buf.Length)) return null;
        return AnalyzePrecedingCostCheckBranchWindow(buf, winStart, writerAddress, modName, modBase);
    }

    internal static CapturedCostBranch? AnalyzePrecedingCostCheckBranchWindow(
        ReadOnlySpan<byte> window,
        ulong winStart,
        ulong writerAddress,
        string modName,
        ulong modBase)
    {
        if (window.Length < 4 || winStart + (ulong)window.Length != writerAddress)
            return null;

        // Pick the best synchronized instruction stream ending cleanly at writerAddress.
        List<Iced.Intel.Instruction>? bestStream = null;
        int bestLen = -1;
        for (int start = 0; start <= window.Length - 4; start++)
        {
            var dec = Iced.Intel.Decoder.Create(64, new Iced.Intel.ByteArrayCodeReader(window[start..].ToArray()), winStart + (ulong)start);
            var stream = new List<Iced.Intel.Instruction>(16);
            bool bad = false;
            while (dec.IP < writerAddress)
            {
                dec.Decode(out var insn);
                if (insn.IsInvalid || insn.Length <= 0 || dec.IP > writerAddress)
                {
                    bad = true;
                    break;
                }
                stream.Add(insn);
                if (stream.Count > 24) { bad = true; break; }
            }
            if (!bad && dec.IP == writerAddress && stream.Count >= 2 && stream.Count > bestLen)
            {
                bestLen = stream.Count;
                bestStream = stream;
            }
        }
        if (bestStream == null || bestStream.Count < 2) return null;

        var formatter = new Iced.Intel.IntelFormatter();
        formatter.Options.HexPrefix = "0x";
        formatter.Options.HexSuffix = null;
        var fmtOut = new Iced.Intel.StringOutput();

        // Walk backward up to 6 instructions before writerAddress without crossing call/ret/jmp/int3.
        int walkMin = Math.Max(0, bestStream.Count - 6);
        for (int i = bestStream.Count - 1; i >= walkMin; i--)
        {
            var insn = bestStream[i];
            if (insn.FlowControl is Iced.Intel.FlowControl.Call or Iced.Intel.FlowControl.IndirectCall
                or Iced.Intel.FlowControl.Return or Iced.Intel.FlowControl.UnconditionalBranch
                or Iced.Intel.FlowControl.IndirectBranch or Iced.Intel.FlowControl.Interrupt)
                break;

            if (insn.FlowControl != Iced.Intel.FlowControl.ConditionalBranch)
                continue;
            if (insn.Length is not (2 or 6))
                continue;

            bool isBelowOrLess = insn.Mnemonic is Iced.Intel.Mnemonic.Jb or Iced.Intel.Mnemonic.Jl
                or Iced.Intel.Mnemonic.Jbe or Iced.Intel.Mnemonic.Jle;
            bool isAboveOrGreaterEq = insn.Mnemonic is Iced.Intel.Mnemonic.Jae or Iced.Intel.Mnemonic.Jge
                or Iced.Intel.Mnemonic.Ja or Iced.Intel.Mnemonic.Jg;
            if (!isBelowOrLess && !isAboveOrGreaterEq)
                continue;

            // Require an explicit comparison/test/sub instruction within 1..3 instructions before this jcc.
            Iced.Intel.Instruction? cmpInsn = null;
            for (int c = i - 1; c >= Math.Max(0, i - 3); c--)
            {
                var prev = bestStream[c];
                if (prev.FlowControl != Iced.Intel.FlowControl.Next) break;
                if (prev.Mnemonic is Iced.Intel.Mnemonic.Cmp or Iced.Intel.Mnemonic.Test
                    or Iced.Intel.Mnemonic.Ucomiss or Iced.Intel.Mnemonic.Ucomisd
                    or Iced.Intel.Mnemonic.Comiss or Iced.Intel.Mnemonic.Comisd
                    or Iced.Intel.Mnemonic.Vucomiss or Iced.Intel.Mnemonic.Vucomisd
                    or Iced.Intel.Mnemonic.Sub or Iced.Intel.Mnemonic.Sbb)
                {
                    cmpInsn = prev;
                    break;
                }
            }
            if (cmpInsn is null) continue;

            int brOff = (int)(insn.IP - winStart);
            if (brOff < 0 || brOff + insn.Length > window.Length) continue;
            byte[] origBytes = window.Slice(brOff, insn.Length).ToArray();
            ulong target = insn.NearBranchTarget;

            byte[]? replacement = null;
            bool fallthroughAfford = false;
            if (isBelowOrLess && target > writerAddress)
            {
                // Fail-out branch jumping past deduction -> NOP out so afford path always falls through!
                replacement = new byte[origBytes.Length];
                Array.Fill(replacement, (byte)0x90);
                fallthroughAfford = true;
            }
            else if (isAboveOrGreaterEq && target == writerAddress)
            {
                // Jump-into-deduction branch (fallthrough is fail/return) -> convert to unconditional JMP!
                if (origBytes.Length == 2)
                {
                    replacement = [0xEB, origBytes[1]];
                }
                else if (origBytes.Length == 6)
                {
                    // Near jcc is `0F 8x rel32` (6B) -> `E9 rel32 90` (5B jmp + 1B nop; adjust rel32 by +1 because jmp ends 1 byte earlier!)
                    int oldRel = BinaryPrimitives.ReadInt32LittleEndian(origBytes.AsSpan(2, 4));
                    replacement = new byte[6];
                    replacement[0] = 0xE9;
                    BinaryPrimitives.WriteInt32LittleEndian(replacement.AsSpan(1, 4), oldRel + 1);
                    replacement[5] = 0x90;
                }
                fallthroughAfford = false;
            }
            if (replacement == null) continue;

            fmtOut.Reset();
            formatter.Format(cmpInsn.Value, fmtOut);
            string cmpText = fmtOut.ToStringAndReset();
            fmtOut.Reset();
            formatter.Format(insn, fmtOut);
            string brText = fmtOut.ToStringAndReset();
            return new CapturedCostBranch(
                ModuleName: modName,
                Rva: insn.IP >= modBase ? insn.IP - modBase : 0,
                BranchAddress: insn.IP,
                OriginalBytes: origBytes,
                ReplacementBytes: replacement,
                ComparisonSummary: cmpText,
                BranchSummary: brText,
                IsFallthroughAfford: fallthroughAfford);
        }
        return null;
    }

    static bool DecodeMemModRm(ReadOnlySpan<byte> code, ref int ip, bool rexB, out int regOp, out bool isRipRel, out bool usesRspBase)
    {
        regOp = 0;
        isRipRel = false;
        usesRspBase = false;
        if (ip >= code.Length) return false;
        byte modrm = code[ip++];
        int mod = (modrm >> 6) & 3;
        regOp = (modrm >> 3) & 7;
        int rm = modrm & 7;
        if (mod == 3) return false; // register-only, NOT a memory write!

        if (rm == 4) // SIB byte
        {
            if (ip >= code.Length) return false;
            byte sib = code[ip++];
            int sibBase = sib & 7;
            if (sibBase == 4 && !rexB)
                usesRspBase = true;
            if (mod == 0 && sibBase == 5)
            {
                if (ip + 4 > code.Length) return false;
                ip += 4;
                return true;
            }
        }
        else if (mod == 0 && rm == 5)
        {
            isRipRel = true;
            if (ip + 4 > code.Length) return false;
            ip += 4;
            return true;
        }

        if (mod == 1)
        {
            if (ip + 1 > code.Length) return false;
            ip += 1;
        }
        else if (mod == 2)
        {
            if (ip + 4 > code.Length) return false;
            ip += 4;
        }
        return true;
    }
}

/// <summary>
/// Cross-game generic, anti-cheat-gated, 100% reversible x64 code-patch and near-detour session.
/// Every applied patch records exact original bytes (and optional code cave allocation) and atomically restores
/// original code + memory protection + instruction cache on RestorePatch / RestoreAll / Dispose.
/// </summary>
internal sealed class NativeCodePatchSession : IDisposable
{
    const uint ProcessVmOperation = 0x0008;
    const uint ProcessVmRead = 0x0010;
    const uint ProcessVmWrite = 0x0020;
    const uint ProcessQueryLimitedInformation = 0x1000;
    const uint PageExecuteReadWrite = 0x40;
    const uint MemCommit = 0x1000;
    const uint MemReserve = 0x2000;
    const uint MemRelease = 0x8000;

    sealed record ActivePatch(
        int ProcessId,
        long StartTicks,
        ulong Address,
        byte[] OriginalBytes,
        byte[] PatchedBytes,
        ulong CodeCaveAddress,
        string Mode,
        string ModuleName,
        ulong Rva,
        string Summary);

    readonly Dictionary<ulong, ActivePatch> activePatches = [];

    public int ActiveCount => activePatches.Count;
    internal bool IsAddressPatched(ulong address) => activePatches.ContainsKey(address);

    public IReadOnlyList<EngineActiveCodePatchInfo> ListActivePatches() =>
        activePatches.Values
            .OrderBy(static p => p.Address)
            .Select(static p => new EngineActiveCodePatchInfo(
                p.Address, p.Mode, p.ModuleName, p.Rva, p.Summary, Convert.ToHexString(p.OriginalBytes)))
            .ToArray();

    public CodePatchResult ApplyNopPatch(IMemorySource source, CapturedWriteInstruction target) =>
        ApplyNopPatchCore(source, target, mode: "nop");

    CodePatchResult ApplyNopPatchCore(IMemorySource source, CapturedWriteInstruction target, string mode)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        if (!target.CanSafeNop || target.OriginalBytes.Length is < 1 or > 15)
            return new(false, false, "该写入指令不满足安全 NOP 补丁边界；未修改代码。");

        var nops = new byte[target.OriginalBytes.Length];
        Array.Fill(nops, (byte)0x90);
        return ApplyBytesPatchCore(source, target.Address, target.OriginalBytes, nops, codeCaveAddress: 0,
            mode, target.ModuleName, target.Rva, target.Summary);
    }

    /// <summary>
    /// Builds zero-clobber x64 conditional non-decreasing shellcode body (excluding the trailing `E9 rel32` jump back).
    /// Supports both register/SIB addressing AND RIP-relative global stores (relocating disp32 when caveAddress is supplied).
    /// Skips the original write when incoming value &lt;= current memory value (or NaN for float), allowing increases through.
    /// </summary>
    internal static byte[]? BuildNonDecreasingShellcode(CapturedWriteInstruction target, ulong caveAddress = 0)
    {
        var op = target.Operand;
        if (op is null || op.Kind == WriteOperandKind.None || op.UsesRspBase)
            return null;
        if (target.OriginalBytes.Length is < 2 or > 15)
            return null;
        if (op.IsRipRelative && (caveAddress == 0 || op.MemModRmTail.Length != 5))
            return null;

        ulong ripTargetAddr = 0;
        if (op.IsRipRelative)
        {
            int origDisp = BinaryPrimitives.ReadInt32LittleEndian(op.MemModRmTail.AsSpan(1, 4));
            ripTargetAddr = (ulong)((long)(target.Address + (ulong)target.OriginalBytes.Length) + origDisp);
        }

        var buf = new List<byte>(64);
        buf.Add(0x9C); // pushfq

        int cmpStart = buf.Count;
        int cmpDispOffset = -1;
        switch (op.Kind)
        {
            case WriteOperandKind.IntRegStore:
                // CMP [mem], reg (39 /r): flags = current - new; JGE (+origLen) skips store when current >= new
                if (op.Rex != 0) buf.Add(op.Rex);
                buf.Add(0x39);
                cmpDispOffset = buf.Count + 1;
                buf.AddRange(op.MemModRmTail);
                break;

            case WriteOperandKind.IntImm32Store:
                // CMP [mem], imm32 (81 /7 id): flags = current - imm32; JGE (+origLen) skips when current >= imm32
                if (op.MemModRmTail.Length < 1 || op.ImmBytes.Length != 4) return null;
                byte cmpRex = (byte)(op.Rex & ~0x04);
                if (cmpRex != 0 && cmpRex != 0x40) buf.Add(cmpRex);
                buf.Add(0x81);
                cmpDispOffset = buf.Count + 1;
                buf.Add((byte)((op.MemModRmTail[0] & 0xC7) | (7 << 3)));
                for (int i = 1; i < op.MemModRmTail.Length; i++) buf.Add(op.MemModRmTail[i]);
                buf.AddRange(op.ImmBytes);
                break;

            case WriteOperandKind.FloatSseStore:
                // UCOMISS/UCOMISD xmm(new), [mem](current): JBE (+origLen) skips when new <= current or NaN
                if (op.Prefix == 0xF2) buf.Add(0x66); // ucomisd
                byte sseRex = (byte)(op.Rex & 0x47);
                if (sseRex != 0 && sseRex != 0x40) buf.Add(sseRex);
                buf.Add(0x0F);
                buf.Add(0x2E);
                cmpDispOffset = buf.Count + 1;
                buf.AddRange(op.MemModRmTail);
                break;

            case WriteOperandKind.FloatVex2Store:
                buf.Add(0xC5);
                buf.Add((byte)((op.Vex1 & 0x80) | 0x78 | (op.Prefix == 3 ? 1 : 0)));
                buf.Add(0x2E);
                cmpDispOffset = buf.Count + 1;
                buf.AddRange(op.MemModRmTail);
                break;

            case WriteOperandKind.FloatVex3Store:
                buf.Add(0xC4);
                buf.Add((byte)((op.Vex1 & 0xE0) | 0x01));
                buf.Add((byte)(0x78 | (op.Prefix == 3 ? 1 : 0)));
                buf.Add(0x2E);
                cmpDispOffset = buf.Count + 1;
                buf.AddRange(op.MemModRmTail);
                break;

            default:
                return null;
        }
        int cmpEnd = buf.Count;

        if (op.IsRipRelative)
        {
            long cmpRel = (long)ripTargetAddr - (long)(caveAddress + (ulong)cmpEnd);
            if (cmpRel < int.MinValue || cmpRel > int.MaxValue) return null;
            WriteInt32At(buf, cmpDispOffset, (int)cmpRel);
        }

        bool isFloat = op.Kind is WriteOperandKind.FloatSseStore or WriteOperandKind.FloatVex2Store or WriteOperandKind.FloatVex3Store;
        buf.Add(isFloat ? (byte)0x76 : (byte)0x7D); // jbe (float) / jge (int)
        buf.Add((byte)target.OriginalBytes.Length);

        int origStart = buf.Count;
        buf.AddRange(target.OriginalBytes);
        int origEnd = buf.Count;

        if (op.IsRipRelative)
        {
            int origDispOffset = op.Kind == WriteOperandKind.IntImm32Store
                ? origEnd - 8
                : origEnd - 4;
            long origRel = (long)ripTargetAddr - (long)(caveAddress + (ulong)origEnd);
            if (origRel < int.MinValue || origRel > int.MaxValue) return null;
            WriteInt32At(buf, origDispOffset, (int)origRel);
        }

        buf.Add(0x9D); // popfq
        if (target.TrailingStolenBytes is { Length: > 0 } trailing)
            buf.AddRange(trailing);
        return buf.ToArray();
    }

    /// <summary>
    /// Builds zero-clobber x64 fixed-value overwrite shellcode (`mov dword/qword [mem], imm`) replacing the
    /// captured store so every game write stores the user's chosen scalar bit pattern (Int32/Float32/Int64/Float64).
    /// Zero register, XMM, or EFLAGS clobbers; supports RIP-relative relocation.
    /// </summary>
    internal static byte[]? BuildFixedValueShellcode(CapturedWriteInstruction target, ReadOnlySpan<byte> valueBytes, ulong caveAddress = 0)
    {
        var op = target.Operand;
        if (op is null || op.Kind == WriteOperandKind.None || op.UsesRspBase)
            return null;
        int expectedBytes = IsDoubleWidthWrite(target) ? 8 : 4;
        if (valueBytes.Length != expectedBytes)
            return null;
        if (op.IsRipRelative && (caveAddress == 0 || op.MemModRmTail.Length != 5))
            return null;

        ulong ripTargetAddr = 0;
        if (op.IsRipRelative)
        {
            int origDisp = BinaryPrimitives.ReadInt32LittleEndian(op.MemModRmTail.AsSpan(1, 4));
            ripTargetAddr = (ulong)((long)(target.Address + (ulong)target.OriginalBytes.Length) + origDisp);
        }

        byte movRex = op.Kind switch
        {
            WriteOperandKind.FloatVex2Store => 0,
            WriteOperandKind.FloatVex3Store => (byte)(0x40 | (((~op.Vex1) & 0x40) >> 5) | (((~op.Vex1) & 0x20) >> 5)),
            _ => (byte)(op.Rex & 0x43) // preserve REX.X and REX.B only
        };
        if (movRex == 0x40) movRex = 0;

        var buf = new List<byte>(48);
        if (valueBytes.Length == 4)
        {
            if (!EmitMovDwordImm(buf, movRex, op.MemModRmTail, op.IsRipRelative, ripTargetAddr, 0, valueBytes, caveAddress))
                return null;
        }
        else
        {
            long i64 = BinaryPrimitives.ReadInt64LittleEndian(valueBytes);
            bool isFloat64 = op.Kind is WriteOperandKind.FloatSseStore or WriteOperandKind.FloatVex2Store or WriteOperandKind.FloatVex3Store;
            if (!isFloat64 && i64 >= int.MinValue && i64 <= int.MaxValue)
            {
                // Single 64-bit sign-extended mov qword ptr [mem], imm32
                byte rexW = (byte)((movRex == 0 ? 0x40 : movRex) | 0x08);
                Span<byte> lo4 = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(lo4, (int)i64);
                if (!EmitMovDwordImm(buf, rexW, op.MemModRmTail, op.IsRipRelative, ripTargetAddr, 0, lo4, caveAddress))
                    return null;
            }
            else
            {
                // Two zero-clobber 32-bit stores: [mem+0] = lo32, [mem+4] = hi32
                if (!EmitMovDwordImm(buf, movRex, op.MemModRmTail, op.IsRipRelative, ripTargetAddr, 0, valueBytes[..4], caveAddress))
                    return null;
                if (!EmitMovDwordImm(buf, movRex, op.MemModRmTail, op.IsRipRelative, ripTargetAddr, 4, valueBytes[4..8], caveAddress))
                    return null;
            }
        }

        if (target.TrailingStolenBytes is { Length: > 0 } trailing)
            buf.AddRange(trailing);
        return buf.ToArray();
    }

    static bool EmitMovDwordImm(
        List<byte> buf, byte rex, byte[] origTail, bool isRipRel, ulong ripTargetAddr, int extraOffset,
        ReadOnlySpan<byte> imm4, ulong caveAddress)
    {
        if (origTail.Length < 1 || imm4.Length != 4) return false;
        if (rex != 0) buf.Add(rex);
        buf.Add(0xC7);

        byte modrm = (byte)(origTail[0] & 0xC7); // reg = 0 (/0)
        int mod = (modrm >> 6) & 3;
        int rm = modrm & 7;

        if (isRipRel)
        {
            int dispPos = buf.Count + 1;
            buf.Add(modrm);
            buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
            buf.Add(imm4[0]); buf.Add(imm4[1]); buf.Add(imm4[2]); buf.Add(imm4[3]);
            long rel = (long)(ripTargetAddr + (ulong)extraOffset) - (long)(caveAddress + (ulong)buf.Count);
            if (rel < int.MinValue || rel > int.MaxValue) return false;
            WriteInt32At(buf, dispPos, (int)rel);
            return true;
        }

        if (extraOffset == 0)
        {
            buf.Add(modrm);
            for (int i = 1; i < origTail.Length; i++) buf.Add(origTail[i]);
        }
        else
        {
            // Adjust displacement by +extraOffset cleanly
            bool hasSib = rm == 4;
            int dispStart = hasSib ? 2 : 1;
            bool sibDisp32Only = hasSib && mod == 0 && origTail.Length >= 2 && (origTail[1] & 7) == 5;
            if (mod == 0 && !sibDisp32Only)
            {
                // Promote mod=00 -> mod=01 with disp8 = +extraOffset
                buf.Add((byte)(modrm | 0x40));
                if (hasSib) buf.Add(origTail[1]);
                buf.Add((byte)extraOffset);
            }
            else if (mod == 1)
            {
                int newDisp = (sbyte)origTail[dispStart] + extraOffset;
                if (newDisp is >= sbyte.MinValue and <= sbyte.MaxValue)
                {
                    buf.Add(modrm);
                    if (hasSib) buf.Add(origTail[1]);
                    buf.Add((byte)(sbyte)newDisp);
                }
                else
                {
                    // Promote mod=01 -> mod=10 disp32
                    buf.Add((byte)((modrm & 0x3F) | 0x80));
                    if (hasSib) buf.Add(origTail[1]);
                    Span<byte> d4 = stackalloc byte[4];
                    BinaryPrimitives.WriteInt32LittleEndian(d4, newDisp);
                    buf.Add(d4[0]); buf.Add(d4[1]); buf.Add(d4[2]); buf.Add(d4[3]);
                }
            }
            else
            {
                // mod==2 or sibDisp32Only: 32-bit disp
                int oldDisp = BinaryPrimitives.ReadInt32LittleEndian(origTail.AsSpan(dispStart, 4));
                buf.Add(modrm);
                if (hasSib) buf.Add(origTail[1]);
                Span<byte> d4 = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(d4, oldDisp + extraOffset);
                buf.Add(d4[0]); buf.Add(d4[1]); buf.Add(d4[2]); buf.Add(d4[3]);
            }
        }

        buf.Add(imm4[0]); buf.Add(imm4[1]); buf.Add(imm4[2]); buf.Add(imm4[3]);
        return true;
    }

    static void WriteInt32At(List<byte> buf, int offset, int value)
    {
        Span<byte> tmp = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(tmp, value);
        buf[offset] = tmp[0];
        buf[offset + 1] = tmp[1];
        buf[offset + 2] = tmp[2];
        buf[offset + 3] = tmp[3];
    }

    internal static bool IsDoubleWidthWrite(CapturedWriteInstruction target)
    {
        var op = target.Operand;
        if (op is null) return false;
        return op.Kind switch
        {
            WriteOperandKind.IntRegStore => (op.Rex & 0x08) != 0,
            WriteOperandKind.IntImm32Store => (op.Rex & 0x08) != 0,
            WriteOperandKind.IntModifyMem => (op.Rex & 0x08) != 0,
            WriteOperandKind.XmmIntStore => (op.Rex & 0x08) != 0,
            WriteOperandKind.FloatSseStore => op.Prefix == 0xF2,
            WriteOperandKind.FloatVex2Store or WriteOperandKind.FloatVex3Store => op.Prefix == 3,
            _ => false
        };
    }

    public CodePatchResult ApplyNonDecreasingDetour(IMemorySource source, CapturedWriteInstruction target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        if (!target.CanNonDecreasingDetour)
            return new(false, false, "该写入指令不支持条件只增不减跳板（可能是栈基址或指令边界不足）。");

        if (target.Kind == NativeWriteInstructionKind.IntSubOrDec)
            return ApplyNopPatchCore(source, target, mode: "non_decreasing");

        return ApplyNearDetourCaveFactory(source, target,
            caveAddr => BuildNonDecreasingShellcode(target, caveAddr),
            mode: "non_decreasing");
    }

    public CodePatchResult ApplyFixedValueDetour(IMemorySource source, CapturedWriteInstruction target, byte[] valueBytes, string displayValue = "")
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(valueBytes);
        if (!target.CanFixedValueDetour)
            return new(false, false, "该写入指令不支持固定目标值覆写跳板（可能是栈基址或指令边界不足）。");
        if (valueBytes.Length is not (4 or 8))
            return new(false, false, "固定目标值字节宽度仅支持 4 或 8 字节。");

        string mode = string.IsNullOrWhiteSpace(displayValue) ? "fixed_value" : $"fixed:{displayValue}";
        return ApplyNearDetourCaveFactory(source, target,
            caveAddr => BuildFixedValueShellcode(target, valueBytes, caveAddr),
            mode: mode);
    }

    /// <summary>
    /// Builds an address-filtered + optional live-guard x64 lock shellcode for a shared game write instruction.
    /// Non-matching addresses (e.g. enemies sharing Dam_SyncedDamageBase) execute the original instruction with
    /// zero register/XMM/EFLAGS clobbers. The exact pinned player address receives <paramref name="valueBytes"/>
    /// directly in BOTH memory AND the instruction's source register (xmm/gpr), eliminating HUD flicker and
    /// register-tested burst/overkill death.
    /// </summary>
    internal static byte[]? BuildPinnedFixedValueShellcode(
        CapturedWriteInstruction target,
        ulong pinnedAddress,
        ReadOnlySpan<byte> valueBytes,
        ulong guardAddress = 0,
        ReadOnlySpan<byte> guardExpected = default,
        ulong caveAddress = 0)
    {
        var op = target.Operand;
        if (op is null || op.Kind == WriteOperandKind.None || op.UsesRspBase)
            return null;
        if (pinnedAddress < 0x10000UL || pinnedAddress >= 0x00007FFFFFFFFFFFUL)
            return null;
        int expectedBytes = IsDoubleWidthWrite(target) ? 8 : 4;
        if (valueBytes.Length != expectedBytes)
            return null;
        if (target.OriginalBytes.Length is < 2 or > 15)
            return null;

        ulong ripTargetAddr = 0;
        if (op.IsRipRelative)
        {
            if (caveAddress == 0 || op.MemModRmTail.Length != 5)
                return null;
            int origDisp = BinaryPrimitives.ReadInt32LittleEndian(op.MemModRmTail.AsSpan(1, 4));
            ripTargetAddr = (ulong)((long)(target.Address + (ulong)target.OriginalBytes.Length) + origDisp);
            if (ripTargetAddr != pinnedAddress)
                return null;
        }

        if (!TryPickTwoScratchRegs(op, out int scratchA, out int scratchB))
            return null;

        bool hasGuard = guardAddress >= 0x10000UL && guardAddress < 0x00007FFFFFFFFFFFUL
            && guardExpected.Length is 4 or 8;

        var buf = new List<byte>(128);
        var notMatchRel32Offsets = new List<int>(2);

        static void EmitPushReg(List<byte> b, int r) { if (r >= 8) b.Add(0x41); b.Add((byte)(0x50 | (r & 7))); }
        static void EmitPopReg(List<byte> b, int r) { if (r >= 8) b.Add(0x41); b.Add((byte)(0x58 | (r & 7))); }
        static void EmitMovImm64(List<byte> b, int r, ulong imm)
        {
            b.Add((byte)(r >= 8 ? 0x49 : 0x48));
            b.Add((byte)(0xB8 | (r & 7)));
            Span<byte> tmp = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(tmp, imm);
            for (int i = 0; i < 8; i++) b.Add(tmp[i]);
        }

        // 1. Preserve EFLAGS and scratch registers (UsesRspBase == false guarantees [mem] is RSP-independent).
        buf.Add(0x9C); // pushfq
        EmitPushReg(buf, scratchA);
        EmitPushReg(buf, scratchB);

        // 2. Compute effective memory address into scratchA and filter to pinnedAddress.
        if (!op.IsRipRelative)
        {
            bool origX = op.Kind switch
            {
                WriteOperandKind.FloatVex2Store => false,
                WriteOperandKind.FloatVex3Store => (op.Vex1 & 0x40) == 0,
                _ => (op.Rex & 0x02) != 0
            };
            bool origB = op.Kind switch
            {
                WriteOperandKind.FloatVex2Store => false,
                WriteOperandKind.FloatVex3Store => (op.Vex1 & 0x20) == 0,
                _ => (op.Rex & 0x01) != 0
            };
            byte leaRex = (byte)(0x48 | (scratchA >= 8 ? 4 : 0) | (origX ? 2 : 0) | (origB ? 1 : 0));
            buf.Add(leaRex);
            buf.Add(0x8D); // lea scratchA, [mem]
            buf.Add((byte)((op.MemModRmTail[0] & 0xC7) | ((scratchA & 7) << 3)));
            for (int i = 1; i < op.MemModRmTail.Length; i++) buf.Add(op.MemModRmTail[i]);

            EmitMovImm64(buf, scratchB, pinnedAddress);
            // cmp scratchA, scratchB (39 /r: r/m64=scratchA, reg=scratchB)
            buf.Add((byte)(0x48 | (scratchB >= 8 ? 4 : 0) | (scratchA >= 8 ? 1 : 0)));
            buf.Add(0x39);
            buf.Add((byte)(0xC0 | ((scratchB & 7) << 3) | (scratchA & 7)));
            // jne rel32 .not_match
            buf.Add(0x0F); buf.Add(0x85);
            notMatchRel32Offsets.Add(buf.Count);
            buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
        }
        else
        {
            EmitMovImm64(buf, scratchA, pinnedAddress);
        }

        // 3. Optional live object-liveness guard verification (fail-closed to original instruction on mismatch).
        if (hasGuard)
        {
            EmitMovImm64(buf, scratchB, guardAddress);
            if (guardExpected.Length == 4)
            {
                if (scratchB >= 8) buf.Add(0x41);
                buf.Add(0x81); // cmp dword ptr [scratchB], imm32
                buf.Add((byte)((7 << 3) | (scratchB & 7)));
                for (int i = 0; i < 4; i++) buf.Add(guardExpected[i]);
            }
            else
            {
                EmitPushReg(buf, scratchA);
                EmitMovImm64(buf, scratchA, BinaryPrimitives.ReadUInt64LittleEndian(guardExpected));
                // cmp qword ptr [scratchB], scratchA (39 /r: r/m64=[scratchB], reg=scratchA)
                buf.Add((byte)(0x48 | (scratchA >= 8 ? 4 : 0) | (scratchB >= 8 ? 1 : 0)));
                buf.Add(0x39);
                buf.Add((byte)(((scratchA & 7) << 3) | (scratchB & 7)));
                EmitPopReg(buf, scratchA); // POP does not modify EFLAGS
            }
            buf.Add(0x0F); buf.Add(0x85);
            notMatchRel32Offsets.Add(buf.Count);
            buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
        }

        // 4. Matched exact pinned address (+ live guard): write target bytes directly to [scratchA].
        if (valueBytes.Length == 4)
        {
            if (scratchA >= 8) buf.Add(0x41);
            buf.Add(0xC7); // mov dword ptr [scratchA], imm32
            buf.Add((byte)(scratchA & 7));
            for (int i = 0; i < 4; i++) buf.Add(valueBytes[i]);
        }
        else
        {
            EmitMovImm64(buf, scratchB, BinaryPrimitives.ReadUInt64LittleEndian(valueBytes));
            // mov qword ptr [scratchA], scratchB
            buf.Add((byte)(0x48 | (scratchB >= 8 ? 4 : 0) | (scratchA >= 8 ? 1 : 0)));
            buf.Add(0x89);
            buf.Add((byte)(((scratchB & 7) << 3) | (scratchA & 7)));
        }

        // 5. Sync instruction's source register with [scratchA] so downstream HUD updates & `if (hp <= 0) Die()` see targetVal.
        int origReg = (op.MemModRmTail[0] >> 3) & 7;
        switch (op.Kind)
        {
            case WriteOperandKind.IntRegStore:
            {
                bool origW = (op.Rex & 0x08) != 0;
                bool origR = (op.Rex & 0x04) != 0;
                byte rRex = (byte)(0x40 | (origW ? 8 : 0) | (origR ? 4 : 0) | (scratchA >= 8 ? 1 : 0));
                if (rRex != 0x40) buf.Add(rRex);
                buf.Add(0x8B); // mov origReg, [scratchA]
                buf.Add((byte)((origReg << 3) | (scratchA & 7)));
                break;
            }
            case WriteOperandKind.FloatSseStore:
            {
                buf.Add(op.Prefix); // F3 (movss) or F2 (movsd)
                bool origR = (op.Rex & 0x04) != 0;
                byte rRex = (byte)(0x40 | (origR ? 4 : 0) | (scratchA >= 8 ? 1 : 0));
                if (rRex != 0x40) buf.Add(rRex);
                buf.Add(0x0F);
                buf.Add(0x10); // movss/movsd xmm, [scratchA]
                buf.Add((byte)((origReg << 3) | (scratchA & 7)));
                break;
            }
            case WriteOperandKind.FloatVex2Store:
            {
                buf.Add(0xC4);
                buf.Add((byte)((op.Vex1 & 0x80) | 0x40 | (scratchA >= 8 ? 0x00 : 0x20) | 0x01));
                buf.Add((byte)(0x78 | (op.Prefix & 3)));
                buf.Add(0x10); // vmovss/vmovsd xmm, [scratchA]
                buf.Add((byte)((origReg << 3) | (scratchA & 7)));
                break;
            }
            case WriteOperandKind.XmmIntStore:
            {
                buf.Add(0x66);
                bool origW = (op.Rex & 0x08) != 0;
                bool origR = (op.Rex & 0x04) != 0;
                byte rRex = (byte)(0x40 | (origW ? 8 : 0) | (origR ? 4 : 0) | (scratchA >= 8 ? 1 : 0));
                if (rRex != 0x40) buf.Add(rRex);
                buf.Add(0x0F);
                buf.Add(0x6E); // movd/movq xmm, [scratchA]
                buf.Add((byte)((origReg << 3) | (scratchA & 7)));
                break;
            }
            case WriteOperandKind.FloatVex3Store:
            {
                buf.Add(0xC4);
                buf.Add((byte)((op.Vex1 & 0x80) | 0x40 | (scratchA >= 8 ? 0x00 : 0x20) | 0x01));
                buf.Add((byte)((op.Vex2 & 0x80) | 0x78 | (op.Prefix & 3)));
                buf.Add(0x10); // vmovss/vmovsd xmm, [scratchA]
                buf.Add((byte)((origReg << 3) | (scratchA & 7)));
                break;
            }
        }

        EmitPopReg(buf, scratchB);
        EmitPopReg(buf, scratchA);
        buf.Add(0x9D); // popfq

        // jmp rel8 .done (skip original store path)
        buf.Add(0xEB);
        int jmpDoneRel8Pos = buf.Count;
        buf.Add(0);

        // 6. .not_match: restore state cleanly and execute original write instruction untouched.
        int notMatchOffset = buf.Count;
        foreach (int relPos in notMatchRel32Offsets)
            WriteInt32At(buf, relPos, notMatchOffset - (relPos + 4));

        EmitPopReg(buf, scratchB);
        EmitPopReg(buf, scratchA);
        buf.Add(0x9D); // popfq

        buf.AddRange(target.OriginalBytes);
        int origEnd = buf.Count;
        if (op.IsRipRelative)
        {
            int origDispOffset = op.Kind == WriteOperandKind.IntImm32Store ? origEnd - 8 : origEnd - 4;
            long origRel = (long)ripTargetAddr - (long)(caveAddress + (ulong)origEnd);
            if (origRel < int.MinValue || origRel > int.MaxValue) return null;
            WriteInt32At(buf, origDispOffset, (int)origRel);
        }

        // 7. .done: patch short jump and emit any trailing stolen bytes.
        int doneOffset = buf.Count;
        int skipDelta = doneOffset - (jmpDoneRel8Pos + 1);
        if (skipDelta is < 0 or > 127) return null;
        buf[jmpDoneRel8Pos] = (byte)skipDelta;

        if (target.TrailingStolenBytes is { Length: > 0 } trailing)
            buf.AddRange(trailing);
        return buf.ToArray();
    }

    static bool TryPickTwoScratchRegs(WriteOperandInfo op, out int scratchA, out int scratchB)
    {
        scratchA = -1;
        scratchB = -1;
        if (op.MemModRmTail.Length < 1) return false;
        int usedMask = 0;
        byte modrm = op.MemModRmTail[0];
        int mod = (modrm >> 6) & 3;
        int regField = (modrm >> 3) & 7;
        int rm = modrm & 7;

        if (op.Kind == WriteOperandKind.IntRegStore
            || (op.Kind == WriteOperandKind.IntModifyMem && op.Prefix is (0x01 or 0x29)))
        {
            int srcReg = ((op.Rex & 0x04) != 0 ? 8 : 0) | regField;
            usedMask |= 1 << srcReg;
        }
        if (!op.IsRipRelative)
        {
            bool rexX = op.Kind switch
            {
                WriteOperandKind.FloatVex2Store => false,
                WriteOperandKind.FloatVex3Store => (op.Vex1 & 0x40) == 0,
                _ => (op.Rex & 0x02) != 0
            };
            bool rexB = op.Kind switch
            {
                WriteOperandKind.FloatVex2Store => false,
                WriteOperandKind.FloatVex3Store => (op.Vex1 & 0x20) == 0,
                _ => (op.Rex & 0x01) != 0
            };
            if (rm == 4)
            {
                if (op.MemModRmTail.Length < 2) return false;
                byte sib = op.MemModRmTail[1];
                int sibBase = sib & 7;
                int sibIdx = (sib >> 3) & 7;
                if (!(mod == 0 && sibBase == 5))
                    usedMask |= 1 << ((rexB ? 8 : 0) | sibBase);
                if (!(sibIdx == 4 && !rexX))
                    usedMask |= 1 << ((rexX ? 8 : 0) | sibIdx);
            }
            else
            {
                usedMask |= 1 << ((rexB ? 8 : 0) | rm);
            }
        }

        // All 7 candidates have low3 in {0,1,2,3} (never RSP=4 or RBP=5), so [scratch] never needs SIB/disp.
        ReadOnlySpan<int> pool = [0, 1, 2, 8, 9, 10, 11];
        foreach (int r in pool)
        {
            if ((usedMask & (1 << r)) != 0) continue;
            if (scratchA < 0) scratchA = r;
            else { scratchB = r; return true; }
        }
        return false;
    }

    /// <summary>
    /// Builds an address-filtered + optional live-guard x64 non-decreasing shellcode for shared game write
    /// instructions. Non-matching addresses (e.g. enemies) execute the original store untouched; the pinned
    /// player address allows increases (healing/pickup) through while blocking decreases and syncing the
    /// instruction's source register with the intact current value in memory.
    /// </summary>
    internal static byte[]? BuildPinnedNonDecreasingShellcode(
        CapturedWriteInstruction target,
        ulong pinnedAddress,
        ulong guardAddress = 0,
        ReadOnlySpan<byte> guardExpected = default,
        ulong caveAddress = 0)
    {
        var op = target.Operand;
        if (op is null || op.Kind is WriteOperandKind.None or WriteOperandKind.IntModifyMem || op.UsesRspBase)
            return null;
        if (pinnedAddress < 0x10000UL || pinnedAddress >= 0x00007FFFFFFFFFFFUL)
            return null;
        if (target.OriginalBytes.Length is < 2 or > 15)
            return null;

        ulong ripTargetAddr = 0;
        if (op.IsRipRelative)
        {
            if (caveAddress == 0 || op.MemModRmTail.Length != 5) return null;
            int origDisp = BinaryPrimitives.ReadInt32LittleEndian(op.MemModRmTail.AsSpan(1, 4));
            ripTargetAddr = (ulong)((long)(target.Address + (ulong)target.OriginalBytes.Length) + origDisp);
            if (ripTargetAddr != pinnedAddress) return null;
        }
        if (!TryPickTwoScratchRegs(op, out int scratchA, out int scratchB))
            return null;

        bool hasGuard = guardAddress >= 0x10000UL && guardAddress < 0x00007FFFFFFFFFFFUL
            && guardExpected.Length is 4 or 8;

        var buf = new List<byte>(144);
        var runOrigRel32Offsets = new List<int>(3);

        static void EmitPushReg(List<byte> b, int r) { if (r >= 8) b.Add(0x41); b.Add((byte)(0x50 | (r & 7))); }
        static void EmitPopReg(List<byte> b, int r) { if (r >= 8) b.Add(0x41); b.Add((byte)(0x58 | (r & 7))); }
        static void EmitMovImm64(List<byte> b, int r, ulong imm)
        {
            b.Add((byte)(r >= 8 ? 0x49 : 0x48));
            b.Add((byte)(0xB8 | (r & 7)));
            Span<byte> tmp = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(tmp, imm);
            for (int i = 0; i < 8; i++) b.Add(tmp[i]);
        }

        buf.Add(0x9C); // pushfq
        EmitPushReg(buf, scratchA);
        EmitPushReg(buf, scratchB);

        // 1. Address filter
        if (!op.IsRipRelative)
        {
            bool origX = op.Kind switch
            {
                WriteOperandKind.FloatVex2Store => false,
                WriteOperandKind.FloatVex3Store => (op.Vex1 & 0x40) == 0,
                _ => (op.Rex & 0x02) != 0
            };
            bool origB = op.Kind switch
            {
                WriteOperandKind.FloatVex2Store => false,
                WriteOperandKind.FloatVex3Store => (op.Vex1 & 0x20) == 0,
                _ => (op.Rex & 0x01) != 0
            };
            byte leaRex = (byte)(0x48 | (scratchA >= 8 ? 4 : 0) | (origX ? 2 : 0) | (origB ? 1 : 0));
            buf.Add(leaRex);
            buf.Add(0x8D);
            buf.Add((byte)((op.MemModRmTail[0] & 0xC7) | ((scratchA & 7) << 3)));
            for (int i = 1; i < op.MemModRmTail.Length; i++) buf.Add(op.MemModRmTail[i]);

            EmitMovImm64(buf, scratchB, pinnedAddress);
            buf.Add((byte)(0x48 | (scratchB >= 8 ? 4 : 0) | (scratchA >= 8 ? 1 : 0)));
            buf.Add(0x39);
            buf.Add((byte)(0xC0 | ((scratchB & 7) << 3) | (scratchA & 7)));
            buf.Add(0x0F); buf.Add(0x85); // jne .run_orig
            runOrigRel32Offsets.Add(buf.Count);
            buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
        }
        else
        {
            EmitMovImm64(buf, scratchA, pinnedAddress);
        }

        // 2. Optional live object guard filter
        if (hasGuard)
        {
            EmitMovImm64(buf, scratchB, guardAddress);
            if (guardExpected.Length == 4)
            {
                if (scratchB >= 8) buf.Add(0x41);
                buf.Add(0x81);
                buf.Add((byte)((7 << 3) | (scratchB & 7)));
                for (int i = 0; i < 4; i++) buf.Add(guardExpected[i]);
            }
            else
            {
                EmitPushReg(buf, scratchA);
                EmitMovImm64(buf, scratchA, BinaryPrimitives.ReadUInt64LittleEndian(guardExpected));
                buf.Add((byte)(0x48 | (scratchA >= 8 ? 4 : 0) | (scratchB >= 8 ? 1 : 0)));
                buf.Add(0x39);
                buf.Add((byte)(((scratchA & 7) << 3) | (scratchB & 7)));
                EmitPopReg(buf, scratchA);
            }
            buf.Add(0x0F); buf.Add(0x85); // jne .run_orig
            runOrigRel32Offsets.Add(buf.Count);
            buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
        }

        // 3. Compare incoming value vs current [scratchA]; if incoming > current, jump to .run_orig to allow gain!
        int origReg = (op.MemModRmTail[0] >> 3) & 7;
        switch (op.Kind)
        {
            case WriteOperandKind.IntRegStore:
            {
                bool origW = (op.Rex & 0x08) != 0;
                bool origR = (op.Rex & 0x04) != 0;
                byte cmpRex = (byte)(0x40 | (origW ? 8 : 0) | (origR ? 4 : 0) | (scratchA >= 8 ? 1 : 0));
                if (cmpRex != 0x40) buf.Add(cmpRex);
                buf.Add(0x39); // cmp [scratchA], origReg => flags = current - new; JL (0F 8C) means current < new (increase!)
                buf.Add((byte)((origReg << 3) | (scratchA & 7)));
                buf.Add(0x0F); buf.Add(0x8C); // jl .run_orig
                runOrigRel32Offsets.Add(buf.Count);
                buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
                // Blocked decrease: sync origReg = [scratchA]
                if (cmpRex != 0x40) buf.Add(cmpRex);
                buf.Add(0x8B);
                buf.Add((byte)((origReg << 3) | (scratchA & 7)));
                break;
            }
            case WriteOperandKind.IntImm32Store:
            {
                if (op.ImmBytes.Length != 4) return null;
                bool origW = (op.Rex & 0x08) != 0;
                byte cmpRex = (byte)(0x40 | (origW ? 8 : 0) | (scratchA >= 8 ? 1 : 0));
                if (cmpRex != 0x40) buf.Add(cmpRex);
                buf.Add(0x81); // cmp [scratchA], imm32
                buf.Add((byte)((7 << 3) | (scratchA & 7)));
                buf.AddRange(op.ImmBytes);
                buf.Add(0x0F); buf.Add(0x8C); // jl .run_orig
                runOrigRel32Offsets.Add(buf.Count);
                buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
                break;
            }
            case WriteOperandKind.XmmIntStore:
            {
                // Move xmm low 32/64 into scratchB, compare [scratchA] vs scratchB
                buf.Add(0x66);
                bool origW = (op.Rex & 0x08) != 0;
                bool origR = (op.Rex & 0x04) != 0;
                byte mvRex = (byte)(0x40 | (origW ? 8 : 0) | (origR ? 4 : 0) | (scratchB >= 8 ? 1 : 0));
                if (mvRex != 0x40) buf.Add(mvRex);
                buf.Add(0x0F); buf.Add(0x7E); // movd/movq scratchB, xmm
                buf.Add((byte)(0xC0 | (origReg << 3) | (scratchB & 7)));
                byte cmpRex = (byte)(0x40 | (origW ? 8 : 0) | (scratchB >= 8 ? 4 : 0) | (scratchA >= 8 ? 1 : 0));
                if (cmpRex != 0x40) buf.Add(cmpRex);
                buf.Add(0x39); // cmp [scratchA], scratchB
                buf.Add((byte)(((scratchB & 7) << 3) | (scratchA & 7)));
                buf.Add(0x0F); buf.Add(0x8C); // jl .run_orig
                runOrigRel32Offsets.Add(buf.Count);
                buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
                // Sync xmm = [scratchA]
                buf.Add(0x66);
                byte ldRex = (byte)(0x40 | (origW ? 8 : 0) | (origR ? 4 : 0) | (scratchA >= 8 ? 1 : 0));
                if (ldRex != 0x40) buf.Add(ldRex);
                buf.Add(0x0F); buf.Add(0x6E);
                buf.Add((byte)((origReg << 3) | (scratchA & 7)));
                break;
            }
            case WriteOperandKind.FloatSseStore:
            {
                if (op.Prefix == 0xF2) buf.Add(0x66); // ucomisd
                bool origR = (op.Rex & 0x04) != 0;
                byte cmpRex = (byte)(0x40 | (origR ? 4 : 0) | (scratchA >= 8 ? 1 : 0));
                if (cmpRex != 0x40) buf.Add(cmpRex);
                buf.Add(0x0F); buf.Add(0x2E); // ucomiss/ucomisd xmm, [scratchA] => JA (0F 87) means new > current (not NaN)
                buf.Add((byte)((origReg << 3) | (scratchA & 7)));
                buf.Add(0x0F); buf.Add(0x87); // ja .run_orig
                runOrigRel32Offsets.Add(buf.Count);
                buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
                // Blocked decrease: sync xmm = [scratchA]
                buf.Add(op.Prefix);
                if (cmpRex != 0x40) buf.Add(cmpRex);
                buf.Add(0x0F); buf.Add(0x10);
                buf.Add((byte)((origReg << 3) | (scratchA & 7)));
                break;
            }
            case WriteOperandKind.FloatVex2Store:
            case WriteOperandKind.FloatVex3Store:
            {
                buf.Add(0xC4);
                buf.Add((byte)((op.Vex1 & 0x80) | 0x40 | (scratchA >= 8 ? 0x00 : 0x20) | 0x01));
                buf.Add((byte)(0x78 | (op.Prefix == 3 ? 1 : 0)));
                buf.Add(0x2E); // vucomiss/vucomisd xmm, [scratchA]
                buf.Add((byte)((origReg << 3) | (scratchA & 7)));
                buf.Add(0x0F); buf.Add(0x87); // ja .run_orig
                runOrigRel32Offsets.Add(buf.Count);
                buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
                // Sync xmm = [scratchA]
                buf.Add(0xC4);
                buf.Add((byte)((op.Vex1 & 0x80) | 0x40 | (scratchA >= 8 ? 0x00 : 0x20) | 0x01));
                buf.Add((byte)(0x78 | (op.Prefix & 3)));
                buf.Add(0x10);
                buf.Add((byte)((origReg << 3) | (scratchA & 7)));
                break;
            }
            default:
                return null;
        }

        EmitPopReg(buf, scratchB);
        EmitPopReg(buf, scratchA);
        buf.Add(0x9D); // popfq

        buf.Add(0xEB); // jmp rel8 .done
        int jmpDoneRel8Pos = buf.Count;
        buf.Add(0);

        // .run_orig:
        int runOrigOffset = buf.Count;
        foreach (int relPos in runOrigRel32Offsets)
            WriteInt32At(buf, relPos, runOrigOffset - (relPos + 4));

        EmitPopReg(buf, scratchB);
        EmitPopReg(buf, scratchA);
        buf.Add(0x9D);

        buf.AddRange(target.OriginalBytes);
        int origEnd = buf.Count;
        if (op.IsRipRelative)
        {
            int origDispOffset = op.Kind == WriteOperandKind.IntImm32Store ? origEnd - 8 : origEnd - 4;
            long origRel = (long)ripTargetAddr - (long)(caveAddress + (ulong)origEnd);
            if (origRel < int.MinValue || origRel > int.MaxValue) return null;
            WriteInt32At(buf, origDispOffset, (int)origRel);
        }

        int doneOffset = buf.Count;
        int skipDelta = doneOffset - (jmpDoneRel8Pos + 1);
        if (skipDelta is < 0 or > 127) return null;
        buf[jmpDoneRel8Pos] = (byte)skipDelta;

        if (target.TrailingStolenBytes is { Length: > 0 } trailing)
            buf.AddRange(trailing);
        return buf.ToArray();
    }

    /// <summary>
    /// Builds an address-filtered + optional live-guard x64 zero-clamp shellcode (for 0-cooldown / 0-heat / 0-spread).
    /// Non-matching addresses execute the original store untouched; the pinned address is clamped to 0 (+0.0f/+0.0d).
    /// </summary>
    internal static byte[]? BuildPinnedZeroClampShellcode(
        CapturedWriteInstruction target,
        ulong pinnedAddress,
        ulong guardAddress = 0,
        ReadOnlySpan<byte> guardExpected = default,
        ulong caveAddress = 0)
    {
        int expectedBytes = IsDoubleWidthWrite(target) ? 8 : 4;
        Span<byte> zeroBytes = stackalloc byte[expectedBytes];
        zeroBytes.Clear();
        return BuildPinnedFixedValueShellcode(target, pinnedAddress, zeroBytes, guardAddress, guardExpected, caveAddress);
    }

    internal static bool SupportsPinnedGainMultiplierOperand(CapturedWriteInstruction target)
    {
        var op = target.Operand;
        if (op is null || op.UsesRspBase) return false;
        if (op.Kind == WriteOperandKind.IntModifyMem && target.ArithmeticFlagsLiveAfter)
            return false;
        return op.Kind switch
        {
            WriteOperandKind.IntRegStore => true,
            WriteOperandKind.FloatSseStore => true,
            WriteOperandKind.FloatVex2Store or WriteOperandKind.FloatVex3Store => true,
            WriteOperandKind.IntModifyMem => target.Kind == NativeWriteInstructionKind.IntAddOrInc
                && op.Prefix is (0x01 or 0x81 or 0x83 or 0xFF),
            _ => false
        };
    }

    internal static bool SupportsPinnedGainMultiplier(CapturedWriteInstruction target)
        => target.CanNearDetour && SupportsPinnedGainMultiplierOperand(target);

    /// <summary>
    /// Builds an address-filtered + optional live-guard x64 positive-delta gain multiplier shellcode
    /// (e.g. EXP x5, Gold x2, DNA x10). Supports IntRegStore, FloatSseStore (movss/movsd),
    /// AVX2 VEX FloatVex2Store/FloatVex3Store (vmovss/vmovsd), and positive IntModifyMem
    /// (add [mem], reg/imm8/imm32 and inc [mem]). Non-matching addresses (enemies/other entities) and
    /// decreases (spending/damage) execute untouched; only positive gains are amplified by multiplierInt.
    /// </summary>
    internal static byte[]? BuildPinnedGainMultiplierShellcode(
        CapturedWriteInstruction target,
        ulong pinnedAddress,
        int multiplierInt,
        ulong guardAddress = 0,
        ReadOnlySpan<byte> guardExpected = default,
        ulong caveAddress = 0)
    {
        var op = target.Operand;
        if (op is null || !SupportsPinnedGainMultiplierOperand(target))
            return null;
        if (multiplierInt is < 2 or > 1000)
            return null;
        if (pinnedAddress < 0x10000UL || pinnedAddress >= 0x00007FFFFFFFFFFFUL)
            return null;
        if (target.OriginalBytes.Length is < 2 or > 15)
            return null;

        ulong ripTargetAddr = 0;
        if (op.IsRipRelative)
        {
            if (caveAddress == 0 || op.MemModRmTail.Length != 5) return null;
            int origDisp = BinaryPrimitives.ReadInt32LittleEndian(op.MemModRmTail.AsSpan(1, 4));
            ripTargetAddr = (ulong)((long)(target.Address + (ulong)target.OriginalBytes.Length) + origDisp);
            if (ripTargetAddr != pinnedAddress) return null;
        }
        if (!TryPickTwoScratchRegs(op, out int scratchA, out int scratchB))
            return null;

        bool hasGuard = guardAddress >= 0x10000UL && guardAddress < 0x00007FFFFFFFFFFFUL
            && guardExpected.Length is 4 or 8;

        var buf = new List<byte>(224);
        var runOrigRel32Offsets = new List<int>(3);

        static void EmitPushReg(List<byte> b, int r) { if (r >= 8) b.Add(0x41); b.Add((byte)(0x50 | (r & 7))); }
        static void EmitPopReg(List<byte> b, int r) { if (r >= 8) b.Add(0x41); b.Add((byte)(0x58 | (r & 7))); }
        static void EmitMovImm64(List<byte> b, int r, ulong imm)
        {
            b.Add((byte)(r >= 8 ? 0x49 : 0x48));
            b.Add((byte)(0xB8 | (r & 7)));
            Span<byte> tmp = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(tmp, imm);
            for (int i = 0; i < 8; i++) b.Add(tmp[i]);
        }

        buf.Add(0x9C); // pushfq
        EmitPushReg(buf, scratchA);
        EmitPushReg(buf, scratchB);

        // 1. Address filter (handles Legacy REX and VEX2/VEX3 addressing cleanly)
        if (!op.IsRipRelative)
        {
            bool origX = op.Kind switch
            {
                WriteOperandKind.FloatVex2Store => false,
                WriteOperandKind.FloatVex3Store => (op.Vex1 & 0x40) == 0,
                _ => (op.Rex & 0x02) != 0
            };
            bool origB = op.Kind switch
            {
                WriteOperandKind.FloatVex2Store => false,
                WriteOperandKind.FloatVex3Store => (op.Vex1 & 0x20) == 0,
                _ => (op.Rex & 0x01) != 0
            };
            byte leaRex = (byte)(0x48 | (scratchA >= 8 ? 4 : 0) | (origX ? 2 : 0) | (origB ? 1 : 0));
            buf.Add(leaRex);
            buf.Add(0x8D);
            buf.Add((byte)((op.MemModRmTail[0] & 0xC7) | ((scratchA & 7) << 3)));
            for (int i = 1; i < op.MemModRmTail.Length; i++) buf.Add(op.MemModRmTail[i]);

            EmitMovImm64(buf, scratchB, pinnedAddress);
            buf.Add((byte)(0x48 | (scratchB >= 8 ? 4 : 0) | (scratchA >= 8 ? 1 : 0)));
            buf.Add(0x39);
            buf.Add((byte)(0xC0 | ((scratchB & 7) << 3) | (scratchA & 7)));
            buf.Add(0x0F); buf.Add(0x85); // jne .run_orig
            runOrigRel32Offsets.Add(buf.Count);
            buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
        }
        else
        {
            EmitMovImm64(buf, scratchA, pinnedAddress);
        }

        // 2. Optional live object guard filter
        if (hasGuard)
        {
            EmitMovImm64(buf, scratchB, guardAddress);
            if (guardExpected.Length == 4)
            {
                if (scratchB >= 8) buf.Add(0x41);
                buf.Add(0x81);
                buf.Add((byte)((7 << 3) | (scratchB & 7)));
                for (int i = 0; i < 4; i++) buf.Add(guardExpected[i]);
            }
            else
            {
                EmitPushReg(buf, scratchA);
                EmitMovImm64(buf, scratchA, BinaryPrimitives.ReadUInt64LittleEndian(guardExpected));
                buf.Add((byte)(0x48 | (scratchA >= 8 ? 4 : 0) | (scratchB >= 8 ? 1 : 0)));
                buf.Add(0x39);
                buf.Add((byte)(((scratchA & 7) << 3) | (scratchB & 7)));
                EmitPopReg(buf, scratchA);
            }
            buf.Add(0x0F); buf.Add(0x85); // jne .run_orig
            runOrigRel32Offsets.Add(buf.Count);
            buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
        }

        // 3. Amplify positive delta only: if newVal <= oldVal (or delta <= 0), jump to .run_orig untouched!
        int origReg = (op.MemModRmTail[0] >> 3) & 7;
        bool origR = op.Kind is (WriteOperandKind.FloatVex2Store or WriteOperandKind.FloatVex3Store)
            ? (op.Vex1 & 0x80) == 0
            : (op.Rex & 0x04) != 0;

        if (op.Kind == WriteOperandKind.IntRegStore)
        {
            bool origW = (op.Rex & 0x08) != 0;
            // mov scratchB, origReg
            byte movRex = (byte)(0x40 | (origW ? 8 : 0) | (origR ? 4 : 0) | (scratchB >= 8 ? 1 : 0));
            if (movRex != 0x40) buf.Add(movRex);
            buf.Add(0x89);
            buf.Add((byte)(0xC0 | (origReg << 3) | (scratchB & 7)));

            // sub scratchB, [scratchA]  => scratchB = newVal - oldVal
            byte subRex = (byte)(0x40 | (origW ? 8 : 0) | (scratchB >= 8 ? 4 : 0) | (scratchA >= 8 ? 1 : 0));
            if (subRex != 0x40) buf.Add(subRex);
            buf.Add(0x2B);
            buf.Add((byte)(((scratchB & 7) << 3) | (scratchA & 7)));

            // jle .run_orig (delta <= 0 -> spending/damage or unchanged)
            buf.Add(0x0F); buf.Add(0x8E);
            runOrigRel32Offsets.Add(buf.Count);
            buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);

            // imul scratchB, scratchB, multiplierInt
            byte mulRex = (byte)(0x40 | (origW ? 8 : 0) | (scratchB >= 8 ? 5 : 0));
            if (mulRex != 0x40) buf.Add(mulRex);
            buf.Add(0x69);
            buf.Add((byte)(0xC0 | ((scratchB & 7) << 3) | (scratchB & 7)));
            Span<byte> immM = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(immM, multiplierInt);
            for (int i = 0; i < 4; i++) buf.Add(immM[i]);

            // add scratchB, [scratchA]  => oldVal + delta * M
            if (subRex != 0x40) buf.Add(subRex);
            buf.Add(0x03);
            buf.Add((byte)(((scratchB & 7) << 3) | (scratchA & 7)));

            // mov [scratchA], scratchB
            if (subRex != 0x40) buf.Add(subRex);
            buf.Add(0x89);
            buf.Add((byte)(((scratchB & 7) << 3) | (scratchA & 7)));

            // sync origReg = scratchB
            byte syncRex = (byte)(0x40 | (origW ? 8 : 0) | (scratchB >= 8 ? 4 : 0) | (origR ? 1 : 0));
            if (syncRex != 0x40) buf.Add(syncRex);
            buf.Add(0x89);
            buf.Add((byte)(0xC0 | ((scratchB & 7) << 3) | origReg));
        }
        else if (op.Kind == WriteOperandKind.IntModifyMem)
        {
            bool origW = (op.Rex & 0x08) != 0;
            byte addRex = (byte)(0x40 | (origW ? 8 : 0) | (scratchB >= 8 ? 4 : 0) | (scratchA >= 8 ? 1 : 0));
            if (op.Prefix == 0x01) // add [mem], reg
            {
                // mov scratchB, origReg
                byte movRex = (byte)(0x40 | (origW ? 8 : 0) | (origR ? 4 : 0) | (scratchB >= 8 ? 1 : 0));
                if (movRex != 0x40) buf.Add(movRex);
                buf.Add(0x89);
                buf.Add((byte)(0xC0 | (origReg << 3) | (scratchB & 7)));

                // test scratchB, scratchB ; jle .run_orig (only amplify strictly positive delta!)
                byte testRex = (byte)(0x40 | (origW ? 8 : 0) | (scratchB >= 8 ? 5 : 0));
                if (testRex != 0x40) buf.Add(testRex);
                buf.Add(0x85);
                buf.Add((byte)(0xC0 | ((scratchB & 7) << 3) | (scratchB & 7)));
                buf.Add(0x0F); buf.Add(0x8E);
                runOrigRel32Offsets.Add(buf.Count);
                buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);

                // imul scratchB, scratchB, multiplierInt
                if (testRex != 0x40) buf.Add(testRex);
                buf.Add(0x69);
                buf.Add((byte)(0xC0 | ((scratchB & 7) << 3) | (scratchB & 7)));
                Span<byte> immM = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(immM, multiplierInt);
                for (int i = 0; i < 4; i++) buf.Add(immM[i]);

                // add [scratchA], scratchB
                if (addRex != 0x40) buf.Add(addRex);
                buf.Add(0x01);
                buf.Add((byte)(((scratchB & 7) << 3) | (scratchA & 7)));
            }
            else if (op.Prefix is (0x81 or 0x83)) // add [mem], imm32 / imm8
            {
                long delta = op.ImmBytes.Length == 1
                    ? (sbyte)op.ImmBytes[0]
                    : op.ImmBytes.Length == 4
                        ? BinaryPrimitives.ReadInt32LittleEndian(op.ImmBytes)
                        : 0L;
                if (delta <= 0) return null;
                long scaled = delta * multiplierInt;
                if (!origW)
                {
                    if (scaled > int.MaxValue) return null;
                    if (scratchB >= 8) buf.Add(0x41);
                    buf.Add((byte)(0xB8 | (scratchB & 7)));
                    Span<byte> immS = stackalloc byte[4];
                    BinaryPrimitives.WriteInt32LittleEndian(immS, (int)scaled);
                    for (int i = 0; i < 4; i++) buf.Add(immS[i]);
                }
                else
                {
                    EmitMovImm64(buf, scratchB, (ulong)scaled);
                }
                if (addRex != 0x40) buf.Add(addRex);
                buf.Add(0x01); // add [scratchA], scratchB
                buf.Add((byte)(((scratchB & 7) << 3) | (scratchA & 7)));
            }
            else if (op.Prefix == 0xFF) // inc [mem]
            {
                if (scratchB >= 8) buf.Add(0x41);
                buf.Add((byte)(0xB8 | (scratchB & 7))); // mov scratchB_32, multiplierInt (zero-extends to 64-bit)
                Span<byte> immM = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(immM, multiplierInt);
                for (int i = 0; i < 4; i++) buf.Add(immM[i]);
                if (addRex != 0x40) buf.Add(addRex);
                buf.Add(0x01); // add [scratchA], scratchB
                buf.Add((byte)(((scratchB & 7) << 3) | (scratchA & 7)));
            }
            else
            {
                return null;
            }
        }
        else if (op.Kind is (WriteOperandKind.FloatVex2Store or WriteOperandKind.FloatVex3Store))
        {
            byte pp = (byte)(op.Prefix & 3); // 2=F3 (vmovss), 3=F2 (vmovsd)
            byte vexRBit = (byte)(op.Vex1 & 0x80);
            int origFullXmm = (origR ? 8 : 0) | origReg;
            int scratchXmm = origFullXmm == 0 ? 1 : 0; // always 0 or 1
            byte vvvvOrig = (byte)(((~origFullXmm) & 0x0F) << 3);
            byte vvvvScratch = (byte)(((~scratchXmm) & 0x0F) << 3);
            byte scratchAB = (byte)(scratchA >= 8 ? 0x00 : 0x20);
            byte scratchBB = (byte)(scratchB >= 8 ? 0x00 : 0x20);

            // vucomiss/vucomisd origXmm, [scratchA]
            buf.Add(0xC4);
            buf.Add((byte)(vexRBit | 0x40 | scratchAB | 0x01));
            buf.Add((byte)(0x78 | (pp == 3 ? 1 : 0)));
            buf.Add(0x2E);
            buf.Add((byte)((origReg << 3) | (scratchA & 7)));

            // jbe .run_orig (new <= old OR NaN)
            buf.Add(0x0F); buf.Add(0x86);
            runOrigRel32Offsets.Add(buf.Count);
            buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);

            // sub rsp, 16 ; vmovdqu [rsp], scratchXmm
            buf.Add(0x48); buf.Add(0x83); buf.Add(0xEC); buf.Add(0x10);
            buf.Add(0xC5); buf.Add(0xFA); buf.Add(0x7F);
            buf.Add((byte)((scratchXmm << 3) | 4)); buf.Add(0x24);

            // vmovss/vmovsd scratchXmm, [scratchA]
            buf.Add(0xC4);
            buf.Add((byte)(0xC0 | scratchAB | 0x01));
            buf.Add((byte)(0x78 | pp));
            buf.Add(0x10);
            buf.Add((byte)((scratchXmm << 3) | (scratchA & 7)));

            // vsubss/vsubsd origXmm, origXmm, scratchXmm
            buf.Add(0xC4);
            buf.Add((byte)(vexRBit | 0x61));
            buf.Add((byte)(vvvvOrig | pp));
            buf.Add(0x5C);
            buf.Add((byte)(0xC0 | (origReg << 3) | scratchXmm));

            // mov scratchB_32, imm32(multiplierInt)
            if (scratchB >= 8) buf.Add(0x41);
            buf.Add((byte)(0xB8 | (scratchB & 7)));
            Span<byte> immM = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(immM, multiplierInt);
            for (int i = 0; i < 4; i++) buf.Add(immM[i]);

            // vcvtsi2ss/vcvtsi2sd scratchXmm, scratchXmm, scratchB_32
            buf.Add(0xC4);
            buf.Add((byte)(0xC0 | scratchBB | 0x01));
            buf.Add((byte)(vvvvScratch | pp));
            buf.Add(0x2A);
            buf.Add((byte)(0xC0 | (scratchXmm << 3) | (scratchB & 7)));

            // vmulss/vmulsd origXmm, origXmm, scratchXmm
            buf.Add(0xC4);
            buf.Add((byte)(vexRBit | 0x61));
            buf.Add((byte)(vvvvOrig | pp));
            buf.Add(0x59);
            buf.Add((byte)(0xC0 | (origReg << 3) | scratchXmm));

            // vaddss/vaddsd origXmm, origXmm, [scratchA]
            buf.Add(0xC4);
            buf.Add((byte)(vexRBit | 0x40 | scratchAB | 0x01));
            buf.Add((byte)(vvvvOrig | pp));
            buf.Add(0x58);
            buf.Add((byte)((origReg << 3) | (scratchA & 7)));

            // vmovss/vmovsd [scratchA], origXmm
            buf.Add(0xC4);
            buf.Add((byte)(vexRBit | 0x40 | scratchAB | 0x01));
            buf.Add((byte)(0x78 | pp));
            buf.Add(0x11);
            buf.Add((byte)((origReg << 3) | (scratchA & 7)));

            // vmovdqu scratchXmm, [rsp] ; add rsp, 16
            buf.Add(0xC5); buf.Add(0xFA); buf.Add(0x6F);
            buf.Add((byte)((scratchXmm << 3) | 4)); buf.Add(0x24);
            buf.Add(0x48); buf.Add(0x83); buf.Add(0xC4); buf.Add(0x10);
        }
        else // FloatSseStore (movss F3 / movsd F2)
        {
            if (op.Prefix == 0xF2) buf.Add(0x66); // ucomisd
            byte cmpRex = (byte)(0x40 | (origR ? 4 : 0) | (scratchA >= 8 ? 1 : 0));
            if (cmpRex != 0x40) buf.Add(cmpRex);
            buf.Add(0x0F); buf.Add(0x2E); // ucomiss/ucomisd origXmm, [scratchA]
            buf.Add((byte)((origReg << 3) | (scratchA & 7)));

            // jbe .run_orig (CF=1 or ZF=1 => new <= old OR NaN)
            buf.Add(0x0F); buf.Add(0x86);
            runOrigRel32Offsets.Add(buf.Count);
            buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);

            int origFullXmm = (origR ? 8 : 0) | origReg;
            int scratchXmm = origFullXmm == 0 ? 1 : 0; // always 0 or 1 (low3 < 8)

            // sub rsp, 16 ; movdqu [rsp], scratchXmm
            buf.Add(0x48); buf.Add(0x83); buf.Add(0xEC); buf.Add(0x10);
            buf.Add(0xF3); buf.Add(0x0F); buf.Add(0x7F);
            buf.Add((byte)((scratchXmm << 3) | 4)); buf.Add(0x24);

            // movss/movsd scratchXmm, [scratchA] (load oldVal)
            buf.Add(op.Prefix);
            if (scratchA >= 8) buf.Add(0x41);
            buf.Add(0x0F); buf.Add(0x10);
            buf.Add((byte)((scratchXmm << 3) | (scratchA & 7)));

            // subss/subsd origXmm, scratchXmm (delta = newVal - oldVal)
            buf.Add(op.Prefix);
            if (origR) buf.Add(0x44);
            buf.Add(0x0F); buf.Add(0x5C);
            buf.Add((byte)(0xC0 | (origReg << 3) | scratchXmm));

            // mov scratchB_32, imm32(multiplierInt)
            if (scratchB >= 8) buf.Add(0x41);
            buf.Add((byte)(0xB8 | (scratchB & 7)));
            Span<byte> immM = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(immM, multiplierInt);
            for (int i = 0; i < 4; i++) buf.Add(immM[i]);

            // cvtsi2ss/cvtsi2sd scratchXmm, scratchB_32
            buf.Add(op.Prefix);
            if (scratchB >= 8) buf.Add(0x41);
            buf.Add(0x0F); buf.Add(0x2A);
            buf.Add((byte)(0xC0 | (scratchXmm << 3) | (scratchB & 7)));

            // mulss/mulsd origXmm, scratchXmm (delta * M)
            buf.Add(op.Prefix);
            if (origR) buf.Add(0x44);
            buf.Add(0x0F); buf.Add(0x59);
            buf.Add((byte)(0xC0 | (origReg << 3) | scratchXmm));

            // addss/addsd origXmm, [scratchA] (oldVal + delta * M)
            buf.Add(op.Prefix);
            if (cmpRex != 0x40) buf.Add(cmpRex);
            buf.Add(0x0F); buf.Add(0x58);
            buf.Add((byte)((origReg << 3) | (scratchA & 7)));

            // movss/movsd [scratchA], origXmm
            buf.Add(op.Prefix);
            if (cmpRex != 0x40) buf.Add(cmpRex);
            buf.Add(0x0F); buf.Add(0x11);
            buf.Add((byte)((origReg << 3) | (scratchA & 7)));

            // movdqu scratchXmm, [rsp] ; add rsp, 16
            buf.Add(0xF3); buf.Add(0x0F); buf.Add(0x6F);
            buf.Add((byte)((scratchXmm << 3) | 4)); buf.Add(0x24);
            buf.Add(0x48); buf.Add(0x83); buf.Add(0xC4); buf.Add(0x10);
        }

        EmitPopReg(buf, scratchB);
        EmitPopReg(buf, scratchA);
        buf.Add(0x9D); // popfq

        buf.Add(0xEB); // jmp rel8 .done
        int jmpDoneRel8Pos = buf.Count;
        buf.Add(0);

        // .run_orig:
        int runOrigOffset = buf.Count;
        foreach (int relPos in runOrigRel32Offsets)
            WriteInt32At(buf, relPos, runOrigOffset - (relPos + 4));

        EmitPopReg(buf, scratchB);
        EmitPopReg(buf, scratchA);
        buf.Add(0x9D);

        buf.AddRange(target.OriginalBytes);
        int origEnd = buf.Count;
        if (op.IsRipRelative)
        {
            long origRel = (long)ripTargetAddr - (long)(caveAddress + (ulong)origEnd);
            if (origRel < int.MinValue || origRel > int.MaxValue) return null;
            WriteInt32At(buf, origEnd - 4, (int)origRel);
        }

        int doneOffset = buf.Count;
        int skipDelta = doneOffset - (jmpDoneRel8Pos + 1);
        if (skipDelta is < 0 or > 127) return null;
        buf[jmpDoneRel8Pos] = (byte)skipDelta;

        if (target.TrailingStolenBytes is { Length: > 0 } trailing)
            buf.AddRange(trailing);
        return buf.ToArray();
    }

    public CodePatchResult ApplyPinnedGainMultiplierDetour(
        IMemorySource source,
        CapturedWriteInstruction target,
        ulong pinnedAddress,
        int multiplierInt,
        ulong guardAddress = 0,
        byte[]? guardExpected = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        if (!SupportsPinnedGainMultiplier(target))
            return new(false, false, "该写入指令暂不支持定向正向倍率代码锁跳板。");

        string mode = $"pinned_gain_x{multiplierInt}@0x{pinnedAddress:X}";
        return ApplyNearDetourCaveFactory(source, target,
            caveAddr => BuildPinnedGainMultiplierShellcode(target, pinnedAddress, multiplierInt,
                guardAddress, guardExpected ?? ReadOnlySpan<byte>.Empty, caveAddr),
            mode: mode);
    }

    public CodePatchResult ApplyPinnedNonDecreasingDetour(
        IMemorySource source,
        CapturedWriteInstruction target,
        ulong pinnedAddress,
        ulong guardAddress = 0,
        byte[]? guardExpected = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        if (!target.CanNonDecreasingDetour)
            return new(false, false, "该写入指令不支持定向只增不减代码锁跳板。");

        string mode = $"pinned_nondec@0x{pinnedAddress:X}";
        return ApplyNearDetourCaveFactory(source, target,
            caveAddr => BuildPinnedNonDecreasingShellcode(target, pinnedAddress,
                guardAddress, guardExpected ?? ReadOnlySpan<byte>.Empty, caveAddr),
            mode: mode);
    }

    public CodePatchResult ApplyPinnedZeroClampDetour(
        IMemorySource source,
        CapturedWriteInstruction target,
        ulong pinnedAddress,
        ulong guardAddress = 0,
        byte[]? guardExpected = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        if (!target.CanFixedValueDetour)
            return new(false, false, "该写入指令不支持定向归零代码锁跳板。");

        string mode = $"pinned_zero@0x{pinnedAddress:X}";
        return ApplyNearDetourCaveFactory(source, target,
            caveAddr => BuildPinnedZeroClampShellcode(target, pinnedAddress,
                guardAddress, guardExpected ?? ReadOnlySpan<byte>.Empty, caveAddr),
            mode: mode);
    }

    public CodePatchResult ApplyPinnedTargetValueDetour(
        IMemorySource source,
        CapturedWriteInstruction target,
        ulong pinnedAddress,
        byte[] valueBytes,
        ulong guardAddress = 0,
        byte[]? guardExpected = null,
        string displayValue = "")
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(valueBytes);
        if (!target.CanFixedValueDetour)
            return new(false, false, "该写入指令不支持定向零延迟代码锁跳板。");
        if (valueBytes.Length is not (4 or 8))
            return new(false, false, "定向零延迟代码锁仅支持 4 或 8 字节标量。");

        string mode = string.IsNullOrWhiteSpace(displayValue)
            ? $"pinned:0x{pinnedAddress:X}"
            : $"pinned:{displayValue}@0x{pinnedAddress:X}";
        return ApplyNearDetourCaveFactory(source, target,
            caveAddr => BuildPinnedFixedValueShellcode(target, pinnedAddress, valueBytes,
                guardAddress, guardExpected ?? ReadOnlySpan<byte>.Empty, caveAddr),
            mode: mode);
    }

    internal static bool SupportsFactionReverseDamage(CapturedWriteInstruction target) =>
        target.CanNearDetour
        && !target.ArithmeticFlagsLiveAfter
        && target.Operand is { IsRipRelative: false, UsesRspBase: false, Kind: WriteOperandKind.IntRegStore or WriteOperandKind.FloatSseStore or WriteOperandKind.FloatVex2Store or WriteOperandKind.FloatVex3Store };

    /// <summary>
    /// Builds a faction-aware x64 reverse-damage code cave for a shared HP-writing instruction:
    /// - Any write targeting one of <paramref name="alliedAddresses"/> (1..8 player/party HP addresses) is
    ///   protected from decreasing damage when <paramref name="protectAllies"/> is true (heals pass normally),
    ///   or executed untouched when false.
    /// - Any STRICTLY DECREASING write (<c>newVal &lt; oldVal</c>, rejecting heals/spawns/NaN) targeting a
    ///   NON-allied address (enemy!) either sets HP to 0 (<paramref name="oneHitKill"/>) or multiplies the
    ///   damage delta by <paramref name="multiplierInt"/> (clamped to &gt;= 0).
    /// </summary>
    internal static byte[]? BuildFactionReverseDamageShellcode(
        CapturedWriteInstruction target,
        IReadOnlyList<ulong> alliedAddresses,
        int multiplierInt,
        bool oneHitKill,
        bool protectAllies,
        ulong caveAddress = 0)
    {
        var op = target.Operand;
        if (op is null || !SupportsFactionReverseDamage(target))
            return null;
        if (!oneHitKill && multiplierInt is < 2 or > 1000)
            return null;
        if (alliedAddresses is null || alliedAddresses.Count is < 1 or > 8)
            return null;
        foreach (ulong a in alliedAddresses)
            if (a < 0x10000UL || a >= 0x00007FFFFFFFFFFFUL) return null;
        if (target.OriginalBytes.Length is < 2 or > 15)
            return null;
        if (!TryPickTwoScratchRegs(op, out int scratchA, out int scratchB))
            return null;

        var buf = new List<byte>(320);
        var runOrigRel32Offsets = new List<int>(6);
        var allyRel32Offsets = new List<int>(8);
        var doneRel32Offsets = new List<int>(3);

        static void EmitPushReg(List<byte> b, int r) { if (r >= 8) b.Add(0x41); b.Add((byte)(0x50 | (r & 7))); }
        static void EmitPopReg(List<byte> b, int r) { if (r >= 8) b.Add(0x41); b.Add((byte)(0x58 | (r & 7))); }
        static void EmitMovImm64(List<byte> b, int r, ulong imm)
        {
            b.Add((byte)(r >= 8 ? 0x49 : 0x48));
            b.Add((byte)(0xB8 | (r & 7)));
            Span<byte> tmp = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(tmp, imm);
            for (int i = 0; i < 8; i++) b.Add(tmp[i]);
        }

        buf.Add(0x9C); // pushfq
        EmitPushReg(buf, scratchA);
        EmitPushReg(buf, scratchB);

        // 1. Compute effective target memory address -> scratchA
        bool origX = op.Kind switch
        {
            WriteOperandKind.FloatVex2Store => false,
            WriteOperandKind.FloatVex3Store => (op.Vex1 & 0x40) == 0,
            _ => (op.Rex & 0x02) != 0
        };
        bool origB = op.Kind switch
        {
            WriteOperandKind.FloatVex2Store => false,
            WriteOperandKind.FloatVex3Store => (op.Vex1 & 0x20) == 0,
            _ => (op.Rex & 0x01) != 0
        };
        byte leaRex = (byte)(0x48 | (scratchA >= 8 ? 4 : 0) | (origX ? 2 : 0) | (origB ? 1 : 0));
        buf.Add(leaRex);
        buf.Add(0x8D);
        buf.Add((byte)((op.MemModRmTail[0] & 0xC7) | ((scratchA & 7) << 3)));
        for (int i = 1; i < op.MemModRmTail.Length; i++) buf.Add(op.MemModRmTail[i]);

        // 2. Allied safe-list check: never amplify damage against ANY player or allied party member!
        foreach (ulong allyAddr in alliedAddresses)
        {
            EmitMovImm64(buf, scratchB, allyAddr);
            buf.Add((byte)(0x48 | (scratchB >= 8 ? 4 : 0) | (scratchA >= 8 ? 1 : 0)));
            buf.Add(0x39);
            buf.Add((byte)(0xC0 | ((scratchB & 7) << 3) | (scratchA & 7)));
            buf.Add(0x0F); buf.Add(0x84); // je .is_ally (or .run_orig if !protectAllies)
            if (protectAllies) allyRel32Offsets.Add(buf.Count);
            else runOrigRel32Offsets.Add(buf.Count);
            buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
        }

        // 3. Enemy path (non-allied address!): fire ONLY when newVal < oldVal (strict damage write).
        int origReg = (op.MemModRmTail[0] >> 3) & 7;
        bool origR = op.Kind is (WriteOperandKind.FloatVex2Store or WriteOperandKind.FloatVex3Store)
            ? (op.Vex1 & 0x80) == 0
            : (op.Rex & 0x04) != 0;

        if (op.Kind == WriteOperandKind.IntRegStore)
        {
            bool origW = (op.Rex & 0x08) != 0;
            byte memOpRex = (byte)(0x40 | (origW ? 8 : 0) | (scratchB >= 8 ? 4 : 0) | (scratchA >= 8 ? 1 : 0));
            // mov scratchB, [scratchA]  (oldVal)
            if (memOpRex != 0x40) buf.Add(memOpRex);
            buf.Add(0x8B);
            buf.Add((byte)(((scratchB & 7) << 3) | (scratchA & 7)));

            // sub scratchB, origReg  (damage = oldVal - newVal)
            byte subRex = (byte)(0x40 | (origW ? 8 : 0) | (origR ? 4 : 0) | (scratchB >= 8 ? 1 : 0));
            if (subRex != 0x40) buf.Add(subRex);
            buf.Add(0x29);
            buf.Add((byte)(0xC0 | (origReg << 3) | (scratchB & 7)));

            // jle .run_orig (damage <= 0 => heal/init/unchanged!)
            buf.Add(0x0F); buf.Add(0x8E);
            runOrigRel32Offsets.Add(buf.Count);
            buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);

            if (oneHitKill)
            {
                // xor origReg, origReg (zeroes 32 or 64 bit register)
                byte xorRex = (byte)(0x40 | (origR ? 5 : 0));
                if (xorRex != 0x40) buf.Add(xorRex);
                buf.Add(0x31);
                buf.Add((byte)(0xC0 | (origReg << 3) | origReg));
            }
            else
            {
                // imul scratchB, scratchB, multiplierInt
                byte mulRex = (byte)(0x40 | (origW ? 8 : 0) | (scratchB >= 8 ? 5 : 0));
                if (mulRex != 0x40) buf.Add(mulRex);
                buf.Add(0x69);
                buf.Add((byte)(0xC0 | ((scratchB & 7) << 3) | (scratchB & 7)));
                Span<byte> immM = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(immM, multiplierInt);
                for (int i = 0; i < 4; i++) buf.Add(immM[i]);

                // mov origReg, [scratchA]  (oldVal)
                byte loadOrigRex = (byte)(0x40 | (origW ? 8 : 0) | (origR ? 4 : 0) | (scratchA >= 8 ? 1 : 0));
                if (loadOrigRex != 0x40) buf.Add(loadOrigRex);
                buf.Add(0x8B);
                buf.Add((byte)((origReg << 3) | (scratchA & 7)));

                // sub origReg, scratchB  (oldVal - damage * M)
                byte subOrigRex = (byte)(0x40 | (origW ? 8 : 0) | (scratchB >= 8 ? 4 : 0) | (origR ? 1 : 0));
                if (subOrigRex != 0x40) buf.Add(subOrigRex);
                buf.Add(0x29);
                buf.Add((byte)(0xC0 | ((scratchB & 7) << 3) | origReg));

                // jge .store_int (clamp negative HP to 0)
                buf.Add(0x7D);
                int clampJmpPos = buf.Count;
                buf.Add(0);
                byte xorRex = (byte)(0x40 | (origR ? 5 : 0));
                if (xorRex != 0x40) buf.Add(xorRex);
                buf.Add(0x31);
                buf.Add((byte)(0xC0 | (origReg << 3) | origReg));
                buf[clampJmpPos] = (byte)(buf.Count - (clampJmpPos + 1));
            }

            // mov [scratchA], origReg
            byte stRex = (byte)(0x40 | (origW ? 8 : 0) | (origR ? 4 : 0) | (scratchA >= 8 ? 1 : 0));
            if (stRex != 0x40) buf.Add(stRex);
            buf.Add(0x89);
            buf.Add((byte)((origReg << 3) | (scratchA & 7)));
        }
        else if (op.Kind is (WriteOperandKind.FloatVex2Store or WriteOperandKind.FloatVex3Store))
        {
            byte pp = (byte)(op.Prefix & 3); // 2=F3 (vmovss), 3=F2 (vmovsd)
            byte vexRBit = (byte)(op.Vex1 & 0x80);
            int origFullXmm = (origR ? 8 : 0) | origReg;
            int scratchXmm = origFullXmm == 0 ? 1 : 0;
            byte vvvvOrig = (byte)(((~origFullXmm) & 0x0F) << 3);
            byte vvvvScratch = (byte)(((~scratchXmm) & 0x0F) << 3);
            byte scratchAB = (byte)(scratchA >= 8 ? 0x00 : 0x20);
            byte scratchBB = (byte)(scratchB >= 8 ? 0x00 : 0x20);

            // vucomiss/vucomisd origXmm, [scratchA]
            buf.Add(0xC4);
            buf.Add((byte)(vexRBit | 0x40 | scratchAB | 0x01));
            buf.Add((byte)(0x78 | (pp == 3 ? 1 : 0)));
            buf.Add(0x2E);
            buf.Add((byte)((origReg << 3) | (scratchA & 7)));

            // jp .run_orig (NaN) ; jae .run_orig (newVal >= oldVal -> heal/init!)
            buf.Add(0x0F); buf.Add(0x8A);
            runOrigRel32Offsets.Add(buf.Count);
            buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
            buf.Add(0x0F); buf.Add(0x83);
            runOrigRel32Offsets.Add(buf.Count);
            buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);

            if (oneHitKill)
            {
                // vxorps origXmm, origXmm, origXmm
                buf.Add(0xC4);
                buf.Add((byte)(vexRBit | 0x40 | (origR ? 0x00 : 0x20) | 0x01));
                buf.Add((byte)(vvvvOrig));
                buf.Add(0x57);
                buf.Add((byte)(0xC0 | (origReg << 3) | origReg));
            }
            else
            {
                // sub rsp, 16 ; vmovdqu [rsp], scratchXmm
                buf.Add(0x48); buf.Add(0x83); buf.Add(0xEC); buf.Add(0x10);
                buf.Add(0xC5); buf.Add(0xFA); buf.Add(0x7F);
                buf.Add((byte)((scratchXmm << 3) | 4)); buf.Add(0x24);

                // vmovss/vmovsd scratchXmm, [scratchA] (oldVal)
                buf.Add(0xC4);
                buf.Add((byte)(0xC0 | scratchAB | 0x01));
                buf.Add((byte)(0x78 | pp));
                buf.Add(0x10);
                buf.Add((byte)((scratchXmm << 3) | (scratchA & 7)));

                // vsubss/vsubsd scratchXmm, scratchXmm, origXmm (damage = old - new)
                buf.Add(0xC4);
                buf.Add((byte)(0xC0 | (origR ? 0x00 : 0x20) | 0x01));
                buf.Add((byte)(vvvvScratch | pp));
                buf.Add(0x5C);
                buf.Add((byte)(0xC0 | (scratchXmm << 3) | origReg));

                // mov scratchB_32, M ; vcvtsi2ss/vcvtsi2sd origXmm, origXmm, scratchB_32
                if (scratchB >= 8) buf.Add(0x41);
                buf.Add((byte)(0xB8 | (scratchB & 7)));
                Span<byte> immM = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(immM, multiplierInt);
                for (int i = 0; i < 4; i++) buf.Add(immM[i]);

                buf.Add(0xC4);
                buf.Add((byte)(vexRBit | 0x40 | scratchBB | 0x01));
                buf.Add((byte)(vvvvOrig | pp));
                buf.Add(0x2A);
                buf.Add((byte)(0xC0 | (origReg << 3) | (scratchB & 7)));

                // vmulss/vmulsd scratchXmm, scratchXmm, origXmm (amplifiedDmg)
                buf.Add(0xC4);
                buf.Add((byte)(0xC0 | (origR ? 0x00 : 0x20) | 0x01));
                buf.Add((byte)(vvvvScratch | pp));
                buf.Add(0x59);
                buf.Add((byte)(0xC0 | (scratchXmm << 3) | origReg));

                // vmovss/vmovsd origXmm, [scratchA] (oldVal)
                buf.Add(0xC4);
                buf.Add((byte)(vexRBit | 0x40 | scratchAB | 0x01));
                buf.Add((byte)(0x78 | pp));
                buf.Add(0x10);
                buf.Add((byte)((origReg << 3) | (scratchA & 7)));

                // vsubss/vsubsd origXmm, origXmm, scratchXmm (oldVal - amplifiedDmg)
                buf.Add(0xC4);
                buf.Add((byte)(vexRBit | 0x61));
                buf.Add((byte)(vvvvOrig | pp));
                buf.Add(0x5C);
                buf.Add((byte)(0xC0 | (origReg << 3) | scratchXmm));

                // vxorps scratchXmm, scratchXmm, scratchXmm ; vmaxss/vmaxsd origXmm, origXmm, scratchXmm (clamp >= 0)
                buf.Add(0xC5); buf.Add((byte)((((~scratchXmm) & 0x0F) << 3))); buf.Add(0x57);
                buf.Add((byte)(0xC0 | (scratchXmm << 3) | scratchXmm));
                buf.Add(0xC4);
                buf.Add((byte)(vexRBit | 0x61));
                buf.Add((byte)(vvvvOrig | pp));
                buf.Add(0x5F);
                buf.Add((byte)(0xC0 | (origReg << 3) | scratchXmm));

                // vmovdqu scratchXmm, [rsp] ; add rsp, 16
                buf.Add(0xC5); buf.Add(0xFA); buf.Add(0x6F);
                buf.Add((byte)((scratchXmm << 3) | 4)); buf.Add(0x24);
                buf.Add(0x48); buf.Add(0x83); buf.Add(0xC4); buf.Add(0x10);
            }

            // vmovss/vmovsd [scratchA], origXmm
            buf.Add(0xC4);
            buf.Add((byte)(vexRBit | 0x40 | scratchAB | 0x01));
            buf.Add((byte)(0x78 | pp));
            buf.Add(0x11);
            buf.Add((byte)((origReg << 3) | (scratchA & 7)));
        }
        else // FloatSseStore (movss F3 / movsd F2)
        {
            if (op.Prefix == 0xF2) buf.Add(0x66);
            byte cmpRex = (byte)(0x40 | (origR ? 4 : 0) | (scratchA >= 8 ? 1 : 0));
            if (cmpRex != 0x40) buf.Add(cmpRex);
            buf.Add(0x0F); buf.Add(0x2E); // ucomiss/ucomisd origXmm, [scratchA]
            buf.Add((byte)((origReg << 3) | (scratchA & 7)));

            // jp .run_orig (NaN) ; jae .run_orig (newVal >= oldVal -> heal/init!)
            buf.Add(0x0F); buf.Add(0x8A);
            runOrigRel32Offsets.Add(buf.Count);
            buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
            buf.Add(0x0F); buf.Add(0x83);
            runOrigRel32Offsets.Add(buf.Count);
            buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);

            if (oneHitKill)
            {
                if (origR) buf.Add(0x45);
                buf.Add(0x0F); buf.Add(0x57); // xorps origXmm, origXmm
                buf.Add((byte)(0xC0 | (origReg << 3) | origReg));
            }
            else
            {
                int origFullXmm = (origR ? 8 : 0) | origReg;
                int scratchXmm = origFullXmm == 0 ? 1 : 0;

                // sub rsp, 16 ; movdqu [rsp], scratchXmm
                buf.Add(0x48); buf.Add(0x83); buf.Add(0xEC); buf.Add(0x10);
                buf.Add(0xF3); buf.Add(0x0F); buf.Add(0x7F);
                buf.Add((byte)((scratchXmm << 3) | 4)); buf.Add(0x24);

                // movss/movsd scratchXmm, [scratchA] (oldVal)
                buf.Add(op.Prefix);
                if (scratchA >= 8) buf.Add(0x41);
                buf.Add(0x0F); buf.Add(0x10);
                buf.Add((byte)((scratchXmm << 3) | (scratchA & 7)));

                // subss/subsd scratchXmm, origXmm (damage = old - new)
                buf.Add(op.Prefix);
                if (origR) buf.Add(0x41);
                buf.Add(0x0F); buf.Add(0x5C);
                buf.Add((byte)(0xC0 | (scratchXmm << 3) | origReg));

                // mov scratchB_32, M ; cvtsi2ss/cvtsi2sd origXmm, scratchB_32
                if (scratchB >= 8) buf.Add(0x41);
                buf.Add((byte)(0xB8 | (scratchB & 7)));
                Span<byte> immM = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(immM, multiplierInt);
                for (int i = 0; i < 4; i++) buf.Add(immM[i]);

                buf.Add(op.Prefix);
                byte cvtRex = (byte)(0x40 | (origR ? 4 : 0) | (scratchB >= 8 ? 1 : 0));
                if (cvtRex != 0x40) buf.Add(cvtRex);
                buf.Add(0x0F); buf.Add(0x2A);
                buf.Add((byte)(0xC0 | (origReg << 3) | (scratchB & 7)));

                // mulss/mulsd scratchXmm, origXmm (amplifiedDmg)
                buf.Add(op.Prefix);
                if (origR) buf.Add(0x41);
                buf.Add(0x0F); buf.Add(0x59);
                buf.Add((byte)(0xC0 | (scratchXmm << 3) | origReg));

                // movss/movsd origXmm, [scratchA] (oldVal)
                buf.Add(op.Prefix);
                if (cmpRex != 0x40) buf.Add(cmpRex);
                buf.Add(0x0F); buf.Add(0x10);
                buf.Add((byte)((origReg << 3) | (scratchA & 7)));

                // subss/subsd origXmm, scratchXmm (oldVal - amplifiedDmg)
                buf.Add(op.Prefix);
                if (origR) buf.Add(0x44);
                buf.Add(0x0F); buf.Add(0x5C);
                buf.Add((byte)(0xC0 | (origReg << 3) | scratchXmm));

                // xorps scratchXmm, scratchXmm ; maxss/maxsd origXmm, scratchXmm (clamp >= 0)
                buf.Add(0x0F); buf.Add(0x57);
                buf.Add((byte)(0xC0 | (scratchXmm << 3) | scratchXmm));
                buf.Add(op.Prefix);
                if (origR) buf.Add(0x44);
                buf.Add(0x0F); buf.Add(0x5F);
                buf.Add((byte)(0xC0 | (origReg << 3) | scratchXmm));

                // movdqu scratchXmm, [rsp] ; add rsp, 16
                buf.Add(0xF3); buf.Add(0x0F); buf.Add(0x6F);
                buf.Add((byte)((scratchXmm << 3) | 4)); buf.Add(0x24);
                buf.Add(0x48); buf.Add(0x83); buf.Add(0xC4); buf.Add(0x10);
            }

            // movss/movsd [scratchA], origXmm
            buf.Add(op.Prefix);
            if (cmpRex != 0x40) buf.Add(cmpRex);
            buf.Add(0x0F); buf.Add(0x11);
            buf.Add((byte)((origReg << 3) | (scratchA & 7)));
        }

        // Jump to .done_skip_orig
        buf.Add(0xE9);
        doneRel32Offsets.Add(buf.Count);
        buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);

        // .is_ally (only when protectAllies == true): allow heals (new >= old), block damage (new < old)!
        if (protectAllies)
        {
            int allyOffset = buf.Count;
            foreach (int relPos in allyRel32Offsets)
                WriteInt32At(buf, relPos, allyOffset - (relPos + 4));

            if (op.Kind == WriteOperandKind.IntRegStore)
            {
                bool origW = (op.Rex & 0x08) != 0;
                byte cmpRex = (byte)(0x40 | (origW ? 8 : 0) | (origR ? 4 : 0) | (scratchA >= 8 ? 1 : 0));
                if (cmpRex != 0x40) buf.Add(cmpRex);
                buf.Add(0x3B); // cmp origReg, [scratchA]
                buf.Add((byte)((origReg << 3) | (scratchA & 7)));
                buf.Add(0x0F); buf.Add(0x8D); // jge .run_orig (heal or equal)
                runOrigRel32Offsets.Add(buf.Count);
                buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
                // Block damage: sync origReg = [scratchA] and skip store!
                if (cmpRex != 0x40) buf.Add(cmpRex);
                buf.Add(0x8B);
                buf.Add((byte)((origReg << 3) | (scratchA & 7)));
            }
            else if (op.Kind is (WriteOperandKind.FloatVex2Store or WriteOperandKind.FloatVex3Store))
            {
                byte pp = (byte)(op.Prefix & 3);
                byte vexRBit = (byte)(op.Vex1 & 0x80);
                byte scratchAB = (byte)(scratchA >= 8 ? 0x00 : 0x20);
                buf.Add(0xC4);
                buf.Add((byte)(vexRBit | 0x40 | scratchAB | 0x01));
                buf.Add((byte)(0x78 | (pp == 3 ? 1 : 0)));
                buf.Add(0x2E);
                buf.Add((byte)((origReg << 3) | (scratchA & 7)));
                buf.Add(0x0F); buf.Add(0x8A); // jp .run_orig
                runOrigRel32Offsets.Add(buf.Count);
                buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
                buf.Add(0x0F); buf.Add(0x83); // jae .run_orig
                runOrigRel32Offsets.Add(buf.Count);
                buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
                // Sync origXmm = [scratchA]
                buf.Add(0xC4);
                buf.Add((byte)(vexRBit | 0x40 | scratchAB | 0x01));
                buf.Add((byte)(0x78 | pp));
                buf.Add(0x10);
                buf.Add((byte)((origReg << 3) | (scratchA & 7)));
            }
            else // FloatSseStore
            {
                if (op.Prefix == 0xF2) buf.Add(0x66);
                byte cmpRex = (byte)(0x40 | (origR ? 4 : 0) | (scratchA >= 8 ? 1 : 0));
                if (cmpRex != 0x40) buf.Add(cmpRex);
                buf.Add(0x0F); buf.Add(0x2E);
                buf.Add((byte)((origReg << 3) | (scratchA & 7)));
                buf.Add(0x0F); buf.Add(0x8A); // jp .run_orig
                runOrigRel32Offsets.Add(buf.Count);
                buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
                buf.Add(0x0F); buf.Add(0x83); // jae .run_orig
                runOrigRel32Offsets.Add(buf.Count);
                buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
                buf.Add(op.Prefix);
                if (cmpRex != 0x40) buf.Add(cmpRex);
                buf.Add(0x0F); buf.Add(0x10);
                buf.Add((byte)((origReg << 3) | (scratchA & 7)));
            }
            buf.Add(0xE9);
            doneRel32Offsets.Add(buf.Count);
            buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
        }

        // .done_skip_orig:
        int doneSkipOffset = buf.Count;
        foreach (int relPos in doneRel32Offsets)
            WriteInt32At(buf, relPos, doneSkipOffset - (relPos + 4));
        EmitPopReg(buf, scratchB);
        EmitPopReg(buf, scratchA);
        buf.Add(0x9D); // popfq
        buf.Add(0xEB); // jmp rel8 .after_orig
        int jmpAfterRel8Pos = buf.Count;
        buf.Add(0);

        // .run_orig:
        int runOrigOffset = buf.Count;
        foreach (int relPos in runOrigRel32Offsets)
            WriteInt32At(buf, relPos, runOrigOffset - (relPos + 4));
        EmitPopReg(buf, scratchB);
        EmitPopReg(buf, scratchA);
        buf.Add(0x9D); // popfq
        buf.AddRange(target.OriginalBytes);

        int afterOrigOffset = buf.Count;
        int skipDelta = afterOrigOffset - (jmpAfterRel8Pos + 1);
        if (skipDelta is < 0 or > 127) return null;
        buf[jmpAfterRel8Pos] = (byte)skipDelta;

        if (target.TrailingStolenBytes is { Length: > 0 } trailing)
            buf.AddRange(trailing);
        return buf.ToArray();
    }

    public CodePatchResult ApplyFactionReverseDamageDetour(
        IMemorySource source,
        CapturedWriteInstruction target,
        IReadOnlyList<ulong> alliedAddresses,
        int multiplierInt,
        bool oneHitKill,
        bool protectAllies = true)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        if (!SupportsFactionReverseDamage(target))
            return new(false, false, "该血量写入指令暂不支持阵营区分反向伤害跳板。");
        string mode = oneHitKill
            ? $"faction_ohk(allies={alliedAddresses.Count},protect={protectAllies})"
            : $"faction_dmg_x{multiplierInt}(allies={alliedAddresses.Count},protect={protectAllies})";
        return ApplyNearDetourCaveFactory(source, target,
            caveAddr => BuildFactionReverseDamageShellcode(target, alliedAddresses, multiplierInt, oneHitKill, protectAllies, caveAddr),
            mode: mode);
    }

    public CodePatchResult ApplyGuardedBranchBypassPatch(IMemorySource source, CapturedCostBranch branch)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(branch);
        if (branch.OriginalBytes.Length is not (2 or 6) || branch.OriginalBytes.Length != branch.ReplacementBytes.Length)
            return new(false, false, "成本校验分支字节长度不符合安全补丁约束。");
        string mode = branch.IsFallthroughAfford ? "cost_branch_nop" : "cost_branch_jmp";
        string summary = $"免消耗分支跳过（{branch.ComparisonSummary} ; {branch.BranchSummary}）";
        return ApplyBytesPatchCore(source, branch.BranchAddress, branch.OriginalBytes, branch.ReplacementBytes,
            codeCaveAddress: 0, mode: mode, moduleName: branch.ModuleName, rva: branch.Rva, summary: summary);
    }

    public CodePatchResult ApplyNearDetourCave(IMemorySource source, CapturedWriteInstruction target, byte[] shellcodeBody) =>
        ApplyNearDetourCaveFactory(source, target, _ => shellcodeBody, mode: "detour");

    CodePatchResult ApplyNearDetourCaveFactory(
        IMemorySource source,
        CapturedWriteInstruction target,
        Func<ulong, byte[]?> buildShellcode,
        string mode)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(buildShellcode);
        if (source is not NativeMemorySource || !source.IsAlive)
            return new(false, false, "仅支持对活体原生进程部署代码跳板。");

        byte[] stolenBytes;
        if (target.OriginalBytes.Length >= 5 || target.TrailingStolenBytes is not { Length: > 0 })
        {
            stolenBytes = target.OriginalBytes;
        }
        else if (target.TrailingEndsWithRet && target.TrailingPaddingBytes > 0)
        {
            int totalSiteLen = target.OriginalBytes.Length + target.TrailingStolenBytes.Length + target.TrailingPaddingBytes;
            stolenBytes = new byte[totalSiteLen];
            if (!source.Read(target.Address, stolenBytes, stolenBytes.Length)
                || !stolenBytes.AsSpan(0, target.OriginalBytes.Length).SequenceEqual(target.OriginalBytes)
                || !stolenBytes.AsSpan(target.OriginalBytes.Length, target.TrailingStolenBytes.Length).SequenceEqual(target.TrailingStolenBytes))
                return new(false, false, "短函数结尾填充字节核验不一致，安全拒写代码跳板。");
        }
        else
        {
            stolenBytes = [.. target.OriginalBytes, .. target.TrailingStolenBytes];
        }

        if (!target.CanNearDetour || stolenBytes.Length < 5)
            return new(false, false, "目标指令长度不足 5 字节，无法安全安装近跳转跳板。");
        if (!IsAntiCheatClean(source))
            return new(false, false, "检测到反作弊组件，已阻止代码补丁。");
        if (activePatches.ContainsKey(target.Address))
            return new(false, false, "该指令地址已存在活动补丁，请先还原。");

        IntPtr hProc = OpenProcess(ProcessVmOperation | ProcessVmRead | ProcessVmWrite | ProcessQueryLimitedInformation, false, source.ProcessId);
        if (hProc == IntPtr.Zero)
            return new(false, false, $"无法打开目标进程代码段（err={Marshal.GetLastWin32Error()}）。");

        ulong caveAddr = 0;
        bool keepCave = false;
        try
        {
            if (!MatchesStartTicks(hProc, source.StartTicks))
                return new(false, false, "目标进程已退出或 PID 已复用，安全拒写代码补丁。");
            caveAddr = AllocateNearCave(hProc, target.Address, 4096);
            if (caveAddr == 0)
                return new(false, false, "未能在目标指令 ±2 GiB 范围内分配跳板内存。");

            byte[]? shellcodeBody = buildShellcode(caveAddr);
            if (shellcodeBody is null || shellcodeBody.Length is < 1 or > 1024)
                return new(false, false, "无法为该写入指令生成安全跳板字节码（可能偏移超出 ±2 GiB）。");

            byte[] caveBytes;
            if (target.TrailingEndsWithRet)
            {
                // Relocated epilogue already terminates with `ret`; do not append an unreachable `E9 rel32`.
                caveBytes = shellcodeBody;
            }
            else
            {
                // Emit shellcodeBody + `E9 rel32` back to (target.Address + stolenBytes.Length)
                ulong returnAddr = target.Address + (ulong)stolenBytes.Length;
                long backDelta = (long)returnAddr - (long)(caveAddr + (ulong)shellcodeBody.Length + 5UL);
                if (backDelta < int.MinValue || backDelta > int.MaxValue)
                    return new(false, false, "跳板回跳偏移超出 32 位近跳转范围。");
                caveBytes = new byte[shellcodeBody.Length + 5];
                Array.Copy(shellcodeBody, 0, caveBytes, 0, shellcodeBody.Length);
                caveBytes[shellcodeBody.Length] = 0xE9;
                BinaryPrimitives.WriteInt32LittleEndian(caveBytes.AsSpan(shellcodeBody.Length + 1, 4), (int)backDelta);
            }

            if (!WriteProcessMemory(hProc, (IntPtr)caveAddr, caveBytes, (UIntPtr)caveBytes.Length, out UIntPtr written)
                || written != (UIntPtr)caveBytes.Length)
                return new(false, false, "写入跳板代码失败。");
            FlushInstructionCache(hProc, (IntPtr)caveAddr, (UIntPtr)caveBytes.Length);

            // Build `E9 rel32` + 0x90 padding at target.Address
            long fwdDelta = (long)caveAddr - (long)(target.Address + 5UL);
            if (fwdDelta < int.MinValue || fwdDelta > int.MaxValue)
                return new(false, false, "前向跳转偏移超出 32 位范围。");
            var jmpBytes = new byte[stolenBytes.Length];
            Array.Fill(jmpBytes, (byte)0x90);
            jmpBytes[0] = 0xE9;
            BinaryPrimitives.WriteInt32LittleEndian(jmpBytes.AsSpan(1, 4), (int)fwdDelta);

            var patchRes = ApplyBytesPatchWithHandle(hProc, source.ProcessId, source.StartTicks, target.Address, stolenBytes, jmpBytes, caveAddr,
                mode, target.ModuleName, target.Rva, target.Summary);
            keepCave = patchRes.Applied || activePatches.ContainsKey(target.Address);
            return patchRes;
        }
        finally
        {
            if (caveAddr != 0 && !keepCave)
                VirtualFreeEx(hProc, (IntPtr)caveAddr, UIntPtr.Zero, MemRelease);
            CloseHandle(hProc);
        }
    }

    CodePatchResult ApplyBytesPatchCore(
        IMemorySource source, ulong address, byte[] expectedOriginal, byte[] replacement, ulong codeCaveAddress,
        string mode, string moduleName, ulong rva, string summary)
    {
        if (source is not NativeMemorySource || !source.IsAlive)
            return new(false, false, "仅支持对活体原生进程执行代码补丁。");
        if (!IsAntiCheatClean(source))
            return new(false, false, "检测到反作弊组件，已阻止代码补丁。");
        if (activePatches.ContainsKey(address))
            return new(false, false, "该地址已存在活动代码补丁，请先还原。");

        IntPtr hProc = OpenProcess(ProcessVmOperation | ProcessVmRead | ProcessVmWrite | ProcessQueryLimitedInformation, false, source.ProcessId);
        if (hProc == IntPtr.Zero)
            return new(false, false, $"无法打开目标进程代码段（err={Marshal.GetLastWin32Error()}）。");
        try
        {
            if (!MatchesStartTicks(hProc, source.StartTicks))
                return new(false, false, "目标进程已退出或 PID 已复用，安全拒写代码补丁。");
            return ApplyBytesPatchWithHandle(hProc, source.ProcessId, source.StartTicks, address, expectedOriginal, replacement, codeCaveAddress,
                mode, moduleName, rva, summary);
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    CodePatchResult ApplyBytesPatchWithHandle(
        IntPtr hProc, int pid, long startTicks, ulong address, byte[] expectedOriginal, byte[] replacement, ulong codeCaveAddress,
        string mode, string moduleName, ulong rva, string summary)
    {
        var live = new byte[expectedOriginal.Length];
        if (!ReadProcessMemory(hProc, (IntPtr)address, live, (UIntPtr)live.Length, out UIntPtr read)
            || read != (UIntPtr)live.Length)
            return new(false, false, "目标指令地址不可读；未修改代码。");
        if (!live.AsSpan().SequenceEqual(expectedOriginal))
            return new(false, false, "目标指令原字节已变化，安全拒写；未修改代码。");

        if (!VirtualProtectEx(hProc, (IntPtr)address, (UIntPtr)replacement.Length, PageExecuteReadWrite, out uint oldProtect))
            return new(false, false, $"修改代码页保护属性失败（err={Marshal.GetLastWin32Error()}）。");

        bool wrote;
        bool protectRestored;
        try
        {
            wrote = WriteProcessMemory(hProc, (IntPtr)address, replacement, (UIntPtr)replacement.Length, out UIntPtr written)
                && written == (UIntPtr)replacement.Length;
            FlushInstructionCache(hProc, (IntPtr)address, (UIntPtr)replacement.Length);
        }
        finally
        {
            protectRestored = VirtualProtectEx(hProc, (IntPtr)address, (UIntPtr)replacement.Length, oldProtect, out _);
            if (!protectRestored)
                protectRestored = VirtualProtectEx(hProc, (IntPtr)address, (UIntPtr)replacement.Length, oldProtect, out _);
        }

        if (!wrote)
        {
            // Verify whether target bytes are still strictly intact before letting caller free the code cave;
            // if partially overwritten or unreadable, attempt immediate rollback and fail closed if unverified.
            var postFail = new byte[expectedOriginal.Length];
            bool untouched = ReadProcessMemory(hProc, (IntPtr)address, postFail, (UIntPtr)postFail.Length, out UIntPtr pfRead)
                && pfRead == (UIntPtr)postFail.Length
                && postFail.AsSpan().SequenceEqual(expectedOriginal);
            if (untouched)
                return new(false, false, "写入代码补丁失败（原字节回读确认未受损）。");

            bool rolledBackOnFail = TryRollbackOriginalBytes(hProc, address, expectedOriginal, out _);
            if (rolledBackOnFail)
                return new(false, false, "写入代码补丁失败或短写，已立即无损回滚原字节。");

            activePatches[address] = new ActivePatch(pid, startTicks, address, expectedOriginal.ToArray(), replacement.ToArray(), codeCaveAddress,
                mode, moduleName, rva, summary);
            return new(true, false, "写入代码补丁失败且原字节回滚未核实，已登记活动补丁并保留跳板以便后续还原。");
        }

        var verify = new byte[replacement.Length];
        bool ok = ReadProcessMemory(hProc, (IntPtr)address, verify, (UIntPtr)verify.Length, out UIntPtr vRead)
            && vRead == (UIntPtr)verify.Length
            && verify.AsSpan().SequenceEqual(replacement);
        if (!ok)
        {
            // Attempt immediate rollback of original bytes so failed patches never leave unrecorded hooks/caves behind
            bool rolledBack = TryRollbackOriginalBytes(hProc, address, expectedOriginal, out _);
            if (rolledBack)
                return new(false, false, "代码补丁回读不一致，已立即无损回滚原字节。");

            // Rollback did not verify: record in activePatches so RestoreAll() can retry and do NOT free cave prematurely
            activePatches[address] = new ActivePatch(pid, startTicks, address, expectedOriginal.ToArray(), replacement.ToArray(), codeCaveAddress,
                mode, moduleName, rva, summary);
            return new(true, false, "代码补丁回读不一致且即时回滚未核实，已登记活动补丁以便后续还原。");
        }

        activePatches[address] = new ActivePatch(pid, startTicks, address, expectedOriginal.ToArray(), replacement.ToArray(), codeCaveAddress,
            mode, moduleName, rva, summary);
        string kindLabel = mode == "non_decreasing" ? "只增不减跳板"
            : mode.StartsWith("fixed", StringComparison.Ordinal) ? "固定值覆写跳板"
            : mode == "nop" ? "NOP 拦截补丁" : "代码补丁";
        string protectNote = protectRestored ? "" : "（注意：页保护属性恢复未确认）";
        return new(true, true, $"已安全部署可回滚{kindLabel}（0x{address:X} · {replacement.Length} B）{protectNote}。", address, codeCaveAddress);
    }

    static bool TryRollbackOriginalBytes(IntPtr hProc, ulong address, byte[] expectedOriginal, out bool protectRestored)
    {
        protectRestored = false;
        if (!VirtualProtectEx(hProc, (IntPtr)address, (UIntPtr)expectedOriginal.Length, PageExecuteReadWrite, out uint rbOldProtect))
            return false;
        bool rolledBack = false;
        try
        {
            bool rbWrote = WriteProcessMemory(hProc, (IntPtr)address, expectedOriginal, (UIntPtr)expectedOriginal.Length, out UIntPtr rbWritten)
                && rbWritten == (UIntPtr)expectedOriginal.Length;
            FlushInstructionCache(hProc, (IntPtr)address, (UIntPtr)expectedOriginal.Length);
            if (rbWrote)
            {
                var rbVerify = new byte[expectedOriginal.Length];
                rolledBack = ReadProcessMemory(hProc, (IntPtr)address, rbVerify, (UIntPtr)rbVerify.Length, out UIntPtr rbRead)
                    && rbRead == (UIntPtr)rbVerify.Length
                    && rbVerify.AsSpan().SequenceEqual(expectedOriginal);
            }
        }
        finally
        {
            protectRestored = VirtualProtectEx(hProc, (IntPtr)address, (UIntPtr)expectedOriginal.Length, rbOldProtect, out _);
            if (!protectRestored)
                protectRestored = VirtualProtectEx(hProc, (IntPtr)address, (UIntPtr)expectedOriginal.Length, rbOldProtect, out _);
        }
        return rolledBack;
    }

    readonly List<(int ProcessId, long StartTicks, ulong CaveAddress)> pendingDrainCaves = [];

    internal int PendingDrainCaveCount => pendingDrainCaves.Count;

    void DrainPendingCaves()
    {
        for (int i = pendingDrainCaves.Count - 1; i >= 0; i--)
        {
            var (pid, startTicks, caveAddr) = pendingDrainCaves[i];
            IntPtr hProc = OpenProcess(ProcessVmOperation | ProcessQueryLimitedInformation, false, pid);
            if (hProc == IntPtr.Zero)
            {
                pendingDrainCaves.RemoveAt(i);
                continue;
            }
            try
            {
                if (!MatchesStartTicks(hProc, startTicks)
                    || CheatL.Core.ThirdParty.CodeCaveDrainer.TryDrainAndFreeCave(hProc, pid, caveAddr, 4096u))
                {
                    pendingDrainCaves.RemoveAt(i);
                }
            }
            finally
            {
                CloseHandle(hProc);
            }
        }
    }

    public CodePatchResult RestorePatch(ulong address)
    {
        DrainPendingCaves();
        if (!activePatches.TryGetValue(address, out var patch))
            return new(false, false, "该地址无活动代码补丁。");

        IntPtr hProc = OpenProcess(ProcessVmOperation | ProcessVmRead | ProcessVmWrite | ProcessQueryLimitedInformation, false, patch.ProcessId);
        if (hProc == IntPtr.Zero)
        {
            activePatches.Remove(address);
            return new(false, false, "进程已退出或句柄不可打开，已清理补丁状态。");
        }

        try
        {
            if (!MatchesStartTicks(hProc, patch.StartTicks))
            {
                activePatches.Remove(address);
                return new(false, false, "目标进程已退出或 PID 已复用，已安全放弃写入并清理补丁状态。");
            }

            if (!VirtualProtectEx(hProc, (IntPtr)patch.Address, (UIntPtr)patch.OriginalBytes.Length, PageExecuteReadWrite, out uint oldProtect))
                return new(false, false, $"还原代码页保护失败（err={Marshal.GetLastWin32Error()}），保留活动补丁记录以供重试。");
            bool wrote;
            bool protectRestored;
            try
            {
                wrote = WriteProcessMemory(hProc, (IntPtr)patch.Address, patch.OriginalBytes, (UIntPtr)patch.OriginalBytes.Length, out UIntPtr written)
                    && written == (UIntPtr)patch.OriginalBytes.Length;
                FlushInstructionCache(hProc, (IntPtr)patch.Address, (UIntPtr)patch.OriginalBytes.Length);
            }
            finally
            {
                protectRestored = VirtualProtectEx(hProc, (IntPtr)patch.Address, (UIntPtr)patch.OriginalBytes.Length, oldProtect, out _);
                if (!protectRestored)
                    protectRestored = VirtualProtectEx(hProc, (IntPtr)patch.Address, (UIntPtr)patch.OriginalBytes.Length, oldProtect, out _);
            }

            var verify = new byte[patch.OriginalBytes.Length];
            bool ok = wrote
                && ReadProcessMemory(hProc, (IntPtr)patch.Address, verify, (UIntPtr)verify.Length, out UIntPtr vRead)
                && vRead == (UIntPtr)verify.Length
                && verify.AsSpan().SequenceEqual(patch.OriginalBytes);
            // NEVER free CodeCaveAddress unless original bytes are verified restored AND no target thread RIP remains in the cave!
            bool caveDeferred = false;
            if (ok)
            {
                if (patch.CodeCaveAddress != 0
                    && !CheatL.Core.ThirdParty.CodeCaveDrainer.TryDrainAndFreeCave(hProc, patch.ProcessId, patch.CodeCaveAddress, 4096u))
                {
                    pendingDrainCaves.Add((patch.ProcessId, patch.StartTicks, patch.CodeCaveAddress));
                    caveDeferred = true;
                }
                activePatches.Remove(address);
            }
            string notes = (caveDeferred ? "（跳板暂留待线程离开后延迟释放）" : "")
                + (!protectRestored && ok ? "（页保护属性恢复未确认）" : "");
            return new(wrote, ok, ok ? $"已无损还原原始指令（0x{patch.Address:X}）{notes}。" : "还原失败或回读不一致，已保留补丁记录与跳板内存防崩溃。", patch.Address);
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    static bool MatchesStartTicks(IntPtr hProc, long expectedStartTicks)
    {
        if (expectedStartTicks <= 0) return true;
        return GetProcessTimes(hProc, out long creationFileTime, out _, out _, out _)
            && creationFileTime >= 0
            && DateTime.FromFileTimeUtc(creationFileTime).Ticks == expectedStartTicks;
    }

    public void RestoreAll()
    {
        foreach (ulong addr in activePatches.Keys.ToArray())
            RestorePatch(addr);
        DrainPendingCaves();
    }

    public void Dispose() => RestoreAll();

    static bool IsAntiCheatClean(IMemorySource source) =>
        AntiCheatPreflight.Inspect(source.ExecutablePath, source.Modules).Level == AntiCheatEvidenceLevel.NotObserved;

    static ulong AllocateNearCave(IntPtr hProc, ulong nearAddr, uint size)
    {
        const ulong step = 0x10000UL; // 64 KiB allocation granularity
        const ulong maxRange = 0x7000_0000UL; // stay safely within ±1.75 GiB for E9 rel32
        ulong aligned = nearAddr & ~(step - 1UL);
        for (ulong delta = step; delta <= maxRange; delta += step)
        {
            if (aligned > delta + 0x10000UL)
            {
                IntPtr lo = VirtualAllocEx(hProc, (IntPtr)(aligned - delta), (UIntPtr)size, MemCommit | MemReserve, PageExecuteReadWrite);
                if (lo != IntPtr.Zero) return (ulong)lo;
            }
            ulong hiCandidate = aligned + delta;
            if (hiCandidate < 0x00007FFF_FFFF0000UL)
            {
                IntPtr hi = VirtualAllocEx(hProc, (IntPtr)hiCandidate, (UIntPtr)size, MemCommit | MemReserve, PageExecuteReadWrite);
                if (hi != IntPtr.Zero) return (ulong)hi;
            }
        }
        return 0;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr baseAddress, [Out] byte[] buffer, UIntPtr size, out UIntPtr bytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr baseAddress, byte[] buffer, UIntPtr size, out UIntPtr bytesWritten);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool VirtualProtectEx(IntPtr hProcess, IntPtr address, UIntPtr size, uint newProtect, out uint oldProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr address, UIntPtr size, uint allocationType, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool VirtualFreeEx(IntPtr hProcess, IntPtr address, UIntPtr size, uint freeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool FlushInstructionCache(IntPtr hProcess, IntPtr baseAddress, UIntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetProcessTimes(IntPtr hProcess, out long creation, out long exit, out long kernel, out long user);
}
