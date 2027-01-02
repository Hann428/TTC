using System.Buffers.Binary;

namespace CheatL.Core;

public sealed record PointerChainResult(
    string ModuleName,
    ulong ModuleRva,
    long[] Offsets,
    ulong ResolvedTarget,
    string BaseExpression,
    string OffsetChainText)
{
    internal long LastStartTicks { get; init; }
    public int SurvivedRestarts { get; internal init; }
    public int StabilityScore
    {
        get
        {
            // Ordered bands keep a shorter static chain ahead regardless of bonus.
            int score = string.IsNullOrWhiteSpace(ModuleName) ? 0 : 1_000_000;
            score += (8 - Math.Min(8, Offsets.Length)) * 100_000;
            if ((ModuleRva & 7) == 0 && Offsets.All(x => (x & 7) == 0)) score += 40_000;
            foreach (long offset in Offsets)
                score -= (int)Math.Abs(Math.Clamp(offset, -4096L, 4096L));
            return score + Math.Min(2, SurvivedRestarts) * 256;
        }
    }

    public string FullExpression => Offsets.Length == 0
        ? BaseExpression
        : $"{BaseExpression} → {string.Join(" → ", Offsets.Select(o => o >= 0 ? $"+0x{o:X}" : $"-0x{-o:X}"))}";
}

public sealed record PointerScanOptions(
    int MaxDepth = 3,
    int MaxOffset = 0x1000,
    int Alignment = 4,
    int MaxResults = 512,
    int MaxIndexedPointers = 1_600_000,
    int MaxFrontierPerLevel = 4096);

/// <summary>
/// Read-only 1-to-3 level static pointer scanner and rescan filter.
/// Discovers stable <c>Module+RVA → +off1 → +off2 → +off3</c> chains without modifying target memory.
/// </summary>
public static class PointerScanner
{
    readonly struct PointerEdge : IComparable<PointerEdge>
    {
        public readonly ulong Target;
        public readonly ulong Source;
        public readonly int ModuleIndex; // >= 0 when Source lies inside Modules[ModuleIndex]

        public PointerEdge(ulong target, ulong source, int moduleIndex)
        {
            Target = target;
            Source = source;
            ModuleIndex = moduleIndex;
        }

        public int CompareTo(PointerEdge other)
        {
            int c = Target.CompareTo(other.Target);
            return c != 0 ? c : Source.CompareTo(other.Source);
        }
    }

    readonly record struct RegionSpan(ulong Start, ulong End);

    public static IReadOnlyList<PointerChainResult> Scan(
        IMemorySource memory,
        ulong targetAddress,
        PointerScanOptions? options = null,
        IReadOnlyList<MemoryRegion>? scope = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        var opt = options ?? new PointerScanOptions();
        int maxDepth = Math.Clamp(opt.MaxDepth, 1, 5);
        int maxOffset = Math.Clamp(opt.MaxOffset, 0, 0x20000);
        int maxResults = Math.Clamp(opt.MaxResults, 1, 8192);
        int maxIndexedPointers = Math.Clamp(opt.MaxIndexedPointers, 1, 12_000_000);
        int maxFrontierPerLevel = Math.Clamp(opt.MaxFrontierPerLevel, 1, 65_536);
        int ptrWidth = NativeStructureClusterer.DetectPointerSize(memory, targetAddress);
        int align = Math.Max(1, Math.Min(ptrWidth, opt.Alignment));

        if (!memory.IsAlive || targetAddress < 0x10000UL)
            return [];

        var modules = memory.Modules
            .Where(m => m.Length > 0 && m.Address <= ulong.MaxValue - (ulong)m.Length)
            .OrderBy(m => m.Address)
            .ToArray();
        IEnumerable<MemoryRegion> rawRegions = scope
            ?? (memory is NativeMemorySource native ? native.Regions(includeImages: true) : memory.Regions());
        var regions = rawRegions
            .Where(r => r.Length >= ptrWidth && r.Address >= 0x10000UL && r.Address <= ulong.MaxValue - (ulong)r.Length)
            .OrderBy(r => r.Address)
            .ToArray();
        if (regions.Length == 0) return [];

        // Coalesce overlapping/adjacent regions so ContainsAddress binary search is always exact.
        var mergedSpans = new List<RegionSpan>(regions.Length);
        foreach (var r in regions)
        {
            ulong start = r.Address;
            ulong end = r.Address + (ulong)r.Length;
            if (mergedSpans.Count > 0 && start <= mergedSpans[^1].End)
            {
                if (end > mergedSpans[^1].End)
                    mergedSpans[^1] = new RegionSpan(mergedSpans[^1].Start, end);
            }
            else
            {
                mergedSpans.Add(new RegionSpan(start, end));
            }
        }
        var spans = mergedSpans.ToArray();

        // Scan static module data regions first so high-address modules (0x7FF6...) are never starved by heap cap
        var scanOrder = regions
            .OrderBy(r => FindModuleIndex(modules, r.Address) >= 0 ? 0 : 1)
            .ThenBy(r => r.Address)
            .ToArray();

        var edges = new List<PointerEdge>(Math.Min(maxIndexedPointers, 131072));
        var buf = new byte[256 * 1024];

        foreach (var reg in scanOrder)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!memory.IsAlive) break;
            if (edges.Count >= maxIndexedPointers) break;

