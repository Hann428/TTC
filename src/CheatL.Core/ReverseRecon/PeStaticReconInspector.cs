// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.RegularExpressions;
using Iced.Intel;

namespace CheatL.Core.ReverseRecon;

/// <summary>
/// Zero-dependency-added (built on .NET 10 PEReader + existing Iced 1.21.0) strictly read-only PE static
/// reconnaissance engine. Extracts sections &amp; Shannon entropy, categorized imports, exports, redacted PDB name,
/// MSVC &amp; Itanium ABI RTTI class names, Rust/Go compiler markers, embedded scripting VMs, and bounded
/// .rdata-string -> .text-instruction cross-references (Xrefs) with Intel disassembly slices.
/// </summary>
public static class PeStaticReconInspector
{
    const long MaxFullPeBytes = 64L * 1024 * 1024;
    const int MaxRdataScanBytes = 12 * 1024 * 1024;
    const int MaxCodeDecodeBytes = 16 * 1024 * 1024;
    const int MaxXrefWallMs = 1500;
    const int MaxExports = 80;
    const int MaxRttiClasses = 256;

    static readonly Regex MsvcRttiRx = new(@"\.\?AV([A-Za-z_][A-Za-z0-9_@]{2,96})@@", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(500));
    static readonly Regex ItaniumRttiRx = new(@"_ZT[IV](?:N(?:\d+[A-Za-z_][A-Za-z0-9_]*){1,6}E|\d+[A-Za-z_][A-Za-z0-9_]{2,64})", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(500));

