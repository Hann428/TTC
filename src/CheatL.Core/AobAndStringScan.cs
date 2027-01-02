using System.Globalization;
using System.Text;
using Iced.Intel;

namespace CheatL.Core;

public sealed record MemoryHexLine(ulong Address, string AddressHex, string HexBytes, string Ascii, bool IsTargetRow);

public sealed record MemoryDisasmLine(ulong Address, string AddressLabel, string BytesHex, string Instruction, bool IsTargetInstruction);

public sealed record MemoryContextSnapshot(
    ulong TargetAddress,
    string LocationLabel,
    bool Readable,
    string Summary,
    IReadOnlyList<MemoryHexLine> HexLines,
    IReadOnlyList<MemoryDisasmLine> DisasmLines);

/// <summary>
/// Read-only Hex Dump &amp; x64/x86 Disassembly inspector backed by Iced.Intel.
/// Never modifies target memory.
/// </summary>
public static class MemoryContextInspector
{
    public static MemoryContextSnapshot Inspect(
        IMemorySource memory,
        ulong targetAddress,
        int bytesBefore = 64,
        int bytesAfter = 192)
    {
        ArgumentNullException.ThrowIfNull(memory);
        if (!memory.IsAlive || targetAddress < 0x10000UL)
            return new(targetAddress, $"0x{targetAddress:X}", false, "目标进程未连接或地址无效。", [], []);

        string location = FormatLocation(memory, targetAddress);
        int clampedBefore = Math.Clamp(bytesBefore, 0, 512);
        int clampedAfter = Math.Clamp(bytesAfter, 32, 512);
        ulong alignedStart = targetAddress > (ulong)clampedBefore
            ? (targetAddress - (ulong)clampedBefore) & ~0xFUL
            : (targetAddress & ~0xFUL);
        int totalLen = Math.Clamp((int)(targetAddress - alignedStart) + clampedAfter, 32, 1024);
        totalLen = (totalLen + 15) & ~15;

        var buf = new byte[totalLen];
        ulong readStart = alignedStart;
        if (!memory.Read(readStart, buf, buf.Length))
        {
            // Fallback: read from targetAddress's aligned row forward (handles start-of-page targets cleanly)
            readStart = targetAddress & ~0xFUL;
            buf = new byte[Math.Min(128, totalLen)];
            if (!memory.Read(readStart, buf, buf.Length))
            {
                // Last fallback: 16 bytes directly at targetAddress
                readStart = targetAddress;
                buf = new byte[16];
                if (!memory.Read(readStart, buf, buf.Length))
                    return new(targetAddress, location, false, $"地址 {location} 当前不可读。", [], []);
            }
        }

        var hexLines = BuildHexLines(readStart, buf, targetAddress);
        var disasmLines = BuildDisasmLines(memory, readStart, buf, targetAddress);
        return new(
            targetAddress,
            location,
            true,
            $"已只读采样 {location} 周围 {buf.Length} 字节（{hexLines.Count} 行十六进制 · {disasmLines.Count} 条反汇编）。",
            hexLines,
            disasmLines);
    }

    static List<MemoryHexLine> BuildHexLines(ulong baseAddr, byte[] buf, ulong targetAddress)
    {
        var lines = new List<MemoryHexLine>((buf.Length + 15) / 16);
        var hexSb = new StringBuilder(48);
        var ascSb = new StringBuilder(16);

        for (int off = 0; off < buf.Length; off += 16)
        {
            int count = Math.Min(16, buf.Length - off);
            ulong rowAddr = baseAddr + (ulong)off;
            hexSb.Clear();
            ascSb.Clear();
            for (int i = 0; i < count; i++)
            {
                byte b = buf[off + i];
                if (i > 0) hexSb.Append(i == 8 ? "  " : " ");
                hexSb.Append(b.ToString("X2", CultureInfo.InvariantCulture));
                ascSb.Append(b is >= 0x20 and <= 0x7E ? (char)b : '.');
            }
            bool isTarget = targetAddress >= rowAddr && targetAddress < rowAddr + (ulong)count;
            lines.Add(new(rowAddr, $"0x{rowAddr:X}", hexSb.ToString(), ascSb.ToString(), isTarget));
        }
        return lines;
    }

