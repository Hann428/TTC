using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Iced.Intel;

namespace CheatL.Core.ThirdParty;

public sealed record ParsedAobPattern(byte[] Bytes, byte[] Mask, int AnchorIndex, byte AnchorByte);

public sealed record CompiledAaSiteWrite(
    string SymbolName,
    int Offset,
    byte[]? RawBytes,
    string? JumpTargetLabel,
    int NopPadCount = 0,
    bool IsInlineNopFill = false);

public sealed record ParsedAaScript(
    bool IsSupported,
    string Reason,
    string? AobSymbol,
    string? AobModule,
    string? AobPattern,
    string? AllocName,
    int AllocSize,
    IReadOnlyList<string> EnableLines,
    IReadOnlyList<string> DisableLines,
    byte[]? DisableRestoreBytes,
    int PatchOffset,
    CtImportTier Tier = CtImportTier.Tier3Blocked,
    byte[]? PureInPlaceEnableBytes = null);

/// <summary>
/// Generic Cheat Engine Auto Assembler parser, AOB pattern compiler, and x64 instruction encoder/disassembler
/// powered by MIT-licensed Iced.Intel. Zero per-game hardcoding.
/// </summary>
public static class AutoAssemblerCompiler
{
    static readonly Regex AobScanModuleRx = new(@"^\s*aobscanmodule\s*\(\s*([^,\s]+)\s*,\s*([^,]+)\s*,\s*([^)]+)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex AobScanRx = new(@"^\s*aobscan\s*\(\s*([^,\s]+)\s*,\s*([^)]+)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex AllocRx = new(@"^\s*alloc\s*\(\s*([^,\s]+)\s*,\s*([^,\)]+)(?:\s*,\s*([^)]+))?\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex DefineRx = new(@"^\s*define\s*\(\s*([^,\s]+)\s*,\s*(.+)\)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ReadMemRx = new(@"^\s*readmem\s*\(\s*([^,\s]+)\s*,\s*([^)]+)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex DangerousDirectiveRx = new(
        @"(?:^|[\s;:])(?:__loadlibrary__|loadlibrary|loadbinary|include|createthreadandwait|createthread|fullaccess|luacall|kalloc|sharedalloc|globalalloc|reassemble|autoassemble)\s*(?:\(|:)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex DangerousBlockMarkerRx = new(
        @"\{\$\s*(?:lua|luacode|c|ccode|tcc|if|ifdef|ifndef|else|endif|try|except)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Verifies live target bytes against paired [DISABLE] original bytes and [ENABLE] patch bytes,
    /// formatting Iced.Intel x64 before/after disassembly previews for explicit user confirmation.
    /// </summary>
    public static AaOriginalByteCheck VerifyOriginalBytesAndPreview(
        ulong targetAddress,
        byte[] liveBytes,
        byte[] enableBytes,
        byte[] disableBytes)
    {
        if (enableBytes.Length == 0 || disableBytes.Length == 0 || enableBytes.Length != disableBytes.Length
            || liveBytes.Length < disableBytes.Length)
        {
            return new AaOriginalByteCheck(AaLivePatchState.BytesMismatch, "", "", "",
                "补丁字节长度与原字节不匹配或读取不足，已拒绝写入。");
        }
        var window = liveBytes[..disableBytes.Length];
        string liveDis = DisassemblePreview(window, targetAddress, 6);
        string enDis = DisassemblePreview(enableBytes, targetAddress, 6);
        string disDis = DisassemblePreview(disableBytes, targetAddress, 6);

        if (window.AsSpan().SequenceEqual(disableBytes))
            return new AaOriginalByteCheck(AaLivePatchState.OriginalUnpatched, liveDis, enDis, disDis,
                "原始字节核对一致（未启用），确认后可安全写入原地补丁。");
        if (window.AsSpan().SequenceEqual(enableBytes))
            return new AaOriginalByteCheck(AaLivePatchState.AlreadyEnabled, liveDis, enDis, disDis,
                "当前内存已为启用态字节（可安全还原为原始字节）。");
        return new AaOriginalByteCheck(AaLivePatchState.BytesMismatch, liveDis, enDis, disDis,
            "当前内存既不等于原始字节也不等于启用字节（可能版本不符或已被其他补丁修改），已拒绝写入。");
    }

    public static bool TryParseAobPattern(string text, out ParsedAobPattern? pattern)
    {
        pattern = null;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var tokens = text.Trim().Split([' ', '\t', ',', '-'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 4 || tokens.Length > 256) return false;

        var bytes = new byte[tokens.Length];
        var mask = new byte[tokens.Length];
        int anchorIdx = -1;
        int concreteCount = 0;

        for (int i = 0; i < tokens.Length; i++)
        {
            string tok = tokens[i].Trim();
            if (tok is "?" or "??" or "*" or "**" or "x" or "xx")
            {
                bytes[i] = 0;
                mask[i] = 0;
                continue;
            }
            if (tok.Length == 2 && byte.TryParse(tok, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
            {
                bytes[i] = b;
                mask[i] = 0xFF;
                concreteCount++;
                if (anchorIdx < 0 && b != 0x00 && b != 0x90)
                    anchorIdx = i;
                continue;
            }
            return false;
        }

        if (concreteCount < 3) return false;
        if (anchorIdx < 0)
        {
            for (int i = 0; i < mask.Length; i++)
            {
                if (mask[i] != 0) { anchorIdx = i; break; }
            }
        }
        if (anchorIdx < 0) return false;

        pattern = new ParsedAobPattern(bytes, mask, anchorIdx, bytes[anchorIdx]);
        return true;
    }

    /// <summary>
    /// Uses Iced x64 decoder to format a compact disassembly preview of bytes at a live address.
    /// </summary>
    public static string DisassemblePreview(byte[] code, ulong address, int maxInstructions = 3)
    {
        if (code.Length == 0) return "";
        var reader = new ByteArrayCodeReader(code);
        var decoder = Iced.Intel.Decoder.Create(64, reader, address);
        var formatter = new IntelFormatter();
        formatter.Options.HexPrefix = "0x";
        formatter.Options.HexSuffix = null;
        formatter.Options.UppercaseHex = true;
        var output = new StringOutput();
        var parts = new List<string>(maxInstructions);

        for (int i = 0; i < maxInstructions && reader.CanReadByte; i++)
        {
            decoder.Decode(out var instr);
            if (instr.IsInvalid) break;
            output.Reset();
            formatter.Format(instr, output);
            parts.Add(output.ToString());
        }
        return string.Join(" ; ", parts);
    }

    /// <summary>
    /// Computes the exact instruction-aligned byte count (>= minBytes) starting at offset 0 of code
    /// using Iced x64 decoder so a 5-byte near jump never splits a multi-byte instruction.
    /// </summary>
    public static int MeasureStolenInstructionLength(byte[] code, ulong address, int minBytes = 5)
    {
        if (code.Length < minBytes) return 0;
        var reader = new ByteArrayCodeReader(code);
        var decoder = Iced.Intel.Decoder.Create(64, reader, address);
        int total = 0;
        while (total < minBytes && reader.CanReadByte)
        {
            decoder.Decode(out var instr);
            if (instr.IsInvalid || instr.Length == 0) return 0;
            total += instr.Length;
        }
        return total >= minBytes && total <= code.Length ? total : 0;
    }

    /// <summary>
    /// Relocates stolen x64 instructions (including RIP-relative memory operands and short/near branches)
    /// from sourceRip to caveRip using Iced BlockEncoder.
    /// </summary>
    public static bool TryRelocateInstructions(byte[] stolenBytes, ulong sourceRip, ulong caveRip, out byte[] relocated)
    {
        relocated = [];
        if (stolenBytes.Length == 0) return true;
        var reader = new ByteArrayCodeReader(stolenBytes);
        var decoder = Iced.Intel.Decoder.Create(64, reader, sourceRip);
        var instructions = new List<Instruction>();
        int consumed = 0;
        while (consumed < stolenBytes.Length && reader.CanReadByte)
        {
            decoder.Decode(out var instr);
            if (instr.IsInvalid || instr.Length == 0) return false;
            // Relocating an external CALL into a code cave leaves return addresses on target stacks;
            // CodeCaveDrainer only inspects current RIP and cannot safely unmap a cave with pending returns.
            if (instr.FlowControl is FlowControl.Call or FlowControl.IndirectCall)
                return false;
            instructions.Add(instr);
            consumed += instr.Length;
        }
        var writer = new ListCodeWriter();
        var block = new InstructionBlock(writer, instructions, caveRip);
        if (!BlockEncoder.TryEncode(64, block, out _, out _))
            return false;
        relocated = writer.ToArray();
        return true;
    }

    /// <summary>
    /// Parses a Cheat Engine [ENABLE]/[DISABLE] Auto Assembler script into structured metadata.
    /// Rejects Lua scripts transparently (never executes arbitrary scripting).
    /// </summary>
    public static ParsedAaScript ParseScript(string script)
    {
        if (string.IsNullOrWhiteSpace(script))
            return new(false, "空脚本", null, null, null, null, 0, [], [], null, 0);
        if (script.Length > 256 * 1024)
            return new(false, "AA 脚本超过 256 KiB 安全上限，已拒绝解析", null, null, null, null, 0, [], [], null, 0);

        if (DangerousBlockMarkerRx.IsMatch(script)
            || script.Contains("autoAssemble", StringComparison.OrdinalIgnoreCase))
        {
            return new(false, "包含 Lua / C / 条件编译脚本指令（Tier 3 拦截，绝不执行，仅只读展示）", null, null, null, null, 0, [], [], null, 0);
        }

        if (!TryStripComments(script, out string cleaned))
            return new(false, "AA 脚本存在未闭合块注释，已拒绝解析", null, null, null, null, 0, [], [], null, 0);
        var defines = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var enableLines = new List<string>();
        var disableLines = new List<string>();

        int section = 0; // 0 = header/global, 1 = enable, 2 = disable
        int enableMarkers = 0, disableMarkers = 0;
        foreach (string rawLine in cleaned.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (line.Equals("[ENABLE]", StringComparison.OrdinalIgnoreCase)) { enableMarkers++; section = 1; continue; }
            if (line.Equals("[DISABLE]", StringComparison.OrdinalIgnoreCase)) { disableMarkers++; section = 2; continue; }

            var defMatch = DefineRx.Match(line);
            if (defMatch.Success)
            {
                string defKey = defMatch.Groups[1].Value.Trim();
                string defVal = defMatch.Groups[2].Value.Trim();
                if (defines.Count >= 128 || defVal.Length > 1024)
                    return new(false, "AA 脚本 define 宏数量或长度超出安全上限，已拒绝解析", null, null, null, null, 0, [], [], null, 0);
                defines[defKey] = defVal;
                continue;
            }

            if (section == 2) disableLines.Add(line);
            else enableLines.Add(line);
        }
        if (enableMarkers > 1 || disableMarkers > 1 || (disableMarkers == 1 && enableMarkers == 0))
            return new(false, "AA 脚本 [ENABLE]/[DISABLE] 分段重复或残缺（Tier 3 拦截）", null, null, null, null, 0, [], [], null, 0);

        // Single-pass bounded define expansion (prevents 2^N exponential macro bombs)
        if (defines.Count > 0)
        {
            string? combinedPattern = BuildDefinesPattern(defines);
            if (combinedPattern != null)
            {
                var defRx = new Regex(combinedPattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));
                try
                {
                    for (int i = 0; i < enableLines.Count; i++)
                    {
                        enableLines[i] = ApplyDefinesSinglePass(enableLines[i], defines, defRx);
                        if (enableLines[i].Length > 8192)
                            return new(false, "AA 脚本宏展开后单行超出 8 KiB 安全上限，已拒绝解析", null, null, null, null, 0, [], [], null, 0);
                    }
                    for (int i = 0; i < disableLines.Count; i++)
                    {
                        disableLines[i] = ApplyDefinesSinglePass(disableLines[i], defines, defRx);
                        if (disableLines[i].Length > 8192)
                            return new(false, "AA 脚本宏展开后单行超出 8 KiB 安全上限，已拒绝解析", null, null, null, null, 0, [], [], null, 0);
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    return new(false, "AA 脚本宏展开超时，已拒绝解析", null, null, null, null, 0, [], [], null, 0);
                }
            }
        }

        // Post-comment-strip AND post-define-expansion dangerous directive scan (defeats comment-splitting like loadlibrary{}(x) and define macro hiding)
        foreach (string line in enableLines.Concat(disableLines))
        {
            if (DangerousBlockMarkerRx.IsMatch(line) || DangerousDirectiveRx.IsMatch(line))
            {
                return new(false, $"检测到高危 AA 指令（Tier 3 拦截，绝不执行）：{line[..Math.Min(line.Length, 48)]}", null, null, null, null, 0, enableLines, disableLines, null, 0, CtImportTier.Tier3Blocked);
            }
        }

        string? aobSymbol = null;
        string? aobModule = null;
        string? aobPattern = null;
        string? allocName = null;
        int allocSize = 0;
        int aobCount = 0;
        int allocCount = 0;

        foreach (string line in enableLines)
        {
            var mMod = AobScanModuleRx.Match(line);
            if (mMod.Success)
            {
                aobCount++;
                if (aobPattern == null)
                {
                    aobSymbol = mMod.Groups[1].Value.Trim();
                    aobModule = mMod.Groups[2].Value.Trim().Trim('"');
                    aobPattern = mMod.Groups[3].Value.Trim();
                }
                continue;
            }
            var mScan = AobScanRx.Match(line);
            if (mScan.Success)
            {
                aobCount++;
                if (aobPattern == null)
                {
                    aobSymbol = mScan.Groups[1].Value.Trim();
                    aobModule = "";
                    aobPattern = mScan.Groups[2].Value.Trim();
                }
                continue;
            }
            var mAlloc = AllocRx.Match(line);
            if (mAlloc.Success)
            {
                allocCount++;
                if (allocName == null)
                {
                    allocName = mAlloc.Groups[1].Value.Trim();
                    allocSize = ParseHexOrDecInt(mAlloc.Groups[2].Value.Trim(), 2048);
                }
            }
        }

        if (aobCount > 1 || allocCount > 1)
            return new(false, "包含多处 aobscan 或多代码洞 alloc 的复合 AA 脚本，为防半截写入已拒绝自动执行", aobSymbol, aobModule, aobPattern, allocName, allocSize, enableLines, disableLines, null, 0);

        if (string.IsNullOrWhiteSpace(aobPattern) || !TryParseAobPattern(aobPattern, out _))
            return new(false, "未找到有效的 aobscan / aobscanmodule 特征码", aobSymbol, aobModule, aobPattern, allocName, allocSize, enableLines, disableLines, null, 0);

        // Reject multi-site scripts that patch >1 offset of the same AOB symbol (e.g. INJECT: and INJECT+20:)
        int matchingSiteBlocks = 0;
        foreach (string line in enableLines)
        {
            if (!line.EndsWith(':')) continue;
            string hdr = line[..^1].Trim();
            if (hdr.Equals(aobSymbol, StringComparison.OrdinalIgnoreCase)
                || hdr.StartsWith(aobSymbol + "+", StringComparison.OrdinalIgnoreCase)
                || hdr.StartsWith(aobSymbol + "-", StringComparison.OrdinalIgnoreCase))
                matchingSiteBlocks++;
        }
        if (matchingSiteBlocks > 1)
            return new(false, "AA 脚本包含多处目标写入点，为防半截应用已拒绝自动执行", aobSymbol, aobModule, aobPattern, allocName, allocSize, enableLines, disableLines, null, 0);

        byte[]? disableBytes = ExtractDisableDbBytes(disableLines, aobSymbol!, out int disableOffset);
        int patchOffset = DetectSiteOffset(enableLines, aobSymbol!, disableOffset);
        byte[]? pureInPlaceEnable = null;
        CtImportTier tier = CtImportTier.Tier3Blocked;
        if (allocName == null
            && !string.IsNullOrWhiteSpace(aobModule)
            && disableBytes is { Length: > 0 and <= 64 }
            && TryExtractPureInPlaceEnableBytes(enableLines, aobSymbol!, patchOffset, out var enBytes)
            && enBytes.Length == disableBytes.Length)
        {
            pureInPlaceEnable = enBytes;
            tier = CtImportTier.Tier2InPlacePatch;
        }

        return new ParsedAaScript(
            true,
            tier == CtImportTier.Tier2InPlacePatch
                ? $"Tier 2 原地字节补丁就绪（{pureInPlaceEnable!.Length}B 等长可逆，写入前核对原字节）"
                : allocName != null
                    ? "AA 代码洞脚本就绪（支持一键启停与无损还原）"
                    : "AA 特征码补丁就绪（支持一键启停与无损还原）",
            aobSymbol,
            aobModule ?? "",
            aobPattern,
            allocName,
            allocSize > 0 ? Math.Clamp(allocSize, 256, 65536) : 0,
            enableLines,
            disableLines,
            disableBytes,
            patchOffset,
            tier,
            pureInPlaceEnable);
    }

    static bool TryExtractPureInPlaceEnableBytes(IReadOnlyList<string> enableLines, string symbol, int expectedOffset, out byte[] bytes)
    {
        bytes = [];
        var blocks = SplitLabelBlocks(enableLines);
        string key = FindSiteBlockKey(blocks, symbol, expectedOffset);
        if (string.IsNullOrEmpty(key) || !blocks.TryGetValue(key, out var siteLines) || siteLines.Count == 0)
            return false;
        var list = new List<byte>(32);
        foreach (string line in siteLines)
        {
            if (line.StartsWith("db ", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseDbBytes(line[3..], out var parsedDb) || parsedDb.Length == 0) return false;
                list.AddRange(parsedDb);
            }
            else if (line.Equals("nop", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(0x90);
            }
            else if (line.StartsWith("nop ", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(line[4..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int nopCount)
                && nopCount is >= 1 and <= 64)
            {
                for (int k = 0; k < nopCount; k++) list.Add(0x90);
            }
            else
            {
                return false;
            }
            if (list.Count > 64) return false;
        }
        if (list.Count == 0) return false;
        bytes = list.ToArray();
        return true;
    }

    /// <summary>
    /// Compiles an already-parsed AA script for a concrete target site address and optional allocated cave address.
    /// Produces exact site patch bytes and optional cave payload bytes ready for WriteProcessMemory.
    /// </summary>
    public static bool TryCompileForLiveTarget(
        ParsedAaScript parsed,
        ulong siteAddress,
        byte[] siteOriginalWindow,
        ulong caveAddress,
        out byte[] sitePatchBytes,
        out byte[] cavePayloadBytes,
        out int overwrittenLength,
        out string error)
    {
        sitePatchBytes = [];
        cavePayloadBytes = [];
        overwrittenLength = 0;
        error = "";

        if (!parsed.IsSupported || string.IsNullOrWhiteSpace(parsed.AobSymbol))
        {
            error = parsed.Reason;
            return false;
        }

        // Partition enable lines into label blocks (e.g., newmem:, code:, INJECT:)
        var blocks = SplitLabelBlocks(parsed.EnableLines);
        string siteKey = FindSiteBlockKey(blocks, parsed.AobSymbol, parsed.PatchOffset);
        if (string.IsNullOrEmpty(siteKey) || !blocks.TryGetValue(siteKey, out var siteLines) || siteLines.Count == 0)
        {
            error = $"AA 脚本中未找到目标写入块 ({parsed.AobSymbol})";
            return false;
        }

        // Case 1: Check whether site jumps to ANY label inside the alloc cave block (e.g. jmp newmem OR jmp code)
        var caveLines = parsed.AllocName != null
            ? ExtractCaveBlockLines(parsed.EnableLines, parsed.AllocName, siteKey, out var returnLabelName)
            : [];
        string? caveJumpTarget = null;
        if (parsed.AllocName != null && caveLines.Count > 0)
        {
            var caveLabelSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { parsed.AllocName };
            foreach (string cl in caveLines)
            {
                string t = cl.Trim();
                if (t.EndsWith(':')) caveLabelSet.Add(t[..^1].Trim());
            }
            foreach (string sl in siteLines)
            {
                if (sl.StartsWith("jmp ", StringComparison.OrdinalIgnoreCase))
                {
                    string tgt = sl[4..].Trim();
                    if (caveLabelSet.Contains(tgt))
                    {
                        caveJumpTarget = tgt;
                        break;
                    }
                }
            }
        }
        bool jumpsToCave = caveJumpTarget != null;

        if (!jumpsToCave)
        {
            if (!TryAssembleBlock(siteLines, siteAddress, siteOriginalWindow, new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase), out var assembled, out error))
                return false;
            if (assembled.Length == 0 || assembled.Length > siteOriginalWindow.Length)
            {
                error = "内联补丁长度无效";
                return false;
            }
            sitePatchBytes = assembled;
            overwrittenLength = assembled.Length;
            return true;
        }

        // Case 2: Cave detour (jmp newmem / jmp code + optional trailing nop)
        if (caveAddress == 0)
        {
            error = "需要代码洞地址才能编译 jmp 跳板";
            return false;
        }

        int explicitSiteLen = MeasureExplicitSiteInstructions(siteLines, out bool hasUnsupportedSiteLines);
        if (hasUnsupportedSiteLines)
        {
            error = "跳板入口仅支持 jmp + nop 填充，检测到混合指令已拒绝编译";
            return false;
        }
        int minStolenLen = Math.Max(5, explicitSiteLen);
        int stolenLen = MeasureStolenInstructionLength(siteOriginalWindow, siteAddress, minStolenLen);
        if (stolenLen < 5 || stolenLen > siteOriginalWindow.Length)
        {
            error = "目标点指令边界无法容纳 5 字节近跳转";
            return false;
        }
        if (explicitSiteLen > 5 && stolenLen != explicitSiteLen)
        {
            error = $"脚本声明的跳板长度（{explicitSiteLen}B）与目标点指令边界（{stolenLen}B）不一致";
            return false;
        }

        ulong returnAddress = siteAddress + (ulong)stolenLen;
        var symbols = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase)
        {
            [parsed.AobSymbol] = siteAddress - (ulong)parsed.PatchOffset,
            [parsed.AllocName!] = caveAddress,
            ["return"] = returnAddress,
            ["returnhere"] = returnAddress
        };
        ExtractCaveBlockLines(parsed.EnableLines, parsed.AllocName!, siteKey, out var retLbl);
        if (!string.IsNullOrWhiteSpace(retLbl))
            symbols[retLbl] = returnAddress;

        if (!TryAssembleCaveWithLabels(caveLines, caveAddress, siteAddress, siteOriginalWindow[..stolenLen], symbols, out cavePayloadBytes, out var resolvedLabels, out error))
            return false;

        ulong entryCaveAddr = resolvedLabels.TryGetValue(caveJumpTarget!, out ulong lblAddr) ? lblAddr : caveAddress;
        long jmpDelta = unchecked((long)(entryCaveAddr - (siteAddress + 5)));
        if (jmpDelta is < int.MinValue or > int.MaxValue)
        {
            error = "代码洞超出 ±2 GiB 近跳转范围";
            return false;
        }

        sitePatchBytes = new byte[stolenLen];
        sitePatchBytes[0] = 0xE9;
        BitConverter.TryWriteBytes(sitePatchBytes.AsSpan(1, 4), (int)jmpDelta);
        for (int i = 5; i < stolenLen; i++) sitePatchBytes[i] = 0x90;
        overwrittenLength = stolenLen;
        return true;
    }

    static bool TryAssembleCaveWithLabels(
        List<string> caveLines,
        ulong caveBase,
        ulong siteAddress,
        byte[] stolenBytes,
        Dictionary<string, ulong> symbols,
        out byte[] payload,
        out Dictionary<string, ulong> resolvedLabels,
        out string error)
    {
        payload = [];
        error = "";
        // Two-pass assembly so forward labels inside the cave resolve accurately!
        resolvedLabels = new Dictionary<string, ulong>(symbols, StringComparer.OrdinalIgnoreCase);

        for (int pass = 0; pass < 2; pass++)
        {
            var bytes = new List<byte>(256);
            foreach (string raw in caveLines)
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.EndsWith(':'))
                {
                    string lbl = line[..^1].Trim();
                    if (lbl.Length > 0) resolvedLabels[lbl] = caveBase + (ulong)bytes.Count;
                    continue;
                }

                ulong currentRip = caveBase + (ulong)bytes.Count;
                if (!TryAssembleSingleLine(line, currentRip, siteAddress, stolenBytes, resolvedLabels, pass == 0, out var emitted, out error))
                    return false;
                bytes.AddRange(emitted);
            }
            payload = bytes.ToArray();
        }
        return payload.Length > 0;
    }

    static bool TryAssembleBlock(
        List<string> lines,
        ulong baseAddress,
        byte[] originalWindow,
        Dictionary<string, ulong> symbols,
        out byte[] output,
        out string error)
    {
        output = [];
        error = "";
        var bytes = new List<byte>(64);
        foreach (string line in lines)
        {
            ulong currentRip = baseAddress + (ulong)bytes.Count;
            if (!TryAssembleSingleLine(line, currentRip, baseAddress, originalWindow, symbols, allowPlaceholderBranch: false, out var emitted, out error))
                return false;
            bytes.AddRange(emitted);
        }
        output = bytes.ToArray();
        return true;
    }

    internal static bool TryAssembleSingleLine(
        string line,
        ulong currentRip,
        ulong siteAddress,
        byte[] stolenBytes,
        Dictionary<string, ulong> symbols,
        bool allowPlaceholderBranch,
        out byte[] emitted,
        out string error)
    {
        emitted = [];
        error = "";

        // Ignore AA meta directives
        if (line.StartsWith("label(", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("registersymbol(", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("unregistersymbol(", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("alloc(", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("dealloc(", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("aobscan", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // readmem(sym, N) -> relocate stolen original bytes!
        var rm = ReadMemRx.Match(line);
        if (rm.Success)
        {
            string symExpr = rm.Groups[1].Value.Trim();
            if (!TryResolveReadMemAddress(symExpr, symbols, out ulong resolvedAddr) || resolvedAddr != siteAddress)
            {
                error = $"readmem 符号「{symExpr}」与当前注入点地址不匹配";
                return false;
            }
            if (!TryParseCeNumber(rm.Groups[2].Value.Trim(), out long countLong)
                || countLong <= 0
                || countLong > stolenBytes.Length)
            {
                error = $"readmem 长度无效或超出已偷取字节范围（请求 {rm.Groups[2].Value.Trim()}，可用 {stolenBytes.Length}B）";
                return false;
            }
            int take = (int)countLong;
            if (TryRelocateInstructions(stolenBytes[..take], siteAddress, currentRip, out var reloc))
            {
                emitted = reloc;
                return true;
            }
            error = "readmem 原始指令无法安全重定位到代码洞";
            return false;
        }

        // db XX XX ...
        if (line.StartsWith("db ", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryParseDbBytes(line[3..], out emitted))
            {
                error = $"无法解析 db 字节序列: {line}";
                return false;
            }
            return true;
        }

        // dd / dq constants
        if (line.StartsWith("dd ", StringComparison.OrdinalIgnoreCase))
        {
            string val = line[3..].Trim();
            if (val.StartsWith("(float)", StringComparison.OrdinalIgnoreCase)
                && float.TryParse(val[7..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float fv)
                && float.IsFinite(fv))
            {
                emitted = BitConverter.GetBytes(fv);
                return true;
            }
            if (TryParseImmediate32(val, out uint u32))
            {
                emitted = BitConverter.GetBytes(u32);
                return true;
            }
            error = $"无法解析 dd: {line}";
            return false;
        }

        if (line.StartsWith("dq ", StringComparison.OrdinalIgnoreCase))
        {
            string val = line[3..].Trim();
            if (val.StartsWith("(double)", StringComparison.OrdinalIgnoreCase)
                && double.TryParse(val[8..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dv)
                && double.IsFinite(dv))
            {
                emitted = BitConverter.GetBytes(dv);
                return true;
            }
            if (TryParseUlong(val, out ulong u64))
            {
                emitted = BitConverter.GetBytes(u64);
                return true;
            }
            error = $"无法解析 dq: {line}";
            return false;
        }

        // Single-mnemonic instructions
        string low = line.Trim().ToLowerInvariant();
        if (low == "nop") { emitted = [0x90]; return true; }
        if (low.StartsWith("nop ", StringComparison.Ordinal) && int.TryParse(low[4..].Trim(), out int nopCount) && nopCount is >= 1 and <= 64)
        {
            emitted = Enumerable.Repeat((byte)0x90, nopCount).ToArray();
            return true;
        }
        if (low == "ret") { emitted = [0xC3]; return true; }

        // Branch instructions (jmp / je / jne / jg / jge / jl / jle / ja / jae / jb / jbe)
        int sp = line.IndexOf(' ');
        if (sp > 0)
        {
            string mnemonic = line[..sp].Trim().ToLowerInvariant();
            string operand = line[(sp + 1)..].Trim();
            if (TryEncodeBranch(mnemonic, operand, currentRip, symbols, allowPlaceholderBranch, out emitted, out error))
                return true;
            if (!string.IsNullOrEmpty(error)) return false;

            // Common x64 instructions encoded via Iced Assembler!
            if (TryEncodeCommonX64WithIced(mnemonic, operand, currentRip, out emitted))
                return true;
        }

        error = $"暂不支持汇编指令：{line}";
        return false;
    }

    static bool TryEncodeBranch(
        string mnemonic,
        string target,
        ulong currentRip,
        Dictionary<string, ulong> symbols,
        bool allowPlaceholder,
        out byte[] emitted,
        out string error)
    {
        emitted = [];
        error = "";
        byte? jccSecondByte = mnemonic switch
        {
            "jmp" => null,
            "je" or "jz" => 0x84,
            "jne" or "jnz" => 0x85,
            "jb" or "jc" or "jnae" => 0x82,
            "jae" or "jnb" or "jnc" => 0x83,
            "jbe" or "jna" => 0x86,
            "ja" or "jnbe" => 0x87,
            "jl" or "jnge" => 0x8C,
            "jge" or "jnl" => 0x8D,
            "jle" or "jng" => 0x8E,
            "jg" or "jnle" => 0x8F,
            _ => 0xFF
        };
        if (jccSecondByte == 0xFF) return false;

        int instrLen = jccSecondByte == null ? 5 : 6;
        if (!symbols.TryGetValue(target, out ulong targetAddr))
        {
            if (allowPlaceholder)
            {
                emitted = jccSecondByte == null
                    ? [0xE9, 0, 0, 0, 0]
                    : [0x0F, jccSecondByte.Value, 0, 0, 0, 0];
                return true;
            }
            error = $"未找到跳转标签：{target}";
            return false;
        }

        long delta = unchecked((long)(targetAddr - (currentRip + (ulong)instrLen)));
        if (delta is < int.MinValue or > int.MaxValue)
        {
            error = $"跳转目标超出 ±2 GiB：{target}";
            return false;
        }

        emitted = new byte[instrLen];
        if (jccSecondByte == null)
        {
            emitted[0] = 0xE9;
            BitConverter.TryWriteBytes(emitted.AsSpan(1, 4), (int)delta);
        }
        else
        {
            emitted[0] = 0x0F;
            emitted[1] = jccSecondByte.Value;
            BitConverter.TryWriteBytes(emitted.AsSpan(2, 4), (int)delta);
        }
        return true;
    }

    static bool TryEncodeCommonX64WithIced(string mnemonic, string operandText, ulong currentRip, out byte[] emitted)
    {
        emitted = [];
        var asm = new Assembler(64);
        var parts = operandText.Split(',', StringSplitOptions.TrimEntries);

        try
        {
            if (parts.Length == 1)
            {
                if (TryParseGp64(parts[0], out var r64))
                {
                    switch (mnemonic)
                    {
                        case "push": asm.push(r64); break;
                        case "pop": asm.pop(r64); break;
                        case "inc": asm.inc(r64); break;
                        case "dec": asm.dec(r64); break;
                        default: return false;
                    }
                    return FinalizeIced(asm, currentRip, out emitted);
                }
                if (TryParseGp32(parts[0], out var r32))
                {
                    switch (mnemonic)
                    {
                        case "inc": asm.inc(r32); break;
                        case "dec": asm.dec(r32); break;
                        default: return false;
                    }
                    return FinalizeIced(asm, currentRip, out emitted);
                }
                return false;
            }

            if (parts.Length != 2) return false;
            string dst = parts[0];
            string src = parts[1];

            // Register-to-register 32-bit
            if (TryParseGp32(dst, out var d32) && TryParseGp32(src, out var s32))
            {
                switch (mnemonic)
                {
                    case "mov": asm.mov(d32, s32); break;
                    case "add": asm.add(d32, s32); break;
                    case "sub": asm.sub(d32, s32); break;
                    case "xor": asm.xor(d32, s32); break;
                    case "cmp": asm.cmp(d32, s32); break;
                    case "test": asm.test(d32, s32); break;
                    default: return false;
                }
                return FinalizeIced(asm, currentRip, out emitted);
            }

            // Register-to-register 64-bit
            if (TryParseGp64(dst, out var d64) && TryParseGp64(src, out var s64))
            {
                switch (mnemonic)
                {
                    case "mov": asm.mov(d64, s64); break;
                    case "add": asm.add(d64, s64); break;
                    case "sub": asm.sub(d64, s64); break;
                    case "xor": asm.xor(d64, s64); break;
                    case "cmp": asm.cmp(d64, s64); break;
                    case "test": asm.test(d64, s64); break;
                    default: return false;
                }
                return FinalizeIced(asm, currentRip, out emitted);
            }

            // Register <- immediate (e.g., mov eax, #999 or mov eax, (float)100 or sub eax, 0)
            if (TryParseGp32(dst, out d32) && TryParseImmediate32(src, out uint imm32))
            {
                switch (mnemonic)
                {
                    case "mov": asm.mov(d32, imm32); break;
                    case "add": asm.add(d32, (int)imm32); break;
                    case "sub": asm.sub(d32, (int)imm32); break;
                    case "cmp": asm.cmp(d32, (int)imm32); break;
                    default: return false;
                }
                return FinalizeIced(asm, currentRip, out emitted);
            }

            if (TryParseGp64(dst, out d64) && TryParseImmediate64(src, out ulong imm64))
            {
                switch (mnemonic)
                {
                    case "mov": asm.mov(d64, imm64); break;
                    case "add" when (long)imm64 is >= int.MinValue and <= int.MaxValue: asm.add(d64, (int)imm64); break;
                    case "sub" when (long)imm64 is >= int.MinValue and <= int.MaxValue: asm.sub(d64, (int)imm64); break;
                    case "cmp" when (long)imm64 is >= int.MinValue and <= int.MaxValue: asm.cmp(d64, (int)imm64); break;
                    default: return false;
                }
                return FinalizeIced(asm, currentRip, out emitted);
            }

            // Memory operand [reg+disp] <- immediate or reg, or reg <- [reg+disp]
            if (TryParseMemoryOperand(dst, out var memDst, out int dstSize))
            {
                if (TryParseImmediateSigned64(src, out long memImm64))
                {
                    switch (dstSize)
                    {
                        case 1:
                            if (memImm64 is < sbyte.MinValue or > byte.MaxValue) return false;
                            byte imm8 = unchecked((byte)memImm64);
                            switch (mnemonic)
                            {
                                case "mov": asm.mov(AssemblerRegisters.__byte_ptr[memDst], imm8); break;
                                case "add": asm.add(AssemblerRegisters.__byte_ptr[memDst], imm8); break;
                                case "sub": asm.sub(AssemblerRegisters.__byte_ptr[memDst], imm8); break;
                                case "cmp": asm.cmp(AssemblerRegisters.__byte_ptr[memDst], imm8); break;
                                default: return false;
                            }
                            return FinalizeIced(asm, currentRip, out emitted);
                        case 2:
                            if (memImm64 is < short.MinValue or > ushort.MaxValue) return false;
                            ushort imm16 = unchecked((ushort)memImm64);
                            switch (mnemonic)
                            {
                                case "mov": asm.mov(AssemblerRegisters.__word_ptr[memDst], imm16); break;
                                case "add": asm.add(AssemblerRegisters.__word_ptr[memDst], imm16); break;
                                case "sub": asm.sub(AssemblerRegisters.__word_ptr[memDst], imm16); break;
                                case "cmp": asm.cmp(AssemblerRegisters.__word_ptr[memDst], imm16); break;
                                default: return false;
                            }
                            return FinalizeIced(asm, currentRip, out emitted);
                        case 4:
                            if (memImm64 is < int.MinValue or > uint.MaxValue) return false;
                            uint memImm32 = unchecked((uint)memImm64);
                            switch (mnemonic)
                            {
                                case "mov": asm.mov(AssemblerRegisters.__dword_ptr[memDst], memImm32); break;
                                case "add": asm.add(AssemblerRegisters.__dword_ptr[memDst], (int)memImm32); break;
                                case "sub": asm.sub(AssemblerRegisters.__dword_ptr[memDst], (int)memImm32); break;
                                case "cmp": asm.cmp(AssemblerRegisters.__dword_ptr[memDst], (int)memImm32); break;
                                default: return false;
                            }
                            return FinalizeIced(asm, currentRip, out emitted);
                        case 8:
                            // x64 r/m64, imm32 sign-extends signed int32; reject unsigned 0x80000000..0xFFFFFFFF
                            if (memImm64 is < int.MinValue or > int.MaxValue) return false;
                            int simm32 = (int)memImm64;
                            switch (mnemonic)
                            {
                                case "mov": asm.mov(AssemblerRegisters.__qword_ptr[memDst], simm32); break;
                                case "add": asm.add(AssemblerRegisters.__qword_ptr[memDst], simm32); break;
                                case "sub": asm.sub(AssemblerRegisters.__qword_ptr[memDst], simm32); break;
                                case "cmp": asm.cmp(AssemblerRegisters.__qword_ptr[memDst], simm32); break;
                                default: return false;
                            }
                            return FinalizeIced(asm, currentRip, out emitted);
                        default:
                            return false;
                    }
                }
                if (TryParseGp32(src, out s32))
                {
                    switch (mnemonic)
                    {
                        case "mov": asm.mov(memDst, s32); break;
                        case "add": asm.add(memDst, s32); break;
                        case "sub": asm.sub(memDst, s32); break;
                        default: return false;
                    }
                    return FinalizeIced(asm, currentRip, out emitted);
                }
                if (TryParseGp64(src, out s64))
                {
                    switch (mnemonic)
                    {
                        case "mov": asm.mov(memDst, s64); break;
                        case "add": asm.add(memDst, s64); break;
                        case "sub": asm.sub(memDst, s64); break;
                        default: return false;
                    }
                    return FinalizeIced(asm, currentRip, out emitted);
                }
                if (TryParseXmm(src, out var sXmm))
                {
                    switch (mnemonic)
                    {
                        case "movss": asm.movss(memDst, sXmm); break;
                        case "movsd": asm.movsd(memDst, sXmm); break;
                        default: return false;
                    }
                    return FinalizeIced(asm, currentRip, out emitted);
                }
            }

            if (TryParseMemoryOperand(src, out var memSrc, out _))
            {
                if (TryParseGp32(dst, out d32))
                {
                    switch (mnemonic)
                    {
                        case "mov": asm.mov(d32, memSrc); break;
                        case "lea": asm.lea(d32, memSrc); break;
                        case "add": asm.add(d32, memSrc); break;
                        case "sub": asm.sub(d32, memSrc); break;
                        case "cmp": asm.cmp(d32, memSrc); break;
                        default: return false;
                    }
                    return FinalizeIced(asm, currentRip, out emitted);
                }
                if (TryParseGp64(dst, out d64))
                {
                    switch (mnemonic)
                    {
                        case "mov": asm.mov(d64, memSrc); break;
                        case "lea": asm.lea(d64, memSrc); break;
                        case "add": asm.add(d64, memSrc); break;
                        case "sub": asm.sub(d64, memSrc); break;
                        case "cmp": asm.cmp(d64, memSrc); break;
                        default: return false;
                    }
                    return FinalizeIced(asm, currentRip, out emitted);
                }
                if (TryParseXmm(dst, out var dXmm))
                {
                    switch (mnemonic)
                    {
                        case "movss": asm.movss(dXmm, memSrc); break;
                        case "movsd": asm.movsd(dXmm, memSrc); break;
                        case "addss": asm.addss(dXmm, memSrc); break;
                        case "subss": asm.subss(dXmm, memSrc); break;
                        case "addsd": asm.addsd(dXmm, memSrc); break;
                        case "subsd": asm.subsd(dXmm, memSrc); break;
                        case "comiss": asm.comiss(dXmm, memSrc); break;
                        case "ucomiss": asm.ucomiss(dXmm, memSrc); break;
                        default: return false;
                    }
                    return FinalizeIced(asm, currentRip, out emitted);
                }
            }

            // XMM-to-XMM
            if (TryParseXmm(dst, out var dx) && TryParseXmm(src, out var sx))
            {
                switch (mnemonic)
                {
                    case "movss": asm.movss(dx, sx); break;
                    case "movsd": asm.movsd(dx, sx); break;
                    case "addss": asm.addss(dx, sx); break;
                    case "subss": asm.subss(dx, sx); break;
                    case "xorps": asm.xorps(dx, sx); break;
                    case "xorpd": asm.xorpd(dx, sx); break;
                    case "comiss": asm.comiss(dx, sx); break;
                    case "ucomiss": asm.ucomiss(dx, sx); break;
                    default: return false;
                }
                return FinalizeIced(asm, currentRip, out emitted);
            }
        }
        catch
        {
            return false;
        }
        return false;
    }

    static bool FinalizeIced(Assembler asm, ulong rip, out byte[] emitted)
    {
        var writer = new ListCodeWriter();
        asm.Assemble(writer, rip);
        emitted = writer.ToArray();
        return emitted.Length > 0;
    }

    static bool TryParseMemoryOperand(string text, out AssemblerMemoryOperand mem, out int sizeHint)
    {
        mem = default;
        sizeHint = 4;
        string s = text.Trim();
        if (s.StartsWith("dword ptr", StringComparison.OrdinalIgnoreCase)) { sizeHint = 4; s = s[9..].Trim(); }
        else if (s.StartsWith("qword ptr", StringComparison.OrdinalIgnoreCase)) { sizeHint = 8; s = s[9..].Trim(); }
        else if (s.StartsWith("byte ptr", StringComparison.OrdinalIgnoreCase)) { sizeHint = 1; s = s[8..].Trim(); }
        else if (s.StartsWith("word ptr", StringComparison.OrdinalIgnoreCase)) { sizeHint = 2; s = s[8..].Trim(); }

        if (!s.StartsWith('[') || !s.EndsWith(']')) return false;
        string inner = s[1..^1].Trim();
        int plus = inner.IndexOf('+');
        int minus = inner.IndexOf('-');
        if (plus < 0 && minus < 0)
        {
            if (TryParseGp64(inner, out var rBase))
            {
                mem = AssemblerRegisters.__[rBase];
                return true;
            }
            if (TryParseGp32(inner, out var rBase32))
            {
                mem = AssemblerRegisters.__[rBase32];
                return true;
            }
            return false;
        }
        int opIdx = plus >= 0 ? plus : minus;
        string basePart = inner[..opIdx].Trim();
        string dispPart = inner[(opIdx + 1)..].Trim();
        if (!TryParseCeNumber(dispPart, out long disp)) return false;
        if (minus >= 0 && plus < 0) disp = -disp;
        if (TryParseGp64(basePart, out var bReg))
        {
            mem = AssemblerRegisters.__[bReg + disp];
            return true;
        }
        if (TryParseGp32(basePart, out var bReg32))
        {
            mem = AssemblerRegisters.__[bReg32 + disp];
            return true;
        }
        return false;
    }

    static bool TryParseGp32(string s, out AssemblerRegister32 reg)
    {
        reg = default;
        switch (s.Trim().ToLowerInvariant())
        {
            case "eax": reg = AssemblerRegisters.eax; return true;
            case "ebx": reg = AssemblerRegisters.ebx; return true;
            case "ecx": reg = AssemblerRegisters.ecx; return true;
            case "edx": reg = AssemblerRegisters.edx; return true;
            case "esi": reg = AssemblerRegisters.esi; return true;
            case "edi": reg = AssemblerRegisters.edi; return true;
            case "ebp": reg = AssemblerRegisters.ebp; return true;
            case "esp": reg = AssemblerRegisters.esp; return true;
            case "r8d": reg = AssemblerRegisters.r8d; return true;
            case "r9d": reg = AssemblerRegisters.r9d; return true;
            case "r10d": reg = AssemblerRegisters.r10d; return true;
            case "r11d": reg = AssemblerRegisters.r11d; return true;
            case "r12d": reg = AssemblerRegisters.r12d; return true;
            case "r13d": reg = AssemblerRegisters.r13d; return true;
            case "r14d": reg = AssemblerRegisters.r14d; return true;
            case "r15d": reg = AssemblerRegisters.r15d; return true;
            default: return false;
        }
    }

    static bool TryParseGp64(string s, out AssemblerRegister64 reg)
    {
        reg = default;
        switch (s.Trim().ToLowerInvariant())
        {
            case "rax": reg = AssemblerRegisters.rax; return true;
            case "rbx": reg = AssemblerRegisters.rbx; return true;
            case "rcx": reg = AssemblerRegisters.rcx; return true;
            case "rdx": reg = AssemblerRegisters.rdx; return true;
            case "rsi": reg = AssemblerRegisters.rsi; return true;
            case "rdi": reg = AssemblerRegisters.rdi; return true;
            case "rbp": reg = AssemblerRegisters.rbp; return true;
            case "rsp": reg = AssemblerRegisters.rsp; return true;
            case "r8": reg = AssemblerRegisters.r8; return true;
            case "r9": reg = AssemblerRegisters.r9; return true;
            case "r10": reg = AssemblerRegisters.r10; return true;
            case "r11": reg = AssemblerRegisters.r11; return true;
            case "r12": reg = AssemblerRegisters.r12; return true;
            case "r13": reg = AssemblerRegisters.r13; return true;
            case "r14": reg = AssemblerRegisters.r14; return true;
            case "r15": reg = AssemblerRegisters.r15; return true;
            default: return false;
        }
    }

    static bool TryParseXmm(string s, out AssemblerRegisterXMM reg)
    {
        reg = default;
        switch (s.Trim().ToLowerInvariant())
        {
            case "xmm0": reg = AssemblerRegisters.xmm0; return true;
            case "xmm1": reg = AssemblerRegisters.xmm1; return true;
            case "xmm2": reg = AssemblerRegisters.xmm2; return true;
            case "xmm3": reg = AssemblerRegisters.xmm3; return true;
            case "xmm4": reg = AssemblerRegisters.xmm4; return true;
            case "xmm5": reg = AssemblerRegisters.xmm5; return true;
            case "xmm6": reg = AssemblerRegisters.xmm6; return true;
            case "xmm7": reg = AssemblerRegisters.xmm7; return true;
            case "xmm8": reg = AssemblerRegisters.xmm8; return true;
            case "xmm9": reg = AssemblerRegisters.xmm9; return true;
            case "xmm10": reg = AssemblerRegisters.xmm10; return true;
            case "xmm11": reg = AssemblerRegisters.xmm11; return true;
            case "xmm12": reg = AssemblerRegisters.xmm12; return true;
            case "xmm13": reg = AssemblerRegisters.xmm13; return true;
            case "xmm14": reg = AssemblerRegisters.xmm14; return true;
            case "xmm15": reg = AssemblerRegisters.xmm15; return true;
            default: return false;
        }
    }

    static bool TryParseImmediate32(string s, out uint value)
    {
        value = 0;
        s = s.Trim();
        if (s.StartsWith("(float)", StringComparison.OrdinalIgnoreCase)
            && float.TryParse(s[7..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float fv)
            && float.IsFinite(fv))
        {
            value = BitConverter.SingleToUInt32Bits(fv);
            return true;
        }
        if (s.StartsWith("(int)", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(s[5..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
        {
            value = unchecked((uint)iv);
            return true;
        }
        if (TryParseCeNumberRaw(s, out ulong mag, out bool neg))
        {
            if (!neg && mag <= uint.MaxValue)
            {
                value = (uint)mag;
                return true;
            }
            if (neg && mag <= 0x80000000UL)
            {
                value = unchecked((uint)(-(long)mag));
                return true;
            }
        }
        return false;
    }

    static bool TryParseImmediateSigned64(string s, out long value)
    {
        value = 0;
        s = s.Trim();
        if (s.StartsWith("(float)", StringComparison.OrdinalIgnoreCase)
            && float.TryParse(s[7..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float fv)
            && float.IsFinite(fv))
        {
            value = BitConverter.SingleToUInt32Bits(fv);
            return true;
        }
        if (s.StartsWith("(int)", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(s[5..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
        {
            value = iv;
            return true;
        }
        return TryParseCeNumber(s, out value);
    }

    static bool TryParseImmediate64(string s, out ulong value)
    {
        value = 0;
        s = s.Trim();
        if (s.StartsWith("(double)", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(s[8..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dv)
            && double.IsFinite(dv))
        {
            value = BitConverter.DoubleToUInt64Bits(dv);
            return true;
        }
        if (TryParseCeNumber(s, out long n))
        {
            value = unchecked((ulong)n);
            return true;
        }
        return false;
    }

    static bool TryParseCeNumberRaw(string s, out ulong magnitude, out bool isNegative)
    {
        magnitude = 0;
        isNegative = false;
        s = s.Trim();
        if (s.Length == 0) return false;
        // Cheat Engine decimal prefix '#' (e.g., #999, #-50)
        if (s[0] == '#')
        {
            string rest = s[1..].Trim();
            if (rest.StartsWith('-')) { isNegative = true; rest = rest[1..].Trim(); }
            else if (rest.StartsWith('+')) { rest = rest[1..].Trim(); }
            return ulong.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out magnitude);
        }
        if (s.StartsWith('-'))
        {
            isNegative = true;
            s = s[1..].Trim();
        }
        else if (s.StartsWith('+'))
        {
            s = s[1..].Trim();
        }
        if (s.StartsWith('$')) s = s[1..];
        else if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        if (s.Length == 0 || s.Length > 16) return false;
        return ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out magnitude);
    }

    static bool TryParseCeNumber(string s, out long value)
    {
        value = 0;
        if (!TryParseCeNumberRaw(s, out ulong mag, out bool neg)) return false;
        if (neg)
        {
            if (mag == 0x8000_0000_0000_0000UL) { value = long.MinValue; return true; }
            if (mag > (ulong)long.MaxValue) return false;
            value = -(long)mag;
            return true;
        }
        if (mag > (ulong)long.MaxValue) return false;
        value = (long)mag;
        return true;
    }

    static bool TryParseUlong(string s, out ulong value)
    {
        value = 0;
        if (!TryParseCeNumberRaw(s, out ulong mag, out bool neg)) return false;
        if (!neg) { value = mag; return true; }
        if (mag == 0x8000_0000_0000_0000UL) { value = mag; return true; }
        if (mag > (ulong)long.MaxValue) return false;
        value = unchecked((ulong)(-(long)mag));
        return true;
    }

    static int ParseHexOrDecInt(string s, int fallback)
    {
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int hx))
            return hx;
        if (s.StartsWith('$')
            && int.TryParse(s[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int dl))
            return dl;
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int dec))
            return dec;
        if (int.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int h2))
            return h2;
        return fallback;
    }

    static bool TryStripComments(string script, out string cleaned)
    {
        var sb = new StringBuilder(script.Length);
        char blockKind = '\0'; // '{' for { ... }, '/' for /* ... */
        for (int i = 0; i < script.Length; i++)
        {
            if (blockKind != '\0')
            {
                if (blockKind == '{' && script[i] == '}')
                {
                    blockKind = '\0';
                }
                else if (blockKind == '/' && script[i] == '*' && i + 1 < script.Length && script[i + 1] == '/')
                {
                    i++;
                    blockKind = '\0';
                }
                continue;
            }
            if (script[i] == '{')
            {
                blockKind = '{';
                continue;
            }
            if (script[i] == '/' && i + 1 < script.Length && script[i + 1] == '*')
            {
                i++;
                blockKind = '/';
                continue;
            }
            if (script[i] == '/' && i + 1 < script.Length && script[i + 1] == '/')
            {
                while (i < script.Length && script[i] != '\n') i++;
                sb.Append('\n');
                continue;
            }
            sb.Append(script[i]);
        }
        if (blockKind != '\0')
        {
            cleaned = "";
            return false;
        }
        cleaned = sb.ToString();
        return true;
    }

    static string? BuildDefinesPattern(Dictionary<string, string> defines)
    {
        var keys = defines.Keys
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .OrderByDescending(k => k.Length)
            .Select(Regex.Escape)
            .ToArray();
        return keys.Length == 0 ? null : $@"\b(?:{string.Join("|", keys)})\b";
    }

    static string ApplyDefinesSinglePass(string line, Dictionary<string, string> defines, Regex combinedRx)
        => combinedRx.Replace(line, m => defines.TryGetValue(m.Value, out string? v) ? v : m.Value);

    static bool TryResolveReadMemAddress(string symExpr, Dictionary<string, ulong> symbols, out ulong addr)
    {
        addr = 0;
        if (string.IsNullOrWhiteSpace(symExpr)) return false;
        if (symbols.TryGetValue(symExpr, out addr)) return true;
        int plus = symExpr.IndexOf('+');
        if (plus > 0)
        {
            string head = symExpr[..plus].Trim();
            string tail = symExpr[(plus + 1)..].Trim();
            if (symbols.TryGetValue(head, out ulong baseAddr) && TryParseCeNumber(tail, out long off) && off >= 0)
            {
                addr = unchecked(baseAddr + (ulong)off);
                return true;
            }
        }
        int minus = symExpr.IndexOf('-');
        if (minus > 0)
        {
            string head = symExpr[..minus].Trim();
            string tail = symExpr[(minus + 1)..].Trim();
            if (symbols.TryGetValue(head, out ulong baseAddr) && TryParseCeNumber(tail, out long off) && off >= 0 && (ulong)off <= baseAddr)
            {
                addr = unchecked(baseAddr - (ulong)off);
                return true;
            }
        }
        return false;
    }

    static bool TryParseDbBytes(string text, out byte[] bytes)
    {
        var tokens = text.Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries);
        var list = new List<byte>(tokens.Length);
        foreach (string t in tokens)
        {
            if (byte.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
                list.Add(b);
            else
            {
                bytes = [];
                return false;
            }
        }
        bytes = list.ToArray();
        return bytes.Length > 0;
    }

    static byte[]? ExtractDisableDbBytes(List<string> disableLines, string symbol, out int offset)
    {
        offset = 0;
        bool inTarget = false;
        foreach (string line in disableLines)
        {
            if (line.EndsWith(':'))
            {
                string hdr = line[..^1].Trim();
                inTarget = MatchesSymbolHeader(hdr, symbol, out int off);
                if (inTarget) offset = off;
                continue;
            }
            if (inTarget && line.StartsWith("db ", StringComparison.OrdinalIgnoreCase) && TryParseDbBytes(line[3..], out var bytes))
                return bytes;
        }
        return null;
    }

    static int DetectSiteOffset(List<string> enableLines, string symbol, int fallback)
    {
        foreach (string line in enableLines)
        {
            if (line.EndsWith(':'))
            {
                string hdr = line[..^1].Trim();
                if (MatchesSymbolHeader(hdr, symbol, out int off)) return off;
            }
        }
        return fallback;
    }

    static bool MatchesSymbolHeader(string header, string symbol, out int offset)
    {
        offset = 0;
        if (header.Equals(symbol, StringComparison.OrdinalIgnoreCase)) return true;
        if (header.StartsWith(symbol + "+", StringComparison.OrdinalIgnoreCase))
        {
            string rest = header[(symbol.Length + 1)..].Trim();
            if (TryParseCeNumber(rest, out long v) && v is >= 0 and <= 4096)
            {
                offset = (int)v;
                return true;
            }
        }
        return false;
    }

    static Dictionary<string, List<string>> SplitLabelBlocks(IReadOnlyList<string> lines)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        string current = "";
        foreach (string line in lines)
        {
            if (line.EndsWith(':'))
            {
                current = line[..^1].Trim();
                if (!map.ContainsKey(current)) map[current] = [];
                continue;
            }
            if (current.Length > 0)
                map[current].Add(line);
        }
        return map;
    }

    static string FindSiteBlockKey(Dictionary<string, List<string>> blocks, string symbol, int offset)
    {
        foreach (string k in blocks.Keys)
        {
            if (MatchesSymbolHeader(k, symbol, out int off) && off == offset)
                return k;
        }
        foreach (string k in blocks.Keys)
        {
            if (MatchesSymbolHeader(k, symbol, out _))
                return k;
        }
        return "";
    }

    static int MeasureExplicitSiteInstructions(List<string> siteLines, out bool hasUnsupportedOrNonNop)
    {
        hasUnsupportedOrNonNop = false;
        int len = 0;
        int jmpCount = 0;
        foreach (string l in siteLines)
        {
            if (l.StartsWith("jmp ", StringComparison.OrdinalIgnoreCase))
            {
                if (jmpCount > 0 || len > 0) { hasUnsupportedOrNonNop = true; return 0; }
                jmpCount++;
                len += 5;
            }
            else if (l.Equals("nop", StringComparison.OrdinalIgnoreCase))
            {
                len += 1;
            }
            else if (l.StartsWith("nop ", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(l[4..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n is >= 1 and <= 64)
                    len += n;
                else
                {
                    hasUnsupportedOrNonNop = true;
                    return 0;
                }
            }
            else
            {
                hasUnsupportedOrNonNop = true;
                return 0;
            }
        }
        return len;
    }

    static List<string> ExtractCaveBlockLines(IReadOnlyList<string> enableLines, string allocName, string siteKey, out string? returnLabelName)
    {
        returnLabelName = null;
        var result = new List<string>();
        bool inside = false;
        bool insideSite = false;
        foreach (string line in enableLines)
        {
            if (line.EndsWith(':'))
            {
                string hdr = line[..^1].Trim();
                if (hdr.Equals(allocName, StringComparison.OrdinalIgnoreCase))
                {
                    inside = true;
                    insideSite = false;
                    result.Add(line);
                    continue;
                }
                if (hdr.Equals(siteKey, StringComparison.OrdinalIgnoreCase))
                {
                    inside = false;
                    insideSite = true;
                    continue;
                }
                if (insideSite)
                {
                    // Label immediately following the site jmp/nop block is CE's returnhere label!
                    returnLabelName ??= hdr;
                    insideSite = false;
                    continue;
                }
            }
            if (inside)
                result.Add(line);
        }
        return result;
    }

    sealed class ListCodeWriter : CodeWriter
    {
        readonly List<byte> data = new(64);
        public override void WriteByte(byte value) => data.Add(value);
        public byte[] ToArray() => data.ToArray();
    }
}