    public static BinaryStructureSummary InspectBinary(string binaryPath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string moduleName = Path.GetFileName(binaryPath);
        if (string.IsNullOrWhiteSpace(binaryPath) || !File.Exists(binaryPath))
        {
            return EmptySummary(moduleName, "目标二进制文件不存在。");
        }

        try
        {
            var fi = new FileInfo(binaryPath);
            if (fi.Length < 0x100)
                return EmptySummary(moduleName, "文件过小，不是有效的 Windows PE。");

            if ((File.GetAttributes(binaryPath) & FileAttributes.ReparsePoint) != 0)
                return EmptySummary(moduleName, "拒绝读取符号链接/重解析点文件。");

            // Read headers + bounded section windows (never allocate multi-GB PE files)
            bool fullLoaded = fi.Length <= MaxFullPeBytes;
            using var fs = new FileStream(binaryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var pe = new PEReader(fs, PEStreamOptions.LeaveOpen);
            var headers = pe.PEHeaders;
            if (headers.PEHeader == null)
                return EmptySummary(moduleName, "PE OptionalHeader 缺失或损坏。");

            string arch = headers.CoffHeader.Machine switch
            {
                Machine.Amd64 => "x64",
                Machine.I386 => "x86",
                Machine.Arm64 => "ARM64",
                _ => headers.PEHeader.Magic == PEMagic.PE32Plus ? "x64" : "x86"
            };
            ulong imageBase = headers.PEHeader.ImageBase;

            var sections = new List<BinarySectionSummary>(headers.SectionHeaders.Length);
            var rawSections = headers.SectionHeaders;
            if (rawSections.Length is 0 or > 96 || rawSections.Any(sh =>
                sh.SizeOfRawData < 0 || sh.VirtualSize < 0 || sh.VirtualAddress < 0 ||
                sh.SizeOfRawData > 0 && (sh.PointerToRawData <= 0 || (long)sh.PointerToRawData + sh.SizeOfRawData > fs.Length)))
                return EmptySummary(moduleName, "PE 节表为空、截断或超出支持范围。");
            foreach (var sh in rawSections)
            {
                ct.ThrowIfCancellationRequested();
                bool isExec = (sh.SectionCharacteristics & SectionCharacteristics.MemExecute) != 0;
                bool isWrite = (sh.SectionCharacteristics & SectionCharacteristics.MemWrite) != 0;
                double entropy = ComputeSectionEntropy(fs, sh);
                sections.Add(new BinarySectionSummary(
                    sh.Name.TrimEnd('\0'),
                    (uint)sh.VirtualAddress,
                    (uint)sh.VirtualSize,
                    (uint)sh.SizeOfRawData,
                    isExec,
                    isWrite,
                    Math.Round(entropy, 2)));
            }

            string? pdbName = ReadRedactedPdbFileName(pe);
            var (gfx, vm, ac, comp) = ReadCategorizedImports(fs, headers);
            var exports = ReadExportNames(fs, headers, MaxExports);

            var msvcRtti = new List<string>();
            var itaniumRtti = new List<string>();
            var vmMarkers = new List<string>();
            string compilerHint = DetectRdataFingerprints(fs, headers, msvcRtti, itaniumRtti, vmMarkers, ct);

            var binaryProtections = BinaryProtectionInspector.InspectPeSectionsOnly(sections, moduleName);
            string? note = fullLoaded ? null : $"文件体积 {fi.Length / (1024 * 1024)} MiB 超过 64 MiB 全量上限，已启用流式分段只读侦察。";

            return new BinaryStructureSummary(
                moduleName,
                arch,
                imageBase,
                compilerHint,
                pdbName,
                sections,
                gfx,
                vm,
                ac,
                comp,
                vmMarkers,
                msvcRtti,
                itaniumRtti,
                exports,
                binaryProtections,
                note);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidDataException or ArgumentException or OverflowException or InvalidOperationException)
        {
            return EmptySummary(moduleName, $"PE 静态解析失败（fail-closed）：{ex.Message}");
        }
    }

    /// <summary>
    /// Locates ASCII/UTF-16LE strings matching <paramref name="query"/> inside read-only PE data sections and
    /// decodes executable sections via Iced to return exact referencing code RVAs + centered disassembly windows.
    /// </summary>
    public static StringXrefResult FindStringCodeXrefs(
        string binaryPath,
        string query,
        int maxHits = 5,
        int contextRadius = 8,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        string moduleName = Path.GetFileName(binaryPath);
        string trimmed = (query ?? "").Trim();
        maxHits = Math.Clamp(maxHits, 1, 10);
        contextRadius = Math.Clamp(contextRadius, 2, 12);

        if (trimmed.Length < 2 || trimmed.Length > 128)
            return new StringXrefResult(moduleName, trimmed, 0, [], false, sw.ElapsedMilliseconds, "检索词长度须在 2–128 字符之间。");
        if (string.IsNullOrWhiteSpace(binaryPath) || !File.Exists(binaryPath))
            return new StringXrefResult(moduleName, trimmed, 0, [], false, sw.ElapsedMilliseconds, "目标二进制不存在。");

        try
        {
            var fi = new FileInfo(binaryPath);
            if (fi.Length < 0x100)
                return new StringXrefResult(moduleName, trimmed, 0, [], false, sw.ElapsedMilliseconds, "非有效 PE 文件。");
            if (fi.Length > MaxFullPeBytes)
                return new StringXrefResult(moduleName, trimmed, 0, [], true, sw.ElapsedMilliseconds,
                    $"二进制体积 {fi.Length / (1024 * 1024)} MiB 超过 64 MiB Xref 静态上限，已安全跳过。");

            byte[]? raw = TryReadBoundedPeBytes(binaryPath, MaxFullPeBytes);
            if (raw == null)
                return new StringXrefResult(moduleName, trimmed, 0, [], true, sw.ElapsedMilliseconds,
                    $"二进制体积超过 {MaxFullPeBytes / (1024 * 1024)} MiB 上限或为不可读/重解析点文件，已安全跳过。");
            using var ms = new MemoryStream(raw, writable: false);
            using var pe = new PEReader(ms);
            var headers = pe.PEHeaders;
            if (headers.PEHeader == null)
                return new StringXrefResult(moduleName, trimmed, 0, [], false, sw.ElapsedMilliseconds, "PE 头损坏。");

            int bitness = headers.PEHeader.Magic == PEMagic.PE32Plus ? 64 : 32;
            ulong imageBase = headers.PEHeader.ImageBase;

            // 1. Collect matching string start VAs in non-executable data sections (exact start VA + within-string start)
            var vaToText = new Dictionary<ulong, string>();
            int scannedDataBytes = 0;
            foreach (var sh in headers.SectionHeaders)
            {
                ct.ThrowIfCancellationRequested();
                if ((sh.SectionCharacteristics & SectionCharacteristics.MemExecute) != 0) continue;
                if (sh.SizeOfRawData <= 0 || sh.PointerToRawData <= 0 || (long)sh.PointerToRawData + sh.SizeOfRawData > raw.Length) continue;
                int len = Math.Min(sh.SizeOfRawData, MaxRdataScanBytes - scannedDataBytes);
                if (len <= 0) break;
                scannedDataBytes += len;

                var slice = raw.AsSpan(sh.PointerToRawData, len);
                ulong secVa = imageBase + (uint)sh.VirtualAddress;
                CollectMatchingAsciiStrings(slice, secVa, trimmed, vaToText, 64);
                CollectMatchingUtf16Strings(slice, secVa, trimmed, vaToText, 64);
                if (vaToText.Count >= 64) break;
            }

            if (vaToText.Count == 0)
            {
                return new StringXrefResult(moduleName, trimmed, 0, [], false, sw.ElapsedMilliseconds,
                    "只读数据段未找到匹配字符串（可能经加壳/加密或使用不同命名）。");
            }

            // 1b. Read x64 .pdata RUNTIME_FUNCTION table (if present) for exact enclosing function bounds
            var pdataFuncs = bitness == 64 ? ReadPdataFunctions(raw, headers) : [];

            // 2. Decode executable code sections via Iced and locate direct VA references
            var hits = new List<StringXrefHit>(maxHits);
            var seenCodeVas = new HashSet<ulong>();
            bool truncated = false;
            int decodedBytes = 0;
            var formatter = new IntelFormatter();
            formatter.Options.HexPrefix = "0x";
            formatter.Options.HexSuffix = null;
            formatter.Options.UppercaseHex = true;
            var fmtOutput = new StringOutput();

            foreach (var sh in headers.SectionHeaders)
            {
                if (hits.Count >= maxHits || sw.ElapsedMilliseconds >= MaxXrefWallMs) { truncated = true; break; }
                if ((sh.SectionCharacteristics & SectionCharacteristics.MemExecute) == 0) continue;
                if (sh.SizeOfRawData <= 0 || sh.PointerToRawData <= 0 || (long)sh.PointerToRawData + sh.SizeOfRawData > raw.Length) continue;

                int decodeLen = Math.Min(sh.SizeOfRawData, MaxCodeDecodeBytes - decodedBytes);
                if (decodeLen <= 0) { truncated = true; break; }
                if (decodeLen < sh.SizeOfRawData) truncated = true;
                decodedBytes += decodeLen;

                ulong secVa = imageBase + (uint)sh.VirtualAddress;
                var reader = new ByteArrayCodeReader(raw, sh.PointerToRawData, decodeLen);
                var decoder = Iced.Intel.Decoder.Create(bitness, reader);
                decoder.IP = secVa;

                var ring = new Instruction[contextRadius];
                int ringPos = 0;
                int ringCount = 0;
                int stepCount = 0;

                while (reader.CanReadByte && hits.Count < maxHits)
                {
                    if ((++stepCount & 4095) == 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (sw.ElapsedMilliseconds >= MaxXrefWallMs) { truncated = true; break; }
                    }

                    decoder.Decode(out var instr);
                    if (TryMatchStringTarget(instr, bitness, vaToText, out ulong matchedVa, out string? matchedText)
                        && seenCodeVas.Add(instr.IP))
                    {
                        var disasm = new List<string>(contextRadius * 2 + 1);
                        int startIdx = ringCount < contextRadius ? 0 : ringPos;
                        for (int i = 0; i < ringCount; i++)
                        {
                            var prev = ring[(startIdx + i) % contextRadius];
                            disasm.Add(FormatInstruction(formatter, fmtOutput, prev, imageBase, isHit: false));
                        }
                        disasm.Add(FormatInstruction(formatter, fmtOutput, instr, imageBase, isHit: true));

                        // Peek forward up to contextRadius instructions on a lightweight cloned decoder so main loop keeps going cleanly
                        int curByteOffset = sh.PointerToRawData + (int)(decoder.IP - secVa);
                        int remBytes = sh.PointerToRawData + decodeLen - curByteOffset;
                        if (remBytes > 0)
                        {
                            var peekReader = new ByteArrayCodeReader(raw, curByteOffset, Math.Min(remBytes, contextRadius * 15));
                            var peekDecoder = Iced.Intel.Decoder.Create(bitness, peekReader);
                            peekDecoder.IP = decoder.IP;
                            for (int f = 0; f < contextRadius && peekReader.CanReadByte; f++)
                            {
                                peekDecoder.Decode(out var next);
                                disasm.Add(FormatInstruction(formatter, fmtOutput, next, imageBase, isHit: false));
                            }
                        }

                        ulong codeRva = instr.IP - imageBase;
                        ulong? funcStart = null;
                        ulong? funcEnd = null;
                        IReadOnlyList<ulong>? callers = null;
                        if (pdataFuncs.Count > 0 && TryFindEnclosingFunction(pdataFuncs, (uint)codeRva, out uint fStart, out uint fEnd))
                        {
                            funcStart = fStart;
                            funcEnd = fEnd;
                            var foundCallers = FindDirectCallers(raw, headers, fStart, maxCallers: 6, ct);
                            if (foundCallers.Count > 0)
                                callers = foundCallers;
                        }
                        hits.Add(new StringXrefHit(
                            matchedText!,
                            matchedVa,
                            instr.IP,
                            codeRva,
                            $"{moduleName}+0x{codeRva:X}",
                            disasm,
                            funcStart,
                            funcEnd,
                            callers));
                    }

                    ring[ringPos] = instr;
                    ringPos = (ringPos + 1) % contextRadius;
                    if (ringCount < contextRadius) ringCount++;
                }
            }

            string? note = hits.Count == 0
                ? $"找到 {vaToText.Count} 处匹配字符串，但在前 {decodedBytes / 1024} KiB 代码段未见直接 VA 引用（可能经跳转表/间接偏移或代码段加壳）。"
                : truncated ? "已达到命中数量或耗时预算上限，返回前部高置信引用。" : null;
            return new StringXrefResult(moduleName, trimmed, vaToText.Count, hits, truncated, sw.ElapsedMilliseconds, note);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidDataException or ArgumentException)
        {
            return new StringXrefResult(moduleName, trimmed, 0, [], false, sw.ElapsedMilliseconds, $"Xref 静态分析失败：{ex.Message}");
        }
    }

    static bool TryMatchStringTarget(
        in Instruction instr,
        int bitness,
        Dictionary<ulong, string> vaToText,
        out ulong matchedVa,
        out string? matchedText)
    {
        matchedVa = 0;
        matchedText = null;
        if (instr.IsInvalid) return false;

        if (bitness == 64 && instr.IsIPRelativeMemoryOperand)
        {
            ulong target = instr.IPRelativeMemoryAddress;
            if (vaToText.TryGetValue(target, out matchedText))
            {
                matchedVa = target;
                return true;
            }
            return false;
        }

        // x86 (or absolute x64 immediate/mem displacement)
        int opCount = instr.OpCount;
        for (int i = 0; i < opCount; i++)
        {
            var kind = instr.GetOpKind(i);
            if (kind == OpKind.Immediate32)
            {
                ulong imm = instr.Immediate32;
                if (vaToText.TryGetValue(imm, out matchedText)) { matchedVa = imm; return true; }
            }
            else if (kind == OpKind.Immediate64)
            {
                ulong imm = instr.Immediate64;
                if (vaToText.TryGetValue(imm, out matchedText)) { matchedVa = imm; return true; }
            }
            else if (kind == OpKind.Memory && instr.MemoryBase == Register.None && instr.MemoryIndex == Register.None)
            {
                ulong disp = instr.MemoryDisplacement64;
                if (vaToText.TryGetValue(disp, out matchedText)) { matchedVa = disp; return true; }
            }
        }
        return false;
    }

    static string FormatInstruction(IntelFormatter formatter, StringOutput output, in Instruction instr, ulong imageBase, bool isHit)
    {
        output.Reset();
        formatter.Format(instr, output);
        ulong rva = instr.IP >= imageBase ? instr.IP - imageBase : instr.IP;
        return $"{(isHit ? ">>> " : "    ")}+0x{rva:X}: {output.ToStringAndReset()}";
    }

    static void CollectMatchingAsciiStrings(ReadOnlySpan<byte> data, ulong sectionVa, string query, Dictionary<ulong, string> map, int limit)
    {
        int start = -1;
        for (int i = 0; i < data.Length && map.Count < limit; i++)
        {
            byte b = data[i];
            bool ok = b >= 0x20 && b <= 0x7E;
            if (ok)
            {
                if (start < 0) start = i;
            }
            else
            {
                if (start >= 0 && b == 0 && i - start >= query.Length && i - start <= 256)
                {
                    string s = Encoding.ASCII.GetString(data.Slice(start, i - start));
                    if (s.Contains(query, StringComparison.OrdinalIgnoreCase))
                        map.TryAdd(sectionVa + (ulong)start, s.Length > 120 ? s[..120] + "…" : s);
                }
                start = -1;
            }
        }
    }

    static void CollectMatchingUtf16Strings(ReadOnlySpan<byte> data, ulong sectionVa, string query, Dictionary<ulong, string> map, int limit)
    {
        int start = -1;
        int chars = 0;
        for (int i = 0; i + 1 < data.Length && map.Count < limit; i += 2)
        {
            ushort ch = BitConverter.ToUInt16(data.Slice(i, 2));
            bool ok = ch >= 0x20 && ch <= 0x7E;
            if (ok)
            {
                if (start < 0) { start = i; chars = 0; }
                chars++;
            }
            else
            {
                if (start >= 0 && ch == 0 && chars >= query.Length && chars <= 160)
                {
                    string s = Encoding.Unicode.GetString(data.Slice(start, chars * 2));
                    if (s.Contains(query, StringComparison.OrdinalIgnoreCase))
                        map.TryAdd(sectionVa + (ulong)start, s.Length > 120 ? s[..120] + "…" : s);
                }
                start = -1;
                chars = 0;
            }
        }
    }

    // Only exact ASCII tokens and their UTF-16LE encoding are used as runtime metadata.
    static bool ContainsMarker(ReadOnlySpan<byte> bytes, string marker) =>
        bytes.IndexOf(Encoding.UTF8.GetBytes(marker)) >= 0 || bytes.IndexOf(Encoding.Unicode.GetBytes(marker)) >= 0;

    static string DetectRdataFingerprints(
        FileStream fs,
        PEHeaders headers,
        List<string> msvcRtti,
        List<string> itaniumRtti,
        List<string> vmMarkers,
        CancellationToken ct)
    {
        var msvcSet = new HashSet<string>(StringComparer.Ordinal);
        var itanSet = new HashSet<string>(StringComparer.Ordinal);
        var vmSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasRust = false, hasGo = false, hasMsvc = false, hasGccClang = false;

        int scanned = 0;
        foreach (var sh in headers.SectionHeaders)
        {
            ct.ThrowIfCancellationRequested();
            if (sh.SizeOfRawData <= 0 || sh.PointerToRawData <= 0 || (long)sh.PointerToRawData + sh.SizeOfRawData > fs.Length) continue;
            string sName = sh.Name.TrimEnd('\0').ToLowerInvariant();
            if (sName == ".gopclntab") hasGo = true;
            if ((sh.SectionCharacteristics & SectionCharacteristics.MemExecute) != 0) continue;

            int len = Math.Min(sh.SizeOfRawData, Math.Min(4 * 1024 * 1024, MaxRdataScanBytes - scanned));
            if (len <= 0) break;
            scanned += len;
            byte[] buf = new byte[len];
            fs.Position = sh.PointerToRawData;
            int got = ReadAll(fs, buf);
            if (got <= 0) continue;
            var span = buf.AsSpan(0, got);

            if (!hasRust && (span.IndexOf("rustc/"u8) >= 0 || span.IndexOf("panicked at "u8) >= 0)) hasRust = true;
            if (!hasGo && (span.IndexOf("go.buildid"u8) >= 0 || span.IndexOf("runtime.gopclntab"u8) >= 0)) hasGo = true;

            if (ContainsMarker(span, "LuaJIT ")) vmSet.Add("LuaJIT");
            else if (ContainsMarker(span, "Lua 5.4")) vmSet.Add("Lua 5.4");
            else if (ContainsMarker(span, "Lua 5.3")) vmSet.Add("Lua 5.3");
            else if (ContainsMarker(span, "Lua 5.2")) vmSet.Add("Lua 5.2");
            else if (ContainsMarker(span, "Lua 5.1") || ContainsMarker(span, "luaL_newstate")) vmSet.Add("Lua 5.x");
            if (ContainsMarker(span, "AngelScript")) vmSet.Add("AngelScript");
            if (ContainsMarker(span, "Squirrel ") && ContainsMarker(span, "sq_open")) vmSet.Add("Squirrel");
            if (ContainsMarker(span, "Py_Initialize")) vmSet.Add("CPython");
            if (ContainsMarker(span, "QuickJS")) vmSet.Add("QuickJS");

            // Extract MSVC & Itanium RTTI class names cleanly from ASCII slice (bounded, non-backtracking)
            if (msvcSet.Count < MaxRttiClasses && span.IndexOf(".?AV"u8) >= 0)
            {
                hasMsvc = true;
                string ascii = Encoding.Latin1.GetString(buf, 0, got);
                try
                {
                    foreach (Match m in MsvcRttiRx.Matches(ascii))
                    {
                        if (msvcSet.Count >= MaxRttiClasses) break;
                        string cls = DemangleMsvcRtti(m.Groups[1].Value);
                        if (cls.Length >= 3 && !IsNoiseRttiClass(cls) && msvcSet.Add(cls))
                            msvcRtti.Add(cls);
                    }
                }
                catch (RegexMatchTimeoutException) { }
            }
            if (itanSet.Count < MaxRttiClasses && (span.IndexOf("_ZTI"u8) >= 0 || span.IndexOf("_ZTV"u8) >= 0))
            {
                hasGccClang = true;
                string ascii = Encoding.Latin1.GetString(buf, 0, got);
                try
                {
                    foreach (Match m in ItaniumRttiRx.Matches(ascii))
                    {
                        if (itanSet.Count >= MaxRttiClasses) break;
                        string cls = DemangleItaniumRtti(m.Value);
                        if (cls.Length >= 3 && !IsNoiseRttiClass(cls) && itanSet.Add(cls))
                            itaniumRtti.Add(cls);
                    }
                }
                catch (RegexMatchTimeoutException) { }
            }
        }

        vmMarkers.AddRange(vmSet);
        if (hasRust) return "Rust (MSVC/LLVM)";
        if (hasGo) return "Go";
        if (hasGccClang && !hasMsvc) return "GCC / Clang (MinGW Itanium ABI)";
        if (hasMsvc) return "MSVC C/C++";
        return "Native PE (Unknown Compiler)";
    }

    static (List<string> Gfx, List<string> Vm, List<string> Ac, List<string> Comp) ReadCategorizedImports(FileStream fs, PEHeaders headers)
    {
        var gfx = new List<string>();
        var vm = new List<string>();
        var ac = new List<string>();
        var comp = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var dir = headers.PEHeader?.ImportTableDirectory ?? default;
        if (dir.Size <= 0 || !TryRvaToFileOffset(headers, (uint)dir.RelativeVirtualAddress, out long tableOff))
            return (gfx, vm, ac, comp);

        Span<byte> desc = stackalloc byte[20];
        for (int i = 0; i < 256; i++)
        {
            long pos = tableOff + i * 20L;
            if (pos + 20 > fs.Length) break;
            fs.Position = pos;
            if (fs.Read(desc) != 20) break;
            uint nameRva = BinaryPrimitives.ReadUInt32LittleEndian(desc[12..16]);
            uint firstThunk = BinaryPrimitives.ReadUInt32LittleEndian(desc[16..20]);
            if (nameRva == 0 && firstThunk == 0) break;
            if (!TryRvaToFileOffset(headers, nameRva, out long nameOff)) continue;
            string dll = ReadCStringAt(fs, nameOff, 128);
            if (dll.Length == 0 || !seen.Add(dll)) continue;

            string low = dll.ToLowerInvariant();
            if (low.StartsWith("d3d", StringComparison.Ordinal) || low.StartsWith("dxgi", StringComparison.Ordinal)
                || low is "opengl32.dll" or "vulkan-1.dll" or "ddraw.dll" or "sdl2.dll" or "sdl3.dll")
                gfx.Add(dll);
            else if (low.StartsWith("lua", StringComparison.Ordinal) || low.StartsWith("python", StringComparison.Ordinal)
                || low.StartsWith("mono", StringComparison.Ordinal) || low is "coreclr.dll" or "clr.dll" or "mscoree.dll"
                    or "gameassembly.dll" or "unityplayer.dll" or "libhl.dll" or "nw.dll" or "node.dll" or "libcef.dll"
                    or "v8.dll" or "jvm.dll" or "love.dll" || low.StartsWith("rgss", StringComparison.Ordinal))
                vm.Add(dll);
            else if (low.Contains("easyanticheat", StringComparison.Ordinal) || low.Contains("beclient", StringComparison.Ordinal)
                || low.Contains("eaanticheat", StringComparison.Ordinal) || low.Contains("denuvo", StringComparison.Ordinal))
                ac.Add(dll);
            else if (low.StartsWith("oo2core_", StringComparison.Ordinal) || low.Contains("zstd", StringComparison.Ordinal)
                || low.Contains("zlib", StringComparison.Ordinal) || low.Contains("lz4", StringComparison.Ordinal))
                comp.Add(dll);
        }
        return (gfx, vm, ac, comp);
    }

    static List<string> ReadExportNames(FileStream fs, PEHeaders headers, int maxExports)
    {
        var exports = new List<string>();
        var dir = headers.PEHeader?.ExportTableDirectory ?? default;
        if (dir.Size < 40 || !TryRvaToFileOffset(headers, (uint)dir.RelativeVirtualAddress, out long expOff))
            return exports;
        if (expOff + 40 > fs.Length) return exports;

        Span<byte> hdr = stackalloc byte[40];
        fs.Position = expOff;
        if (fs.Read(hdr) != 40) return exports;
        uint numNames = BinaryPrimitives.ReadUInt32LittleEndian(hdr[24..28]);
        uint namesRva = BinaryPrimitives.ReadUInt32LittleEndian(hdr[32..36]);
        if (numNames == 0 || !TryRvaToFileOffset(headers, namesRva, out long namesOff))
            return exports;

        int toRead = (int)Math.Min(numNames, (uint)maxExports);
        Span<byte> rvaBuf = stackalloc byte[4];
        for (int i = 0; i < toRead; i++)
        {
            long pos = namesOff + i * 4L;
            if (pos + 4 > fs.Length) break;
            fs.Position = pos;
            if (fs.Read(rvaBuf) != 4) break;
            uint sRva = BinaryPrimitives.ReadUInt32LittleEndian(rvaBuf);
            if (!TryRvaToFileOffset(headers, sRva, out long sOff)) continue;
            string name = ReadCStringAt(fs, sOff, 128);
            if (name.Length > 0) exports.Add(name);
        }
        return exports;
    }

    static string? ReadRedactedPdbFileName(PEReader pe)
    {
        try
        {
            foreach (var entry in pe.ReadDebugDirectory())
            {
                if (entry.Type == DebugDirectoryEntryType.CodeView)
                {
                    var cv = pe.ReadCodeViewDebugDirectoryData(entry);
                    if (!string.IsNullOrWhiteSpace(cv.Path))
                    {
                        // Strictly keep basename ONLY — never leak developer/build machine directories!
                        string clean = cv.Path.Replace('\\', '/');
                        int slash = clean.LastIndexOf('/');
                        string leaf = slash >= 0 ? clean[(slash + 1)..] : clean;
                        return leaf.Length <= 128 ? leaf : leaf[..128];
                    }
                }
            }
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or IOException) { }
        return null;
    }

    internal static string DemangleMsvcRtti(string mangled)
    {
        // MSVC encodes nested scopes right-to-left separated by '@': e.g., "Player@Game" -> "Game::Player"
        string[] parts = mangled.Split('@', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 1) return mangled;
        Array.Reverse(parts);
        return string.Join("::", parts);
    }

    internal static string DemangleItaniumRtti(string sym)
    {
        if (sym.Length <= 4) return sym;
        int pos = 4; // skip _ZTI / _ZTV
        var parts = new List<string>();
        bool nested = pos < sym.Length && sym[pos] == 'N';
        if (nested) pos++;
        while (pos < sym.Length && char.IsDigit(sym[pos]))
        {
            int len = 0;
            while (pos < sym.Length && char.IsDigit(sym[pos]))
            {
                len = len * 10 + (sym[pos] - '0');
                pos++;
                if (len > 256) return sym;
            }
            if (len <= 0 || pos + len > sym.Length) break;
            parts.Add(sym.Substring(pos, len));
            pos += len;
            if (!nested) break;
        }
        return parts.Count > 0 ? string.Join("::", parts) : sym;
    }

    static bool IsNoiseRttiClass(string cls) =>
        cls.StartsWith("std::", StringComparison.Ordinal)
        || cls.StartsWith("__", StringComparison.Ordinal)
        || cls.StartsWith("type_info", StringComparison.Ordinal)
        || cls.StartsWith("bad_", StringComparison.Ordinal)
        || cls.Contains("allocator", StringComparison.OrdinalIgnoreCase);

    static double ComputeSectionEntropy(FileStream fs, SectionHeader sh)
    {
        if (sh.SizeOfRawData <= 0 || sh.PointerToRawData <= 0 || (long)sh.PointerToRawData + sh.SizeOfRawData > fs.Length)
            return 0;
        int sampleLen = Math.Min(sh.SizeOfRawData, 262144);
        byte[] buf = new byte[sampleLen];
        fs.Position = sh.PointerToRawData;
        int read = ReadAll(fs, buf);
        if (read <= 0) return 0;
        Span<int> counts = stackalloc int[256];
        counts.Clear();
        for (int i = 0; i < read; i++) counts[buf[i]]++;
        double total = read;
        double ent = 0;
        for (int i = 0; i < 256; i++)
        {
            if (counts[i] == 0) continue;
            double p = counts[i] / total;
            ent -= p * Math.Log2(p);
        }
        return ent;
    }

    static bool TryRvaToFileOffset(PEHeaders headers, uint rva, out long fileOffset)
        => TryRvaToFileOffset(headers, rva, out fileOffset, out _);

    static bool TryRvaToFileOffset(PEHeaders headers, uint rva, out long fileOffset, out SectionHeader matchedSection)
    {
        foreach (var sh in headers.SectionHeaders)
        {
            ulong start = (uint)sh.VirtualAddress;
            ulong mappedSize = (uint)sh.VirtualSize > 0u ? (uint)sh.VirtualSize : (uint)sh.SizeOfRawData;
            if ((ulong)rva >= start && (ulong)rva - start < mappedSize)
            {
                ulong delta = (ulong)rva - start;
                if (delta < (uint)sh.SizeOfRawData && sh.PointerToRawData > 0)
                {
                    fileOffset = (long)(uint)sh.PointerToRawData + (long)delta;
                    matchedSection = sh;
                    return true;
                }
            }
        }
        fileOffset = 0;
        matchedSection = default;
        return false;
    }

    static string ReadCStringAt(FileStream fs, long offset, int maxLen)
    {
        if (offset < 0 || offset >= fs.Length) return "";
        int toRead = (int)Math.Min(maxLen, fs.Length - offset);
        byte[] buf = new byte[toRead];
        fs.Position = offset;
        int got = fs.Read(buf, 0, toRead);
        int end = Array.IndexOf(buf, (byte)0, 0, got);
        if (end < 0) end = got;
        return Encoding.ASCII.GetString(buf, 0, end);
    }

    static int ReadAll(Stream s, byte[] dst)
    {
        int total = 0;
        while (total < dst.Length)
        {
            int n = s.Read(dst, total, dst.Length - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    /// <summary>
    /// Generates an instruction-boundary-aligned, relocation-masked wildcard AOB signature (e.g., "48 8B 05 ?? ?? ?? ??")
    /// starting at <paramref name="targetRva"/> using Iced ConstantOffsets, expanding until unique across executable sections.
    /// </summary>
    public static WildcardAobResult GenerateWildcardAob(
        string pePath,
        ulong targetRva,
        int minBytes = 12,
        int maxBytes = 32,
        CancellationToken ct = default)
    {
        string moduleName = Path.GetFileName(pePath ?? "");
        minBytes = Math.Clamp(minBytes, 6, 32);
        maxBytes = Math.Clamp(maxBytes, minBytes, 48);

        if (string.IsNullOrWhiteSpace(pePath) || !File.Exists(pePath) || targetRva == 0 || targetRva > uint.MaxValue)
        {
            return new WildcardAobResult(false, moduleName, targetRva, "", 0, 0, false, null, null, [],
                "需要有效的 PE 模块路径与非零目标 RVA。");
        }

        try
        {
            var fi = new FileInfo(pePath);
            if (fi.Length <= 0 || fi.Length > MaxFullPeBytes)
            {
                return new WildcardAobResult(false, moduleName, targetRva, "", 0, 0, false, null, null, [],
                    $"目标模块超出 {MaxFullPeBytes / (1024 * 1024)} MiB 静态读取上限。");
            }

            byte[]? raw = TryReadBoundedPeBytes(pePath, MaxFullPeBytes);
            if (raw == null)
            {
                return new WildcardAobResult(false, moduleName, targetRva, "", 0, 0, false, null, null, [],
                    $"目标模块超出 {MaxFullPeBytes / (1024 * 1024)} MiB 静态读取上限或不可安全读取。");
            }
            using var ms = new MemoryStream(raw, writable: false);
            using var pe = new PEReader(ms);
            var headers = pe.PEHeaders;
            if (headers.PEHeader == null)
                return new WildcardAobResult(false, moduleName, targetRva, "", 0, 0, false, null, null, [], "非有效 PE 文件。");

            int bitness = headers.PEHeader.Magic == PEMagic.PE32Plus ? 64 : 32;
            ulong imageBase = headers.PEHeader.ImageBase;
            ulong imageEnd = imageBase + (uint)headers.PEHeader.SizeOfImage;

            if (!TryRvaToFileOffset(headers, (uint)targetRva, out long fileOff, out var targetSection) || fileOff < 0 || fileOff >= raw.Length)
            {
                return new WildcardAobResult(false, moduleName, targetRva, "", 0, 0, false, null, null, [],
                    $"目标 RVA 0x{targetRva:X} 不在任何有效 PE 区段内。");
            }
            if ((targetSection.SectionCharacteristics & SectionCharacteristics.MemExecute) == 0)
            {
                return new WildcardAobResult(false, moduleName, targetRva, "", 0, 0, false, null, null, [],
                    $"目标 RVA 0x{targetRva:X} 位于非可执行区段（{targetSection.Name}），已拒绝生成代码 AOB。");
            }
            long sectionRawEnd = Math.Min((long)raw.Length, (long)(uint)targetSection.PointerToRawData + (long)(uint)targetSection.SizeOfRawData);

            // Enclosing function bounds via x64 .pdata (if present)
            ulong? funcStart = null;
            ulong? funcEnd = null;
            if (bitness == 64)
            {
                var pdata = ReadPdataFunctions(raw, headers);
                if (pdata.Count > 0 && TryFindEnclosingFunction(pdata, (uint)targetRva, out uint fsRva, out uint feRva))
                {
                    funcStart = fsRva;
                    funcEnd = feRva;
                }
            }

            int avail = (int)Math.Min(maxBytes + 15, Math.Max(0, sectionRawEnd - fileOff));
            var reader = new ByteArrayCodeReader(raw, (int)fileOff, avail);
            var decoder = Iced.Intel.Decoder.Create(bitness, reader);
            decoder.IP = imageBase + targetRva;

            var formatter = new IntelFormatter();
            formatter.Options.HexPrefix = "0x";
            formatter.Options.HexSuffix = null;
            formatter.Options.UppercaseHex = true;
            var fmtOutput = new StringOutput();

            var patternBytes = new List<short>(maxBytes); // -1 = wildcard '??', 0..255 = exact byte
            var disasm = new List<string>();
            int matchCount = 0;
            bool isUnique = false;

            while (reader.CanReadByte && patternBytes.Count < maxBytes)
            {
                ct.ThrowIfCancellationRequested();
                int instrStartOffset = (int)fileOff + patternBytes.Count;
                decoder.Decode(out var instr);
                if (instr.IsInvalid || instr.Length <= 0 || instrStartOffset + instr.Length > sectionRawEnd)
                    break;
                if (patternBytes.Count + instr.Length > maxBytes && patternBytes.Count >= minBytes)
                    break;

                var co = decoder.GetConstantOffsets(instr);
                bool[] mask = new bool[instr.Length];

                // Mask RIP-relative displacements & 4/8-byte displacements (relocatable globals / struct offsets that shift across builds)
                if (co.HasDisplacement && (instr.IsIPRelativeMemoryOperand || co.DisplacementSize >= 4))
                    MarkRange(mask, co.DisplacementOffset, co.DisplacementSize);

                // Mask near/far branch targets (CALL/JMP/Jcc rel32)
                if (HasBranchOperand(instr))
                {
                    if (co.HasImmediate) MarkRange(mask, co.ImmediateOffset, co.ImmediateSize);
                    else if (instr.Length >= 5 && (raw[instrStartOffset] == 0xE8 || raw[instrStartOffset] == 0xE9))
                        MarkRange(mask, 1, 4);
                }
                else if (co.HasImmediate && (co.ImmediateSize == 8 || (co.ImmediateSize == 4 && LooksLikeImageAddress(instr, imageBase, imageEnd))))
                {
                    MarkRange(mask, co.ImmediateOffset, co.ImmediateSize);
                }

                for (int b = 0; b < instr.Length; b++)
                    patternBytes.Add(mask[b] ? (short)-1 : raw[instrStartOffset + b]);

                disasm.Add(FormatInstruction(formatter, fmtOutput, instr, imageBase, isHit: disasm.Count == 0));

                if (patternBytes.Count >= minBytes)
                {
                    matchCount = CountPatternMatchesInCodeSections(raw, headers, patternBytes, cap: 8, ct);
                    if (matchCount == 1)
                    {
                        isUnique = true;
                        break;
                    }
                }
            }

            if (patternBytes.Count == 0)
            {
                return new WildcardAobResult(false, moduleName, targetRva, "", 0, 0, false, funcStart, funcEnd, [],
                    "无法在目标 RVA 处反汇编有效指令。");
            }

            if (matchCount == 0)
                matchCount = CountPatternMatchesInCodeSections(raw, headers, patternBytes, cap: 8, ct);
            isUnique = matchCount == 1;

            string patternStr = string.Join(" ", patternBytes.Select(b => b < 0 ? "??" : b.ToString("X2")));
            string? note = isUnique
                ? "签名在全部可执行代码段内唯一匹配（1/1），已自动通配重定位位移与跳转目标。"
                : $"在 {patternBytes.Count} 字节上限内匹配 {matchCount}+ 处（非唯一），建议增大 max_bytes 或从相邻特征指令生成。";

            return new WildcardAobResult(true, moduleName, targetRva, patternStr, patternBytes.Count, matchCount, isUnique, funcStart, funcEnd, disasm, note);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidDataException or ArgumentException)
        {
            return new WildcardAobResult(false, moduleName, targetRva, "", 0, 0, false, null, null, [], $"生成通配 AOB 失败：{ex.Message}");
        }
    }

    static List<(uint BeginRva, uint EndRva)> ReadPdataFunctions(byte[] raw, PEHeaders headers)
    {
        var list = new List<(uint, uint)>();
        var dir = headers.PEHeader?.ExceptionTableDirectory ?? default;
        if (dir.Size < 12 || !TryRvaToFileOffset(headers, (uint)dir.RelativeVirtualAddress, out long off))
            return list;
        int avail = (int)Math.Min(dir.Size, Math.Max(0L, raw.Length - off));
        int count = Math.Min(avail / 12, 500_000);
        for (int i = 0; i < count; i++)
        {
            int p = (int)off + i * 12;
            uint begin = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(p, 4));
            uint end = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(p + 4, 4));
            if (begin > 0 && end > begin)
                list.Add((begin, end));
        }
        if (list.Count > 1)
            list.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return list;
    }

    static bool TryFindEnclosingFunction(List<(uint BeginRva, uint EndRva)> funcs, uint rva, out uint beginRva, out uint endRva)
    {
        int lo = 0, hi = funcs.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            var (b, e) = funcs[mid];
            if (rva < b) hi = mid - 1;
            else if (rva >= e) lo = mid + 1;
            else { beginRva = b; endRva = e; return true; }
        }
        beginRva = 0;
        endRva = 0;
        return false;
    }

    static List<ulong> FindDirectCallers(byte[] raw, PEHeaders headers, uint targetFuncRva, int maxCallers, CancellationToken ct)
    {
        var callers = new List<ulong>(maxCallers);
        foreach (var sh in headers.SectionHeaders)
        {
            if (callers.Count >= maxCallers) break;
            if ((sh.SectionCharacteristics & SectionCharacteristics.MemExecute) == 0) continue;
            if (sh.SizeOfRawData < 5 || sh.PointerToRawData <= 0 || (long)sh.PointerToRawData + sh.SizeOfRawData > raw.Length) continue;
            int len = sh.SizeOfRawData;

            uint secRva = (uint)sh.VirtualAddress;
            int start = sh.PointerToRawData;
            int end = start + len - 5;
            for (int p = start; p <= end && callers.Count < maxCallers; p++)
            {
                if ((p & 65535) == 0) ct.ThrowIfCancellationRequested();
                if (raw[p] != 0xE8) continue;
                int rel = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(p + 1, 4));
                uint callRva = secRva + (uint)(p - start);
                long dest = (long)callRva + 5L + rel;
                if (dest == targetFuncRva)
                    callers.Add(callRva);
            }
        }
        return callers;
    }