    static List<MemoryDisasmLine> BuildDisasmLines(IMemorySource memory, ulong baseAddr, byte[] buf, ulong targetAddress)
    {
        int bitness = memory is NativeMemorySource nms
            ? (nms.IsWow64 ? 32 : 64)
            : (NativeStructureClusterer.DetectPointerSize(memory, targetAddress) == 4 ? 32 : 64);

        // Decode from targetAddress forward (up to 24 instructions) so target is guaranteed synchronized,
        // and optionally include a few decoded lines prior if targetOffset > 0.
        int targetOff = targetAddress >= baseAddr && targetAddress < baseAddr + (ulong)buf.Length
            ? (int)(targetAddress - baseAddr)
            : 0;
        int startOff = Math.Max(0, targetOff - 32);
        var result = new List<MemoryDisasmLine>(40);
        var formatter = new IntelFormatter();
        formatter.Options.HexPrefix = "0x";
        formatter.Options.HexSuffix = null;
        formatter.Options.SpaceAfterOperandSeparator = true;
        var output = new StringOutput();

        // First decode pre-window if startOff < targetOff, then re-sync cleanly at targetOff!
        if (startOff < targetOff)
        {
            var preSlice = buf.AsSpan(startOff, targetOff - startOff).ToArray();
            var preDec = Iced.Intel.Decoder.Create(bitness, new ByteArrayCodeReader(preSlice), baseAddr + (ulong)startOff);
            while (preDec.IP < targetAddress && result.Count < 12)
            {
                preDec.Decode(out var insn);
                if (insn.Length == 0) break;
                if (insn.IP + (ulong)insn.Length > targetAddress) break;
                int localOff = (int)(insn.IP - baseAddr);
                output.Reset();
                formatter.Format(insn, output);
                result.Add(new(
                    insn.IP,
                    FormatLocation(memory, insn.IP),
                    Convert.ToHexString(buf, localOff, insn.Length),
                    output.ToStringAndReset(),
                    IsTargetInstruction: false));
            }
        }

        int postLen = buf.Length - targetOff;
        if (postLen > 0)
        {
            var postSlice = buf.AsSpan(targetOff, postLen).ToArray();
            var postDec = Iced.Intel.Decoder.Create(bitness, new ByteArrayCodeReader(postSlice), baseAddr + (ulong)targetOff);
            int decoded = 0;
            while (decoded < 28 && postDec.IP < baseAddr + (ulong)buf.Length)
            {
                postDec.Decode(out var insn);
                if (insn.Length == 0) break;
                int localOff = (int)(insn.IP - baseAddr);
                if (localOff < 0 || localOff + insn.Length > buf.Length) break;
                output.Reset();
                formatter.Format(insn, output);
                result.Add(new(
                    insn.IP,
                    FormatLocation(memory, insn.IP),
                    Convert.ToHexString(buf, localOff, insn.Length),
                    output.ToStringAndReset(),
                    IsTargetInstruction: insn.IP == targetAddress));
                decoded++;
            }
        }
        return result;
    }

    public static string FormatLocation(IMemorySource memory, ulong address)
    {
        foreach (var mod in memory.Modules)
        {
            if (address >= mod.Address && address < mod.Address + (ulong)mod.Length)
                return $"{mod.Name}+0x{address - mod.Address:X}";
        }
        return $"0x{address:X}";
    }
}

