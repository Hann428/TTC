using System.Buffers.Binary;
using System.Globalization;

namespace CheatL.Core;

/// <summary>
/// A single matched slot inside a multi-value grouped struct scan hit.
/// </summary>
public sealed record GroupedScanSlot(
    int QueryIndex,
    string QueryText,
    ulong Address,
    int RelativeOffsetBytes,
    string RelativeOffset,
    NumberKind Kind,
    string Value);

/// <summary>
/// One contiguous memory cluster containing every requested attribute value within the target window.
/// </summary>
public sealed record GroupedScanMatch(
    ulong BaseAddress,
    int SpanBytes,
    bool UniformWidth,
    IReadOnlyList<GroupedScanSlot> Slots,
    IReadOnlyList<ulong>? MirrorBaseAddresses = null,
    ulong PrimaryVftableRva = 0,
    int VftableDeltaBytes = 0,
    string PrimaryModuleName = "",
    int TwinOffsetBytes = 0,
    int FixedPointFactor = 1);

public sealed record ExactScanHit(
    ulong Address,
    NumberKind Kind,
    string Value);

public sealed record ExactScanResult(
    string QueryValue,
    long ScannedBytes,
    bool Truncated,
    IReadOnlyList<ExactScanHit> Hits,
    string Summary);

/// <summary>
/// Result of a bounded read-only multi-value grouped scan (similar to Cheat Engine Grouped Scan).
/// </summary>
public sealed record GroupedScanResult(
    IReadOnlyList<string> QueryValues,
    int WindowBytes,
    long ScannedBytes,
    IReadOnlyList<GroupedScanMatch> Matches,
    string Summary,
    bool PrunedToDominant = false,
    IReadOnlyList<GroupedScanMatch>? OverflowFallbackMatches = null);

/// <summary>
/// Bounded read-only multi-value grouped scanner for locating unknown native character/item structs
/// (including packed 2-byte Int16/UInt16 RPG/SLG structs and 4-byte Int32/Float32 structs) in a single pass.
/// Never writes target memory.
/// </summary>
public static class NativeGroupedScanner
{
    public const int MinValues = 2;
    public const int MaxValues = 8;
    public const int MinWindowBytes = 16;
    public const int MaxWindowBytes = 1024;
    const int ChunkSize = 2 * 1024 * 1024;
    const long DefaultMaxScanBytes = 4096L * 1024 * 1024;
    static readonly TimeSpan DefaultScanTimeBudget = TimeSpan.FromSeconds(12);

    static IReadOnlyList<MemoryRegion> ResolveScanRegions(IMemorySource memory, IReadOnlyList<MemoryRegion>? scope) =>
        scope ?? (memory is NativeMemorySource native ? native.FastPrivateAndGameImageWritableRegions(ChunkSize) : memory.Regions().ToArray());

    readonly record struct QueryTerm(int Index, string Text, double Numeric, IReadOnlyList<(NumberKind Kind, byte[] Bytes)> Encodings);