    static void MarkRange(bool[] mask, int offset, int size)
    {
        for (int i = offset; i < offset + size && i < mask.Length; i++)
            if (i >= 0) mask[i] = true;
    }

    static bool HasBranchOperand(in Instruction instr)
    {
        for (int i = 0; i < instr.OpCount; i++)
        {
            var k = instr.GetOpKind(i);
            if (k is OpKind.NearBranch16 or OpKind.NearBranch32 or OpKind.NearBranch64 or OpKind.FarBranch16 or OpKind.FarBranch32)
                return true;
        }
        return false;
    }

    static bool LooksLikeImageAddress(in Instruction instr, ulong imageBase, ulong imageEnd)
    {
        for (int i = 0; i < instr.OpCount; i++)
        {
            if (instr.GetOpKind(i) == OpKind.Immediate32)
            {
                ulong imm = instr.Immediate32;
                if (imm >= imageBase && imm < imageEnd) return true;
            }
        }
        return false;
    }

    static int CountPatternMatchesInCodeSections(byte[] raw, PEHeaders headers, List<short> pattern, int cap, CancellationToken ct)
    {
        int patLen = pattern.Count;
        int firstExactIdx = -1;
        byte firstExactByte = 0;
        for (int i = 0; i < patLen; i++)
        {
            if (pattern[i] >= 0) { firstExactIdx = i; firstExactByte = (byte)pattern[i]; break; }
        }
        if (firstExactIdx < 0) return cap;

        int matches = 0;
        foreach (var sh in headers.SectionHeaders)
        {
            if (matches >= cap) break;
            if ((sh.SectionCharacteristics & SectionCharacteristics.MemExecute) == 0) continue;
            if (sh.SizeOfRawData < patLen || sh.PointerToRawData <= 0 || (long)sh.PointerToRawData + sh.SizeOfRawData > raw.Length) continue;
            int len = sh.SizeOfRawData;

            int baseOff = sh.PointerToRawData;
            int maxPos = baseOff + len - patLen;
            for (int p = baseOff; p <= maxPos && matches < cap; p++)
            {
                if ((p & 65535) == 0) ct.ThrowIfCancellationRequested();
                if (raw[p + firstExactIdx] != firstExactByte) continue;
                bool ok = true;
                for (int k = 0; k < patLen; k++)
                {
                    short expect = pattern[k];
                    if (expect >= 0 && raw[p + k] != (byte)expect) { ok = false; break; }
                }
                if (ok) matches++;
            }
        }
        return matches;
    }