public static class AobPattern
{
    public static bool TryParse(string text, out byte[] pattern, out byte[] mask, out string error)
    {
        pattern = [];
        mask = [];
        error = "";
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "请输入字节数组特征（如 48 8B ?? 08 90）。";
            return false;
        }
        var tokens = text.Split([' ', '\t', ',', ';', '-', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0 || tokens.Length > 256)
        {
            error = "字节数组长度需在 1 到 256 字节之间。";
            return false;
        }

        var patList = new List<byte>(tokens.Length);
        var maskList = new List<byte>(tokens.Length);
        int fixedCount = 0;

        foreach (string tok in tokens)
        {
            if (tok is "?" or "??" or "*" or "**" or "x" or "xx" or "X" or "XX")
            {
                patList.Add(0);
                maskList.Add(0);
                continue;
            }
            string s = tok.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? tok[2..] : tok;
            if (s.Length is < 1 or > 2 || !byte.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
            {
                error = $"无效字节「{tok}」（请输入两位十六进制或 ?? 通配符）。";
                return false;
            }
            patList.Add(b);
            maskList.Add(0xFF);
            fixedCount++;
        }

        if (fixedCount == 0)
        {
            error = "字节数组特征不能全为通配符。";
            return false;
        }
        pattern = patList.ToArray();
        mask = maskList.ToArray();
        return true;
    }

    public static IReadOnlyList<int> FindAll(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> pattern, ReadOnlySpan<byte> mask, int maxMatches)
    {
        var matches = new List<int>();
        int pLen = pattern.Length;
        if (pLen == 0 || haystack.Length < pLen || maxMatches <= 0) return matches;

        // Find first fixed byte for fast IndexOf skipping
        int anchorIdx = -1;
        byte anchorByte = 0;
        for (int i = 0; i < pLen; i++)
        {
            if (mask[i] != 0)
            {
                anchorIdx = i;
                anchorByte = pattern[i];
                break;
            }
        }
        if (anchorIdx < 0) return matches;

        int maxStart = haystack.Length - pLen;
        int pos = 0;
        while (pos <= maxStart && matches.Count < maxMatches)
        {
            int rel = haystack.Slice(pos + anchorIdx, maxStart - pos + 1).IndexOf(anchorByte);
            if (rel < 0) break;
            int start = pos + rel;

            bool ok = true;
            for (int j = 0; j < pLen; j++)
            {
                if (mask[j] != 0 && haystack[start + j] != pattern[j])
                {
                    ok = false;
                    break;
                }
            }
            if (ok) matches.Add(start);
            pos = start + 1;
        }
        return matches;
    }
}

public sealed partial class Scanner
{
    /// <summary>
    /// Scans process memory for an AOB wildcard byte pattern (e.g. "48 8B ?? 08 90")
    /// and publishes matched addresses into Page 2 candidate tracking.
    /// </summary>
    public async Task StartAobScanAsync(
        string patternText,
        IReadOnlyList<MemoryRegion>? scope = null,
        CancellationToken startCancellation = default)
    {
        if (!AobPattern.TryParse(patternText, out byte[] pattern, out byte[] mask, out string err))
            throw new FormatException(err);

        await StartPatternScanCoreAsync(
            pattern,
            mask,
            labelPrefix: "AOB 匹配",
            queryLabel: patternText.Trim(),
            caseInsensitiveAscii: false,
            utf16: false,
            scope,
            startCancellation);
    }

    /// <summary>
    /// Scans process memory for a UTF-8 or UTF-16LE text string and publishes matched addresses
    /// into Page 2 candidate tracking.
    /// </summary>
    public async Task StartStringScanAsync(
        string queryText,
        bool utf16 = false,
        bool ignoreCase = false,
        IReadOnlyList<MemoryRegion>? scope = null,
        CancellationToken startCancellation = default)
    {
        if (string.IsNullOrEmpty(queryText))
            throw new FormatException("请输入要查找的字符串内容。");

        byte[] raw = utf16 ? Encoding.Unicode.GetBytes(queryText) : Encoding.UTF8.GetBytes(queryText);
        if (raw.Length == 0 || raw.Length > 256)
            throw new FormatException("字符串字节长度需在 1 到 256 字节之间。");

        var mask = new byte[raw.Length];
        Array.Fill(mask, (byte)0xFF);
        await StartPatternScanCoreAsync(
            raw,
            mask,
            labelPrefix: utf16 ? "UTF-16 文本" : "UTF-8 文本",
            queryLabel: queryText,
            caseInsensitiveAscii: ignoreCase,
            utf16: utf16,
            scope,
            startCancellation);
    }