    public static IReadOnlyList<string> ParseQueryTokens(string rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput)) return [];
        return rawInput
            .Split([',', '，', ';', '；', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();
    }

    /// <summary>
    /// Searches readable memory regions for compact clusters containing all specified values within <paramref name="windowBytes"/>.
    /// Zero target memory writes.
    /// </summary>
    public static GroupedScanResult Scan(
        IMemorySource memory,
        string rawValues,
        int windowBytes = 256,
        NumberKind? forcedKind = null,
        int maxMatches = 32,
        long maxScanBytes = DefaultMaxScanBytes,
        IReadOnlyList<MemoryRegion>? scope = null,
        CancellationToken cancellation = default,
        bool pruneDominantNoise = false)
    {
        ArgumentNullException.ThrowIfNull(memory);
        if (!memory.IsAlive)
            throw new InvalidOperationException("游戏进程已退出，无法执行多值联合查找。");

        var tokens = ParseQueryTokens(rawValues);
        if (tokens.Count is < MinValues or > MaxValues)
            throw new FormatException($"请输入 {MinValues}～{MaxValues} 个以逗号或空格分隔的数值（例如 817,185,255,645）。");

        windowBytes = Math.Clamp(windowBytes, MinWindowBytes, MaxWindowBytes);
        maxMatches = Math.Clamp(maxMatches, 1, 128);

        var terms = BuildTerms(tokens, forcedKind);
        // Choose the most selective anchor term first (largest non-zero magnitude, fewest encodings).
        int anchorPos = SelectAnchorIndex(terms);
        var anchor = terms[anchorPos];
        var others = terms.Where((_, i) => i != anchorPos).ToArray();

        var matches = new List<GroupedScanMatch>();
        var seenBases = new HashSet<ulong>();
        var buffer = new byte[ChunkSize + MaxWindowBytes * 2];
        long scannedBytes = 0;
        int modernCap = Math.Max(maxMatches * 64, 4096);
        int packedCap = Math.Max(maxMatches * 8, 512);
        int modernCount = 0;
        int packedCount = 0;
        var deadline = System.Diagnostics.Stopwatch.StartNew();

        var regions = ResolveScanRegions(memory, scope);
        foreach (var region in regions)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!memory.IsAlive || scannedBytes >= maxScanBytes || modernCount >= modernCap || deadline.Elapsed >= DefaultScanTimeBudget)
                break;

            ulong cursor = region.Address;
            int remaining = region.Length;
            int overlap = windowBytes;

            while (remaining > 0 && scannedBytes < maxScanBytes && modernCount < modernCap && deadline.Elapsed < DefaultScanTimeBudget)
            {
                cancellation.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(ChunkSize, Math.Min(remaining, maxScanBytes - scannedBytes));
                if (toRead < 2) break;

                if (memory.Read(cursor, buffer, toRead))
                {
                    scannedBytes += toRead;
                    ScanChunk(buffer.AsSpan(0, toRead), cursor, anchor, others, windowBytes, matches, seenBases,
                        ref modernCount, modernCap, ref packedCount, packedCap, cancellation);
                }

                if (toRead >= remaining) break;
                int advance = Math.Max(toRead - overlap, 4);
                cursor += (ulong)advance;
                remaining -= advance;
            }
        }

        // Fallback for HUD-floored Float32 resources (e.g. HUD/UI Int32 displays "623 1453 570" while the real
        // simulation struct stores fractional Float32 "623.8158, 1453.4651, 570.0"). Run whenever exact-anchor scan
        // found zero Float32 clusters so Int32 UI copies or Int16 noise never starve real Float32 simulation structs.
        bool hasUniformFloat32Cluster = matches.Any(m => m.UniformWidth && m.Slots.All(s => s.Kind == NumberKind.Float32));
        int flooredFloatCount = 0;
        if (!hasUniformFloat32Cluster && (forcedKind is null or NumberKind.Float32)
            && !anchor.Text.Contains('.') && anchor.Numeric >= 1 && anchor.Numeric < 16_777_215
            && deadline.Elapsed < DefaultScanTimeBudget)
        {
            scannedBytes = 0;
            uint loBits = BitConverter.SingleToUInt32Bits((float)anchor.Numeric);
            uint hiBits = BitConverter.SingleToUInt32Bits((float)(anchor.Numeric + 1.0));
            foreach (var region in regions)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!memory.IsAlive || scannedBytes >= maxScanBytes || flooredFloatCount >= modernCap || deadline.Elapsed >= DefaultScanTimeBudget)
                    break;
                ulong cursor = region.Address;
                int remaining = region.Length;
                int overlap = windowBytes;
                while (remaining > 0 && scannedBytes < maxScanBytes && flooredFloatCount < modernCap && deadline.Elapsed < DefaultScanTimeBudget)
                {
                    cancellation.ThrowIfCancellationRequested();
                    int toRead = (int)Math.Min(ChunkSize, Math.Min(remaining, maxScanBytes - scannedBytes));
                    if (toRead < 4) break;
                    if (memory.Read(cursor, buffer, toRead))
                    {
                        scannedBytes += toRead;
                        ScanChunkFlooredFloat32(buffer.AsSpan(0, toRead), cursor, anchor, loBits, hiBits, others,
                            windowBytes, matches, seenBases, ref flooredFloatCount, modernCap, cancellation);
                    }
                    if (toRead >= remaining) break;
                    int advance = Math.Max(toRead - overlap, 4);
                    cursor += (ulong)advance;
                    remaining -= advance;
                }
            }
        }

        // Fallback for non-standard fixed-point integer HUD scaling (e.g. Paradox Clausewitz x1000 milli-units
        // or RTS/SLG x100 centi-units / x10 deci-units, where HUD "500" is stored as Int32/Int64 500000 or 500370).
        // Runs ONLY when exact unscaled AND floored-Float32 scans both yielded 0 hits (zero cost on normal games).
        int fixedPointCount = 0;
        if (matches.Count == 0 && (forcedKind is null or NumberKind.Int32 or NumberKind.Int64)
            && terms.All(t => t.Numeric >= 0) && anchor.Numeric >= 1
            && deadline.Elapsed < DefaultScanTimeBudget)
        {
            ReadOnlySpan<int> factors = [100, 1000, 10];
            // Phase A: Exact fixed-point multiples (SIMD IndexOf, zero range drift) across all factors first.
            foreach (int factor in factors)
            {
                if (deadline.Elapsed >= DefaultScanTimeBudget) break;
                if (factor >= 100 && terms.Length < 3 && anchor.Numeric < 10) continue;
                if (!TryBuildFixedPointSpecs(terms, anchorPos, factor, forcedKind, out var anchorSpec, out var otherSpecs, out var kinds))
                    continue;
                long passBytes = 0;
                foreach (var region in regions)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!memory.IsAlive || passBytes >= maxScanBytes || fixedPointCount >= modernCap || deadline.Elapsed >= DefaultScanTimeBudget)
                        break;
                    ulong cursor = region.Address;
                    int remaining = region.Length;
                    int overlap = windowBytes;
                    while (remaining > 0 && passBytes < maxScanBytes && fixedPointCount < modernCap && deadline.Elapsed < DefaultScanTimeBudget)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        int toRead = (int)Math.Min(ChunkSize, Math.Min(remaining, maxScanBytes - passBytes));
                        if (toRead < 4) break;
                        if (memory.Read(cursor, buffer, toRead))
                        {
                            passBytes += toRead;
                            ScanChunkFixedPointExact(buffer.AsSpan(0, toRead), cursor, anchorSpec, otherSpecs, kinds, factor,
                                windowBytes, matches, seenBases, ref fixedPointCount, modernCap, cancellation);
                        }
                        if (toRead >= remaining) break;
                        int advance = Math.Max(toRead - overlap, 4);
                        cursor += (ulong)advance;
                        remaining -= advance;
                    }
                }
                if (passBytes > scannedBytes) scannedBytes = passBytes;
                if (matches.Count > 0) break;
            }

            // Phase B: HUD-floored fixed-point [lo, hi) (e.g. 500.37 shown as 500 -> raw 500370) if no exact hit.
            if (matches.Count == 0 && (terms.Length >= 3 || anchor.Numeric >= 50)
                && deadline.Elapsed < DefaultScanTimeBudget)
            {
                foreach (int factor in factors)
                {
                    if (deadline.Elapsed >= DefaultScanTimeBudget) break;
                    if (!TryBuildFixedPointSpecs(terms, anchorPos, factor, forcedKind, out var anchorSpec, out var otherSpecs, out var kinds))
                        continue;
                    long passBytes = 0;
                    foreach (var region in regions)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (!memory.IsAlive || passBytes >= maxScanBytes || fixedPointCount >= modernCap || deadline.Elapsed >= DefaultScanTimeBudget)
                            break;
                        ulong cursor = region.Address;
                        int remaining = region.Length;
                        int overlap = windowBytes;
                        while (remaining > 0 && passBytes < maxScanBytes && fixedPointCount < modernCap && deadline.Elapsed < DefaultScanTimeBudget)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            int toRead = (int)Math.Min(ChunkSize, Math.Min(remaining, maxScanBytes - passBytes));
                            if (toRead < 4) break;
                            if (memory.Read(cursor, buffer, toRead))
                            {
                                passBytes += toRead;
                                ScanChunkFixedPointFloored(buffer.AsSpan(0, toRead), cursor, anchorSpec, otherSpecs, kinds, factor,
                                    windowBytes, matches, seenBases, ref fixedPointCount, modernCap, cancellation);
                            }
                            if (toRead >= remaining) break;
                            int advance = Math.Max(toRead - overlap, 4);
                            cursor += (ulong)advance;
                            remaining -= advance;
                        }
                    }
                    if (passBytes > scannedBytes) scannedBytes = passBytes;
                    if (matches.Count > 0) break;
                }
            }
        }

        bool hitScanCap = modernCount >= modernCap || flooredFloatCount >= modernCap || fixedPointCount >= modernCap || deadline.Elapsed >= DefaultScanTimeBudget;
        var allRanked = FoldAndRankMatches(memory, matches, maxMatches);
        var (ranked, pruned, overflow) = pruneDominantNoise
            ? ApplyDominancePruning(allRanked)
            : (allRanked, false, (IReadOnlyList<GroupedScanMatch>?)null);

        int mirroredCount = ranked.Count(m => m.MirrorBaseAddresses is { Count: > 0 });
        int fpFactor = ranked.Length > 0 ? ranked[0].FixedPointFactor : 1;
        string scaleNote = fpFactor > 1 ? $"，自动识别 ×{fpFactor} 定点存储并已按画面单位换算" : "";
        string mirrorNote = mirroredCount > 0 ? $"，自动合并多缓冲镜像 {mirroredCount} 组" : "";
        string pruneNote = pruned && overflow is { Count: > 0 } ? $"，已自动过滤 {overflow.Count} 组低置信噪声" : "";
        string capNote = hitScanCap ? "，命中上限已截断" : "";
        string summary = ranked.Length > 0
            ? (ranked.Length == 1
                ? $"多值联合查找精准锁定唯一结构体（扫描 {scannedBytes / 1048576.0:F1} MiB，窗口 ≤{windowBytes}B{scaleNote}{mirrorNote}{pruneNote}{capNote}，零写入）。"
                : $"多值联合查找命中 {ranked.Length} 组结构体簇（扫描 {scannedBytes / 1048576.0:F1} MiB，窗口 ≤{windowBytes}B{scaleNote}{mirrorNote}{pruneNote}{capNote}，零写入）。")
            : $"多值联合查找未在 {windowBytes}B 窗口内找到同时包含全部 {tokens.Count} 项的簇（已扫 {scannedBytes / 1048576.0:F1} MiB）；可放宽窗口或减少个别可能被缩放的数值再试。";

        return new GroupedScanResult(tokens, windowBytes, scannedBytes, ranked, summary, pruned, overflow);
    }

    /// <summary>
    /// Re-evaluates previously matched clusters against updated screen values (e.g. after spending a resource).
    /// Reads only each prior cluster's local memory window (&lt; 1 ms) and zero memory writes.
    /// </summary>
    public static GroupedScanResult NarrowMatches(
        IMemorySource memory,
        IReadOnlyList<GroupedScanMatch> previousMatches,
        string rawNewValues,
        int windowBytes = 256,
        NumberKind? forcedKind = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(previousMatches);
        if (!memory.IsAlive)
            throw new InvalidOperationException("游戏进程已退出，无法执行多值二次筛选。");

        var tokens = ParseQueryTokens(rawNewValues);
        if (tokens.Count is < MinValues or > MaxValues)
            throw new FormatException($"请输入 {MinValues}～{MaxValues} 个以逗号或空格分隔的新数值。");

        if (previousMatches.Count == 0)
            return new GroupedScanResult(tokens, windowBytes, 0, [], "当前没有待复筛的候选簇，请先执行一次多值查找。");

        windowBytes = Math.Clamp(windowBytes, MinWindowBytes, MaxWindowBytes);
        var terms = BuildTerms(tokens, forcedKind);
        int anchorPos = SelectAnchorIndex(terms);
        var anchor = terms[anchorPos];
        var others = terms.Where((_, i) => i != anchorPos).ToArray();

        var narrowed = new List<GroupedScanMatch>();
        var seenBases = new HashSet<ulong>();
        long scannedBytes = 0;

        foreach (var prev in previousMatches)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!memory.IsAlive) break;

            // Fast path: check exact prior slot addresses in order when counts match.
            int prevFactor = Math.Max(1, prev.FixedPointFactor);
            if (prev.Slots.Count == terms.Length)
            {
                bool allExact = true;
                var updatedSlots = new GroupedScanSlot[prev.Slots.Count];
                for (int i = 0; i < prev.Slots.Count; i++)
                {
                    var slot = prev.Slots[i];
                    if (prevFactor > 1)
                    {
                        int w = Numbers.Size(slot.Kind);
                        var buf = new byte[w];
                        if (!memory.Read(slot.Address, buf, w))
                        {
                            allExact = false;
                            break;
                        }
                        scannedBytes += w;
                        if (!MatchesFixedPointSlotBytes(buf, slot.Kind, terms[i], prevFactor))
                        {
                            allExact = false;
                            break;
                        }
                        updatedSlots[i] = slot with { QueryText = terms[i].Text, Value = Numbers.Format(buf, slot.Kind) };
                    }
                    else
                    {
                        var enc = terms[i].Encodings.FirstOrDefault(e => e.Kind == slot.Kind);
                        if (enc.Bytes == null)
                        {
                            allExact = false;
                            break;
                        }
                        var buf = new byte[enc.Bytes.Length];
                        if (!memory.Read(slot.Address, buf, buf.Length))
                        {
                            allExact = false;
                            break;
                        }
                        scannedBytes += buf.Length;
                        if (!MatchesSlotBytes(buf, slot.Kind, enc.Bytes, terms[i]))
                        {
                            allExact = false;
                            break;
                        }
                        updatedSlots[i] = slot with { QueryText = terms[i].Text, Value = Numbers.Format(buf, slot.Kind) };
                    }
                }
                if (allExact && seenBases.Add(prev.BaseAddress))
                {
                    var liveMirrors = FilterLiveMirrors(memory, prev.MirrorBaseAddresses, updatedSlots, terms, ref scannedBytes);
                    narrowed.Add(prev with { Slots = updatedSlots, MirrorBaseAddresses = liveMirrors });
                    continue;
                }
            }

            // Fallback: re-match within the prior cluster's local +/- 64B neighborhood (handles swapped order/changed duplicates/zero-slot shifts).
            ulong pad = 64;
            ulong winStart = prev.BaseAddress > pad ? prev.BaseAddress - pad : prev.BaseAddress;
            int readLen = Math.Clamp(prev.SpanBytes + 128 + windowBytes / 2, 64, 2048);
            var chunk = new byte[readLen];
            if (!memory.Read(winStart, chunk, readLen)) continue;
            scannedBytes += readLen;
            int mCount = 0, pCount = 0;
            var localHits = new List<GroupedScanMatch>(4);
            if (prevFactor > 1 && TryBuildFixedPointSpecs(terms, anchorPos, prevFactor, forcedKind, out var fpAnchor, out var fpOthers, out var fpKinds))
            {
                ScanChunkFixedPointFloored(chunk, winStart, fpAnchor, fpOthers, fpKinds, prevFactor, windowBytes,
                    localHits, seenBases, ref mCount, Math.Max(previousMatches.Count * 2, 8), cancellation);
            }
            else
            {
                ScanChunk(chunk, winStart, anchor, others, windowBytes, localHits, seenBases,
                    ref mCount, Math.Max(previousMatches.Count * 2, 8), ref pCount, Math.Max(previousMatches.Count * 2, 8), cancellation);
            }
            foreach (var hit in localHits)
            {
                if (prev.MirrorBaseAddresses is { Count: > 0 } prevMirrors)
                {
                    long baseDelta = unchecked((long)(hit.BaseAddress - prev.BaseAddress));
                    var shifted = prevMirrors.Select(mb => unchecked((ulong)((long)mb + baseDelta))).ToArray();
                    var liveMirrors = FilterLiveMirrors(memory, shifted, hit.Slots.ToArray(), terms, ref scannedBytes);
                    narrowed.Add(hit with
                    {
                        MirrorBaseAddresses = liveMirrors,
                        PrimaryVftableRva = prev.PrimaryVftableRva,
                        VftableDeltaBytes = prev.VftableDeltaBytes + (int)baseDelta,
                        PrimaryModuleName = prev.PrimaryModuleName
                    });
                }
                else
                {
                    narrowed.Add(hit);
                }
            }
        }

        var ranked = FoldAndRankMatches(memory, narrowed, Math.Max(narrowed.Count, 1));

        string summary = ranked.Length > 0
            ? $"多值复筛剩余 {ranked.Length} 组匹配结构体（原 {previousMatches.Count} 组，仅复读 {scannedBytes} B，零写入）。"
            : $"原 {previousMatches.Count} 组候选簇均未匹配新值（{string.Join(", ", tokens)}）；可点「重新定位」做全量新扫。";

        return new GroupedScanResult(tokens, windowBytes, scannedBytes, ranked, summary);
    }

    static bool MatchesSlotBytes(ReadOnlySpan<byte> slice, NumberKind kind, byte[] exactBytes, QueryTerm term)
    {
        if (slice.SequenceEqual(exactBytes)) return true;
        if (term.Text.Contains('.')) return false;
        if (kind == NumberKind.Float32 && slice.Length == 4)
        {
            float fv = BinaryPrimitives.ReadSingleLittleEndian(slice);
            if (!float.IsFinite(fv)) return false;
            double n = term.Numeric;
            return n >= 0 ? (fv >= n && fv < n + 1.0) : (fv <= n && fv > n - 1.0);
        }
        if (kind == NumberKind.Float64 && slice.Length == 8)
        {
            double dv = BinaryPrimitives.ReadDoubleLittleEndian(slice);
            if (!double.IsFinite(dv)) return false;
            double n = term.Numeric;
            return n >= 0 ? (dv >= n && dv < n + 1.0) : (dv <= n && dv > n - 1.0);
        }
        return false;
    }

    static IReadOnlyList<ulong>? FilterLiveMirrors(
        IMemorySource memory,
        IReadOnlyList<ulong>? priorMirrors,
        GroupedScanSlot[] updatedSlots,
        QueryTerm[] terms,
        ref long scannedBytes)
    {
        if (priorMirrors is not { Count: > 0 } || updatedSlots.Length == 0) return null;
        var kept = new List<ulong>(priorMirrors.Count);
        var buf = new byte[8];
        foreach (ulong mb in priorMirrors)
        {
            bool readable = true;
            for (int i = 0; i < updatedSlots.Length; i++)
            {
                int w = Numbers.Size(updatedSlots[i].Kind);
                if (!memory.Read(mb + (ulong)updatedSlots[i].RelativeOffsetBytes, buf, w))
                {
                    readable = false;
                    break;
                }
                scannedBytes += w;
                if (updatedSlots[i].Kind == NumberKind.Float32 && !float.IsFinite(BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(0, 4))))
                {
                    readable = false;
                    break;
                }
            }
            if (readable) kept.Add(mb);
        }
        return kept.Count > 0 ? kept : null;
    }

    const int MaxMirrorLinks = 15;

    static (GroupedScanMatch[] Kept, bool Pruned, IReadOnlyList<GroupedScanMatch>? Overflow) ApplyDominancePruning(GroupedScanMatch[] ranked)
    {
        if (ranked.Length <= 1) return (ranked, false, null);
        var top = ranked[0];
        int topMirrors = top.MirrorBaseAddresses?.Count ?? 0;
        bool topHasVft = top.PrimaryVftableRva != 0;
        if (topMirrors >= 2 && topHasVft)
        {
            var peers = new List<GroupedScanMatch>(4);
            var tail = new List<GroupedScanMatch>(ranked.Length);
            foreach (var m in ranked)
            {
                if ((m.MirrorBaseAddresses?.Count ?? 0) >= 2 && m.PrimaryVftableRva != 0)
                    peers.Add(m);
                else
                    tail.Add(m);
            }
            if (peers.Count > 0 && tail.Count > 0)
                return (peers.ToArray(), true, tail);
        }
        return (ranked, false, null);
    }

    static GroupedScanMatch[] FoldAndRankMatches(IMemorySource memory, IReadOnlyList<GroupedScanMatch> rawMatches, int maxMatches)
    {
        if (rawMatches.Count == 0) return [];
        // Stage 1: O(N) parallel-arena mirror folding BEFORE vftable probing so high hit counts never starve
        // multi-buffer simulation clusters behind early static/template matches.
        var baseOrdered = rawMatches
            .OrderByDescending(m => m.UniformWidth)
            .ThenByDescending(m => IsModernScalarCluster(m))
            .ThenBy(m => m.SpanBytes)
            .ThenBy(m => m.BaseAddress)
            .ToArray();
        var foldedArenas = FoldParallelArenaMirrors(memory, baseOrdered, baseOrdered.Length);

        // Stage 2: Probe real C++ vftable headers, prioritizing multi-buffer simulation clusters first.
        var probePriority = foldedArenas
            .OrderByDescending(m => m.UniformWidth)
            .ThenByDescending(m => IsModernScalarCluster(m))
            .ThenByDescending(m => m.MirrorBaseAddresses is { Count: > 0 })
            .ThenBy(m => m.SpanBytes)
            .ThenBy(m => m.BaseAddress)
            .ToArray();
        var (hostScores, primaryVftables, vftMeta) = ProbeVftableHosts(memory, probePriority);

        // Stage 3: Fold co-located intra-entity different-vftable component twins (e.g. authoritative ResourceBag
        // + synchronized EconomyStats sub-component inside the same entity across identical parallel arenas),
        // while strictly preserving same-vftable sibling entities (AI players / unit arrays) as separate matches.
        var foldedTwins = FoldCoLocatedComponentTwins(foldedArenas, primaryVftables, hostScores);

        return foldedTwins
            .OrderByDescending(m => m.UniformWidth)
            .ThenByDescending(m => IsModernScalarCluster(m))
            .ThenByDescending(m => m.MirrorBaseAddresses?.Count ?? 0)
            .ThenByDescending(m => hostScores.GetValueOrDefault(m.BaseAddress, 0) > 0)
            .ThenByDescending(m => m.MirrorBaseAddresses is { Count: > 0 } ? 0 : hostScores.GetValueOrDefault(m.BaseAddress, 0))
            .ThenBy(m => m.SpanBytes)
            .ThenBy(m => m.BaseAddress)
            .Take(maxMatches)
            .Select(m => vftMeta.TryGetValue(m.BaseAddress, out var meta)
                ? m with { PrimaryModuleName = meta.ModuleName, PrimaryVftableRva = meta.VftRva, VftableDeltaBytes = meta.DeltaBytes }
                : m)
            .ToArray();
    }

    static bool HasSameSlotLayoutAndValues(GroupedScanMatch a, GroupedScanMatch b)
    {
        if (a.SpanBytes != b.SpanBytes || a.Slots.Count != b.Slots.Count) return false;
        for (int s = 0; s < a.Slots.Count; s++)
        {
            if (b.Slots[s].RelativeOffsetBytes != a.Slots[s].RelativeOffsetBytes
                || b.Slots[s].Kind != a.Slots[s].Kind
                || !string.Equals(b.Slots[s].Value, a.Slots[s].Value, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    /// <summary>
    /// O(N)-bucketed folding of double/triple/quadruple-buffered parallel simulation arena mirrors (same 64 KiB
    /// page offset across distinct >=1 MiB arenas, identical slot layout/values, and >=84% identical 64B header).
    /// Zero memory writes.
    /// </summary>
    internal static GroupedScanMatch[] FoldParallelArenaMirrors(IMemorySource memory, IReadOnlyList<GroupedScanMatch> ordered, int maxMatches)
    {
        if (ordered.Count <= 1) return ordered.Take(maxMatches).ToArray();
        var buckets = new Dictionary<(ulong PageOff, int Span, int Count), List<int>>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            var m = ordered[i];
            var key = (m.BaseAddress & 0xFFFFUL, m.SpanBytes, m.Slots.Count);
            if (!buckets.TryGetValue(key, out var list))
            {
                list = new List<int>(4);
                buckets[key] = list;
            }
            list.Add(i);
        }

        var consumed = new bool[ordered.Count];
        var result = new List<GroupedScanMatch>(Math.Min(ordered.Count, maxMatches));
        const int HeaderLead = 0x180;
        const int HeaderTail = 0x80;
        const int HeaderSpan = HeaderLead + HeaderTail;
        var bufA = new byte[HeaderSpan];
        var bufB = new byte[HeaderSpan];

        for (int i = 0; i < ordered.Count && result.Count < maxMatches; i++)
        {
            if (consumed[i]) continue;
            var primary = ordered[i];
            var key = (primary.BaseAddress & 0xFFFFUL, primary.SpanBytes, primary.Slots.Count);
            var bucket = buckets[key];
            if (bucket.Count <= 1)
            {
                result.Add(primary);
                continue;
            }

            List<ulong>? mirrors = primary.MirrorBaseAddresses is { Count: > 0 } existing ? [.. existing] : null;
            bool hasHeaderA = primary.BaseAddress >= (ulong)HeaderLead && memory.Read(primary.BaseAddress - (ulong)HeaderLead, bufA, HeaderSpan);

            for (int k = 0; k < bucket.Count; k++)
            {
                int j = bucket[k];
                if (j <= i || consumed[j]) continue;
                var other = ordered[j];
                if (other.BaseAddress == primary.BaseAddress) { consumed[j] = true; continue; }
                ulong diff = other.BaseAddress > primary.BaseAddress
                    ? other.BaseAddress - primary.BaseAddress
                    : primary.BaseAddress - other.BaseAddress;
                // Distinct >=1 MiB parallel arena with identical 64 KiB page offset (e.g. triple-buffered simulation rings)
                if (diff < 0x100000UL || (diff & 0xFFFFUL) != 0) continue;
                if (!HasSameSlotLayoutAndValues(primary, other)) continue;

                if (hasHeaderA && other.BaseAddress >= (ulong)HeaderLead && memory.Read(other.BaseAddress - (ulong)HeaderLead, bufB, HeaderSpan))
                {
                    int sameBytes = 0;
                    int zeroMismatch = 0;
                    int nonZeroBeforeSame = 0;
                    int nonZeroBeforeDiff = 0;
                    for (int b = 0; b < HeaderSpan; b++)
                    {
                        byte a = bufA[b], c = bufB[b];
                        if (a == c)
                        {
                            sameBytes++;
                            if (b < HeaderLead && a != 0) nonZeroBeforeSame++;
                        }
                        else
                        {
                            if (a == 0 || c == 0) zeroMismatch++;
                            if (b < HeaderLead) nonZeroBeforeDiff++;
                        }
                    }
                    // Reject coincidental page-offset collisions (e.g. unowned static/template table vs real vftable host):
                    // require >=88% 512B neighborhood match, bounded zero/non-zero structure drift, and if any non-zero
                    // header bytes differ before BaseAddress, require shared non-zero header bytes to outnumber mismatches.
                    if (sameBytes < 450 || zeroMismatch > 32) continue;
                    if (nonZeroBeforeDiff > 0 && nonZeroBeforeSame <= nonZeroBeforeDiff) continue;
                }

                consumed[j] = true;
                mirrors ??= new List<ulong>(4);
                if (mirrors.Count < MaxMirrorLinks && !mirrors.Contains(other.BaseAddress))
                    mirrors.Add(other.BaseAddress);
                if (other.MirrorBaseAddresses is { Count: > 0 } extra)
                {
                    foreach (ulong m in extra)
                        if (mirrors.Count < MaxMirrorLinks && m != primary.BaseAddress && !mirrors.Contains(m))
                            mirrors.Add(m);
                }
            }

            result.Add(mirrors is { Count: > 0 } ? primary with { MirrorBaseAddresses = mirrors } : primary);
        }

        return result.ToArray();
    }

    /// <summary>
    /// Folds co-located intra-entity sub-components inside the same parallel-buffered simulation ring when
    /// they sit within 0x20..0x800 bytes, share identical layout/values and identical parallel-arena mirror strides,
    /// and are owned by STRICTLY DIFFERENT C++ vftables (positive protection: sibling AI/enemy instances share the
    /// same vftable and are never folded together). Scanning in BaseAddress ASC order prevents cross-entity pairing
    /// even in tightly packed entity arrays.
    /// </summary>
    internal static GroupedScanMatch[] FoldCoLocatedComponentTwins(
        IReadOnlyList<GroupedScanMatch> matches,
        IReadOnlyDictionary<ulong, ulong> primaryVftables,
        Dictionary<ulong, int> hostScores)
    {
        if (matches.Count <= 1 || primaryVftables.Count < 2) return matches.ToArray();
        var byAddr = matches.OrderBy(m => m.BaseAddress).ToArray();
        var deltas = new long[byAddr.Length][];
        for (int i = 0; i < byAddr.Length; i++)
        {
            if (byAddr[i].MirrorBaseAddresses is { Count: > 0 } ms)
            {
                var arr = new long[ms.Count];
                for (int k = 0; k < ms.Count; k++)
                    arr[k] = unchecked((long)(ms[k] - byAddr[i].BaseAddress));
                Array.Sort(arr);
                deltas[i] = arr;
            }
        }

        var consumed = new bool[byAddr.Length];
        var result = new List<GroupedScanMatch>(byAddr.Length);
        for (int i = 0; i < byAddr.Length; i++)
        {
            if (consumed[i]) continue;
            var primary = byAddr[i];
            if (deltas[i] is not { Length: > 0 } deltasA
                || !primaryVftables.TryGetValue(primary.BaseAddress, out ulong vftA)
                || vftA == 0)
            {
                result.Add(primary);
                continue;
            }

            int bestTwin = -1;
            ulong minOff = (ulong)Math.Max(0x20, primary.SpanBytes);
            for (int j = i + 1; j < byAddr.Length; j++)
            {
                if (consumed[j]) continue;
                var other = byAddr[j];
                ulong diff = other.BaseAddress - primary.BaseAddress;
                if (diff > 0x800UL) break; // sorted by BaseAddress ASC
                if (diff < minOff) continue;
                if (deltas[j] is not { } deltasB || deltasB.Length != deltasA.Length) continue;
                if (!deltasA.AsSpan().SequenceEqual(deltasB)) continue;
                if (!HasSameSlotLayoutAndValues(primary, other)) continue;
                if (!primaryVftables.TryGetValue(other.BaseAddress, out ulong vftB) || vftB == 0) continue;
                if (vftB == vftA) continue; // Same C++ class -> distinct sibling entity (e.g. AI player), NEVER fold!
                bestTwin = j;
                break; // Closest forward different-vftable twin inside the same entity
            }

            if (bestTwin < 0)
            {
                result.Add(primary);
                continue;
            }

            consumed[bestTwin] = true;
            var twin = byAddr[bestTwin];
            var mergedMirrors = new List<ulong>((primary.MirrorBaseAddresses?.Count ?? 0) + (twin.MirrorBaseAddresses?.Count ?? 0) + 1);
            if (primary.MirrorBaseAddresses != null) mergedMirrors.AddRange(primary.MirrorBaseAddresses);
            if (mergedMirrors.Count < MaxMirrorLinks && twin.BaseAddress != primary.BaseAddress && !mergedMirrors.Contains(twin.BaseAddress))
                mergedMirrors.Add(twin.BaseAddress);
            if (twin.MirrorBaseAddresses != null)
            {
                foreach (ulong m in twin.MirrorBaseAddresses)
                    if (mergedMirrors.Count < MaxMirrorLinks && m != primary.BaseAddress && !mergedMirrors.Contains(m))
                        mergedMirrors.Add(m);
            }
            int mergedScore = Math.Max(hostScores.GetValueOrDefault(primary.BaseAddress, 0), hostScores.GetValueOrDefault(twin.BaseAddress, 0));
            if (mergedScore > 0) hostScores[primary.BaseAddress] = mergedScore;
            int twinOffset = checked((int)(twin.BaseAddress - primary.BaseAddress));
            result.Add(primary with { MirrorBaseAddresses = mergedMirrors, TwinOffsetBytes = twinOffset });
        }

        return result.ToArray();
    }

    static void ScanChunkFlooredFloat32(
        ReadOnlySpan<byte> chunk,
        ulong chunkBase,
        QueryTerm anchor,
        uint loBits,
        uint hiBits,
        QueryTerm[] others,
        int windowBytes,
        List<GroupedScanMatch> output,
        HashSet<ulong> seenBases,
        ref int modernCount,
        int modernCap,
        CancellationToken cancellation)
    {
        int alignRem = (int)((4 - (int)(chunkBase % 4UL)) % 4);
        for (int off = alignRem; off <= chunk.Length - 4; off += 4)
        {
            if ((off & 4095) == 0) cancellation.ThrowIfCancellationRequested();
            uint bits = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Slice(off, 4));
            if (bits < loBits || bits >= hiBits) continue;
            if (TryMatchWindow(chunk, chunkBase, off, anchor, NumberKind.Float32, others, windowBytes, out var match)
                && seenBases.Add(match.BaseAddress))
            {
                if (modernCount >= modernCap) return;
                modernCount++;
                output.Add(match);
                if (modernCount >= modernCap) return;
            }
        }
    }

    static bool IsModernScalarCluster(GroupedScanMatch match) =>
        match.Slots.Count > 0 && match.Slots.All(s => s.Kind is NumberKind.Float32 or NumberKind.Int32 or NumberKind.Float64 or NumberKind.Int64);

    /// <summary>
    /// Pure read-only heuristic: checks up to 0x400 bytes before each cluster base for aligned 8-byte pointers
    /// landing inside a loaded non-system game module (e.g. MSVC/C++ vftables of the owning host object).
    /// Returns total vftable hit count, nearest owning primary vftable address, and module-relative RVA/delta metadata.
    /// </summary>
    internal static (Dictionary<ulong, int> Scores, Dictionary<ulong, ulong> PrimaryVftables, Dictionary<ulong, (string ModuleName, ulong VftRva, int DeltaBytes)> VftMeta)
        ProbeVftableHosts(IMemorySource memory, IReadOnlyList<GroupedScanMatch> matches)
    {
        var scores = new Dictionary<ulong, int>();
        var primaryVfts = new Dictionary<ulong, ulong>();
        var vftMeta = new Dictionary<ulong, (string ModuleName, ulong VftRva, int DeltaBytes)>();
        if (matches.Count == 0 || !memory.IsAlive) return (scores, primaryVfts, vftMeta);

        var gameRanges = new List<(ulong Start, ulong End, string ModuleName)>();
        foreach (var m in memory.Modules)
        {
            if (m.Address == 0 || m.Length <= 0) continue;
            string name = Path.GetFileNameWithoutExtension(m.Name);
            if (IsCommonOsModuleName(name)) continue;
            gameRanges.Add((m.Address, m.Address + (ulong)m.Length, Path.GetFileName(m.Name)));
        }
        if (gameRanges.Count == 0) return (scores, primaryVfts, vftMeta);

        const int HeaderBytes = 0x400;
        var buf = new byte[HeaderBytes];
        var vftSlotBuf = new byte[8];
        var vftCache = new Dictionary<ulong, bool>(512);
        int probed = 0;
        int FindGameModuleIndex(ulong p)
        {
            for (int r = 0; r < gameRanges.Count; r++)
                if (p >= gameRanges[r].Start && p < gameRanges[r].End)
                    return r;
            return -1;
        }
        bool LooksLikeRealVftable(ulong ptr)
        {
            if (vftCache.TryGetValue(ptr, out bool cached)) return cached;
            bool ok;
            // On a real live process, dereferencing a true C++ vftable (.rdata) yields a virtual function pointer
            // inside the module (.text), whereas dereferencing a thread-stack return address yields x64 opcodes.
            if (memory.Read(ptr, vftSlotBuf, 8))
            {
                ulong fn0 = BinaryPrimitives.ReadUInt64LittleEndian(vftSlotBuf);
                ok = fn0 >= 0x10000UL && FindGameModuleIndex(fn0) >= 0;
            }
            else
            {
                // Synthetic test memory without mapped module image falls back to range membership.
                ok = true;
            }
            if (vftCache.Count < 2048) vftCache[ptr] = ok;
            return ok;
        }
        foreach (var match in matches)
        {
            if (probed >= 512) break;
            if (scores.ContainsKey(match.BaseAddress) || match.BaseAddress < (ulong)HeaderBytes + 0x10000UL)
                continue;
            probed++;
            ulong probeStart = (match.BaseAddress - (ulong)HeaderBytes) & ~7UL;
            if (!memory.Read(probeStart, buf, HeaderBytes)) continue;

            int vftHits = 0;
            ulong nearestVft = 0;
            int nearestModIdx = -1;
            int nearestDelta = 0;
            // Scan backwards from immediately before BaseAddress so nearestVft identifies the tightest owning C++ sub-component.
            for (int off = HeaderBytes - 8; off >= 0; off -= 8)
            {
                ulong ptr = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off, 8));
                if ((ptr & 7UL) != 0 || ptr < 0x10000UL) continue;
                int modIdx = FindGameModuleIndex(ptr);
                if (modIdx >= 0 && LooksLikeRealVftable(ptr))
                {
                    if (nearestVft == 0)
                    {
                        nearestVft = ptr;
                        nearestModIdx = modIdx;
                        nearestDelta = checked((int)(match.BaseAddress - (probeStart + (ulong)off)));
                    }
                    vftHits++;
                }
            }
            if (vftHits > 0)
            {
                scores[match.BaseAddress] = Math.Min(vftHits, 16);
                primaryVfts[match.BaseAddress] = nearestVft;
                if (nearestModIdx >= 0)
                {
                    var range = gameRanges[nearestModIdx];
                    vftMeta[match.BaseAddress] = (range.ModuleName, nearestVft - range.Start, nearestDelta);
                }
            }
        }
        return (scores, primaryVfts, vftMeta);
    }

    /// <summary>
    /// Pure read-only expansion of sibling scalar slots inside and immediately adjacent to an already-located
    /// grouped struct cluster (e.g. surfacing zero-initialized resources like Stone sitting inside the same 28B vector).
    /// Prioritizes interior offsets first, then mirror-verified outer neighbors. Returned slots inherit all mirrors.
    /// </summary>
    public static IReadOnlyList<GroupedScanSlot> ExpandClusterNeighbors(
        IMemorySource memory,
        GroupedScanMatch cluster,
        int leadBytes = 16,
        int tailBytes = 32,
        int maxExtraSlots = 12)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(cluster);
        if (!memory.IsAlive || cluster.Slots.Count == 0 || maxExtraSlots <= 0) return [];

        NumberKind kind = cluster.Slots[0].Kind;
        int width = Numbers.Size(kind);
        if (width is not (2 or 4 or 8)) return [];

        var existingOffsets = new HashSet<int>(cluster.Slots.Select(s => s.RelativeOffsetBytes));
        int minRel = Math.Min(0, -Math.Max(0, leadBytes));
        minRel = (minRel / width) * width;
        int maxRel = Math.Max(cluster.SpanBytes, width) + Math.Max(0, tailBytes);
        maxRel = ((maxRel + width - 1) / width) * width;

        // Read primary window once; also probe first mirror if present to verify outer neighbors belong to the mirrored struct.
        ulong readStart = minRel < 0 && cluster.BaseAddress >= (ulong)(-minRel)
            ? cluster.BaseAddress - (ulong)(-minRel)
            : cluster.BaseAddress;
        int actualMinRel = unchecked((int)((long)readStart - (long)cluster.BaseAddress));
        int readLen = maxRel - actualMinRel;
        if (readLen <= 0 || readLen > 1024) return [];
        var primaryBuf = new byte[readLen];
        if (!memory.Read(readStart, primaryBuf, readLen)) return [];

        byte[]? mirrorBuf = null;
        if (cluster.MirrorBaseAddresses is { Count: > 0 } mirrors)
        {
            ulong mBase = mirrors[0];
            ulong mStart = actualMinRel < 0 && mBase >= (ulong)(-actualMinRel)
                ? mBase - (ulong)(-actualMinRel)
                : mBase;
            if (unchecked((int)((long)mStart - (long)mBase)) == actualMinRel)
            {
                var mb = new byte[readLen];
                if (memory.Read(mStart, mb, readLen))
                    mirrorBuf = mb;
            }
        }

        var interior = new List<GroupedScanSlot>();
        var exterior = new List<GroupedScanSlot>();
        int nextQueryIndex = cluster.Slots.Count;

        for (int rel = actualMinRel; rel <= maxRel - width; rel += width)
        {
            if (existingOffsets.Contains(rel)) continue;
            int bufOff = rel - actualMinRel;
            if (bufOff < 0 || bufOff + width > primaryBuf.Length) continue;
            var slice = primaryBuf.AsSpan(bufOff, width);
            if (!IsSaneNeighborScalar(slice, kind, cluster.FixedPointFactor)) continue;

            bool isInterior = rel >= 0 && rel < cluster.SpanBytes;
            if (!isInterior)
            {
                // Outer neighbor must be strictly positive (skip -1 sentinels & trailing 0 padding) and mirror-verified.
                if (Numbers.Decode(slice, kind) <= 0) continue;
                if (mirrorBuf != null && !slice.SequenceEqual(mirrorBuf.AsSpan(bufOff, width))) continue;
            }

            ulong slotAddr = unchecked((ulong)((long)cluster.BaseAddress + rel));
            string relText = rel >= 0 ? $"+0x{rel:X2}" : $"-0x{-rel:X2}";
            string valText = Numbers.Format(slice, kind);
            var slot = new GroupedScanSlot(nextQueryIndex++, valText, slotAddr, rel, relText, kind, valText);
            if (isInterior) interior.Add(slot);
            else exterior.Add(slot);
        }

        return interior.Concat(exterior).Take(maxExtraSlots).ToArray();
    }

    static bool IsSaneNeighborScalar(ReadOnlySpan<byte> slice, NumberKind kind, int fixedPointFactor = 1)
    {
        if (kind == NumberKind.Float32 && slice.Length == 4)
        {
            uint raw = BinaryPrimitives.ReadUInt32LittleEndian(slice);
            if (raw == 0) return true;
            float f = BinaryPrimitives.ReadSingleLittleEndian(slice);
            if (!float.IsFinite(f)) return false;
            float af = Math.Abs(f);
            // Reject subnormals / tiny pointer-bit noise (< 1e-4) and absurdly huge non-gameplay floats (> 1e8).
            return af >= 1e-4f && af <= 1e8f;
        }
        if (kind == NumberKind.Float64 && slice.Length == 8)
        {
            ulong raw = BinaryPrimitives.ReadUInt64LittleEndian(slice);
            if (raw == 0) return true;
            double d = BinaryPrimitives.ReadDoubleLittleEndian(slice);
            if (!double.IsFinite(d)) return false;
            double ad = Math.Abs(d);
            return ad >= 1e-4 && ad <= 1e9;
        }
        if (kind == NumberKind.Int32 && slice.Length == 4)
        {
            int v = BinaryPrimitives.ReadInt32LittleEndian(slice);
            return fixedPointFactor > 1
                ? v is >= -1_000_000_000 and <= int.MaxValue
                : v is >= -1_000_000 and <= 100_000_000;
        }
        if (kind == NumberKind.Int64 && slice.Length == 8)
        {
            long v = BinaryPrimitives.ReadInt64LittleEndian(slice);
            return v is >= -1_000_000_000_000L and <= 1_000_000_000_000L;
        }
        if (kind == NumberKind.Int16 && slice.Length == 2)
        {
            short v = BinaryPrimitives.ReadInt16LittleEndian(slice);
            return v is >= -30_000 and <= 30_000;
        }
        if (kind == NumberKind.UInt16 && slice.Length == 2)
        {
            ushort v = BinaryPrimitives.ReadUInt16LittleEndian(slice);
            return v <= 60_000;
        }
        return false;
    }

    /// <summary>
    /// Fast pure read-only structural re-location via a previously verified module-relative C++ vftable RVA +
    /// intra-object offset fingerprint (e.g. auto-recovering player resources on a new match or restart with zero
    /// user re-typing). Automatically folds parallel arenas and co-located component twins. Never writes memory.
    /// </summary>
    public static GroupedScanResult ScanByVftableFingerprint(
        IMemorySource memory,
        string moduleName,
        ulong vftRva,
        int vftDeltaBytes,
        int spanBytes,
        NumberKind kind,
        IReadOnlyList<int> slotOffsets,
        int minMirrors = 0,
        int twinOffsetBytes = 0,
        int maxMatches = 16,
        long maxScanBytes = DefaultMaxScanBytes,
        IReadOnlyList<MemoryRegion>? scope = null,
        CancellationToken cancellation = default,
        int fixedPointFactor = 1)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(slotOffsets);
        if (!memory.IsAlive || vftRva == 0 || vftDeltaBytes <= 0 || vftDeltaBytes > 0x400 || slotOffsets.Count == 0)
            return new([], spanBytes, 0, [], "结构指纹参数无效，已跳过自动复现。");

        var mod = memory.Modules.FirstOrDefault(m =>
            string.Equals(Path.GetFileName(m.Name), moduleName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetFileNameWithoutExtension(m.Name), Path.GetFileNameWithoutExtension(moduleName), StringComparison.OrdinalIgnoreCase));
        if (mod is null || mod.Address == 0 || vftRva >= (ulong)mod.Length)
            return new([], spanBytes, 0, [], "未找到匹配的模块基址，结构指纹未命中。");

        ulong targetVft = mod.Address + vftRva;
        var needle = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(needle, targetVft);
        int width = Numbers.Size(kind);
        int maxSlotEnd = slotOffsets.Max() + width;
        if (maxSlotEnd <= 0 || maxSlotEnd > 1024)
            return new([], spanBytes, 0, [], "结构指纹槽位越界，已跳过。");

        var rawMatches = new List<GroupedScanMatch>(64);
        var seenBases = new HashSet<ulong>();
        var buffer = new byte[ChunkSize + 0x800];
        var slotBuf = new byte[maxSlotEnd];
        var twinBuf = twinOffsetBytes is >= 0x20 and <= 0x800 ? new byte[maxSlotEnd] : null;
        long scannedBytes = 0;
        var deadline = System.Diagnostics.Stopwatch.StartNew();

        var regions = ResolveScanRegions(memory, scope);
        foreach (var region in regions)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!memory.IsAlive || scannedBytes >= maxScanBytes || rawMatches.Count >= 4096 || deadline.Elapsed >= DefaultScanTimeBudget)
                break;
            ulong cursor = region.Address;
            int remaining = region.Length;
            while (remaining > 0 && scannedBytes < maxScanBytes && rawMatches.Count < 4096 && deadline.Elapsed < DefaultScanTimeBudget)
            {
                cancellation.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(ChunkSize, Math.Min(remaining, maxScanBytes - scannedBytes));
                if (toRead < 8) break;
                if (memory.Read(cursor, buffer, toRead))
                {
                    scannedBytes += toRead;
                    var span = buffer.AsSpan(0, toRead);
                    int alignRem = (int)((8 - (int)(cursor % 8UL)) % 8);
                    int pos = 0;
                    while (pos <= span.Length - 8)
                    {
                        int rel = span.Slice(pos).IndexOf(needle);
                        if (rel < 0) break;
                        int off = pos + rel;
                        pos = off + 1;
                        if ((off % 8) != alignRem) continue;
                        ulong vftAddr = cursor + (ulong)off;
                        ulong baseAddr = vftAddr + (ulong)vftDeltaBytes;
                        if (!seenBases.Add(baseAddr)) continue;
                        if (!memory.Read(baseAddr, slotBuf, maxSlotEnd)) continue;

                        bool allSane = true;
                        int bigPositive = 0;
                        var slots = new GroupedScanSlot[slotOffsets.Count];
                        int cleanFpFactor = fixedPointFactor is 10 or 100 or 1000 ? fixedPointFactor : 1;
                        for (int s = 0; s < slotOffsets.Count; s++)
                        {
                            int sOff = slotOffsets[s];
                            if (sOff < 0 || sOff + width > slotBuf.Length) { allSane = false; break; }
                            var sl = slotBuf.AsSpan(sOff, width);
                            if (!IsSaneNeighborScalar(sl, kind, cleanFpFactor)) { allSane = false; break; }
                            double d = Numbers.Decode(sl, kind) / cleanFpFactor;
                            if (d >= 2.0) bigPositive++;
                            string val = Numbers.Format(sl, kind);
                            slots[s] = new GroupedScanSlot(s, val, baseAddr + (ulong)sOff, sOff, $"+0x{sOff:X2}", kind, val);
                        }
                        if (!allSane || bigPositive < Math.Min(2, slotOffsets.Count)) continue;

                        if (twinBuf != null)
                        {
                            ulong twinBase = baseAddr + (ulong)twinOffsetBytes;
                            if (!memory.Read(twinBase, twinBuf, maxSlotEnd)) continue;
                            bool twinSame = true;
                            for (int s = 0; s < slotOffsets.Count; s++)
                            {
                                int sOff = slotOffsets[s];
                                if (!slotBuf.AsSpan(sOff, width).SequenceEqual(twinBuf.AsSpan(sOff, width)))
                                {
                                    twinSame = false;
                                    break;
                                }
                            }
                            if (!twinSame) continue;
                            rawMatches.Add(new GroupedScanMatch(baseAddr, Math.Max(spanBytes, maxSlotEnd), true, slots, FixedPointFactor: cleanFpFactor));
                            if (seenBases.Add(twinBase))
                            {
                                var twinSlots = slots.Select(sl => sl with { Address = twinBase + (ulong)sl.RelativeOffsetBytes }).ToArray();
                                rawMatches.Add(new GroupedScanMatch(twinBase, Math.Max(spanBytes, maxSlotEnd), true, twinSlots, FixedPointFactor: cleanFpFactor));
                            }
                        }
                        else
                        {
                            rawMatches.Add(new GroupedScanMatch(baseAddr, Math.Max(spanBytes, maxSlotEnd), true, slots, FixedPointFactor: cleanFpFactor));
                        }
                    }
                }
                if (toRead >= remaining) break;
                int advance = Math.Max(toRead - 8, 8);
                cursor += (ulong)advance;
                remaining -= advance;
            }
        }

        var folded = FoldAndRankMatches(memory, rawMatches, maxMatches);
        if (minMirrors > 0)
        {
            var filtered = folded.Where(m => (m.MirrorBaseAddresses?.Count ?? 0) >= Math.Min(minMirrors, 2)).ToArray();
            if (filtered.Length > 0) folded = filtered;
        }
        var (kept, pruned, overflow) = ApplyDominancePruning(folded);
        string summary = kept.Length > 0
            ? $"已通过本地结构指纹免重输自动复现（命中 {kept.Length} 组，扫描 {scannedBytes / 1048576.0:F1} MiB，零写入）。"
            : $"本地结构指纹未命中当前活体对象（已扫 {scannedBytes / 1048576.0:F1} MiB）。";
        return new GroupedScanResult([], spanBytes, scannedBytes, kept, summary, pruned, overflow);
    }

    static bool IsCommonOsModuleName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        return name.StartsWith("ntdll", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("kernel", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("user32", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("gdi32", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("ucrt", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("vcruntime", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("msvcp", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("d3d", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("dxgi", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("ole", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("combase", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("rpcrt", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("advapi", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("shell32", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("ws2_32", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Subset-tolerant (quorum) grouped scan for HUD status panels where some displayed stats may be
    /// derived (equipment bonuses) or stored outside the character struct (e.g. global currency).
    /// Returns clusters matching at least <paramref name="minMatchedValues"/> distinct query values,
    /// ranked by matched count DESC, uniform width DESC, then tightest span ASC. Zero memory writes.
    /// </summary>
    public static GroupedScanResult ScanQuorum(
        IMemorySource memory,
        IReadOnlyList<string> valueTokens,
        int minMatchedValues = 3,
        int windowBytes = 256,
        NumberKind? forcedKind = null,
        int maxMatches = 16,
        long maxScanBytes = DefaultMaxScanBytes,
        IReadOnlyList<MemoryRegion>? scope = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(valueTokens);
        if (!memory.IsAlive)
            throw new InvalidOperationException("游戏进程已退出，无法执行自适应联合查找。");

        var tokens = valueTokens.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Take(12).ToArray();
        if (tokens.Length < MinValues)
            return new GroupedScanResult(tokens, windowBytes, 0, [], "可用画面属性不足 2 项。");

        int required = Math.Clamp(minMatchedValues, MinValues, tokens.Length);
        windowBytes = Math.Clamp(windowBytes, MinWindowBytes, MaxWindowBytes);
        maxMatches = Math.Clamp(maxMatches, 1, 64);

        var terms = BuildTerms(tokens, forcedKind);
        // Select up to 4 most selective non-zero anchor terms so even if 1-3 screen values are derived,
        // at least one anchor hits the real stored struct.
        var anchorIndices = Enumerable.Range(0, terms.Length)
            .OrderByDescending(i => TermSelectivity(terms[i]))
            .Take(Math.Min(4, terms.Length))
            .ToArray();

        var matches = new Dictionary<ulong, GroupedScanMatch>();
        var buffer = new byte[ChunkSize + MaxWindowBytes * 2];
        long scannedBytes = 0;

        var regions = ResolveScanRegions(memory, scope);
        foreach (var region in regions)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!memory.IsAlive || scannedBytes >= maxScanBytes || matches.Count >= maxMatches * 4)
                break;

            ulong cursor = region.Address;
            int remaining = region.Length;
            int overlap = windowBytes;

            while (remaining > 0 && scannedBytes < maxScanBytes && matches.Count < maxMatches * 4)
            {
                cancellation.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(ChunkSize, Math.Min(remaining, maxScanBytes - scannedBytes));
                if (toRead < 2) break;

                if (memory.Read(cursor, buffer, toRead))
                {
                    scannedBytes += toRead;
                    var span = buffer.AsSpan(0, toRead);
                    foreach (int anchorPos in anchorIndices)
                    {
                        var anchor = terms[anchorPos];
                        var others = terms.Where((_, i) => i != anchorPos).ToArray();
                        ScanChunkQuorum(span, cursor, anchor, others, required, windowBytes, matches, maxMatches * 4, cancellation);
                        if (matches.Count >= maxMatches * 4) break;
                    }
                }

                if (toRead >= remaining) break;
                int advance = Math.Max(toRead - overlap, 4);
                cursor += (ulong)advance;
                remaining -= advance;
            }
        }

        var ranked = matches.Values
            .OrderByDescending(m => m.Slots.Count)
            .ThenByDescending(m => m.UniformWidth)
            .ThenBy(m => m.SpanBytes)
            .ThenBy(m => m.BaseAddress)
            .Take(maxMatches)
            .ToArray();

        string summary = ranked.Length > 0
            ? $"自适应联合查找命中 {ranked.Length} 组结构簇（最优匹配 {ranked[0].Slots.Count}/{tokens.Length} 项，跨度 {ranked[0].SpanBytes}B，零写入）。"
            : $"自适应联合查找未在 {windowBytes}B 窗口内命中 ≥{required} 项同结构簇（已扫 {scannedBytes / 1048576.0:F1} MiB）。";

        return new GroupedScanResult(tokens, windowBytes, scannedBytes, ranked, summary);
    }

    /// <summary>
    /// Fast bounded read-only scan for a standalone high-salience value (e.g. currency/gold >= 10000).
    /// Returns hits only when total matches across scanned memory do not exceed <paramref name="maxHits"/>.
    /// Zero target memory writes.
    /// </summary>
    public static IReadOnlyList<(ulong Address, NumberKind Kind, string Value)> ScanUniqueHighValue(
        IMemorySource memory,
        string valueText,
        int maxHits = 3,
        long maxScanBytes = DefaultMaxScanBytes,
        IReadOnlyList<MemoryRegion>? scope = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        if (!memory.IsAlive || string.IsNullOrWhiteSpace(valueText)) return [];
        if (!long.TryParse(valueText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long iv)
            || iv is > -1000 and < 1000)
            return [];

        var encs = new List<(NumberKind Kind, byte[] Bytes)>();
        if (iv is >= int.MinValue and <= int.MaxValue)
            encs.Add((NumberKind.Int32, BitConverter.GetBytes((int)iv)));
        else
            encs.Add((NumberKind.Int64, BitConverter.GetBytes(iv)));
        if (iv is (>= short.MinValue and <= -1000) or (>= 1000 and <= short.MaxValue))
            encs.Add((NumberKind.Int16, BitConverter.GetBytes((short)iv)));
        else if (iv is > short.MaxValue and <= ushort.MaxValue)
            encs.Add((NumberKind.UInt16, BitConverter.GetBytes((ushort)iv)));
        if (iv is >= -16_777_216 and <= 16_777_216)
            encs.Add((NumberKind.Float32, BitConverter.GetBytes((float)iv)));

        var hits = new List<(ulong Address, NumberKind Kind, string Value)>();
        var seenAddr = new HashSet<ulong>();
        var buffer = new byte[ChunkSize];
        long scanned = 0;

        var regions = ResolveScanRegions(memory, scope);
        foreach (var region in regions)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!memory.IsAlive || scanned >= maxScanBytes) break;
            ulong cursor = region.Address;
            int remaining = region.Length;
            while (remaining > 0 && scanned < maxScanBytes)
            {
                cancellation.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(ChunkSize, Math.Min(remaining, maxScanBytes - scanned));
                if (toRead < 2) break;
                if (memory.Read(cursor, buffer, toRead))
                {
                    scanned += toRead;
                    var span = buffer.AsSpan(0, toRead);
                    foreach (var (kind, pat) in encs)
                    {
                        int step = kind is NumberKind.Int16 or NumberKind.UInt16 ? 2 : 4;
                        int w = pat.Length;
                        int start = (int)((step - (int)(cursor % (ulong)step)) % step);
                        for (int off = start; off <= span.Length - w; off += step)
                        {
                            if ((off & 4095) == 0) cancellation.ThrowIfCancellationRequested();
                            if (!span.Slice(off, w).SequenceEqual(pat)) continue;
                            ulong addr = cursor + (ulong)off;
                            if (!seenAddr.Add(addr)) continue;
                            hits.Add((addr, kind, Numbers.Format(span.Slice(off, w), kind)));
                            if (hits.Count > maxHits) return []; // Too noisy to auto-promote
                        }
                    }
                }
                cursor += (ulong)toRead;
                remaining -= toRead;
            }
        }
        return hits;
    }

    /// <summary>
    /// Bounded strictly read-only exact scalar scan across readable memory regions (zero target writes).
    /// Supports Int32/Int64/Int16/UInt16/Byte/Float32/Float64 (auto-inferred when <paramref name="forcedKind"/> is null).
    /// </summary>
    public static ExactScanResult ScanExact(
        IMemorySource memory,
        string rawValue,
        NumberKind? forcedKind = null,
        int maxHits = 40,
        long maxScanBytes = DefaultMaxScanBytes,
        IReadOnlyList<MemoryRegion>? scope = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        if (!memory.IsAlive)
            throw new InvalidOperationException("游戏进程已退出，无法执行只读精确查找。");
        if (string.IsNullOrWhiteSpace(rawValue))
            throw new FormatException("请提供要查找的目标数值。");

        string trimmed = rawValue.Trim();
        maxHits = Math.Clamp(maxHits, 1, 8192);
        var term = BuildTerms([trimmed], forcedKind, includeWideTypes: true)[0];
        var hits = new List<ExactScanHit>(Math.Min(maxHits, 64));
        var seen = new HashSet<(ulong Addr, NumberKind Kind)>();
        var buffer = new byte[ChunkSize];
        long scanned = 0;
        bool truncated = false;

        var regions = ResolveScanRegions(memory, scope);
        foreach (var region in regions)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!memory.IsAlive || scanned >= maxScanBytes)
            {
                if (scanned >= maxScanBytes) truncated = true;
                break;
            }
            if (hits.Count >= maxHits)
            {
                truncated = true;
                break;
            }

            ulong cursor = region.Address;
            int remaining = region.Length;
            while (remaining > 0 && scanned < maxScanBytes && hits.Count < maxHits)
            {
                cancellation.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(ChunkSize, Math.Min(remaining, maxScanBytes - scanned));
                if (toRead < 1) break;

                if (memory.Read(cursor, buffer, toRead))
                {
                    scanned += toRead;
                    var span = buffer.AsSpan(0, toRead);
                    foreach (var (kind, pat) in term.Encodings)
                    {
                        int step = KindStride(kind);
                        int w = pat.Length;
                        int start = (int)((step - (int)(cursor % (ulong)step)) % step);
                        for (int off = start; off <= span.Length - w; off += step)
                        {
                            if ((off & 4095) == 0) cancellation.ThrowIfCancellationRequested();
                            if (!span.Slice(off, w).SequenceEqual(pat)) continue;
                            ulong addr = cursor + (ulong)off;
                            if (!seen.Add((addr, kind))) continue;
                            hits.Add(new ExactScanHit(addr, kind, Numbers.Format(span.Slice(off, w), kind)));
                            if (hits.Count >= maxHits)
                            {
                                truncated = true;
                                break;
                            }
                        }
                        if (hits.Count >= maxHits) break;
                    }
                }
                cursor += (ulong)toRead;
                remaining -= toRead;
            }
        }

        string summary = hits.Count > 0
            ? $"只读精确查找命中 {hits.Count} 处{(truncated ? "（已达上限截断）" : "")}（扫描 {scanned / 1048576.0:F1} MiB，零写入）。"
            : $"只读精确查找未找到数值 {trimmed}（已扫 {scanned / 1048576.0:F1} MiB）。";
        return new ExactScanResult(trimmed, scanned, truncated, hits, summary);
    }

    /// <summary>
    /// Re-reads caller-supplied candidate addresses and retains only those matching <paramref name="rawValue"/>
    /// (zero target writes; supports multi-turn narrowing without mutating Page-2 scanner state).
    /// </summary>
    public static ExactScanResult NarrowExact(
        IMemorySource memory,
        IReadOnlyList<(ulong Address, NumberKind Kind)> candidates,
        string rawValue,
        int maxHits = 40,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(candidates);
        if (!memory.IsAlive)
            throw new InvalidOperationException("游戏进程已退出，无法执行只读精确缩窄。");
        if (string.IsNullOrWhiteSpace(rawValue))
            throw new FormatException("请提供缩窄目标数值。");

        string trimmed = rawValue.Trim();
        maxHits = Math.Clamp(maxHits, 1, 8192);
        var hits = new List<ExactScanHit>(Math.Min(candidates.Count, Math.Min(maxHits, 64)));
        var buf = new byte[8];
        long scanned = 0;
        bool hasDouble = double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double targetDouble)
            && double.IsFinite(targetDouble);
        bool hasLong = long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long targetLong);

        foreach (var (addr, kind) in candidates)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!memory.IsAlive || hits.Count >= maxHits) break;
            int width = Numbers.Size(kind);
            if (width <= 0 || width > buf.Length) continue;
            if (!memory.Read(addr, buf, width)) continue;
            scanned += width;

            bool matched = kind switch
            {
                NumberKind.Byte => hasLong && targetLong is >= byte.MinValue and <= byte.MaxValue && buf[0] == (byte)targetLong,
                NumberKind.Int16 => hasLong && targetLong is >= short.MinValue and <= short.MaxValue && BinaryPrimitives.ReadInt16LittleEndian(buf) == (short)targetLong,
                NumberKind.UInt16 => hasLong && targetLong is >= ushort.MinValue and <= ushort.MaxValue && BinaryPrimitives.ReadUInt16LittleEndian(buf) == (ushort)targetLong,
                NumberKind.Int32 => hasLong && targetLong is >= int.MinValue and <= int.MaxValue && BinaryPrimitives.ReadInt32LittleEndian(buf) == (int)targetLong,
                NumberKind.Int64 => hasLong && BinaryPrimitives.ReadInt64LittleEndian(buf) == targetLong,
                NumberKind.Float32 => hasDouble && float.IsFinite(BinaryPrimitives.ReadSingleLittleEndian(buf)) && Math.Abs(BinaryPrimitives.ReadSingleLittleEndian(buf) - targetDouble) <= 1e-3,
                NumberKind.Float64 => hasDouble && double.IsFinite(BinaryPrimitives.ReadDoubleLittleEndian(buf)) && Math.Abs(BinaryPrimitives.ReadDoubleLittleEndian(buf) - targetDouble) <= 1e-3,
                _ => false
            };

            if (matched)
                hits.Add(new ExactScanHit(addr, kind, Numbers.Format(buf.AsSpan(0, width), kind)));
        }

        string summary = $"只读精确缩窄保留 {hits.Count}/{candidates.Count} 处匹配数值 {trimmed}（零写入）。";
        return new ExactScanResult(trimmed, scanned, false, hits, summary);
    }

    static double TermSelectivity(QueryTerm term)
    {
        double v = Math.Abs(term.Numeric);
        if (v == 0) return -100;
        if (v is 1 or 10 or 100) return v * 0.1;
        return v >= 1000 ? 10000 + v : v >= 100 ? 1000 + v : v;
    }

    static void ScanChunkQuorum(
        ReadOnlySpan<byte> chunk,
        ulong chunkBase,
        QueryTerm anchor,
        QueryTerm[] others,
        int minMatched,
        int windowBytes,
        Dictionary<ulong, GroupedScanMatch> output,
        int cap,
        CancellationToken cancellation)
    {
        foreach (var (anchorKind, anchorBytes) in anchor.Encodings)
        {
            int step = KindStride(anchorKind);
            int width = anchorBytes.Length;
            int alignRem = (int)((step - (int)(chunkBase % (ulong)step)) % step);
            ReadOnlySpan<byte> needle = anchorBytes;
            int searchPos = 0;

            while (searchPos <= chunk.Length - width)
            {
                int relHit = chunk.Slice(searchPos).IndexOf(needle);
                if (relHit < 0) break;
                int off = searchPos + relHit;
                searchPos = off + 1;
                if ((off % step) != alignRem) continue;
                cancellation.ThrowIfCancellationRequested();

                if (TryMatchWindowQuorum(chunk, chunkBase, off, anchor, anchorKind, others, minMatched, windowBytes, out var match))
                {
                    if (!output.TryGetValue(match.BaseAddress, out var existing)
                        || match.Slots.Count > existing.Slots.Count
                        || (match.Slots.Count == existing.Slots.Count && match.UniformWidth && !existing.UniformWidth)
                        || (match.Slots.Count == existing.Slots.Count && match.UniformWidth == existing.UniformWidth && match.SpanBytes < existing.SpanBytes))
                    {
                        output[match.BaseAddress] = match;
                        if (output.Count >= cap) return;
                    }
                }
            }
        }
    }

    static bool TryMatchWindowQuorum(
        ReadOnlySpan<byte> chunk,
        ulong chunkBase,
        int anchorOff,
        QueryTerm anchor,
        NumberKind anchorKind,
        QueryTerm[] others,
        int minMatched,
        int windowBytes,
        out GroupedScanMatch match)
    {
        match = null!;
        int winStart = Math.Max(0, anchorOff - windowBytes);
        int winEnd = Math.Min(chunk.Length, anchorOff + windowBytes + 8);
        int anchorWidth = Numbers.Size(anchorKind);

        var picked = new List<(QueryTerm Term, int Offset, NumberKind Kind)>
        {
            (anchor, anchorOff, anchorKind)
        };
        var occupiedRanges = new List<(int Start, int End)> { (anchorOff, anchorOff + anchorWidth) };

        foreach (var term in others)
        {
            (int Offset, NumberKind Kind, int Distance)? bestHit = null;
            var orderedEncs = term.Encodings
                .OrderBy(e => e.Kind == anchorKind ? 0 : 1)
                .ToArray();

            foreach (var (kind, bytes) in orderedEncs)
            {
                int step = KindStride(kind);
                int w = bytes.Length;
                int s0 = winStart + (int)((step - (int)((chunkBase + (ulong)winStart) % (ulong)step)) % step);

                for (int pos = s0; pos <= winEnd - w; pos += step)
                {
                    if (!MatchesSlotBytes(chunk.Slice(pos, w), kind, bytes, term)) continue;
                    if (OverlapsAny(pos, pos + w, occupiedRanges)) continue;
                    int dist = Math.Abs(pos - anchorOff);
                    if (bestHit is null || (kind == anchorKind && bestHit.Value.Kind != anchorKind) || (kind == bestHit.Value.Kind && dist < bestHit.Value.Distance))
                    {
                        bestHit = (pos, kind, dist);
                    }
                }
                if (bestHit is { Kind: var bk } && bk == anchorKind)
                    break;
            }

            if (bestHit is { } hit)
            {
                // Verify adding this hit keeps total span within windowBytes
                int candMin = Math.Min(picked.Min(p => p.Offset), hit.Offset);
                int candMax = Math.Max(picked.Max(p => p.Offset + Numbers.Size(p.Kind)), hit.Offset + Numbers.Size(hit.Kind));
                if (candMax - candMin <= windowBytes)
                {
                    picked.Add((term, hit.Offset, hit.Kind));
                    occupiedRanges.Add((hit.Offset, hit.Offset + Numbers.Size(hit.Kind)));
                }
            }
        }

        if (picked.Count < minMatched) return false;
        int minOff = picked.Min(p => p.Offset);
        int maxOff = picked.Max(p => p.Offset + Numbers.Size(p.Kind));
        int span = maxOff - minOff;
        if (span > windowBytes) return false;

        ulong baseAddr = chunkBase + (ulong)minOff;
        bool uniform = picked.Select(p => p.Kind).Distinct().Count() == 1;
        picked.Sort((a, b) => a.Term.Index.CompareTo(b.Term.Index));
        var slots = new GroupedScanSlot[picked.Count];
        for (int s = 0; s < picked.Count; s++)
        {
            var p = picked[s];
            int rel = p.Offset - minOff;
            ulong addr = chunkBase + (ulong)p.Offset;
            string val = Numbers.Format(chunk.Slice(p.Offset, Numbers.Size(p.Kind)), p.Kind);
            slots[s] = new GroupedScanSlot(p.Term.Index, p.Term.Text, addr, rel, $"+0x{rel:X2}", p.Kind, val);
        }

        match = new GroupedScanMatch(baseAddr, span, uniform, slots);
        return true;
    }

    static int KindStride(NumberKind kind) =>
        kind == NumberKind.Byte ? 1 : kind is NumberKind.Int16 or NumberKind.UInt16 ? 2 : 4;

    static QueryTerm[] BuildTerms(IReadOnlyList<string> tokens, NumberKind? forcedKind, bool includeWideTypes = false)
    {
        var result = new QueryTerm[tokens.Count];
        for (int i = 0; i < tokens.Count; i++)
        {
            string t = tokens[i];
            double num;
            string canonical = t;
            if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out num) || !double.IsFinite(num))
            {
                // Support currency prefixes and HUD shorthand suffixes (e.g. "$1500", "229k", "4.5万", "1.2M") in grouped queries.
                if (NamedValueLocate.TryParseNumericToken(t, out double scaled, out bool isPct, out _)
                    && !isPct && double.IsFinite(scaled))
                {
                    num = scaled;
                    canonical = Math.Abs(scaled - Math.Round(scaled)) < 1e-6
                        ? ((long)Math.Round(scaled)).ToString(CultureInfo.InvariantCulture)
                        : scaled.ToString("G15", CultureInfo.InvariantCulture);
                }
                else
                {
                    throw new FormatException($"无法解析第 {i + 1} 个数值「{t}」。");
                }
            }

            var encs = new List<(NumberKind Kind, byte[] Bytes)>();
            if (forcedKind is { } fk)
            {
                encs.Add((fk, Numbers.Encode(canonical, fk)));
            }
            else
            {
                bool isInt = long.TryParse(canonical, NumberStyles.Integer, CultureInfo.InvariantCulture, out long iv);
                if (isInt)
                {
                    if (iv is >= int.MinValue and <= int.MaxValue)
                        encs.Add((NumberKind.Int32, BitConverter.GetBytes((int)iv)));
                    if (includeWideTypes)
                        encs.Add((NumberKind.Int64, BitConverter.GetBytes(iv)));
                }
                float fv = (float)num;
                if (float.IsFinite(fv))
                    encs.Add((NumberKind.Float32, BitConverter.GetBytes(fv)));
                if (includeWideTypes)
                    encs.Add((NumberKind.Float64, BitConverter.GetBytes(num)));
                if (isInt)
                {
                    if (iv is >= short.MinValue and <= short.MaxValue)
                        encs.Add((NumberKind.Int16, BitConverter.GetBytes((short)iv)));
                    else if (iv is > short.MaxValue and <= ushort.MaxValue)
                        encs.Add((NumberKind.UInt16, BitConverter.GetBytes((ushort)iv)));
                }
            }

            if (encs.Count == 0)
                throw new FormatException($"数值「{t}」超出所选存储类型范围。");
            result[i] = new QueryTerm(i, t, num, encs);
        }
        return result;
    }

    static int SelectAnchorIndex(QueryTerm[] terms)
    {
        int best = 0;
        double bestScore = -1;
        for (int i = 0; i < terms.Length; i++)
        {
            double score = Math.Abs(terms[i].Numeric);
            if (score == 0) score = -10;
            else if (score >= 1000) score += 10000;
            else if (score >= 100) score += 1000;
            if (score > bestScore)
            {
                bestScore = score;
                best = i;
            }
        }
        return best;
    }

    static void ScanChunk(
        ReadOnlySpan<byte> chunk,
        ulong chunkBase,
        QueryTerm anchor,
        QueryTerm[] others,
        int windowBytes,
        List<GroupedScanMatch> output,
        HashSet<ulong> seenBases,
        ref int modernCount,
        int modernCap,
        ref int packedCount,
        int packedCap,
        CancellationToken cancellation)
    {
        foreach (var (anchorKind, anchorBytes) in anchor.Encodings)
        {
            bool isPacked16 = anchorKind is NumberKind.Int16 or NumberKind.UInt16;
            if (isPacked16 && packedCount >= packedCap)
                continue;
            if (!isPacked16 && modernCount >= modernCap)
                continue;

            int step = KindStride(anchorKind);
            int width = anchorBytes.Length;
            int alignRem = (int)((step - (int)(chunkBase % (ulong)step)) % step);
            ReadOnlySpan<byte> needle = anchorBytes;
            int searchPos = 0;

            while (searchPos <= chunk.Length - width)
            {
                int relHit = chunk.Slice(searchPos).IndexOf(needle);
                if (relHit < 0) break;
                int off = searchPos + relHit;
                searchPos = off + 1;
                if ((off % step) != alignRem) continue;
                cancellation.ThrowIfCancellationRequested();

                if (TryMatchWindow(chunk, chunkBase, off, anchor, anchorKind, others, windowBytes, out var match)
                    && seenBases.Add(match.BaseAddress))
                {
                    if (IsModernScalarCluster(match))
                    {
                        if (modernCount >= modernCap) continue;
                        modernCount++;
                        output.Add(match);
                        if (modernCount >= modernCap) return;
                    }
                    else
                    {
                        if (packedCount >= packedCap) continue;
                        packedCount++;
                        output.Add(match);
                        if (isPacked16 && packedCount >= packedCap) break;
                    }
                }
            }
        }
    }

    static bool TryMatchWindow(
        ReadOnlySpan<byte> chunk,
        ulong chunkBase,
        int anchorOff,
        QueryTerm anchor,
        NumberKind anchorKind,
        QueryTerm[] others,
        int windowBytes,
        out GroupedScanMatch match)
    {
        match = null!;
        int winStart = Math.Max(0, anchorOff - windowBytes);
        int winEnd = Math.Min(chunk.Length, anchorOff + windowBytes + 8);
        int anchorWidth = Numbers.Size(anchorKind);

        var picked = new List<(QueryTerm Term, int Offset, NumberKind Kind)>
        {
            (anchor, anchorOff, anchorKind)
        };
        var occupiedRanges = new List<(int Start, int End)> { (anchorOff, anchorOff + anchorWidth) };

        foreach (var term in others)
        {
            // Prefer matching the exact same NumberKind as anchor first, then nearest non-overlapping encoding.
            (int Offset, NumberKind Kind, int Distance)? bestHit = null;
            var orderedEncs = term.Encodings
                .OrderBy(e => e.Kind == anchorKind ? 0 : 1)
                .ToArray();

            foreach (var (kind, bytes) in orderedEncs)
            {
                int step = KindStride(kind);
                int w = bytes.Length;
                int s0 = winStart + (int)((step - (int)((chunkBase + (ulong)winStart) % (ulong)step)) % step);

                for (int pos = s0; pos <= winEnd - w; pos += step)
                {
                    if (!MatchesSlotBytes(chunk.Slice(pos, w), kind, bytes, term)) continue;
                    if (OverlapsAny(pos, pos + w, occupiedRanges)) continue;
                    int dist = Math.Abs(pos - anchorOff);
                    if (bestHit is null || (kind == anchorKind && bestHit.Value.Kind != anchorKind) || (kind == bestHit.Value.Kind && dist < bestHit.Value.Distance))
                    {
                        bestHit = (pos, kind, dist);
                    }
                }
                if (bestHit is { Kind: var bk } && bk == anchorKind)
                    break;
            }

            if (bestHit is null) return false;
            picked.Add((term, bestHit.Value.Offset, bestHit.Value.Kind));
            occupiedRanges.Add((bestHit.Value.Offset, bestHit.Value.Offset + Numbers.Size(bestHit.Value.Kind)));
        }

        int minOff = picked.Min(p => p.Offset);
        int maxOff = picked.Max(p => p.Offset + Numbers.Size(p.Kind));
        int span = maxOff - minOff;
        if (span > windowBytes) return false;

        ulong baseAddr = chunkBase + (ulong)minOff;
        bool uniform = picked.Select(p => p.Kind).Distinct().Count() == 1;
        picked.Sort((a, b) => a.Term.Index.CompareTo(b.Term.Index));
        var slots = new GroupedScanSlot[picked.Count];
        for (int s = 0; s < picked.Count; s++)
        {
            var p = picked[s];
            int rel = p.Offset - minOff;
            ulong addr = chunkBase + (ulong)p.Offset;
            string val = Numbers.Format(chunk.Slice(p.Offset, Numbers.Size(p.Kind)), p.Kind);
            slots[s] = new GroupedScanSlot(p.Term.Index, p.Term.Text, addr, rel, $"+0x{rel:X2}", p.Kind, val);
        }

        match = new GroupedScanMatch(baseAddr, span, uniform, slots);
        return true;
    }

    readonly record struct FixedPointSpec(int Index, string Text, long Exact, long Lo, long Hi);

    static bool TryComputeFixedPointBounds(QueryTerm term, int factor, out FixedPointSpec spec)
    {
        spec = default;
        if (factor is not (10 or 100 or 1000) || !double.IsFinite(term.Numeric) || term.Numeric < 0 || term.Numeric > 9_000_000_000_000.0)
            return false;

        string clean = term.Text.Trim();
        int decPlaces = 0;
        decimal baseDec;
        if (decimal.TryParse(clean, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal parsed) && parsed >= 0)
        {
            baseDec = parsed;
            int dot = clean.IndexOf('.');
            if (dot >= 0 && clean.IndexOfAny(['e', 'E']) < 0)
            {
                int fracDigits = 0;
                for (int i = dot + 1; i < clean.Length; i++)
                {
                    if (char.IsAsciiDigit(clean[i])) fracDigits++;
                    else { fracDigits = 0; break; }
                }
                decPlaces = fracDigits;
            }
        }
        else
        {
            baseDec = (decimal)term.Numeric;
        }

        int pow10 = decPlaces switch { 0 => 1, 1 => 10, 2 => 100, 3 => 1000, _ => -1 };
        if (pow10 < 0 || factor < pow10) return false;

        decimal scaled = baseDec * factor;
        if (scaled != Math.Truncate(scaled) || scaled > long.MaxValue / 2) return false;
        long lo = (long)scaled;
        long step = factor / pow10;
        if (lo > long.MaxValue - step) return false;
        spec = new FixedPointSpec(term.Index, term.Text, lo, lo, lo + step);
        return true;
    }

    static bool TryBuildFixedPointSpecs(
        QueryTerm[] terms,
        int anchorPos,
        int factor,
        NumberKind? forcedKind,
        out FixedPointSpec anchorSpec,
        out FixedPointSpec[] otherSpecs,
        out NumberKind[] kinds)
    {
        anchorSpec = default;
        otherSpecs = [];
        kinds = [];
        var all = new FixedPointSpec[terms.Length];
        bool allFitInt32 = true;
        for (int i = 0; i < terms.Length; i++)
        {
            if (!TryComputeFixedPointBounds(terms[i], factor, out all[i]))
                return false;
            if (all[i].Hi > int.MaxValue) allFitInt32 = false;
        }
        anchorSpec = all[anchorPos];
        otherSpecs = all.Where((_, i) => i != anchorPos).ToArray();
        if (forcedKind == NumberKind.Int32)
            kinds = allFitInt32 ? [NumberKind.Int32] : [];
        else if (forcedKind == NumberKind.Int64)
            kinds = [NumberKind.Int64];
        else
            kinds = allFitInt32 ? [NumberKind.Int32, NumberKind.Int64] : [NumberKind.Int64];
        return kinds.Length > 0;
    }

    static bool MatchesFixedPointSlotBytes(ReadOnlySpan<byte> slice, NumberKind kind, QueryTerm term, int factor)
    {
        if (!TryComputeFixedPointBounds(term, factor, out var spec)) return false;
        if (kind == NumberKind.Int32 && slice.Length == 4)
        {
            long v = BinaryPrimitives.ReadInt32LittleEndian(slice);
            return v >= spec.Lo && v < spec.Hi;
        }
        if (kind == NumberKind.Int64 && slice.Length == 8)
        {
            long v = BinaryPrimitives.ReadInt64LittleEndian(slice);
            return v >= spec.Lo && v < spec.Hi;
        }
        return false;
    }

    static void ScanChunkFixedPointExact(
        ReadOnlySpan<byte> chunk,
        ulong chunkBase,
        FixedPointSpec anchor,
        FixedPointSpec[] others,
        NumberKind[] kinds,
        int factor,
        int windowBytes,
        List<GroupedScanMatch> output,
        HashSet<ulong> seenBases,
        ref int hitCount,
        int hitCap,
        CancellationToken cancellation)
    {
        Span<byte> needleBuf = stackalloc byte[8];
        foreach (var kind in kinds)
        {
            if (hitCount >= hitCap) return;
            int width = Numbers.Size(kind);
            int step = width; // Int32 -> 4-byte aligned, Int64 -> 8-byte aligned
            if (kind == NumberKind.Int32)
                BinaryPrimitives.WriteInt32LittleEndian(needleBuf, (int)anchor.Exact);
            else
                BinaryPrimitives.WriteInt64LittleEndian(needleBuf, anchor.Exact);
            ReadOnlySpan<byte> needle = needleBuf.Slice(0, width);

            int alignRem = (int)((step - (int)(chunkBase % (ulong)step)) % step);
            int searchPos = 0;
            while (searchPos <= chunk.Length - width)
            {
                int relHit = chunk.Slice(searchPos).IndexOf(needle);
                if (relHit < 0) break;
                int off = searchPos + relHit;
                searchPos = off + 1;
                if ((off % step) != alignRem) continue;
                cancellation.ThrowIfCancellationRequested();

                if (TryMatchFixedPointWindow(chunk, chunkBase, off, anchor, kind, others, factor, exactOnly: true, windowBytes, out var match)
                    && seenBases.Add(match.BaseAddress))
                {
                    if (hitCount >= hitCap) return;
                    hitCount++;
                    output.Add(match);
                    if (hitCount >= hitCap) return;
                }
            }
        }
    }

    static void ScanChunkFixedPointFloored(
        ReadOnlySpan<byte> chunk,
        ulong chunkBase,
        FixedPointSpec anchor,
        FixedPointSpec[] others,
        NumberKind[] kinds,
        int factor,
        int windowBytes,
        List<GroupedScanMatch> output,
        HashSet<ulong> seenBases,
        ref int hitCount,
        int hitCap,
        CancellationToken cancellation)
    {
        foreach (var kind in kinds)
        {
            if (hitCount >= hitCap) return;
            int width = Numbers.Size(kind);
            int step = width;
            int alignRem = (int)((step - (int)(chunkBase % (ulong)step)) % step);
            for (int off = alignRem; off <= chunk.Length - width; off += step)
            {
                if ((off & 4095) == 0) cancellation.ThrowIfCancellationRequested();
                long val = kind == NumberKind.Int32
                    ? BinaryPrimitives.ReadInt32LittleEndian(chunk.Slice(off, 4))
                    : BinaryPrimitives.ReadInt64LittleEndian(chunk.Slice(off, 8));
                if (val < anchor.Lo || val >= anchor.Hi) continue;

                if (TryMatchFixedPointWindow(chunk, chunkBase, off, anchor, kind, others, factor, exactOnly: false, windowBytes, out var match)
                    && seenBases.Add(match.BaseAddress))
                {
                    if (hitCount >= hitCap) return;
                    hitCount++;
                    output.Add(match);
                    if (hitCount >= hitCap) return;
                }
            }
        }
    }

    static bool TryMatchFixedPointWindow(
        ReadOnlySpan<byte> chunk,
        ulong chunkBase,
        int anchorOff,
        FixedPointSpec anchor,
        NumberKind kind,
        FixedPointSpec[] others,
        int factor,
        bool exactOnly,
        int windowBytes,
        out GroupedScanMatch match)
    {
        match = null!;
        int width = Numbers.Size(kind);
        int step = width;
        int winStart = Math.Max(0, anchorOff - windowBytes);
        int winEnd = Math.Min(chunk.Length, anchorOff + windowBytes + width);
        int s0 = winStart + (int)((step - (int)((chunkBase + (ulong)winStart) % (ulong)step)) % step);

        var picked = new List<(FixedPointSpec Spec, int Offset)>(others.Length + 1)
        {
            (anchor, anchorOff)
        };
        var occupiedRanges = new List<(int Start, int End)>(others.Length + 1)
        {
            (anchorOff, anchorOff + width)
        };

        foreach (var spec in others)
        {
            int bestPos = -1;
            int bestDist = int.MaxValue;
            bool bestExact = false;
            for (int pos = s0; pos <= winEnd - width; pos += step)
            {
                long v = kind == NumberKind.Int32
                    ? BinaryPrimitives.ReadInt32LittleEndian(chunk.Slice(pos, 4))
                    : BinaryPrimitives.ReadInt64LittleEndian(chunk.Slice(pos, 8));
                bool isMatch = exactOnly ? (v == spec.Exact) : (v >= spec.Lo && v < spec.Hi);
                if (!isMatch) continue;
                if (OverlapsAny(pos, pos + width, occupiedRanges)) continue;
                bool isExact = v == spec.Exact;
                int dist = Math.Abs(pos - anchorOff);
                if (bestPos < 0 || (isExact && !bestExact) || (isExact == bestExact && dist < bestDist))
                {
                    bestPos = pos;
                    bestDist = dist;
                    bestExact = isExact;
                }
            }
            if (bestPos < 0) return false;
            picked.Add((spec, bestPos));
            occupiedRanges.Add((bestPos, bestPos + width));
        }

        int minOff = picked.Min(p => p.Offset);
        int maxOff = picked.Max(p => p.Offset + width);
        int span = maxOff - minOff;
        if (span > windowBytes) return false;

        ulong baseAddr = chunkBase + (ulong)minOff;
        picked.Sort((a, b) => a.Spec.Index.CompareTo(b.Spec.Index));
        var slots = new GroupedScanSlot[picked.Count];
        for (int s = 0; s < picked.Count; s++)
        {
            var p = picked[s];
            int rel = p.Offset - minOff;
            ulong addr = chunkBase + (ulong)p.Offset;
            string val = Numbers.Format(chunk.Slice(p.Offset, width), kind);
            slots[s] = new GroupedScanSlot(p.Spec.Index, p.Spec.Text, addr, rel, $"+0x{rel:X2}", kind, val);
        }

        match = new GroupedScanMatch(baseAddr, span, UniformWidth: true, slots, FixedPointFactor: factor);
        return true;
    }

    static bool OverlapsAny(int start, int end, List<(int Start, int End)> used)
    {
        for (int i = 0; i < used.Count; i++)
        {
            if (start < used[i].End && end > used[i].Start)
                return true;
        }
        return false;
    }
}