    internal sealed record AobMatchHit(ulong Rva, ulong? FunctionStartRva, ulong? FunctionEndRva);

    /// <summary>
    /// Parses a hex/wildcard AOB pattern (e.g., "48 8B 05 ?? ?? ?? ??") and finds matching code RVAs
    /// in executable sections of <paramref name="pePath"/> along with x64 .pdata enclosing function bounds.
    /// </summary>
    internal static IReadOnlyList<AobMatchHit> FindWildcardAobMatches(
        string pePath,
        string aobPattern,
        int maxMatches = 8,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(pePath) || !File.Exists(pePath) || string.IsNullOrWhiteSpace(aobPattern))
            return [];
        if (!TryParseWildcardAob(aobPattern, out var pattern))
            return [];
        maxMatches = Math.Clamp(maxMatches, 1, 16);

        try
        {
            var fi = new FileInfo(pePath);
            if (fi.Length <= 0 || fi.Length > MaxFullPeBytes) return [];
            byte[]? raw = TryReadBoundedPeBytes(pePath, MaxFullPeBytes);
            if (raw == null) return [];
            using var ms = new MemoryStream(raw, writable: false);
            using var pe = new PEReader(ms);
            var headers = pe.PEHeaders;
            if (headers.PEHeader == null) return [];

            int bitness = headers.PEHeader.Magic == PEMagic.PE32Plus ? 64 : 32;
            var pdata = bitness == 64 ? ReadPdataFunctions(raw, headers) : [];

            int patLen = pattern.Count;
            int firstExactIdx = -1;
            byte firstExactByte = 0;
            for (int i = 0; i < patLen; i++)
            {
                if (pattern[i] >= 0) { firstExactIdx = i; firstExactByte = (byte)pattern[i]; break; }
            }
            if (firstExactIdx < 0) return [];

            var results = new List<AobMatchHit>(maxMatches);
            foreach (var sh in headers.SectionHeaders)
            {
                if (results.Count >= maxMatches) break;
                if ((sh.SectionCharacteristics & SectionCharacteristics.MemExecute) == 0) continue;
                int len = sh.VirtualSize > 0 ? Math.Min(sh.SizeOfRawData, sh.VirtualSize) : sh.SizeOfRawData;
                if (len < patLen || sh.PointerToRawData <= 0 || (long)sh.PointerToRawData + len > raw.Length) continue;
                uint secRva = (uint)sh.VirtualAddress;
                if ((ulong)secRva + (ulong)(uint)len > uint.MaxValue) continue;

                int baseOff = sh.PointerToRawData;
                int maxPos = baseOff + len - patLen;
                for (int p = baseOff; p <= maxPos && results.Count < maxMatches; p++)
                {
                    if ((p & 65535) == 0) ct.ThrowIfCancellationRequested();
                    if (raw[p + firstExactIdx] != firstExactByte) continue;
                    bool ok = true;
                    for (int k = 0; k < patLen; k++)
                    {
                        short expect = pattern[k];
                        if (expect >= 0 && raw[p + k] != (byte)expect) { ok = false; break; }
                    }
                    if (!ok) continue;

                    uint hitRva = secRva + (uint)(p - baseOff);
                    ulong? fnStart = null, fnEnd = null;
                    if (pdata.Count > 0 && TryFindEnclosingFunction(pdata, hitRva, out uint fsRva, out uint feRva))
                    {
                        fnStart = fsRva;
                        fnEnd = feRva;
                    }
                    results.Add(new AobMatchHit(hitRva, fnStart, fnEnd));
                }
            }
            return results;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidDataException or ArgumentException)
        {
            return [];
        }
    }

    internal static bool TryParseWildcardAob(string text, out List<short> pattern)
    {
        pattern = [];
        if (string.IsNullOrWhiteSpace(text)) return false;
        var tokens = text.Split([' ', '\t', ',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 4 || tokens.Length > 64) return false;
        int exactCount = 0;
        foreach (string rawTok in tokens)
        {
            string tok = rawTok.Trim();
            if (tok is "?" or "??" or "*" or "**" or "x" or "xx" or "X" or "XX")
            {
                pattern.Add(-1);
            }
            else if (tok.Length == 2 && byte.TryParse(tok, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out byte b))
            {
                pattern.Add(b);
                exactCount++;
            }
            else
            {
                pattern.Clear();
                return false;
            }
        }
        return exactCount >= 3;
    }

    static byte[]? TryReadBoundedPeBytes(string path, long maxBytes)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long len = fs.Length;
            if (len <= 0 || len > maxBytes) return null;
            byte[] buf = new byte[(int)len];
            int total = 0;
            while (total < buf.Length)
            {
                int n = fs.Read(buf, total, buf.Length - total);
                if (n <= 0) break;
                total += n;
            }
            return total == buf.Length ? buf : buf[..total];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    static BinaryStructureSummary EmptySummary(string moduleName, string note) =>
        new(moduleName, "Unknown", 0, "Unknown", null, [], [], [], [], [], [], [], [], [], [], note);
}