    async Task StartPatternScanCoreAsync(
        byte[] pattern,
        byte[] mask,
        string labelPrefix,
        string queryLabel,
        bool caseInsensitiveAscii,
        bool utf16,
        IReadOnlyList<MemoryRegion>? scope,
        CancellationToken startCancellation)
    {
        await lifecycle.WaitAsync(startCancellation);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            lock (gate) { RequireExactSearchReady(refine: false); }
            await StopScanWorkerOnlyAsync();
            startCancellation.ThrowIfCancellationRequested();

            var queryKind = labelPrefix.Contains("文本", StringComparison.Ordinal)
                ? (utf16 ? ExactQueryKind.Utf16String : ExactQueryKind.Utf8String)
                : ExactQueryKind.Aob;

            lock (gate)
            {
                ClearUnknownSnapshotLocked();
                exactUndoHistory.Clear();
                ClearUnconfirmedCandidates();
                exactDisplayedIds = [];
                exactHits = [];
                exactActualBits = [];
                exactKind = null;
                exactRawValue = queryLabel;
                exactQueryKind = queryKind;
                exactTruncated = false;
                exactSearching = true;
                exactComplete = false;
                exactOverflow = false;
                exactMatchCount = 0;
                exactVisited = 0;
                exactProgress = new(0, null, TimeSpan.Zero);
                running = true;
                discoveryOpen = false;
                status = $"正在扫描「{labelPrefix}」：{queryLabel}…";
            }

            StartWorker(token => RunPatternScanWorkerAsync(pattern, mask, labelPrefix, queryLabel, caseInsensitiveAscii, utf16, scope, token));
        }
        finally { lifecycle.Release(); }
    }