            int remaining = reg.Length;
            ulong cursor = reg.Address;
            int seamOverlap = Math.Max(0, ptrWidth - align);
            while (remaining >= ptrWidth && edges.Count < maxIndexedPointers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int chunk = Math.Min(remaining, buf.Length);
                if (!memory.Read(cursor, buf, chunk))
                {
                    // Fall back to reading a single 4 KiB page so valid pages before a bad tail page are preserved.
                    int toPageBoundary = 4096 - (int)(cursor & 0xFFFUL);
                    if (chunk > toPageBoundary)
                    {
                        int pageLen = Math.Min(remaining, toPageBoundary);
                        if (pageLen >= ptrWidth && memory.Read(cursor, buf, pageLen))
                        {
                            chunk = pageLen;
                        }
                        else
                        {
                            int pageSkip = Math.Min(remaining, toPageBoundary);
                            cursor += (ulong)pageSkip;
                            remaining -= pageSkip;
                            continue;
                        }
                    }
                    else
                    {
                        int pageSkip = Math.Min(remaining, toPageBoundary);
                        cursor += (ulong)pageSkip;
                        remaining -= pageSkip;
                        continue;
                    }
                }

                int modIdx = FindModuleIndex(modules, cursor);
                int nextModIdx = modIdx >= 0 ? modIdx + 1 : 0;
                if (modIdx < 0)
                {
                    while (nextModIdx < modules.Length && modules[nextModIdx].Address + (ulong)modules[nextModIdx].Length <= cursor)
                        nextModIdx++;
                }
                int limit = chunk - ptrWidth;
                for (int off = 0; off <= limit; off += align)
                {
                    ulong val = ptrWidth == 8
                        ? BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off, 8))
                        : BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off, 4));
                    if (val < 0x10000UL || val >= 0x00007FFFFFFFFFFFUL) continue;
                    if (!ContainsAddress(spans, val)) continue;

                    ulong src = cursor + (ulong)off;
                    while (modIdx >= 0 && src >= modules[modIdx].Address + (ulong)modules[modIdx].Length)
                    {
                        modIdx = -1;
                    }
                    if (modIdx < 0)
                    {
                        while (nextModIdx < modules.Length && modules[nextModIdx].Address + (ulong)modules[nextModIdx].Length <= src)
                            nextModIdx++;
                        if (nextModIdx < modules.Length && src >= modules[nextModIdx].Address)
                        {
                            modIdx = nextModIdx;
                            nextModIdx++;
                        }
                    }

                    edges.Add(new PointerEdge(val, src, modIdx));
                    if (edges.Count >= maxIndexedPointers) break;
                }

                int advance = remaining > chunk ? Math.Max(align, chunk - seamOverlap) : chunk;
                cursor += (ulong)advance;
                remaining -= advance;
            }
        }

        if (edges.Count == 0) return [];
        edges.Sort();

        var results = new List<PointerChainResult>(Math.Min(maxResults, 256));
        var seenChains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Reverse BFS from targetAddress up to maxDepth.
        // Frontier holds (CurrentNeedAddress, SuffixOffsetsReversed).
        var frontier = new List<(ulong Addr, long[] Suffix)> { (targetAddress, []) };
        var visitedNeed = new HashSet<ulong> { targetAddress };

        for (int depth = 1; depth <= maxDepth && frontier.Count > 0 && results.Count < maxResults; depth++)
        {
            var nextFrontier = new List<(ulong Addr, long[] Suffix)>();

            foreach (var (needAddr, suffix) in frontier)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (results.Count >= maxResults) break;

                ulong minTarget = needAddr > (ulong)maxOffset ? needAddr - (ulong)maxOffset : 0UL;
                int startIdx = LowerBoundTarget(edges, minTarget);

                for (int i = startIdx; i < edges.Count; i++)
                {
                    if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var edge = edges[i];
                    if (edge.Target > needAddr) break;

                    long delta = (long)(needAddr - edge.Target);
                    if (delta < 0 || delta > maxOffset) continue;

                    if (edge.ModuleIndex >= 0)
                    {
                        var chain = new long[suffix.Length + 1];
                        chain[0] = delta;
                        if (suffix.Length > 0) Array.Copy(suffix, 0, chain, 1, suffix.Length);
                        var mod = modules[edge.ModuleIndex];
                        ulong rva = edge.Source - mod.Address;
                        string baseExpr = $"{mod.Name}+0x{rva:X}";
                        string offText = string.Join(", ", chain.Select(o => o.ToString("X")));
                        string key = $"{baseExpr}|{offText}";
                        if (seenChains.Add(key))
                        {
                            results.Add(new PointerChainResult(
                                mod.Name,
                                rva,
                                chain,
                                targetAddress,
                                baseExpr,
                                offText) { LastStartTicks = memory.StartTicks });
                            if (results.Count >= maxResults) break;
                        }
                    }
                    else if (depth < maxDepth
                        && nextFrontier.Count < maxFrontierPerLevel
                        && visitedNeed.Add(edge.Source))
                    {
                        var chain = new long[suffix.Length + 1];
                        chain[0] = delta;
                        if (suffix.Length > 0) Array.Copy(suffix, 0, chain, 1, suffix.Length);
                        nextFrontier.Add((edge.Source, chain));
                    }
                }
            }

            frontier = nextFrontier;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Rank(results);
    }

    internal static IReadOnlyList<PointerChainResult> Rank(IEnumerable<PointerChainResult> items) =>
        items.OrderByDescending(c => c.StabilityScore)
            .ThenBy(c => c.ModuleName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.ModuleRva)
            .ThenBy(c => c.OffsetChainText, StringComparer.Ordinal)
            .ToArray();

    public static IReadOnlyList<PointerChainResult> Rescan(
        IMemorySource memory,
        IReadOnlyList<PointerChainResult> candidates,
        ulong newTargetAddress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(candidates);
        if (!memory.IsAlive || newTargetAddress < 0x10000UL || candidates.Count == 0)
            return [];

        int ptrWidth = NativeStructureClusterer.DetectPointerSize(memory, newTargetAddress);
        var modMap = new Dictionary<string, ModuleInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in memory.Modules)
            modMap.TryAdd(m.Name, m);

        var survivors = new List<PointerChainResult>();
        foreach (var item in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!modMap.TryGetValue(item.ModuleName, out var mod)) continue;
            if (mod.Length <= 0 || item.ModuleRva >= (ulong)mod.Length || item.ModuleRva > ulong.MaxValue - mod.Address)
                continue;
            ulong baseAddr = mod.Address + item.ModuleRva;
            var resolver = new DynamicAddressResolver(
                PointerSlotAddress: baseAddr,
                PointerWidthBytes: ptrWidth,
                MemberOffset: 0,
                MultiLevelOffsets: item.Offsets);
            if (resolver.TryResolve(memory, out ulong resolved) && resolved == newTargetAddress)
            {
                long start = memory.StartTicks;
                survivors.Add(item with
                {
                    ResolvedTarget = resolved, LastStartTicks = start,
                    SurvivedRestarts = item.LastStartTicks > 0 && start > item.LastStartTicks
                        ? Math.Min(2, item.SurvivedRestarts + 1) : item.SurvivedRestarts
                });
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return Rank(survivors);
    }

    static bool ContainsAddress(RegionSpan[] spans, ulong addr)
    {
        int lo = 0, hi = spans.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (addr < spans[mid].Start) hi = mid - 1;
            else if (addr >= spans[mid].End) lo = mid + 1;
            else return true;
        }
        return false;
    }

    static int FindModuleIndex(ModuleInfo[] modules, ulong addr)
    {
        int lo = 0, hi = modules.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            ulong start = modules[mid].Address;
            ulong end = start + (ulong)modules[mid].Length;
            if (addr < start) hi = mid - 1;
            else if (addr >= end) lo = mid + 1;
            else return mid;
        }
        return -1;
    }

    static int LowerBoundTarget(List<PointerEdge> edges, ulong target)
    {
        int lo = 0, hi = edges.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (edges[mid].Target < target) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
}