    async Task RunPatternScanWorkerAsync(
        byte[] pattern,
        byte[] mask,
        string labelPrefix,
        string queryLabel,
        bool caseInsensitiveAscii,
        bool utf16,
        IReadOnlyList<MemoryRegion>? scope,
        CancellationToken token)
    {
        const int MaxPatternResults = 8192;
        var started = clock.Elapsed;
        long scanned = 0;
        var hits = new List<(ulong Addr, ulong Block, int BlockLen, byte[] Sample)>();
        bool published = false;

        try
        {
            IEnumerable<MemoryRegion> rawRegions = scope
                ?? (memory is NativeMemorySource native ? native.ReadableRegionsForPatternScan() : memory.Regions());
            // Coalesce adjacent contiguous slices (e.g. 64 KiB slices) up to 2 MiB and carry seam overlap across adjacent chunks
            var filtered = rawRegions
                .Where(r => r.Length > 0 && r.Address >= 0x10000UL)
                .OrderBy(r => r.Address)
                .ToArray();
            var coalesced = new List<MemoryRegion>(filtered.Length);
            const int MaxPatternChunk = 2 * 1024 * 1024;
            foreach (var r in filtered)
            {
                if (coalesced.Count > 0)
                {
                    var prev = coalesced[^1];
                    if (prev.Address + (ulong)prev.Length == r.Address && (long)prev.Length + r.Length <= MaxPatternChunk)
                    {
                        coalesced[^1] = new MemoryRegion(prev.Address, prev.Length + r.Length);
                        continue;
                    }
                }
                coalesced.Add(r);
            }
            var regions = coalesced.Where(r => r.Length >= pattern.Length).ToArray();
            long totalBytes = regions.Sum(r => (long)r.Length);
            var buf = new byte[Math.Max(FastExactChunkSize, 256 * 1024)];
            byte[]? foldedPattern = caseInsensitiveAscii ? FoldAscii(pattern, utf16) : null;
            var seenHitAddrs = new HashSet<ulong>();
            long lastTick = Environment.TickCount64;
            int seamOverlap = Math.Max(0, pattern.Length - 1);
            byte[]? tailCarry = seamOverlap > 0 ? new byte[seamOverlap] : null;
            ulong prevChunkEnd = 0;
            int tailCarryLen = 0;

            foreach (var reg in regions)
            {
                token.ThrowIfCancellationRequested();
                if (!memory.IsAlive) throw new InvalidOperationException("游戏进程已退出。");
                if (hits.Count >= MaxPatternResults) break;

                // Scan cross-chunk seam if this region starts contiguously where the previous chunk ended
                if (tailCarryLen > 0 && prevChunkEnd == reg.Address && seamOverlap > 0)
                {
                    int headLen = Math.Min(seamOverlap, reg.Length);
                    var seamBuf = new byte[tailCarryLen + headLen];
                    Buffer.BlockCopy(tailCarry!, 0, seamBuf, 0, tailCarryLen);
                    if (memory.Read(reg.Address, seamBuf.AsSpan(tailCarryLen, headLen).ToArray() is var tmpHead ? tmpHead : [], headLen))
                    {
                        Buffer.BlockCopy(tmpHead, 0, seamBuf, tailCarryLen, headLen);
                        ulong seamStart = reg.Address - (ulong)tailCarryLen;
                        IReadOnlyList<int> seamFound = caseInsensitiveAscii
                            ? FindAsciiIgnoreCase(seamBuf, foldedPattern!, utf16, MaxPatternResults - hits.Count)
                            : AobPattern.FindAll(seamBuf, pattern, mask, MaxPatternResults - hits.Count);
                        foreach (int rel in seamFound)
                        {
                            ulong matchAddr = seamStart + (ulong)rel;
                            if (!seenHitAddrs.Add(matchAddr)) continue;
                            int sampleLen = Math.Min(Math.Max(pattern.Length, 16), seamBuf.Length - rel);
                            hits.Add((matchAddr, reg.Address, reg.Length, seamBuf.AsSpan(rel, sampleLen).ToArray()));
                            if (hits.Count >= MaxPatternResults) break;
                        }
                    }
                }
                tailCarryLen = 0;

                int step = buf.Length - seamOverlap;
                if (step <= 0) step = buf.Length;

                for (int off = 0; off < reg.Length && hits.Count < MaxPatternResults; off += step)
                {
                    token.ThrowIfCancellationRequested();
                    int readLen = Math.Min(buf.Length, reg.Length - off);
                    if (readLen < pattern.Length) break;
                    ulong chunkAddr = reg.Address + (ulong)off;
                    if (!memory.Read(chunkAddr, buf, readLen))
                    {
                        // Page-level fallback so one unreadable guard page does not drop a full 2 MiB chunk.
                        if (readLen <= 4096)
                        {
                            Interlocked.Increment(ref failures);
                            continue;
                        }
                        const int PageSize = 4096;
                        int pageOff = 0;
                        int runStart = -1;
                        int runLen = 0;
                        void FlushReadableRun()
                        {
                            if (runStart < 0 || runLen < pattern.Length || hits.Count >= MaxPatternResults)
                            {
                                runStart = -1;
                                runLen = 0;
                                return;
                            }
                            ulong runAddr = chunkAddr + (ulong)runStart;
                            var runSpan = buf.AsSpan(runStart, runLen);
                            IReadOnlyList<int> subFound = caseInsensitiveAscii
                                ? FindAsciiIgnoreCase(runSpan, foldedPattern!, utf16, MaxPatternResults - hits.Count)
                                : AobPattern.FindAll(runSpan, pattern, mask, MaxPatternResults - hits.Count);
                            foreach (int rel in subFound)
                            {
                                ulong matchAddr = runAddr + (ulong)rel;
                                if (!seenHitAddrs.Add(matchAddr)) continue;
                                int sampleLen = Math.Min(Math.Max(pattern.Length, 16), runLen - rel);
                                var sample = runSpan.Slice(rel, sampleLen).ToArray();
                                hits.Add((matchAddr, reg.Address, reg.Length, sample));
                                if (hits.Count >= MaxPatternResults) break;
                            }
                            runStart = -1;
                            runLen = 0;
                        }
                        var pageBuf = new byte[PageSize];
                        while (pageOff < readLen && hits.Count < MaxPatternResults)
                        {
                            token.ThrowIfCancellationRequested();
                            int remInPage = PageSize - (int)((chunkAddr + (ulong)pageOff) % (ulong)PageSize);
                            int pLen = Math.Min(remInPage, readLen - pageOff);
                            if (memory.Read(chunkAddr + (ulong)pageOff, pageBuf, pLen))
                            {
                                Buffer.BlockCopy(pageBuf, 0, buf, pageOff, pLen);
                                if (runStart < 0) runStart = pageOff;
                                runLen += pLen;
                                scanned += pLen;
                                Interlocked.Add(ref exactVisited, pLen);
                                Interlocked.Add(ref readBytes, pLen);
                            }
                            else
                            {
                                Interlocked.Increment(ref failures);
                                FlushReadableRun();
                            }
                            pageOff += pLen;
                        }
                        FlushReadableRun();
                        continue;
                    }

                    int newlyCounted = off == 0 ? readLen : Math.Min(step, readLen);
                    scanned += newlyCounted;
                    Interlocked.Add(ref exactVisited, newlyCounted);
                    Interlocked.Add(ref readBytes, readLen);

                    var span = buf.AsSpan(0, readLen);
                    IReadOnlyList<int> found = caseInsensitiveAscii
                        ? FindAsciiIgnoreCase(span, foldedPattern!, utf16, MaxPatternResults - hits.Count)
                        : AobPattern.FindAll(span, pattern, mask, MaxPatternResults - hits.Count);

                    foreach (int rel in found)
                    {
                        ulong matchAddr = chunkAddr + (ulong)rel;
                        if (!seenHitAddrs.Add(matchAddr)) continue;
                        int sampleLen = Math.Min(Math.Max(pattern.Length, 16), readLen - rel);
                        var sample = buf.AsSpan(rel, sampleLen).ToArray();
                        hits.Add((matchAddr, reg.Address, reg.Length, sample));
                        if (hits.Count >= MaxPatternResults) break;
                    }

                    if (seamOverlap > 0 && off + readLen == reg.Length)
                    {
                        int keep = Math.Min(seamOverlap, readLen);
                        Buffer.BlockCopy(buf, readLen - keep, tailCarry!, 0, keep);
                        tailCarryLen = keep;
                        prevChunkEnd = chunkAddr + (ulong)readLen;
                    }

                    long nowTick = Environment.TickCount64;
                    if (nowTick - lastTick >= 120)
                    {
                        lastTick = nowTick;
                        lock (gate)
                        {
                            exactProgress = new(scanned, totalBytes, clock.Elapsed - started);
                            exactMatchCount = hits.Count;
                            status = $"{labelPrefix}扫描中 · 已扫 {scanned / 1048576.0:F1} MiB · 命中 {hits.Count}";
                        }
                    }
                }
            }

            double now = clock.Elapsed.TotalSeconds;
            lock (gate)
            {
                if (!memory.IsAlive) return;
                var exactList = new List<ExactHit>(hits.Count);
                var bitsList = new List<ulong>(hits.Count);
                exactDisplayedIds = [];

                foreach (var (addr, block, blockLen, sample) in hits)
                {
                    var kind = sample.Length >= 4 ? NumberKind.Int32 : NumberKind.Byte;
                    int sz = Numbers.Size(kind);
                    var firstBytes = sample.AsSpan(0, sz).ToArray();
                    // Record exact bounded hit span (sz bytes, NOT full region length) so refine can never allocate 100+ MiB blocks.
                    exactList.Add(new(addr, addr, sz, kind, now));
                    bitsList.Add(PackSampleBits(firstBytes));

                    string id = Key(addr, kind);
                    if (candidates.ContainsKey(id))
                    {
                        exactDisplayedIds.Add(id);
                        continue;
                    }
                    if (candidates.Count >= options.MaxCandidates)
                        continue;

                    string loc = MemoryContextInspector.FormatLocation(memory, addr);
                    string preview = labelPrefix.Contains("文本", StringComparison.Ordinal)
                        ? FormatStringPreview(sample, utf16)
                        : Convert.ToHexString(sample, 0, Math.Min(sample.Length, 12));
                    var cand = new Candidate
                    {
                        Id = id,
                        Address = addr,
                        Kind = kind,
                        Name = $"{labelPrefix} · {loc}",
                        Evidence = $"{labelPrefix}「{queryLabel}」@ {loc} · 预览 {preview}"
                    };
                    Observe(cand, firstBytes, now);
                    candidates.Add(id, cand);
                    exactDisplayedIds.Add(id);
                }

                exactHits = exactList;
                exactActualBits = bitsList;
                exactMatchCount = hits.Count;
                exactTruncated = hits.Count >= MaxPatternResults;
                exactProgress = new(scanned, totalBytes, clock.Elapsed - started);
                exactComplete = true;
                exactSearching = false;
                published = true;
                status = exactTruncated
                    ? $"{labelPrefix}命中已达上限，仅显示前 {hits.Count:N0} 处（未覆盖全区，已扫 {scanned / 1048576.0:F1} MiB）；请缩小特征或重新查找。"
                    : $"{labelPrefix}扫描完成：命中 {hits.Count:N0} 处（已扫 {scanned / 1048576.0:F1} MiB）；选中可打开十六进制/反汇编预览或加入 TTC 表。";
            }

            var pref = TrackingPriority.ExactConfirmed;
            while (!token.IsCancellationRequested)
            {
                lock (gate) { if (!Track(clock.Elapsed.TotalSeconds, pref)) break; }
                pref = pref == TrackingPriority.ExactConfirmed ? TrackingPriority.ExactMatches : TrackingPriority.ExactConfirmed;
                await Task.Delay(250, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!published)
                lock (gate) { exactSearching = false; status = $"{labelPrefix}扫描已取消。"; }
        }
        catch (Exception ex)
        {
            if (!published)
                lock (gate) { exactSearching = false; status = $"{labelPrefix}扫描失败：" + ex.Message; }
        }
        finally
        {
            lock (gate)
            {
                running = false;
                exactSearching = false;
                bisectFrozenBytes.Clear();
                if (!memory.IsAlive || disposed)
                {
                    foreach (var c in candidates.Values) c.LockedBytes = null;
                    if (!memory.IsAlive) RetireExactSearch();
                }
            }
        }
    }

    static byte[] FoldAscii(byte[] input, bool utf16)
    {
        var copy = new byte[input.Length];
        if (utf16)
        {
            Buffer.BlockCopy(input, 0, copy, 0, input.Length);
            for (int i = 0; i + 1 < copy.Length; i += 2)
                if (copy[i + 1] == 0 && copy[i] is >= (byte)'A' and <= (byte)'Z')
                    copy[i] = (byte)(copy[i] + 32);
            return copy;
        }
        for (int i = 0; i < input.Length; i++)
            copy[i] = input[i] is >= (byte)'A' and <= (byte)'Z' ? (byte)(input[i] + 32) : input[i];
        return copy;
    }

    static List<int> FindAsciiIgnoreCase(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> foldedNeedle, bool utf16, int maxMatches)
    {
        var list = new List<int>();
        int nLen = foldedNeedle.Length;
        if (nLen == 0 || haystack.Length < nLen || maxMatches <= 0) return list;
        int maxStart = haystack.Length - nLen;
        if (utf16)
        {
            for (int i = 0; i <= maxStart && list.Count < maxMatches; i++)
            {
                bool ok = true;
                for (int j = 0; j + 1 < nLen; j += 2)
                {
                    byte lo = haystack[i + j];
                    byte hi = haystack[i + j + 1];
                    if (hi == 0 && lo is >= (byte)'A' and <= (byte)'Z') lo = (byte)(lo + 32);
                    if (lo != foldedNeedle[j] || hi != foldedNeedle[j + 1]) { ok = false; break; }
                }
                if (ok && (nLen & 1) != 0 && haystack[i + nLen - 1] != foldedNeedle[nLen - 1])
                    ok = false;
                if (ok) list.Add(i);
            }
            return list;
        }
        for (int i = 0; i <= maxStart && list.Count < maxMatches; i++)
        {
            bool ok = true;
            for (int j = 0; j < nLen; j++)
            {
                byte b = haystack[i + j];
                if (b is >= (byte)'A' and <= (byte)'Z') b = (byte)(b + 32);
                if (b != foldedNeedle[j]) { ok = false; break; }
            }
            if (ok) list.Add(i);
        }
        return list;
    }

    static string FormatStringPreview(byte[] sample, bool utf16)
    {
        try
        {
            string s = utf16 ? Encoding.Unicode.GetString(sample) : Encoding.UTF8.GetString(sample);
            var sb = new StringBuilder(Math.Min(s.Length, 24));
            foreach (char ch in s)
            {
                if (ch == '\0') break;
                sb.Append(char.IsControl(ch) ? '·' : ch);
                if (sb.Length >= 24) break;
            }
            return sb.ToString();
        }
        catch { return Convert.ToHexString(sample, 0, Math.Min(sample.Length, 8)); }
    }
}
